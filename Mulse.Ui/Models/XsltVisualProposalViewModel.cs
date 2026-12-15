namespace Mulse.Ui.Models;

public sealed record XsltVisualProposalRequestViewModel(string Xslt, IReadOnlyList<XsltVisualEditViewModel>? Edits = null);
public sealed record XsltVisualEditViewModel(string Id, string Value);
public sealed record XsltVisualFieldViewModel(string Id, string Label, string Value, int Line, int NodeIndex = -1);
public sealed record XsltVisualOutlineViewModel(int Depth, string Label, int Line);
public sealed record XsltVisualProposalResponseViewModel(string Classification, IReadOnlyList<string> Diagnostics,
    IReadOnlyList<XsltVisualOutlineViewModel> Outline, IReadOnlyList<XsltVisualFieldViewModel> Fields, string? ProposedXslt);
