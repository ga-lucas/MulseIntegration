namespace Service.Models;

public sealed record ConditionGroup(string Name, string ConditionJson);
public sealed record ConditionSample(string Name, string Content, string ContentType, Dictionary<string, string> Metadata);
public sealed record ConditionPreviewRequest(IReadOnlyList<ConditionGroup> Groups, IReadOnlyList<ConditionSample> Samples,
    Mulse.Modules.Pipeline.DeliveryRoutingDefinition? Routing = null);
public sealed record ConditionMatch(string SampleName, IReadOnlyList<int> MatchingGroups, bool WouldFail = false, bool WouldQuarantine = false);
public sealed record ConditionPreviewResponse(IReadOnlyList<ConditionMatch> Results);
