using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Mulse.Modules.Mapping;

namespace Mulse.Ui.Models;

internal static class StructuredXmlShapeDraft
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    internal sealed record Entry(string Key, string Label, StructuredXmlElementViewModel Element, IReadOnlyList<StructuredXmlElementViewModel> Ancestors);
    internal sealed record Target(string Path, StructuredXmlElementViewModel Element, StructuredXmlValueViewModel? Value, string Kind);

    public static IReadOnlyList<Target> Targets(StructuredXmlElementViewModel element)
    {
        var targets = new List<Target>();
        if (element.Text is not null) targets.Add(new("/text()", element, element.Text, "Text"));
        targets.AddRange(element.Attributes.Select(attribute => new Target("/@" + Escape(attribute.Name), element, attribute, "Attribute")));
        targets.AddRange(element.Children.Select(child => new Target("/" + Escape(child.Name), child, null, "Element")));
        return targets;
    }

    public static TreeMappingConnection? Connection(Target target)
    {
        if (target.Value is not null) return new(target.Kind, target.Path, [target.Value.Path], "Value in the current output scope");
        var element = target.Element;
        if (element.Repeat) return new("Repeat", target.Path, [element.Path], "One output element per array item; open this output to map its children");
        if (element.Path.Length > 0 || element.Children.Count > 0) return new("Object", target.Path, [element.Path], "Nested output scope; open this output to map its children");
        return element.Text is null ? null : new("Value", target.Path, [element.Text.Path], "Text value in a child element");
    }

    public static JsonNode? ScopeSample(JsonNode? sample, Entry entry)
    {
        var context = sample;
        foreach (var element in entry.Ancestors.Append(entry.Element))
        {
            if (!TryRead(context, element.Path, out context, element.Repeat)) return null;
            if (element.Repeat)
            {
                if (context is not JsonArray array) return null;
                context = array.FirstOrDefault(item => item is not null);
            }
        }
        return context;
    }

    public static string SampleKind(JsonNode? sample, string path)
    {
        if (!TryRead(sample, path, out var value)) return "Missing";
        return value switch { JsonObject => "Object", JsonArray => "Array", null => "Null", _ => "Value" };
    }

    private static string Escape(string name) => name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    public static StructuredXmlShapeViewModel Read(string json)
    {
        if (json.Length > 262_144) throw new JsonException("Shape exceeds 262144 characters.");
        using var document = JsonDocument.Parse(json);
        MappingJsonValidation.RejectDuplicateProperties(document.RootElement, "XML shape");
        var shape = JsonSerializer.Deserialize<StructuredXmlShapeViewModel>(json, Options) ?? throw new JsonException("Shape must be an object.");
        if (shape.Version != 1 || shape.Root is null) throw new JsonException("A supported version and root are required.");
        var count = 0;
        Check(shape.Root, 0, ref count);
        return shape;
    }

    private static void Check(StructuredXmlElementViewModel element, int depth, ref int count)
    {
        if (depth > 24 || ++count > 256 || element.Name is null || element.Path is null || !ValidPolicy(element.Missing) || !ValidPolicy(element.Null) || element.Attributes is null || element.Children is null
            || depth == 0 && (element.Repeat || element.Missing == "Omit" || element.Null == "Omit") || element.Text is not null && element.Children.Count > 0)
            throw new JsonException("Shape has invalid or unsupported elements.");
        foreach (var attribute in element.Attributes)
        {
            if (attribute is null || attribute.Name is null || attribute.Path is null || !ValidPolicy(attribute.Missing) || !ValidPolicy(attribute.Null) || ++count > 256)
                throw new JsonException("Shape has invalid or unsupported attributes.");
        }
        if (element.Text is { } text && (text.Path is null || !ValidPolicy(text.Missing) || !ValidPolicy(text.Null) || ++count > 256))
            throw new JsonException("Shape has invalid or unsupported text.");
        foreach (var child in element.Children)
        {
            if (child is null) throw new JsonException("Shape has a null child.");
            Check(child, depth + 1, ref count);
        }
    }

    private static bool ValidPolicy(string? policy) => policy is "Error" or "Omit" or "Empty";

    public static string Write(StructuredXmlShapeViewModel shape) => JsonSerializer.Serialize(shape, Options);

    public static IReadOnlyList<Entry> Entries(StructuredXmlShapeViewModel shape)
    {
        if (shape.Root is null) return [];
        var result = new List<Entry>();
        Add(shape.Root, "0", "", [], result);
        return result;
    }

    private static void Add(StructuredXmlElementViewModel node, string key, string parent, IReadOnlyList<StructuredXmlElementViewModel> ancestors, List<Entry> result)
    {
        var label = parent + "/" + node.Name + (node.Repeat ? " [repeat]" : "");
        result.Add(new(key, label, node, ancestors));
        var next = ancestors.Append(node).ToArray();
        for (var index = 0; index < node.Children.Count; index++) Add(node.Children[index], key + "/" + index, label, next, result);
    }

    public static JsonNode? ReadSample(string sample, string format = "Json", CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(sample) || sample.Length > 1_000_000)
            throw new JsonException("Enter a sample of at most 1000000 characters.");
        if (format == "Xml")
        {
            try { return StructuredData.Parse(sample, StructuredDataFormat.Xml, cancellationToken); }
            catch (ArgumentException exception) { throw new JsonException("Enter valid structured XML.", exception); }
        }
        if (format != "Json") throw new JsonException("Choose JSON or XML for the source sample.");
        using var document = JsonDocument.Parse(sample);
        MappingJsonValidation.RejectDuplicateProperties(document.RootElement, "Sample", StringComparer.Ordinal);
        var data = JsonNode.Parse(sample);
        if (data is not JsonArray records) return data;
        if (records.Count != 1) throw new JsonException("The sample array must contain exactly one mapped record.");
        cancellationToken.ThrowIfCancellationRequested();
        return records[0];
    }

    public static IReadOnlyList<string> Suggestions(JsonNode? sample, Entry entry, bool forElement)
    {
        var context = sample;
        var chain = forElement ? entry.Ancestors : entry.Ancestors.Append(entry.Element);
        foreach (var element in chain)
        {
            if (!TryRead(context, element.Path, out context, element.Repeat)) return [];
            if (element.Repeat)
            {
                if (context is not JsonArray array) return [];
                context = array.FirstOrDefault(item => item is not null);
            }
        }
        if (StructuredXml.IsStructuredDocument(context) || StructuredXml.IsStructuredElement(context))
            return StructuredXml.DiscoverPaths(context);
        var paths = new List<string>();
        Discover(context, "", 0, paths);
        return paths;
    }

    private static void Add(string path, List<string> paths)
    {
        if (paths.Count < 256 && path.Length <= 4096 && !paths.Contains(path, StringComparer.Ordinal)) paths.Add(path);
    }

    private static bool TryRead(JsonNode? node, string path, out JsonNode? result, bool asCollection = false)
    {
        if (StructuredXml.IsStructuredPath(path))
            return StructuredXml.TryReadStructuredPath(node, path, out result, asCollection);
        result = node;
        if (path.Length == 0) return true;
        if (!path.StartsWith('/')) return false;
        foreach (var part in path[1..].Split('/'))
        {
            for (var i = 0; i < part.Length; i++)
                if (part[i] == '~' && (++i >= part.Length || part[i] is not ('0' or '1'))) return false;
            var key = part.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            if (result is JsonObject obj && obj.TryGetPropertyValue(key, out var value)) result = value;
            else if (result is JsonArray array && (key.Length == 1 || !key.StartsWith('0'))
                && int.TryParse(key, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var index) && index >= 0 && index < array.Count) result = array[index];
            else return false;
        }
        return true;
    }

    private static void Discover(JsonNode? node, string path, int depth, List<string> paths)
    {
        if (paths.Count >= 256 || depth > 16 || path.Length > 4096) return;
        paths.Add(path);
        if (node is not JsonObject obj) return;
        foreach (var property in obj)
        {
            if (paths.Count >= 256) return;
            var key = property.Key.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
            Discover(property.Value, path + "/" + key, depth + 1, paths);
        }
    }
}
