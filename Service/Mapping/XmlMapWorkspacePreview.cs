using Mulse.CompatibilityPack;
using Mulse.Modules.Execution;
using Service.Models;

namespace Service.Mapping;

public static class XmlMapWorkspacePreview
{
    public static XmlMapWorkspaceResponse Evaluate(XmlMapWorkspaceRequest request, CancellationToken cancellationToken)
    {
        var context = new FlowExecutionContext("mapping-preview", Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow);
        return InlineXmlWorkspacePreview.Evaluate(request, cancellationToken, (settings, sample, budget, token) =>
        {
            var engine = new XmlMappingEngine(settings.GetValueOrDefault("mappingJson", ""), timeProvider: null, allowStubs: false, executionContext: context);
            var output = engine.Transform(sample, 1_000_000, token);
            budget.ThrowIfStopped();
            return (output, engine.Xslt, "XML");
        });
    }
}
