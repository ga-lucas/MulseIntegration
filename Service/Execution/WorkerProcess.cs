using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using Mulse.WorkerProtocol;
using Wire = Mulse.WorkerProtocol.WorkerProtocol;

namespace Service.Execution;

internal interface IWorkerProcess : IAsyncDisposable
{
    int ProcessId { get; }
    string Generation { get; }
    bool HasExited { get; }
    Task PingAsync(CancellationToken cancellationToken);
    Task StopAsync(TimeSpan timeout, CancellationToken cancellationToken);
}

internal sealed class WorkerCleanupException(string message, Exception innerException, IWorkerProcess? retainedWorker = null) : InvalidOperationException(message, innerException)
{
    public IWorkerProcess? RetainedWorker { get; } = retainedWorker;
}

internal sealed class WorkerStageException(string message) : InvalidOperationException(message);

internal sealed class WorkerJournalTransportException(string message, IOException innerException) : IOException(message, innerException);

internal interface IWorkerProcessTerminator
{
    Task TerminateAsync(Process process, TimeSpan confirmationTimeout);
}

internal sealed class WorkerProcessTerminator : IWorkerProcessTerminator
{
    public static WorkerProcessTerminator Instance { get; } = new();

    public async Task TerminateAsync(Process process, TimeSpan confirmationTimeout)
    {
        if (!process.HasExited)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { }
        }
        await ConfirmExitAsync(process.WaitForExitAsync, confirmationTimeout).ConfigureAwait(false);
    }

    internal static async Task ConfirmExitAsync(Func<CancellationToken, Task> waitForExit, TimeSpan confirmationTimeout)
    {
        using var deadline = new CancellationTokenSource(confirmationTimeout);
        try { await waitForExit(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException exception) when (deadline.IsCancellationRequested)
        {
            throw new WorkerCleanupException("Worker exit could not be confirmed before the termination deadline.", exception);
        }
    }
}

internal sealed class WorkerProcess : IWorkerProcess
{
    private static readonly TimeSpan DefaultTerminationTimeout = TimeSpan.FromSeconds(10);
    private readonly Process _process;
    private readonly NamedPipeServerStream _pipe;
    private readonly TimeSpan _terminationTimeout;
    private readonly IWorkerProcessTerminator _terminator;
    private readonly SemaphoreSlim _requests = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly string _generation;
    private readonly string _flowId;
    private CancellationTokenSource? _journalLifetime;
    private Task? _journalTask;
    private string? _journalExecutionId;
    private volatile bool _disposed;
    private volatile bool _exitConfirmed;
    private bool _failed;

    private WorkerProcess(Process process, NamedPipeServerStream pipe, string flowId, string generation,
        TimeSpan terminationTimeout, IWorkerProcessTerminator terminator)
    {
        _process = process;
        _pipe = pipe;
        _flowId = flowId;
        _generation = generation;
        _terminationTimeout = terminationTimeout;
        _terminator = terminator;
    }

    public int ProcessId => _process.Id;
    public string Generation => _generation;
    public bool HasExited => _exitConfirmed || (!_disposed && _process.HasExited);

    public static async Task<WorkerProcess> StartAsync(string flowId, string workerHostPath, string? workerAssemblyPath,
        TimeSpan startupTimeout, CancellationToken cancellationToken, TimeSpan? terminationTimeout = null,
        IWorkerProcessTerminator? terminator = null)
    {
        var confirmationTimeout = terminationTimeout ?? DefaultTerminationTimeout;
        if (confirmationTimeout <= TimeSpan.Zero || confirmationTimeout.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(terminationTimeout));
        terminator ??= WorkerProcessTerminator.Instance;
        if (string.IsNullOrWhiteSpace(flowId) || flowId.Length > 256)
            throw new ArgumentException("A flow ID of at most 256 characters is required.", nameof(flowId));
        if (!Path.IsPathFullyQualified(workerHostPath) || !File.Exists(workerHostPath))
            throw new ArgumentException("An existing absolute worker host or executable path is required.", nameof(workerHostPath));
        if (workerAssemblyPath is not null && (!Path.IsPathFullyQualified(workerAssemblyPath) || !File.Exists(workerAssemblyPath)))
            throw new ArgumentException("An existing absolute worker assembly path is required when using a .NET host.", nameof(workerAssemblyPath));
        if (startupTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(startupTimeout));
        cancellationToken.ThrowIfCancellationRequested();

        var pipeName = "mulse-worker-" + Guid.NewGuid().ToString("N");
        var generation = Guid.NewGuid().ToString("N");
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var startInfo = new ProcessStartInfo(workerHostPath)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            CreateNoWindow = true
        };
        if (workerAssemblyPath is not null) startInfo.ArgumentList.Add(workerAssemblyPath);
        startInfo.ArgumentList.Add(pipeName);
        var environment = startInfo.Environment;
        var allowedEnvironment = new[] { "PATH", "SYSTEMROOT", "WINDIR", "TEMP", "TMP", "TMPDIR", "HOME", "USERPROFILE", "DOTNET_ROOT", "DOTNET_ROOT_X64", "DOTNET_ROOT_X86" }
            .Select(name => (Name: name, Value: Environment.GetEnvironmentVariable(name)))
            .Where(item => item.Value is not null).ToArray();
        environment.Clear();
        foreach (var item in allowedEnvironment) environment[item.Name] = item.Value;

        var process = new Process { StartInfo = startInfo };
        var started = false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(startupTimeout);
            if (!process.Start()) throw new InvalidOperationException("The worker process could not be started.");
            started = true;
            await process.StandardInput.WriteLineAsync(token.AsMemory(), timeout.Token).ConfigureAwait(false);
            process.StandardInput.Close();
            var connect = pipe.WaitForConnectionAsync(timeout.Token);
            var exited = process.WaitForExitAsync(timeout.Token);
            if (await Task.WhenAny(connect, exited).ConfigureAwait(false) == exited)
            {
                await exited.ConfigureAwait(false);
                throw new InvalidOperationException($"Worker exited during startup with exit code {process.ExitCode}.");
            }
            await connect.ConfigureAwait(false);
            var hello = await Wire.ReadAsync(pipe, timeout.Token).ConfigureAwait(false);
            ValidateHello(hello, process.Id, token);
            await Wire.WriteAsync(pipe, new("initialize", Wire.Version, FlowId: flowId, Generation: generation), timeout.Token).ConfigureAwait(false);
            var ready = await Wire.ReadAsync(pipe, timeout.Token).ConfigureAwait(false);
            if (ready.Type != "ready" || ready.Version != Wire.Version || ready.FlowId != flowId || ready.Generation != generation)
                throw new InvalidDataException("Worker did not confirm its assigned flow and generation.");
            return new WorkerProcess(process, pipe, flowId, generation, confirmationTimeout, terminator);
        }
        catch (Exception startupException)
        {
            if (!started)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                process.Dispose();
                throw;
            }

            var retainedWorker = new WorkerProcess(process, pipe, flowId, generation, confirmationTimeout, terminator) { _failed = true };
            try { await retainedWorker.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanupException)
            {
                throw new WorkerCleanupException("Worker startup failed and process termination could not be confirmed.",
                    new AggregateException(startupException, cleanupException), retainedWorker);
            }
            throw;
        }
    }

    internal static void ValidateHello(WorkerMessage hello, int processId, string token)
    {
        if (hello.Type != "hello" || hello.Version != Wire.Version || hello.ProcessId != processId
            || hello.Token is null || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(hello.Token), Encoding.UTF8.GetBytes(token)))
            throw new InvalidDataException("Worker authentication or protocol version check failed.");
    }

    public async Task PingAsync(CancellationToken cancellationToken)
    {
        await _requests.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_failed) throw new InvalidOperationException("The worker control channel has failed.");
            using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            try
            {
                if (_journalTask is { IsCompleted: true })
                {
                    await _journalTask.ConfigureAwait(false);
                    throw new IOException("The worker journal channel closed unexpectedly.");
                }
                await ExchangeAsync("ping", "pong", request.Token).ConfigureAwait(false);
            }
            catch
            {
                _failed = true;
                await _pipe.DisposeAsync().ConfigureAwait(false);
                await TerminateTrackedProcessAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally { _requests.Release(); }
    }

    public async Task StopAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        deadline.CancelAfter(timeout);
        try
        {
            await _requests.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _lifetime.Cancel();
            await _requests.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!_disposed)
                {
                    _failed = true;
                    await _pipe.DisposeAsync().ConfigureAwait(false);
                    await TerminateTrackedProcessAsync().ConfigureAwait(false);
                }
            }
            finally { _requests.Release(); }
            throw;
        }
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_failed) throw new InvalidOperationException("The worker control channel has failed.");
            try
            {
                await ExchangeAsync("stop", "stopped", deadline.Token).ConfigureAwait(false);
                await _process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
                _exitConfirmed = true;
                if (_process.ExitCode != 0) throw new InvalidOperationException($"Worker exited with code {_process.ExitCode} while stopping.");
            }
            catch
            {
                _failed = true;
                await _pipe.DisposeAsync().ConfigureAwait(false);
                await TerminateTrackedProcessAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally { _requests.Release(); }
    }

    internal async Task ConnectJournalAsync(string executionId, string token, Func<Stream, CancellationToken, Task> serve, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(serve);
        if (string.IsNullOrWhiteSpace(executionId) || executionId.Length > 256)
            throw new ArgumentException("An execution ID of at most 256 characters is required.", nameof(executionId));
        if (token is null || token.Length != 64 || !token.All(Uri.IsHexDigit)) throw new ArgumentException("A 256-bit credential is required.", nameof(token));
        await _requests.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_failed || _journalTask is not null) throw new InvalidOperationException("The worker cannot accept a journal connection.");
            var name = "mulse-journal-" + Guid.NewGuid().ToString("N");
            var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            _journalLifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _journalTask = ServeJournalAsync(pipe, serve, _journalLifetime.Token);
            using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            try
            {
                var id = Guid.NewGuid().ToString("N");
                await Wire.WriteAsync(_pipe, new("journal-connect", Wire.Version, Token: token, Generation: _generation,
                    RequestId: id, JournalPipe: name, ExecutionId: executionId), request.Token).ConfigureAwait(false);
                var reply = await Wire.ReadAsync(_pipe, request.Token).ConfigureAwait(false);
                if (reply.Type != "journal-connected" || reply.Version != Wire.Version || reply.Generation != _generation || reply.RequestId != id)
                    throw new InvalidDataException("Worker returned an invalid journal setup response.");
                if (_journalTask.IsCompleted) { await _journalTask.ConfigureAwait(false); throw new IOException("The worker journal channel closed during setup."); }
                _journalExecutionId = executionId;
            }
            catch
            {
                _failed = true;
                _journalLifetime.Cancel();
                await _pipe.DisposeAsync().ConfigureAwait(false);
                await TerminateTrackedProcessAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally { _requests.Release(); }
    }

    private static async Task ServeJournalAsync(NamedPipeServerStream pipe, Func<Stream, CancellationToken, Task> serve, CancellationToken cancellationToken)
    {
        await using var owned = pipe;
        await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
        await serve(pipe, cancellationToken).ConfigureAwait(false);
    }

    internal async Task ProbeJournalAsync(string stage, CancellationToken cancellationToken)
    {
        await _requests.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_failed || _journalTask is null) throw new InvalidOperationException("The worker journal is not connected.");
            using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            try
            {
                var id = Guid.NewGuid().ToString("N");
                await Wire.WriteAsync(_pipe, new("journal-probe", Wire.Version, Generation: _generation, RequestId: id, Stage: stage), request.Token).ConfigureAwait(false);
                var reply = await Wire.ReadAsync(_pipe, request.Token).ConfigureAwait(false);
                if (reply.Type != "journal-probed" || reply.Version != Wire.Version || reply.Generation != _generation || reply.RequestId != id)
                    throw new InvalidDataException("Worker returned an invalid journal probe response.");
            }
            catch
            {
                _failed = true;
                await _pipe.DisposeAsync().ConfigureAwait(false);
                await TerminateTrackedProcessAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally { _requests.Release(); }
    }

    internal async Task RoundTripBatchAsync(WorkerBatchEnvelope envelope, IReadOnlyList<Stream> inputs,
        IReadOnlyList<Stream> outputs, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(outputs);
        WorkerBatchProtocol.ValidateEnvelope(envelope);
        if (inputs.Count != envelope.Payloads.Count || outputs.Count != envelope.Payloads.Count)
            throw new ArgumentException("Input and output streams must match the batch descriptors.");
        if (inputs.Any(stream => stream is null || !stream.CanRead) || outputs.Any(stream => stream is null || !stream.CanWrite))
            throw new ArgumentException("All batch streams must support the requested operation.");

        await _requests.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_failed) throw new InvalidOperationException("The worker control channel has failed.");
            using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            Stream[]? stagedOutputs = null;
            try
            {
                try
                {
                    var id = Guid.NewGuid().ToString("N");
                    await Wire.WriteAsync(_pipe, new("batch-echo", Wire.Version, Generation: _generation, RequestId: id), request.Token).ConfigureAwait(false);
                    await WorkerBatchProtocol.WriteEnvelopeAsync(_pipe, envelope, request.Token).ConfigureAwait(false);
                    await WorkerBatchProtocol.WritePayloadsAsync(_pipe, inputs, envelope, request.Token).ConfigureAwait(false);
                    var reply = await Wire.ReadAsync(_pipe, request.Token).ConfigureAwait(false);
                    if (reply.Type != "batch-echoed" || reply.Version != Wire.Version || reply.Generation != _generation || reply.RequestId != id)
                        throw new InvalidDataException("Worker returned an invalid batch response.");
                    var returnedEnvelope = await WorkerBatchProtocol.ReadEnvelopeAsync(_pipe, request.Token).ConfigureAwait(false);
                    if (!WorkerBatchProtocol.AreEquivalent(envelope, returnedEnvelope))
                        throw new InvalidDataException("Worker returned a different batch envelope.");
                    stagedOutputs = returnedEnvelope.Payloads.Select(_ => (Stream)new MemoryStream()).ToArray();
                    await WorkerBatchProtocol.ReadPayloadsAsync(_pipe, stagedOutputs, returnedEnvelope, request.Token).ConfigureAwait(false);
                }
                catch
                {
                    _failed = true;
                    await _pipe.DisposeAsync().ConfigureAwait(false);
                    await TerminateTrackedProcessAsync().ConfigureAwait(false);
                    throw;
                }

                for (var index = 0; index < stagedOutputs.Length; index++)
                {
                    stagedOutputs[index].Position = 0;
                    await stagedOutputs[index].CopyToAsync(outputs[index], cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                if (stagedOutputs is not null)
                    foreach (var staged in stagedOutputs) await staged.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally { _requests.Release(); }
    }

    internal async Task<WorkerBatchEnvelope> InvokeParseStageAsync(string executionId, DateTimeOffset startedAt, string stage,
        string moduleId, IReadOnlyDictionary<string, string> settings, WorkerBatchEnvelope inputEnvelope,
        IReadOnlyList<Stream> inputStreams, IReadOnlyList<Stream> outputs, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(stage);
        ArgumentException.ThrowIfNullOrWhiteSpace(moduleId);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(inputEnvelope);
        ArgumentNullException.ThrowIfNull(inputStreams);
        ArgumentNullException.ThrowIfNull(outputs);
        WorkerBatchProtocol.ValidateEnvelope(inputEnvelope);
        if (inputStreams.Count != inputEnvelope.Payloads.Count || outputs.Count != inputEnvelope.Payloads.Count)
            throw new ArgumentException("Input and output streams must match the parse batch descriptors.");
        if (inputStreams.Any(stream => stream is null || !stream.CanRead) || outputs.Any(stream => stream is null || !stream.CanWrite))
            throw new ArgumentException("All parse streams must support the requested operation.");
        await _requests.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_failed) throw new InvalidOperationException("The worker control channel has failed.");
            ValidateJournalExecution(executionId);
            using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            Stream[]? stagedOutputs = null;
            try
            {
                WorkerBatchEnvelope outputEnvelope;
                try
                {
                    var id = Guid.NewGuid().ToString("N");
                    await Wire.WriteAsync(_pipe, new("invoke-parse-stage", Wire.Version, FlowId: _flowId, Generation: _generation,
                        RequestId: id, ExecutionId: executionId, Stage: stage, StartedAt: startedAt, ModuleId: moduleId,
                        Settings: settings), request.Token).ConfigureAwait(false);
                    await WorkerBatchProtocol.WriteEnvelopeAsync(_pipe, inputEnvelope, request.Token).ConfigureAwait(false);
                    await WorkerBatchProtocol.WritePayloadsAsync(_pipe, inputStreams, inputEnvelope, request.Token).ConfigureAwait(false);
                    var reply = await Wire.ReadAsync(_pipe, request.Token).ConfigureAwait(false);
                    if (reply.Version != Wire.Version || reply.FlowId != _flowId || reply.Generation != _generation
                        || reply.RequestId != id || reply.Stage != stage)
                        throw new InvalidDataException("Worker returned an invalid stage response.");
                    if (reply.Type == "stage-failed" && reply.State == "InvalidInput")
                        throw new WorkerStageException($"Stage '{stage}' rejected its input.");
                    if (reply.Type == "stage-failed" && reply.State == "ModuleFailure")
                        throw new WorkerStageException(reply.Detail ?? $"Stage '{stage}' failed in the worker.");
                    if (reply.Type != "stage-completed") throw new InvalidDataException("Worker returned an invalid stage response.");
                    outputEnvelope = await WorkerBatchProtocol.ReadEnvelopeAsync(_pipe, request.Token).ConfigureAwait(false);
                    if (outputEnvelope.Payloads.Count != outputs.Count)
                        throw new InvalidDataException("Worker returned a different payload count for JSON parsing.");
                    stagedOutputs = outputEnvelope.Payloads.Select(_ => (Stream)new MemoryStream()).ToArray();
                    await WorkerBatchProtocol.ReadPayloadsAsync(_pipe, stagedOutputs, outputEnvelope, request.Token).ConfigureAwait(false);
                }
                catch (WorkerStageException)
                {
                    throw;
                }
                catch
                {
                    _failed = true;
                    await _pipe.DisposeAsync().ConfigureAwait(false);
                    await TerminateTrackedProcessAsync().ConfigureAwait(false);
                    throw;
                }

                for (var index = 0; index < stagedOutputs.Length; index++)
                {
                    stagedOutputs[index].Position = 0;
                    await stagedOutputs[index].CopyToAsync(outputs[index], cancellationToken).ConfigureAwait(false);
                }
                return outputEnvelope;
            }
            finally
            {
                if (stagedOutputs is not null)
                    foreach (var stream in stagedOutputs) await stream.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally { _requests.Release(); }
    }

    internal async Task<(WorkerBatchEnvelope Envelope, byte[][] Payloads)> InvokeRenderStageAsync(string executionId, DateTimeOffset startedAt, string stage,
        string moduleId, IReadOnlyDictionary<string, string> settings, WorkerBatchEnvelope inputEnvelope,
        IReadOnlyList<Stream> inputStreams, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(stage);
        ArgumentException.ThrowIfNullOrWhiteSpace(moduleId);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(inputEnvelope);
        ArgumentNullException.ThrowIfNull(inputStreams);
        WorkerBatchProtocol.ValidateEnvelope(inputEnvelope);
        if (inputStreams.Count != inputEnvelope.Payloads.Count || inputStreams.Any(stream => stream is null || !stream.CanRead))
            throw new ArgumentException("Input streams must match the render batch descriptors and support reading.");

        await _requests.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_failed) throw new InvalidOperationException("The worker control channel has failed.");
            ValidateJournalExecution(executionId);
            using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            Stream[]? stagedOutputs = null;
            try
            {
                WorkerBatchEnvelope outputEnvelope;
                try
                {
                    var id = Guid.NewGuid().ToString("N");
                    await Wire.WriteAsync(_pipe, new("invoke-render-stage", Wire.Version, FlowId: _flowId,
                        Generation: _generation, RequestId: id, ExecutionId: executionId, Stage: stage,
                        StartedAt: startedAt, ModuleId: moduleId, Settings: settings), request.Token).ConfigureAwait(false);
                    await WorkerBatchProtocol.WriteEnvelopeAsync(_pipe, inputEnvelope, request.Token).ConfigureAwait(false);
                    await WorkerBatchProtocol.WritePayloadsAsync(_pipe, inputStreams, inputEnvelope, request.Token).ConfigureAwait(false);
                    var reply = await Wire.ReadAsync(_pipe, request.Token).ConfigureAwait(false);
                    if (reply.Version != Wire.Version || reply.FlowId != _flowId || reply.Generation != _generation
                        || reply.RequestId != id || reply.Stage != stage)
                        throw new InvalidDataException("Worker returned an invalid render response.");
                    if (reply.Type == "stage-failed" && reply.State is "InvalidInput" or "ModuleFailure")
                        throw new WorkerStageException(reply.Detail ?? $"Render module '{moduleId}' failed in the worker.");
                    if (reply.Type != "stage-completed") throw new InvalidDataException("Worker returned an invalid render response.");
                    outputEnvelope = await WorkerBatchProtocol.ReadEnvelopeAsync(_pipe, request.Token).ConfigureAwait(false);
                    stagedOutputs = outputEnvelope.Payloads.Select(_ => (Stream)new MemoryStream()).ToArray();
                    await WorkerBatchProtocol.ReadPayloadsAsync(_pipe, stagedOutputs, outputEnvelope, request.Token).ConfigureAwait(false);
                }
                catch (WorkerStageException) { throw; }
                catch
                {
                    _failed = true;
                    await _pipe.DisposeAsync().ConfigureAwait(false);
                    await TerminateTrackedProcessAsync().ConfigureAwait(false);
                    throw;
                }

                var payloads = stagedOutputs.Select(stream => ((MemoryStream)stream).ToArray()).ToArray();
                return (outputEnvelope, payloads);
            }
            finally
            {
                if (stagedOutputs is not null)
                    foreach (var stream in stagedOutputs) await stream.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally { _requests.Release(); }
    }

    internal async Task<int> ResumeParseRetryAsync(string executionId, string stage, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(stage);
        await _requests.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_failed || _journalTask is null) throw new InvalidOperationException("The worker journal is not connected.");
            ValidateJournalExecution(executionId);
            using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            try
            {
                var id = Guid.NewGuid().ToString("N");
                await Wire.WriteAsync(_pipe, new("resume-parse-retry", Wire.Version, FlowId: _flowId, Generation: _generation,
                    RequestId: id, ExecutionId: executionId, Stage: stage), request.Token).ConfigureAwait(false);
                var reply = await Wire.ReadAsync(_pipe, request.Token).ConfigureAwait(false);
                if (reply.Version != Wire.Version || reply.FlowId != _flowId || reply.Generation != _generation
                    || reply.RequestId != id || reply.Stage != stage)
                    throw new InvalidDataException("Worker returned an invalid retry response.");
                if (reply.Type == "retry-held" && reply.State is null)
                    throw new WorkerStageException("The resumed parse rejected its saved input; the execution is held.");
                if (reply.Type != "retry-checkpointed" || !int.TryParse(reply.State, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var count) || count < 0)
                    throw new InvalidDataException("Worker returned an invalid retry result.");
                return count;
            }
            catch (WorkerStageException) { throw; }
            catch
            {
                _failed = true;
                await _pipe.DisposeAsync().ConfigureAwait(false);
                await TerminateTrackedProcessAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally { _requests.Release(); }
    }

    private void ValidateJournalExecution(string executionId)
    {
        if (_journalExecutionId is not null && executionId != _journalExecutionId)
            throw new InvalidOperationException("The requested execution does not match the worker's connected journal.");
    }

    internal async Task FinishJournalAsync(string state, string? detail, CancellationToken cancellationToken)
    {
        if (state is not ("Completed" or "Retrying" or "Suspended" or "Held" or "Failed"))
            throw new ArgumentException("Invalid terminal execution state.", nameof(state));
        if (detail is { Length: > 4096 }) throw new ArgumentException("Execution detail exceeds 4096 characters.", nameof(detail));
        await _requests.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_failed || _journalTask is null) throw new InvalidOperationException("The worker journal is not connected.");
            using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            try
            {
                var id = Guid.NewGuid().ToString("N");
                await Wire.WriteAsync(_pipe, new("journal-finish", Wire.Version, Generation: _generation, RequestId: id,
                    State: state, Detail: detail), request.Token).ConfigureAwait(false);
                var reply = await Wire.ReadAsync(_pipe, request.Token).ConfigureAwait(false);
                if (reply.Type != "journal-finished" || reply.Version != Wire.Version || reply.Generation != _generation || reply.RequestId != id)
                    throw new InvalidDataException("Worker returned an invalid journal finish response.");
            }
            catch
            {
                _failed = true;
                await _pipe.DisposeAsync().ConfigureAwait(false);
                await TerminateTrackedProcessAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally { _requests.Release(); }
    }

    private async Task ExchangeAsync(string requestType, string responseType, CancellationToken cancellationToken)
    {
        var requestId = Guid.NewGuid().ToString("N");
        await Wire.WriteAsync(_pipe, new(requestType, Wire.Version, Generation: _generation, RequestId: requestId), cancellationToken).ConfigureAwait(false);
        var response = await Wire.ReadAsync(_pipe, cancellationToken).ConfigureAwait(false);
        if (response.Type != responseType || response.Version != Wire.Version || response.Generation != _generation || response.RequestId != requestId)
            throw new InvalidDataException("Worker returned an invalid control response.");
    }

    private async Task TerminateTrackedProcessAsync()
    {
        await _terminator.TerminateAsync(_process, _terminationTimeout).ConfigureAwait(false);
        _exitConfirmed = true;
    }

    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        await _requests.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            await _pipe.DisposeAsync().ConfigureAwait(false);
            await TerminateTrackedProcessAsync().ConfigureAwait(false);
            _journalLifetime?.Cancel();
            try
            {
                if (_journalTask is not null) await _journalTask.ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is EndOfStreamException or OperationCanceledException or WorkerJournalTransportException) { }
            finally
            {
                _journalLifetime?.Dispose();
                _process.Dispose();
                _disposed = true;
            }
        }
        finally { _requests.Release(); }
    }
}
