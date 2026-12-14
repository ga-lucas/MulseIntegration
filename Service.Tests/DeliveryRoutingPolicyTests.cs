using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Mulse.Modules.Pipeline;
using Service.Models;

namespace Service.Tests;

public sealed class DeliveryRoutingPolicyTests
{
    private const string FileCondition = "[{\"source\":\"Metadata\",\"path\":\"transport\",\"operator\":\"Equals\",\"value\":\"FILE\"}]";
    private static IntegrationPayload Payload(string name, string? transport = null) => new(name, BinaryData.FromString("{}"), "application/json",
        transport is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["transport"] = transport });
    private static ModuleStepDefinition Step(string module, string? conditions = null) => new()
    {
        Module = module, Settings = conditions is null ? [] : new() { ["conditionJson"] = conditions }
    };
    private static DeliveryRouteDefinition Route(string module, string? conditions = null) => new()
    {
        Render = Step("render", conditions), Delivers = [new() { Deliver = Step(module) }]
    };
    private static PipelineDefinition Pipeline(DeliveryRoutingDefinition? policy, params DeliveryRouteDefinition[] routes) => new()
    {
        Id = "routing", Routing = policy,
        Fetches = [new() { Id = "fetch", Fetch = Step("fetch") }],
        Parses = [new() { Id = "parse", Parse = Step("parse"), FetchNodeIds = ["fetch"] }], Deliveries = routes.ToList()
    };
    private static FlowRuntime Runtime(PipelineDefinition pipeline, FakeExecutableModuleCatalog catalog, InMemoryFlowRetryStateStore? retries = null) => new(
        new FakeFlowDefinitionService(pipeline), catalog, new InMemoryFlowOrchestrationStateStore(), retries ?? new(),
        new ConfigValueResolver(new FakeRuntimeConfigurationStore(new RuntimeMulseState())), TimeProvider.System, NullLogger<FlowRuntime>.Instance);
    private static FakeExecutableModuleCatalog Catalog(IntegrationBatch batch) => new FakeExecutableModuleCatalog()
        .AddFetch(DelegateModuleFactory.Fetch("fetch", batch)).AddParse(DelegateModuleFactory.PassthroughParse("parse"))
        .AddRender(DelegateModuleFactory.PassthroughRender("render"));

    [Theory]
    [InlineData("AllMatches", 1)]
    [InlineData("FirstMatch", 0)]
    public async Task MixedBatch_SelectsPerMessage_WithExplicitDefaultRegardlessOfPosition(string mode, int copies)
    {
        var first = new List<IntegrationBatch>();
        var second = new List<IntegrationBatch>();
        var fallback = new List<IntegrationBatch>();
        var pipeline = Pipeline(new(mode, "Fail", 0), Route("fallback"), Route("first", FileCondition), Route("second", FileCondition));
        var catalog = Catalog(new([Payload("file", "file"), Payload("missing"), Payload("other", "SFTP")]))
            .AddDeliver(DelegateModuleFactory.Deliver("first", first)).AddDeliver(DelegateModuleFactory.Deliver("second", second))
            .AddDeliver(DelegateModuleFactory.Deliver("fallback", fallback));
        var result = await Runtime(pipeline, catalog).ExecuteAsync(pipeline.Id, TestContext.Current.CancellationToken);
        Assert.Equal(FlowExecutionOutcome.Completed, result.Outcome);
        Assert.Equal("file", Assert.Single(Assert.Single(first).Payloads).Name);
        Assert.Equal(copies, second.Count);
        Assert.Equal(["missing", "other"], Assert.Single(fallback).Payloads.Select(payload => payload.Name));
    }

    [Theory]
    [InlineData("AllMatches", 1)]
    [InlineData("FirstMatch", 0)]
    public async Task UnconditionalNormalRoute_IsNeverImplicitFallback(string mode, int expected)
    {
        var first = new List<IntegrationBatch>();
        var second = new List<IntegrationBatch>();
        var fallback = new List<IntegrationBatch>();
        var pipeline = Pipeline(new(mode, "Skip", 2), Route("first"), Route("second", FileCondition), Route("fallback"));
        var catalog = Catalog(new([Payload("file", "FILE")]))
            .AddDeliver(DelegateModuleFactory.Deliver("first", first)).AddDeliver(DelegateModuleFactory.Deliver("second", second))
            .AddDeliver(DelegateModuleFactory.Deliver("fallback", fallback));
        await Runtime(pipeline, catalog).ExecuteAsync(pipeline.Id, TestContext.Current.CancellationToken);
        Assert.Single(first);
        Assert.Equal(expected, second.Count);
        Assert.Empty(fallback);
    }

    [Fact]
    public async Task UnmatchedFail_StopsEntireBatchBeforeAnyRenderOrDelivery_AndCreatesNoRoutingRetry()
    {
        var delivered = new List<IntegrationBatch>();
        var retries = new InMemoryFlowRetryStateStore();
        var renders = 0;
        var pipeline = Pipeline(new("AllMatches", "Fail"), Route("deliver", FileCondition));
        var catalog = Catalog(new([Payload("file", "FILE"), Payload("missing")]))
            .AddRender(new DelegateRenderModule("render", (_, batch, _, _) => { renders++; return Task.FromResult(batch); }))
            .AddDeliver(DelegateModuleFactory.Deliver("deliver", delivered));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Runtime(pipeline, catalog, retries).ExecuteAsync(pipeline.Id, TestContext.Current.CancellationToken));
        Assert.Contains("1 unmatched", error.Message);
        Assert.Contains("before any render or delivery", error.Message);
        Assert.Equal(0, renders);
        Assert.Empty(delivered);
        Assert.Empty(await retries.GetAllAsync(TestContext.Current.CancellationToken));
        Assert.Empty(DeliveryRouting.Plan(pipeline, IntegrationBatch.Empty, TestContext.Current.CancellationToken)[0].Payloads);
    }

    [Fact]
    public async Task DeliveryFilteringAndPermanentFailure_DoNotTriggerDefault()
    {
        var fallback = new List<IntegrationBatch>();
        var pipeline = Pipeline(new("FirstMatch", "Fail", 1), new()
        {
            Render = Step("render", FileCondition), Delivers = [new() { Deliver = Step("reject", FileCondition) }, new() { Deliver = Step("fail") }]
        }, Route("fallback"));
        var catalog = Catalog(new([Payload("file", "FILE")]))
            .AddRender(new DelegateRenderModule("render", (_, batch, _, _) => Task.FromResult(new IntegrationBatch(batch.Payloads.Select(payload => payload with { Metadata = new Dictionary<string, string>() }).ToArray()))))
            .AddDeliver(new DelegateDeliverModule("reject", (_, _, _, _) => throw new InvalidOperationException("Must not be called after metadata loss")))
            .AddDeliver(new DelegateDeliverModule("fail", (_, _, _, _) => throw new InvalidOperationException("Destination failed")))
            .AddDeliver(DelegateModuleFactory.Deliver("fallback", fallback));
        var result = await Runtime(pipeline, catalog).ExecuteAsync(pipeline.Id, TestContext.Current.CancellationToken);
        Assert.Contains("Destination failed", result.Detail);
        Assert.DoesNotContain("Must not be called", result.Detail);
        Assert.Empty(fallback);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retry_UsesSavedSelectionAndBatch_WithoutRefetchOrFallthrough(bool failRender)
    {
        var retries = new InMemoryFlowRetryStateStore();
        var committed = new List<IntegrationBatch>();
        var fallback = new List<IntegrationBatch>();
        var skipped = new List<IntegrationBatch>();
        var calls = 0;
        var fetches = 0;
        var renderCalls = 0;
        var retry = new RetryPolicyDefinition { MaxAttempts = 2, Delay = TimeSpan.Zero };
        var pipeline = Pipeline(new("FirstMatch", "Fail", 2), new()
        {
            Render = new() { Module = "render", Settings = new() { ["conditionJson"] = FileCondition }, Retry = retry },
            Delivers = [new() { Deliver = Step("committed") }, new() { Deliver = new() { Module = "retry", Retry = retry } }]
        }, Route("skipped", FileCondition), Route("fallback"));
        var catalog = Catalog(IntegrationBatch.Empty)
            .AddFetch(new DelegateFetchModule("fetch", (_, _, _, _) => { fetches++; return Task.FromResult(new IntegrationBatch([Payload("file", "FILE"), Payload("other")])); }))
            .AddRender(new DelegateRenderModule("render", (_, batch, _, _) =>
            {
                renderCalls++;
                if (failRender && renderCalls == 1) throw new InvalidOperationException("Transient render failure");
                return Task.FromResult(batch);
            }))
            .AddDeliver(DelegateModuleFactory.Deliver("committed", committed))
            .AddDeliver(new DelegateDeliverModule("retry", (_, batch, _, _) =>
            {
                calls++;
                Assert.Equal("file", Assert.Single(batch.Payloads).Name);
                if (!failRender && calls == 1) throw new InvalidOperationException("Transient deliver failure");
                return Task.CompletedTask;
            }))
            .AddDeliver(DelegateModuleFactory.Deliver("skipped", skipped)).AddDeliver(DelegateModuleFactory.Deliver("fallback", fallback));
        var runtime = Runtime(pipeline, catalog, retries);
        Assert.Equal(FlowExecutionOutcome.Retrying, (await runtime.ExecuteAsync(pipeline.Id, TestContext.Current.CancellationToken)).Outcome);
        var pending = Assert.Single(await retries.GetAllAsync(TestContext.Current.CancellationToken));
        Assert.NotNull(pending.PipelineSnapshot);
        Assert.Equal(pipeline.Routing, pending.PipelineSnapshot.Routing);
        var serialized = JsonSerializer.Serialize(pending);
        var restored = JsonSerializer.Deserialize<FlowRetryState>(serialized)!;
        // Changing the current definition cannot change a saved continuation's routing choice.
        var edited = Pipeline(new("AllMatches"), Route("fallback"));
        var resumed = await Runtime(edited, catalog, retries).ResumeRetryAsync(restored, TestContext.Current.CancellationToken);
        Assert.Equal(FlowExecutionOutcome.Completed, resumed?.Outcome);
        Assert.Equal(1, fetches);
        Assert.Single(committed);
        Assert.Empty(skipped);
        Assert.Equal("other", Assert.Single(Assert.Single(fallback).Payloads).Name);
        Assert.Empty(await retries.GetAllAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("bad", "Skip", null, false)]
    [InlineData("AllMatches", "Unknown", null, false)]
    [InlineData("FirstMatch", "Skip", -1, false)]
    [InlineData("FirstMatch", "Skip", 1, false)]
    [InlineData("AllMatches", "Fail", 0, true)]
    public async Task InvalidPolicy_FailsSaveAndExecutionBeforeFetching(string mode, string unmatched, int? fallback, bool conditionedDefault)
    {
        var pipeline = Pipeline(new(mode, unmatched, fallback), Route("deliver", conditionedDefault ? FileCondition : null));
        var modules = FakeModuleCatalog.WithModules(("fetch", ModuleKind.Fetch), ("parse", ModuleKind.Parse), ("render", ModuleKind.Render), ("deliver", ModuleKind.Deliver));
        var definitions = new FlowDefinitionService(new FakeRuntimeConfigurationStore(new RuntimeMulseState()), modules);
        await Assert.ThrowsAsync<ArgumentException>(() => definitions.CreateAsync(pipeline, TestContext.Current.CancellationToken));
        var fetches = 0;
        var catalog = Catalog(IntegrationBatch.Empty).AddFetch(new DelegateFetchModule("fetch", (_, _, _, _) => { fetches++; return Task.FromResult(IntegrationBatch.Empty); }));
        await Assert.ThrowsAsync<ArgumentException>(() => Runtime(pipeline, catalog).ExecuteAsync(pipeline.Id, TestContext.Current.CancellationToken));
        Assert.Equal(0, fetches);
    }

    [Fact]
    public async Task Policy_RoundTripsApiStorageResolutionDuplicationAndEnableToggle()
    {
        var pipeline = Pipeline(new("FirstMatch", "Fail", 1), Route("deliver", FileCondition), Route("deliver"));
        var response = FlowMappings.MapFlow(pipeline);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
        var request = JsonSerializer.Deserialize<UpdateFlowRequest>(JsonSerializer.Serialize(response, options), options)!;
        var mapped = FlowMappings.MapPipeline(request);
        Assert.Equal(pipeline.Routing, mapped.Routing);
        Assert.Equal(pipeline.Routing, FlowMappings.WithEnabled(mapped, false).Routing);
        var resolved = new ConfigValueResolver(new FakeRuntimeConfigurationStore(new RuntimeMulseState())).Resolve(mapped);
        Assert.Equal(pipeline.Routing, resolved.Routing);
        var modules = FakeModuleCatalog.WithModules(("fetch", ModuleKind.Fetch), ("parse", ModuleKind.Parse), ("render", ModuleKind.Render), ("deliver", ModuleKind.Deliver));
        var service = new FlowDefinitionService(new FakeRuntimeConfigurationStore(new RuntimeMulseState()), modules);
        await service.CreateAsync(mapped, TestContext.Current.CancellationToken);
        var copied = await service.DuplicateAsync(mapped.Id, "copy", TestContext.Current.CancellationToken);
        Assert.Equal(pipeline.Routing, copied.Routing);
        Assert.False(copied.Enabled);
    }

    [Fact]
    public async Task UnmatchedFailure_NotifiesSourceFailureWithoutCallingDestinations()
    {
        var source = new ReceiptSource();
        var delivered = new List<IntegrationBatch>();
        var retries = new InMemoryFlowRetryStateStore();
        var pipeline = Pipeline(new("FirstMatch", "Fail"), Route("deliver", FileCondition));
        var catalog = Catalog(IntegrationBatch.Empty).AddFetch(source).AddDeliver(DelegateModuleFactory.Deliver("deliver", delivered));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Runtime(pipeline, catalog, retries).ExecuteAsync(pipeline.Id, TestContext.Current.CancellationToken));
        var outcome = Assert.Single(source.Outcomes);
        Assert.False(outcome.Succeeded);
        Assert.Contains("unmatched", outcome.Error);
        Assert.Empty(delivered);
        Assert.Empty(await retries.GetAllAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public void PendingDurableCheckpoint_BlocksRoutingPolicyChanges_AndCancellationIsHonored()
    {
        var original = Pipeline(null, Route("deliver"));
        var replacement = Pipeline(new("FirstMatch", "Fail"), Route("deliver"));
        Assert.Throws<InvalidOperationException>(() => DurableBatchSafety.EnsureUnchanged(original, replacement,
            [new FlowOrchestrationCheckpoint { FlowId = original.Id, Batch = new() }]));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => DeliveryRouting.Plan(replacement, IntegrationBatch.Empty, cancellation.Token));
    }

    [Fact]
    public void AiProposal_CannotOmitExplicitRoutingPolicy()
    {
        var draft = new Service.Ai.AiFlowDoc
        {
            Routing = new Service.Ai.AiRoutingDoc { Mode = "FirstMatch", Unmatched = "Fail" }
        };
        Service.Ai.AiAuthoringRedactor.Normalize(draft);
        var redacted = Service.Ai.AiAuthoringRedactor.Redact(draft, []);
        var result = Service.Ai.AiAuthoringProposalProcessor.Process(JsonSerializer.SerializeToElement(new { }), draft, redacted, []);
        Assert.Null(result.ProposalJson);
        Assert.Contains(result.Errors, error => error.Contains("omitted the explicit delivery-routing policy", StringComparison.Ordinal));
    }

    private sealed class ReceiptSource : IFetchOutcomeModule
    {
        public ModuleDescriptor Descriptor { get; } = new("fetch", "Fetch", ModuleKind.Fetch, "test");
        public List<FetchProcessingOutcome> Outcomes { get; } = [];
        public Task<IntegrationBatch> FetchAsync(FlowExecutionContext context, IntegrationBatch input, ModuleStepDefinition step, CancellationToken cancellationToken)
            => Task.FromResult(new IntegrationBatch([Payload("unmatched")]) { SourceReceipt = new Dictionary<string, string> { ["id"] = "receipt" } });
        public Task OnProcessingCompletedAsync(FlowExecutionContext context, FetchProcessingReceipt receipt, FetchProcessingOutcome outcome, CancellationToken cancellationToken)
        {
            Outcomes.Add(outcome);
            return Task.CompletedTask;
        }
    }

    [Theory]
    [InlineData("AllMatches", "Skip", null, 2, false)]
    [InlineData("FirstMatch", "Skip", null, 1, false)]
    [InlineData("FirstMatch", "Fail", null, 1, true)]
    [InlineData("FirstMatch", "Fail", 2, 1, false)]
    public void Preview_AgreesWithRuntimeSelection(string mode, string unmatched, int? fallback, int selected, bool wouldFail)
    {
        var groups = new ConditionGroup[] { new("File", FileCondition), new("Copy", FileCondition), new("Default", "[]") };
        if (fallback is null) groups = groups.Take(2).ToArray();
        var result = Service.Flows.ConditionPreview.Evaluate(new(groups,
            [new("file", "{}", "application/json", new() { ["transport"] = "file" }), new("unknown", "{}", "application/json", [])],
            new(mode, unmatched, fallback)), TestContext.Current.CancellationToken);
        Assert.Equal(selected, result.Results[0].MatchingGroups.Count);
        Assert.Equal(wouldFail, result.Results[1].WouldFail);
        Assert.Equal(fallback is null ? Array.Empty<int>() : [2], result.Results[1].MatchingGroups);
    }
}
