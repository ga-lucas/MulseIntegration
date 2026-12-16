using Mulse.Modules.Pipeline;
using Service.Flows;
using Service.Models;

namespace Mulse.Ui.BrowserHarness;

internal sealed class BrowserHarnessFlowDesignService : IFlowDesignService
{
    public Task<FlowDesignResponse> AnalyzeAsync(AnalyzeFlowDesignRequest request, CancellationToken cancellationToken)
        => throw new NotSupportedException("Flow design analysis is outside the browser harness scope.");

    public Task<PipelineDefinition> CreateFlowAsync(CreateDesignedFlowRequest request, CancellationToken cancellationToken)
        => throw new NotSupportedException("Flow creation is outside the browser harness scope.");
}
