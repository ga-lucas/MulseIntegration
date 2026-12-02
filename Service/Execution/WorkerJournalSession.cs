using Mulse.Persistence;

namespace Service.Execution;

// Created only by the host after it assigns an execution to an authenticated worker generation.
// A replacement must not be admitted until revocation has drained and the old worker has stopped.
internal sealed class WorkerJournalSession
{
    private readonly object _sync = new();
    private readonly IFlowExecutionJournal _journal;
    private readonly string _flowKey;
    private readonly string _executionKey;
    private readonly string _generation;
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _revoked;
    private bool _inFlight;

    public WorkerJournalSession(IFlowExecutionJournal journal, string flowId, string executionId, string generation)
    {
        ArgumentNullException.ThrowIfNull(journal);
        if (string.IsNullOrWhiteSpace(flowId) || flowId.Length > 256) throw new ArgumentException("A flow ID of at most 256 characters is required.", nameof(flowId));
        if (string.IsNullOrWhiteSpace(executionId) || executionId.Length > 256) throw new ArgumentException("An execution ID of at most 256 characters is required.", nameof(executionId));
        if (string.IsNullOrWhiteSpace(generation) || generation.Length > 64) throw new ArgumentException("A generation of at most 64 characters is required.", nameof(generation));
        _journal = journal;
        _flowKey = WorkspaceDocument.Identity(flowId);
        _executionKey = WorkspaceDocument.Identity(executionId);
        _generation = generation;
    }

    internal bool IsPersistentlyFenced => _journal is FencedWorkerExecutionJournal;

    public Task RevokeAsync()
    {
        lock (_sync)
        {
            _revoked = true;
            if (!_inFlight) _drained.TrySetResult();
            return _drained.Task;
        }
    }

    public Task EnsureAvailableAsync(string generation, string flowId, string executionId, CancellationToken cancellationToken)
        => InvokeAsync(generation, flowId, executionId, () => { _journal.EnsureAvailable(); return Task.CompletedTask; }, cancellationToken);

    public Task<bool> IsBlockedAsync(string generation, string flowId, string executionId, CancellationToken cancellationToken)
        => InvokeAsync(generation, flowId, executionId, () => _journal.IsBlockedAsync(flowId, cancellationToken), cancellationToken);

    public Task BeginAsync(string generation, PipelineDefinition pipeline, FlowExecutionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(context);
        if (string.IsNullOrWhiteSpace(pipeline.Id) || pipeline.Id.Length > 256 || WorkspaceDocument.Identity(pipeline.Id) != _flowKey)
            throw new InvalidOperationException("The pipeline does not belong to the assigned flow.");
        return InvokeAsync(generation, context.FlowId, context.ExecutionId, () => _journal.BeginAsync(pipeline, context, cancellationToken), cancellationToken);
    }

    public Task FinishAsync(string generation, FlowExecutionContext context, string state, string? detail, CancellationToken cancellationToken)
        => InvokeAsync(generation, context.FlowId, context.ExecutionId, () => _journal.FinishAsync(context, state, detail, cancellationToken), cancellationToken);

    public Task StageAsync(string generation, FlowExecutionContext context, string stage, string state, IntegrationBatch? batch,
        string? detail, CancellationToken cancellationToken, bool replaySafe = false)
        => InvokeAsync(generation, context.FlowId, context.ExecutionId, () => _journal.StageAsync(context, stage, state, batch, detail, cancellationToken, replaySafe), cancellationToken);

    public Task ValidateStageResumeAsync(string generation, FlowRetryState retry, bool replaySafeAvailable, CancellationToken cancellationToken)
        => InvokeAsync(generation, retry.FlowId, retry.ExecutionId, () => _journal.ValidateStageResumeAsync(retry, replaySafeAvailable, cancellationToken), cancellationToken);

    internal Task ValidatePrototypeDefinitionAsync(string generation, PipelineDefinition pipeline, FlowExecutionContext context, CancellationToken cancellationToken)
        => InvokeAsync(generation, context.FlowId, context.ExecutionId,
            () => FencedJournal().ValidatePrototypeDefinitionAsync(pipeline, context, cancellationToken), cancellationToken);

    internal Task<WorkerDeliveryContinuation> LoadPrototypeDeliveryContinuationAsync(string generation, string flowId, string executionId, Action<FlowRetryState> validate, CancellationToken cancellationToken)
        => InvokeAsync(generation, flowId, executionId,
            () => FencedJournal().LoadPrototypeDeliveryContinuationAsync(flowId, executionId, validate, cancellationToken), cancellationToken);

    internal Task CompletePrototypeDeliveryContinuationAsync(string generation, FlowRetryState retry, CancellationToken cancellationToken)
        => InvokeAsync(generation, retry.FlowId, retry.ExecutionId,
            () => FencedJournal().CompletePrototypeDeliveryContinuationAsync(retry, cancellationToken), cancellationToken);

    public Task<FlowDeliveryIntent> PrepareDeliveryIntentAsync(string generation, FlowExecutionContext context, string stage,
        DeliveryActionDefinition action, IntegrationBatch batch, CancellationToken cancellationToken)
        => InvokeAsync(generation, context.FlowId, context.ExecutionId, () => _journal.PrepareDeliveryIntentAsync(context, stage, action, batch, cancellationToken), cancellationToken);

    public Task DeliveryStateAsync(string generation, FlowExecutionContext context, string stage, string state, CancellationToken cancellationToken, int responseStart = 0)
        => InvokeAsync(generation, context.FlowId, context.ExecutionId, () => _journal.DeliveryStateAsync(context, stage, state, cancellationToken, responseStart), cancellationToken);

    public Task<IntegrationBatch> ClaimAsync(string generation, string channel, FlowExecutionContext context, CancellationToken cancellationToken)
        => InvokeAsync(generation, context.FlowId, context.ExecutionId, () => FencedJournal().ClaimAsync(channel, context, cancellationToken), cancellationToken);

    public Task CompleteAsync(string generation, string channel, FlowExecutionContext context, bool succeeded, CancellationToken cancellationToken)
        => InvokeAsync(generation, context.FlowId, context.ExecutionId, () => FencedJournal().CompleteAsync(context, channel, succeeded, cancellationToken), cancellationToken);

    private FencedWorkerExecutionJournal FencedJournal()
        => _journal as FencedWorkerExecutionJournal
            ?? throw new InvalidOperationException("Execution-bound inbox operations require a persisted worker assignment.");

    private async Task InvokeAsync(string generation, string flowId, string executionId, Func<Task> action, CancellationToken cancellationToken)
        => await InvokeAsync(generation, flowId, executionId, async () => { await action().ConfigureAwait(false); return true; }, cancellationToken).ConfigureAwait(false);

    private async Task<T> InvokeAsync<T>(string generation, string flowId, string executionId, Func<Task<T>> action, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (generation != _generation || string.IsNullOrWhiteSpace(flowId) || flowId.Length > 256
            || string.IsNullOrWhiteSpace(executionId) || executionId.Length > 256
            || WorkspaceDocument.Identity(flowId) != _flowKey || WorkspaceDocument.Identity(executionId) != _executionKey)
            throw new InvalidOperationException("Worker journal request does not match its assigned flow, execution and generation.");
        lock (_sync)
        {
            if (_revoked) throw new InvalidOperationException("Worker journal session has been revoked.");
            if (_inFlight) throw new InvalidOperationException("A worker journal request is already in progress.");
            _inFlight = true;
        }
        try { return await action().ConfigureAwait(false); }
        finally
        {
            lock (_sync)
            {
                _inFlight = false;
                if (_revoked) _drained.TrySetResult();
            }
        }
    }
}
