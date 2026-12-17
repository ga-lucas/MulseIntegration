namespace Mulse.Ui.Models;

public static class StoredMapReference
{
    public static bool IsImportedMap(string? value)
    {
        const string prefix = "{{config:";
        if (value is null || !value.StartsWith(prefix, StringComparison.Ordinal) || !value.EndsWith("}}", StringComparison.Ordinal)) return false;
        var name = value.AsSpan(prefix.Length, value.Length - prefix.Length - 2);
        return name.StartsWith("biztalk-map.", StringComparison.OrdinalIgnoreCase)
            && name.Length > "biztalk-map.".Length && name.IndexOfAny("{}\r\n") < 0;
    }
}
