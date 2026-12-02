using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Service.Tests;

public sealed class FencedWorkerSupervisorTests
{
    private static WorkerSupervisorOptions Options() => new(2, 8, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(30),
        TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2));
    private static FlowExecutionContext Context(string flow = "orders", string execution = "run-1") => new(flow, execution, DateTimeOffset.UtcNow);
    private static IntegrationBatch Batch(string value) => new([new("message", BinaryData.FromString(value), "text/plain", new Dictionary<string, string>())]);

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task StopDrainsAndReconcilesOnlyTheAssignedExecution(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context();
        var independent = Context("invoices", "run-2");
        var workers = new Dictionary<string, FakeWorker>();
        await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            (flow, _) => Task.FromResult<IWorkerProcess>(workers[flow] = new FakeWorker()));
        var status = await supervisor.EnsureStartedAsync(context.FlowId, default);
        var otherStatus = await supervisor.EnsureStartedAsync(independent.FlowId, default);
        var session = await supervisor.BeginFencedExecutionAsync(context.FlowId, status.Generation!, new() { Id = context.FlowId }, context, pair.Journal, default);
        var other = await supervisor.BeginFencedExecutionAsync(independent.FlowId, otherStatus.Generation!, new() { Id = independent.FlowId }, independent, pair.Journal, default);
        Assert.Equal("Running", (await supervisor.EnsureStartedAsync(context.FlowId, default)).State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.ReleaseJournalAsync(context.FlowId, status.Generation!, session, default));
        await pair.Journal.EnqueueConfirmedAsync("flow-link:orders", Guid.NewGuid(), Batch("input"), default);
        await session.ClaimAsync(status.Generation!, "flow-link:orders", context, default);
        await session.PrepareDeliveryIntentAsync(status.Generation!, context, "delivery:0:deliver:0", new() { Deliver = new() { Module = "deliver" } }, Batch("input"), default);
        await session.DeliveryStateAsync(status.Generation!, context, "delivery:0:deliver:0", "InFlight", default);
        await supervisor.StopAsync(context.FlowId, default);
        Assert.True(workers[context.FlowId].HasExited);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.StageAsync(status.Generation!, context, "late", "Started", null, null, default));
        await other.StageAsync(otherStatus.Generation!, independent, "fetch:independent", "Started", null, null, default);
        using var db = fixture.Factory.CreateDbContext();
        var order = await db.Executions.SingleAsync(row => row.ExecutionId == context.ExecutionId);
        var invoice = await db.Executions.SingleAsync(row => row.ExecutionId == independent.ExecutionId);
        Assert.Equal("Held", order.State);
        Assert.Null(order.WorkerAssignment);
        Assert.Null(order.WorkerIncarnation);
        Assert.Equal("Running", invoice.State);
        Assert.NotNull(invoice.WorkerAssignment);
        Assert.Equal("Unknown", (await db.Deliveries.SingleAsync()).State);
        Assert.Equal("Held", (await db.Messages.SingleAsync()).State);
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "recovery").ToArrayAsync());
        Assert.Equal("Stopped", supervisor.GetStatuses().Single(row => row.FlowId == context.FlowId).State);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task CompletedExecutionIsReleasedOnlyAfterConfirmedStop(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context();
        var worker = new FakeWorker { FailDispose = true };
        await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            (_, _) => Task.FromResult<IWorkerProcess>(worker));
        var status = await supervisor.EnsureStartedAsync(context.FlowId, default);
        var session = await supervisor.BeginFencedExecutionAsync(context.FlowId, status.Generation!, new() { Id = context.FlowId }, context, pair.Journal, default);
        await session.FinishAsync(status.Generation!, context, "Completed", null, default);
        await Assert.ThrowsAsync<WorkerCleanupException>(() => supervisor.StopAsync(context.FlowId, default));
        using (var db = fixture.Factory.CreateDbContext())
        {
            var saved = await db.Executions.SingleAsync();
            Assert.Equal("Completed", saved.State);
            Assert.NotNull(saved.WorkerAssignment);
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.EnsureStartedAsync(context.FlowId, default));
        worker.FailDispose = false;
        await supervisor.StopAsync(context.FlowId, default);
        using var after = fixture.Factory.CreateDbContext();
        var completed = await after.Executions.SingleAsync();
        Assert.Equal("Completed", completed.State);
        Assert.Null(completed.WorkerAssignment);
        Assert.Empty(await after.ExecutionEvents.Where(row => row.Stage == "recovery").ToArrayAsync());
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task AssignmentWithLostAcknowledgementStopsWorkerAndRemainsHeld(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context();
        var worker = new FakeWorker();
        var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            (_, _) => Task.FromResult<IWorkerProcess>(worker));
        var status = await supervisor.EnsureStartedAsync(context.FlowId, default);
        fixture.CommitFailure.Fail = true;
        await Assert.ThrowsAsync<FlowDurabilityException>(() => supervisor.BeginFencedExecutionAsync(context.FlowId, status.Generation!, new() { Id = context.FlowId }, context, pair.Journal, default));
        fixture.CommitFailure.Fail = false;
        Assert.Equal("Held", Assert.Single(supervisor.GetStatuses()).State);
        await Assert.ThrowsAsync<WorkerCleanupException>(() => supervisor.StopAsync(context.FlowId, default));
        Assert.True(worker.HasExited);
        await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.EnsureStartedAsync(context.FlowId, default));
        var restarted = fixture.Journal();
        var retained = await restarted.Journal.RecoverAsync(default);
        Assert.Equal((context.FlowId, context.ExecutionId), Assert.Single(retained));
        using var db = fixture.Factory.CreateDbContext();
        Assert.NotNull((await db.Executions.SingleAsync()).WorkerAssignment);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await supervisor.DisposeAsync());
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task AtomicStartWithLostAcknowledgementStopsWorkerAndRetainsAssignment(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context();
        var worker = new FakeWorker();
        var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            (_, _) => Task.FromResult<IWorkerProcess>(worker));
        var status = await supervisor.EnsureStartedAsync(context.FlowId, default);
        fixture.CommitFailure.Fail = true;
        try
        {
            await Assert.ThrowsAsync<FlowDurabilityException>(() => supervisor.BeginFencedExecutionAsync(
                context.FlowId, status.Generation!, new() { Id = context.FlowId }, context, pair.Journal, default));
        }
        finally { fixture.CommitFailure.Fail = false; }
        Assert.Equal("Held", Assert.Single(supervisor.GetStatuses()).State);
        await Assert.ThrowsAsync<WorkerCleanupException>(() => supervisor.StopAsync(context.FlowId, default));
        Assert.True(worker.HasExited);
        var restarted = fixture.Journal();
        Assert.Equal((context.FlowId, context.ExecutionId), Assert.Single(await restarted.Journal.RecoverAsync(default)));
        using var db = fixture.Factory.CreateDbContext();
        Assert.NotNull((await db.Executions.SingleAsync()).WorkerAssignment);
        Assert.Single(await db.ExecutionEvents.ToArrayAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await supervisor.DisposeAsync());
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task LostReconciliationAcknowledgementDoesNotRepeatRecovery(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context();
        var worker = new FakeWorker();
        var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            (_, _) => Task.FromResult<IWorkerProcess>(worker));
        var status = await supervisor.EnsureStartedAsync(context.FlowId, default);
        var session = await supervisor.BeginFencedExecutionAsync(context.FlowId, status.Generation!, new() { Id = context.FlowId }, context, pair.Journal, default);
        fixture.CommitFailure.Fail = true;
        await Assert.ThrowsAsync<WorkerCleanupException>(() => supervisor.StopAsync(context.FlowId, default));
        fixture.CommitFailure.Fail = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.StageAsync(status.Generation!, context, "late", "Started", null, null, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.EnsureStartedAsync(context.FlowId, default));
        var restarted = fixture.Journal();
        using var db = fixture.Factory.CreateDbContext();
        var saved = await db.Executions.SingleAsync();
        Assert.Equal("Held", saved.State);
        Assert.Null(saved.WorkerAssignment);
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "recovery").ToArrayAsync());
        Assert.True(await restarted.Journal.IsBlockedAsync(context.FlowId, default));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await supervisor.DisposeAsync());
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task FailedReconciliationRollsBackAssignmentReleaseAndKeepsOtherFlowUsable(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context();
        var independent = Context("invoices", "run-2");
        var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            (_, _) => Task.FromResult<IWorkerProcess>(new FakeWorker()));
        var status = await supervisor.EnsureStartedAsync(context.FlowId, default);
        var otherStatus = await supervisor.EnsureStartedAsync(independent.FlowId, default);
        await supervisor.BeginFencedExecutionAsync(context.FlowId, status.Generation!, new() { Id = context.FlowId }, context, pair.Journal, default);
        var other = await supervisor.BeginFencedExecutionAsync(independent.FlowId, otherStatus.Generation!, new() { Id = independent.FlowId }, independent, pair.Journal, default);
        fixture.Failure.OnExecutionEventWrite = _ => Task.FromException(new IOException("Simulated recovery write failure."));
        try { await Assert.ThrowsAsync<WorkerCleanupException>(() => supervisor.StopAsync(context.FlowId, default)); }
        finally { fixture.Failure.OnExecutionEventWrite = null; }
        using (var db = fixture.Factory.CreateDbContext())
        {
            var saved = await db.Executions.SingleAsync(row => row.ExecutionId == context.ExecutionId);
            Assert.Equal("Running", saved.State);
            Assert.NotNull(saved.WorkerAssignment);
            Assert.Empty(await db.ExecutionEvents.Where(row => row.Stage == "recovery").ToArrayAsync());
        }
        Assert.Equal("Held", supervisor.GetStatuses().Single(row => row.FlowId == context.FlowId).State);
        await other.StageAsync(otherStatus.Generation!, independent, "fetch:independent", "Started", null, null, default);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await supervisor.DisposeAsync());
        using var after = fixture.Factory.CreateDbContext();
        Assert.Contains(await after.ExecutionEvents.ToArrayAsync(), row => row.Stage == "fetch:independent");
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task CancellationOrExitAfterAssignmentCommitStopsAndRecovers(string provider)
    {
        foreach (var cancel in new[] { true, false })
        {
            using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
            var pair = fixture.Journal();
            var context = Context();
            var worker = new FakeWorker();
            await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
                (_, _) => Task.FromResult<IWorkerProcess>(worker));
            var status = await supervisor.EnsureStartedAsync(context.FlowId, default);
            using var cancellation = new CancellationTokenSource();
            fixture.CommitFailure.OnCommitted = () => { if (cancel) cancellation.Cancel(); else worker.Exit(); };
            if (cancel)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => supervisor.BeginFencedExecutionAsync(context.FlowId, status.Generation!, new() { Id = context.FlowId }, context, pair.Journal, cancellation.Token));
            else
                await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.BeginFencedExecutionAsync(context.FlowId, status.Generation!, new() { Id = context.FlowId }, context, pair.Journal, default));
            fixture.CommitFailure.OnCommitted = null;
            Assert.True(worker.HasExited);
            Assert.Equal("Backoff", Assert.Single(supervisor.GetStatuses()).State);
            using var db = fixture.Factory.CreateDbContext();
            var saved = await db.Executions.SingleAsync();
            Assert.Equal("Held", saved.State);
            Assert.Null(saved.WorkerAssignment);
            Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "recovery").ToArrayAsync());
        }
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task StopWaitsForAnAdmittedFencedDatabaseWrite(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context();
        var worker = new FakeWorker();
        await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            (_, _) => Task.FromResult<IWorkerProcess>(worker));
        var status = await supervisor.EnsureStartedAsync(context.FlowId, default);
        var session = await supervisor.BeginFencedExecutionAsync(context.FlowId, status.Generation!, new() { Id = context.FlowId }, context, pair.Journal, default);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Failure.OnExecutionEventWrite = async cancellationToken =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
        };
        var write = session.StageAsync(status.Generation!, context, "fetch:source", "Started", null, null, default);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var stop = supervisor.StopAsync(context.FlowId, default);
            Assert.True(worker.HasExited);
            Assert.False(stop.IsCompleted);
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.StageAsync(status.Generation!, context, "late", "Started", null, null, default));
            fixture.Failure.OnExecutionEventWrite = null;
            release.TrySetResult();
            await write.WaitAsync(TimeSpan.FromSeconds(5));
            await stop.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            fixture.Failure.OnExecutionEventWrite = null;
            release.TrySetResult();
        }
        using var db = fixture.Factory.CreateDbContext();
        Assert.Equal("Held", (await db.Executions.SingleAsync()).State);
        Assert.Null((await db.Executions.SingleAsync()).WorkerAssignment);
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "fetch:source").ToArrayAsync());
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "recovery").ToArrayAsync());
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task FinishedExecutionWithUnknownEffectIsHeldOnStop(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context();
        await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            (_, _) => Task.FromResult<IWorkerProcess>(new FakeWorker()));
        var status = await supervisor.EnsureStartedAsync(context.FlowId, default);
        var session = await supervisor.BeginFencedExecutionAsync(context.FlowId, status.Generation!, new() { Id = context.FlowId }, context, pair.Journal, default);
        const string stage = "delivery:0:deliver:0";
        await session.PrepareDeliveryIntentAsync(status.Generation!, context, stage, new() { Deliver = new() { Module = "deliver" } }, Batch("input"), default);
        await session.DeliveryStateAsync(status.Generation!, context, stage, "Unknown", default);
        await session.FinishAsync(status.Generation!, context, "Completed", null, default);
        await supervisor.StopAsync(context.FlowId, default);
        using var db = fixture.Factory.CreateDbContext();
        Assert.Equal("Held", (await db.Executions.SingleAsync()).State);
        Assert.Equal("Unknown", (await db.Deliveries.SingleAsync()).State);
        Assert.Null((await db.Executions.SingleAsync()).WorkerAssignment);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task RealWorkerExitRecoversItsAssignmentWithoutInterruptingIndependentWorker(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context();
        var independent = Context("invoices", "run-2");
        var dotnet = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..",
            OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        var assembly = typeof(Mulse.FlowWorker.Program).Assembly.Location;
        await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            async (flow, token) => await WorkerProcess.StartAsync(flow, dotnet, assembly, TimeSpan.FromSeconds(10), token));
        var status = await supervisor.EnsureStartedAsync(context.FlowId, default);
        var otherStatus = await supervisor.EnsureStartedAsync(independent.FlowId, default);
        var session = await supervisor.BeginFencedExecutionAsync(context.FlowId, status.Generation!, new() { Id = context.FlowId }, context, pair.Journal, default);
        var other = await supervisor.BeginFencedExecutionAsync(independent.FlowId, otherStatus.Generation!, new() { Id = independent.FlowId }, independent, pair.Journal, default);
        await session.StageAsync(status.Generation!, context, "fetch:source", "Started", null, null, default);
        using var process = Process.GetProcessById(status.ProcessId!.Value);
        process.Kill(entireProcessTree: true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await process.WaitForExitAsync(timeout.Token);
        while (supervisor.GetStatuses().Single(row => row.FlowId == context.FlowId).State is "Running" or "Draining")
            await Task.Delay(20, timeout.Token);
        Assert.Equal("Backoff", supervisor.GetStatuses().Single(row => row.FlowId == context.FlowId).State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.StageAsync(status.Generation!, context, "late", "Started", null, null, default));
        await other.StageAsync(otherStatus.Generation!, independent, "fetch:independent", "Started", null, null, default);
        Assert.Equal(otherStatus.Generation, (await supervisor.EnsureStartedAsync(independent.FlowId, default)).Generation);
        using var db = fixture.Factory.CreateDbContext();
        var order = await db.Executions.SingleAsync(row => row.ExecutionId == context.ExecutionId);
        var invoice = await db.Executions.SingleAsync(row => row.ExecutionId == independent.ExecutionId);
        Assert.Equal("Held", order.State);
        Assert.Null(order.WorkerAssignment);
        Assert.Equal("Running", invoice.State);
        Assert.NotNull(invoice.WorkerAssignment);
        Assert.Contains(await db.ExecutionEvents.ToArrayAsync(), row => row.Stage == "fetch:independent");
    }

    private sealed class FakeWorker : IWorkerProcess
    {
        private int _exited;
        public bool FailDispose { get; set; }
        public int ProcessId => 1;
        public string Generation { get; } = Guid.NewGuid().ToString("N");
        public bool HasExited => Volatile.Read(ref _exited) != 0;
        public void Exit() => Interlocked.Exchange(ref _exited, 1);
        public Task PingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(TimeSpan timeout, CancellationToken cancellationToken) => Task.CompletedTask;
        public ValueTask DisposeAsync()
        {
            if (FailDispose) throw new IOException("Simulated unconfirmed exit.");
            Interlocked.Exchange(ref _exited, 1);
            return ValueTask.CompletedTask;
        }
    }
}
