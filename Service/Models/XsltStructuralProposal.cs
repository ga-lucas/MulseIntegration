using System.ComponentModel.DataAnnotations;

namespace Service.Models;

public sealed record XsltStructuralAnalysisRequest(
    [property: Required, StringLength(1_000_000)] string Xslt,
    [property: Required, StringLength(256)] string Owner,
    long Revision,
    [property: StringLength(1_000_000)] string? TargetSchema = null,
    bool StaticRootOnly = false);

public sealed record XsltStructuralParent(string Handle, string Name, int NodeIndex, int Line);
public sealed record XsltStructuralAnalysisResponse(Guid AnalysisId, IReadOnlyList<XsltStructuralParent> Parents);
public sealed record XsltStructuralAppendRequest(
    [property: Required, StringLength(1_000_000)] string Xslt,
    [property: Required, StringLength(256)] string Owner,
    long Revision,
    Guid AnalysisId,
    [property: Required, StringLength(4096)] string ParentHandle,
    [property: Required, StringLength(256)] string QualifiedName,
    [property: StringLength(1_000_000)] string? TargetSchema = null,
    bool StaticRootOnly = false);
public sealed record XsltStructuralAppendResponse(string ProposedXslt);
