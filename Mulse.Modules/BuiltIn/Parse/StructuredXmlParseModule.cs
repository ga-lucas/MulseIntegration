using Mulse.Modules.Mapping;

namespace Mulse.Modules.BuiltIn.Parse;

public sealed class StructuredXmlParseModule : IParseModule, IReplaySafeModule
{
    public ModuleDescriptor Descriptor { get; } = new(
        "structured-xml-parse", "Parse XML as structured data", ModuleKind.Parse,
        "Parses XML as a format-aware JSON-like document tree for structured mapping. Preserves ordered XML nodes and attributes; this is not the legacy XML-to-object projection.");

    public Task<IntegrationBatch> ParseAsync(FlowExecutionContext context, IntegrationBatch batch, ModuleStepDefinition step, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var outputs = new List<IntegrationPayload>();
        foreach (var payload in batch.Payloads)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var tree = StructuredXml.ParseBytes(payload.Content, cancellationToken);
            var metadata = new Dictionary<string, string>(payload.Metadata, StringComparer.OrdinalIgnoreCase)
            {
                ["parsedBy"] = Descriptor.Id,
                ["parsedFormat"] = "StructuredXml"
            };
            outputs.Add(new IntegrationPayload(Path.ChangeExtension(payload.Name, ".json"), BinaryData.FromString(tree.ToJsonString()), "application/json", metadata));
        }
        return Task.FromResult(new IntegrationBatch(outputs));
    }
}
