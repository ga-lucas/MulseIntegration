namespace Service.Models;

public sealed record RoutingQuarantineSummary(string Id, string FlowId, string ExecutionId, string State, string Version,
    DateTimeOffset CreatedAt, DateTimeOffset? ResolvedAt, int PayloadCount, int UnmatchedCount, string? Evidence,
        string? ReleaseDefinitionHash = null, string? ReleaseEvidence = null);
public sealed record RoutingQuarantineDetail(RoutingQuarantineSummary Summary, IReadOnlyList<FlowOrchestrationPayloadSnapshot> Payloads,
    IReadOnlyList<int> UnmatchedPayloadIndices);
public sealed record RoutingQuarantinePreview(string Version, string DefinitionHash, IReadOnlyList<int> RouteCounts, int UnmatchedCount);
public sealed record RoutingQuarantineAction(string Confirmation, string Evidence, string Version, string? DefinitionHash = null);
