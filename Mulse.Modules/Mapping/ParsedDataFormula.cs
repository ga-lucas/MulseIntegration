using System.Text.Json.Nodes;

namespace Mulse.Modules.Mapping;

public sealed class ParsedDataFormulaExpression
{
    public string Kind { get; set; } = "Source";
    public string? SourcePath { get; set; }
    public string? Constant { get; set; }
    public string? Function { get; set; }
    public string? Name { get; set; }
    public List<ParsedDataFormulaExpression> Arguments { get; set; } = [];
}

public sealed class ParsedDataFormulaFunction
{
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public List<ParsedDataFormulaParameter> Parameters { get; set; } = [];
    public ParsedDataFormulaExpression? Body { get; set; }
    public string? OriginalSource { get; set; }
    public string? OriginalSourceLanguage { get; set; }
    public List<string> Usages { get; set; } = [];
}

public sealed class ParsedDataFormulaParameter
{
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
}

internal sealed record ParsedDataFormulaRepeatScope(string SourcePath, JsonNode? Context, JsonArray Records, int Index);

internal static class ParsedDataFormulaValues
{
    public static string? ToText(JsonNode? value, CancellationToken cancellationToken = default)
    {
        if (StructuredXml.IsStructuredElement(value)) return StructuredXml.ElementStringValue(value!, cancellationToken);
        if (value is not JsonValue scalar) return null;
        if (scalar.TryGetValue<string>(out var text)) return text;
        if (scalar.TryGetValue<bool>(out var boolean)) return boolean ? "true" : "false";
        if (scalar.TryGetValue<decimal>(out var number)) return number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return scalar.ToJsonString();
    }
}
