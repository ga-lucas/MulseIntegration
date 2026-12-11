using Mulse.WorkerProtocol;

namespace Service.Execution;

internal sealed record WorkerSupervisorOptions(
    int MaxWorkers,
    int MaxTrackedFlows,
    TimeSpan StartupTimeout,
    TimeSpan HeartbeatInterval,
    TimeSpan HeartbeatTimeout,
    TimeSpan StopTimeout,
    TimeSpan InitialBackoff,
    TimeSpan MaxBackoff,
    TimeSpan StablePeriod,
    TimeSpan? IdleTimeout = null,
    TimeSpan? StageTimeout = null);

internal sealed record WorkerStatus(string FlowId, string State, int? ProcessId, string? Generation,
    int ConsecutiveFailures, DateTimeOffset? RetryAfter, string? Error);

internal sealed record WorkerPoolDiagnostics(int MaxWorkers, int MaxTrackedFlows, int AllocatedWorkers,
    IReadOnlyList<WorkerStatus> Workers);

internal sealed class WorkerSupervisor : IIsolatedDataStageExecutor, IHostedService, IAsyncDisposable
{
    private readonly object _sync = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string, CancellationToken, Task<IWorkerProcess>> _start;
    private readonly WorkerSupervisorOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger<WorkerSupervisor> _logger;
    private readonly CancellationTokenSource _stopping = new();
    private readonly Guid _incarnation = Guid.NewGuid();
    private int _allocated;
    private bool _closing;

    public WorkerSupervisor(WorkerSupervisorOptions options, TimeProvider clock, ILogger<WorkerSupervisor> logger,
        Func<string, CancellationToken, Task<IWorkerProcess>> start)
    {
        if (options.MaxWorkers < 1 || options.MaxTrackedFlows < options.MaxWorkers
            || options.StartupTimeout <= TimeSpan.Zero || options.HeartbeatInterval <= TimeSpan.Zero
            || options.HeartbeatTimeout <= TimeSpan.Zero || options.StopTimeout <= TimeSpan.Zero
            || options.InitialBackoff <= TimeSpan.Zero || options.MaxBackoff < options.InitialBackoff
            || options.StablePeriod <= TimeSpan.Zero || (options.IdleTimeout is { } idleTimeout && idleTimeout <= TimeSpan.Zero)
            || (options.StageTimeout is { } stageTimeout
                && (stageTimeout <= TimeSpan.Zero || stageTimeout.TotalMilliseconds > uint.MaxValue - 1)))
            throw new ArgumentOutOfRangeException(nameof(options), "Worker supervisor limits and durations must be positive and consistent.");
        _options = options;
        _clock = clock;
        _logger = logger;
        _start = start;
    }

    public IReadOnlyList<WorkerStatus> GetStatuses()
    {
        lock (_sync) return _entries.Values.Select(entry => entry.Status).ToArray();
    }

    internal WorkerPoolDiagnostics GetDiagnostics()
    {
        lock (_sync) return new(_options.MaxWorkers, _options.MaxTrackedFlows, _allocated,
            _entries.Values.Select(entry => entry.Status).ToArray());
    }

    public async Task<WorkerStatus> EnsureStartedAsync(string flowId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(flowId) || flowId.Length > 256)
            throw new ArgumentException("A flow ID of at most 256 characters is required.", nameof(flowId));
        cancellationToken.ThrowIfCancellationRequested();
        Entry entry;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            if (!_entries.TryGetValue(flowId, out entry!))
            {
                if (_entries.Count >= _options.MaxTrackedFlows) ReclaimStoppedEntry();
                if (_entries.Count >= _options.MaxTrackedFlows)
                    throw new AdmissionRejectedException("The tracked worker limit has been reached.");
                entry = new Entry(flowId);
                _entries.Add(flowId, entry);
            }
            entry.References++;
        }

        try
        {
            await entry.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (entry.Status.State != "Held" && !entry.StartupCleanupPending && entry.Worker is { HasExited: true } exited)
                {
                    _logger.LogError("Worker for flow {FlowId} exited unexpectedly.", entry.FlowId);
                    await CleanupFailedWorkerAsync(entry, exited).ConfigureAwait(false);
                }
                lock (_sync)
                {
                    ObjectDisposedException.ThrowIf(_closing, this);
                    if (entry.Status.State is "Ready" or "Running")
                    {
                        entry.LastUsedAt = _clock.GetUtcNow();
                        return entry.Status;
                    }
                    if (entry.Status.State == "Held") throw new InvalidOperationException("Worker ownership or termination is unresolved; replacement is blocked.");
                    if (entry.Status.RetryAfter is { } retry && retry > _clock.GetUtcNow())
                        throw new AdmissionRejectedException($"Worker restart is deferred until {retry:O}.");
                    if (_allocated >= _options.MaxWorkers) throw new AdmissionRejectedException("Worker capacity has been reached.");
                    _allocated++;
                    entry.Status = entry.Status with { State = "Starting", ProcessId = null, Generation = null, RetryAfter = null, Error = null };
                }
                try
                {
                    using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping.Token);
                    startup.CancelAfter(_options.StartupTimeout);
                    var worker = await _start(entry.FlowId, startup.Token).ConfigureAwait(false);
                    entry.Worker = worker;
                    lock (_sync)
                    {
                        entry.ReadyAt = _clock.GetUtcNow();
                        entry.LastUsedAt = entry.ReadyAt;
                        entry.Status = entry.Status with { State = "Ready", ProcessId = worker.ProcessId, Generation = worker.Generation };
                    }
                    entry.Monitor = MonitorAsync(entry, worker);
                    return entry.Status;
                }
                catch (Exception exception)
                {
                    lock (_sync)
                    {
                        if (exception is WorkerCleanupException cleanup)
                        {
                            entry.Worker = cleanup.RetainedWorker;
                            entry.StartupCleanupPending = cleanup.RetainedWorker is not null;
                            entry.Status = entry.Status with { State = "Held", ProcessId = cleanup.RetainedWorker?.ProcessId,
                                Generation = cleanup.RetainedWorker?.Generation, Error = "Worker termination could not be confirmed." };
                        }
                        else
                        {
                            _allocated--;
                            if (exception is OperationCanceledException && (cancellationToken.IsCancellationRequested || _stopping.IsCancellationRequested))
                                entry.Status = entry.Status with { State = "Stopped", Error = "Worker startup was cancelled." };
                            else SetBackoff(entry, "Worker startup failed.");
                        }
                    }
                    if (exception is not OperationCanceledException || (!cancellationToken.IsCancellationRequested && !_stopping.IsCancellationRequested))
                        _logger.LogError(exception, "Worker startup failed for flow {FlowId}.", entry.FlowId);
                    throw;
                }
            }
            finally { entry.Gate.Release(); }
        }
        finally { ReleaseReference(entry); }
    }

    public Task<IntegrationBatch> ParseAsync(FlowExecutionContext context, string stageId, ModuleStepDefinition step,
        IntegrationBatch batch, CancellationToken cancellationToken)
        => ExecuteDataStageAsync(context, stageId, step, batch, render: false, cancellationToken);

    public Task<IntegrationBatch> RenderAsync(FlowExecutionContext context, string stageId, ModuleStepDefinition step,
        IntegrationBatch batch, CancellationToken cancellationToken)
        => ExecuteDataStageAsync(context, stageId, step, batch, render: true, cancellationToken);

    private async Task<IntegrationBatch> ExecuteDataStageAsync(FlowExecutionContext context, string stageId, ModuleStepDefinition step,
        IntegrationBatch batch, bool render, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(stageId);
        ArgumentNullException.ThrowIfNull(step);
        ArgumentNullException.ThrowIfNull(batch);
        var supported = render
            ? WorkerStageModules.SupportsRender(step.Module)
            : WorkerStageModules.SupportsParse(step.Module);
        if (!supported) throw new NotSupportedException($"The isolated worker does not support {(render ? "render" : "parse")} module '{step.Module}'.");

        var envelope = new WorkerBatchEnvelope(batch.Payloads.Select(payload =>
            new WorkerPayloadDescriptor(payload.Name, payload.ContentType, payload.Content.Length,
                new Dictionary<string, string>(payload.Metadata, StringComparer.OrdinalIgnoreCase))).ToArray());
        WorkerBatchProtocol.ValidateEnvelope(envelope);

        await EnsureStartedAsync(context.FlowId, cancellationToken).ConfigureAwait(false);
        Entry? entry;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            _entries.TryGetValue(context.FlowId, out entry);
            if (entry is not null) entry.References++;
        }
        if (entry is null) throw new InvalidOperationException("The worker stopped before the data stage was admitted.");

        try
        {
            await entry.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                WorkerProcess worker;
                lock (_sync)
                {
                    ObjectDisposedException.ThrowIf(_closing, this);
                    if (entry.Status.State != "Ready" || entry.Worker is not WorkerProcess readyWorker)
                        throw new InvalidOperationException("The isolated worker is not ready for a stage invocation.");
                    worker = readyWorker;
                }

                using var stageDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping.Token);
                Stream[] inputs = [];
                Stream[] outputs = [];
                var invocationStarted = false;
                try
                {
                    inputs = batch.Payloads.Select(payload => (Stream)payload.Content.ToStream()).ToArray();
                    outputs = render ? [] : batch.Payloads.Select(_ => (Stream)new MemoryStream()).ToArray();
                    lock (_sync)
                    {
                        ObjectDisposedException.ThrowIf(_closing, this);
                        if (entry.Status.State != "Ready" || !ReferenceEquals(entry.Worker, worker) || worker.HasExited)
                            throw new InvalidOperationException("The isolated worker stopped before its data stage was admitted.");
                        entry.LastUsedAt = _clock.GetUtcNow();
                        entry.Status = entry.Status with { State = "Running" };
                    }
                    if (_options.StageTimeout is { } timeout) stageDeadline.CancelAfter(timeout);
                    IntegrationBatch result;
                    invocationStarted = true;
                    if (render)
                    {
                        var rendered = await worker.InvokeRenderStageAsync(context.ExecutionId, context.StartedAt, stageId,
                            step.Module, step.Settings, envelope, inputs, stageDeadline.Token).ConfigureAwait(false);
                        result = new IntegrationBatch(rendered.Envelope.Payloads.Select((payload, index) =>
                            new IntegrationPayload(payload.Name, BinaryData.FromBytes(rendered.Payloads[index]), payload.ContentType,
                                new Dictionary<string, string>(payload.Metadata, StringComparer.OrdinalIgnoreCase))).ToArray());
                    }
                    else
                    {
                        var outputEnvelope = await worker.InvokeParseStageAsync(context.ExecutionId, context.StartedAt, stageId,
                            step.Module, step.Settings, envelope, inputs, outputs, stageDeadline.Token).ConfigureAwait(false);
                        result = new IntegrationBatch(outputEnvelope.Payloads.Select((payload, index) =>
                        {
                            outputs[index].Position = 0;
                            return new IntegrationPayload(payload.Name, BinaryData.FromStream(outputs[index]), payload.ContentType,
                                new Dictionary<string, string>(payload.Metadata, StringComparer.OrdinalIgnoreCase));
                        }).ToArray());
                    }
                    lock (_sync)
                    {
                        if (ReferenceEquals(entry.Worker, worker) && entry.Status.State == "Running")
                        {
                            entry.LastUsedAt = _clock.GetUtcNow();
                            entry.Status = entry.Status with { State = "Ready" };
                        }
                    }
                    return result;
                }
                catch (OperationCanceledException exception) when (stageDeadline.IsCancellationRequested
                    && !cancellationToken.IsCancellationRequested && !_stopping.IsCancellationRequested)
                {
                    await CleanupFailedWorkerAsync(entry, worker).ConfigureAwait(false);
                    throw new TimeoutException($"Isolated stage '{stageId}' exceeded its {_options.StageTimeout} execution deadline; the worker was stopped.", exception);
                }
                catch (WorkerStageException)
                {
                    lock (_sync)
                    {
                        if (ReferenceEquals(entry.Worker, worker) && entry.Status.State == "Running")
                        {
                            entry.LastUsedAt = _clock.GetUtcNow();
                            entry.Status = entry.Status with { State = "Ready" };
                        }
                    }
                    throw;
                }
                catch
                {
                    if (invocationStarted) await CleanupFailedWorkerAsync(entry, worker).ConfigureAwait(false);
                    throw;
                }
                finally
                {
                    foreach (var stream in inputs) await stream.DisposeAsync().ConfigureAwait(false);
                    foreach (var stream in outputs) await stream.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally { entry.Gate.Release(); }
        }
        finally { ReleaseReference(entry); }
    }

    public async Task StopAsync(string flowId, CancellationToken cancellationToken)
    {
        Entry? entry;
        lock (_sync)
        {
            _entries.TryGetValue(flowId, out entry);
            if (entry is not null) entry.References++;
        }
        if (entry is null) throw new KeyNotFoundException($"No worker is tracked for flow '{flowId}'.");
        try { await StopEntryAsync(entry, cancellationToken).ConfigureAwait(false); }
        finally { ReleaseReference(entry); }
    }

    public async Task<WorkerStatus> ReconcileHeldWorkerAsync(string flowId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(flowId);
        Entry? entry;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            _entries.TryGetValue(flowId, out entry);
            if (entry is not null) entry.References++;
        }
        if (entry is null) throw new KeyNotFoundException($"No worker is tracked for flow '{flowId}'.");
        try
        {
            await StopEntryAsync(entry, cancellationToken, requireHeld: true).ConfigureAwait(false);
            lock (_sync) return entry.Status;
        }
        finally { ReleaseReference(entry); }
    }

    public async Task<WorkerJournalSession> AssignJournalAsync(string flowId, string generation, string executionId,
        IWorkerExecutionJournal journal, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(journal);
        Entry? entry;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            _entries.TryGetValue(flowId, out entry);
            if (entry is not null) entry.References++;
        }
        if (entry is null) throw new InvalidOperationException("No worker is tracked for the requested flow.");
        try
        {
            await entry.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                lock (_sync)
                {
                    ObjectDisposedException.ThrowIf(_closing, this);
                    if (entry.Status.State != "Ready" || entry.Worker is null || entry.Worker.HasExited || entry.Worker.Generation != generation)
                        throw new InvalidOperationException("The requested worker generation is not ready.");
                    if (entry.JournalSession is not null) throw new InvalidOperationException("The worker already has an assigned journal session.");
                }
                await journal.VerifyRunningExecutionAsync(entry.FlowId, executionId, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                lock (_sync)
                {
                    ObjectDisposedException.ThrowIf(_closing, this);
                    if (entry.Status.State != "Ready" || entry.Worker is null || entry.Worker.HasExited || entry.Worker.Generation != generation)
                        throw new InvalidOperationException("The requested worker generation is not ready.");
                    return entry.JournalSession = new WorkerJournalSession(journal, entry.FlowId, executionId, generation);
                }
            }
            finally { entry.Gate.Release(); }
        }
        finally { ReleaseReference(entry); }
    }

    public Task<WorkerJournalSession> AssignFencedJournalAsync(string flowId, string generation, string executionId,
        FlowJournal journal, CancellationToken cancellationToken)
        => AssignFencedJournalCoreAsync(flowId, generation, executionId, journal,
            token => journal.AssignWorkerAsync(flowId, executionId, _incarnation, token), cancellationToken);

    public Task<WorkerJournalSession> BeginFencedExecutionAsync(string flowId, string generation, PipelineDefinition pipeline,
        FlowExecutionContext context, FlowJournal journal, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(context);
        if (string.IsNullOrWhiteSpace(flowId) || !flowId.Equals(context.FlowId, StringComparison.OrdinalIgnoreCase)
            || !flowId.Equals(pipeline.Id, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The worker, execution and pipeline must belong to the same flow.", nameof(flowId));
        return AssignFencedJournalCoreAsync(flowId, generation, context.ExecutionId, journal,
            token => journal.BeginAndAssignWorkerAsync(pipeline, context, _incarnation, token), cancellationToken);
    }

    // The host must pin the retry's module generation and check its replay-safe capability before admission.
    public Task<WorkerJournalSession> ResumeFencedExecutionAsync(string flowId, string generation, FlowRetryState retry,
        bool replaySafeAvailable, FlowJournal journal, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(retry);
        if (string.IsNullOrWhiteSpace(flowId) || !flowId.Equals(retry.FlowId, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The worker and retry must belong to the same flow.", nameof(flowId));
        return AssignFencedJournalCoreAsync(flowId, generation, retry.ExecutionId, journal,
            token => journal.ResumeAndAssignWorkerAsync(retry, replaySafeAvailable, _incarnation, token), cancellationToken);
    }

    public Task<WorkerJournalSession> ResumeParseRetryAsync(string flowId, string generation, FlowRetryState retry,
        bool replaySafeAvailable, FlowJournal journal, CancellationToken cancellationToken)
    {
        WorkerParseRetryAdmission.Validate(retry);
        return ResumeFencedExecutionAsync(flowId, generation, retry, replaySafeAvailable, journal, cancellationToken);
    }

    private async Task<WorkerJournalSession> AssignFencedJournalCoreAsync(string flowId, string generation, string executionId,
        FlowJournal journal, Func<CancellationToken, Task<Guid>> assign, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(journal);
        if (string.IsNullOrWhiteSpace(executionId) || executionId.Length > 256)
            throw new ArgumentException("An execution ID of at most 256 characters is required.", nameof(executionId));
        if (string.IsNullOrWhiteSpace(generation) || generation.Length > 64)
            throw new ArgumentException("A generation of at most 64 characters is required.", nameof(generation));
        Entry? entry;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            _entries.TryGetValue(flowId, out entry);
            if (entry is not null) entry.References++;
        }
        if (entry is null) throw new InvalidOperationException("No worker is tracked for the requested flow.");
        try
        {
            await entry.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                lock (_sync)
                {
                    ObjectDisposedException.ThrowIf(_closing, this);
                    if (entry.Status.State != "Ready" || entry.Worker is null || entry.Worker.HasExited || entry.Worker.Generation != generation)
                        throw new InvalidOperationException("The requested worker generation is not ready.");
                    if (entry.JournalSession is not null) throw new InvalidOperationException("The worker already has an assigned journal session.");
                }
                cancellationToken.ThrowIfCancellationRequested();
                entry.AssignmentUncertain = true;
                Guid assignment;
                try
                {
                    assignment = await assign(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    lock (_sync) entry.Status = entry.Status with { State = "Held", Error = "Assignment outcome is unresolved; stop the worker and inspect persisted ownership." };
                    _logger.LogError(exception, "Worker assignment for flow {FlowId} execution {ExecutionId} failed or was not acknowledged; replacement remains blocked.", entry.FlowId, executionId);
                    throw;
                }
                entry.Assignment = new(journal, executionId, _incarnation, assignment);
                entry.AssignmentUncertain = false;
                entry.JournalSession = new WorkerJournalSession(new FencedWorkerExecutionJournal(journal, _incarnation, assignment), entry.FlowId, executionId, generation);
                bool closing;
                lock (_sync)
                {
                    entry.Status = entry.Status with { State = "Running" };
                    closing = _closing;
                }
                if (cancellationToken.IsCancellationRequested || closing || entry.Worker!.HasExited)
                {
                    await CleanupFailedWorkerAsync(entry, entry.Worker).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (closing) throw new ObjectDisposedException(nameof(WorkerSupervisor));
                    throw new InvalidOperationException("The worker exited during assignment; execution recovery was initiated.");
                }
                return entry.JournalSession;
            }
            finally { entry.Gate.Release(); }
        }
        finally { ReleaseReference(entry); }
    }

    public async Task ConnectFencedJournalAsync(string flowId, string generation, WorkerJournalSession session, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        Entry? entry;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            _entries.TryGetValue(flowId, out entry);
            if (entry is not null) entry.References++;
        }
        if (entry is null) throw new InvalidOperationException("No worker is tracked for the requested flow.");
        try
        {
            await entry.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                lock (_sync)
                {
                    ObjectDisposedException.ThrowIf(_closing, this);
                    if (entry.Status.State != "Running" || entry.Assignment is null || !ReferenceEquals(entry.JournalSession, session)
                        || entry.Worker is not WorkerProcess || entry.Worker.Generation != generation || entry.Worker.HasExited)
                        throw new InvalidOperationException("The fenced session is not assigned to a running worker generation.");
                    if (entry.JournalConnected) throw new InvalidOperationException("The worker journal is already connected.");
                }
                cancellationToken.ThrowIfCancellationRequested();
                var worker = (WorkerProcess)entry.Worker!;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping.Token);
                timeout.CancelAfter(_options.StartupTimeout);
                var token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
                var server = new WorkerJournalRpcServer(session, token);
                try
                {
                    await worker.ConnectJournalAsync(entry.Assignment!.ExecutionId, token, server.ServeAsync, timeout.Token).ConfigureAwait(false);
                    timeout.Token.ThrowIfCancellationRequested();
                    lock (_sync) ObjectDisposedException.ThrowIf(_closing, this);
                    if (worker.HasExited) throw new InvalidOperationException("The worker exited during journal connection.");
                    entry.JournalConnected = true;
                }
                catch
                {
                    await CleanupFailedWorkerAsync(entry, worker).ConfigureAwait(false);
                    throw;
                }
            }
            finally { entry.Gate.Release(); }
        }
        finally { ReleaseReference(entry); }
    }

    public async Task ReleaseJournalAsync(string flowId, string generation, WorkerJournalSession session, CancellationToken cancellationToken)
    {
        Entry? entry;
        lock (_sync)
        {
            _entries.TryGetValue(flowId, out entry);
            if (entry is not null) entry.References++;
        }
        if (entry is null) throw new InvalidOperationException("No worker is tracked for the requested flow.");
        try
        {
            await entry.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (entry.Worker?.Generation != generation || !ReferenceEquals(entry.JournalSession, session))
                    throw new InvalidOperationException("The journal session does not belong to this worker generation.");
                if (entry.Assignment is not null)
                    throw new InvalidOperationException("A fenced session can only be released after its worker has stopped; stop the worker instead.");
                lock (_sync) entry.Status = entry.Status with { State = "Draining" };
                await session.RevokeAsync().ConfigureAwait(false);
                entry.JournalSession = null;
                lock (_sync) entry.Status = entry.Status with { State = "Ready" };
            }
            finally { entry.Gate.Release(); }
        }
        finally { ReleaseReference(entry); }
    }

    private void ReclaimStoppedEntry()
    {
        var entry = _entries.Values.FirstOrDefault(candidate => candidate.References == 0
            && candidate.Status.State == "Stopped" && candidate.Status.ConsecutiveFailures == 0
            && candidate.Worker is null && candidate.JournalSession is null
            && (candidate.Monitor is null || candidate.Monitor.IsCompletedSuccessfully));
        if (entry is not null) _entries.Remove(entry.FlowId);
    }

    private void ReleaseReference(Entry entry)
    {
        lock (_sync) entry.References--;
    }

    private async Task MonitorAsync(Entry entry, IWorkerProcess worker)
    {
        try
        {
            while (true)
            {
                await Task.Delay(_options.HeartbeatInterval, _clock, _stopping.Token).ConfigureAwait(false);
                var idleBefore = DateTimeOffset.MinValue;
                var retireForIdle = false;
                await entry.Gate.WaitAsync(_stopping.Token).ConfigureAwait(false);
                try
                {
                    if (!ReferenceEquals(entry.Worker, worker)) return;
                    lock (_sync)
                    {
                        if (entry.Status.State == "Held") return;
                        if (_options.IdleTimeout is { } idleTimeout && entry.Status.State == "Ready"
                            && entry.References == 0 && entry.Assignment is null && entry.JournalSession is null)
                        {
                            idleBefore = _clock.GetUtcNow() - idleTimeout;
                            retireForIdle = entry.LastUsedAt <= idleBefore;
                        }
                    }
                    if (!retireForIdle)
                    {
                        try
                        {
                            if (worker.HasExited) throw new InvalidOperationException("Worker exited unexpectedly.");
                            using var timeout = new CancellationTokenSource(_options.HeartbeatTimeout);
                            await worker.PingAsync(timeout.Token).ConfigureAwait(false);
                            lock (_sync)
                            {
                                if (_clock.GetUtcNow() - entry.ReadyAt >= _options.StablePeriod && entry.Status.ConsecutiveFailures != 0)
                                    entry.Status = entry.Status with { ConsecutiveFailures = 0 };
                            }
                        }
                        catch (Exception exception)
                        {
                            _logger.LogError(exception, "Worker for flow {FlowId} failed its liveness check.", entry.FlowId);
                            await CleanupFailedWorkerAsync(entry, worker).ConfigureAwait(false);
                            return;
                        }
                    }
                }
                finally { entry.Gate.Release(); }

                if (retireForIdle)
                {
                    try { await StopEntryAsync(entry, _stopping.Token, idleBefore).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { throw; }
                    catch (Exception exception)
                    {
                        _logger.LogError(exception, "Idle worker retirement failed for flow {FlowId}.", entry.FlowId);
                        return;
                    }
                    if (!ReferenceEquals(entry.Worker, worker)) return;
                }
            }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
    }

    private async Task CleanupFailedWorkerAsync(Entry entry, IWorkerProcess worker)
    {
        lock (_sync) entry.Status = entry.Status with { State = "Draining", Error = "Worker failed; host operations are being drained." };
        var drained = entry.JournalSession?.RevokeAsync() ?? Task.CompletedTask;
        try
        {
            await worker.DisposeAsync().ConfigureAwait(false);
            await drained.ConfigureAwait(false);
            await ReconcileStoppedEntryAsync(entry).ConfigureAwait(false);
            lock (_sync) SetBackoff(entry, "Worker exited or failed its liveness check.");
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Worker cleanup or ownership reconciliation failed for flow {FlowId}; replacement remains blocked.", entry.FlowId);
            lock (_sync) entry.Status = entry.Status with { State = "Held", Error = "Worker cleanup or ownership reconciliation is unresolved; inspect persisted state." };
        }
    }

    private async Task StopEntryAsync(Entry entry, CancellationToken cancellationToken, DateTimeOffset? idleBefore = null,
        bool requireHeld = false)
    {
        await entry.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (requireHeld)
            {
                lock (_sync)
                {
                    ObjectDisposedException.ThrowIf(_closing, this);
                    if (entry.Status.State != "Held")
                        throw new InvalidOperationException("Only a held worker can be reconciled.");
                    if (entry.Worker is null)
                        throw new FlowDurabilityException("No retained worker process is available; inspect persisted ownership before manual recovery.");
                }
            }
            if (idleBefore is { } cutoff)
            {
                lock (_sync)
                {
                    if (entry.References != 0 || entry.Status.State != "Ready" || entry.Assignment is not null
                        || entry.JournalSession is not null || entry.LastUsedAt > cutoff)
                        return;
                }
            }
            var worker = entry.Worker;
            if (worker is null)
            {
                lock (_sync)
                {
                    if (entry.Status.State == "Held") throw new InvalidOperationException("Worker ownership or termination is unresolved; replacement remains blocked.");
                    if (entry.Status.State != "Backoff") entry.Status = entry.Status with { State = "Stopped" };
                }
                return;
            }
            lock (_sync) entry.Status = entry.Status with { State = "Stopping" };
            var drained = entry.JournalSession?.RevokeAsync() ?? Task.CompletedTask;
            Exception? stopFailure = null;
            if (!entry.StartupCleanupPending && !worker.HasExited)
            {
                try { await worker.StopAsync(_options.StopTimeout, cancellationToken).ConfigureAwait(false); }
                catch (Exception exception) { stopFailure = exception; }
            }
            try
            {
                await worker.DisposeAsync().ConfigureAwait(false);
                lock (_sync) entry.Status = entry.Status with { State = "Draining" };
                await drained.ConfigureAwait(false);
                await ReconcileStoppedEntryAsync(entry).ConfigureAwait(false);
                lock (_sync)
                {
                    if (entry.StartupCleanupPending)
                    {
                        entry.StartupCleanupPending = false;
                        SetBackoff(entry, "Worker startup failed.");
                    }
                    else
                    {
                        entry.Status = entry.Status with
                        {
                            State = "Stopped",
                            ProcessId = null,
                            Generation = null,
                            RetryAfter = null,
                            Error = stopFailure is null || requireHeld ? null : "Worker did not stop gracefully."
                        };
                    }
                }
            }
            catch (Exception exception)
            {
                lock (_sync) entry.Status = entry.Status with { State = "Held", Error = "Worker cleanup or ownership reconciliation is unresolved; inspect persisted state." };
                throw new WorkerCleanupException("Worker cleanup or ownership reconciliation failed; replacement remains blocked.",
                    stopFailure is null ? exception : new AggregateException(stopFailure, exception));
            }
            if (stopFailure is not null && !requireHeld)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(stopFailure).Throw();
        }
        finally { entry.Gate.Release(); }
    }

    private async Task ReconcileStoppedEntryAsync(Entry entry)
    {
        if (entry.AssignmentUncertain)
            throw new FlowDurabilityException("The worker assignment outcome is unresolved; inspect persisted ownership before recovery.");
        if (entry.Assignment is { } assignment)
        {
            await assignment.Journal.ReconcileStoppedWorkerAsync(entry.FlowId, assignment.ExecutionId,
                assignment.Incarnation, assignment.Id, CancellationToken.None).ConfigureAwait(false);
            entry.Assignment = null;
        }
        entry.JournalSession = null;
        entry.JournalConnected = false;
        entry.Worker = null;
        lock (_sync) { _allocated--; entry.Status = entry.Status with { ProcessId = null, Generation = null }; }
    }

    private void SetBackoff(Entry entry, string error)
    {
        var failures = entry.Status.ConsecutiveFailures == int.MaxValue ? int.MaxValue : entry.Status.ConsecutiveFailures + 1;
        var exponent = Math.Min(failures - 1, 30);
        var ticks = Math.Min((double)_options.InitialBackoff.Ticks * Math.Pow(2, exponent), _options.MaxBackoff.Ticks);
        entry.Status = entry.Status with
        {
            State = "Backoff",
            ProcessId = null,
            Generation = null,
            ConsecutiveFailures = failures,
            RetryAfter = _clock.GetUtcNow().AddTicks((long)ticks),
            Error = error
        };
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => DisposeAsync().AsTask();

    public async ValueTask DisposeAsync()
    {
        Entry[] entries;
        lock (_sync)
        {
            _closing = true;
            entries = _entries.Values.ToArray();
        }
        _stopping.Cancel();
        var tasks = entries.Select(entry => StopEntryAsync(entry, CancellationToken.None)).ToArray();
        try { await Task.WhenAll(tasks).ConfigureAwait(false); }
        finally { await Task.WhenAll(entries.Select(entry => entry.Monitor ?? Task.CompletedTask)).ConfigureAwait(false); }
    }

    private sealed record DurableAssignment(FlowJournal Journal, string ExecutionId, Guid Incarnation, Guid Id);

    private sealed class Entry(string flowId)
    {
        public string FlowId { get; } = flowId;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public int References { get; set; }
        public IWorkerProcess? Worker { get; set; }
        public bool StartupCleanupPending { get; set; }
        public WorkerJournalSession? JournalSession { get; set; }
        public bool JournalConnected { get; set; }
        public bool AssignmentUncertain { get; set; }
        public DurableAssignment? Assignment { get; set; }
        public Task? Monitor { get; set; }
        public DateTimeOffset ReadyAt { get; set; }
        public DateTimeOffset LastUsedAt { get; set; }
        public WorkerStatus Status { get; set; } = new(flowId, "Stopped", null, null, 0, null, null);
    }
}
