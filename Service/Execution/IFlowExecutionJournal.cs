namespace Service.Execution;

public sealed record FlowDeliveryIntent(Guid Id, string State);

public interface IFlowExecutionJournal
{
    void EnsureAvailable();
    Task<bool> IsBlockedAsync(string flowId, CancellationToken cancellationToken);
    Task BeginAsync(PipelineDefinition pipeline, FlowExecutionContext context, CancellationToken cancellationToken);
    Task FinishAsync(FlowExecutionContext context, string state, string? detail, CancellationToken cancellationToken);
    Task StageAsync(FlowExecutionContext context, string stage, string state, IntegrationBatch? batch, string? detail,
        CancellationToken cancellationToken, bool replaySafe = false);
    Task ValidateStageResumeAsync(FlowRetryState retry, bool replaySafeAvailable, CancellationToken cancellationToken);
    Task<FlowDeliveryIntent> PrepareDeliveryIntentAsync(FlowExecutionContext context, string stage, DeliveryActionDefinition action,
        IntegrationBatch batch, CancellationToken cancellationToken);
    Task DeliveryStateAsync(FlowExecutionContext context, string stage, string state, CancellationToken cancellationToken, int responseStart = 0);
}

internal interface IWorkerExecutionJournal : IFlowExecutionJournal
{
    Task VerifyRunningExecutionAsync(string flowId, string executionId, CancellationToken cancellationToken);
}

internal interface IFlowRetryAdmissionJournal
{
    Task BeginRetryAsync(PipelineDefinition pipeline, FlowExecutionContext context, FlowRetryState retry,
        bool replaySafeAvailable, CancellationToken cancellationToken);
}
