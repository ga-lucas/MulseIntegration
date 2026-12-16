using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Service.Models;

namespace Service.Mapping;

internal sealed class XsltStructuralProposal(IDataProtectionProvider provider)
{
    private const int SourceLimit = 1_000_000;
    private static readonly TimeSpan HandleLifetime = TimeSpan.FromMinutes(20);
    private readonly ITimeLimitedDataProtector _protector = provider.CreateProtector("Mulse.Xslt.StructuralParent.v1").ToTimeLimitedDataProtector();
    private sealed record HandleData(Guid AnalysisId, string Owner, long Revision, string SourceHash, string? SchemaHash, int NodeIndex,
        bool StaticRootOnly = false, bool StaticRootRemovalOnly = false, bool StaticRootConnectOnly = false, string? SourceSchemaHash = null,
        string? SourcePath = null, string? TargetPath = null, bool StaticRootReorderOnly = false);

    public XsltStructuralAnalysisResponse Analyze(XsltStructuralAnalysisRequest request, CancellationToken cancellationToken)
    {
        Validate(request.Xslt, request.Owner, request.Revision, request.TargetSchema, request.SourceSchema);
        if (new[] { request.StaticRootOnly, request.StaticRootRemovalOnly, request.StaticRootConnectOnly, request.StaticRootReorderOnly }.Count(enabled => enabled) > 1)
            throw new ArgumentException("Select one structural operation mode at a time.");
        if (request.StaticRootConnectOnly && (request.SourceSchema is null || request.TargetSchema is null
            || string.IsNullOrWhiteSpace(request.SourcePath) || string.IsNullOrWhiteSpace(request.TargetPath)))
            throw new ArgumentException("Select source and target schemas and fields before analyzing field connections.");
        var analysis = XsltStructuralInsertion.Analyze(request.Xslt, cancellationToken, request.StaticRootOnly, request.StaticRootRemovalOnly,
            request.StaticRootConnectOnly, request.StaticRootReorderOnly);
        var id = Guid.NewGuid();
        var sourceHash = Hash(request.Xslt);
        var schemaHash = request.TargetSchema is null ? null : Hash(request.TargetSchema);
        var candidates = request.StaticRootConnectOnly
            ? analysis.MatchingConnectionTargets(request.SourceSchema!, request.SourcePath!, request.TargetSchema!, request.TargetPath!, cancellationToken)
            : analysis.Parents;
        var parents = new List<XsltStructuralParent>(candidates.Count);
        foreach (var parent in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var data = new HandleData(id, request.Owner, request.Revision, sourceHash, schemaHash, parent.NodeIndex,
                request.StaticRootOnly, request.StaticRootRemovalOnly, request.StaticRootConnectOnly,
                request.SourceSchema is null ? null : Hash(request.SourceSchema), request.SourcePath, request.TargetPath, request.StaticRootReorderOnly);
            parents.Add(new(_protector.Protect(JsonSerializer.Serialize(data), HandleLifetime), parent.Name.ToString(), parent.NodeIndex, parent.Line,
                parent.Path, parent.ParentNodeIndex, parent.SiblingIndex));
        }
        return new(id, parents);
    }

    public XsltStructuralAppendResponse Append(XsltStructuralAppendRequest request, CancellationToken cancellationToken)
    {
        Validate(request.Xslt, request.Owner, request.Revision, request.TargetSchema);
        if (request.AnalysisId == Guid.Empty || string.IsNullOrEmpty(request.ParentHandle) || request.ParentHandle.Length > 4096)
            throw new ArgumentException("Supply a current structural analysis and parent handle.");
        HandleData data;
        try
        {
            data = JsonSerializer.Deserialize<HandleData>(_protector.Unprotect(request.ParentHandle))
                ?? throw new ArgumentException("The structural parent handle is invalid or expired; analyze again.");
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException or FormatException)
        {
            throw new ArgumentException("The structural parent handle is invalid or expired; analyze again.", exception);
        }
        if (data.AnalysisId != request.AnalysisId || data.Owner != request.Owner || data.Revision != request.Revision
            || data.SourceHash != Hash(request.Xslt) || data.SchemaHash != (request.TargetSchema is null ? null : Hash(request.TargetSchema))
            || data.StaticRootOnly != request.StaticRootOnly || data.StaticRootRemovalOnly != request.StaticRootRemovalOnly
            || data.StaticRootConnectOnly || data.StaticRootReorderOnly || data.SourceSchemaHash is not null)
            throw new ArgumentException("The structural analysis no longer matches the owner, revision, source, target schema or operation mode; analyze again.");
        var analysis = XsltStructuralInsertion.Analyze(request.Xslt, cancellationToken, request.StaticRootOnly, request.StaticRootRemovalOnly);
        var parent = analysis.Parents.SingleOrDefault(item => item.NodeIndex == data.NodeIndex)
            ?? throw new ArgumentException("The structural parent is no longer available; analyze again.");
        if (request.StaticRootRemovalOnly)
            throw new ArgumentException("Use the structural remove operation for a removal analysis.");
        var proposed = request.TargetSchema is not null
            ? analysis.AppendWithTargetSchema(request.Xslt, parent.Handle, request.QualifiedName, request.TargetSchema, cancellationToken)
            : request.StaticRootOnly
                ? analysis.AppendToStaticOutputPath(request.Xslt, parent.Handle, request.QualifiedName, cancellationToken)
                : analysis.Append(request.Xslt, parent.Handle, request.QualifiedName, false, cancellationToken);
        return new(proposed);
    }

    public XsltStructuralAppendResponse Remove(XsltStructuralRemoveRequest request, CancellationToken cancellationToken)
    {
        Validate(request.Xslt, request.Owner, request.Revision, request.TargetSchema);
        if (request.AnalysisId == Guid.Empty || string.IsNullOrEmpty(request.ParentHandle) || request.ParentHandle.Length > 4096)
            throw new ArgumentException("Supply a current structural analysis and removal target handle.");
        HandleData data;
        try
        {
            data = JsonSerializer.Deserialize<HandleData>(_protector.Unprotect(request.ParentHandle))
                ?? throw new ArgumentException("The structural removal handle is invalid or expired; analyze again.");
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException or FormatException)
        {
            throw new ArgumentException("The structural removal handle is invalid or expired; analyze again.", exception);
        }
        if (data.AnalysisId != request.AnalysisId || data.Owner != request.Owner || data.Revision != request.Revision
            || data.SourceHash != Hash(request.Xslt) || data.SchemaHash != (request.TargetSchema is null ? null : Hash(request.TargetSchema))
            || data.StaticRootOnly || !data.StaticRootRemovalOnly || data.StaticRootConnectOnly || data.StaticRootReorderOnly || data.SourceSchemaHash is not null)
            throw new ArgumentException("The structural removal analysis no longer matches the owner, revision, source or target schema; analyze again.");
        var analysis = XsltStructuralInsertion.Analyze(request.Xslt, cancellationToken, staticRootRemovalOnly: true);
        var element = analysis.Parents.SingleOrDefault(item => item.NodeIndex == data.NodeIndex)
            ?? throw new ArgumentException("The structural removal target is no longer available; analyze again.");
        return new(analysis.RemoveStaticRootChild(request.Xslt, element.Handle, request.TargetSchema, cancellationToken));
    }

    public XsltStructuralAppendResponse Connect(XsltStructuralConnectRequest request, CancellationToken cancellationToken)
    {
        Validate(request.Xslt, request.Owner, request.Revision, request.TargetSchema, request.SourceSchema);
        if (string.IsNullOrWhiteSpace(request.TargetSchema) || string.IsNullOrWhiteSpace(request.SourceSchema))
            throw new ArgumentException("Select both source and target schemas before proposing a field connection.");
        if (request.AnalysisId == Guid.Empty || string.IsNullOrEmpty(request.TargetHandle) || request.TargetHandle.Length > 4096)
            throw new ArgumentException("Supply a current structural analysis and target field handle.");
        HandleData data;
        try
        {
            data = JsonSerializer.Deserialize<HandleData>(_protector.Unprotect(request.TargetHandle))
                ?? throw new ArgumentException("The field connection handle is invalid or expired; analyze again.");
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException or FormatException)
        {
            throw new ArgumentException("The field connection handle is invalid or expired; analyze again.", exception);
        }
        if (data.AnalysisId != request.AnalysisId || data.Owner != request.Owner || data.Revision != request.Revision
            || data.SourceHash != Hash(request.Xslt) || data.SchemaHash != Hash(request.TargetSchema)
            || data.SourceSchemaHash != Hash(request.SourceSchema) || data.SourcePath != request.SourcePath || data.TargetPath != request.TargetPath
            || data.StaticRootOnly || data.StaticRootRemovalOnly || !data.StaticRootConnectOnly || data.StaticRootReorderOnly)
            throw new ArgumentException("The field connection analysis no longer matches the owner, revision, source, schemas or operation mode; analyze again.");
        var analysis = XsltStructuralInsertion.Analyze(request.Xslt, cancellationToken, staticRootConnectOnly: true);
        var target = analysis.Parents.SingleOrDefault(item => item.NodeIndex == data.NodeIndex)
            ?? throw new ArgumentException("The target field is no longer available; analyze again.");
        return new(analysis.ConnectStaticRootField(request.Xslt, target.Handle, request.SourceSchema, request.SourcePath,
            request.TargetSchema, request.TargetPath, cancellationToken));
    }

    public XsltStructuralAppendResponse Reorder(XsltStructuralReorderRequest request, CancellationToken cancellationToken)
    {
        Validate(request.Xslt, request.Owner, request.Revision, request.TargetSchema);
        if (request.AnalysisId == Guid.Empty || string.IsNullOrEmpty(request.ElementHandle) || request.ElementHandle.Length > 4096
            || string.IsNullOrEmpty(request.AdjacentHandle) || request.AdjacentHandle.Length > 4096)
            throw new ArgumentException("Supply a current structural analysis and two adjacent element handles.");
        var elementData = Unprotect(request.ElementHandle, "reorder element");
        var adjacentData = Unprotect(request.AdjacentHandle, "adjacent reorder element");
        var schemaHash = request.TargetSchema is null ? null : Hash(request.TargetSchema);
        if (!MatchesReorder(elementData, request, schemaHash) || !MatchesReorder(adjacentData, request, schemaHash)
            || elementData.AnalysisId != adjacentData.AnalysisId || elementData.NodeIndex == adjacentData.NodeIndex)
            throw new ArgumentException("The reorder analysis no longer matches the owner, revision, source, target schema or operation mode; analyze again.");
        var analysis = XsltStructuralInsertion.Analyze(request.Xslt, cancellationToken, staticRootReorderOnly: true);
        var element = analysis.Parents.SingleOrDefault(item => item.NodeIndex == elementData.NodeIndex)
            ?? throw new ArgumentException("The selected reorder element is no longer available; analyze again.");
        var adjacent = analysis.Parents.SingleOrDefault(item => item.NodeIndex == adjacentData.NodeIndex)
            ?? throw new ArgumentException("The adjacent reorder element is no longer available; analyze again.");
        return new(analysis.ReorderStaticRootSiblings(request.Xslt, element.Handle, adjacent.Handle, request.TargetSchema, cancellationToken));
    }

    private HandleData Unprotect(string handle, string label)
    {
        try
        {
            return JsonSerializer.Deserialize<HandleData>(_protector.Unprotect(handle))
                ?? throw new ArgumentException($"The {label} handle is invalid or expired; analyze again.");
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException or FormatException)
        {
            throw new ArgumentException($"The {label} handle is invalid or expired; analyze again.", exception);
        }
    }

    private static bool MatchesReorder(HandleData data, XsltStructuralReorderRequest request, string? schemaHash)
        => data.AnalysisId == request.AnalysisId && data.Owner == request.Owner && data.Revision == request.Revision
            && data.SourceHash == Hash(request.Xslt) && data.SchemaHash == schemaHash
            && !data.StaticRootOnly && !data.StaticRootRemovalOnly && !data.StaticRootConnectOnly
            && data.StaticRootReorderOnly && data.SourceSchemaHash is null;

    private static void Validate(string source, string owner, long revision, string? schema, string? sourceSchema = null)
    {
        if (string.IsNullOrWhiteSpace(source) || source.Length > SourceLimit)
            throw new ArgumentException("Supply inline XSLT of at most 1,000,000 characters.");
        if (string.IsNullOrWhiteSpace(owner) || owner.Length > 256 || revision < 0)
            throw new ArgumentException("Supply a draft owner identity and non-negative revision.");
        if (schema is not null && (string.IsNullOrWhiteSpace(schema) || schema.Length > SourceLimit))
            throw new ArgumentException("The explicitly selected target schema must contain at most 1,000,000 characters.");
        if (sourceSchema is not null && (string.IsNullOrWhiteSpace(sourceSchema) || sourceSchema.Length > SourceLimit))
            throw new ArgumentException("The explicitly selected source schema must contain at most 1,000,000 characters.");
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
