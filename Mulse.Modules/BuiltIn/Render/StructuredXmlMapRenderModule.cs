using System.Text.Json;
using System.Text.Json.Nodes;
using Mulse.Modules.Mapping;

namespace Mulse.Modules.BuiltIn.Render;

public sealed class StructuredXmlMapRenderModule(IModuleInvoker? moduleInvoker = null) : IRenderModule
{
    public const string ModuleId = "structured-xml-map-render";

    public ModuleDescriptor Descriptor { get; } = new(
        ModuleId, "Structured XML map render", ModuleKind.Render,
        "Maps XML through the shared structured-data engine: explicit XML parsing, graphical parsed-data mappings and an XML output shape. Use for new XML-to-XML maps; the legacy XML map renderer remains available for existing definitions and unsupported semantics.",
        [
            new("mappingJson", "Parsed-data mapping", "Versioned field mapping over the structured XML tree. Selectors use xml:/ paths and map exactly one source document per payload.", true, ModuleSettingInputKind.TextArea),
            new("shapeJson", "XML output shape", "Versioned output shape with explicit expanded names, attributes and repeats.", true, ModuleSettingInputKind.TextArea),
            new("sourceSchemasJson", "Source XSD bundle", "Optional JSON array of source XSD documents, managed through the graphical contract editor.", false, ModuleSettingInputKind.TextArea),
            new("targetSchemasJson", "Target XSD bundle", "Optional JSON array of target XSD documents, managed through the graphical contract editor.", false, ModuleSettingInputKind.TextArea),
            new("sourceSchemaNamesJson", "Source XSD file names", "UI labels for the attached source schema bundle.", false, ModuleSettingInputKind.TextArea),
            new("targetSchemaNamesJson", "Target XSD file names", "UI labels for the attached target schema bundle.", false, ModuleSettingInputKind.TextArea),
            new("validateSource", "Validate source XML", "Enables source XSD validation when a source contract is attached.", false, ModuleSettingInputKind.Text, "true"),
            new("validateTarget", "Validate target XML", "Enables target XSD validation when a target contract is attached.", false, ModuleSettingInputKind.Text, "true"),
            new("sourceRoot", "Required source root", "Optional XML expanded name. An unqualified name requires no namespace; use {namespace}LocalName for a namespaced root.", false, ModuleSettingInputKind.Text)
        ],
        new ModuleRecommendationProfile([ModuleDataFormat.Xml], capabilities: [ModuleCapability.Mapping, ModuleCapability.Serialization, ModuleCapability.Transformation]));

    public async Task<IntegrationBatch> RenderAsync(FlowExecutionContext context, IntegrationBatch batch, ModuleStepDefinition step, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var mappingJson = ModuleSettingReader.GetRequired(step.Settings, "mappingJson", Descriptor.Id);
        _ = ParsedDataMapping.ReadMap(mappingJson);
        var shape = StructuredXmlShape.Read(ModuleSettingReader.GetRequired(step.Settings, "shapeJson", Descriptor.Id));
        var sourceSchemas = ReadSchemas(step.Settings, "sourceSchemasJson", cancellationToken);
        var targetSchemas = ReadSchemas(step.Settings, "targetSchemasJson", cancellationToken);
        var validateSource = ReadValidationSetting(step.Settings, "validateSource");
        var validateTarget = ReadValidationSetting(step.Settings, "validateTarget");
        var outputs = new List<IntegrationPayload>(batch.Payloads.Count);
        foreach (var payload in batch.Payloads)
        {
            cancellationToken.ThrowIfCancellationRequested();
            JsonNode source;
            try
            {
                if (validateSource && sourceSchemas is not null)
                {
                    using var input = payload.Content.ToStream();
                    XmlMappingSchemas.Validate(input, sourceSchemas, "Source", cancellationToken);
                }
                source = StructuredXml.ParseBytes(payload.Content, cancellationToken);
                ValidateSourceRoot(source, step.Settings.GetValueOrDefault("sourceRoot"), payload.Name);
            }
            catch (ArgumentException ex) { throw new ArgumentException($"Invalid XML input in payload '{payload.Name}': {ex.Message}", ex); }
            JsonObject mapped;
            try
            {
                mapped = await ParsedDataMapping.MapSingleDataAsync(mappingJson, source, cancellationToken, moduleInvoker, context).ConfigureAwait(false);
            }
            catch (ArgumentException ex)
            {
                throw new ArgumentException($"Cannot map XML payload '{payload.Name}': {ex.Message}", ex);
            }
            JsonObject document;
            try { document = shape.Build(mapped, cancellationToken); }
            catch (ArgumentException ex)
            {
                throw new ArgumentException($"Cannot build XML output for payload '{payload.Name}': {ex.Message}", ex);
            }
            var renderedXml = StructuredData.Render(document, StructuredDataFormat.Xml, cancellationToken);
            if (validateTarget && targetSchemas is not null)
            {
                try { XmlMappingSchemas.Validate(renderedXml, targetSchemas, "Target", cancellationToken); }
                catch (ArgumentException ex) { throw new ArgumentException($"Invalid XML output for payload '{payload.Name}': {ex.Message}", ex); }
            }
            var content = StructuredData.RenderUtf8(document, StructuredDataFormat.Xml, cancellationToken);
            var metadata = new Dictionary<string, string>(payload.Metadata, StringComparer.OrdinalIgnoreCase)
            {
                ["mappedBy"] = Descriptor.Id,
                ["renderedBy"] = Descriptor.Id,
                ["renderedFormat"] = "Xml"
            };
            outputs.Add(new IntegrationPayload(Path.ChangeExtension(payload.Name, ".xml"), content, "application/xml", metadata));
        }
        return new IntegrationBatch(outputs);
    }

    private static System.Xml.Schema.XmlSchemaSet? ReadSchemas(IReadOnlyDictionary<string, string> settings, string key, CancellationToken cancellationToken)
    {
        if (!settings.TryGetValue(key, out var json) || string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var documents = JsonSerializer.Deserialize<List<string>>(json)
                ?? throw new ArgumentException($"Setting '{key}' must be a JSON array of XSD documents.");
            return XmlMappingSchemas.Compile(documents, cancellationToken);
        }
        catch (JsonException exception)
        {
            throw new ArgumentException($"Setting '{key}' must be a JSON array of XSD documents: {exception.Message}", exception);
        }
    }

    private static bool ReadValidationSetting(IReadOnlyDictionary<string, string> settings, string key)
    {
        if (!settings.TryGetValue(key, out var value)) return true;
        if (bool.TryParse(value, out var enabled)) return enabled;
        throw new ArgumentException($"Setting '{key}' must be true or false.");
    }

    private static void ValidateSourceRoot(JsonNode source, string? expectedRoot, string payloadName)
    {
        if (string.IsNullOrWhiteSpace(expectedRoot)) return;
        if (expectedRoot.Length > 4096) throw new ArgumentException("The required source root expanded name exceeds 4,096 characters.");
        System.Xml.Linq.XName expected;
        try
        {
            expected = System.Xml.Linq.XName.Get(expectedRoot);
            System.Xml.XmlConvert.VerifyNCName(expected.LocalName);
        }
        catch (Exception exception) when (exception is ArgumentException or System.Xml.XmlException)
        {
            throw new ArgumentException("The required source root must be a valid XML name or expanded name such as {urn:example}Order.", exception);
        }
        var children = source["children"] as JsonArray;
        var root = children?.OfType<JsonObject>().FirstOrDefault(node => node["kind"]?.GetValue<string>() == "element");
        if (root?["name"]?.GetValue<string>() is not { } actualRoot || System.Xml.Linq.XName.Get(actualRoot) != expected)
            throw new ArgumentException($"Source root in payload '{payloadName}' must be '{expectedRoot}'.");
    }
}
