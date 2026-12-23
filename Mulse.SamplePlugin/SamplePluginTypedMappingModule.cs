using Mulse.Modules;
using System.Text.Json;

namespace Mulse.SamplePlugin;

/// <summary>Use as a parsed-data transform on a complete order or a nested order value.</summary>
public sealed class SamplePluginTypedMappingModule : TypedTransformModule<SamplePluginTypedAugmentModule.OrderDocument, SamplePluginTypedAugmentModule.OrderSummary>
{
    protected override JsonSerializerOptions SerializerOptions => SamplePluginJsonContext.Default.Options;

    public override ModuleDescriptor Descriptor { get; } = new(
        "sample-plugin-typed-map", "Summarize an order (typed plugin)", ModuleKind.Transform,
        "Maps one order value to its declared summary. Works on a complete record or a selected nested order; no fetch or delivery runs.",
        recommendation: new([ModuleDataFormat.Json], [ModuleProtocol.Plugin], [ModuleCapability.Transformation]));

    protected override Task<SamplePluginTypedAugmentModule.OrderSummary?> TransformAsync(
        FlowExecutionContext context, SamplePluginTypedAugmentModule.OrderDocument input,
        ModuleStepDefinition step, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (input.Lines is null)
            throw new InvalidOperationException("The order's lines collection is required.");
        return Task.FromResult<SamplePluginTypedAugmentModule.OrderSummary?>(new(input.OrderId, input.Lines.Count,
            input.Lines.Sum(line => line.Quantity * line.UnitPrice), context.StartedAt.ToUniversalTime()));
    }
}
