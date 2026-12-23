using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;

namespace Mulse.Modules.Mapping;

/// <summary>Explicit XML output shape over JSON-like values, with JSON Pointer and structured-XML source paths.</summary>
public sealed class StructuredXmlShape
{
    public int Version { get; set; } = 1;
    public StructuredXmlElementShape? Root { get; set; }

    public static StructuredXmlShape Read(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 262_144)
            throw new ArgumentException("Supply an XML shape of at most 262144 characters.");
        StructuredXmlShape shape;
        try { shape = JsonSerializer.Deserialize<StructuredXmlShape>(json, ParsedDataMapping.JsonOptions) ?? throw new ArgumentException("XML shape must be an object."); }
        catch (JsonException ex) { throw new ArgumentException($"Invalid XML shape: {ex.Message}", ex); }
        if (shape.Version != 1) throw new ArgumentException("Unsupported XML shape version.");
        if (shape.Root is null) throw new ArgumentException("XML shape needs a root element.");
        var count = 0;
        ValidateElement(shape.Root, 0, true, ref count);
        return shape;
    }

    /// <summary>Builds an independent structured XML document. Input is not modified.</summary>
    public JsonObject Build(JsonNode? data, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Root is null || Version != 1) throw new ArgumentException("XML shape needs a supported version and root element.");
        var rules = 0;
        ValidateElement(Root, 0, true, ref rules);
        if ((data?.ToJsonString().Length ?? 4) > ParsedDataMapping.MaxCharacters)
            throw new ArgumentException($"XML shape input exceeds {ParsedDataMapping.MaxCharacters} characters.");
        var state = new BuildState(cancellationToken);
        var nodes = BuildElement(Root, data, 0, state);
        if (nodes.Count != 1) throw new ArgumentException("XML shape must produce exactly one root element.");
        var result = new JsonObject { ["kind"] = "document", ["version"] = 1, ["declaration"] = null, ["children"] = nodes };
        StructuredXml.Render(result, cancellationToken);
        return result;
    }

    private static void ValidateElement(StructuredXmlElementShape element, int depth, bool root, ref int count)
    {
        if (depth > StructuredXml.MaxDepth) throw new ArgumentException($"XML shape exceeds {StructuredXml.MaxDepth} levels.");
        if (++count > ParsedDataMapping.MaxFields) throw new ArgumentException($"XML shape supports at most {ParsedDataMapping.MaxFields} elements and values.");
        ValidateName(element.Name, false);
        ValidatePath(element.Path);
        ValidatePolicy(element.Missing);
        ValidatePolicy(element.Null);
        if (root && (element.Repeat || element.Missing == "Omit" || element.Null == "Omit"))
            throw new ArgumentException("The root element cannot repeat or be omitted.");
        if (element.Attributes is null || element.Children is null) throw new ArgumentException("XML shape attributes and children cannot be null.");
        if (element.Text is not null && element.Children.Count != 0) throw new ArgumentException("An XML shape element cannot combine text and child elements; mixed content is not supported.");
        var names = new HashSet<XName>();
        foreach (var attribute in element.Attributes)
        {
            if (attribute is null) throw new ArgumentException("XML shape attributes cannot be null.");
            var name = ValidateName(attribute.Name, true);
            if (!names.Add(name)) throw new ArgumentException($"Duplicate XML attribute '{attribute.Name}'.");
            ValidateValue(attribute, ref count);
        }
        if (element.Text is not null) ValidateValue(element.Text, ref count);
        foreach (var child in element.Children)
        {
            if (child is null) throw new ArgumentException("XML shape children cannot be null.");
            ValidateElement(child, depth + 1, false, ref count);
        }
    }

    private static void ValidateValue(StructuredXmlValueShape value, ref int count)
    {
        if (++count > ParsedDataMapping.MaxFields) throw new ArgumentException($"XML shape supports at most {ParsedDataMapping.MaxFields} elements and values.");
        ValidatePath(value.Path);
        ValidatePolicy(value.Missing);
        ValidatePolicy(value.Null);
    }

    private static XName ValidateName(string name, bool attribute)
    {
        try
        {
            var result = XName.Get(name);
            XmlConvert.VerifyNCName(result.LocalName);
            if (attribute && (result.Namespace == XNamespace.Xmlns || (result.Namespace == XNamespace.None && result.LocalName == "xmlns")))
                throw new ArgumentException("Namespace declaration attributes are generated automatically.");
            return result;
        }
        catch (Exception ex) when (ex is XmlException or ArgumentNullException)
        {
            throw new ArgumentException($"Invalid expanded XML name '{name}'.", ex);
        }
    }

    private static void ValidatePath(string path)
    {
        if (StructuredXml.IsStructuredPath(path)) StructuredXml.ValidateStructuredPath(path);
        else ParsedDataMapping.TryRead(null, path, out _);
    }

    private static bool TryRead(JsonNode? context, string path, bool asCollection, CancellationToken token, out JsonNode? value)
    {
        token.ThrowIfCancellationRequested();
        return StructuredXml.IsStructuredPath(path)
            ? StructuredXml.TryReadStructuredPath(context, path, out value, asCollection, token)
            : ParsedDataMapping.TryRead(context, path, out value);
    }

    private static void ValidatePolicy(string policy)
    {
        if (policy is not ("Error" or "Omit" or "Empty")) throw new ArgumentException("XML shape policies must be Error, Omit or Empty.");
    }

    private static JsonArray BuildElement(StructuredXmlElementShape shape, JsonNode? context, int depth, BuildState state)
    {
        state.Tick();
        var found = TryRead(context, shape.Path, shape.Repeat, state.Token, out var selected);
        if (!found || selected is null)
        {
            if (!found && shape.EmitEmpty)
                return new JsonArray(BuildOne(shape, new JsonObject(), depth, state));
            var action = found ? shape.Null : shape.Missing;
            if (action == "Error") throw new ArgumentException($"XML element '{shape.Name}' path '{shape.Path}' is {(found ? "null" : "missing")}.");
            return action == "Omit" ? new JsonArray() : new JsonArray(EmptyElement(shape.Name, depth, state));
        }
        var result = new JsonArray();
        if (shape.Repeat)
        {
            if (selected is not JsonArray array) throw new ArgumentException($"XML repeated element '{shape.Name}' requires an array at '{shape.Path}'.");
            foreach (var item in array)
            {
                state.Tick();
                if (item is null)
                {
                    if (shape.Null == "Error") throw new ArgumentException($"XML repeated element '{shape.Name}' contains a null item.");
                    if (shape.Null == "Empty") result.Add(EmptyElement(shape.Name, depth, state));
                }
                else result.Add(BuildOne(shape, item, depth, state));
            }
        }
        else
        {
            if (selected is JsonArray) throw new ArgumentException($"XML element '{shape.Name}' requires repeat for an array at '{shape.Path}'.");
            result.Add(BuildOne(shape, selected, depth, state));
        }
        return result;
    }

    private static JsonObject BuildOne(StructuredXmlElementShape shape, JsonNode context, int depth, BuildState state)
    {
        var result = EmptyElement(shape.Name, depth, state);
        var attributes = result["attributes"]!.AsArray();
        foreach (var attribute in shape.Attributes)
        {
            state.Tick();
            var value = ResolveValue(attribute, context, $"attribute '{attribute.Name}'", state.Token);
            if (value is null) continue;
            state.Charge(depth + 1, attribute.Name, value);
            attributes.Add(new JsonObject { ["name"] = attribute.Name, ["value"] = value });
        }
        var children = result["children"]!.AsArray();
        if (shape.Text is not null)
        {
            state.Tick();
            var value = ResolveValue(shape.Text, context, $"text in '{shape.Name}'", state.Token);
            if (value is not null)
            {
                state.Charge(depth + 1, value);
                children.Add(new JsonObject { ["kind"] = "text", ["value"] = value });
            }
        }
        foreach (var child in shape.Children)
        {
            var built = BuildElement(child, context, depth + 1, state);
            var nodes = built.ToArray();
            built.Clear();
            foreach (var node in nodes) children.Add(node);
        }
        return result;
    }

    private static string? ResolveValue(StructuredXmlValueShape shape, JsonNode context, string label, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var found = TryRead(context, shape.Path, false, token, out var value);
        if (!found || value is null)
        {
            var action = found ? shape.Null : shape.Missing;
            if (action == "Error") throw new ArgumentException($"XML {label} path '{shape.Path}' is {(found ? "null" : "missing")}.");
            return action == "Empty" ? string.Empty : null;
        }
        if (value is not JsonValue scalar) throw new ArgumentException($"XML {label} path '{shape.Path}' requires a scalar value.");
        if (scalar.TryGetValue<string>(out var text)) return text;
        var json = scalar.ToJsonString();
        if (json is "true" or "false" || (json.Length > 0 && (char.IsAsciiDigit(json[0]) || json[0] == '-'))) return json;
        throw new ArgumentException($"XML {label} path '{shape.Path}' requires a string, number or boolean.");
    }

    private static JsonObject EmptyElement(string name, int depth, BuildState state)
    {
        state.Charge(depth, name);
        return new JsonObject { ["kind"] = "element", ["name"] = name, ["attributes"] = new JsonArray(), ["children"] = new JsonArray() };
    }

    private sealed class BuildState(CancellationToken token)
    {
        private int _count;
        private int _characters;
        private int _operations;
        public CancellationToken Token => token;

        public void Tick()
        {
            token.ThrowIfCancellationRequested();
            if (++_operations > ParsedDataMapping.MaxOperations)
                throw new ArgumentException($"XML shape execution exceeds {ParsedDataMapping.MaxOperations} operations.");
        }

        public void Charge(int depth, params string[] values)
        {
            token.ThrowIfCancellationRequested();
            if (depth > StructuredXml.MaxDepth || ++_count > StructuredXml.MaxNodes)
                throw new ArgumentException("XML shape output exceeds the structured XML depth or node limit.");
            foreach (var value in values)
            {
                _characters += JsonSerializer.Serialize(value).Length;
                if (_characters > ParsedDataMapping.MaxCharacters)
                    throw new ArgumentException("XML shape output exceeds the structured XML size limit.");
            }
        }
    }
}

public sealed class StructuredXmlElementShape
{
    public string Name { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public bool Repeat { get; set; }
    public bool EmitEmpty { get; set; }
    public string Missing { get; set; } = "Error";
    public string Null { get; set; } = "Error";
    public List<StructuredXmlAttributeShape> Attributes { get; set; } = [];
    public StructuredXmlValueShape? Text { get; set; }
    public List<StructuredXmlElementShape> Children { get; set; } = [];
}

public class StructuredXmlValueShape
{
    public string Path { get; set; } = string.Empty;
    public string Missing { get; set; } = "Error";
    public string Null { get; set; } = "Error";
}

public sealed class StructuredXmlAttributeShape : StructuredXmlValueShape
{
    public string Name { get; set; } = string.Empty;
}
