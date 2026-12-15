using System.ComponentModel.DataAnnotations;

namespace Service.Models;

public sealed record XsltVisualProposalRequest(
    [property: Required, StringLength(1_000_000)] string Xslt,
    IReadOnlyList<XsltVisualEdit>? Edits = null);
public sealed record XsltVisualEdit(string Id, string Value);
public sealed record XsltVisualField(string Id, string Label, string Value, int Line, int NodeIndex = -1);
public sealed record XsltVisualOutline(int Depth, string Label, int Line);
public sealed record XsltVisualProposalResponse(string Classification, IReadOnlyList<string> Diagnostics,
    IReadOnlyList<XsltVisualOutline> Outline, IReadOnlyList<XsltVisualField> Fields, string? ProposedXslt);
