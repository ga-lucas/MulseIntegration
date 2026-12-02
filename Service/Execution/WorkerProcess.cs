using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using Mulse.Modules.Execution;
using Mulse.Modules.Pipeline;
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
internal sealed class WorkerPackageLoadException(string packageId) : InvalidOperationException($"Worker could not load package '{packageId}'.");
internal sealed class WorkerJournalChannelException(string message, Exception innerException) : IOException(message, innerException);
internal sealed record WorkerActivity(string Operation, string ExecutionId, string Stage, DateTimeOffset StartedAtUtc);
internal sealed record WorkerDeliveryContinuation(FlowRetryState Retry, bool Succeeded);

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
    private readonly SemaphoreSlim _prototypeAdmission = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly List<WorkerPackageGeneration.Lease> _packageLeases = [];
    private readonly string _generation;
    private readonly string _flowId;
    private CancellationTokenSource? _journalLifetime;
    private Task? _journalTask;
    private string? _journalExecutionId;
    private Func<PipelineDefinition, FlowExecutionContext, CancellationToken, Task>? _validatePrototypeDefinition;
    private Func<string, string, Action<FlowRetryState>, CancellationToken, Task<WorkerDeliveryContinuation>>? _loadPrototypeContinuation;
    private Func<FlowRetryState, CancellationToken, Task>? _completePrototypeContinuation;
    private WorkerActivity? _activity;
    private volatile bool _disposed;
    private volatile bool _exitConfirmed;
    private bool _failed;
    private int _prototypeStarted;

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
    internal bool CleanupCompleted => _disposed && _exitConfirmed;
    internal WorkerActivity? Activity => Volatile.Read(ref _activity);

    internal void RequireConnectedJournal(string flowId, string executionId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_failed || HasExited || _journalTask is null || _journalTask.IsCompleted || _journalExecutionId != executionId
            || !_flowId.Equals(flowId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The prototype requires a connected journal for the same flow and execution.");
    }

    internal async Task ClaimPrototypeExecutionAsync(PipelineDefinition pipeline, FlowExecutionContext context, CancellationToken cancellationToken)
    {
        await _prototypeAdmission.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_prototypeStarted != 0)
                throw new InvalidOperationException("This worker has already started a prototype execution; stop and inspect it rather than replaying stages.");
            RequireConnectedJournal(context.FlowId, context.ExecutionId);
            var validate = _validatePrototypeDefinition
                ?? throw new InvalidOperationException("The prototype requires the connected persistently fenced journal session.");
            await validate(pipeline, context, cancellationToken).ConfigureAwait(false);
            RequireConnectedJournal(context.FlowId, context.ExecutionId);
            cancellationToken.ThrowIfCancellationRequested();
            _prototypeStarted = 1;
        }
        finally { _prototypeAdmission.Release(); }
    }

    internal async Task<WorkerDeliveryContinuation> ClaimPrototypeContinuationAsync(string flowId, string executionId,
        Action<FlowRetryState> validate, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(validate);
        await _prototypeAdmission.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_prototypeStarted != 0)
                throw new InvalidOperationException("This worker has already started a prototype execution; stop and inspect it rather than replaying stages.");
            RequireConnectedJournal(flowId, executionId);
            var load = _loadPrototypeContinuation
                ?? throw new InvalidOperationException("The prototype requires a persistently fenced continuation session.");
            var retry = await load(flowId, executionId, validate, cancellationToken).ConfigureAwait(false);
            RequireConnectedJournal(flowId, executionId);
            cancellationToken.ThrowIfCancellationRequested();
            _prototypeStarted = 1;
            return retry;
        }
        finally { _prototypeAdmission.Release(); }
    }

    internal Task CompletePrototypeContinuationAsync(FlowRetryState retry, CancellationToken cancellationToken)
    {
        RequireConnectedJournal(retry.FlowId, retry.ExecutionId);
        var complete = _completePrototypeContinuation
            ?? throw new InvalidOperationException("The prototype requires a persistently fenced continuation session.");
        return complete(retry, cancellationToken);
    }

    internal static WorkerStageStep CreateStageStep(ModuleStepDefinition step)
    {
        ArgumentNullException.ThrowIfNull(step);
        ArgumentNullException.ThrowIfNull(step.Settings);
        var comparer = step.Settings.Comparer;
        var caseInsensitive = comparer.Equals(StringComparer.OrdinalIgnoreCase);
        if (!caseInsensitive && !comparer.Equals(StringComparer.Ordinal) && !comparer.Equals(EqualityComparer<string>.Default))
            throw new NotSupportedException("Worker stage settings use an unsupported dictionary comparer.");
        var retry = step.Retry is null ? null : new WorkerReceiptRetry(step.Retry.MaxAttempts, step.Retry.Delay.Ticks,
            (int)step.Retry.Backoff, step.Retry.MaxDelay?.Ticks);
        return new WorkerStageStep(step.Name, retry, caseInsensitive);
    }

    public static Task<WorkerProcess> StartAsync(string flowId, string dotnetPath, string workerAssemblyPath,
        TimeSpan startupTimeout, CancellationToken cancellationToken, TimeSpan? terminationTimeout = null,
        IWorkerProcessTerminator? terminator = null)
    {
        if (!Path.IsPathFullyQualified(workerAssemblyPath) || !File.Exists(workerAssemblyPath))
            throw new ArgumentException("An existing absolute worker assembly path is required.", nameof(workerAssemblyPath));
        return StartCoreAsync(flowId, dotnetPath, workerAssemblyPath, startupTimeout, cancellationToken, terminationTimeout, terminator);
    }

    public static Task<WorkerProcess> StartExecutableAsync(string flowId, string workerExecutablePath,
        TimeSpan startupTimeout, CancellationToken cancellationToken, TimeSpan? terminationTimeout = null,
        IWorkerProcessTerminator? terminator = null)
        => StartCoreAsync(flowId, workerExecutablePath, null, startupTimeout, cancellationToken, terminationTimeout, terminator);

    private static async Task<WorkerProcess> StartCoreAsync(string flowId, string executablePath, string? workerAssemblyPath,
        TimeSpan startupTimeout, CancellationToken cancellationToken, TimeSpan? terminationTimeout, IWorkerProcessTerminator? terminator)
    {
        var confirmationTimeout = terminationTimeout ?? DefaultTerminationTimeout;
        if (confirmationTimeout <= TimeSpan.Zero || confirmationTimeout.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(terminationTimeout));
        terminator ??= WorkerProcessTerminator.Instance;
        if (string.IsNullOrWhiteSpace(flowId) || flowId.Length > 256)
            throw new ArgumentException("A flow ID of at most 256 characters is required.", nameof(flowId));
        if (!Path.IsPathFullyQualified(executablePath) || !File.Exists(executablePath))
            throw new ArgumentException("An existing absolute worker executable or .NET host path is required.", nameof(executablePath));
        if (startupTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(startupTimeout));
        cancellationToken.ThrowIfCancellationRequested();

        var pipeName = "mulse-worker-" + Guid.NewGuid().ToString("N");
        var generation = Guid.NewGuid().ToString("N");
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var startInfo = new ProcessStartInfo(executablePath)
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
        try { await PingCoreAsync(cancellationToken).ConfigureAwait(false); }
        finally { _requests.Release(); }
    }

    internal async Task<bool> PingIfIdleAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!await _requests.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            if (HasExited) throw new InvalidOperationException("Worker exited unexpectedly.");
            await CheckJournalAsync().ConfigureAwait(false);
            return false;
        }
        try
        {
            await PingCoreAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally { _requests.Release(); }
    }

    private async Task PingCoreAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_failed) throw new InvalidOperationException("The worker control channel has failed.");
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        try
        {
            await CheckJournalAsync().ConfigureAwait(false);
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

    private async Task CheckJournalAsync()
    {
        var journal = _journalTask;
        if (journal is not { IsCompleted: true }) return;
        try { await journal.ConfigureAwait(false); }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
        {
            throw new WorkerJournalChannelException("The worker journal channel failed unexpectedly.", exception);
        }
        throw new WorkerJournalChannelException("The worker journal channel closed unexpectedly.", new EndOfStreamException());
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

    internal Task ConnectJournalAsync(string executionId, string token, Func<Stream, CancellationToken, Task> serve, CancellationToken cancellationToken)
        => ConnectJournalCoreAsync(executionId, token, serve, null, null, null, cancellationToken);

    internal Task ConnectFencedJournalAsync(string executionId, string token, Func<Stream, CancellationToken, Task> serve,
        Func<PipelineDefinition, FlowExecutionContext, CancellationToken, Task> validateDefinition,
        Func<string, string, Action<FlowRetryState>, CancellationToken, Task<WorkerDeliveryContinuation>> loadContinuation,
        Func<FlowRetryState, CancellationToken, Task> completeContinuation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(validateDefinition);
        ArgumentNullException.ThrowIfNull(loadContinuation);
        ArgumentNullException.ThrowIfNull(completeContinuation);
        return ConnectJournalCoreAsync(executionId, token, serve, validateDefinition, loadContinuation, completeContinuation, cancellationToken);
    }

    private async Task ConnectJournalCoreAsync(string executionId, string token, Func<Stream, CancellationToken, Task> serve,
        Func<PipelineDefinition, FlowExecutionContext, CancellationToken, Task>? validateDefinition,
        Func<string, string, Action<FlowRetryState>, CancellationToken, Task<WorkerDeliveryContinuation>>? loadContinuation,
        Func<FlowRetryState, CancellationToken, Task>? completeContinuation, CancellationToken cancellationToken)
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
                _validatePrototypeDefinition = validateDefinition;
                _loadPrototypeContinuation = loadContinuation;
                _completePrototypeContinuation = completeContinuation;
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

    internal Task LoadParsePackageAsync(string packageId, string packageGeneration, string assemblyPath,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(packageGeneration);
        ArgumentException.ThrowIfNullOrWhiteSpace(assemblyPath);
        if (!Path.IsPathFullyQualified(assemblyPath) || !File.Exists(assemblyPath))
            throw new ArgumentException("An existing absolute package assembly path is required.", nameof(assemblyPath));
        if (!string.Equals(Path.GetFileNameWithoutExtension(assemblyPath), packageId, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The package ID must match the package assembly name.", nameof(packageId));
        return LoadParsePackageCoreAsync(packageId, packageGeneration, assemblyPath, null, cancellationToken);
    }

    internal Task LoadStagedPackageAsync(WorkerPackageGeneration generation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(generation);
        return LoadParsePackageCoreAsync(null, null, null, generation, cancellationToken);
    }

    private async Task LoadParsePackageCoreAsync(string? packageId, string? packageGeneration, string? assemblyPath,
        WorkerPackageGeneration? staged, CancellationToken cancellationToken)
    {
        await _requests.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_failed) throw new InvalidOperationException("The worker control channel has failed.");
            if (staged is not null)
            {
                var lease = staged.Acquire();
                _packageLeases.Add(lease);
                packageId = lease.Package.PackageId;
                packageGeneration = lease.Package.Generation;
                assemblyPath = lease.Package.AssemblyPath;
            }
            using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            try
            {
                var id = Guid.NewGuid().ToString("N");
                await Wire.WriteAsync(_pipe, new("load-parse-package", Wire.Version, FlowId: _flowId,
                    Generation: _generation, RequestId: id, PackageId: packageId,
                    PackageGeneration: packageGeneration, PackageAssemblyPath: assemblyPath), request.Token).ConfigureAwait(false);
                var reply = await Wire.ReadAsync(_pipe, request.Token).ConfigureAwait(false);
                if (reply.Version != Wire.Version || reply.FlowId != _flowId || reply.Generation != _generation
                    || reply.RequestId != id || reply.PackageId != packageId || reply.PackageGeneration != packageGeneration)
                    throw new InvalidDataException("Worker returned an invalid package load response.");
                if (reply.Type == "package-load-failed" && reply.State == "LoadFailed")
                    throw new WorkerPackageLoadException(packageId!);
                if (reply.Type != "package-loaded") throw new InvalidDataException("Worker returned an invalid package load response.");
            }
            catch (WorkerPackageLoadException)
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
        }
        finally { _requests.Release(); }
    }

    internal async Task<WorkerBatchEnvelope> InvokeParseStageAsync(string executionId, DateTimeOffset startedAt, string stage,
        string moduleId, IReadOnlyDictionary<string, string> settings, WorkerBatchEnvelope inputEnvelope,
        IReadOnlyList<Stream> inputStreams, IReadOnlyList<Stream> outputs, CancellationToken cancellationToken,
        string? packageId = null, string? packageGeneration = null)
    {
        ArgumentNullException.ThrowIfNull(outputs);
        if (outputs.Any(stream => stream is null || !stream.CanWrite))
            throw new ArgumentException("All output streams must be writable.", nameof(outputs));
        var result = await InvokeStageAsync("parse", executionId, startedAt, stage, moduleId, settings, inputEnvelope,
            inputStreams, cancellationToken, packageId, packageGeneration).ConfigureAwait(false);
        if (result.Context.OrchestrationState is { Count: > 0 } || result.Context.InstanceId is not null
            || result.Context.SuspensionReason is not null || result.Context.CheckpointFlowId is not null
            || result.Context.DeliveryFailures is { Count: > 0 } || result.Context.SourceReceipts is { Count: > 0 }
            || result.Context.PendingSourceReceipts is { Count: > 0 })
            throw new InvalidOperationException("The parse result changed execution context; use the context-aware stage API.");
        if (result.Payloads.Count != outputs.Count)
            throw new InvalidOperationException("The parse result does not match the supplied output streams; use the variable-size stage API.");
        for (var index = 0; index < outputs.Count; index++)
            await outputs[index].WriteAsync(result.Payloads[index], cancellationToken).ConfigureAwait(false);
        return result.Envelope;
    }

    internal Task<(WorkerBatchEnvelope Envelope, IReadOnlyList<byte[]> Payloads, WorkerStageContext Context)> InvokeStepAsync(
        string kind, string executionId, DateTimeOffset startedAt, string stage, ModuleStepDefinition step,
        WorkerBatchEnvelope inputEnvelope, IReadOnlyList<Stream> inputStreams, CancellationToken cancellationToken,
        string? packageId = null, string? packageGeneration = null, WorkerStageContext? context = null)
    {
        var wireStep = CreateStageStep(step);
        return InvokeStageAsync(kind, executionId, startedAt, stage, step.Module, step.Settings, inputEnvelope, inputStreams,
            cancellationToken, packageId, packageGeneration, context, wireStep);
    }

    internal async Task<WorkerStageContext> InvokeDeliveryStageAsync(string executionId, DateTimeOffset startedAt, string stage,
        ModuleStepDefinition step, WorkerBatchEnvelope inputEnvelope, IReadOnlyList<Stream> inputStreams,
        CancellationToken cancellationToken, string packageId, string packageGeneration, WorkerStageContext? context = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(stage);
        ArgumentNullException.ThrowIfNull(step);
        ArgumentNullException.ThrowIfNull(step.Settings);
        ArgumentNullException.ThrowIfNull(inputEnvelope);
        ArgumentNullException.ThrowIfNull(inputStreams);
        if (inputStreams.Count != inputEnvelope.Payloads.Count || inputStreams.Any(stream => stream is null || !stream.CanRead))
            throw new ArgumentException("Readable input streams must match the batch descriptors.", nameof(inputStreams));
        WorkerBatchProtocol.ValidateEnvelope(inputEnvelope);
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(packageGeneration);
        if (step.Settings.TryGetValue("expectsResponse", out var expectsResponse)
            && bool.TryParse(expectsResponse, out var captureResponse) && captureResponse)
            throw new NotSupportedException("Response-capturing delivery is not supported by this worker stage.");
        var wireStep = CreateStageStep(step);
        var id = Guid.NewGuid().ToString("N");
        var requestMessage = new WorkerMessage("invoke-deliver-stage", Wire.Version, FlowId: _flowId,
            Generation: _generation, RequestId: id, ExecutionId: executionId, Stage: stage, StartedAt: startedAt,
            ModuleId: step.Module, Settings: step.Settings, PackageId: packageId, PackageGeneration: packageGeneration,
            StageContext: context, Step: wireStep);
        Wire.ValidateMessage(requestMessage);
        await _requests.WaitAsync(cancellationToken).ConfigureAwait(false);
        var activitySet = false;
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_failed) throw new InvalidOperationException("The worker control channel has failed.");
            if (_journalTask is null || _journalTask.IsCompleted || _journalExecutionId != executionId)
                throw new InvalidOperationException("Delivery stages require a live journal assigned to the same execution.");
            Volatile.Write(ref _activity, new WorkerActivity("deliver", executionId, stage, DateTimeOffset.UtcNow));
            activitySet = true;
            using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            try
            {
                await Wire.WriteAsync(_pipe, requestMessage, request.Token).ConfigureAwait(false);
                await WorkerBatchProtocol.WriteEnvelopeAsync(_pipe, inputEnvelope, request.Token).ConfigureAwait(false);
                await WorkerBatchProtocol.WritePayloadsAsync(_pipe, inputStreams, inputEnvelope, request.Token).ConfigureAwait(false);
                var reply = await Wire.ReadAsync(_pipe, request.Token).ConfigureAwait(false);
                if (reply.Version != Wire.Version || reply.FlowId != _flowId || reply.Generation != _generation
                    || reply.RequestId != id || reply.Stage != stage)
                    throw new InvalidDataException("Worker returned an invalid delivery-stage response.");
                if (reply.Type == "stage-failed" && reply.State == "DeliveryOutcomeUnknown")
                    throw new WorkerStageException($"Delivery stage '{stage}' has an uncertain prior outcome and was not replayed.");
                if (reply.Type == "stage-failed" && reply.State == "ModuleFailed")
                    throw new WorkerStageException($"Delivery stage '{stage}' failed; its outcome requires reconciliation.");
                if (reply.Type == "stage-failed" && reply.State == "DeliveryUnsupported")
                    throw new WorkerStageException($"Delivery stage '{stage}' uses an unsupported response or confirmation contract.");
                if (reply.Type == "stage-failed" && reply.State == "PackageGenerationUnavailable")
                    throw new WorkerStageException($"Delivery stage '{stage}' package generation is unavailable.");
                if (reply.Type != "delivery-completed" || reply.StageContext is null)
                    throw new InvalidDataException("Worker returned an invalid delivery-stage response.");
                return reply.StageContext;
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
        }
        finally
        {
            if (activitySet) Volatile.Write(ref _activity, null);
            _requests.Release();
        }
    }

    internal async Task<(WorkerBatchEnvelope Envelope, IReadOnlyList<byte[]> Payloads, WorkerStageContext Context)> InvokeStageAsync(
        string kind, string executionId, DateTimeOffset startedAt, string stage, string moduleId,
        IReadOnlyDictionary<string, string> settings, WorkerBatchEnvelope inputEnvelope, IReadOnlyList<Stream> inputStreams,
        CancellationToken cancellationToken, string? packageId = null, string? packageGeneration = null,
        WorkerStageContext? context = null, WorkerStageStep? step = null)
    {
        if (kind is not ("fetch" or "parse" or "augment" or "render")) throw new ArgumentException("Unsupported worker stage kind.", nameof(kind));
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(stage);
        ArgumentException.ThrowIfNullOrWhiteSpace(moduleId);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(inputEnvelope);
        ArgumentNullException.ThrowIfNull(inputStreams);
        WorkerBatchProtocol.ValidateEnvelope(inputEnvelope);
        if (inputStreams.Count != inputEnvelope.Payloads.Count || inputStreams.Any(stream => stream is null || !stream.CanRead))
            throw new ArgumentException("Readable input streams must match the batch descriptors.", nameof(inputStreams));
        var isBuiltInParse = kind == "parse" && moduleId == "json-parse";
        if (isBuiltInParse ? packageId is not null || packageGeneration is not null
            : string.IsNullOrWhiteSpace(packageId) || string.IsNullOrWhiteSpace(packageGeneration))
            throw new ArgumentException("Plugin stages require a package ID and generation; built-in JSON parse requires neither.");
        var id = Guid.NewGuid().ToString("N");
        var stageRequest = new WorkerMessage($"invoke-{kind}-stage", Wire.Version, FlowId: _flowId, Generation: _generation,
            RequestId: id, ExecutionId: executionId, Stage: stage, StartedAt: startedAt, ModuleId: moduleId,
            Settings: settings, PackageId: packageId, PackageGeneration: packageGeneration, StageContext: context,
            Step: step ?? new WorkerStageStep(null, null, true));
        Wire.ValidateMessage(stageRequest);
        await _requests.WaitAsync(cancellationToken).ConfigureAwait(false);
        var activitySet = false;
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_failed) throw new InvalidOperationException("The worker control channel has failed.");
            if (_journalTask is null || _journalTask.IsCompleted || executionId != _journalExecutionId)
                throw new InvalidOperationException("Worker stages require a live journal assigned to the same execution.");
            Volatile.Write(ref _activity, new WorkerActivity(kind, executionId, stage, DateTimeOffset.UtcNow));
            activitySet = true;
            using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            MemoryStream[]? stagedOutputs = null;
            try
            {
                await Wire.WriteAsync(_pipe, stageRequest, request.Token).ConfigureAwait(false);
                await WorkerBatchProtocol.WriteEnvelopeAsync(_pipe, inputEnvelope, request.Token).ConfigureAwait(false);
                await WorkerBatchProtocol.WritePayloadsAsync(_pipe, inputStreams, inputEnvelope, request.Token).ConfigureAwait(false);
                var reply = await Wire.ReadAsync(_pipe, request.Token).ConfigureAwait(false);
                if (reply.Version != Wire.Version || reply.FlowId != _flowId || reply.Generation != _generation
                    || reply.RequestId != id || reply.Stage != stage)
                    throw new InvalidDataException("Worker returned an invalid stage response.");
                if (reply.Type == "stage-failed" && reply.State == "InvalidInput")
                    throw new WorkerStageException($"Stage '{stage}' rejected its input.");
                if (reply.Type == "stage-failed" && reply.State == "PackageGenerationUnavailable")
                    throw new WorkerStageException($"Stage '{stage}' package generation is unavailable.");
                if (reply.Type == "stage-failed" && reply.State == "ModuleFailed")
                    throw new WorkerStageException($"Stage '{stage}' module failed.");
                if (reply.Type == "stage-failed" && reply.State == "FetchOutcomeUnsupported" && kind == "fetch")
                    throw new WorkerStageException($"Stage '{stage}' requires unsupported fetch outcome callbacks; fetch was not invoked.");
                if (reply.Type != "stage-completed" || reply.StageContext is null)
                    throw new InvalidDataException("Worker returned an invalid stage response.");
                var outputEnvelope = await WorkerBatchProtocol.ReadEnvelopeAsync(_pipe, request.Token).ConfigureAwait(false);
                stagedOutputs = outputEnvelope.Payloads.Select(_ => new MemoryStream()).ToArray();
                await WorkerBatchProtocol.ReadPayloadsAsync(_pipe, stagedOutputs, outputEnvelope, request.Token).ConfigureAwait(false);
                return (outputEnvelope, stagedOutputs.Select(stream => stream.ToArray()).ToArray(), reply.StageContext);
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
            finally
            {
                if (stagedOutputs is not null)
                    foreach (var stream in stagedOutputs) await stream.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            if (activitySet) Volatile.Write(ref _activity, null);
            _requests.Release();
        }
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
            foreach (var lease in _packageLeases) lease.Dispose();
            _packageLeases.Clear();
            _journalLifetime?.Cancel();
            try
            {
                if (_journalTask is not null) await _journalTask.ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is EndOfStreamException or OperationCanceledException) { }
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
