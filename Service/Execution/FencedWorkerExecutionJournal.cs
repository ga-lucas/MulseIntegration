namespace Service.Execution;

// The host creates or resumes the execution before assigning it. This adapter cannot begin it again.
internal sealed class FencedWorkerExecutionJournal : IFlowExecutionJournal
{
    private readonly FlowJournal _journal;
    private readonly Guid _incarnation;
    private readonly Guid _assignment;

    public FencedWorkerExecutionJournal(FlowJournal journal, Guid incarnation, Guid assignment)
    {
        ArgumentNullException.ThrowIfNull(journal);
        if (incarnation == Guid.Empty) throw new ArgumentException("A nonempty host incarnation is required.", nameof(incarnation));
        if (assignment == Guid.Empty) throw new ArgumentException("A nonempty worker assignment is required.", nameof(assignment));
        _journal = journal;
        _incarnation = incarnation;
        _assignment = assignment;
    }

    public void EnsureAvailable() => _journal.EnsureAvailable();
    public Task<bool> IsBlockedAsync(string flowId, CancellationToken cancellationToken) => _journal.IsBlockedAsync(flowId, cancellationToken);

    public Task BeginAsync(PipelineDefinition pipeline, FlowExecutionContext context, CancellationToken cancellationToken)
        => throw new InvalidOperationException("The host must begin the execution before assigning a fenced worker session.");

    public Task FinishAsync(FlowExecutionContext context, string state, string? detail, CancellationToken cancellationToken)
        => _journal.FinishForWorkerAsync(context, state, detail, _incarnation, _assignment, cancellationToken);

    public Task StageAsync(FlowExecutionContext context, string stage, string state, IntegrationBatch? batch, string? detail,
        CancellationToken cancellationToken, bool replaySafe = false)
        => _journal.StageForWorkerAsync(context, stage, state, batch, detail, _incarnation, _assignment, cancellationToken, replaySafe);

    public Task ValidateStageResumeAsync(FlowRetryState retry, bool replaySafeAvailable, CancellationToken cancellationToken)
        => _journal.ValidateStageResumeForWorkerAsync(retry, replaySafeAvailable, _incarnation, _assignment, cancellationToken);

    internal Task ValidatePrototypeDefinitionAsync(PipelineDefinition pipeline, FlowExecutionContext context, CancellationToken cancellationToken)
        => _journal.ValidatePrototypeDefinitionForWorkerAsync(pipeline, context, _incarnation, _assignment, cancellationToken);

    internal Task<WorkerDeliveryContinuation> LoadPrototypeDeliveryContinuationAsync(string flowId, string executionId, Action<FlowRetryState> validate, CancellationToken cancellationToken)
        => _journal.LoadPrototypeDeliveryContinuationAsync(flowId, executionId, _incarnation, _assignment, validate, cancellationToken);

    internal Task CompletePrototypeDeliveryContinuationAsync(FlowRetryState retry, CancellationToken cancellationToken)
        => _journal.CompletePrototypeDeliveryContinuationAsync(retry, _incarnation, _assignment, cancellationToken);

    public async Task<FlowDeliveryIntent> PrepareDeliveryIntentAsync(FlowExecutionContext context, string stage,
        DeliveryActionDefinition action, IntegrationBatch batch, CancellationToken cancellationToken)
    {
        var intent = await _journal.PrepareDeliveryIntentForWorkerAsync(context, stage, action, batch, _incarnation, _assignment, cancellationToken).ConfigureAwait(false);
        return new FlowDeliveryIntent(intent.Id, intent.State);
    }

    public Task DeliveryStateAsync(FlowExecutionContext context, string stage, string state, CancellationToken cancellationToken, int responseStart = 0)
        => _journal.DeliveryStateForWorkerAsync(context, stage, state, _incarnation, _assignment, cancellationToken, responseStart);

    public Task<IntegrationBatch> ClaimAsync(string channel, FlowExecutionContext context, CancellationToken cancellationToken)
        => _journal.ClaimForWorkerAsync(channel, context, _incarnation, _assignment, cancellationToken);

    public Task CompleteAsync(FlowExecutionContext context, string channel, bool succeeded, CancellationToken cancellationToken)
        => _journal.CompleteForWorkerAsync(context, channel, succeeded, _incarnation, _assignment, cancellationToken);
}
