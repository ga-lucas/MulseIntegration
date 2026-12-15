namespace Mulse.Ui.Models;

public sealed record XmlMapWorkspaceRequestViewModel(string Module, Dictionary<string, string> Settings,
    string SampleXml, string? ExpectedXml = null, string? SelectionValue = null);

public sealed record XmlMapWorkspaceResponseViewModel(string OutputXml, string? Xslt, bool? MatchesExpected,
    string Renderer, string? SelectionValue, IReadOnlyList<XmlMapStagePreviewViewModel>? Stages = null);

public sealed record XmlMapStagePreviewViewModel(int Stage, string Renderer, string OutputXml, string Xslt);

public sealed record XmlMappingCompileRequestViewModel(string MappingJson);
public sealed record XmlMappingCompiledViewModel(string Xslt);
