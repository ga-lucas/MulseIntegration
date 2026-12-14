namespace Mulse.Modules.Execution;

public sealed record FlowRoutingQuarantineState
{
    public string State { get; init; } = "Pending";
    public string Version { get; init; } = Guid.NewGuid().ToString("N");
    public string ExecutionId { get; init; } = "";
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? ResolvedAt { get; init; }
    public int UnmatchedCount { get; init; }
    public List<int> UnmatchedPayloadIndices { get; init; } = [];
    public string? ReleaseDefinitionHash { get; init; }
    public string? ReleaseEvidence { get; init; }
    public int PayloadCount { get; init; }
    public string? Evidence { get; init; }
    public PipelineDefinition? OriginalDefinition { get; init; }
    public PipelineDefinition? ReleaseDefinition { get; init; }
    public string? ParentCheckpointFlowId { get; init; }
    public string? ParentCheckpointKey { get; init; }
}
