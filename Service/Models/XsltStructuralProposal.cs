using System.ComponentModel.DataAnnotations;

namespace Service.Models;

public sealed record XsltStructuralAnalysisRequest(
    [property: Required, StringLength(1_000_000)] string Xslt,
    [property: Required, StringLength(256)] string Owner,
    long Revision,
    [property: StringLength(1_000_000)] string? TargetSchema = null,
    bool StaticRootOnly = false,
    bool StaticRootRemovalOnly = false,
    bool StaticRootConnectOnly = false,
    [property: StringLength(1_000_000)] string? SourceSchema = null,
    [property: StringLength(2048)] string? SourcePath = null,
    [property: StringLength(2048)] string? TargetPath = null,
    bool StaticRootReorderOnly = false,
    bool StaticRootRepeatOnly = false,
    IReadOnlyDictionary<string, string>? RepeatNamespaces = null);

public sealed record XsltStructuralParent(string Handle, string Name, int NodeIndex, int Line, string Path = "", int ParentNodeIndex = -1, int SiblingIndex = -1);
public sealed record XsltStructuralAnalysisResponse(Guid AnalysisId, IReadOnlyList<XsltStructuralParent> Parents);
public sealed record XsltStructuralAppendRequest(
    [property: Required, StringLength(1_000_000)] string Xslt,
    [property: Required, StringLength(256)] string Owner,
    long Revision,
    Guid AnalysisId,
    [property: Required, StringLength(4096)] string ParentHandle,
    [property: Required, StringLength(256)] string QualifiedName,
    [property: StringLength(1_000_000)] string? TargetSchema = null,
    bool StaticRootOnly = false,
    bool StaticRootRemovalOnly = false,
    [property: StringLength(65_536)] string? LiteralText = null);
public sealed record XsltStructuralRemoveRequest(
    [property: Required, StringLength(1_000_000)] string Xslt,
    [property: Required, StringLength(256)] string Owner,
    long Revision,
    Guid AnalysisId,
    [property: Required, StringLength(4096)] string ParentHandle,
    [property: StringLength(1_000_000)] string? TargetSchema = null);
public sealed record XsltStructuralConnectRequest(
    [property: Required, StringLength(1_000_000)] string Xslt,
    [property: Required, StringLength(256)] string Owner,
    long Revision,
    Guid AnalysisId,
    [property: Required, StringLength(4096)] string TargetHandle,
    [property: Required, StringLength(1_000_000)] string SourceSchema,
    [property: Required, StringLength(2048)] string SourcePath,
    [property: Required, StringLength(1_000_000)] string TargetSchema,
    [property: Required, StringLength(2048)] string TargetPath);
public sealed record XsltStructuralReorderRequest(
    [property: Required, StringLength(1_000_000)] string Xslt,
    [property: Required, StringLength(256)] string Owner,
    long Revision,
    Guid AnalysisId,
    [property: Required, StringLength(4096)] string ElementHandle,
    [property: Required, StringLength(4096)] string AdjacentHandle,
    [property: StringLength(1_000_000)] string? TargetSchema = null);
public sealed record XsltStructuralRepeatRequest(
    [property: Required, StringLength(1_000_000)] string Xslt,
    [property: Required, StringLength(256)] string Owner,
    long Revision,
    Guid AnalysisId,
    [property: Required, StringLength(4096)] string ElementHandle,
    [property: Required, StringLength(2048)] string SourcePath,
    IReadOnlyDictionary<string, string>? RepeatNamespaces = null);
public sealed record XsltStructuralAppendResponse(string ProposedXslt);
