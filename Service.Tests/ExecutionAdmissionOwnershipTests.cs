using System.Runtime.InteropServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Service.Tests;

public sealed class ExecutionAdmissionOwnershipTests
{
    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task ConcurrentBeginsForSameRunningExecutionAdmitOnlyOne(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = new FlowExecutionContext("orders", "run-1", DateTimeOffset.UtcNow);
        var pipeline = new PipelineDefinition { Id = context.FlowId };
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<Exception?> Begin()
        {
            await start.Task;
            return await Record.ExceptionAsync(() => pair.Journal.BeginAsync(pipeline, new(context.FlowId, context.ExecutionId, context.StartedAt), default));
        }
        var first = Task.Run(Begin);
        var second = Task.Run(Begin);
        start.TrySetResult();
        var outcomes = await Task.WhenAll(first, second);
        Assert.Single(outcomes, error => error is null);
        var rejected = Assert.Single(outcomes, error => error is not null);
        Assert.IsType<FlowDurabilityException>(rejected);
        Assert.Contains("already running", rejected.Message);
        using var db = fixture.Factory.CreateDbContext();
        Assert.Equal("Running", (await db.Executions.SingleAsync()).State);
        Assert.Single(await db.ExecutionEvents.ToArrayAsync());
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task StaleServiceInstanceCannotAdmitSameExecution(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var first = fixture.Journal();
        var second = fixture.Journal();
        var context = new FlowExecutionContext("orders", "run-1", DateTimeOffset.UtcNow);
        var pipeline = new PipelineDefinition { Id = context.FlowId };
        await first.Journal.BeginAsync(pipeline, context, default);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => second.Journal.BeginAsync(pipeline, new(context.FlowId, context.ExecutionId, context.StartedAt), default));
        var restarted = fixture.Journal();
        var error = await Assert.ThrowsAsync<FlowDurabilityException>(() => restarted.Journal.BeginAsync(pipeline, new(context.FlowId, context.ExecutionId, context.StartedAt), default));
        Assert.Contains("already running", error.Message);
        using var db = fixture.Factory.CreateDbContext();
        Assert.Single(await db.ExecutionEvents.ToArrayAsync());
        Assert.Null((await db.Executions.SingleAsync()).WorkerAssignment);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task ConcurrentDistinctExecutionsForSameFlowAdmitOnlyOne(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<Exception?> Begin(string id)
        {
            await start.Task;
            return await Record.ExceptionAsync(() => pair.Journal.BeginAsync(new() { Id = "orders" }, new("ORDERS", id, DateTimeOffset.UtcNow), default));
        }
        var first = Task.Run(() => Begin("first"));
        var second = Task.Run(() => Begin("second"));
        start.SetResult();
        var results = await Task.WhenAll(first, second);
        Assert.Single(results, error => error is null);
        Assert.IsType<FlowDurabilityException>(Assert.Single(results, error => error is not null));
        using var db = fixture.Factory.CreateDbContext();
        Assert.Single(await db.Executions.ToArrayAsync());
        Assert.Single(await db.ExecutionEvents.ToArrayAsync());
    }

    [Theory]
    [MemberData(nameof(WorkerAtomicStartTests.AdmissionOrderCases), MemberType = typeof(WorkerAtomicStartTests))]
    public async Task CommittedLocalAdmissionFencesCompetingLocalExecutionInEitherOrder(string provider, bool firstWins)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var pipeline = new PipelineDefinition { Id = "orders" };
        var first = new FlowExecutionContext("orders", firstWins ? "first" : "second", DateTimeOffset.UtcNow);
        var second = new FlowExecutionContext("ORDERS", firstWins ? "second" : "first", DateTimeOffset.UtcNow);
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        fixture.CommitFailure.OnCommitted = () =>
        {
            committed.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("Local admission commit barrier was not released.");
        };
        try
        {
            var admitted = Task.Run(() => pair.Journal.BeginAsync(pipeline, first, default));
            await committed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var competing = pair.Journal.BeginAsync(pipeline, second, default);
            Assert.False(competing.IsCompleted);
            fixture.CommitFailure.OnCommitted = null;
            release.Set();
            await admitted.WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.ThrowsAsync<FlowDurabilityException>(() => competing.WaitAsync(TimeSpan.FromSeconds(10)));
            using var db = fixture.Factory.CreateDbContext();
            Assert.Equal(first.ExecutionId, (await db.Executions.SingleAsync()).ExecutionId);
            Assert.Single(await db.ExecutionEvents.ToArrayAsync());
        }
        finally
        {
            fixture.CommitFailure.OnCommitted = null;
            release.Set();
        }
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task LocalAndHeldExecutionFenceOtherLocalAdmissionsAcrossInstances(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var original = fixture.Journal();
        var owner = new FlowExecutionContext("orders", "first", DateTimeOffset.UtcNow);
        var replacement = new FlowExecutionContext("ORDERS", "second", DateTimeOffset.UtcNow);
        var pipeline = new PipelineDefinition { Id = "orders" };
        await original.Journal.BeginAsync(pipeline, owner, default);
        var fresh = fixture.Journal();
        await Assert.ThrowsAsync<FlowDurabilityException>(() => fresh.Journal.BeginAsync(pipeline, replacement, default));
        await original.Journal.FinishAsync(owner, "Held", "Owner finished.", default);
        var afterFinish = fixture.Journal();
        await Assert.ThrowsAsync<FlowDurabilityException>(() => afterFinish.Journal.BeginAsync(pipeline, replacement, default));
        var independent = new FlowExecutionContext("invoices", "independent", DateTimeOffset.UtcNow);
        await afterFinish.Journal.BeginAsync(new() { Id = independent.FlowId }, independent, default);
        await afterFinish.Journal.FinishAsync(independent, "Completed", null, default);
        using var db = fixture.Factory.CreateDbContext();
        Assert.Equal(2, await db.Executions.CountAsync());
        Assert.Equal("Held", (await db.Executions.SingleAsync(row => row.ExecutionId == owner.ExecutionId)).State);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task ActiveLocalFetchCannotBeReadmittedOrStartedAsFreshWorker(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var entered = new TaskCompletionSource<FlowExecutionContext>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var pipeline = new PipelineDefinition
        {
            Id = "orders",
            Fetches = [new() { Id = "source", Fetch = new() { Module = "fetch" } }],
            Parses = [new() { Id = "parsed", FetchNodeIds = ["source"], Parse = new() { Module = "parse" } }]
        };
        var catalog = new FakeExecutableModuleCatalog()
            .AddFetch(new DelegateFetchModule("fetch", async (context, _, _, token) =>
            {
                Interlocked.Increment(ref calls);
                entered.TrySetResult(context);
                await release.Task.WaitAsync(token);
                return IntegrationBatch.Empty;
            }))
            .AddParse(DelegateModuleFactory.PassthroughParse("parse"));
        var runtime = new FlowRuntime(new FakeFlowDefinitionService(pipeline), catalog,
            new FlowOrchestrationStateStore(pair.Store), new FlowRetryStateStore(pair.Store), new ConfigValueResolver(pair.Store),
            TimeProvider.System, NullLogger<FlowRuntime>.Instance, pair.Journal);
        var options = new WorkerSupervisorOptions(2, 2, TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(100),
            TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1));
        var dotnet = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..",
            OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        var workers = new Dictionary<string, WorkerProcess>();
        await using var supervisor = new WorkerSupervisor(options, TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            async (flow, token) => workers[flow] = await WorkerProcess.StartAsync(flow, dotnet, typeof(Mulse.FlowWorker.Program).Assembly.Location, TimeSpan.FromSeconds(10), token));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var execution = runtime.ExecuteAsync(pipeline.Id, timeout.Token);
        try
        {
            var context = await entered.Task.WaitAsync(timeout.Token);
            var status = await supervisor.EnsureStartedAsync(context.FlowId, timeout.Token);
            await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.BeginAsync(pipeline, context, timeout.Token));
            await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.BeginWorkerExecutionAsync(pipeline, context, Guid.NewGuid(), timeout.Token));
            await Assert.ThrowsAsync<FlowDurabilityException>(() => supervisor.AssignJournalAsync(context.FlowId, status.Generation!, context.ExecutionId, pair.Journal, timeout.Token));
            var rejected = await Assert.ThrowsAsync<FlowDurabilityException>(() => supervisor.AssignFencedJournalAsync(context.FlowId, status.Generation!, context.ExecutionId, pair.Journal, timeout.Token));
            Assert.Contains("has not been drained", rejected.Message);
            var independent = new FlowExecutionContext("invoices", "independent", DateTimeOffset.UtcNow);
            var other = await supervisor.EnsureStartedAsync(independent.FlowId, timeout.Token);
            var session = await supervisor.BeginFencedExecutionAsync(independent.FlowId, other.Generation!, new() { Id = independent.FlowId }, independent, pair.Journal, timeout.Token);
            await supervisor.ConnectFencedJournalAsync(independent.FlowId, other.Generation!, session, timeout.Token);
            await workers[independent.FlowId].ProbeJournalAsync("fetch:independent", timeout.Token);
            await workers[context.FlowId].PingAsync(timeout.Token);
            Assert.False(execution.IsCompleted);
            Assert.Equal(1, Volatile.Read(ref calls));
            using var before = fixture.Factory.CreateDbContext();
            Assert.Null((await before.Executions.SingleAsync(row => row.ExecutionId == context.ExecutionId)).WorkerAssignment);
            Assert.Single(await before.ExecutionEvents.Where(row => row.ExecutionKey == Mulse.Persistence.WorkspaceDocument.Identity(context.ExecutionId) && row.Stage == "fetch:source" && row.State == "Started").ToArrayAsync());
            await supervisor.StopAsync(independent.FlowId, timeout.Token);
        }
        finally { release.TrySetResult(); }
        Assert.Equal(FlowExecutionOutcome.Completed, (await execution.WaitAsync(timeout.Token)).Outcome);
        using var db = fixture.Factory.CreateDbContext();
        Assert.Equal("Completed", (await db.Executions.SingleAsync(row => row.FlowId == pipeline.Id)).State);
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "fetch:source" && row.State == "Started").ToArrayAsync());
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task FinishedExecutionRejectsLateLocalStageAndFinish(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = new FlowExecutionContext("orders", "run-1", DateTimeOffset.UtcNow);
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, default);
        await pair.Journal.FinishAsync(context, "Retrying", null, default);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.StageAsync(context, "fetch:late", "Started", null, null, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.FinishAsync(context, "Completed", null, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.ClaimAsync("http:orders", context, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.CompleteAsync(context, "http:orders", true, default));
        using var db = fixture.Factory.CreateDbContext();
        Assert.Equal("Retrying", (await db.Executions.SingleAsync()).State);
        Assert.Equal(2, await db.ExecutionEvents.CountAsync());
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task FinishedExecutionRejectsLateDeliveryWrites(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = new FlowExecutionContext("orders", "run-1", DateTimeOffset.UtcNow);
        var action = new DeliveryActionDefinition { Deliver = new() { Module = "deliver" } };
        const string stage = "delivery:0:deliver:0";
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, default);
        await pair.Journal.PrepareDeliveryIntentAsync(context, stage, action, IntegrationBatch.Empty, default);
        await pair.Journal.FinishAsync(context, "Retrying", null, default);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.PrepareDeliveryIntentAsync(context, "delivery:0:deliver:1", action, IntegrationBatch.Empty, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.DeliveryStateAsync(context, stage, "InFlight", default));
        using var db = fixture.Factory.CreateDbContext();
        Assert.Equal("Retrying", (await db.Executions.SingleAsync()).State);
        Assert.Equal("Prepared", (await db.Deliveries.SingleAsync()).State);
        Assert.Equal(2, await db.ExecutionEvents.CountAsync());
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task AcknowledgedRetryingExecutionCanStillResume(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = new FlowExecutionContext("orders", "run-1", DateTimeOffset.UtcNow);
        var pipeline = new PipelineDefinition { Id = context.FlowId };
        await pair.Journal.BeginAsync(pipeline, context, default);
        await pair.Journal.FinishAsync(context, "Retrying", null, default);
        var retry = new FlowExecutionContext(context.FlowId, context.ExecutionId, context.StartedAt);
        await pair.Journal.BeginAsync(pipeline, retry, default);
        using var db = fixture.Factory.CreateDbContext();
        Assert.Equal("Running", (await db.Executions.SingleAsync()).State);
        Assert.Equal(3, await db.ExecutionEvents.CountAsync());
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task PreviousLocalAttemptCannotWriteWhenAnotherAttemptIsRunning(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal(encrypted: true);
        var old = new FlowExecutionContext("orders", "run-1", DateTimeOffset.UtcNow);
        var current = new FlowExecutionContext(old.FlowId, old.ExecutionId, old.StartedAt);
        var pipeline = new PipelineDefinition { Id = old.FlowId };
        var action = new DeliveryActionDefinition { Deliver = new() { Module = "deliver" } };
        await pair.Journal.BeginAsync(pipeline, old, default);
        await pair.Journal.FinishAsync(old, "Retrying", null, default);
        await pair.Journal.BeginAsync(pipeline, current, default);
        const string stage = "delivery:0:deliver:0";
        await pair.Journal.PrepareDeliveryIntentAsync(current, stage, action, IntegrationBatch.Empty, default);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.StageAsync(old, "fetch:late", "Started", null, null, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.FinishAsync(old, "Completed", null, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.ClaimAsync("http:orders", old, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.CompleteAsync(old, "http:orders", true, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.PrepareDeliveryIntentAsync(old, "delivery:0:deliver:1", action, IntegrationBatch.Empty, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.DeliveryStateAsync(old, stage, "InFlight", default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.BeginAsync(pipeline, old, default));
        await pair.Journal.StageAsync(current, "fetch:current", "Started", null, null, default);
        await pair.Journal.DeliveryStateAsync(current, stage, "InFlight", default);
        await pair.Journal.DeliveryStateAsync(current, stage, "Succeeded", default);
        await pair.Journal.FinishAsync(current, "Completed", null, default);
        using var db = fixture.Factory.CreateDbContext();
        Assert.Equal("Completed", (await db.Executions.SingleAsync()).State);
        Assert.Equal("Succeeded", (await db.Deliveries.SingleAsync()).State);
        Assert.DoesNotContain(await db.ExecutionEvents.ToArrayAsync(), item => item.Stage == "fetch:late");
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task ReturnedFetchDoesNotProveDetachedWorkDrainedOrPermitWorkerTakeover(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var started = new TaskCompletionSource<FlowExecutionContext>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var effect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? detached = null;
        var pipeline = new PipelineDefinition
        {
            Id = "orders",
            Fetches = [new() { Id = "source", Fetch = new() { Module = "fetch" } }],
            Parses = [new() { Id = "parsed", FetchNodeIds = ["source"], Parse = new() { Module = "parse" } }]
        };
        var catalog = new FakeExecutableModuleCatalog()
            .AddFetch(new DelegateFetchModule("fetch", (context, _, _, _) =>
            {
                detached = Task.Run(async () =>
                {
                    started.TrySetResult(context);
                    await release.Task;
                    effect.TrySetResult();
                });
                return Task.FromResult(IntegrationBatch.Empty);
            }))
            .AddParse(DelegateModuleFactory.PassthroughParse("parse"));
        var runtime = new FlowRuntime(new FakeFlowDefinitionService(pipeline), catalog,
            new FlowOrchestrationStateStore(pair.Store), new FlowRetryStateStore(pair.Store), new ConfigValueResolver(pair.Store),
            TimeProvider.System, NullLogger<FlowRuntime>.Instance, pair.Journal);
        var options = new WorkerSupervisorOptions(1, 1, TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(100),
            TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1));
        var dotnet = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..",
            OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        await using var supervisor = new WorkerSupervisor(options, TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            async (flow, token) => await WorkerProcess.StartAsync(flow, dotnet, typeof(Mulse.FlowWorker.Program).Assembly.Location, TimeSpan.FromSeconds(10), token));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        try
        {
            var status = await supervisor.EnsureStartedAsync(pipeline.Id, timeout.Token);
            var execution = runtime.ExecuteAsync(pipeline.Id, timeout.Token);
            var context = await started.Task.WaitAsync(timeout.Token);
            Assert.Equal(FlowExecutionOutcome.Completed, (await execution.WaitAsync(timeout.Token)).Outcome);
            Assert.False(effect.Task.IsCompleted);
            var error = await Assert.ThrowsAsync<FlowDurabilityException>(() => supervisor.AssignFencedJournalAsync(
                context.FlowId, status.Generation!, context.ExecutionId, pair.Journal, timeout.Token));
            Assert.Contains("has not been drained", error.Message);
            using (var db = fixture.Factory.CreateDbContext())
            {
                var saved = await db.Executions.SingleAsync();
                Assert.Equal("Completed", saved.State);
                Assert.Null(saved.WorkerAssignment);
            }
            release.TrySetResult();
            await effect.Task.WaitAsync(timeout.Token);
            await detached!.WaitAsync(timeout.Token);
        }
        finally
        {
            release.TrySetResult();
            if (detached is not null) await detached.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task RecoveryDuringLiveFetchDoesNotAdmitReplacementButAllowsIndependentFlow(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var original = fixture.Journal();
        var entered = new TaskCompletionSource<FlowExecutionContext>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var pipeline = new PipelineDefinition
        {
            Id = "orders",
            Fetches = [new() { Id = "source", Fetch = new() { Module = "fetch" } }],
            Parses = [new() { Id = "parsed", FetchNodeIds = ["source"], Parse = new() { Module = "parse" } }]
        };
        var catalog = new FakeExecutableModuleCatalog()
            .AddFetch(new DelegateFetchModule("fetch", async (context, _, _, token) =>
            {
                Interlocked.Increment(ref calls);
                entered.TrySetResult(context);
                await release.Task.WaitAsync(token);
                return IntegrationBatch.Empty;
            }))
            .AddParse(DelegateModuleFactory.PassthroughParse("parse"));
        var runtime = new FlowRuntime(new FakeFlowDefinitionService(pipeline), catalog,
            new FlowOrchestrationStateStore(original.Store), new FlowRetryStateStore(original.Store), new ConfigValueResolver(original.Store),
            TimeProvider.System, NullLogger<FlowRuntime>.Instance, original.Journal);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var execution = runtime.ExecuteAsync(pipeline.Id, timeout.Token);
        try
        {
            var context = await entered.Task.WaitAsync(timeout.Token);
            var recovered = fixture.Journal();
            await recovered.Journal.RecoverAsync(timeout.Token);
            Assert.False(execution.IsCompleted);
            Assert.Equal(1, Volatile.Read(ref calls));
            Assert.True(await recovered.Journal.IsBlockedAsync(context.FlowId, timeout.Token));
            await Assert.ThrowsAsync<FlowDurabilityException>(() => recovered.Journal.BeginAsync(pipeline, context, timeout.Token));
            await Assert.ThrowsAsync<FlowDurabilityException>(() => recovered.Journal.BeginWorkerExecutionAsync(pipeline, context, Guid.NewGuid(), timeout.Token));
            await Assert.ThrowsAsync<FlowDurabilityException>(() => recovered.Journal.ClaimAsync("http:orders", new("orders", "replacement", DateTimeOffset.UtcNow), timeout.Token));
            await Assert.ThrowsAsync<FlowDurabilityException>(() => recovered.Journal.CompleteAsync(context, "http:orders", true, timeout.Token));
            await Assert.ThrowsAsync<FlowDurabilityException>(() => recovered.Journal.CloseHeldAsync(context.ExecutionId, "Reviewed evidence and abandoned the input.", timeout.Token));
            var independent = new FlowExecutionContext("invoices", "independent", DateTimeOffset.UtcNow);
            await recovered.Journal.BeginAsync(new() { Id = independent.FlowId }, independent, timeout.Token);
            await recovered.Journal.FinishAsync(independent, "Completed", null, timeout.Token);
        }
        finally { release.TrySetResult(); }
        await Assert.ThrowsAsync<FlowDurabilityException>(() => execution.WaitAsync(timeout.Token));
        using var db = fixture.Factory.CreateDbContext();
        Assert.Equal("OwnershipUncertain", (await db.Executions.SingleAsync(row => row.FlowId == "orders")).State);
        Assert.Equal("Completed", (await db.Executions.SingleAsync(row => row.FlowId == "invoices")).State);
        Assert.Equal(1, Volatile.Read(ref calls));
    }
}
