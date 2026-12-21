using System.Text.Json.Nodes;

namespace Mulse.Modules.Mapping;

public enum StructuredDataFormat
{
    Json,
    Xml,
    Text
}

/// <summary>
/// Parses and renders JSON-like in-memory values for structured modules. XML uses the explicit,
/// versioned <see cref="StructuredXml"/> document representation rather than an implicit lossy conversion.
/// </summary>
public static class StructuredData
{
    public static JsonNode? Parse(string text, StructuredDataFormat format, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = format switch
        {
            StructuredDataFormat.Json => ParsedDataMapping.Normalize(text, "Json"),
            StructuredDataFormat.Text => ParsedDataMapping.Normalize(text, "Text"),
            StructuredDataFormat.Xml => StructuredXml.Parse(text, cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(format))
        };
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    public static string Render(JsonNode? data, StructuredDataFormat format, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = format switch
        {
            StructuredDataFormat.Json => data?.ToJsonString() ?? "null",
            StructuredDataFormat.Text => data is JsonValue value && value.TryGetValue<string>(out var text) && text is not null
                ? text : throw new ArgumentException("Text output requires a string value.", nameof(data)),
            StructuredDataFormat.Xml => StructuredXml.Render(data, cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(format))
        };
        if (result.Length > ParsedDataMapping.MaxOutputCharacters)
            throw new ArgumentException($"Structured output exceeds {ParsedDataMapping.MaxOutputCharacters} characters.", nameof(data));
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    /// <summary>Renders UTF-8 bytes, updating a present XML encoding declaration without modifying the input.</summary>
    public static BinaryData RenderUtf8(JsonNode? data, StructuredDataFormat format, CancellationToken cancellationToken = default)
    {
        var text = Render(data, format, cancellationToken);
        if (format == StructuredDataFormat.Xml && data is JsonObject document
            && document["declaration"] is JsonObject declaration && declaration["encoding"] is not null)
        {
            var copy = (JsonObject)document.DeepClone();
            copy["declaration"]!["encoding"] = "utf-8";
            text = Render(copy, format, cancellationToken);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return BinaryData.FromString(text);
    }
}
