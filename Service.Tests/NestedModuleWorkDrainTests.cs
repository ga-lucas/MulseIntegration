using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Service.Modules;

namespace Service.Tests;

public sealed class NestedModuleWorkDrainTests
{
    [Theory]
    [InlineData("augment", false)]
    [InlineData("render", false)]
    [InlineData("transform", false)]
    [InlineData("deliver", false)]
    [InlineData("response", false)]
    [InlineData("augment", true)]
    [InlineData("render", true)]
    [InlineData("transform", true)]
    [InlineData("deliver", true)]
    [InlineData("response", true)]
    public async Task NestedInvocationDrainsBeforeReturningAndReleasingLease(string kind, bool uncertain)
    {
        var registered = new TaskCompletionSource<(FlowWorkTracker.WorkLease Lease, FlowWorkTracker Tracker)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = 0;
        FlowWorkTracker.WorkLease Register(FlowExecutionContext context)
        {
            var tracker = context.Work;
            var lease = tracker.RegisterExternalEffect();
            registered.SetResult((lease, tracker));
            return lease;
        }
        var catalog = new FakeExecutableModuleCatalog
        {
            NestedRelease = () => { Interlocked.Increment(ref released); return ValueTask.CompletedTask; }
        };
        catalog.AddAugment(new DelegateAugmentModule("nested", (context, batch, _, _) => { Register(context); return Task.FromResult(batch); }));
        catalog.AddRender(new DelegateRenderModule("nested", (context, batch, _, _) => { Register(context); return Task.FromResult(batch); }));
        catalog.AddTransform(new TestTransform(context => Register(context)));
        catalog.AddDeliver(new TestDelivery(context => Register(context)));
        using var services = new ServiceCollection().AddSingleton<IModuleCatalog>(catalog).BuildServiceProvider();
        var context = new FlowExecutionContext("flow", "execution", DateTimeOffset.UtcNow);
        var batch = new IntegrationBatch([new("item", BinaryData.FromString("input"), "text/plain", new Dictionary<string, string>())]);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var parentTracker = context.Work;
        var parentContinued = false;
        var execution = FlowRuntime.InvokeAndDrainStageAsync(context, async () =>
        {
            var enclosingTracker = context.Work;
            var settings = new Dictionary<string, string>();
            switch (kind)
            {
                case "augment": await new AugmentModuleInvoker(services).AugmentAsync("nested", context, batch, settings, timeout.Token); break;
                case "render": await new RenderModuleInvoker(services).RenderAsync("nested", context, batch, settings, timeout.Token); break;
                case "transform": await new ModuleInvoker(services).InvokeTransformAsync("nested", context, [], settings, timeout.Token); break;
                case "deliver": await new DeliverModuleInvoker(services).DeliverAsync("nested", context, batch, settings, timeout.Token); break;
                case "response": settings["expectsResponse"] = "true"; await new DeliverModuleInvoker(services).DeliverAsync("nested", context, batch, settings, timeout.Token); break;
                default: throw new InvalidOperationException("Unknown test invocation.");
            }
            Assert.Same(enclosingTracker, context.Work);
            parentContinued = true;
            return true;
        }, timeout.Token);
        var (effect, tracker) = await registered.Task.WaitAsync(timeout.Token);
        Assert.False(execution.IsCompleted);
        Assert.Equal(0, Volatile.Read(ref released));
        Assert.False(parentContinued);
        if (uncertain) effect.MarkUncertain(); else effect.ConfirmExternalEffectSettled();
        if (uncertain) await Assert.ThrowsAsync<FlowDurabilityException>(() => execution.WaitAsync(timeout.Token));
        else Assert.True(await execution.WaitAsync(timeout.Token));
        Assert.Equal(1, Volatile.Read(ref released));
        Assert.Equal(!uncertain, parentContinued);
        Assert.Throws<InvalidOperationException>(() => tracker.RegisterWork());
        Assert.Same(parentTracker, context.Work);
        if (uncertain) await Assert.ThrowsAsync<InvalidOperationException>(() => parentTracker.CloseAndDrainAsync());
        else await parentTracker.CloseAndDrainAsync();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RuntimeDoesNotAdvanceParentUntilNestedWorkDrains(bool uncertain, bool cleanupFails)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture("Sqlite");
        var pair = fixture.Journal();
        var entered = new TaskCompletionSource<FlowWorkTracker.WorkLease>(TaskCreationOptions.RunContinuationsAsynchronously);
        var advanced = 0;
        var pipeline = new PipelineDefinition
        {
            Id = "nested", Fetches = [new() { Id = "source", Fetch = new() { Module = "fetch" } }],
            Parses = [new() { Id = "parsed", FetchNodeIds = ["source"], Parse = new() { Module = "parse" } }],
            Augments = [new() { Module = "parent" }]
        };
        var batch = new IntegrationBatch([new("item", BinaryData.FromString("input"), "text/plain", new Dictionary<string, string>())]);
        var catalog = new FakeExecutableModuleCatalog()
            .AddFetch(new DelegateFetchModule("fetch", (_, _, _, _) => Task.FromResult(batch)))
            .AddParse(DelegateModuleFactory.PassthroughParse("parse"))
            .AddRender(new DelegateRenderModule("nested", (context, input, _, _) =>
            {
                entered.SetResult(context.Work.RegisterExternalEffect());
                return Task.FromResult(input);
            }));
        if (cleanupFails) catalog.NestedRelease = () => entered.Task.IsCompleted
            ? throw new IOException("Synthetic cleanup failure.") : ValueTask.CompletedTask;
        using var services = new ServiceCollection().AddSingleton<IModuleCatalog>(catalog).BuildServiceProvider();
        var invoker = new RenderModuleInvoker(services);
        catalog.AddAugment(new DelegateAugmentModule("parent", async (context, input, _, ct) =>
        {
            var output = await invoker.RenderAsync("nested", context, input, new Dictionary<string, string>(), ct);
            Interlocked.Increment(ref advanced);
            return output;
        }));
        var runtime = new FlowRuntime(new FakeFlowDefinitionService(pipeline), catalog,
            new FlowOrchestrationStateStore(pair.Store), new FlowRetryStateStore(pair.Store), new ConfigValueResolver(pair.Store),
            TimeProvider.System, NullLogger<FlowRuntime>.Instance, pair.Journal);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var execution = runtime.ExecuteAsync(pipeline.Id, timeout.Token);
        var effect = await entered.Task.WaitAsync(timeout.Token);
        Assert.Equal(0, Volatile.Read(ref advanced));
        using (var before = fixture.Factory.CreateDbContext())
            Assert.Empty(await before.ExecutionEvents.Where(row => row.Stage == "augment:0" && row.State == "Succeeded").ToArrayAsync(timeout.Token));
        if (uncertain) effect.MarkUncertain(); else effect.ConfirmExternalEffectSettled();
        if (uncertain) await Assert.ThrowsAsync<FlowDurabilityException>(() => execution.WaitAsync(timeout.Token));
        else Assert.Equal(FlowExecutionOutcome.Completed, (await execution.WaitAsync(timeout.Token)).Outcome);
        Assert.Equal(uncertain ? 0 : 1, Volatile.Read(ref advanced));
        using var after = fixture.Factory.CreateDbContext();
        Assert.Equal(uncertain ? "OwnershipUncertain" : "Completed", (await after.Executions.SingleAsync(timeout.Token)).State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedNestedInvocationWaitsForWorkUnlessDrainIsCancelled(bool cancel)
    {
        var registered = new TaskCompletionSource<FlowWorkTracker.WorkLease>(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = 0;
        var catalog = new FakeExecutableModuleCatalog { NestedRelease = () => { Interlocked.Increment(ref released); return ValueTask.CompletedTask; } };
        catalog.AddRender(new DelegateRenderModule("nested", (context, _, _, _) =>
        {
            registered.SetResult(context.Work.RegisterWork());
            throw new InvalidOperationException("Nested invocation failed.");
        }));
        using var services = new ServiceCollection().AddSingleton<IModuleCatalog>(catalog).BuildServiceProvider();
        var context = new FlowExecutionContext("flow", "execution", DateTimeOffset.UtcNow);
        using var cancellation = new CancellationTokenSource();
        var invocation = new RenderModuleInvoker(services).RenderAsync("nested", context, IntegrationBatch.Empty, new Dictionary<string, string>(), cancellation.Token);
        var work = await registered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.False(invocation.IsCompleted);
        Assert.Equal(0, Volatile.Read(ref released));
        if (cancel)
        {
            cancellation.Cancel();
            await Assert.ThrowsAsync<FlowDurabilityException>(() => invocation.WaitAsync(TimeSpan.FromSeconds(15)));
            Assert.Equal(1, Volatile.Read(ref released));
            work.CompleteWork();
            await Assert.ThrowsAsync<InvalidOperationException>(() => context.Work.CloseAndDrainAsync());
        }
        else
        {
            work.CompleteWork();
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => invocation.WaitAsync(TimeSpan.FromSeconds(15)));
            Assert.Equal("Nested invocation failed.", error.Message);
            Assert.Equal(1, Volatile.Read(ref released));
            await context.Work.CloseAndDrainAsync();
        }
    }

    private sealed class TestTransform(Func<FlowExecutionContext, FlowWorkTracker.WorkLease> register) : ITransformModule
    {
        public ModuleDescriptor Descriptor { get; } = new("nested", "nested", ModuleKind.Transform, "test");
        public Task<JsonNode?> InvokeAsync(FlowExecutionContext context, IReadOnlyList<JsonNode?> inputs, ModuleStepDefinition step, CancellationToken cancellationToken)
        {
            register(context);
            return Task.FromResult<JsonNode?>(JsonValue.Create("result"));
        }
    }

    private sealed class TestDelivery(Func<FlowExecutionContext, FlowWorkTracker.WorkLease> register) : IRequestResponseDeliverModule
    {
        public ModuleDescriptor Descriptor { get; } = new("nested", "nested", ModuleKind.Deliver, "test");
        public Task DeliverAsync(FlowExecutionContext context, IntegrationBatch batch, ModuleStepDefinition step, CancellationToken cancellationToken)
        {
            register(context);
            return Task.CompletedTask;
        }
        public Task<IntegrationBatch> DeliverAndCaptureResponseAsync(FlowExecutionContext context, IntegrationBatch batch, ModuleStepDefinition step, CancellationToken cancellationToken)
        {
            register(context);
            return Task.FromResult(batch);
        }
    }
}
