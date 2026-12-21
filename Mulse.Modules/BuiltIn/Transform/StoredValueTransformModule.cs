using System.Text.Json.Nodes;

namespace Mulse.Modules.BuiltIn.Transform;

public sealed class StoredValueTransformModule : ITransformModule
{
    public const string ModuleId = "stored-value-transform";
    public const string ReferenceSetting = "reference";
    public const string ResolvedValueSetting = "resolvedValue";

    public ModuleDescriptor Descriptor { get; } = new(
        ModuleId, "Stored application value", ModuleKind.Transform,
        "Writes an explicitly selected stored application or host-allowed environment value as text. The flow host resolves it; synthetic mapping previews do not.",
        [new(ReferenceSetting, "Value name", "Name of the stored value or host-allowed environment variable to write into the output.", true)]);

    public Task<JsonNode?> InvokeAsync(FlowExecutionContext context, IReadOnlyList<JsonNode?> inputs, ModuleStepDefinition step, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TransformValues.RequireExactly(inputs, 0, ModuleId);
        ModuleSettingReader.GetRequired(step.Settings, ReferenceSetting, ModuleId);
        if (!step.Settings.TryGetValue(ResolvedValueSetting, out var value))
            throw new InvalidOperationException("Stored and environment values are unavailable in synthetic preview or without flow configuration resolution.");
        return Task.FromResult<JsonNode?>(JsonValue.Create(value));
    }
}
