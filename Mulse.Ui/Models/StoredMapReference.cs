namespace Mulse.Ui.Models;

public static class StoredMapReference
{
    public static bool IsStoredDefinition(string? value)
    {
        if (value is null || !value.EndsWith("}}", StringComparison.Ordinal)) return false;
        var prefixLength = value.StartsWith("{{config:", StringComparison.Ordinal) ? "{{config:".Length
            : value.StartsWith("{{secret:", StringComparison.Ordinal) ? "{{secret:".Length : 0;
        if (prefixLength == 0 || value.Length <= prefixLength + 2) return false;
        return value.AsSpan(prefixLength, value.Length - prefixLength - 2).IndexOfAny("{}\r\n") < 0;
    }

    public static bool IsImportedMap(string? value)
    {
        const string prefix = "{{config:";
        if (value is null || !value.StartsWith(prefix, StringComparison.Ordinal) || !value.EndsWith("}}", StringComparison.Ordinal)) return false;
        var name = value.AsSpan(prefix.Length, value.Length - prefix.Length - 2);
        return name.StartsWith("biztalk-map.", StringComparison.OrdinalIgnoreCase)
            && name.Length > "biztalk-map.".Length && name.IndexOfAny("{}\r\n") < 0;
    }
}
