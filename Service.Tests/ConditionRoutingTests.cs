using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Service.Models;

namespace Service.Tests;

public sealed class ConditionRoutingTests
{
    private static string Condition(string source = "Metadata", string path = "TransportType", string operation = "Equals", string? value = "FILE")
        => JsonSerializer.Serialize(new[] { new { source, path, @operator = operation, value } });

    private static ModuleStepDefinition Step(string module, string? conditions = null) => new()
    {
        Module = module,
        Settings = conditions is null ? [] : new() { ["conditionJson"] = conditions }
    };

    private static IntegrationPayload Payload(string name, string? transport = null, string content = "{}")
        => new(name, BinaryData.FromString(content), "application/json", transport is null
            ? new Dictionary<string, string>() : new Dictionary<string, string> { ["TransportType"] = transport });

    private static PipelineDefinition Pipeline(ModuleStepDefinition? fetch = null, ModuleStepDefinition? parse = null,
        List<ModuleStepDefinition>? augments = null, List<DeliveryRouteDefinition>? routes = null) => new()
    {
        Id = "conditional-flow",
        Fetches = [new() { Id = "fetch", Fetch = fetch ?? Step("fetch") }],
        Parses = [new() { Id = "parse", Parse = parse ?? Step("parse"), FetchNodeIds = ["fetch"] }],
        Augments = augments ?? [],
        Deliveries = routes ?? [new() { Render = Step("render"), Delivers = [new() { Deliver = Step("deliver") }] }]
    };

    private static FlowRuntime Runtime(FakeExecutableModuleCatalog catalog, PipelineDefinition pipeline) => new(
        new FakeFlowDefinitionService(pipeline), catalog, new InMemoryFlowOrchestrationStateStore(), new InMemoryFlowRetryStateStore(),
        new ConfigValueResolver(new FakeRuntimeConfigurationStore(new RuntimeMulseState())), TimeProvider.System, NullLogger<FlowRuntime>.Instance);

    private static FakeExecutableModuleCatalog Catalog(IntegrationBatch input, List<IntegrationBatch> delivered) => new FakeExecutableModuleCatalog()
        .AddFetch(DelegateModuleFactory.Fetch("fetch", input))
        .AddParse(DelegateModuleFactory.PassthroughParse("parse"))
        .AddRender(DelegateModuleFactory.PassthroughRender("render"))
        .AddDeliver(DelegateModuleFactory.Deliver("deliver", delivered));

    [Theory]
    [InlineData("Metadata", "flowId", "conditional-flow", true)]
    [InlineData("Metadata", "fetchNodeId", "fetch", true)]
    [InlineData("PayloadName", "", "fetch", true)]
    [InlineData("ContentType", "", "application/json", true)]
    [InlineData("Metadata", "TransportType", "FILE", false)]
    [InlineData("Literal", "enabled", "disabled", false)]
    public async Task RootFetch_GatesBeforeCallingModule_WithoutPassingSyntheticContext(string source, string path, string value, bool matches)
    {
        var calls = 0;
        var delivered = new List<IntegrationBatch>();
        var catalog = Catalog(new([Payload("document")]), delivered)
            .AddFetch(new DelegateFetchModule("fetch", (_, input, _, _) =>
            {
                calls++;
                Assert.Empty(input.Payloads);
                return Task.FromResult(new IntegrationBatch([Payload("document")]));
            }));
        var result = await Runtime(catalog, Pipeline(fetch: Step("fetch", Condition(source, path, value: value))))
            .ExecuteAsync("conditional-flow", TestContext.Current.CancellationToken);
        Assert.Equal(matches ? 1 : 0, calls);
        Assert.Equal(matches ? 1 : 0, delivered.Count);
        Assert.Equal(FlowExecutionOutcome.Completed, result.Outcome);
    }

    [Theory]
    [InlineData("FILE", 1)]
    [InlineData("UNKNOWN", 0)]
    public async Task DependentFetch_ReceivesOnlyMatches_AndDoesNotConsumeUpstreamMessages(string selected, int expectedCalls)
    {
        var delivered = new List<IntegrationBatch>();
        var calls = 0;
        var input = new IntegrationBatch([Payload("file", "FILE"), Payload("sftp", "SFTP")]);
        var pipeline = Pipeline();
        pipeline.Fetches.Add(new() { Id = "lookup", Fetch = Step("lookup", Condition(value: selected)), InputParseIds = ["parse"] });
        pipeline.Parses.Add(new() { Id = "lookup-parsed", Parse = Step("parse"), FetchNodeIds = ["lookup"] });
        var catalog = Catalog(input, delivered).AddFetch(new DelegateFetchModule("lookup", (_, batch, _, _) =>
        {
            calls++;
            Assert.Equal("file", Assert.Single(batch.Payloads).Name);
            return Task.FromResult(new IntegrationBatch([Payload("lookup-result")]));
        }));
        await Runtime(catalog, pipeline).ExecuteAsync(pipeline.Id, TestContext.Current.CancellationToken);
        Assert.Equal(expectedCalls, calls);
        var names = Assert.Single(delivered).Payloads.Select(payload => payload.Name).ToArray();
        Assert.Contains("file", names);
        Assert.Contains("sftp", names);
        Assert.Equal(2 + expectedCalls, names.Length);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("[]")]
    [InlineData("[ ]")]
    public async Task EmptyConditions_PreserveDependentFetchInvocationOnEmptyInput(string? conditions)
    {
        var calls = 0;
        var delivered = new List<IntegrationBatch>();
        var pipeline = Pipeline();
        pipeline.Fetches.Add(new() { Id = "lookup", Fetch = Step("lookup", conditions), InputParseIds = ["parse"] });
        pipeline.Parses.Add(new() { Id = "lookup-parsed", Parse = Step("parse"), FetchNodeIds = ["lookup"] });
        var catalog = Catalog(IntegrationBatch.Empty, delivered).AddFetch(new DelegateFetchModule("lookup", (_, input, _, _) =>
        {
            calls++;
            Assert.Empty(input.Payloads);
            return Task.FromResult(new IntegrationBatch([Payload("lookup")]));
        }));
        await Runtime(catalog, pipeline).ExecuteAsync(pipeline.Id, TestContext.Current.CancellationToken);
        Assert.Equal(1, calls);
        Assert.Equal("lookup", Assert.Single(Assert.Single(delivered).Payloads).Name);
    }

    [Fact]
    public async Task ParseAndAugment_ProcessMatches_AndPassThroughNonmatches()
    {
        var delivered = new List<IntegrationBatch>();
        var input = new IntegrationBatch([Payload("file", "file"), Payload("sftp", "SFTP"), Payload("missing")]);
        var catalog = Catalog(input, delivered)
            .AddParse(new DelegateParseModule("parse", (_, batch, _, _) =>
            {
                Assert.Equal("file", Assert.Single(batch.Payloads).Name);
                return Task.FromResult(new IntegrationBatch([batch.Payloads[0] with { Name = "parsed" }]));
            }))
            .AddAugment(new DelegateAugmentModule("augment", (_, batch, _, _) =>
            {
                Assert.Equal("parsed", Assert.Single(batch.Payloads).Name);
                return Task.FromResult(new IntegrationBatch([batch.Payloads[0] with { Name = "augmented" }]));
            }));
        var pipeline = Pipeline(parse: Step("parse", Condition()), augments: [Step("augment", Condition())]);
        await Runtime(catalog, pipeline).ExecuteAsync(pipeline.Id, TestContext.Current.CancellationToken);
        Assert.Equal(["augmented", "sftp", "missing"], Assert.Single(delivered).Payloads.Select(payload => payload.Name));
    }

    [Fact]
    public async Task RenderConditions_RouteOriginalMetadata_BeforeRendererReplacesIt_AllMatchesRun()
    {
        var file = new List<IntegrationBatch>();
        var sftp = new List<IntegrationBatch>();
        var overlapping = new List<IntegrationBatch>();
        var renderedInputs = new List<string[]>();
        var input = new IntegrationBatch([Payload("file", "file"), Payload("sftp", "SFTP"), Payload("unknown", "OTHER"), Payload("missing")]);
        var catalog = Catalog(input, file)
            .AddRender(new DelegateRenderModule("render", (_, batch, _, _) =>
            {
                renderedInputs.Add(batch.Payloads.Select(payload => payload.Name).ToArray());
                return Task.FromResult(new IntegrationBatch(batch.Payloads.Select(payload => payload with { Metadata = new Dictionary<string, string>() }).ToArray()));
            }))
            .AddDeliver(DelegateModuleFactory.Deliver("sftp", sftp))
            .AddDeliver(DelegateModuleFactory.Deliver("copy", overlapping));
        var pipeline = Pipeline(routes:
        [
            new() { Render = Step("render", Condition()), Delivers = [new() { Deliver = Step("deliver") }] },
            new() { Render = Step("render", Condition(value: "SFTP")), Delivers = [new() { Deliver = Step("sftp") }] },
            new() { Render = Step("render", Condition()), Delivers = [new() { Deliver = Step("copy") }] }
        ]);
        await Runtime(catalog, pipeline).ExecuteAsync(pipeline.Id, TestContext.Current.CancellationToken);
        Assert.Equal("file", Assert.Single(Assert.Single(file).Payloads).Name);
        Assert.Equal("sftp", Assert.Single(Assert.Single(sftp).Payloads).Name);
        Assert.Equal("file", Assert.Single(Assert.Single(overlapping).Payloads).Name);
        Assert.Empty(file[0].Payloads[0].Metadata);
        Assert.Equal(3, renderedInputs.Count);
        Assert.DoesNotContain(renderedInputs, names => names.Contains("unknown") || names.Contains("missing"));
    }

    [Fact]
    public async Task DeliverConditions_InspectRenderedOutput_AndDoNotAffectOtherDeliveries()
    {
        var first = new List<IntegrationBatch>();
        var second = new List<IntegrationBatch>();
        var catalog = Catalog(new([Payload("file", "FILE"), Payload("sftp", "SFTP")]), first)
            .AddDeliver(DelegateModuleFactory.Deliver("other", second));
        var pipeline = Pipeline(routes: [new()
        {
            Render = Step("render"),
            Delivers = [new() { Deliver = Step("deliver", Condition()) }, new() { Deliver = Step("other", Condition(value: "SFTP")) }]
        }]);
        await Runtime(catalog, pipeline).ExecuteAsync(pipeline.Id, TestContext.Current.CancellationToken);
        Assert.Equal("file", Assert.Single(Assert.Single(first).Payloads).Name);
        Assert.Equal("sftp", Assert.Single(Assert.Single(second).Payloads).Name);
    }

    [Fact]
    public void Preview_UsesRuntimeSemantics_ForMissingInvalidCaseInsensitiveAndOverlappingValues()
    {
        var groups = new ConditionGroup[] { new("File", Condition()), new("Sftp", Condition(value: "SFTP")), new("File copy", Condition()) };
        var samples = new ConditionSample[]
        {
            new("file", "{}", "application/json", new() { ["transporttype"] = "file" }),
            new("sftp", "{}", "application/json", new() { ["TransportType"] = "SFTP" }),
            new("unknown", "{}", "application/json", new() { ["TransportType"] = "OTHER" }),
            new("missing", "{}", "application/json", []),
            new("blank", "{}", "application/json", new() { ["TransportType"] = "" })
        };
        var result = Service.Flows.ConditionPreview.Evaluate(new(groups, samples), TestContext.Current.CancellationToken);
        Assert.Equal([0, 2], result.Results[0].MatchingGroups);
        Assert.Equal([1], result.Results[1].MatchingGroups);
        Assert.All(result.Results.Skip(2), match => Assert.Empty(match.MatchingGroups));
        var notEquals = DecisionRuntime.ParseConditions(Condition(operation: "NotEquals"), "preview");
        Assert.False(DecisionRuntime.MatchesAll(Payload("missing"), notEquals, "preview"));
    }

    [Fact]
    public void Preview_UnconditionalGroupIsNotAnExclusiveFallback_AndJsonFieldsUseRuntimeNavigator()
    {
        var result = Service.Flows.ConditionPreview.Evaluate(new(
            [new("Json", Condition("Payload", "kind", value: "order")), new("All", "[]")],
            [new("sample", "{\"kind\":\"ORDER\"}", "application/json", [])]), TestContext.Current.CancellationToken);
        Assert.Equal([0, 1], Assert.Single(result.Results).MatchingGroups);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[null]")]
    [InlineData("[{\"source\":999}]")]
    [InlineData("[{\"operator\":999}]")]
    [InlineData("[{\"path\":null}]")]
    [InlineData("[{\"path\":\"x\",\"operator\":\"Equals\"}]")]
    [InlineData("[{\"path\":\"x\",\"operator\":\"RegexMatch\",\"value\":\"[\"}]")]
    public void InvalidConditions_FailExplicitly(string json)
        => Assert.Throws<ArgumentException>(() => DecisionRuntime.ParseConditions(json, "test"));

    [Fact]
    public async Task SavingFlow_ValidatesFetchConditions_AndPreservesExistingJsonOnReload()
    {
        var store = new FakeRuntimeConfigurationStore(new RuntimeMulseState());
        var modules = FakeModuleCatalog.WithModules(("fetch", ModuleKind.Fetch), ("parse", ModuleKind.Parse), ("render", ModuleKind.Render), ("deliver", ModuleKind.Deliver));
        var service = new FlowDefinitionService(store, modules);
        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateAsync(Pipeline(fetch: Step("fetch", "[null]")), TestContext.Current.CancellationToken));
        var condition = Condition("Metadata", "flowId", value: "conditional-flow");
        await service.CreateAsync(Pipeline(fetch: Step("fetch", condition)), TestContext.Current.CancellationToken);
        Assert.Equal(condition, new FlowDefinitionService(store, modules).GetById("conditional-flow").Fetches[0].Fetch.Settings["conditionJson"]);
    }
}
