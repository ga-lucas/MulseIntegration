using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Mulse.Modules.Pipeline;
using Mulse.Modules.Security;
using Service.Models;

namespace Service.Tests;

public sealed class RoutingQuarantineTests : IDisposable
{
    private const string Condition = "[{\"source\":\"Metadata\",\"path\":\"transport\",\"operator\":\"Equals\",\"value\":\"FILE\"}]";
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "mulse-quarantine-" + Guid.NewGuid().ToString("N"));
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static ModuleStepDefinition Step(string module) => new() { Module = module };
    private static PipelineDefinition Pipeline(bool repaired = false, RetryPolicyDefinition? retry = null, string unmatched = "Quarantine") => new()
    {
        Id = "routing", Routing = new("FirstMatch", unmatched),
        Fetches = [new() { Id = "fetch", Fetch = Step("fetch") }],
        Parses = [new() { Id = "parse", Parse = Step("parse"), FetchNodeIds = ["fetch"] }],
        Deliveries = [new()
        {
            Render = new() { Module = "render", Settings = repaired ? [] : new() { ["conditionJson"] = Condition } },
            Delivers = [new() { Deliver = new() { Module = "deliver", Retry = retry } }]
        }]
    };
    private RuntimeConfigurationStore Store(IRuntimeStatePayloadProtector? protector = null)
        => new(Options.Create(new MulseOptions { RuntimeStatePath = Path.Combine(_directory, "runtime.json") }), new FakeHostEnvironment(), protector ?? NoOpRuntimeStatePayloadProtector.Instance);
    private static FlowRuntime Runtime(PipelineDefinition pipeline, FakeExecutableModuleCatalog catalog, IRuntimeConfigurationStore store, FlowJournal? journal = null)
        => new(new FakeFlowDefinitionService(pipeline), catalog, new FlowOrchestrationStateStore(store), new FlowRetryStateStore(store),
            new ConfigValueResolver(store), TimeProvider.System, NullLogger<FlowRuntime>.Instance, journal);
    private static FakeExecutableModuleCatalog Catalog(Source source, List<IntegrationBatch> delivered)
        => new FakeExecutableModuleCatalog().AddFetch(source).AddParse(DelegateModuleFactory.PassthroughParse("parse"))
            .AddRender(DelegateModuleFactory.PassthroughRender("render")).AddDeliver(DelegateModuleFactory.Deliver("deliver", delivered));
    private static FlowOrchestrationCheckpoint Held(IRuntimeConfigurationStore store) => Assert.Single(store.GetState().OrchestrationCheckpoints.Where(checkpoint => checkpoint.RoutingQuarantine is not null));
    private static RoutingQuarantineAction Action(FlowOrchestrationCheckpoint checkpoint, string action, string? hash = null)
        => new(action, "Reviewed synthetic batch and destination evidence.", checkpoint.RoutingQuarantine!.Version, hash);

    [Fact]
    public async Task MixedBatch_SurvivesRestart_BlocksInput_AndReleasesWithoutReplayingUpstream()
    {
        var source = new Source(); var delivered = new List<IntegrationBatch>(); var renders = 0;
        var catalog = Catalog(source, delivered).AddRender(new DelegateRenderModule("render", (_, batch, _, _) => { renders++; return Task.FromResult(batch); }));
        var store = Store();
        var runtime = Runtime(Pipeline(), catalog, store);
        var result = await runtime.ExecuteAsync("routing", Token);
        Assert.Equal(FlowExecutionOutcome.Suspended, result.Outcome);
        Assert.Contains("entire 2-message batch", result.Detail);
        Assert.Empty(delivered); Assert.Equal(0, renders); Assert.Empty(source.Outcomes);
        var held = Held(store);
        Assert.Equal(1, held.RoutingQuarantine!.UnmatchedCount); Assert.Equal(2, held.Payloads.Count);
        Assert.Equal([1], held.RoutingQuarantine.UnmatchedPayloadIndices);
        Assert.Single(held.SourceReceipts); Assert.NotNull(held.RoutingQuarantine.OriginalDefinition);
        var restartedStore = Store();
        var restarted = Runtime(Pipeline(repaired: true), catalog, restartedStore);
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.ExecuteAsync("routing", Token));
        Assert.Null(await restarted.ReleaseDueBatchAsync("routing", Token));
        Assert.Equal(1, source.Fetches);
        var preview = await restarted.PreviewRoutingQuarantineAsync("routing", held.CorrelationKey, Token);
        Assert.Equal(0, preview.UnmatchedCount); Assert.Equal([2], preview.RouteCounts);
        Assert.Equal(0, renders);
        result = await restarted.ResolveRoutingQuarantineAsync("routing", held.CorrelationKey, Action(held, "RELEASE", preview.DefinitionHash), false, Token);
        Assert.Equal(FlowExecutionOutcome.Completed, result.Outcome);
        Assert.Equal(["matched", "unmatched"], Assert.Single(delivered).Payloads.Select(payload => payload.Name));
        Assert.Equal(1, source.Fetches); Assert.Equal(1, renders); Assert.True(Assert.Single(source.Outcomes).Succeeded);
        var terminal = Held(Store());
        Assert.Equal("Released", terminal.RoutingQuarantine!.State); Assert.NotNull(terminal.RoutingQuarantine.ResolvedAt);
        Assert.Empty(terminal.Payloads); Assert.Empty(terminal.SourceReceipts);
        Assert.Null(terminal.RoutingQuarantine.OriginalDefinition); Assert.Null(terminal.RoutingQuarantine.ReleaseDefinition);
        Assert.Contains("Reviewed synthetic", terminal.RoutingQuarantine.Evidence);
        Assert.Equal(preview.DefinitionHash, terminal.RoutingQuarantine.ReleaseDefinitionHash);
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.ResolveRoutingQuarantineAsync("routing", held.CorrelationKey, Action(held, "RELEASE", preview.DefinitionHash), false, Token));
        Assert.Single(delivered); Assert.Single(source.Outcomes);
    }

    [Theory]
    [InlineData("Pending")]
    [InlineData("Releasing")]
    [InlineData("Discarding")]
    public async Task DeliberateDiscard_RetainsAudit_ReportsFailureWithoutDelivery(string state)
    {
        var source = new Source(); var delivered = new List<IntegrationBatch>(); var store = Store();
        var runtime = Runtime(Pipeline(), Catalog(source, delivered), store);
        await runtime.ExecuteAsync("routing", Token);
        var checkpoint = Held(store);
        if (state != "Pending")
        {
            checkpoint = new()
            {
                FlowId = checkpoint.FlowId, CorrelationKey = checkpoint.CorrelationKey, InstanceId = checkpoint.InstanceId,
                Payloads = checkpoint.Payloads, SourceReceipts = checkpoint.SourceReceipts,
                RoutingQuarantine = checkpoint.RoutingQuarantine! with { State = state }
            };
            await store.UpsertOrchestrationCheckpointAsync(checkpoint, Token);
        }
        var result = await runtime.ResolveRoutingQuarantineAsync("routing", checkpoint.CorrelationKey, Action(checkpoint, "DISCARD"), true, Token);
        Assert.Equal(FlowExecutionOutcome.Completed, result.Outcome);
        Assert.False(Assert.Single(source.Outcomes).Succeeded); Assert.Empty(delivered); Assert.Equal(1, source.Fetches);
        var terminal = Held(Store()); Assert.Equal("Discarded", terminal.RoutingQuarantine!.State);
        Assert.Empty(terminal.Payloads); Assert.Empty(terminal.SourceReceipts);
    }

    [Theory]
    [InlineData("version")]
    [InlineData("definition")]
    [InlineData("unmatched")]
    [InlineData("confirmation")]
    [InlineData("evidence")]
    public async Task UnsafeRelease_IsRejectedBeforeStateTransitionOrEffects(string reason)
    {
        var source = new Source(); var delivered = new List<IntegrationBatch>(); var store = Store(); var catalog = Catalog(source, delivered);
        await Runtime(Pipeline(), catalog, store).ExecuteAsync("routing", Token);
        var held = Held(store);
        var runtime = Runtime(Pipeline(repaired: reason != "unmatched", unmatched: "Skip"), catalog, store);
        var preview = await runtime.PreviewRoutingQuarantineAsync("routing", held.CorrelationKey, Token);
        var action = Action(held, "RELEASE", preview.DefinitionHash);
        action = reason switch
        {
            "version" => action with { Version = "stale" }, "definition" => action with { DefinitionHash = "stale" },
            "confirmation" => action with { Confirmation = "release" }, "evidence" => action with { Evidence = "short" }, _ => action
        };
        if (reason is "confirmation" or "evidence")
            await Assert.ThrowsAsync<ArgumentException>(() => runtime.ResolveRoutingQuarantineAsync("routing", held.CorrelationKey, action, false, Token));
        else await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.ResolveRoutingQuarantineAsync("routing", held.CorrelationKey, action, false, Token));
        Assert.Equal("Pending", Held(Store()).RoutingQuarantine!.State);
        Assert.Empty(delivered); Assert.Empty(source.Outcomes); Assert.Equal(1, source.Fetches);
    }

    [Fact]
    public async Task FailedQuarantineWrite_IsHeldWithoutSourceFailureCallbackOrDelivery()
    {
        var protector = new FailingProtector(); var store = Store(protector);
        var source = new Source(); var delivered = new List<IntegrationBatch>();
        protector.Fail = true;
        await Assert.ThrowsAsync<FlowDurabilityException>(() => Runtime(Pipeline(), Catalog(source, delivered), store).ExecuteAsync("routing", Token));
        Assert.Empty(source.Outcomes); Assert.Empty(delivered); Assert.Empty(store.GetState().OrchestrationCheckpoints);
        Assert.Empty(Store().GetState().OrchestrationCheckpoints);
    }

    [Fact]
    public async Task ReleaseRetry_UsesFrozenDefinition_AndCompletesQuarantineAfterRestart()
    {
        var source = new Source(); var delivered = new List<IntegrationBatch>(); var store = Store(); var calls = 0;
        var catalog = Catalog(source, delivered).AddDeliver(new DelegateDeliverModule("deliver", (_, batch, _, _) =>
        {
            calls++; if (calls == 1) throw new InvalidOperationException("Transient destination failure.");
            delivered.Add(batch); return Task.CompletedTask;
        }));
        await Runtime(Pipeline(), catalog, store).ExecuteAsync("routing", Token);
        var held = Held(store);
        var repaired = Pipeline(true, new() { MaxAttempts = 2, Delay = TimeSpan.Zero });
        var runtime = Runtime(repaired, catalog, store);
        var preview = await runtime.PreviewRoutingQuarantineAsync("routing", held.CorrelationKey, Token);
        Assert.Equal(FlowExecutionOutcome.Retrying, (await runtime.ResolveRoutingQuarantineAsync("routing", held.CorrelationKey, Action(held, "RELEASE", preview.DefinitionHash), false, Token)).Outcome);
        var restartedStore = Store();
        Assert.Equal("Releasing", Held(restartedStore).RoutingQuarantine!.State);
        var retry = Assert.Single(restartedStore.GetState().PendingRetries);
        Assert.Equal(held.CorrelationKey, retry.CheckpointCorrelationKey); Assert.Equal("Quarantine", retry.PipelineSnapshot!.Routing!.Unmatched);
        var restarted = Runtime(Pipeline(), catalog, restartedStore);
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.ResolveRoutingQuarantineAsync("routing", held.CorrelationKey, Action(Held(restartedStore), "DISCARD"), true, Token));
        Assert.Equal(FlowExecutionOutcome.Completed, (await restarted.ResumeRetryAsync(retry, Token))?.Outcome);
        Assert.Equal(1, source.Fetches); Assert.Single(delivered); Assert.Equal(2, calls);
        Assert.True(Assert.Single(source.Outcomes).Succeeded); Assert.Equal("Released", Held(Store()).RoutingQuarantine!.State);
        Assert.Empty(Store().GetState().PendingRetries);
    }

    [Fact]
    public async Task ConcurrentRelease_InvokesDestinationOnlyOnce()
    {
        var source = new Source(); var delivered = new List<IntegrationBatch>();
        var store = new FakeRuntimeConfigurationStore(new RuntimeMulseState());
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var catalog = Catalog(source, delivered).AddDeliver(new DelegateDeliverModule("deliver", async (_, batch, _, token) =>
        { started.TrySetResult(); await resume.Task.WaitAsync(token); delivered.Add(batch); }));
        await Runtime(Pipeline(), catalog, store).ExecuteAsync("routing", Token);
        var held = Held(store); var runtime = Runtime(Pipeline(true), catalog, store);
        var preview = await runtime.PreviewRoutingQuarantineAsync("routing", held.CorrelationKey, Token);
        var action = Action(held, "RELEASE", preview.DefinitionHash);
        var first = runtime.ResolveRoutingQuarantineAsync("routing", held.CorrelationKey, action, false, Token);
        await started.Task.WaitAsync(Token);
        var second = Assert.ThrowsAsync<InvalidOperationException>(() => runtime.ResolveRoutingQuarantineAsync("routing", held.CorrelationKey, action, false, Token));
        resume.TrySetResult(); await Task.WhenAll(first, second);
        Assert.Single(delivered); Assert.Single(source.Outcomes);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task DatabaseQuarantine_IsEncryptedAndRestartRecoverable(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var first = fixture.Journal(encrypted: true);
        var source = new Source(); var delivered = new List<IntegrationBatch>(); var catalog = Catalog(source, delivered);
        await Runtime(Pipeline(), catalog, first.Store, first.Journal).ExecuteAsync("routing", Token);
        var checkpoint = Held(first.Store);
        using (var db = fixture.Factory.CreateDbContext())
        {
            var bytes = Assert.Single(db.Checkpoints).Payload;
            Assert.DoesNotContain("private-quarantine-sentinel", Encoding.UTF8.GetString(bytes));
            Assert.DoesNotContain("ContentBase64", Encoding.UTF8.GetString(bytes));
        }
        var next = fixture.Journal(); await next.Journal.RecoverAsync(Token);
        Assert.True(next.Store.GetEncryptionStatus().Enabled);
        var restored = Held(next.Store);
        Assert.Equal("private-quarantine-sentinel", restored.Payloads[0].Metadata["sentinel"]);
        var runtime = Runtime(Pipeline(true), catalog, next.Store, next.Journal);
        var preview = await runtime.PreviewRoutingQuarantineAsync("routing", checkpoint.CorrelationKey, Token);
        await runtime.ResolveRoutingQuarantineAsync("routing", checkpoint.CorrelationKey, Action(checkpoint, "RELEASE", preview.DefinitionHash), false, Token);
        Assert.Single(delivered); Assert.Equal("Released", Held(fixture.Store()).RoutingQuarantine!.State);
    }

    [Fact]
    public async Task DatabaseAmbiguousRelease_HoldsPayloadAndSources_AndRejectsSecondReleaseOrDiscard()
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture("Sqlite");
        var pair = fixture.Journal(); var source = new Source(); var effects = new List<IntegrationBatch>();
        var catalog = Catalog(source, effects).AddDeliver(new DelegateDeliverModule("deliver", (_, batch, _, _) =>
        { effects.Add(batch); throw new IOException("Connection lost after destination accepted the batch."); }));
        await Runtime(Pipeline(), catalog, pair.Store, pair.Journal).ExecuteAsync("routing", Token);
        var checkpoint = Held(pair.Store); var runtime = Runtime(Pipeline(true), catalog, pair.Store, pair.Journal);
        var preview = await runtime.PreviewRoutingQuarantineAsync("routing", checkpoint.CorrelationKey, Token);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => runtime.ResolveRoutingQuarantineAsync("routing", checkpoint.CorrelationKey,
            Action(checkpoint, "RELEASE", preview.DefinitionHash), false, Token));
        var held = Held(pair.Store); Assert.Equal("Releasing", held.RoutingQuarantine!.State); Assert.NotEmpty(held.Payloads);
        Assert.Empty(source.Outcomes); Assert.NotEmpty(pair.Store.GetState().PendingRetries);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.ResolveRoutingQuarantineAsync("routing", held.CorrelationKey,
            Action(held, "RELEASE", preview.DefinitionHash), false, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.ResolveRoutingQuarantineAsync("routing", held.CorrelationKey,
            Action(held, "DISCARD"), true, Token));
        Assert.Single(effects); Assert.Equal(1, source.Fetches);
    }

    [Fact]
    public async Task PendingAndTerminalRetention_BlockDeletion_WhileOnlyPendingRoutingCanBeRepaired()
    {
        var store = Store(); await store.UpsertFlowAsync(Pipeline(), Token);
        var source = new Source(); var delivered = new List<IntegrationBatch>();
        var runtime = Runtime(Pipeline(), Catalog(source, delivered), store);
        await runtime.ExecuteAsync("routing", Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.DeleteFlowAsync("routing", Token));
        await store.UpsertFlowAsync(Pipeline(true), Token);
        var changedUpstream = new PipelineDefinition { Id = "routing", Fetches = [], Parses = [], Deliveries = Pipeline(true).Deliveries };
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.UpsertFlowAsync(changedUpstream, Token));
        var held = Held(store);
        await runtime.ResolveRoutingQuarantineAsync("routing", held.CorrelationKey, Action(held, "DISCARD"), true, Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.DeleteFlowAsync("routing", Token));
    }

    [Fact]
    public async Task ExhaustedSourceNotification_RetainsPayloadUntilNotificationOnlyRecovery()
    {
        var source = new Source(); var delivered = new List<IntegrationBatch>(); var store = Store(); var catalog = Catalog(source, delivered);
        await Runtime(Pipeline(), catalog, store).ExecuteAsync("routing", Token);
        var held = Held(store); var runtime = Runtime(Pipeline(true), catalog, store);
        var preview = await runtime.PreviewRoutingQuarantineAsync("routing", held.CorrelationKey, Token);
        source.FailNotifications = 1;
        await Assert.ThrowsAsync<AggregateException>(() => runtime.ResolveRoutingQuarantineAsync("routing", held.CorrelationKey,
            Action(held, "RELEASE", preview.DefinitionHash), false, Token));
        Assert.Single(delivered); Assert.Equal("Releasing", Held(Store()).RoutingQuarantine!.State);
        Assert.NotEmpty(Held(Store()).Payloads); Assert.True(Assert.Single(Store().GetState().PendingRetries).SourceCompletion!.NotificationsExhausted);
        await Runtime(Pipeline(), catalog, Store()).RetrySourceOutcomesAsync("routing", Token);
        Assert.Single(delivered); Assert.Equal(1, source.Fetches); Assert.True(Assert.Single(source.Outcomes).Succeeded);
        Assert.Equal("Released", Held(Store()).RoutingQuarantine!.State); Assert.Empty(Store().GetState().PendingRetries);
    }

    [Fact]
    public async Task ParentDurableCheckpoint_IsOwnedUntilQuarantineSourceAcknowledgementsComplete()
    {
        var source = new Source(); var delivered = new List<IntegrationBatch>(); var store = Store(); var augments = 0;
        var catalog = Catalog(source, delivered).AddAugment(new DelegateAugmentModule("parent", async (context, batch, _, token) =>
        {
            augments++;
            await store.UpsertOrchestrationCheckpointAsync(new() { FlowId = "routing", CorrelationKey = "parent", Batch = new() { Ready = true } }, token);
            context.MarkCheckpointForCompletion("routing", "parent"); return batch;
        }));
        PipelineDefinition Flow(bool repair) => new()
        {
            Id = "routing", Routing = Pipeline(repair).Routing, Fetches = Pipeline().Fetches, Parses = Pipeline().Parses,
            Deliveries = Pipeline(repair).Deliveries, Augments = [Step("parent")]
        };
        await store.UpsertFlowAsync(Flow(false), Token);
        await Runtime(Flow(false), catalog, store).ExecuteAsync("routing", Token);
        var held = Held(store); Assert.Equal("parent", held.RoutingQuarantine!.ParentCheckpointKey);
        Assert.Equal(2, store.GetState().OrchestrationCheckpoints.Count);
        await store.UpsertFlowAsync(Flow(true), Token);
        var runtime = Runtime(Flow(true), catalog, store);
        var preview = await runtime.PreviewRoutingQuarantineAsync("routing", held.CorrelationKey, Token);
        await runtime.ResolveRoutingQuarantineAsync("routing", held.CorrelationKey, Action(held, "RELEASE", preview.DefinitionHash), false, Token);
        Assert.Equal(1, augments); Assert.Single(delivered);
        Assert.Equal("Released", Assert.Single(Store().GetState().OrchestrationCheckpoints).RoutingQuarantine!.State);
    }

    [Fact]
    public void SyntheticPreview_IdentifiesQuarantineWithoutChangingMatchedSelections()
    {
        var response = Service.Flows.ConditionPreview.Evaluate(new([new("File", Condition)],
            [new("file", "{}", "application/json", new() { ["transport"] = "FILE" }), new("unknown", "{}", "application/json", [])],
            new("FirstMatch", "Quarantine")), Token);
        Assert.Equal([0], response.Results[0].MatchingGroups); Assert.False(response.Results[0].WouldQuarantine);
        Assert.Empty(response.Results[1].MatchingGroups); Assert.True(response.Results[1].WouldQuarantine); Assert.False(response.Results[1].WouldFail);
    }

    private sealed class Source : IFetchOutcomeModule
    {
        public ModuleDescriptor Descriptor { get; } = new("fetch", "Fetch", ModuleKind.Fetch, "test");
        public int Fetches { get; private set; }
        public int FailNotifications { get; set; }
        public List<FetchProcessingOutcome> Outcomes { get; } = [];
        public Task<IntegrationBatch> FetchAsync(FlowExecutionContext context, IntegrationBatch input, ModuleStepDefinition step, CancellationToken cancellationToken)
        {
            Fetches++;
            IntegrationPayload Payload(string name, bool match) => new(name, BinaryData.FromString("<sample/>"), "application/xml",
                new Dictionary<string, string> { ["transport"] = match ? "FILE" : "OTHER", ["sentinel"] = "private-quarantine-sentinel" });
            return Task.FromResult(new IntegrationBatch([Payload("matched", true), Payload("unmatched", false)]) { SourceReceipt = new Dictionary<string, string> { ["id"] = "receipt" } });
        }
        public Task OnProcessingCompletedAsync(FlowExecutionContext context, FetchProcessingReceipt receipt, FetchProcessingOutcome outcome, CancellationToken cancellationToken)
        {
            if (FailNotifications > 0) { FailNotifications--; throw new InvalidOperationException("Injected source acknowledgement failure."); }
            Outcomes.Add(outcome); return Task.CompletedTask;
        }
    }
    private sealed class FailingProtector : IRuntimeStatePayloadProtector
    {
        public bool Fail { get; set; }
        public byte[] Protect(byte[] plaintext) => Fail ? throw new IOException("Injected storage failure.") : plaintext;
        public byte[] Unprotect(byte[] protectedPayload) => protectedPayload;
    }
    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true); }
}
