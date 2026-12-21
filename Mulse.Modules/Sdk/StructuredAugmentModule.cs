using System.Text.Json.Nodes;
using Mulse.Modules.Mapping;

namespace Mulse.Modules.Sdk;

/// <summary>
/// Optional one-payload-to-one-payload augment base for modules operating on JSON-like structured data.
/// XML uses the explicit <see cref="StructuredXml"/> document representation. The flow still exchanges bytes.
/// </summary>
public abstract class StructuredAugmentModule : IOrchestrationAugmentModule
{
    public abstract ModuleDescriptor Descriptor { get; }

    protected virtual StructuredDataFormat InputFormat => StructuredDataFormat.Json;
    protected virtual StructuredDataFormat OutputFormat => StructuredDataFormat.Json;

    /// <summary>Chooses the explicitly interpreted input format for this payload and step.</summary>
    protected virtual StructuredDataFormat GetInputFormat(IntegrationPayload payload, ModuleStepDefinition step) => InputFormat;

    /// <summary>Chooses the explicitly rendered output format for this payload and step.</summary>
    protected virtual StructuredDataFormat GetOutputFormat(IntegrationPayload payload, ModuleStepDefinition step) => OutputFormat;

    /// <summary>
    /// Produces one value for each input payload. A null result is a JSON null, not a request to drop the
    /// payload; text and XML output require their respective valid representations.
    /// </summary>
    protected abstract Task<JsonNode?> TransformAsync(FlowExecutionContext context, JsonNode? input,
        IntegrationPayload sourcePayload, ModuleStepDefinition step, CancellationToken cancellationToken);

    protected virtual IReadOnlyDictionary<string, string> BuildMetadata(IntegrationPayload sourcePayload, JsonNode? input, JsonNode? output)
        => sourcePayload.Metadata;

    protected virtual string BuildPayloadName(IntegrationPayload sourcePayload, JsonNode? input, JsonNode? output, StructuredDataFormat format)
        => Path.ChangeExtension(sourcePayload.Name, format switch
        {
            StructuredDataFormat.Json => ".json",
            StructuredDataFormat.Xml => ".xml",
            StructuredDataFormat.Text => ".txt",
            _ => throw new ArgumentOutOfRangeException(nameof(format))
        });

    async Task<IntegrationBatch> IOrchestrationAugmentModule.AugmentAsync(FlowExecutionContext context, IntegrationBatch batch,
        ModuleStepDefinition step, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var results = new List<IntegrationPayload>(batch.Payloads.Count);
        foreach (var payload in batch.Payloads)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var inputFormat = GetInputFormat(payload, step);
            var outputFormat = GetOutputFormat(payload, step);
            var contentType = outputFormat switch
            {
                StructuredDataFormat.Json => "application/json",
                StructuredDataFormat.Xml => "application/xml",
                StructuredDataFormat.Text => "text/plain",
                _ => throw new ArgumentOutOfRangeException(nameof(outputFormat))
            };
            JsonNode? input;
            try
            {
                input = inputFormat == StructuredDataFormat.Xml
                    ? StructuredXml.ParseBytes(payload.Content, cancellationToken)
                    : StructuredData.Parse(payload.GetText(), inputFormat, cancellationToken);
            }
            catch (ArgumentException ex) { throw new InvalidOperationException($"Module '{Descriptor.Id}' could not parse payload '{payload.Name}' as {inputFormat} structured data.", ex); }
            var output = await TransformAsync(context, input, payload, step, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            BinaryData content;
            try { content = StructuredData.RenderUtf8(output, outputFormat, cancellationToken); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.Xml.XmlException or System.Text.Json.JsonException)
            {
                throw new InvalidOperationException($"Module '{Descriptor.Id}' produced invalid {outputFormat} structured data for payload '{payload.Name}'.", ex);
            }
            cancellationToken.ThrowIfCancellationRequested();
            results.Add(new IntegrationPayload(BuildPayloadName(payload, input, output, outputFormat), content, contentType, BuildMetadata(payload, input, output)));
        }
        return new IntegrationBatch(results);
    }
}
