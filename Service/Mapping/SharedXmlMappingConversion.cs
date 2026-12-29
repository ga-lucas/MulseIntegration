namespace Service.Mapping;

public sealed record SharedXmlMappingConversion(
    string MappingJson,
    string ShapeJson,
    string SourceSchemasJson,
    string TargetSchemasJson,
    string? SourceRoot,
    bool ValidateSource,
    bool ValidateTarget,
    IReadOnlyList<string> Warnings);

internal static class SharedMapImportDiagnostics
{
    internal const string ImportReview = "Review proposal only: scalar values, constants and record/repeat links were converted using the supplied schemas. No deployed policy association, BizTalk-equivalent output, or execution approval is established. Preview synthetic inputs and compare trusted expected outputs before using the map.";
    internal const string SharedReview = "Review-only shared-engine proposal for schema-backed scalar links, constants, first-occurrence selection, missing-value policies, supported formula trees/custom functions including parameterized RecordCount, RecordPosition, IndexValue and cumulative helpers, explicit empty output containers, supported repeat conditions, static nonrepeating target gates outside repeat scopes (including nested targets), and exact-one AnySourcePath predicates over direct repeating source records for those targets or paired target repeats, using either root-level selectors or records directly below the active target source record, all five legacy string operations, and nested or independent repeated records with scalar fields nested under supported nonrepeating target records. Repeated formulas include enclosing-repeat positions, descendant and non-enclosing-scope record counts, single-scope current/parent/root formula sources, nested and eligible non-enclosing-scope indexed selections, and bounded cumulative folds with optional record predicates. Compare complete output and failure behavior on representative inputs, then explicitly replace the owner; the original legacy definition is not modified.";

    internal static string OptionalToRequiredWarning(IReadOnlyCollection<string> links)
        => $"{links.Count} link(s) feed a required target from an optional source (for example {string.Join("; ", links.Take(3))}). Like BizTalk, the target element is omitted when the source is absent, so the output can then violate the target schema.";
}
