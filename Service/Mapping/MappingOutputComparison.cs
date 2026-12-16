using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;

namespace Service.Mapping;

public sealed record MappingOutputComparisonResult(
    string ActualFormat, string ExpectedFormat, bool ActualFormatValid, bool ExpectedFormatValid,
    bool FormatsMatch, bool Matches, string? Diagnostic);

public static class MappingOutputComparison
{
    private const int MaxCharacters = 1_000_000;

    public static string FormatFromContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType) || !MediaTypeHeaderValue.TryParse(contentType, out var parsed)) return "Unknown";
        var mediaType = parsed.MediaType;
        if (string.IsNullOrEmpty(mediaType)) return "Unknown";
        if (mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
            || mediaType.Equals("text/json", StringComparison.OrdinalIgnoreCase)
            || mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase)) return "JSON";
        if (mediaType.Equals("text/html", StringComparison.OrdinalIgnoreCase)
            || mediaType.Equals("application/xhtml+xml", StringComparison.OrdinalIgnoreCase)) return "HTML";
        if (mediaType.Equals("application/xml", StringComparison.OrdinalIgnoreCase)
            || mediaType.Equals("text/xml", StringComparison.OrdinalIgnoreCase)
            || mediaType.EndsWith("+xml", StringComparison.OrdinalIgnoreCase)) return "XML";
        if (mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)) return "Text";
        return "Unknown";
    }

    public static MappingOutputComparisonResult Compare(
        string actual, string actualFormat, string expected, string expectedFormat, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var actualValid = Validate(actual, actualFormat, cancellationToken);
        var expectedValid = Validate(expected, expectedFormat, cancellationToken);
        var formatsMatch = string.Equals(actualFormat, expectedFormat, StringComparison.OrdinalIgnoreCase);
        var contentMatches = false;
        string? diagnostic = null;

        if (actualFormat == "Unknown") diagnostic = "Actual output has an unsupported content type for comparison.";
        else if (expectedFormat == "Unknown") diagnostic = "Expected output has an unsupported content type for comparison.";
        else if (!actualValid) diagnostic = $"Actual output is not valid {actualFormat} content.";
        else if (!expectedValid) diagnostic = $"Expected output is not valid {expectedFormat} content.";
        else if (!formatsMatch) diagnostic = $"Expected format {expectedFormat} does not match actual format {actualFormat}.";
        else
        {
            contentMatches = actualFormat switch
            {
                "JSON" => JsonEquals(actual, expected, cancellationToken),
                "XML" => XmlEquals(actual, expected, cancellationToken),
                _ => string.Equals(actual, expected, StringComparison.Ordinal)
            };
            if (!contentMatches) diagnostic = actualFormat switch
            {
                "JSON" => "JSON structures differ.",
                "XML" => "XML structures differ.",
                _ => "Text content differs."
            };
        }

        return new(actualFormat, expectedFormat, actualValid, expectedValid, formatsMatch,
            actualValid && expectedValid && formatsMatch && contentMatches, diagnostic);
    }

    private static bool Validate(string content, string format, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (format is "AutoDetect" or "Text" or "HTML") return true;
        if (format is not ("XML" or "JSON")) return false;
        try
        {
            if (format == "JSON")
            {
                _ = JsonNode.Parse(content);
                cancellationToken.ThrowIfCancellationRequested();
                return true;
            }
            _ = ParseXml(content);
            cancellationToken.ThrowIfCancellationRequested();
            return true;
        }
        catch (JsonException) { return false; }
        catch (XmlException) { return false; }
    }

    private static bool JsonEquals(string actual, string expected, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var actualNode = JsonNode.Parse(actual);
        cancellationToken.ThrowIfCancellationRequested();
        var expectedNode = JsonNode.Parse(expected);
        cancellationToken.ThrowIfCancellationRequested();
        return JsonNode.DeepEquals(actualNode, expectedNode);
    }

    private static bool XmlEquals(string actual, string expected, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var actualDocument = ParseXml(actual);
        cancellationToken.ThrowIfCancellationRequested();
        var expectedDocument = ParseXml(expected);
        cancellationToken.ThrowIfCancellationRequested();
        var pending = new Stack<(XNode Left, XNode Right)>();
        pending.Push((actualDocument, expectedDocument));
        while (pending.TryPop(out var pair))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (pair.Left is XText leftText && pair.Right is XText rightText)
            {
                if (leftText.Value != rightText.Value) return false;
                continue;
            }
            if (pair.Left.NodeType != pair.Right.NodeType) return false;
            if (pair.Left is XDocument leftDocument && pair.Right is XDocument rightDocument)
            {
                if (!PushChildren(leftDocument, rightDocument, pending)) return false;
                continue;
            }
            if (pair.Left is XElement leftElement && pair.Right is XElement rightElement)
            {
                if (leftElement.Name != rightElement.Name) return false;
                var leftAttributes = leftElement.Attributes().Where(attribute => !attribute.IsNamespaceDeclaration)
                    .ToDictionary(attribute => attribute.Name, attribute => attribute.Value);
                var rightAttributes = rightElement.Attributes().Where(attribute => !attribute.IsNamespaceDeclaration)
                    .ToDictionary(attribute => attribute.Name, attribute => attribute.Value);
                if (leftAttributes.Count != rightAttributes.Count
                    || leftAttributes.Any(attribute => !rightAttributes.TryGetValue(attribute.Key, out var value) || value != attribute.Value)
                    || !PushChildren(leftElement, rightElement, pending)) return false;
                continue;
            }
            if (pair.Left is XComment leftComment && pair.Right is XComment rightComment)
            {
                if (leftComment.Value != rightComment.Value) return false;
                continue;
            }
            if (pair.Left is XProcessingInstruction leftInstruction && pair.Right is XProcessingInstruction rightInstruction)
            {
                if (leftInstruction.Target != rightInstruction.Target || leftInstruction.Data != rightInstruction.Data) return false;
                continue;
            }
            return false;
        }
        return true;
    }

    private static XDocument ParseXml(string content)
    {
        using var stringReader = new StringReader(content);
        using var xmlReader = XmlReader.Create(stringReader, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxCharacters
        });
        var document = XDocument.Load(xmlReader, LoadOptions.PreserveWhitespace);
        foreach (var element in document.Descendants())
        {
            if (element.Ancestors().Take(128).Count() == 128)
                throw new XmlException("Compared XML exceeds 128 nested elements.");
        }
        return document;
    }

    private static bool PushChildren(XContainer left, XContainer right, Stack<(XNode Left, XNode Right)> pending)
    {
        var leftNodes = ComparableChildren(left);
        var rightNodes = ComparableChildren(right);
        if (leftNodes.Length != rightNodes.Length) return false;
        for (var index = leftNodes.Length - 1; index >= 0; index--)
            pending.Push((leftNodes[index], rightNodes[index]));
        return true;
    }

    private static XNode[] ComparableChildren(XContainer container)
    {
        var nodes = container.Nodes().ToArray();
        if (container is not XElement element) return nodes;
        var preserveWhitespace = element.AncestorsAndSelf()
            .Select(item => (string?)item.Attribute(XNamespace.Xml + "space"))
            .FirstOrDefault(value => value is not null) == "preserve";
        var elementOnlyContent = element.HasElements
            && !nodes.OfType<XText>().Any(text => !string.IsNullOrWhiteSpace(text.Value));
        return !preserveWhitespace && elementOnlyContent
            ? nodes.Where(node => node is not XText).ToArray()
            : nodes;
    }
}
