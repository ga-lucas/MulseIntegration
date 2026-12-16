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
    private sealed record HandleData(Guid AnalysisId, string Owner, long Revision, string SourceHash, string? SchemaHash, int NodeIndex, bool StaticRootOnly = false);

    public XsltStructuralAnalysisResponse Analyze(XsltStructuralAnalysisRequest request, CancellationToken cancellationToken)
    {
        Validate(request.Xslt, request.Owner, request.Revision, request.TargetSchema);
        var analysis = XsltStructuralInsertion.Analyze(request.Xslt, cancellationToken);
        var id = Guid.NewGuid();
        var sourceHash = Hash(request.Xslt);
        var schemaHash = request.TargetSchema is null ? null : Hash(request.TargetSchema);
        var parents = new List<XsltStructuralParent>(analysis.Parents.Count);
        foreach (var parent in analysis.Parents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var data = new HandleData(id, request.Owner, request.Revision, sourceHash, schemaHash, parent.NodeIndex, request.StaticRootOnly);
            parents.Add(new(_protector.Protect(JsonSerializer.Serialize(data), HandleLifetime), parent.Name.ToString(), parent.NodeIndex, parent.Line));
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
            || data.StaticRootOnly != request.StaticRootOnly)
            throw new ArgumentException("The structural analysis no longer matches the owner, revision, source, target schema or operation mode; analyze again.");
        var analysis = XsltStructuralInsertion.Analyze(request.Xslt, cancellationToken);
        var parent = analysis.Parents.SingleOrDefault(item => item.NodeIndex == data.NodeIndex)
            ?? throw new ArgumentException("The structural parent is no longer available; analyze again.");
        var proposed = request.TargetSchema is not null
            ? analysis.AppendWithTargetSchema(request.Xslt, parent.Handle, request.QualifiedName, request.TargetSchema, cancellationToken)
            : request.StaticRootOnly
                ? analysis.AppendToStaticRoot(request.Xslt, parent.Handle, request.QualifiedName, cancellationToken)
                : analysis.Append(request.Xslt, parent.Handle, request.QualifiedName, false, cancellationToken);
        return new(proposed);
    }

    private static void Validate(string source, string owner, long revision, string? schema)
    {
        if (string.IsNullOrWhiteSpace(source) || source.Length > SourceLimit)
            throw new ArgumentException("Supply inline XSLT of at most 1,000,000 characters.");
        if (string.IsNullOrWhiteSpace(owner) || owner.Length > 256 || revision < 0)
            throw new ArgumentException("Supply a draft owner identity and non-negative revision.");
        if (schema is not null && (string.IsNullOrWhiteSpace(schema) || schema.Length > SourceLimit))
            throw new ArgumentException("The explicitly selected target schema must contain at most 1,000,000 characters.");
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
