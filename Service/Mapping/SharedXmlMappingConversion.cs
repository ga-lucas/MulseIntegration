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
    internal const string IterationWarning = "Iteration functoid(s) (FID 474) became RecordPosition: the 1-based position of the current record among its siblings under the same parent, as BizTalk's compiled position() reports it. Compare trusted expected outputs before use.";
    internal const string RecordCountWarning = "Record Count functoid(s) (FID 322) became RecordCount: the number of nodes at the counted source path (inside a repeating record, within the current record). No compiled BizTalk output was available to confirm this, in particular whether BizTalk counts inside a loop relative to the current record or across the whole message. Compare trusted expected outputs before use.";
    internal const string IndexWarning = "Index functoid(s) (FID 323) became IndexValue: the value at the index-th occurrence of each repeating ancestor, outermost first, taken from the schema's repeating levels (one index per level). This follows BizTalk's documented behavior; no compiled BizTalk output was available to confirm it, in particular how an index that is missing or out of range behaves (here the target is written empty). Compare trusted expected outputs before use.";
    internal const string SharedReview = "Review-only shared-engine proposal for schema-backed scalar links, constants, first-occurrence selection, missing-value policies, supported formula trees/custom functions including parameterized RecordCount, RecordPosition, IndexValue and cumulative helpers, explicit empty output containers, supported repeat conditions, static nonrepeating target gates outside repeat scopes (including nested targets), and exact-one AnySourcePath predicates over direct repeating source records for those targets or paired target repeats, using either root-level selectors or records directly below the active target source record, all five legacy string operations, and nested or independent repeated records with scalar fields nested under supported nonrepeating target records. Repeated formulas include enclosing-repeat positions, descendant and non-enclosing-scope record counts, single-scope current/parent/root formula sources, nested and eligible non-enclosing-scope indexed selections, and bounded cumulative folds with optional record predicates. Compare complete output and failure behavior on representative inputs, then explicitly replace the owner; the original legacy definition is not modified.";

    internal static string ScriptStubWarning(IReadOnlyCollection<string> pending)
        => $"{pending.Count} scripting functoid(s) were imported as unimplemented stubs ({string.Join(", ", pending.Take(8))}{(pending.Count > 8 ? ", ..." : string.Empty)}). The original C# or XSLT is kept as documentation only and is never run. Until each stub has a formula (or is deleted after its record is rebuilt), this map fails closed and cannot run: fill them in from the custom functions editor (an AI prompt is generated there) or replace the calls.";

    internal static string OptionalToRequiredWarning(IReadOnlyCollection<string> links)
        => $"{links.Count} link(s) feed a required target from an optional source (for example {string.Join("; ", links.Take(3))}). Like BizTalk, the target element is omitted when the source is absent, so the output can then violate the target schema.";

    internal static string AlwaysCreatedRecordWarning(IReadOnlyCollection<string> records)
        => $"{records.Count} optional target record(s) with no record link are always created, even when every source below them is absent (for example {string.Join("; ", records.Take(3))}). Compiled BizTalk output of unrelated partner maps does the same: the record is written unconditionally, any loop for a repeating child sits inside it, and only the fields below are guarded; it was not compared with this map's own compiled output. The target schema may still reject an empty record.";

    internal static string FirstOccurrenceWarning(IReadOnlyCollection<string> links)
        => $"{links.Count} direct link(s) read a field below a repeating source record with no record link, so only the first occurrence is mapped (for example {string.Join("; ", links.Take(3))}). Compiled BizTalk output observed for such links uses the first occurrence without a loop; it was not compared with this map's own compiled output.";

    internal static string OmittedRequiredWarning(IReadOnlyCollection<string> fields)
        => $"{fields.Count} required target element(s) have no link, constant or fixed value and are not written (for example {string.Join("; ", fields.Take(3))}). Compiled BizTalk output of unrelated partner maps omits such elements too, so the output can violate the target schema. Link them, or add a constant in the mapping editor, if the receiver needs them.";

    internal static string FixedValueWarning(IReadOnlyCollection<string> fields)
        => $"{fields.Count} required target element(s) with a fixed schema value were written as constants (for example {string.Join("; ", fields.Take(3))}). Compiled BizTalk output observed writes the fixed value of a required, unlinked element; it was not compared with this map's own compiled output. Default values and optional fixed values are still refused.";

    internal static string InferredRepeatWarning(IReadOnlyCollection<string> loops)
        => $"{loops.Count} record link(s) were inferred because fields below a repeating source record are linked into a repeating target record without a record link (for example {string.Join("; ", loops.Take(3))}). Compiled BizTalk output of unrelated partner maps loops this way; it was not compared with this map's own compiled output. Review them under Repeating records.";

    internal static string LoopingFunctoidWarning(int count)
        => $"{count} Looping functoid(s) (FID 424) with a single record input were converted to a plain record link: one target record per source record. Compare trusted expected outputs before use.";

    internal static string MassCopyWarning(int count, int links)
        => $"{count} Mass Copy functoid(s) (FID 802) were expanded into {links} explicit record and field link(s) by matching the source and target record structure (identical qualified names, kinds and order). BizTalk copies the source nodes verbatim, so anything outside the declared schemas (undeclared elements, comments, exact whitespace) is not carried over, and optional values follow the normal missing-value rules. Edit the expanded links in the Mapping Designer; compare trusted expected outputs before use.";

    internal static string CumulativeWarning(IEnumerable<int> fids)
        => $"Cumulative functoid(s) (FID {string.Join(", ", fids.Order())}) became CumulativeSum/Average/Min/Max/Concat formulas that fold the value over every matching source node (computed or conditional inputs are folded per source record). No compiled BizTalk output was available to confirm the exact behavior, in particular inside a loop (relative to the current record versus across the whole message) or what the optional second (scope) input changes. Compare trusted expected outputs before use.";

    internal static string FunctoidFormulaWarning(int targets, IReadOnlyCollection<int> fids)
        => $"Functoid formulas were converted for {targets} target(s) (FID {string.Join(", ", fids.Order())}). Their behavior ports the helper code BizTalk compiled into other maps; it has not been compared with this map's compiled output. Current-date functions use the Mulse host's local time. Compare trusted expected outputs before use.";

    internal static string UnverifiedFunctoidWarning(IReadOnlyCollection<int> fids)
        => $"FID {string.Join(", ", fids.Order())} follow the functoid's documented behavior; no compiled BizTalk helper for them was available to compare. Check their outputs against trusted expected data first.";

    internal static string ValueMappingWarning(IReadOnlyCollection<int> fids)
        => $"Value Mapping functoid(s) (FID {string.Join(", ", fids.Order())}) became conditional targets: the target is written only when the condition equals the text 'true' (BizTalk's compiled test), and nothing is written otherwise. FID 374 (flattening) is converted with the same per-record behavior, which is only equivalent while its inputs are single values in scope. A missing value input reads as empty text. Compare trusted expected outputs before use.";

    internal static string RecordGateWarning(IReadOnlyCollection<string> records)
        => $"{records.Count} target record(s) are written only when a logical functoid linked to the record is true (for example {string.Join("; ", records.Take(3))}); inside a repeating record the condition is evaluated once per repeated record. Compiled BizTalk output of unrelated partner maps wraps the record in such a test; it was not compared with this map's own compiled output.";

    internal static string RequiredRecordGateWarning(IReadOnlyCollection<string> records)
        => $"Conditional record(s) {string.Join("; ", records.Take(3))} are required by the target schema, so output is invalid whenever the condition is false.";

    internal static string RangedRecordGateWarning(IReadOnlyCollection<string> records)
        => $"Record(s) {string.Join("; ", records.Take(3))} are switched on by a functoid fed from a repeating source list: each list entry is tested and the record is written once when one passes. BizTalk would write the record once per passing entry; the native map stops with an error when two or more pass, because the target schema allows the record once.";
}
