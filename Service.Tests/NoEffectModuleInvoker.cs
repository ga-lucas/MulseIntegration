using Mulse.Modules.Abstractions;
using Mulse.Modules.Execution;
using Mulse.Modules.Payloads;

namespace Service.Tests;

internal sealed class NoEffectModuleInvoker : IAugmentModuleInvoker, IRenderModuleInvoker
{
    public Task<IntegrationBatch> AugmentAsync(string id, FlowExecutionContext context, IntegrationBatch batch,
        IReadOnlyDictionary<string, string> settings, CancellationToken token) => throw new InvalidOperationException("No helper execution allowed.");

    public Task<IntegrationBatch> RenderAsync(string id, FlowExecutionContext context, IntegrationBatch batch,
        IReadOnlyDictionary<string, string> settings, CancellationToken token) => throw new InvalidOperationException("No helper execution allowed.");
}
