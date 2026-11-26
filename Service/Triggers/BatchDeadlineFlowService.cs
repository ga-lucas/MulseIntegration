namespace Service.Triggers;

public sealed class BatchDeadlineFlowService(IFlowRuntime runtime, ILogger<BatchDeadlineFlowService> logger, ProcessingCoordinator? processing = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                foreach (var flow in (processing?.IsAccepting == false ? [] : runtime.GetConfiguredFlows()).Where(flow => flow.Enabled && flow.Migration is null
                    && flow.Augments.Any(step => step.Module.Equals("durable-batch-augment", StringComparison.OrdinalIgnoreCase)
                        || step.Module.Equals(Mulse.Modules.BuiltIn.Augment.OdxProgramAugmentModule.ModuleId, StringComparison.OrdinalIgnoreCase)
                        || step.Module.Equals(Mulse.Modules.ControlFlow.NativeFlowDefinition.ModuleId, StringComparison.OrdinalIgnoreCase))))
                {
                    stoppingToken.ThrowIfCancellationRequested();
                    if (processing?.IsAccepting == false) break;
                    try { await runtime.ReleaseDueBatchAsync(flow.Id, stoppingToken).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                    { logger.LogError(ex, "Persisted deadline check failed for flow {FlowId}; pending data is retained for review/retry.", flow.Id); }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            { logger.LogError(ex, "Deadline poll failed; the next poll will check persisted deadlines again."); }
            await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken).ConfigureAwait(false);
        }
    }
}
