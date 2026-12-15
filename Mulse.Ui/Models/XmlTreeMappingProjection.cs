namespace Mulse.Ui.Models;

/// <summary>Projects XML mappings for inspection without converting or modifying their authoritative definition.</summary>
public static class XmlTreeMappingProjection
{
    public static IReadOnlyList<object> Items(XmlMappingViewModel map) => map.Fields.Cast<object>().Concat(map.Repeats).Concat(map.RecordConditions).ToArray();

    public static IReadOnlyList<TreeMappingConnection> Connections(XmlMappingViewModel map) => Items(map).Select(item => item switch
    {
        XmlFieldMappingViewModel field => new TreeMappingConnection(
            field.Expression is not null ? "Formula" : field.Constant is not null ? "Constant" : "Field",
            Target(map, field.TargetPath),
            field.Expression is not null ? XmlFormula.SourcePaths(field.Expression).Distinct(StringComparer.Ordinal).ToArray()
                : field.Constant is null && !string.IsNullOrEmpty(field.SourcePath) ? [field.SourcePath] : [],
            $"{(field.Condition is null ? "No field condition" : "Conditional field")}; {field.Operations.Count} operation(s); missing: {field.MissingValueBehavior}{(field.FirstOccurrence ? "; first occurrence" : "")}", $"Select XML field {Target(map, field.TargetPath)}"),
        XmlRepeatMappingViewModel repeat => new TreeMappingConnection("Repeat", Target(map, repeat.TargetPath),
            string.IsNullOrEmpty(repeat.SourcePath) ? [] : [repeat.SourcePath], "Repeating XML record", $"Select XML repeat {Target(map, repeat.TargetPath)}"),
        XmlRecordConditionViewModel record => new TreeMappingConnection("Record condition", Target(map, record.TargetPath), [],
            record.Condition is null ? "Missing condition" : "Conditional XML record; condition inputs not shown as value links", $"Select XML record condition {Target(map, record.TargetPath)}"),
        _ => throw new InvalidOperationException("Unknown XML mapping item.")
    }).ToArray();

    private static string Target(XmlMappingViewModel map, string target) => "/" + map.TargetRoot + (string.IsNullOrEmpty(target) ? "" : "/" + target.TrimStart('/'));
}
