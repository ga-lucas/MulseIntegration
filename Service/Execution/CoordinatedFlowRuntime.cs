namespace Service.Execution;

public sealed class CoordinatedFlowRuntime(IFlowRuntime inner, ProcessingCoordinator coordinator) : IFlowRuntime
{
    public IReadOnlyList<PipelineDefinition> GetConfiguredFlows() => inner.GetConfiguredFlows();

    private async Task<T> RunAsync<T>(string flowId, Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var admission = coordinator.Enter(execution: true, flowId);
        using var execution = CancellationTokenSource.CreateLinkedTokenSource(coordinator.ForcedCancellation);
        using var requestCancellation = cancellationToken.Register(() =>
        {
            if (!coordinator.IsStopping) execution.Cancel();
        });
        return await action(execution.Token).ConfigureAwait(false);
    }

    public Task<FlowExecutionResult> ExecuteAsync(string flowId, CancellationToken cancellationToken)
        => RunAsync(flowId, token => inner.ExecuteAsync(flowId, token), cancellationToken);
    public Task<FlowExecutionResult?> ReleaseDueBatchAsync(string flowId, CancellationToken cancellationToken)
        => RunAsync(flowId, token => inner.ReleaseDueBatchAsync(flowId, token), cancellationToken);
    public Task<FlowExecutionResult> ReleaseCollectedBatchAsync(string flowId, string instanceId, int expectedPayloadCount, CancellationToken cancellationToken)
        => RunAsync(flowId, token => inner.ReleaseCollectedBatchAsync(flowId, instanceId, expectedPayloadCount, token), cancellationToken);
    public Task<FlowExecutionResult?> ResumeRetryAsync(FlowRetryState retryState, CancellationToken cancellationToken)
        => RunAsync(retryState.FlowId, token => inner.ResumeRetryAsync(retryState, token), cancellationToken);
    public Task<FlowExecutionResult> RetrySourceOutcomesAsync(string flowId, CancellationToken cancellationToken)
        => RunAsync(flowId, token => inner.RetrySourceOutcomesAsync(flowId, token), cancellationToken);
    public Task<FlowExecutionResult> ReconcileNativeEffectAsync(string flowId, string instanceId, string expectedEffectId, string evidence, IntegrationBatch? output, CancellationToken cancellationToken)
        => RunAsync(flowId, token => inner.ReconcileNativeEffectAsync(flowId, instanceId, expectedEffectId, evidence, output, token), cancellationToken);
}
