using System.Text.Json;
using System.Text.Json.Nodes;
using Mulse.Modules.Mapping;

namespace Mulse.Modules.BuiltIn.Render;

public sealed class StructuredXmlRenderModule : IRenderModule, IReplaySafeModule
{
    public ModuleDescriptor Descriptor { get; } = new(
        "structured-xml-render", "Render structured data as XML", ModuleKind.Render,
        "Renders exactly one format-aware structured XML document per payload. Does not interpret ordinary JSON objects as XML.",
        [new("documentPath", "Structured document path", "Optional JSON Pointer relative to the document or single mapped record; for example /document. A top-level result array must contain exactly one record.", false)]);

    public Task<IntegrationBatch> RenderAsync(FlowExecutionContext context, IntegrationBatch batch, ModuleStepDefinition step, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = ModuleSettingReader.GetOptional(step.Settings, "documentPath") ?? string.Empty;
        var outputs = new List<IntegrationPayload>();
        foreach (var payload in batch.Payloads)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var text = payload.GetText();
            if (text.Length > ParsedDataMapping.MaxCharacters)
                throw new ArgumentException($"Structured XML payload exceeds {ParsedDataMapping.MaxCharacters} characters.");
            JsonNode? data;
            try { data = JsonNode.Parse(text); }
            catch (JsonException ex) { throw new ArgumentException($"Invalid structured XML JSON in payload '{payload.Name}'.", ex); }
            if (data is JsonArray records)
            {
                if (records.Count != 1) throw new ArgumentException($"Structured XML payload '{payload.Name}' must contain exactly one mapped record.");
                data = records[0];
            }
            if (!ParsedDataMapping.TryRead(data, path, out var selected) || selected is not JsonObject document)
                throw new ArgumentException($"Structured XML path '{path}' must select a document in payload '{payload.Name}'.");
            var output = StructuredData.RenderUtf8(document, StructuredDataFormat.Xml, cancellationToken);
            var metadata = new Dictionary<string, string>(payload.Metadata, StringComparer.OrdinalIgnoreCase)
            {
                ["renderedBy"] = Descriptor.Id,
                ["renderedFormat"] = "Xml"
            };
            outputs.Add(new IntegrationPayload(Path.ChangeExtension(payload.Name, ".xml"), output, "application/xml", metadata));
        }
        return Task.FromResult(new IntegrationBatch(outputs));
    }
}
