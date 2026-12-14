namespace Mulse.Ui.Models;

public sealed record RoutingQuarantineViewModel(string Id, string FlowId, string ExecutionId, string State, string Version,
    DateTimeOffset CreatedAt, DateTimeOffset? ResolvedAt, int PayloadCount, int UnmatchedCount, string? Evidence,
        string? ReleaseDefinitionHash = null, string? ReleaseEvidence = null);
public sealed record RoutingQuarantinePayloadViewModel(string Name, string ContentBase64, string ContentType, Dictionary<string, string> Metadata);
public sealed record RoutingQuarantineDetailViewModel(RoutingQuarantineViewModel Summary, IReadOnlyList<RoutingQuarantinePayloadViewModel> Payloads,
    IReadOnlyList<int> UnmatchedPayloadIndices);
public sealed record RoutingQuarantinePreviewViewModel(string Version, string DefinitionHash, IReadOnlyList<int> RouteCounts, int UnmatchedCount);
public sealed record RoutingQuarantineActionViewModel(string Confirmation, string Evidence, string Version, string? DefinitionHash = null);
