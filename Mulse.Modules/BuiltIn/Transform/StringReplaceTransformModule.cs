using System.Text.Json.Nodes;

namespace Mulse.Modules.BuiltIn.Transform;

public sealed class StringReplaceTransformModule : ITransformModule
{
    public const string ModuleId = "string-replace-transform";

    public ModuleDescriptor Descriptor { get; } = new(
        ModuleId,
        "Replace text",
        ModuleKind.Transform,
        "StringReplace(text, find, replacement): replaces every ordinal, case-sensitive occurrence. Empty find leaves the input unchanged; null values are treated as empty text.");

    public Task<JsonNode?> InvokeAsync(
        FlowExecutionContext context,
        IReadOnlyList<JsonNode?> inputs,
        ModuleStepDefinition step,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TransformValues.RequireExactly(inputs, 3, Descriptor.Id);

        var text = TransformValues.ToText(inputs[0]) ?? string.Empty;
        var search = TransformValues.ToText(inputs[1]) ?? string.Empty;
        var replacement = TransformValues.ToText(inputs[2]) ?? string.Empty;
        var result = search.Length == 0 ? text : text.Replace(search, replacement, StringComparison.Ordinal);
        return Task.FromResult<JsonNode?>(TransformValues.CreateText(result));
    }
}
