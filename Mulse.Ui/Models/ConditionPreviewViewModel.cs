namespace Mulse.Ui.Models;

public sealed class FlowConditionViewModel
{
    public string Source { get; set; } = "Metadata";
    public string Path { get; set; } = "";
    public string Operator { get; set; } = "Exists";
    public string? Value { get; set; }
}

public sealed record ConditionGroupViewModel(string Name, string ConditionJson);
public sealed record ConditionSampleViewModel(string Name, string Content, string ContentType, Dictionary<string, string> Metadata);
public sealed record ConditionPreviewRequestViewModel(IReadOnlyList<ConditionGroupViewModel> Groups, IReadOnlyList<ConditionSampleViewModel> Samples,
    DeliveryRoutingViewModel? Routing = null);
public sealed record ConditionMatchViewModel(string SampleName, IReadOnlyList<int> MatchingGroups, bool WouldFail = false, bool WouldQuarantine = false);
public sealed record ConditionPreviewResponseViewModel(IReadOnlyList<ConditionMatchViewModel> Results);
