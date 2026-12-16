using System.Text.Json;
using Service.Ai;

namespace Service.Tests;

public sealed class AiAuthoringRoutingTests
{
    private static ModuleDescriptor[] Catalog() =>
    [
        new("fetch-a", "Fetch A", ModuleKind.Fetch, "fetch"),
        new("parse-a", "Parse A", ModuleKind.Parse, "parse"),
        new("render-a", "Render A", ModuleKind.Render, "render"),
        new("deliver-a", "Deliver A", ModuleKind.Deliver, "deliver")
    ];

    private static AiStepDoc Step(string module, string? name = null) => new()
    {
        Module = module,
        Name = name,
        Settings = new(StringComparer.OrdinalIgnoreCase)
    };

    private const string FileCondition = "[{\"source\":\"Metadata\",\"path\":\"transport\",\"operator\":\"Equals\",\"value\":\"FILE\"}]";

    private static AiRouteDoc Route(string name, string? slot = null, string? conditionJson = null)
    {
        var render = Step("render-a", name);
        if (conditionJson is not null) render.Settings!["conditionJson"] = conditionJson;
        return new AiRouteDoc
        {
            Slot = slot,
            Render = render,
            Delivers = [new AiActionDoc { Deliver = Step("deliver-a") }]
        };
    }

    private static AiFlowDoc Draft(bool withRouting = true) => new()
    {
        Id = "routing-flow",
        Name = "Routing flow",
        TriggerMode = "OnDemand",
        Fetches = [new AiFetchDoc { Id = "f1", Fetch = Step("fetch-a"), InputParseIds = [] }],
        Parses = [new AiParseDoc { Id = "p1", Parse = Step("parse-a"), FetchNodeIds = ["f1"] }],
        Augments = [],
        Deliveries = [Route("first", conditionJson: FileCondition), Route("remove", conditionJson: FileCondition), Route("default")],
        Routing = withRouting ? new AiRoutingDoc { Mode = "FirstMatch", Unmatched = "Quarantine", DefaultRouteIndex = 2 } : null
    };

    private static AiFlowDoc Clone(AiFlowDoc value) =>
        JsonSerializer.Deserialize<AiFlowDoc>(JsonSerializer.Serialize(value, AiAuthoringJson.Options), AiAuthoringJson.Options)!;

    private static AiProposalResult Process(AiFlowDoc draft, Action<AiFlowDoc> edit)
    {
        AiAuthoringRedactor.Normalize(draft);
        var redacted = AiAuthoringRedactor.Redact(draft, Catalog());
        var proposal = Clone(redacted.Context);
        edit(proposal);
        return AiAuthoringProposalProcessor.Process(JsonSerializer.SerializeToElement(proposal, AiAuthoringJson.Options), draft, redacted, Catalog());
    }

    [Fact]
    public void ExplicitPolicy_PreservesDefaultIdentityWhenRoutesAreReorderedRemovedAndAdded()
    {
        var result = Process(Draft(), proposal =>
        {
            var originalDefault = proposal.Deliveries![2];
            var originalPriorityRoute = proposal.Deliveries[0];
            proposal.Deliveries = [originalDefault, originalPriorityRoute, Route("added", conditionJson: FileCondition)];
        });

        Assert.Empty(result.Errors);
        var output = JsonSerializer.Deserialize<AiFlowDoc>(result.ProposalJson!, AiAuthoringJson.Options)!;
        Assert.Equal("FirstMatch", output.Routing!.Mode);
        Assert.Equal("Quarantine", output.Routing.Unmatched);
        Assert.Equal(0, output.Routing.DefaultRouteIndex);
        var deliveries = output.Deliveries;
        Assert.NotNull(deliveries);
        Assert.Equal(new[] { "default", "first", "added" }, deliveries.Select(route => route.Render!.Name));
        Assert.All(deliveries, route => Assert.Null(route.Slot));
        Assert.Null(output.Routing.DefaultRouteSlot);
    }

    [Fact]
    public void ExplicitPolicy_CannotBeOmittedOrLoseItsOriginalDefaultRoute()
    {
        var omitted = Process(Draft(), proposal => proposal.Routing = null);
        Assert.Null(omitted.ProposalJson);
        Assert.Contains(omitted.Errors, error => error.Contains("omitted the explicit delivery-routing policy", StringComparison.Ordinal));

        var removedDefault = Process(Draft(), proposal =>
        {
            proposal.Deliveries = [proposal.Deliveries![0]];
            proposal.Routing!.DefaultRouteIndex = 0;
        });
        Assert.Null(removedDefault.ProposalJson);
        Assert.Contains(removedDefault.Errors, error => error.Contains("original default route", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Unknown", "Quarantine")]
    [InlineData("FirstMatch", "Unknown")]
    public void UnknownRoutingValuesAreRejected(string mode, string unmatched)
    {
        var result = Process(Draft(), proposal =>
        {
            proposal.Routing!.Mode = mode;
            proposal.Routing.Unmatched = unmatched;
        });

        Assert.Null(result.ProposalJson);
        Assert.Contains(result.Errors, error => error.Contains("Routing requires", StringComparison.Ordinal));
    }

    [Fact]
    public void ExplicitPolicyCanBeAddedToUnconfiguredFlow()
    {
        var result = Process(Draft(withRouting: false), proposal =>
            proposal.Routing = new AiRoutingDoc { Mode = "FirstMatch", Unmatched = "Quarantine", DefaultRouteIndex = 2 });

        Assert.Empty(result.Errors);
        var output = JsonSerializer.Deserialize<AiFlowDoc>(result.ProposalJson!, AiAuthoringJson.Options)!;
        Assert.Equal("FirstMatch", output.Routing!.Mode);
        Assert.Equal("Quarantine", output.Routing.Unmatched);
        Assert.Equal(2, output.Routing.DefaultRouteIndex);
    }
}
