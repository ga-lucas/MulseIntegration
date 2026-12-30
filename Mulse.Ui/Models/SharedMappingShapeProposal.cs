using System.Text.Json.Nodes;
using Mulse.Modules.Mapping;

namespace Mulse.Ui.Models;

internal static class SharedMappingShapeProposal
{
    public static StructuredXmlShapeViewModel Create(string mappingJson, StructuredXmlShapeViewModel existing)
    {
        var root = existing.Root ?? throw new ArgumentException("Start an output root first.");
        if (root.Path.Length != 0 || root.Text is not null || root.Attributes.Count != 0 || root.Children.Count != 0)
            throw new ArgumentException("The output root must be empty and use the current record. Existing outputs were not changed.");
        var hints = SharedMappingOutputHints.Create(mappingJson).AsObject();
        if (hints.Count == 0) throw new ArgumentException("The current map has no output fields.");
        var result = StructuredXmlShapeDraft.Read(StructuredXmlShapeDraft.Write(existing));
        result.Root!.Children = Children(hints);
        _ = StructuredXmlShape.Read(StructuredXmlShapeDraft.Write(result));
        return result;
    }

    private static List<StructuredXmlElementViewModel> Children(JsonObject fields)
    {
        var result = new List<StructuredXmlElementViewModel>();
        foreach (var (name, value) in fields)
        {
            var path = "/" + ParsedDataMapping.Escape(name);
            var child = new StructuredXmlElementViewModel { Name = name, Path = path };
            if (value is JsonObject nested) child.Children = Children(nested);
            else if (value is JsonArray array)
            {
                if (array.Count != 1 || array[0] is null or JsonArray)
                    throw new ArgumentException($"Output '{name}' has an unknown or nested-array item shape; create it manually.");
                child.Repeat = true;
                if (array[0] is JsonObject item) child.Children = Children(item);
                else child.Text = new();
            }
            else if (value is null)
                throw new ArgumentException($"Output '{name}' has an unknown null shape; create it manually.");
            else child.Text = new();
            result.Add(child);
        }
        return result;
    }
}
