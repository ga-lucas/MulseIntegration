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

    public static bool IsStructuredPath(string? path)
        => path is { Length: <= 4096 } && path.StartsWith("xml:/", StringComparison.Ordinal);

    public static bool IsStructuredDocument(JsonNode? node)
        => node is JsonObject document && HasString(document, "kind", "document")
            && document["version"] is JsonValue version && version.TryGetValue<int>(out var number) && number == 1
            && document["children"] is JsonArray;

    public static bool IsStructuredElement(JsonNode? node)
        => node is JsonObject element && HasString(element, "kind", "element")
            && element["name"] is JsonValue name && name.TryGetValue<string>(out _)
            && element["attributes"] is JsonArray && element["children"] is JsonArray;

    public static string ElementStringValue(JsonNode element, CancellationToken cancellationToken = default)
    {
        if (!IsStructuredElement(element)) throw new ArgumentException("The value must be a structured XML element.", nameof(element));
        var text = new System.Text.StringBuilder();
        var pending = new Stack<JsonNode?>();
        PushChildren((JsonArray)((JsonObject)element)["children"]!, pending);
        var operations = 0;
        while (pending.TryPop(out var node))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++operations > MaxNodes) throw new ArgumentException($"Structured XML text extraction exceeds {MaxNodes} nodes.");
            if (node is not JsonObject part) continue;
            if (HasString(part, "kind", "text") || HasString(part, "kind", "cdata"))
            {
                if (part["value"] is JsonValue value && value.TryGetValue<string>(out var content))
                {
                    if (text.Length + content.Length > ParsedDataMapping.MaxCharacters)
                        throw new ArgumentException($"Structured XML text exceeds {ParsedDataMapping.MaxCharacters} characters.");
                    text.Append(content);
                }
            }
            else if (IsStructuredElement(part)) PushChildren((JsonArray)part["children"]!, pending);
        }
        return text.ToString();

        static void PushChildren(JsonArray children, Stack<JsonNode?> pending)
        {
            for (var index = children.Count - 1; index >= 0; index--) pending.Push(children[index]);
        }
    }

    public static IReadOnlyList<string> DiscoverPaths(JsonNode context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!IsStructuredDocument(context) && !IsStructuredElement(context))
            throw Invalid("Natural XML path discovery requires a structured XML document or element.");
        var paths = new List<string> { "xml:/" };
        if (context is JsonObject document && IsStructuredDocument(document))
        {
            foreach (var child in (JsonArray)document["children"]!)
                if (child is JsonObject element && IsStructuredElement(element)) DiscoverElementPaths(element, "xml:", 0, paths, cancellationToken);
        }
        else DiscoverElementPaths((JsonObject)context, "xml:", 0, paths, cancellationToken, includeSelf: false);
        return paths;
    }

    public static void ValidateStructuredPath(string path)
    {
        if (!IsStructuredPath(path)) throw Invalid("Structured XML paths must begin with 'xml:/'.");
        var relative = path[5..];
        if (relative.Length == 0) return;
        var segments = relative.Split('/');
        if (segments.Length > MaxDepth + 1)
            throw Invalid("Structured XML paths exceed the supported depth.");
        for (var index = 0; index < segments.Length; index++)
        {
            var segment = DecodePathSegment(segments[index], path);
            if (segment == "text()")
            {
                if (index != segments.Length - 1) throw Invalid("text() must be the final structured XML path segment.");
            }
            else if (segment.StartsWith('@'))
            {
                if (index != segments.Length - 1 || segment.Length == 1) throw Invalid("An XML attribute must be the final path segment.");
                ValidateExpandedName(segment[1..], path, attribute: true);
            }
            else ValidateExpandedName(segment, path);
        }
    }

    public static bool TryReadStructuredPath(JsonNode? context, string path, out JsonNode? value, bool asCollection = false,
        CancellationToken cancellationToken = default)
    {
        value = null;
        ValidateStructuredPath(path);
        if (!IsStructuredDocument(context) && !IsStructuredElement(context)) return false;
        var relative = path[5..];
        if (relative.Length == 0)
        {
            if (asCollection) throw Invalid("A repeat path must select XML child elements.");
            value = context?.DeepClone();
            return true;
        }
        var segments = relative.Split('/');
        var finalSegment = DecodePathSegment(segments[^1], path);
        if (asCollection && (finalSegment == "text()" || finalSegment.StartsWith('@')))
            throw Invalid("A repeat path must select XML child elements, not text or attributes.");
        var current = new List<JsonNode?> { context };
        for (var index = 0; index < segments.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var segment = DecodePathSegment(segments[index], path);
            var next = new List<JsonNode?>();
            if (segment == "text()")
            {
                foreach (var parent in current)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!IsStructuredElement(parent)) continue;
                    var children = (JsonArray)((JsonObject)parent!)["children"]!;
                    var textNodes = children.OfType<JsonObject>()
                        .Where(child => HasString(child, "kind", "text") || HasString(child, "kind", "cdata")).ToArray();
                    if (textNodes.Length == 0 && !children.OfType<JsonObject>().Any(child => HasString(child, "kind", "element")))
                        next.Add(JsonValue.Create(string.Empty));
                    else
                        foreach (var textNode in textNodes)
                            if (textNode["value"] is JsonValue text && text.TryGetValue<string>(out var textValue)) next.Add(JsonValue.Create(textValue));
                }
            }
            else if (segment.StartsWith('@'))
            {
                var name = XName.Get(segment[1..]);
                foreach (var parent in current)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!IsStructuredElement(parent)) continue;
                    foreach (var attribute in ((JsonArray)((JsonObject)parent!)["attributes"]!).OfType<JsonObject>())
                        if (attribute["name"] is JsonValue attributeName && attributeName.TryGetValue<string>(out var valueName)
                            && XName.Get(valueName) == name && attribute["value"] is JsonValue attributeValue && attributeValue.TryGetValue<string>(out var text))
                            next.Add(JsonValue.Create(text));
                }
            }
            else
            {
                var name = XName.Get(segment);
                foreach (var parent in current)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var children = parent is JsonObject document && IsStructuredDocument(document)
                        ? document["children"] as JsonArray
                        : IsStructuredElement(parent) ? ((JsonObject)parent!)["children"] as JsonArray : null;
                    if (children is null) continue;
                    foreach (var child in children.OfType<JsonObject>())
                        if (HasString(child, "kind", "element") && child["name"] is JsonValue childName
                            && childName.TryGetValue<string>(out var valueName) && XName.Get(valueName) == name)
                            next.Add(child);
                }
            }
            if (next.Count == 0)
            {
                if (asCollection && index == segments.Length - 1) { current = next; break; }
                return false;
            }
            current = next;
        }
        if (asCollection)
        {
            value = new JsonArray(current.Select(node => node?.DeepClone()).ToArray());
            return true;
        }
        value = current.Count == 1 ? current[0]?.DeepClone() : new JsonArray(current.Select(node => node?.DeepClone()).ToArray());
        return true;
    }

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

    private static void DiscoverElementPaths(JsonObject element, string parentPath, int depth, List<string> paths,
        CancellationToken cancellationToken, bool includeSelf = true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (depth > MaxDepth) throw Invalid("Structured XML path discovery exceeds the supported depth.");
        var path = parentPath;
        if (includeSelf)
        {
            if (element["name"] is not JsonValue name || !name.TryGetValue<string>(out var expandedName))
                throw Invalid("Structured XML element has no valid expanded name.");
            ValidateExpandedName(expandedName, expandedName);
            path += "/" + EscapePathSegment(expandedName);
            AddDiscoveredPath(path, paths);
        }
        var attributes = (JsonArray)element["attributes"]!;
        foreach (var attribute in attributes.OfType<JsonObject>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (attribute["name"] is not JsonValue name || !name.TryGetValue<string>(out var expandedName))
                throw Invalid("Structured XML attribute has no valid expanded name.");
            if (expandedName == "xmlns" || expandedName.StartsWith("{http://www.w3.org/2000/xmlns/}", StringComparison.Ordinal)) continue;
            ValidateExpandedName(expandedName, expandedName, attribute: true);
            AddDiscoveredPath(path + "/@" + EscapePathSegment(expandedName), paths);
        }
        var children = (JsonArray)element["children"]!;
        var hasElementChildren = children.OfType<JsonObject>().Any(IsStructuredElement);
        var hasTextChildren = children.OfType<JsonObject>().Any(child => HasString(child, "kind", "text") || HasString(child, "kind", "cdata"));
        if (hasTextChildren || !hasElementChildren) AddDiscoveredPath(path + "/text()", paths);
        foreach (var child in children.OfType<JsonObject>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsStructuredElement(child)) DiscoverElementPaths(child, path, depth + 1, paths, cancellationToken);
        }
    }

    private static void AddDiscoveredPath(string path, List<string> paths)
    {
        if (path.Length > 4096) throw Invalid("Structured XML path discovery exceeds the supported path length.");
        if (paths.Contains(path, StringComparer.Ordinal)) return;
        if (paths.Count >= ParsedDataMapping.MaxFields) throw Invalid($"Structured XML sample has more than {ParsedDataMapping.MaxFields} discoverable paths.");
        paths.Add(path);
    }

    private static string EscapePathSegment(string segment)
        => segment.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    private static bool HasString(JsonObject value, string property, string expected)
        => value[property] is JsonValue node && node.TryGetValue<string>(out var text) && text == expected;

    private static string DecodePathSegment(string segment, string path)
    {
        for (var index = 0; index < segment.Length; index++)
            if (segment[index] == '~' && (++index >= segment.Length || segment[index] is not ('0' or '1')))
                throw Invalid($"Structured XML path '{path}' contains an invalid escape.");
        return segment.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
    }

    private static void ValidateExpandedName(string name, string path, bool attribute = false)
    {
        try
        {
            var expanded = XName.Get(name);
            XmlConvert.VerifyNCName(expanded.LocalName);
            if (attribute && (expanded.Namespace == XNamespace.Xmlns || expanded == XName.Get("xmlns")))
                throw Invalid("Namespace declarations are not XML data fields.");
        }
        catch (Exception exception) when (exception is ArgumentException or XmlException)
        {
            throw Invalid($"Structured XML path '{path}' contains an invalid expanded name.", exception);
        }
    }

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
