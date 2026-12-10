using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Mulse.CompatibilityPack;
using Mulse.Modules.Abstractions;
using Mulse.Modules.BuiltIn.Augment;
using Mulse.Modules.ControlFlow;
using Mulse.Modules.Decisions;

namespace Service.Tests;

public sealed class NativeDurableControlFlowTests
{
    private static NativeFlowDefinition Flow(params NativeFlowNode[] nodes) => new() { Durable = true, Nodes = nodes.ToList() };
    private static NativeFlowNode Render(string module) => new() { Kind = NativeFlowNodeKind.Render, Module = module };
    private static NativeFlowNode Wait(int seconds = 10) => new() { Kind = NativeFlowNodeKind.Wait, DurationSeconds = seconds };
    private static NativeFlowNode Receive(string name = "next", int seconds = 0) => new()
    {
        Kind = NativeFlowNodeKind.Receive, MessageName = name, Channel = "input", DurationSeconds = seconds,
        CorrelationKeys = ["tenant"], Conditions = [Condition("kind", "accepted")]
    };
    private static DecisionConditionDefinition Condition(string key, string value) => new()
    { Source = DecisionValueSourceKind.Metadata, Path = key, Operator = DecisionComparisonOperator.Equals, Value = value };
    private static ModuleStepDefinition Step(NativeFlowDefinition flow) => new()
    { Module = NativeFlowDefinition.ModuleId, Settings = new() { ["flowJson"] = JsonSerializer.Serialize(flow, JsonSerializerOptions.Web) } };
    private static IntegrationBatch Input(string id, string tenant = "T", string channel = "input", string kind = "accepted", string group = "A") => new([
        new(id + ".json", BinaryData.FromString("{\"value\":\"" + id + "\"}"), "application/json",
            new Dictionary<string, string> { ["messageId"] = id, ["group"] = group, ["tenant"] = tenant, ["channel"] = channel, ["kind"] = kind })]);
    private static FlowExecutionContext Context(Clock clock, string? key = null, string? execution = null)
    {
        var context = new FlowExecutionContext("native", execution ?? Guid.NewGuid().ToString("N"), clock.Now);
        if (key is not null) context.SetOrchestrationInstance("resume", key, "native:resume", true);
        return context;
    }
    private static Task<IntegrationBatch> Run(IFlowOrchestrationStateStore store, Clock clock, Invoker invoker,
        NativeFlowDefinition flow, FlowExecutionContext context, IntegrationBatch input, CancellationToken token = default)
        => new NativeControlFlowAugmentModule(invoker, invoker, store, clock, invoker).AugmentAsync(context, input, Step(flow), token);
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private sealed class Invoker : IAugmentModuleInvoker, IRenderModuleInvoker, IDeliverModuleInvoker
    {
        public List<string> Calls { get; } = [];
        public Func<string, FlowExecutionContext, IntegrationBatch, Task<IntegrationBatch>>? Action { get; set; }
        public Task<IntegrationBatch> RenderAsync(string module, FlowExecutionContext context, IntegrationBatch batch,
            IReadOnlyDictionary<string, string> settings, CancellationToken token)
        {
            Calls.Add(module + ":" + string.Join(",", batch.Payloads.Select(payload => payload.Name)));
            token.ThrowIfCancellationRequested();
            return Action?.Invoke(module, context, batch) ?? Task.FromResult(batch);
        }
        public Task<IntegrationBatch> AugmentAsync(string module, FlowExecutionContext context, IntegrationBatch batch,
            IReadOnlyDictionary<string, string> settings, CancellationToken token) => RenderAsync(module, context, batch, settings, token);
        public Task<IntegrationBatch> DeliverAsync(string module, FlowExecutionContext context, IntegrationBatch batch,
            IReadOnlyDictionary<string, string> settings, CancellationToken token) => RenderAsync(module, context, batch, settings, token);
    }
    private sealed class DiskStore(string path) : IFlowOrchestrationStateStore
    {
        public bool FailIntentBeforeCommit { get; set; }
        public bool FailIntentAfterCommit { get; set; }
        public bool FailOutcomeBeforeCommit { get; set; }
        public bool FailOutcomeAfterCommit { get; set; }
        public Task<FlowOrchestrationCheckpoint?> GetAsync(string flowId, string key, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(File.Exists(path) ? JsonSerializer.Deserialize<FlowOrchestrationCheckpoint>(File.ReadAllText(path), JsonSerializerOptions.Web) : null);
        }
        public async Task UpsertAsync(FlowOrchestrationCheckpoint checkpoint, CancellationToken token)
        {
            var intent = checkpoint.Native?.State.EffectNodeId is not null;
            if (intent && FailIntentBeforeCommit) throw new IOException("Intent write failed before commit.");
            if (!intent && FailOutcomeBeforeCommit && (await GetAsync(checkpoint.FlowId, checkpoint.CorrelationKey, token))?.Native?.State.EffectNodeId is not null)
                throw new IOException("Effect outcome could not be committed.");
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(checkpoint, JsonSerializerOptions.Web), token);
            if (intent && FailIntentAfterCommit) throw new IOException("Lost intent commit acknowledgement.");
            if (!intent && FailOutcomeAfterCommit) throw new IOException("Lost outcome commit acknowledgement.");
        }
        public Task DeleteAsync(string flowId, string key, CancellationToken token) { File.Delete(path); return Task.CompletedTask; }
        public async Task<IReadOnlyList<FlowOrchestrationCheckpoint>> GetAllAsync(string flowId, CancellationToken token)
            => await GetAsync(flowId, "", token) is { } saved ? [saved] : [];
        public async Task<IReadOnlyList<FetchProcessingReceipt>> GetPendingSourceReceiptsAsync(string flowId, CancellationToken token)
            => (await GetAsync(flowId, "", token))?.SourceReceipts ?? [];
    }
    private static string DiskPath() => Path.Combine(Directory.GetCurrentDirectory(), "native-checkpoint-" + Guid.NewGuid().ToString("N") + ".json");

    [Fact]
    public async Task DiskRestartResumesNestedForeachChosenBranchesWithoutRepeatingUpstreamOrRender()
    {
        var path = DiskPath();
        try
        {
            var clock = new Clock(); var invoker = new Invoker();
            invoker.Action = (module, _, batch) => Task.FromResult(module == "expand" ? new IntegrationBatch([
                new("a", BinaryData.FromString("{}"), "application/json", new Dictionary<string, string> { ["kind"] = "A" }),
                new("b", BinaryData.FromString("{}"), "application/json", new Dictionary<string, string> { ["kind"] = "B" })]) : batch);
            var flow = Flow(Render("expand"), new() { Kind = NativeFlowNodeKind.ForEach, MaxIterations = 2, Children = [new()
            {
                Kind = NativeFlowNodeKind.Sequence, Children = [new()
                {
                    Kind = NativeFlowNodeKind.If, Conditions = [Condition("kind", "A")],
                    Children = [Render("branch-a"), Wait()], Otherwise = [Render("branch-b"), Wait()]
                }]
            }] });
            var first = Context(clock); await Run(new DiskStore(path), clock, invoker, flow, first, Input("one"), TestContext.Current.CancellationToken);
            Assert.Equal(FlowExecutionDisposition.Suspended, first.Disposition);
            Assert.Equal(new[] { "expand:one.json", "branch-a:a" }, invoker.Calls);
            var saved = (await new DiskStore(path).GetAsync("native", "", TestContext.Current.CancellationToken))!;
            Assert.Null(saved.Odx); Assert.NotNull(saved.Native); Assert.Equal(first.ExecutionId, saved.Native.LastExecutionId);
            Assert.Equal(clock.Now.AddSeconds(10), saved.Native.DeadlineUtc); Assert.False(saved.Native.RecoveryPending);
            clock.Now = clock.Now.AddSeconds(10);
            var second = Context(clock, first.OrchestrationCorrelationKey);
            await Run(new DiskStore(path), clock, invoker, flow, second, IntegrationBatch.Empty, TestContext.Current.CancellationToken);
            Assert.Equal(FlowExecutionDisposition.Suspended, second.Disposition);
            Assert.Equal(new[] { "expand:one.json", "branch-a:a", "branch-b:b" }, invoker.Calls);
            clock.Now = clock.Now.AddSeconds(10);
            var third = Context(clock, first.OrchestrationCorrelationKey);
            var output = await Run(new DiskStore(path), clock, invoker, flow, third, IntegrationBatch.Empty, TestContext.Current.CancellationToken);
            Assert.Equal(new[] { "a", "b" }, output.Payloads.Select(payload => payload.Name));
            Assert.NotNull(third.PendingCheckpointCompletion); Assert.True(File.Exists(path));
            Assert.Equal("Completed", (await new DiskStore(path).GetAsync("native", "", TestContext.Current.CancellationToken))!.Native!.State.Status);
            var retry = Context(clock, first.OrchestrationCorrelationKey);
            Assert.Equal(2, (await Run(new DiskStore(path), clock, invoker, flow, retry, IntegrationBatch.Empty, TestContext.Current.CancellationToken)).Count);
            Assert.Equal(3, invoker.Calls.Count);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NamedMessagesReceiptsAndRepliesPersistAcrossStoreRestart(bool disk)
    {
        var path = DiskPath();
        try
        {
            IFlowOrchestrationStateStore store = disk ? new DiskStore(path) : new InMemoryFlowOrchestrationStateStore();
            var clock = new Clock(); var invoker = new Invoker();
            var flow = Flow(Receive("original"), new() { Kind = NativeFlowNodeKind.SaveMessage, MessageName = "saved" }, Wait(),
                Receive("other"), new() { Kind = NativeFlowNodeKind.UseMessage, MessageName = "saved" },
                new() { Kind = NativeFlowNodeKind.Reply, MessageName = "other" },
                new() { Kind = NativeFlowNodeKind.Deliver, Module = "send", MessageName = "saved" });
            flow.OutputMessage = "other";
            var first = Context(clock);
            first.RegisterSourceReceipt(new("receipt-one", "fetch", new() { Module = "fetch" }, new()));
            await Run(store, clock, invoker, flow, first, Input("one"), TestContext.Current.CancellationToken);
            var key = first.OrchestrationCorrelationKey!;
            clock.Now = clock.Now.AddSeconds(10);
            if (disk) store = new DiskStore(path);
            await Run(store, clock, invoker, flow, Context(clock, key), IntegrationBatch.Empty, TestContext.Current.CancellationToken);
            var resumed = Context(clock);
            resumed.RegisterSourceReceipt(new("receipt-two", "fetch", new() { Module = "fetch" }, new()));
            var output = await Run(store, clock, invoker, flow, resumed, Input("two"), TestContext.Current.CancellationToken);
            Assert.Equal("two.json", Assert.Single(output.Payloads).Name);
            Assert.Equal("send:one.json", Assert.Single(invoker.Calls));
            Assert.Equal(new[] { "receipt-one", "receipt-two" }, resumed.SourceReceipts.Select(receipt => receipt.Id).Order(StringComparer.Ordinal));
            Assert.Contains(resumed.CapturedResponses, payload => payload.Name == "two.json");
            var saved = (await store.GetAsync("native", key, TestContext.Current.CancellationToken))!;
            Assert.Equal(new[] { "receipt-one", "receipt-two" }, saved.SourceReceipts.Select(receipt => receipt.Id));
            Assert.True(saved.Native!.RecoveryPending); Assert.Null(saved.Native.DeadlineUtc);
            Assert.Equal(new[] { "one", "two" }, saved.Native.State.AcceptedMessageIds);
            Assert.Equal("one.json", saved.Native.State.Messages["saved"].Single().Name);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("T2", "input", "accepted", "two")]
    [InlineData("T", "other", "accepted", "two")]
    [InlineData("T", "input", "rejected", "two")]
    [InlineData("T", "input", "accepted", "one")]
    public async Task MismatchedOrDuplicateArrivalsNeverChangeOrAcknowledgeSavedReceive(string tenant, string channel, string kind, string id)
    {
        var store = new InMemoryFlowOrchestrationStateStore(); var clock = new Clock(); var invoker = new Invoker();
        var flow = Flow(Receive("first"), Render("upstream"), Receive());
        var first = Context(clock); await Run(store, clock, invoker, flow, first, Input("one"), TestContext.Current.CancellationToken);
        var before = JsonSerializer.Serialize(store.Checkpoints.Single(), JsonSerializerOptions.Web);
        var bad = Context(clock);
        await Assert.ThrowsAsync<NativeUnmatchedMessageException>(() => Run(store, clock, invoker, flow, bad, Input(id, tenant, channel, kind), TestContext.Current.CancellationToken));
        Assert.Null(bad.PendingCheckpointCompletion);
        Assert.Empty(bad.SourceReceipts);
        Assert.Equal(before, JsonSerializer.Serialize(store.Checkpoints.Single(), JsonSerializerOptions.Web));
        Assert.Single(invoker.Calls);
        var accepted = Context(clock);
        Assert.Single((await Run(store, clock, invoker, flow, accepted, Input("two"), TestContext.Current.CancellationToken)).Payloads);
        Assert.NotNull(accepted.PendingCheckpointCompletion);
        await Assert.ThrowsAsync<NativeUnmatchedMessageException>(() => Run(store, clock, invoker, flow, Context(clock), Input("two"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task InitialReceiveMismatchDoesNotCreateCheckpointOrInvokeUnreachableEffects()
    {
        var store = new InMemoryFlowOrchestrationStateStore(); var clock = new Clock(); var invoker = new Invoker();
        await Assert.ThrowsAsync<NativeUnmatchedMessageException>(() => Run(store, clock, invoker, Flow(Receive(), Render("later")), Context(clock), Input("one", channel: "wrong"), TestContext.Current.CancellationToken));
        Assert.Empty(store.Checkpoints); Assert.Empty(invoker.Calls);
    }

    [Fact]
    public async Task ReceiveTimeoutPinsDeadlineRejectsLateInputAndFaultsOnlyOnTimerResume()
    {
        var store = new InMemoryFlowOrchestrationStateStore(); var clock = new Clock(); var invoker = new Invoker();
        var flow = Flow(Receive("first"), Receive(seconds: 5), Render("never"));
        var first = Context(clock); await Run(store, clock, invoker, flow, first, Input("one"), TestContext.Current.CancellationToken);
        var deadline = clock.Now.AddSeconds(5);
        Assert.Equal(deadline, store.Checkpoints.Single().Native!.DeadlineUtc);
        clock.Now = deadline;
        await Assert.ThrowsAsync<NativeUnmatchedMessageException>(() => Run(store, clock, invoker, flow, Context(clock), Input("two"), TestContext.Current.CancellationToken));
        Assert.Equal("Running", store.Checkpoints.Single().Native!.State.Status);
        await Assert.ThrowsAsync<TimeoutException>(() => Run(store, clock, invoker, flow, Context(clock, first.OrchestrationCorrelationKey), IntegrationBatch.Empty, TestContext.Current.CancellationToken));
        var saved = store.Checkpoints.Single().Native!;
        Assert.True(saved.RecoveryPending); Assert.Equal("Faulted", saved.State.Status); Assert.Null(saved.DeadlineUtc);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(store, clock, invoker, flow, Context(clock, first.OrchestrationCorrelationKey), IntegrationBatch.Empty, TestContext.Current.CancellationToken));
        Assert.Empty(invoker.Calls);
    }

    [Fact]
    public async Task WhileCursorRetainsCompletedIterationAndUpdatedWorkingBatchAcrossWaits()
    {
        var store = new InMemoryFlowOrchestrationStateStore(); var clock = new Clock(); var invoker = new Invoker();
        invoker.Action = (_, _, batch) => Task.FromResult(new IntegrationBatch(batch.Payloads.Select(payload => payload with
        { Metadata = payload.Metadata.Concat(new[] { new KeyValuePair<string, string>("done", "yes") }).ToDictionary(pair => pair.Key, pair => pair.Value) }).ToArray()));
        var flow = Flow(new NativeFlowNode { Kind = NativeFlowNodeKind.While, MaxIterations = 1, Conditions = [Condition("kind", "accepted")], Children =
            [Render("update"), Wait(), new() { Kind = NativeFlowNodeKind.If, Conditions = [Condition("done", "yes")], Children = [Receive()] }] });
        var first = Context(clock); await Run(store, clock, invoker, flow, first, Input("one"), TestContext.Current.CancellationToken);
        clock.Now = clock.Now.AddSeconds(10);
        await Run(store, clock, invoker, flow, Context(clock, first.OrchestrationCorrelationKey), IntegrationBatch.Empty, TestContext.Current.CancellationToken);
        var secondInput = Input("two");
        var condition = flow.Nodes[0].Conditions[0];
        flow.Nodes[0].Conditions = [Condition("done", "yes")];
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(store, clock, invoker, flow, Context(clock), secondInput, TestContext.Current.CancellationToken));
        flow.Nodes[0].Conditions = [condition];
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(store, clock, invoker, flow, Context(clock), secondInput, TestContext.Current.CancellationToken));
        Assert.Single(invoker.Calls);
        Assert.True(store.Checkpoints.Single().Native!.RecoveryPending);
    }

    [Fact]
    public async Task WhileCompletesFromUpdatedOutputWithoutRepeatingAnIterationAfterRestart()
    {
        var store = new InMemoryFlowOrchestrationStateStore(); var clock = new Clock(); var invoker = new Invoker();
        invoker.Action = (_, _, batch) => Task.FromResult(new IntegrationBatch(batch.Payloads.Select(payload => payload with
        {
            Metadata = payload.Metadata.ToDictionary(pair => pair.Key, pair => pair.Key == "kind" && invoker.Calls.Count == 2 ? "done" : pair.Value)
        }).ToArray()));
        var flow = Flow(new NativeFlowNode { Kind = NativeFlowNodeKind.While, MaxIterations = 2, Conditions = [Condition("kind", "accepted")], Children = [Render("update"), Wait()] });
        var first = Context(clock); await Run(store, clock, invoker, flow, first, Input("one"), TestContext.Current.CancellationToken);
        clock.Now = clock.Now.AddSeconds(10);
        var second = Context(clock, first.OrchestrationCorrelationKey);
        await Run(store, clock, invoker, flow, second, IntegrationBatch.Empty, TestContext.Current.CancellationToken);
        Assert.Equal(FlowExecutionDisposition.Suspended, second.Disposition);
        Assert.Equal(2, invoker.Calls.Count);
        clock.Now = clock.Now.AddSeconds(10);
        var third = Context(clock, first.OrchestrationCorrelationKey);
        var output = await Run(store, clock, invoker, flow, third, IntegrationBatch.Empty, TestContext.Current.CancellationToken);
        Assert.Equal("done", output.Payloads.Single().Metadata["kind"]);
        Assert.NotNull(third.PendingCheckpointCompletion); Assert.Equal(2, invoker.Calls.Count);
    }

    [Fact]
    public async Task CompletedDefinitionRemainsPinnedUntilExplicitDownstreamCompletionDeletion()
    {
        var store = new InMemoryFlowOrchestrationStateStore(); var clock = new Clock(); var invoker = new Invoker();
        var flow = Flow(Render("upstream"), Wait());
        var first = Context(clock); await Run(store, clock, invoker, flow, first, Input("one"), TestContext.Current.CancellationToken);
        var changed = Flow(Render("different"), Wait());
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(store, clock, invoker, changed, Context(clock, first.OrchestrationCorrelationKey), IntegrationBatch.Empty, TestContext.Current.CancellationToken));
        clock.Now = clock.Now.AddSeconds(10);
        var done = Context(clock, first.OrchestrationCorrelationKey);
        await Run(store, clock, invoker, flow, done, IntegrationBatch.Empty, TestContext.Current.CancellationToken);
        Assert.Single(store.Checkpoints); Assert.NotNull(done.PendingCheckpointCompletion);
        flow.OutputMessage = "not-initialized";
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(store, clock, invoker, flow, Context(clock, first.OrchestrationCorrelationKey), IntegrationBatch.Empty, TestContext.Current.CancellationToken));
        Assert.Single(invoker.Calls);
        var completion = done.PendingCheckpointCompletion!.Value;
        await store.DeleteAsync(completion.FlowId, completion.CorrelationKey, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(store, clock, invoker, flow, Context(clock, first.OrchestrationCorrelationKey), IntegrationBatch.Empty, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EffectIntentIsPersistedBeforeInvocationAndFailureFreezesWithoutBlindReplay(bool disk)
    {
        var path = DiskPath();
        try
        {
            IFlowOrchestrationStateStore store = disk ? new DiskStore(path) : new InMemoryFlowOrchestrationStateStore();
            var clock = new Clock(); var invoker = new Invoker(); var node = Render("effect"); var flow = Flow(node, Render("later"));
            invoker.Action = async (_, context, _) =>
            {
                var checkpoint = (await store.GetAsync(context.FlowId, context.OrchestrationCorrelationKey!, default))!;
                Assert.Equal(node.Id, checkpoint.Native!.State.EffectNodeId);
                Assert.True(checkpoint.Native.RecoveryPending);
                throw new IOException("Remote outcome unknown.");
            };
            await Assert.ThrowsAsync<NativeAmbiguousEffectException>(() => Run(store, clock, invoker, flow, Context(clock), Input("one"), TestContext.Current.CancellationToken));
            if (disk) store = new DiskStore(path);
            var saved = (await store.GetAsync("native", NativeDurableExecutor.CorrelationKey("A"), TestContext.Current.CancellationToken))!;
            Assert.Equal("Faulted", saved.Native!.State.Status);
            Assert.Equal(node.Id, saved.Native.State.EffectNodeId);
            await Assert.ThrowsAsync<NativeAmbiguousEffectException>(() => Run(store, clock, invoker, flow, Context(clock, saved.CorrelationKey), IntegrationBatch.Empty, TestContext.Current.CancellationToken));
            Assert.Single(invoker.Calls);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedIntentAcknowledgementNeverInvokesEffectAndCommittedIntentFreezesRestart(bool committed)
    {
        var path = DiskPath();
        try
        {
            var store = new DiskStore(path) { FailIntentBeforeCommit = !committed, FailIntentAfterCommit = committed };
            var clock = new Clock(); var invoker = new Invoker(); var flow = Flow(Render("effect"));
            await Assert.ThrowsAsync<NativePersistenceException>(() => Run(store, clock, invoker, flow, Context(clock), Input("one"), TestContext.Current.CancellationToken));
            Assert.Empty(invoker.Calls);
            if (committed)
                await Assert.ThrowsAsync<NativeAmbiguousEffectException>(() => Run(new DiskStore(path), clock, invoker, flow, Context(clock, NativeDurableExecutor.CorrelationKey("A")), IntegrationBatch.Empty, TestContext.Current.CancellationToken));
            else Assert.False(File.Exists(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task EffectReturnedButOutcomePersistenceFailedRemainsFrozenAfterDiskRestart()
    {
        var path = DiskPath();
        try
        {
            var store = new DiskStore(path) { FailOutcomeBeforeCommit = true };
            var clock = new Clock(); var invoker = new Invoker(); var flow = Flow(Render("effect"), Render("later"));
            await Assert.ThrowsAsync<NativePersistenceException>(() => Run(store, clock, invoker, flow, Context(clock), Input("one"), TestContext.Current.CancellationToken));
            Assert.Equal("effect:one.json", Assert.Single(invoker.Calls));
            var saved = (await new DiskStore(path).GetAsync("native", "", TestContext.Current.CancellationToken))!;
            Assert.Equal(flow.Nodes[0].Id, saved.Native!.State.EffectNodeId);
            await Assert.ThrowsAsync<NativeAmbiguousEffectException>(() => Run(new DiskStore(path), clock, invoker, flow, Context(clock, saved.CorrelationKey), IntegrationBatch.Empty, TestContext.Current.CancellationToken));
            Assert.Single(invoker.Calls);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task MissingNamedOutputFaultsRatherThanDeletingCheckpointOrRunningDownstream()
    {
        var store = new InMemoryFlowOrchestrationStateStore(); var clock = new Clock(); var invoker = new Invoker();
        var flow = Flow(Wait(0)); flow.OutputMessage = "missing";
        var context = Context(clock);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(store, clock, invoker, flow, context, Input("one"), TestContext.Current.CancellationToken));
        Assert.Null(context.PendingCheckpointCompletion); Assert.Equal("Faulted", store.Checkpoints.Single().Native!.State.Status);
    }

    [Fact]
    public async Task ExactCorrelationIdentitiesDoNotCollapseCaseAndTimerResumeCannotCreateAnInstance()
    {
        Assert.NotEqual(NativeDurableExecutor.CorrelationKey("a"), NativeDurableExecutor.CorrelationKey("A"));
        var store = new InMemoryFlowOrchestrationStateStore(); var clock = new Clock(); var invoker = new Invoker();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(store, clock, invoker, Flow(Wait()), Context(clock, NativeDurableExecutor.CorrelationKey("missing")), IntegrationBatch.Empty, TestContext.Current.CancellationToken));
        var first = Context(clock); var flow = Flow(Receive("first"), Receive());
        await Run(store, clock, invoker, flow, first, Input("one"), TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<NativeUnmatchedMessageException>(() => Run(store, clock, invoker, flow, Context(clock, first.OrchestrationCorrelationKey), Input("two", group: "a"), TestContext.Current.CancellationToken));
        Assert.Single(store.Checkpoints);
    }

    [Fact]
    public void NativeSchemaRejectsInactiveFieldsTransactionsAndUnreachableBlockers()
    {
        static void Invalid(NativeFlowDefinition flow) => Assert.Throws<ArgumentException>(() => NativeFlowDefinition.Read(JsonSerializer.Serialize(flow, JsonSerializerOptions.Web)));
        Invalid(new() { Nodes = [Wait()] });
        Invalid(Flow(new NativeFlowNode { Kind = NativeFlowNodeKind.Sequence, DurationSeconds = 1 }));
        Invalid(Flow(new NativeFlowNode { Kind = NativeFlowNodeKind.Receive, MessageName = "msg", Channel = "input", CorrelationKeys = ["key", "key"] }));
        Invalid(Flow(new NativeFlowNode { Kind = NativeFlowNodeKind.SaveMessage, MessageName = "msg", Children = [Render("hidden")] }));
        Assert.Throws<ArgumentException>(() => NativeFlowDefinition.Read("{\"version\":1,\"durable\":true,\"nodes\":[{\"id\":\"tx\",\"kind\":\"Transaction\"}]}"));
        var blocked = Flow(Render("first"), new() { Kind = NativeFlowNodeKind.Blocked, BlockReason = "Transactions are unsupported", Children = [Wait()] });
        Assert.Throws<NotSupportedException>(() => NativeFlowDefinition.Read(JsonSerializer.Serialize(blocked, JsonSerializerOptions.Web)));
        Assert.Equal(3, NativeFlowDefinition.Read(JsonSerializer.Serialize(blocked, JsonSerializerOptions.Web), allowBlocked: true).AllNodes().Count());
    }

    private const string SharedChoices = "[{\"value\":\"a\",\"module\":\"shared-a\"},{\"value\":\"b\",\"module\":\"shared-b\"}]";
    private static NativeFlowNode Selecting(string id, string identity, string? ownChoices = null) => new()
    {
        Id = id, Kind = NativeFlowNodeKind.Render, Module = "render-dispatch", InputMessages = ["source"], MessageName = id + "-out",
        SelectionExpression = Text(identity), Settings = ownChoices is null ? new() : new() { ["casesJson"] = ownChoices }
    };
    private static NativeFlowDefinition SharedFlow(string? shared, params NativeFlowNode[] selecting) => new()
    {
        Durable = true, RenderChoicesJson = shared,
        Nodes = [new() { Kind = NativeFlowNodeKind.CreateXmlMessage, MessageName = "source", Expression = new() { Literal = NativeScalar.From("<source/>") } }, .. selecting]
    };

    [Fact]
    public async Task SelectionNodesWithoutOwnChoicesUseTheSharedFlowTableAndAnOwnTableOverridesIt()
    {
        var own = "[{\"value\":\"a\",\"module\":\"own-a\"}]";
        var flow = NativeFlowDefinition.Read(JsonSerializer.Serialize(SharedFlow(SharedChoices, Selecting("one", "a"), Selecting("two", "b"), Selecting("three", "a", own)), JsonSerializerOptions.Web));
        Assert.Equal(SharedChoices, flow.RenderChoicesJson);
        var clock = new Clock(); var invoker = new Invoker();
        await Run(new InMemoryFlowOrchestrationStateStore(), clock, invoker, flow, Context(clock), Input("one"), TestContext.Current.CancellationToken);
        Assert.Equal(["shared-a", "shared-b", "own-a"], invoker.Calls.Select(call => call.Split(':')[0]));
    }

    [Theory]
    [InlineData("<r xmlns='urn:x'/>", "urn:x#r")]
    [InlineData("<r/>", "r")]
    public async Task TheMessageTypeFactPicksTheSharedChoiceFromTheDocumentRoot(string xml, string messageType)
    {
        var choices = "[{\"value\":\"" + messageType + "\",\"module\":\"typed\"},{\"value\":\"other\",\"module\":\"wrong\"}]";
        var selecting = Selecting("one", "unused");
        selecting.SelectionExpression = new() { Kind = NativeExpressionKind.MessageValue, Fact = new() { Kind = NativeMessageFactKind.XmlMessageType, MessageName = "source" } };
        var definition = SharedFlow(choices, selecting);
        definition.Nodes[0].Expression = new() { Literal = NativeScalar.From(xml) };
        var flow = NativeFlowDefinition.Read(JsonSerializer.Serialize(definition, JsonSerializerOptions.Web));
        var clock = new Clock(); var invoker = new Invoker();
        await Run(new InMemoryFlowOrchestrationStateStore(), clock, invoker, flow, Context(clock), Input("one"), TestContext.Current.CancellationToken);
        Assert.Equal(["typed"], invoker.Calls.Select(call => call.Split(':')[0]));
    }

    [Fact]
    public async Task UnlistedIdentityInTheSharedTableFailsClosedWithoutRendering()
    {
        var flow = NativeFlowDefinition.Read(JsonSerializer.Serialize(SharedFlow(SharedChoices, Selecting("one", "missing")), JsonSerializerOptions.Web));
        var clock = new Clock(); var invoker = new Invoker();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new InMemoryFlowOrchestrationStateStore(), clock, invoker, flow, Context(clock), Input("one"), TestContext.Current.CancellationToken));
        Assert.Empty(invoker.Calls);
    }

    [Fact]
    public void SharedRenderChoicesAreValidatedAndRequiredByNodesWithoutTheirOwn()
    {
        static void Invalid(NativeFlowDefinition flow) => Assert.Throws<ArgumentException>(() => NativeFlowDefinition.Read(JsonSerializer.Serialize(flow, JsonSerializerOptions.Web)));
        Invalid(SharedFlow(null, Selecting("one", "a")));
        Invalid(SharedFlow("[]", Selecting("one", "a")));
        Invalid(SharedFlow("not json", Selecting("one", "a", "[{\"value\":\"a\",\"module\":\"x\"}]")));
        Invalid(SharedFlow("[{\"value\":\"a\",\"module\":\"render-dispatch\"}]"));
        var extra = Selecting("one", "a"); extra.Settings["other"] = "x";
        Invalid(SharedFlow(SharedChoices, extra));
        var unused = NativeFlowDefinition.Read(JsonSerializer.Serialize(SharedFlow(SharedChoices), JsonSerializerOptions.Web));
        Assert.Equal(SharedChoices, unused.RenderChoicesJson);
        Assert.DoesNotContain("renderChoicesJson", JsonSerializer.Serialize(SharedFlow(null, Selecting("one", "a", "[{\"value\":\"a\",\"module\":\"x\"}]")), JsonSerializerOptions.Web));
    }

    [Fact]
    public async Task CorruptCursorCannotSkipEffectsOrSilentlyReset()
    {
        var store = new InMemoryFlowOrchestrationStateStore(); var clock = new Clock(); var invoker = new Invoker(); var flow = Flow(Wait(), Render("never"));
        var first = Context(clock); await Run(store, clock, invoker, flow, first, Input("one"), TestContext.Current.CancellationToken);
        store.Checkpoints.Single().Native!.State.Stack[^1].NodeId = "unknown";
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(store, clock, invoker, flow, Context(clock, first.OrchestrationCorrelationKey), IntegrationBatch.Empty, TestContext.Current.CancellationToken));
        Assert.Empty(invoker.Calls); Assert.Single(store.Checkpoints);
    }

    [Theory]
    [InlineData(NativeFlowNodeKind.Render)]
    [InlineData(NativeFlowNodeKind.Augment)]
    [InlineData(NativeFlowNodeKind.Deliver)]
    public async Task VerifiedCommittedEffectRecoversNestedCursorWithoutInvocationReplay(NativeFlowNodeKind kind)
    {
        var path = DiskPath();
        try
        {
            var clock = new Clock(); var invoker = new Invoker(); var effect = new NativeFlowNode { Kind = kind, Module = "effect" };
            var flow = Flow(new NativeFlowNode { Kind = NativeFlowNodeKind.ForEach, Children = [
                new() { Kind = NativeFlowNodeKind.SaveMessage, MessageName = "original" }, effect, Wait(0)] });
            invoker.Action = (_, _, _) => throw new IOException("Outcome unknown");
            var first = Context(clock);
            first.RegisterSourceReceipt(new("held", "fetch", new() { Module = "fetch" }, new()));
            await Assert.ThrowsAsync<NativeAmbiguousEffectException>(() => Run(new DiskStore(path), clock, invoker, flow, first, Input("one"), TestContext.Current.CancellationToken));
            var recovery = new NativeDurableRecovery(new DiskStore(path), clock);
            var pending = await recovery.GetPendingEffectAsync("native", first.OrchestrationCorrelationKey!, flow, TestContext.Current.CancellationToken);
            Assert.Equal(new NativePendingEffect(effect.Id, kind, "effect"), pending);
            Assert.Equal(new[] { "EffectId", "Kind", "Module", "NodeId", "RequiresOutput" }, typeof(NativePendingEffect).GetProperties().Select(property => property.Name).Order(StringComparer.Ordinal));
            var before = (await new DiskStore(path).GetAsync("native", "", TestContext.Current.CancellationToken))!;
            Assert.Equal(pending, NativeDurableRecovery.Inspect(before)); Assert.True(pending!.RequiresOutput);
            var verifiedPayload = Input("verified").Payloads.Single();
            var verified = new IntegrationBatch([verifiedPayload with { Metadata = new Dictionary<string, string>(verifiedPayload.Metadata, StringComparer.Ordinal) { ["Group"] = "separate" } }]);
            await NativeDurableRecovery.ReconcileCommittedAsync(before, flow, effect.Id, "Destination audit record 123", verified, new DiskStore(path), clock, TestContext.Current.CancellationToken);
            var committed = (await new DiskStore(path).GetAsync("native", "", TestContext.Current.CancellationToken))!;
            Assert.Equal(before.Native!.State.Stack.Count - 1, committed.Native!.State.Stack.Count);
            Assert.Equal(before.Native.State.Stack[^2].Position, committed.Native.State.Stack[^1].Position);
            Assert.Null(committed.Native.State.EffectNodeId); Assert.False(committed.Native.RecoveryPending);
            Assert.Equal(clock.Now, committed.Native.DeadlineUtc); Assert.Equal(first.ExecutionId, committed.Native.LastExecutionId);
            Assert.Equal("one.json", committed.Native.State.Messages["original"].Single().Name);
            Assert.Equal("held", committed.SourceReceipts.Single().Id);
            var audit = Assert.Single(committed.Native.State.CommittedEffects);
            Assert.Equal(effect.Id, audit.NodeId); Assert.Equal("Destination audit record 123", audit.OperatorEvidence);
            Assert.Equal(before.Native.State.Operations, audit.Operation);
            Assert.Null(await recovery.GetPendingEffectAsync("native", first.OrchestrationCorrelationKey!, flow, TestContext.Current.CancellationToken));
            var resumed = Context(clock, first.OrchestrationCorrelationKey);
            var output = await Run(new DiskStore(path), clock, invoker, flow, resumed, IntegrationBatch.Empty, TestContext.Current.CancellationToken);
            Assert.Equal(kind == NativeFlowNodeKind.Deliver ? "one.json" : "verified.json", output.Payloads.Single().Name);
            if (kind == NativeFlowNodeKind.Deliver) Assert.Equal("verified.json", resumed.CapturedResponses.Single().Name);
            var recovered = kind == NativeFlowNodeKind.Deliver ? resumed.CapturedResponses.Single() : output.Payloads.Single();
            Assert.Equal("A", recovered.Metadata["group"]); Assert.Equal("separate", recovered.Metadata["Group"]);
            Assert.Single(invoker.Calls); Assert.NotNull(resumed.PendingCheckpointCompletion);
            await Assert.ThrowsAsync<InvalidOperationException>(() => recovery.ConfirmCommittedAsync("native", first.OrchestrationCorrelationKey!, flow, effect.Id, "Already reconciled", IntegrationBatch.Empty, TestContext.Current.CancellationToken));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task RecoveryRejectsStaleIdentityDefinitionMissingOutputAndBlankEvidenceWithoutMutation()
    {
        var store = new InMemoryFlowOrchestrationStateStore(); var clock = new Clock(); var invoker = new Invoker();
        var effect = Render("effect"); var flow = Flow(effect);
        invoker.Action = (_, _, _) => throw new IOException("Unknown effect");
        var first = Context(clock);
        await Assert.ThrowsAsync<NativeAmbiguousEffectException>(() => Run(store, clock, invoker, flow, first, Input("one"), TestContext.Current.CancellationToken));
        var recovery = new NativeDurableRecovery(store, clock); var key = first.OrchestrationCorrelationKey!;
        var before = JsonSerializer.Serialize(store.Checkpoints.Single(), JsonSerializerOptions.Web);
        await Assert.ThrowsAsync<InvalidOperationException>(() => recovery.ConfirmCommittedAsync("native", key, flow, "stale", "Verified", Input("verified"), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() => recovery.ConfirmCommittedAsync("native", key, flow, effect.Id, " ", Input("verified"), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() => recovery.ConfirmCommittedAsync("native", key, flow, effect.Id, "Verified", null, TestContext.Current.CancellationToken));
        var changed = Flow(new NativeFlowNode { Id = effect.Id, Kind = effect.Kind, Module = "changed" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => recovery.ConfirmCommittedAsync("native", key, changed, effect.Id, "Verified", Input("verified"), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => recovery.GetPendingEffectAsync("native", key, changed, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => recovery.ConfirmCommittedAsync("NATIVE", key, flow, effect.Id, "Verified", Input("verified"), TestContext.Current.CancellationToken));
        Assert.Equal(before, JsonSerializer.Serialize(store.Checkpoints.Single(), JsonSerializerOptions.Web));
        await recovery.ConfirmCommittedAsync("native", key, flow, effect.Id, "Verified empty transform output", IntegrationBatch.Empty, TestContext.Current.CancellationToken);
        Assert.Empty(store.Checkpoints.Single().Payloads);
        await Assert.ThrowsAsync<InvalidOperationException>(() => recovery.ConfirmCommittedAsync("native", key, flow, effect.Id, "Stale", Input("verified"), TestContext.Current.CancellationToken));
        Assert.Single(invoker.Calls);
    }

    [Fact]
    public async Task RecoveryRejectsReceiveFaultAndWaitWithoutInflightEffect()
    {
        var store = new InMemoryFlowOrchestrationStateStore(); var clock = new Clock(); var invoker = new Invoker();
        var receive = Receive(seconds: 1); var flow = Flow(Receive("first"), receive);
        var first = Context(clock); await Run(store, clock, invoker, flow, first, Input("one"), TestContext.Current.CancellationToken);
        var recovery = new NativeDurableRecovery(store, clock);
        Assert.Null(await recovery.GetPendingEffectAsync("native", first.OrchestrationCorrelationKey!, flow, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => recovery.ConfirmCommittedAsync("native", first.OrchestrationCorrelationKey!, flow, receive.Id, "No external commit", IntegrationBatch.Empty, TestContext.Current.CancellationToken));
        clock.Now = clock.Now.AddSeconds(1);
        await Assert.ThrowsAsync<TimeoutException>(() => Run(store, clock, invoker, flow, Context(clock, first.OrchestrationCorrelationKey), IntegrationBatch.Empty, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => recovery.ConfirmCommittedAsync("native", first.OrchestrationCorrelationKey!, flow, receive.Id, "No external commit", IntegrationBatch.Empty, TestContext.Current.CancellationToken));
        Assert.Empty(invoker.Calls); Assert.Equal("Faulted", store.Checkpoints.Single().Native!.State.Status);
    }

    [Fact]
    public async Task VerifiedCommitPersistenceFailurePreservesIntentUntilExplicitSuccessfulConfirmation()
    {
        var path = DiskPath();
        try
        {
            var clock = new Clock(); var invoker = new Invoker(); var effect = Render("effect"); var flow = Flow(effect);
            invoker.Action = (_, _, _) => throw new IOException("Unknown effect");
            var first = Context(clock);
            await Assert.ThrowsAsync<NativeAmbiguousEffectException>(() => Run(new DiskStore(path), clock, invoker, flow, first, Input("one"), TestContext.Current.CancellationToken));
            var recovery = new NativeDurableRecovery(new DiskStore(path) { FailOutcomeBeforeCommit = true }, clock);
            await Assert.ThrowsAsync<NativePersistenceException>(() => recovery.ConfirmCommittedAsync("native", first.OrchestrationCorrelationKey!, flow, effect.Id, "Verified at destination", Input("verified"), TestContext.Current.CancellationToken));
            var saved = (await new DiskStore(path).GetAsync("native", "", TestContext.Current.CancellationToken))!;
            Assert.Equal(effect.Id, saved.Native!.State.EffectNodeId); Assert.Empty(saved.Native.State.CommittedEffects);
            await new NativeDurableRecovery(new DiskStore(path), clock).ConfirmCommittedAsync("native", first.OrchestrationCorrelationKey!, flow, effect.Id, "Verified at destination", Input("verified"), TestContext.Current.CancellationToken);
            var result = await Run(new DiskStore(path), clock, invoker, flow, Context(clock, first.OrchestrationCorrelationKey), IntegrationBatch.Empty, TestContext.Current.CancellationToken);
            Assert.Equal("verified.json", result.Payloads.Single().Name); Assert.Single(invoker.Calls);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task LostVerifiedCommitAcknowledgementNeverDuplicatesResponseOrReplaysEffect()
    {
        var path = DiskPath();
        try
        {
            var clock = new Clock(); var invoker = new Invoker();
            var effect = new NativeFlowNode { Kind = NativeFlowNodeKind.Deliver, Module = "effect" }; var flow = Flow(effect);
            invoker.Action = (_, _, _) => throw new IOException("Unknown delivery");
            var first = Context(clock);
            await Assert.ThrowsAsync<NativeAmbiguousEffectException>(() => Run(new DiskStore(path), clock, invoker, flow, first, Input("one"), TestContext.Current.CancellationToken));
            var inspected = (await new DiskStore(path).GetAsync("native", "", TestContext.Current.CancellationToken))!;
            await Assert.ThrowsAsync<NativePersistenceException>(() => NativeDurableRecovery.ReconcileCommittedAsync(inspected, flow, effect.Id, "Verified response", Input("response"), new DiskStore(path) { FailOutcomeAfterCommit = true }, clock, TestContext.Current.CancellationToken));
            await Assert.ThrowsAsync<InvalidOperationException>(() => NativeDurableRecovery.ReconcileCommittedAsync(inspected, flow, effect.Id, "Stale confirmation", Input("response"), new DiskStore(path), clock, TestContext.Current.CancellationToken));
            var current = (await new DiskStore(path).GetAsync("native", "", TestContext.Current.CancellationToken))!;
            Assert.Null(NativeDurableRecovery.Inspect(current)); Assert.Single(current.Native!.State.Responses);
            Assert.Single(current.Native.State.CommittedEffects);
            var context = Context(clock, first.OrchestrationCorrelationKey);
            await Run(new DiskStore(path), clock, invoker, flow, context, IntegrationBatch.Empty, TestContext.Current.CancellationToken);
            Assert.Single(context.CapturedResponses); Assert.Single(invoker.Calls); Assert.NotNull(context.PendingCheckpointCompletion);
        }
        finally { File.Delete(path); }
    }

    private static NativeExpression Variable(string name) => new() { Kind = NativeExpressionKind.Variable, Variable = name };
    private static NativeExpression Text(string value) => new() { Literal = NativeScalar.From(value) };
    private static NativeFlowNode Declare(string name, NativeScalarType type, NativeExpression initial) => new()
    { Kind = NativeFlowNodeKind.DeclareVariable, Variable = name, VariableType = type, Expression = initial };
    private static NativeFlowNode Failing() => new()
    { Kind = NativeFlowNodeKind.SetVariable, Variable = "n", Expression = new() { Kind = NativeExpressionKind.Length, Operands = [new() { Literal = NativeScalar.From(5) }] } };
    private static NativeFlowNode Try(NativeFlowNode[] body, NativeFlowNode[] handler, string? message = "ex_Message", string? details = null) => new()
    { Kind = NativeFlowNodeKind.Try, Children = [.. body], Otherwise = [.. handler], ExceptionMessageVariable = message, ExceptionDetailsVariable = details };

    [Fact]
    public async Task TryHandlerRunsAfterABodyFaultWithExceptionVariablesAndSkipsRestOfBody()
    {
        var store = new InMemoryFlowOrchestrationStateStore(); var clock = new Clock(); var invoker = new Invoker();
        var flow = Flow(Declare("n", NativeScalarType.Int32, new() { Literal = NativeScalar.From(0) }), Render("before"),
            Try([Render("body"), Failing(), Render("skipped")],
                [new() { Kind = NativeFlowNodeKind.If, Expression = new() { Kind = NativeExpressionKind.Greater, Operands = [new() { Kind = NativeExpressionKind.Length, Operands = [Variable("ex_Message")] }, new() { Literal = NativeScalar.From(0) }] },
                    Children = [Render("handled")] },
                 new() { Kind = NativeFlowNodeKind.If, Expression = new() { Kind = NativeExpressionKind.Greater, Operands = [new() { Kind = NativeExpressionKind.Length, Operands = [Variable("ex_Details")] }, new() { Literal = NativeScalar.From(0) }] },
                    Children = [Render("detailed")] }], details: "ex_Details"),
            Render("after"));
        var context = Context(clock);
        await Run(store, clock, invoker, flow, context, Input("one"), TestContext.Current.CancellationToken);
        Assert.Equal(new[] { "before:one.json", "body:one.json", "handled:one.json", "detailed:one.json", "after:one.json" }, invoker.Calls);
        Assert.NotNull(context.PendingCheckpointCompletion);
    }

    [Fact]
    public async Task TryDoesNotCatchTerminateAndOuterTryHandlesFaultsInsideAHandler()
    {
        var clock = new Clock();
        var terminated = Flow(Try([new() { Kind = NativeFlowNodeKind.Terminate, TerminateMessage = "stop" }], [Render("handled")]));
        var invoker = new Invoker();
        await Assert.ThrowsAsync<NativeTerminationException>(() => Run(new InMemoryFlowOrchestrationStateStore(), clock, invoker, terminated, Context(clock), Input("one"), TestContext.Current.CancellationToken));
        Assert.Empty(invoker.Calls);

        var nested = Flow(Declare("n", NativeScalarType.Int32, new() { Literal = NativeScalar.From(0) }),
            Try([Try([Failing()], [Failing(), Render("inner-skipped")], "inner")], [Render("outer")], "outer"));
        invoker = new();
        await Run(new InMemoryFlowOrchestrationStateStore(), clock, invoker, nested, Context(clock), Input("one"), TestContext.Current.CancellationToken);
        Assert.Equal(new[] { "outer:one.json" }, invoker.Calls);
    }

    [Fact]
    public async Task TryNeverCatchesAFailedEffectAndFaultsWithAmbiguousIntent()
    {
        var clock = new Clock(); var invoker = new Invoker { Action = (_, _, _) => throw new InvalidOperationException("send failed") };
        var flow = Flow(Try([new() { Kind = NativeFlowNodeKind.Deliver, Module = "send" }], [Render("handled")]));
        await Assert.ThrowsAsync<NativeAmbiguousEffectException>(() => Run(new InMemoryFlowOrchestrationStateStore(), clock, invoker, flow, Context(clock), Input("one"), TestContext.Current.CancellationToken));
        Assert.Equal(new[] { "send:one.json" }, invoker.Calls);
    }

    [Fact]
    public async Task TryHandlerStateSurvivesAWaitInsideTheHandler()
    {
        var store = new InMemoryFlowOrchestrationStateStore(); var clock = new Clock(); var invoker = new Invoker();
        var flow = Flow(Declare("n", NativeScalarType.Int32, new() { Literal = NativeScalar.From(0) }), Try([Failing()], [Wait(5), Render("handled")]), Render("after"));
        var first = Context(clock);
        await Run(store, clock, invoker, flow, first, Input("one"), TestContext.Current.CancellationToken);
        Assert.Equal(2, store.Checkpoints.Single().Native!.State.Stack.Count(cursor => cursor.NodeId.Length != 0));
        Assert.Equal(2, store.Checkpoints.Single().Native!.State.Stack[1].Phase);
        clock.Now += TimeSpan.FromSeconds(5);
        await Run(store, clock, invoker, flow, Context(clock, first.OrchestrationCorrelationKey), IntegrationBatch.Empty, TestContext.Current.CancellationToken);
        Assert.Equal(new[] { "handled:one.json", "after:one.json" }, invoker.Calls);
    }

    [Fact]
    public void TryRequiresDurableValidNamesAndCannotBeUsedOnOtherKinds()
    {
        _ = NativeFlowDefinition.Read(JsonSerializer.Serialize(Flow(Try([], [], "ex", "details")), JsonSerializerOptions.Web));
        Assert.Throws<ArgumentException>(() => NativeFlowDefinition.Read(JsonSerializer.Serialize(Flow(Try([], [], "1bad")), JsonSerializerOptions.Web)));
        Assert.Throws<ArgumentException>(() => NativeFlowDefinition.Read(JsonSerializer.Serialize(Flow(Try([], [], "same", "same")), JsonSerializerOptions.Web)));
        Assert.Throws<ArgumentException>(() => NativeFlowDefinition.Read(JsonSerializer.Serialize(new NativeFlowDefinition { Nodes = [Try([], [])] }, JsonSerializerOptions.Web)));
        Assert.Throws<ArgumentException>(() => NativeFlowDefinition.Read(JsonSerializer.Serialize(Flow(new NativeFlowNode { Kind = NativeFlowNodeKind.Sequence, ExceptionMessageVariable = "ex" }), JsonSerializerOptions.Web)));
    }

    [Fact]
    public async Task TerminateFaultsTheInstanceWithItsMessageAndSkipsLaterNodes()
    {
        var path = DiskPath();
        try
        {
            var clock = new Clock(); var invoker = new Invoker();
            var flow = Flow(Render("before"), new() { Kind = NativeFlowNodeKind.If, Conditions = [Condition("kind", "accepted")],
                Children = [new() { Id = "stop", Name = "Invalid Address", Kind = NativeFlowNodeKind.Terminate, TerminateMessage = "Invalid SFTP Address" }] }, Render("after"));
            var context = Context(clock);
            var failure = await Assert.ThrowsAsync<NativeTerminationException>(() => Run(new DiskStore(path), clock, invoker, flow, context, Input("one"), TestContext.Current.CancellationToken));
            Assert.Contains("Invalid SFTP Address", failure.Message);
            Assert.Equal(new[] { "before:one.json" }, invoker.Calls);
            var saved = (await new DiskStore(path).GetAsync("native", "", TestContext.Current.CancellationToken))!;
            Assert.Equal("Faulted", saved.Native!.State.Status);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task NamedAugmentPreservesWorkingBatchAndOtherMessagesAcrossWait()
    {
        var store = new InMemoryFlowOrchestrationStateStore(); var clock = new Clock(); var invoker = new Invoker();
        invoker.Action = (module, _, batch) => Task.FromResult(module == "augment" ? Input("modified") : batch);
        var flow = Flow(new() { Kind = NativeFlowNodeKind.SaveMessage, MessageName = "original" },
            new() { Kind = NativeFlowNodeKind.Augment, Module = "augment", InputMessages = ["original"], MessageName = "output" },
            Wait(1), new() { Kind = NativeFlowNodeKind.Deliver, Module = "send", MessageName = "output" });
        var first = Context(clock); await Run(store, clock, invoker, flow, first, Input("one"), TestContext.Current.CancellationToken);
        var saved = store.Checkpoints.Single();
        Assert.Equal("one.json", saved.Payloads.Single().Name);
        Assert.Equal("one.json", saved.Native!.State.Messages["original"].Single().Name);
        Assert.Equal("modified.json", saved.Native.State.Messages["output"].Single().Name);
        clock.Now += TimeSpan.FromSeconds(1);
        await Run(store, clock, invoker, flow, Context(clock, first.OrchestrationCorrelationKey), IntegrationBatch.Empty, TestContext.Current.CancellationToken);
        Assert.Equal(new[] { "augment:one.json", "send:modified.json" }, invoker.Calls);
    }

    [Fact]
    public async Task RealNamedBillingAugmentsComposeOnCopyInOrder()
    {
        var catalog = new FakeExecutableModuleCatalog().AddAugment(new SetContextPropertyAugmentModule());
        using var services = new ServiceCollection().AddSingleton<IModuleCatalog>(catalog).BuildServiceProvider();
        var augment = new Service.Modules.AugmentModuleInvoker(services); var invoker = new Invoker();
        var store = new InMemoryFlowOrchestrationStateStore(); var clock = new Clock();
        NativeFlowNode Set(string input, string value) => new() { Kind = NativeFlowNodeKind.Augment, Module = "set-context-property-augment",
            InputMessages = [input], MessageName = "outbound", Settings = new() { ["propertyName"] = "FileName", ["propertyNamespace"] = "urn:mime", ["propertyValue"] = value } };
        var flow = Flow(new() { Kind = NativeFlowNodeKind.SaveMessage, MessageName = "original" }, Set("original", "first"), Set("outbound", "second"), Wait(1));
        var module = new NativeControlFlowAugmentModule(augment, invoker, store, clock, invoker);
        await module.AugmentAsync(Context(clock), Input("one"), Step(flow), TestContext.Current.CancellationToken);
        var checkpoint = store.Checkpoints.Single();
        Assert.Equal("second", checkpoint.Native!.State.Messages["outbound"].Single().Metadata["{urn:mime}FileName"]);
        Assert.False(checkpoint.Native.State.Messages["original"].Single().Metadata.ContainsKey("{urn:mime}FileName"));
        Assert.False(checkpoint.Payloads.Single().Metadata.ContainsKey("{urn:mime}FileName"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NamedAugmentLostOutcomeOnDiskNeverReplays(bool committed)
    {
        var path = DiskPath();
        try
        {
            var clock = new Clock(); var invoker = new Invoker();
            invoker.Action = (_, _, _) => Task.FromResult(Input("modified"));
            var effect = new NativeFlowNode { Id = "augment", Kind = NativeFlowNodeKind.Augment, Module = "augment", InputMessages = ["original"], MessageName = "output" };
            var flow = Flow(new() { Kind = NativeFlowNodeKind.SaveMessage, MessageName = "original" }, effect, Wait(1));
            var first = Context(clock); var failingStore = new DiskStore(path) { FailOutcomeBeforeCommit = !committed, FailOutcomeAfterCommit = committed };
            await Assert.ThrowsAsync<NativePersistenceException>(() => Run(failingStore, clock, invoker, flow, first, Input("one"), TestContext.Current.CancellationToken));
            var store = new DiskStore(path); var saved = (await store.GetAsync("native", "", TestContext.Current.CancellationToken))!;
            if (!committed)
            {
                await Assert.ThrowsAsync<NativeAmbiguousEffectException>(() => Run(store, clock, invoker, flow, Context(clock, saved.CorrelationKey), IntegrationBatch.Empty, TestContext.Current.CancellationToken));
                await new NativeDurableRecovery(store, clock).ConfirmCommittedAsync("native", saved.CorrelationKey, flow, effect.Id, "verified output", Input("modified"), TestContext.Current.CancellationToken);
            }
            saved = (await store.GetAsync("native", "", TestContext.Current.CancellationToken))!;
            Assert.Equal("modified.json", saved.Native!.State.Messages["output"].Single().Name);
            Assert.Equal("one.json", saved.Payloads.Single().Name);
            await Run(store, clock, invoker, flow, Context(clock, saved.CorrelationKey), IntegrationBatch.Empty, TestContext.Current.CancellationToken);
            Assert.Single(invoker.Calls);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task NamedAugmentAmbiguousEffectRequiresVerifiedRecoveryWithoutReplay()
    {
        var store = new InMemoryFlowOrchestrationStateStore(); var clock = new Clock(); var invoker = new Invoker();
        invoker.Action = (_, _, _) => throw new IOException("Uncertain augment outcome");
        var effect = new NativeFlowNode { Id = "augment", Kind = NativeFlowNodeKind.Augment, Module = "augment", InputMessages = ["original"], MessageName = "output" };
        var flow = Flow(new() { Kind = NativeFlowNodeKind.SaveMessage, MessageName = "original" }, effect, Wait(1));
        var first = Context(clock);
        await Assert.ThrowsAsync<NativeAmbiguousEffectException>(() => Run(store, clock, invoker, flow, first, Input("one"), TestContext.Current.CancellationToken));
        var saved = store.Checkpoints.Single(); var recovery = new NativeDurableRecovery(store, clock);
        Assert.Equal(NativeFlowNodeKind.Augment, NativeDurableRecovery.Inspect(saved)!.Kind);
        await Assert.ThrowsAsync<ArgumentException>(() => recovery.ConfirmCommittedAsync("native", saved.CorrelationKey, flow, effect.Id, "verified", IntegrationBatch.Empty, TestContext.Current.CancellationToken));
        await recovery.ConfirmCommittedAsync("native", saved.CorrelationKey, flow, effect.Id, "verified output", Input("modified"), TestContext.Current.CancellationToken);
        saved = store.Checkpoints.Single();
        Assert.Equal("one.json", saved.Payloads.Single().Name);
        Assert.Equal("one.json", saved.Native!.State.Messages["original"].Single().Name);
        Assert.Equal("modified.json", saved.Native.State.Messages["output"].Single().Name);
        await Run(store, clock, invoker, flow, Context(clock, first.OrchestrationCorrelationKey), IntegrationBatch.Empty, TestContext.Current.CancellationToken);
        Assert.Single(invoker.Calls);
    }

    [Theory]
    [InlineData("multiple")]
    [InlineData("empty")]
    [InlineData("non-durable")]
    [InlineData("no-output")]
    [InlineData("no-input")]
    public void NamedAugmentRejectsInvalidConfigurations(string variation)
    {
        var node = new NativeFlowNode { Kind = NativeFlowNodeKind.Augment, Module = "augment", InputMessages = ["input"], MessageName = "output" };
        var flow = Flow(node);
        switch (variation)
        {
            case "multiple": node.InputMessages = ["input", "other"]; break;
            case "empty": node.InputMessages = []; break;
            case "non-durable": flow.Durable = false; break;
            case "no-output": node.MessageName = ""; break;
            case "no-input": node.InputMessages = null; break;
        }
        Assert.Throws<ArgumentException>(() => NativeFlowDefinition.Read(JsonSerializer.Serialize(flow, JsonSerializerOptions.Web)));
    }

    [Fact]
    public void TerminateRequiresAMessageAndDurableExecution()
    {
        string Json(NativeFlowNode node, bool durable) => JsonSerializer.Serialize(new NativeFlowDefinition { Durable = durable, Nodes = [node] }, JsonSerializerOptions.Web);
        _ = NativeFlowDefinition.Read(Json(new() { Kind = NativeFlowNodeKind.Terminate, TerminateMessage = "stop" }, true));
        Assert.Throws<ArgumentException>(() => NativeFlowDefinition.Read(Json(new() { Kind = NativeFlowNodeKind.Terminate, TerminateMessage = " " }, true)));
        Assert.Throws<ArgumentException>(() => NativeFlowDefinition.Read(Json(new() { Kind = NativeFlowNodeKind.Terminate }, true)));
        Assert.Throws<ArgumentException>(() => NativeFlowDefinition.Read(Json(new() { Kind = NativeFlowNodeKind.Terminate, TerminateMessage = "stop" }, false)));
        Assert.Throws<ArgumentException>(() => NativeFlowDefinition.Read(Json(new() { Kind = NativeFlowNodeKind.Sequence, TerminateMessage = "stop" }, true)));
    }
}
