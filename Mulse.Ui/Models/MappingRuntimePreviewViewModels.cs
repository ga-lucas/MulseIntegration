namespace Mulse.Ui.Models;

public sealed record MappingRuntimePreviewPayloadViewModel(
    string Name, string Content, string ContentType, Dictionary<string, string> Metadata);

public sealed record MappingRuntimePreviewRequestViewModel(
    int Version, string Backend, string ExecutionMode, Dictionary<string, string> Settings,
    IReadOnlyList<MappingRuntimePreviewPayloadViewModel> Inputs, IReadOnlyList<string>? ExpectedOutputs = null,
    bool AllowTrustedPlugins = false, IReadOnlyList<string>? ExpectedOutputContentTypes = null);

public sealed record MappingRuntimePreviewOutputViewModel(
    string Name, string Content, string ContentType, IReadOnlyDictionary<string, string> Metadata);

public sealed record MappingRuntimePreviewCallViewModel(string Module, int InputCount, IReadOnlyList<string> SelectionValues);

public sealed record MappingRuntimePreviewDiagnosticsViewModel(
    int InputCount, int OutputCount, int? LeftRowCount = null, int? RightRowCount = null,
    int? MatchedPairCount = null, int? UnmatchedLeftCount = null, int? UnmatchedRightCount = null,
    string? JoinKind = null, string? Cardinality = null, string? DispatchBatchMode = null,
    IReadOnlyList<MappingRuntimePreviewCallViewModel>? Calls = null);

public sealed record MappingRuntimePreviewOutputComparisonViewModel(
    int OutputIndex, string ActualContentType, string ExpectedContentType, string ActualFormat, string ExpectedFormat,
    bool ActualFormatValid, bool ExpectedFormatValid, bool FormatsMatch, bool Matches, string? Diagnostic);

public sealed record MappingRuntimePreviewComparisonDiagnosticsViewModel(
    int ActualOutputCount, int ExpectedOutputCount, bool OutputCountMatches,
    IReadOnlyList<MappingRuntimePreviewOutputComparisonViewModel> Outputs);

public sealed record MappingRuntimePreviewResponseViewModel(
    int Version, string Backend, string ExecutionMode, IReadOnlyList<MappingRuntimePreviewOutputViewModel> Outputs,
    MappingRuntimePreviewDiagnosticsViewModel Diagnostics, bool? MatchesExpected, string? ExecutionWarning = null,
    MappingRuntimePreviewComparisonDiagnosticsViewModel? ComparisonDiagnostics = null);
