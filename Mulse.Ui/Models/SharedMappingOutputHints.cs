using System.Text.Json;
using System.Text.Json.Nodes;
using Mulse.Modules.Mapping;

namespace Mulse.Ui.Models;

internal static class SharedMappingOutputHints
{
    public static JsonNode Create(string mappingJson)
    {
        using var document = JsonDocument.Parse(mappingJson);
        MappingJsonValidation.RejectDuplicateProperties(document.RootElement, "Mapping", StringComparer.Ordinal);
        var map = ParsedDataMapping.ReadMap(mappingJson);
        var count = 0;
        return Fields(map.Fields, ref count);
    }

    private static JsonObject Fields(IReadOnlyList<ParsedDataFieldMap> fields, ref int count)
    {
        var result = new JsonObject();
        foreach (var field in fields)
        {
            var parts = field.TargetPath[1..].Split('/').Select(part => part.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal)).ToArray();
            var parent = result;
            foreach (var part in parts[..^1])
            {
                if (parent[part] is null)
                {
                    Count(ref count);
                    parent[part] = new JsonObject();
                }
                parent = parent[part]!.AsObject();
            }
            Count(ref count);
            parent[parts[^1]] = field.Kind switch
            {
                "Object" => Fields(field.Fields, ref count),
                "Array" => new JsonArray(Fields(field.Fields, ref count)),
                "Constant" => Constant(JsonNode.Parse(field.ConstantJson), 0, ref count),
                _ => JsonValue.Create(string.Empty)
            };
        }
        return result;
    }

    private static JsonNode? Constant(JsonNode? value, int depth, ref int count)
    {
        if (depth > 16) throw new ArgumentException("Constant output hints exceed 16 nested levels; use a representative sample instead.");
        if (value is JsonObject source)
        {
            var result = new JsonObject();
            foreach (var property in source)
            {
                Count(ref count);
                result[property.Key] = Constant(property.Value, depth + 1, ref count);
            }
            return result;
        }
        if (value is JsonArray array)
        {
            var item = array.FirstOrDefault(entry => entry is not null);
            if (item is null) return new JsonArray();
            Count(ref count);
            return new JsonArray(Constant(item, depth + 1, ref count));
        }
        return value is null ? null : JsonValue.Create(string.Empty);
    }

    private static void Count(ref int count)
    {
        if (++count > ParsedDataMapping.MaxFields)
            throw new ArgumentException("Mapping output hints exceed 256 nodes; use a smaller representative sample instead.");
    }
}
