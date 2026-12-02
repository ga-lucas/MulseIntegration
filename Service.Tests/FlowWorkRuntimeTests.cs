using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Mulse.Modules.Execution;

namespace Service.Tests;

public sealed class FlowWorkRuntimeTests
{
    [Theory]
    [InlineData("settled")]
    [InlineData("uncertain")]
    [InlineData("cancelled")]
    public async Task RuntimeWaitsForRegisteredWorkOrHoldsTheExecution(string outcome)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture("Sqlite");
        var pair = fixture.Journal();
        var entered = new TaskCompletionSource<FlowWorkTracker.WorkLease>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pipeline = new PipelineDefinition
        {
            Id = "orders",
            Fetches = [new() { Id = "source", Fetch = new() { Module = "fetch" } }],
            Parses = [new() { Id = "parsed", FetchNodeIds = ["source"], Parse = new() { Module = "parse" } }]
        };
        var catalog = new FakeExecutableModuleCatalog()
            .AddFetch(new DelegateFetchModule("fetch", (context, _, _, _) =>
            {
                entered.TrySetResult(context.Work.RegisterExternalEffect());
                return Task.FromResult(IntegrationBatch.Empty);
            }))
            .AddParse(DelegateModuleFactory.PassthroughParse("parse"));
        var runtime = new FlowRuntime(new FakeFlowDefinitionService(pipeline), catalog,
            new FlowOrchestrationStateStore(pair.Store), new FlowRetryStateStore(pair.Store), new ConfigValueResolver(pair.Store),
            TimeProvider.System, NullLogger<FlowRuntime>.Instance, pair.Journal);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var execution = runtime.ExecuteAsync(pipeline.Id, cancellation.Token);
        var effect = await entered.Task.WaitAsync(cancellation.Token);
        Assert.False(execution.IsCompleted);
        using (var before = fixture.Factory.CreateDbContext())
            Assert.Equal("Running", (await before.Executions.SingleAsync()).State);
        if (outcome == "settled")
        {
            effect.ConfirmExternalEffectSettled();
            Assert.Equal(FlowExecutionOutcome.Completed, (await execution.WaitAsync(cancellation.Token)).Outcome);
        }
        else
        {
            if (outcome == "uncertain") effect.MarkUncertain();
            else cancellation.Cancel();
            await Assert.ThrowsAsync<FlowDurabilityException>(() => execution.WaitAsync(TimeSpan.FromSeconds(10)));
            if (outcome == "cancelled") effect.ConfirmExternalEffectSettled();
        }
        using var after = fixture.Factory.CreateDbContext();
        var saved = await after.Executions.SingleAsync();
        Assert.Equal(outcome == "settled" ? "Completed" : "OwnershipUncertain", saved.State);
        if (outcome != "settled")
        {
            await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.CloseHeldAsync(saved.ExecutionId, "Reviewed evidence.", default));
            await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.BeginAsync(pipeline,
                new FlowExecutionContext(pipeline.Id, "replacement", DateTimeOffset.UtcNow), default));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FetchWorkDrainsBeforeParseAndClosedStageRejectsLateRegistration(bool uncertain)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture("Sqlite");
        var pair = fixture.Journal();
        var entered = new TaskCompletionSource<FlowWorkTracker.WorkLease>(TaskCreationOptions.RunContinuationsAsynchronously);
        var startLate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateResult = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var parseCalls = 0;
        var pipeline = new PipelineDefinition
        {
            Id = "orders", Fetches = [new() { Id = "source", Fetch = new() { Module = "fetch" } }],
            Parses = [new() { Id = "parsed", FetchNodeIds = ["source"], Parse = new() { Module = "parse" } }]
        };
        var catalog = new FakeExecutableModuleCatalog()
            .AddFetch(new DelegateFetchModule("fetch", (context, _, _, _) =>
            {
                entered.TrySetResult(context.Work.RegisterExternalEffect());
                _ = Task.Run(async () =>
                {
                    await startLate.Task;
                    lateResult.TrySetResult(Record.Exception(() => context.Work.RegisterWork()));
                });
                return Task.FromResult(new IntegrationBatch([new("input", BinaryData.FromString("value"), "text/plain", new Dictionary<string, string>())]));
            }))
            .AddParse(new DelegateParseModule("parse", (_, batch, _, _) => { Interlocked.Increment(ref parseCalls); return Task.FromResult(batch); }));
        var runtime = new FlowRuntime(new FakeFlowDefinitionService(pipeline), catalog,
            new FlowOrchestrationStateStore(pair.Store), new FlowRetryStateStore(pair.Store), new ConfigValueResolver(pair.Store),
            TimeProvider.System, NullLogger<FlowRuntime>.Instance, pair.Journal);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var execution = runtime.ExecuteAsync(pipeline.Id, timeout.Token);
        var effect = await entered.Task.WaitAsync(timeout.Token);
        Assert.Equal(0, Volatile.Read(ref parseCalls));
        using (var before = fixture.Factory.CreateDbContext())
            Assert.Empty(await before.ExecutionEvents.Where(row => row.Stage == "fetch:source" && row.State == "Succeeded").ToArrayAsync());
        if (uncertain) effect.MarkUncertain(); else effect.ConfirmExternalEffectSettled();
        if (uncertain) await Assert.ThrowsAsync<FlowDurabilityException>(() => execution);
        else Assert.Equal(FlowExecutionOutcome.Completed, (await execution).Outcome);
        startLate.SetResult();
        Assert.IsType<InvalidOperationException>(await lateResult.Task.WaitAsync(timeout.Token));
        Assert.Equal(uncertain ? 0 : 1, Volatile.Read(ref parseCalls));
        using var after = fixture.Factory.CreateDbContext();
        Assert.Equal(uncertain ? "OwnershipUncertain" : "Completed", (await after.Executions.SingleAsync()).State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeliveryRemainsInFlightUntilRegisteredEffectDrains(bool uncertain)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture("Sqlite");
        var pair = fixture.Journal();
        var entered = new TaskCompletionSource<FlowWorkTracker.WorkLease>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pipeline = new PipelineDefinition
        {
            Id = "orders", Fetches = [new() { Id = "source", Fetch = new() { Module = "fetch" } }],
            Parses = [new() { Id = "parsed", FetchNodeIds = ["source"], Parse = new() { Module = "parse" } }],
            Deliveries = [new() { Render = new() { Module = "render" }, Delivers = [new() { Deliver = new() { Module = "deliver" } }] }]
        };
        var catalog = new FakeExecutableModuleCatalog()
            .AddFetch(new DelegateFetchModule("fetch", (_, _, _, _) => Task.FromResult(new IntegrationBatch([new("input", BinaryData.FromString("value"), "text/plain", new Dictionary<string, string>())]))))
            .AddParse(DelegateModuleFactory.PassthroughParse("parse"))
            .AddRender(DelegateModuleFactory.PassthroughRender("render"))
            .AddDeliver(new DelegateDeliverModule("deliver", (context, _, _, _) => { entered.SetResult(context.Work.RegisterExternalEffect()); return Task.CompletedTask; }));
        var runtime = new FlowRuntime(new FakeFlowDefinitionService(pipeline), catalog,
            new FlowOrchestrationStateStore(pair.Store), new FlowRetryStateStore(pair.Store), new ConfigValueResolver(pair.Store),
            TimeProvider.System, NullLogger<FlowRuntime>.Instance, pair.Journal);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var execution = runtime.ExecuteAsync(pipeline.Id, timeout.Token);
        var effect = await entered.Task.WaitAsync(timeout.Token);
        using (var before = fixture.Factory.CreateDbContext())
        {
            Assert.Equal("InFlight", (await before.Deliveries.SingleAsync()).State);
            Assert.Empty(await before.ExecutionEvents.Where(row => row.Stage == "delivery:0:deliver:0" && row.State == "Succeeded").ToArrayAsync());
        }
        if (uncertain) effect.MarkUncertain(); else effect.ConfirmExternalEffectSettled();
        if (uncertain) await Assert.ThrowsAsync<FlowDurabilityException>(() => execution);
        else Assert.Equal(FlowExecutionOutcome.Completed, (await execution).Outcome);
        using var after = fixture.Factory.CreateDbContext();
        Assert.Equal(uncertain ? "Unknown" : "Succeeded", (await after.Deliveries.SingleAsync()).State);
        Assert.Equal(uncertain ? "OwnershipUncertain" : "Completed", (await after.Executions.SingleAsync()).State);
    }

    [Fact]
    public async Task UncertainStageRemainsHeldEvenWhenModuleLeaseCleanupThrows()
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture("Sqlite");
        var pair = fixture.Journal();
        var entered = new TaskCompletionSource<FlowWorkTracker.WorkLease>(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = 0;
        var pipeline = new PipelineDefinition
        {
            Id = "orders", Fetches = [new() { Id = "source", Fetch = new() { Module = "fetch" } }],
            Parses = [new() { Id = "parsed", FetchNodeIds = ["source"], Parse = new() { Module = "parse" } }]
        };
        var catalog = new FakeExecutableModuleCatalog()
            .AddFetch(new DelegateFetchModule("fetch", (context, _, _, _) =>
            {
                entered.SetResult(context.Work.RegisterExternalEffect());
                return Task.FromResult(IntegrationBatch.Empty);
            }))
            .AddParse(DelegateModuleFactory.PassthroughParse("parse"));
        catalog.FetchRelease = () => { Interlocked.Increment(ref released); throw new IOException("Synthetic cleanup failure."); };
        var runtime = new FlowRuntime(new FakeFlowDefinitionService(pipeline), catalog,
            new FlowOrchestrationStateStore(pair.Store), new FlowRetryStateStore(pair.Store), new ConfigValueResolver(pair.Store),
            TimeProvider.System, NullLogger<FlowRuntime>.Instance, pair.Journal);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var execution = runtime.ExecuteAsync(pipeline.Id, timeout.Token);
        var effect = await entered.Task.WaitAsync(timeout.Token);
        Assert.Equal(0, Volatile.Read(ref released));
        effect.MarkUncertain();
        await Assert.ThrowsAsync<FlowDurabilityException>(() => execution);
        Assert.Equal(1, Volatile.Read(ref released));
        using var db = fixture.Factory.CreateDbContext();
        Assert.Equal("OwnershipUncertain", (await db.Executions.SingleAsync()).State);
    }

    [Fact]
    public async Task FailedStageStillWaitsForRegisteredWorkBeforeFinalizing()
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture("Sqlite");
        var pair = fixture.Journal();
        var entered = new TaskCompletionSource<FlowWorkTracker.WorkLease>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pipeline = new PipelineDefinition
        {
            Id = "orders",
            Fetches = [new() { Id = "source", Fetch = new() { Module = "fetch" } }],
            Parses = [new() { Id = "parsed", FetchNodeIds = ["source"], Parse = new() { Module = "parse" } }]
        };
        var catalog = new FakeExecutableModuleCatalog()
            .AddFetch(new DelegateFetchModule("fetch", (context, _, _, _) =>
            {
                entered.TrySetResult(context.Work.RegisterWork());
                throw new InvalidOperationException("Fetch failed.");
            }))
            .AddParse(DelegateModuleFactory.PassthroughParse("parse"));
        var runtime = new FlowRuntime(new FakeFlowDefinitionService(pipeline), catalog,
            new FlowOrchestrationStateStore(pair.Store), new FlowRetryStateStore(pair.Store), new ConfigValueResolver(pair.Store),
            TimeProvider.System, NullLogger<FlowRuntime>.Instance, pair.Journal);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var execution = runtime.ExecuteAsync(pipeline.Id, timeout.Token);
        var work = await entered.Task.WaitAsync(timeout.Token);
        Assert.False(execution.IsCompleted);
        using (var before = fixture.Factory.CreateDbContext())
            Assert.Equal("Running", (await before.Executions.SingleAsync()).State);
        work.CompleteWork();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => execution.WaitAsync(timeout.Token));
        Assert.Contains("Fetch failed", error.Message);
        using var after = fixture.Factory.CreateDbContext();
        Assert.Equal("Failed", (await after.Executions.SingleAsync()).State);
    }
}
