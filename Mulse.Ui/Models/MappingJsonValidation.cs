using System.Text.Json;

namespace Mulse.Ui.Models;

internal static class MappingJsonValidation
{
    public static void RejectDuplicateProperties(JsonElement element, string description, StringComparer? comparer = null)
    {
        comparer ??= StringComparer.OrdinalIgnoreCase;
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(comparer);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new JsonException($"{description} contains duplicate property '{property.Name}'.");
                RejectDuplicateProperties(property.Value, description, comparer);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray()) RejectDuplicateProperties(item, description, comparer);
        }
    }
}
