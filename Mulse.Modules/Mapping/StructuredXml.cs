using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;

namespace Mulse.Modules.Mapping;

/// <summary>
/// Represents XML as a JSON-like document tree for structured mapping. Element and attribute names use
/// expanded XML names; child nodes and attributes remain ordered. This is a semantic representation,
/// not a byte-for-byte representation of the original XML.
/// </summary>
public static class StructuredXml
{
    public const int MaxDepth = 24;
    public const int MaxNodes = 10_000;

    /// <summary>Parses XML into a structured document. DTDs are prohibited.</summary>
    public static JsonObject Parse(string xml, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (xml is null || xml.Length > ParsedDataMapping.MaxCharacters)
            throw new ArgumentException($"XML must be at most {ParsedDataMapping.MaxCharacters} characters.", nameof(xml));
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml), CreateReaderSettings());
            return EncodeDocument(reader, cancellationToken);
        }
        catch (XmlException ex) { throw new ArgumentException($"Invalid XML: {ex.Message}", nameof(xml), ex); }
    }

    /// <summary>Parses XML bytes using XML encoding detection. DTDs are prohibited.</summary>
    public static JsonObject ParseBytes(BinaryData xml, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(xml);
        try
        {
            using var stream = xml.ToStream();
            using var reader = XmlReader.Create(stream, CreateReaderSettings());
            return EncodeDocument(reader, cancellationToken);
        }
        catch (XmlException ex) { throw new ArgumentException($"Invalid XML: {ex.Message}", nameof(xml), ex); }
    }

    private static XmlReaderSettings CreateReaderSettings() => new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        MaxCharactersInDocument = ParsedDataMapping.MaxCharacters
    };

    private static JsonObject EncodeDocument(XmlReader reader, CancellationToken cancellationToken)
    {
        var document = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
        if (document.Root is null) throw new ArgumentException("XML needs a root element.");
        var count = 0;
        var children = new JsonArray();
        foreach (var node in document.Nodes()) children.Add(EncodeNode(node, 0, ref count, cancellationToken));
        var result = new JsonObject
        {
            ["kind"] = "document",
            ["version"] = 1,
            ["declaration"] = document.Declaration is null ? null : new JsonObject
            {
                ["version"] = document.Declaration.Version,
                ["encoding"] = document.Declaration.Encoding,
                ["standalone"] = document.Declaration.Standalone
            },
            ["children"] = children
        };
        CheckSize(result);
        return result;
    }

    /// <summary>Renders a structured document as XML, rejecting malformed or unsupported nodes.</summary>
    public static string Render(JsonNode? data, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try { return RenderCore(data, cancellationToken); }
        catch (XmlException ex) { throw Invalid($"Invalid XML output: {ex.Message}", ex); }
        catch (InvalidOperationException ex) { throw Invalid($"Invalid XML structure: {ex.Message}", ex); }
    }

    private static string RenderCore(JsonNode? data, CancellationToken cancellationToken)
    {
        CheckSize(data);
        var root = Object(data, "document");
        RequireProperties(root, "document", "kind", "version", "declaration", "children");
        if (String(root, "kind", "document") != "document") throw Invalid("Root kind must be document.");
        if (root["version"] is not JsonValue versionValue || !versionValue.TryGetValue<int>(out var formatVersion) || formatVersion != 1)
            throw Invalid("Unsupported document version; expected version 1.");
        XDeclaration? declaration = null;
        if (root["declaration"] is not null)
        {
            var value = Object(root["declaration"], "declaration");
            RequireProperties(value, "declaration", "version", "encoding", "standalone");
            var version = String(value, "version", "declaration");
            var encoding = OptionalString(value, "encoding", "declaration");
            var standalone = OptionalString(value, "standalone", "declaration");
            if (version != "1.0" || (standalone is not null && standalone is not ("yes" or "no")))
                throw Invalid("Invalid XML declaration.");
            declaration = new XDeclaration(version, encoding, standalone);
        }
        var document = new XDocument(declaration);
        var count = 0;
        foreach (var child in Array(root, "children", "document"))
            document.Add(DecodeNode(child, 0, ref count, cancellationToken));
        if (document.Root is null) throw Invalid("Document needs a root element.");
        var result = (declaration is null ? string.Empty : declaration.ToString()) + document.ToString(SaveOptions.DisableFormatting);
        if (result.Length > ParsedDataMapping.MaxOutputCharacters)
            throw Invalid($"XML output exceeds {ParsedDataMapping.MaxOutputCharacters} characters.");
        using var reader = XmlReader.Create(new StringReader(result), new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = ParsedDataMapping.MaxOutputCharacters
        });
        while (reader.Read()) cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    private static JsonObject EncodeNode(XNode node, int depth, ref int count, CancellationToken cancellationToken)
    {
        CheckNode(depth, ref count, cancellationToken);
        if (node is XElement element)
        {
            var attributes = new JsonArray();
            foreach (var attribute in element.Attributes())
            {
                CheckNode(depth + 1, ref count, cancellationToken);
                attributes.Add(new JsonObject { ["name"] = attribute.Name.ToString(), ["value"] = attribute.Value });
            }
            var children = new JsonArray();
            foreach (var child in element.Nodes()) children.Add(EncodeNode(child, depth + 1, ref count, cancellationToken));
            return new JsonObject { ["kind"] = "element", ["name"] = element.Name.ToString(), ["attributes"] = attributes, ["children"] = children };
        }
        return node switch
        {
            XCData cdata => new JsonObject { ["kind"] = "cdata", ["value"] = cdata.Value },
            XText text => new JsonObject { ["kind"] = "text", ["value"] = text.Value },
            XComment comment => new JsonObject { ["kind"] = "comment", ["value"] = comment.Value },
            XProcessingInstruction instruction => new JsonObject { ["kind"] = "instruction", ["name"] = instruction.Target, ["value"] = instruction.Data },
            _ => throw Invalid($"Unsupported XML node type '{node.NodeType}'.")
        };
    }

    private static XNode DecodeNode(JsonNode? data, int depth, ref int count, CancellationToken cancellationToken)
    {
        CheckNode(depth, ref count, cancellationToken);
        var node = Object(data, "node");
        var kind = String(node, "kind", "node");
        if (kind == "element")
        {
            RequireProperties(node, "element", "kind", "name", "attributes", "children");
            var element = new XElement(XName.Get(String(node, "name", "element")));
            foreach (var item in Array(node, "attributes", "element"))
            {
                CheckNode(depth + 1, ref count, cancellationToken);
                var attribute = Object(item, "attribute");
                RequireProperties(attribute, "attribute", "name", "value");
                element.Add(new XAttribute(XName.Get(String(attribute, "name", "attribute")), String(attribute, "value", "attribute")));
            }
            foreach (var child in Array(node, "children", "element")) element.Add(DecodeNode(child, depth + 1, ref count, cancellationToken));
            return element;
        }
        if (kind == "instruction")
        {
            RequireProperties(node, kind, "kind", "name", "value");
            return new XProcessingInstruction(String(node, "name", kind), String(node, "value", kind));
        }
        RequireProperties(node, kind, "kind", "value");
        var value = String(node, "value", kind);
        return kind switch
        {
            "text" => new XText(value),
            "cdata" => new XCData(value),
            "comment" => new XComment(value),
            _ => throw Invalid($"Unsupported XML node kind '{kind}'.")
        };
    }

    private static void CheckNode(int depth, ref int count, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (depth > MaxDepth) throw Invalid($"XML structure exceeds {MaxDepth} levels.");
        if (++count > MaxNodes) throw Invalid($"XML structure exceeds {MaxNodes} nodes and attributes.");
    }

    private static void CheckSize(JsonNode? data)
    {
        if ((data?.ToJsonString().Length ?? 4) > ParsedDataMapping.MaxCharacters)
            throw Invalid($"Structured XML exceeds {ParsedDataMapping.MaxCharacters} serialized characters.");
    }

    private static JsonObject Object(JsonNode? value, string location)
        => value as JsonObject ?? throw Invalid($"{location} must be an object.");

    private static JsonArray Array(JsonObject obj, string name, string location)
        => obj[name] as JsonArray ?? throw Invalid($"{location}.{name} must be an array.");

    private static string String(JsonObject obj, string name, string location)
        => obj[name] is JsonValue value && value.TryGetValue<string>(out var text) && text is not null
            ? text : throw Invalid($"{location}.{name} must be a string.");

    private static string? OptionalString(JsonObject obj, string name, string location)
        => obj[name] is null ? null : String(obj, name, location);

    private static void RequireProperties(JsonObject obj, string location, params string[] names)
    {
        if (obj.Count != names.Length || names.Any(name => !obj.ContainsKey(name)))
            throw Invalid($"{location} must contain exactly: {string.Join(", ", names)}.");
    }

    private static ArgumentException Invalid(string message, Exception? inner = null)
        => new($"Invalid structured XML: {message}", inner);
}
