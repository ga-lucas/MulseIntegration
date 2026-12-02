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
    TimeSpan StablePeriod);

internal sealed record WorkerStatus(string FlowId, string State, int? ProcessId, string? Generation,
    int ConsecutiveFailures, DateTimeOffset? RetryAfter, string? Error, string? ActiveOperation = null,
    string? ActiveExecutionId = null, string? ActiveStage = null, DateTimeOffset? StageStartedAtUtc = null);

internal sealed class WorkerSupervisor : IAsyncDisposable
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
            || options.StablePeriod <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "Worker supervisor limits and durations must be positive and consistent.");
        _options = options;
        _clock = clock;
        _logger = logger;
        _start = start;
    }

    public IReadOnlyList<WorkerStatus> GetStatuses()
    {
        lock (_sync) return _entries.Values.Select(entry =>
        {
            var activity = (entry.Worker as WorkerProcess)?.Activity;
            return entry.Status with
            {
                ActiveOperation = activity?.Operation,
                ActiveExecutionId = activity?.ExecutionId,
                ActiveStage = activity?.Stage,
                StageStartedAtUtc = activity?.StartedAtUtc
            };
        }).ToArray();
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
                    if (entry.Status.State is "Ready" or "Running") return entry.Status;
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
    {
        ArgumentNullException.ThrowIfNull(journal);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromException<WorkerJournalSession>(new FlowDurabilityException(
            "Worker takeover of an existing execution is unsupported; the current owner has not been drained."));
    }

    public Task<WorkerJournalSession> BeginFencedExecutionAsync(string flowId, string generation, PipelineDefinition pipeline,
        FlowExecutionContext context, FlowJournal journal, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(journal);
        if (!string.Equals(flowId, context.FlowId, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The worker flow must match the execution flow.", nameof(flowId));
        return AssignFencedCoreAsync(flowId, generation, context.ExecutionId, journal, freshExecution: true,
            (incarnation, ct) => journal.BeginWorkerExecutionAsync(pipeline, context, incarnation, ct), cancellationToken);
    }

    private async Task<WorkerJournalSession> AssignFencedCoreAsync(string flowId, string generation, string executionId,
        FlowJournal journal, bool freshExecution, Func<Guid, CancellationToken, Task<Guid>> assign, CancellationToken cancellationToken)
    {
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
                    assignment = await assign(_incarnation, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    lock (_sync) entry.Status = entry.Status with { State = "Held", Error = "Assignment outcome is unresolved; stop the worker and inspect persisted ownership." };
                    _logger.LogError(exception, "Worker assignment for flow {FlowId} execution {ExecutionId} failed or was not acknowledged; replacement remains blocked.", entry.FlowId, executionId);
                    throw;
                }
                entry.Assignment = new(journal, executionId, _incarnation, assignment, freshExecution);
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
                var assignment = entry.Assignment!;
                try
                {
                    await worker.ConnectFencedJournalAsync(assignment.ExecutionId, token, server.ServeAsync,
                        (pipeline, context, ct) => assignment.FreshExecution
                            ? session.ValidatePrototypeDefinitionAsync(generation, pipeline, context, ct)
                            : Task.FromException(new InvalidOperationException("The diagnostic runner requires an atomically created worker execution; transfer from an existing execution is unsupported.")),
                        (continuationFlow, executionId, validate, ct) => session.LoadPrototypeDeliveryContinuationAsync(generation, continuationFlow, executionId, validate, ct),
                        (retry, ct) => session.CompletePrototypeDeliveryContinuationAsync(generation, retry, ct),
                        timeout.Token).ConfigureAwait(false);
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
                await entry.Gate.WaitAsync(_stopping.Token).ConfigureAwait(false);
                try
                {
                    if (!ReferenceEquals(entry.Worker, worker)) return;
                    try
                    {
                        if (worker.HasExited) throw new InvalidOperationException("Worker exited unexpectedly.");
                        using var timeout = new CancellationTokenSource(_options.HeartbeatTimeout);
                        var responded = worker is WorkerProcess process
                            ? await process.PingIfIdleAsync(timeout.Token).ConfigureAwait(false)
                            : await PingAsync(worker, timeout.Token).ConfigureAwait(false);
                        if (responded)
                        {
                            lock (_sync)
                            {
                                if (_clock.GetUtcNow() - entry.ReadyAt >= _options.StablePeriod && entry.Status.ConsecutiveFailures != 0)
                                    entry.Status = entry.Status with { ConsecutiveFailures = 0 };
                            }
                        }
                    }
                    catch (Exception exception)
                    {
                        if (exception is WorkerJournalChannelException)
                            _logger.LogError(exception, "Worker journal channel failed for flow {FlowId}; the in-flight host operation may have an unknown outcome.", entry.FlowId);
                        else
                            _logger.LogError(exception, "Worker for flow {FlowId} failed its liveness check.", entry.FlowId);
                        await CleanupFailedWorkerAsync(entry, worker).ConfigureAwait(false);
                        return;
                    }
                }
                finally { entry.Gate.Release(); }
            }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
    }

    private static async Task<bool> PingAsync(IWorkerProcess worker, CancellationToken cancellationToken)
    {
        await worker.PingAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task CleanupFailedWorkerAsync(Entry entry, IWorkerProcess worker)
    {
        lock (_sync) entry.Status = entry.Status with { State = "Draining", Error = "Worker failed; host operations are being drained." };
        var drained = entry.JournalSession?.RevokeAsync() ?? Task.CompletedTask;
        try
        {
            try { await worker.DisposeAsync().ConfigureAwait(false); }
            catch (IOException exception) when (worker is WorkerProcess { CleanupCompleted: true })
            {
                _logger.LogError(exception, "Worker journal channel failed for flow {FlowId}; its last operation may have an unknown outcome.", entry.FlowId);
            }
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

    private async Task StopEntryAsync(Entry entry, CancellationToken cancellationToken)
    {
        await entry.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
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
                try { await worker.DisposeAsync().ConfigureAwait(false); }
                catch (IOException exception) when (worker is WorkerProcess { CleanupCompleted: true })
                {
                    _logger.LogError(exception, "Worker journal channel failed for flow {FlowId}; its last operation may have an unknown outcome.", entry.FlowId);
                    stopFailure = stopFailure is null ? exception : new AggregateException(stopFailure, exception);
                }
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
                            Error = stopFailure is null ? null : "Worker did not stop gracefully."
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
            if (stopFailure is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(stopFailure).Throw();
        }
        finally { entry.Gate.Release(); }
    }

    private async Task ReconcileStoppedEntryAsync(Entry entry)
    {
        entry.JournalSession = null;
        entry.JournalConnected = false;
        entry.Worker = null;
        lock (_sync) { _allocated--; entry.Status = entry.Status with { ProcessId = null, Generation = null }; }
        if (entry.AssignmentUncertain)
            throw new FlowDurabilityException("The worker assignment outcome is unresolved; inspect persisted ownership before recovery.");
        if (entry.Assignment is { } assignment)
        {
            await assignment.Journal.ReconcileStoppedWorkerAsync(entry.FlowId, assignment.ExecutionId,
                assignment.Incarnation, assignment.Id, CancellationToken.None).ConfigureAwait(false);
            entry.Assignment = null;
        }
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

    private sealed record DurableAssignment(FlowJournal Journal, string ExecutionId, Guid Incarnation, Guid Id, bool FreshExecution);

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
        public WorkerStatus Status { get; set; } = new(flowId, "Stopped", null, null, 0, null, null);
    }
}
