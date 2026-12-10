using Mulse.Modules.Execution;
using Mulse.Modules.Payloads;
using Mulse.Modules.Pipeline;

namespace Service.Execution;

/// <summary>Executes supported data-only parse and render modules outside the service process.</summary>
public interface IIsolatedDataStageExecutor
{
    Task<IntegrationBatch> ParseAsync(FlowExecutionContext context, string stageId, ModuleStepDefinition step,
        IntegrationBatch batch, CancellationToken cancellationToken);

    Task<IntegrationBatch> RenderAsync(FlowExecutionContext context, string stageId, ModuleStepDefinition step,
        IntegrationBatch batch, CancellationToken cancellationToken);
}
