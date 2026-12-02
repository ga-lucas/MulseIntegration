using Mulse.Modules.Abstractions;

namespace Service.Modules;

internal sealed class AugmentModuleInvoker(IServiceProvider services) : IAugmentModuleInvoker
{
    public async Task<IntegrationBatch> AugmentAsync(string moduleId, FlowExecutionContext context, IntegrationBatch batch,
        IReadOnlyDictionary<string, string> settings, CancellationToken cancellationToken)
    {
        var lease = await services.GetRequiredService<IModuleCatalog>().LeaseOrchestrationAugmentAsync(moduleId, cancellationToken).ConfigureAwait(false);
        return await NestedModuleWork.InvokeAsync(lease, context, module => module.AugmentAsync(context, batch, new ModuleStepDefinition
        {
            Module = moduleId, Settings = new Dictionary<string, string>(settings, StringComparer.OrdinalIgnoreCase)
        }, cancellationToken), cancellationToken).ConfigureAwait(false);
    }
}
