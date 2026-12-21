using System.Text.Json.Nodes;
using Mulse.Modules.Mapping;

namespace Mulse.Modules.BuiltIn.Render;

public sealed class StructuredXmlShapeRenderModule : IRenderModule, IReplaySafeModule
{
    public ModuleDescriptor Descriptor { get; } = new(
        "structured-xml-shape-render", "Render XML from a structured shape", ModuleKind.Render,
        "Builds an XML document from a JSON record using an explicit nested XML shape. This is an opt-in, source-configured feature.",
        [new("shapeJson", "XML output shape", "Versioned JSON shape with explicitly named XML elements, attributes and repeats. A top-level result array must contain exactly one record.", true, ModuleSettingInputKind.TextArea)]);

    public Task<IntegrationBatch> RenderAsync(FlowExecutionContext context, IntegrationBatch batch, ModuleStepDefinition step, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var shape = StructuredXmlShape.Read(ModuleSettingReader.GetRequired(step.Settings, "shapeJson", Descriptor.Id));
        var outputs = new List<IntegrationPayload>(batch.Payloads.Count);
        foreach (var payload in batch.Payloads)
        {
            cancellationToken.ThrowIfCancellationRequested();
            JsonNode? data;
            try { data = StructuredData.Parse(payload.GetText(), StructuredDataFormat.Json, cancellationToken); }
            catch (ArgumentException ex) { throw new ArgumentException($"Invalid JSON input in payload '{payload.Name}'.", ex); }
            if (data is JsonArray records)
            {
                if (records.Count != 1) throw new ArgumentException($"XML shape payload '{payload.Name}' must contain exactly one mapped record.");
                data = records[0];
            }
            JsonObject document;
            try { document = shape.Build(data, cancellationToken); }
            catch (ArgumentException ex) { throw new ArgumentException($"Cannot build XML shape for payload '{payload.Name}': {ex.Message}", ex); }
            var content = StructuredData.RenderUtf8(document, StructuredDataFormat.Xml, cancellationToken);
            var metadata = new Dictionary<string, string>(payload.Metadata, StringComparer.OrdinalIgnoreCase)
            {
                ["renderedBy"] = Descriptor.Id,
                ["renderedFormat"] = "Xml"
            };
            outputs.Add(new IntegrationPayload(Path.ChangeExtension(payload.Name, ".xml"), content, "application/xml", metadata));
        }
        return Task.FromResult(new IntegrationBatch(outputs));
    }
}
