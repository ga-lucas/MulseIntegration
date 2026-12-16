using System.ComponentModel.DataAnnotations;

namespace Service.Models;

public sealed record XmlMapWorkspaceRequest(
    [property: Required] string Module,
    Dictionary<string, string> Settings,
    [property: Required, StringLength(1_000_000)] string SampleXml,
    [property: StringLength(1_000_000)] string? ExpectedXml = null,
    string? SelectionValue = null);

public sealed record XmlMapWorkspaceComparisonDiagnostics(
    string ActualFormat, string ExpectedFormat, bool ActualFormatValid, bool ExpectedFormatValid,
    bool FormatsMatch, bool Matches, string? Diagnostic);

public sealed record XmlMapWorkspaceResponse(string OutputXml, string? Xslt, bool? MatchesExpected,
    string Renderer, string? SelectionValue, IReadOnlyList<XmlMapStagePreview>? Stages = null,
    XmlMapWorkspaceComparisonDiagnostics? ComparisonDiagnostics = null);

public sealed record XmlMapStagePreview(int Stage, string Renderer, string OutputXml, string Xslt);

public sealed record XmlMappingCompileRequest([property: Required, StringLength(1_048_576)] string MappingJson);
public sealed record XmlMappingCompiledResponse(string Xslt);
