namespace Mulse.Ui.Models;

public sealed record XsltVisualProposalRequestViewModel(string Xslt, IReadOnlyList<XsltVisualEditViewModel>? Edits = null, XsltVisualConnectionViewModel? Connection = null, XsltVisualTransformViewModel? Transform = null, string? RemoveAttributeId = null);
public sealed record XsltVisualEditViewModel(string Id, string Value);
public sealed record XsltVisualConnectionViewModel(string Id, string SourcePath, IReadOnlyDictionary<string, string>? Namespaces = null);
public sealed record XsltVisualTransformViewModel(string Id, string Operation);
public sealed record XsltVisualFieldViewModel(string Id, string Label, string Value, int Line, int NodeIndex = -1, bool CanConnect = false, string? Transform = null);
public sealed record XsltVisualOutlineViewModel(int Depth, string Label, int Line);
public sealed record XsltVisualProposalResponseViewModel(string Classification, IReadOnlyList<string> Diagnostics,
    IReadOnlyList<XsltVisualOutlineViewModel> Outline, IReadOnlyList<XsltVisualFieldViewModel> Fields, string? ProposedXslt);

public sealed record XsltStructuralAnalysisRequestViewModel(string Xslt, string Owner, long Revision, string? TargetSchema = null, bool StaticRootOnly = false, bool StaticRootRemovalOnly = false, bool StaticRootConnectOnly = false, string? SourceSchema = null, string? SourcePath = null, string? TargetPath = null, bool StaticRootReorderOnly = false, bool StaticRootRepeatOnly = false, IReadOnlyDictionary<string, string>? RepeatNamespaces = null);
public sealed record XsltStructuralParentViewModel(string Handle, string Name, int NodeIndex, int Line, string Path = "", int ParentNodeIndex = -1, int SiblingIndex = -1);
public sealed record XsltStructuralAnalysisResponseViewModel(Guid AnalysisId, IReadOnlyList<XsltStructuralParentViewModel> Parents);
public sealed record XsltStructuralAppendRequestViewModel(string Xslt, string Owner, long Revision, Guid AnalysisId,
    string ParentHandle, string QualifiedName, string? TargetSchema = null, bool StaticRootOnly = false, bool StaticRootRemovalOnly = false, string? LiteralText = null);
public sealed record XsltStructuralRemoveRequestViewModel(string Xslt, string Owner, long Revision, Guid AnalysisId,
    string ParentHandle, string? TargetSchema = null);
public sealed record XsltStructuralConnectRequestViewModel(string Xslt, string Owner, long Revision, Guid AnalysisId,
    string TargetHandle, string SourceSchema, string SourcePath, string TargetSchema, string TargetPath);
public sealed record XsltStructuralReorderRequestViewModel(string Xslt, string Owner, long Revision, Guid AnalysisId,
    string ElementHandle, string AdjacentHandle, string? TargetSchema = null);
public sealed record XsltStructuralRepeatRequestViewModel(string Xslt, string Owner, long Revision, Guid AnalysisId,
    string ElementHandle, string SourcePath, IReadOnlyDictionary<string, string>? RepeatNamespaces = null);
public sealed record XsltStructuralAppendResponseViewModel(string ProposedXslt);
