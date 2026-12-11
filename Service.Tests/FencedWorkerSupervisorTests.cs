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
    public async Task FreshExecutionLostCommitAcknowledgementHoldsWorkerAndPersistedFence(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context();
        var worker = new FakeWorker();
        var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            (_, _) => Task.FromResult<IWorkerProcess>(worker));
        var status = await supervisor.EnsureStartedAsync(context.FlowId, TestContext.Current.CancellationToken);
        fixture.CommitFailure.Fail = true;
        try
        {
            await Assert.ThrowsAsync<FlowDurabilityException>(() => supervisor.BeginFencedExecutionAsync(context.FlowId, status.Generation!,
                new() { Id = context.FlowId }, context, pair.Journal, TestContext.Current.CancellationToken));
        }
        finally { fixture.CommitFailure.Fail = false; }
        Assert.Equal("Held", Assert.Single(supervisor.GetStatuses()).State);
        await Assert.ThrowsAsync<WorkerCleanupException>(() => supervisor.StopAsync(context.FlowId, TestContext.Current.CancellationToken));
        Assert.True(worker.HasExited);
        await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.EnsureStartedAsync(context.FlowId, TestContext.Current.CancellationToken));
        using var db = fixture.Factory.CreateDbContext();
        var execution = Assert.Single(await db.Executions.ToArrayAsync(TestContext.Current.CancellationToken));
        Assert.Equal("Running", execution.State);
        Assert.NotNull(execution.WorkerIncarnation);
        Assert.NotNull(execution.WorkerAssignment);
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "execution").ToArrayAsync(TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<WorkerCleanupException>(async () => await supervisor.DisposeAsync());
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task FreshExecutionCancellationOrExitAfterCommitIsRecovered(string provider)
    {
        foreach (var cancel in new[] { true, false })
        {
            using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
            var pair = fixture.Journal();
            var context = Context();
            var worker = new FakeWorker();
            await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
                (_, _) => Task.FromResult<IWorkerProcess>(worker));
            var status = await supervisor.EnsureStartedAsync(context.FlowId, TestContext.Current.CancellationToken);
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            fixture.CommitFailure.OnCommitted = () => { if (cancel) cancellation.Cancel(); else worker.Exit(); };
            try
            {
                if (cancel)
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => supervisor.BeginFencedExecutionAsync(context.FlowId, status.Generation!, new() { Id = context.FlowId }, context, pair.Journal, cancellation.Token));
                else
                    await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.BeginFencedExecutionAsync(context.FlowId, status.Generation!, new() { Id = context.FlowId }, context, pair.Journal, cancellation.Token));
            }
            finally { fixture.CommitFailure.OnCommitted = null; }
            Assert.True(worker.HasExited);
            Assert.Equal("Backoff", Assert.Single(supervisor.GetStatuses()).State);
            using var db = fixture.Factory.CreateDbContext();
            var execution = Assert.Single(await db.Executions.ToArrayAsync(TestContext.Current.CancellationToken));
            Assert.Equal("Held", execution.State);
            Assert.Null(execution.WorkerAssignment);
            Assert.Null(execution.WorkerIncarnation);
            Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "recovery").ToArrayAsync(TestContext.Current.CancellationToken));
        }
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task StopDrainsAndReconcilesOnlyTheAssignedExecution(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context();
        var independent = Context("invoices", "run-2");
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, TestContext.Current.CancellationToken);
        await pair.Journal.BeginAsync(new() { Id = independent.FlowId }, independent, TestContext.Current.CancellationToken);
        var workers = new Dictionary<string, FakeWorker>();
        await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            (flow, _) => Task.FromResult<IWorkerProcess>(workers[flow] = new FakeWorker()));
        var status = await supervisor.EnsureStartedAsync(context.FlowId, TestContext.Current.CancellationToken);
        var otherStatus = await supervisor.EnsureStartedAsync(independent.FlowId, TestContext.Current.CancellationToken);
        var session = await supervisor.AssignFencedJournalAsync(context.FlowId, status.Generation!, context.ExecutionId, pair.Journal, TestContext.Current.CancellationToken);
        var other = await supervisor.AssignFencedJournalAsync(independent.FlowId, otherStatus.Generation!, independent.ExecutionId, pair.Journal, TestContext.Current.CancellationToken);
        Assert.Equal("Running", (await supervisor.EnsureStartedAsync(context.FlowId, TestContext.Current.CancellationToken)).State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.ReleaseJournalAsync(context.FlowId, status.Generation!, session, TestContext.Current.CancellationToken));
        await pair.Journal.EnqueueConfirmedAsync("flow-link:orders", Guid.NewGuid(), Batch("input"), TestContext.Current.CancellationToken);
        await session.ClaimAsync(status.Generation!, "flow-link:orders", context, TestContext.Current.CancellationToken);
        await session.PrepareDeliveryIntentAsync(status.Generation!, context, "delivery:0:deliver:0", new() { Deliver = new() { Module = "deliver" } }, Batch("input"), TestContext.Current.CancellationToken);
        await session.DeliveryStateAsync(status.Generation!, context, "delivery:0:deliver:0", "InFlight", TestContext.Current.CancellationToken);
        await supervisor.StopAsync(context.FlowId, TestContext.Current.CancellationToken);
        Assert.True(workers[context.FlowId].HasExited);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.StageAsync(status.Generation!, context, "late", "Started", null, null, TestContext.Current.CancellationToken));
        await other.StageAsync(otherStatus.Generation!, independent, "fetch:independent", "Started", null, null, TestContext.Current.CancellationToken);
        using var db = fixture.Factory.CreateDbContext();
        var order = await db.Executions.SingleAsync(row => row.ExecutionId == context.ExecutionId, cancellationToken: TestContext.Current.CancellationToken);
        var invoice = await db.Executions.SingleAsync(row => row.ExecutionId == independent.ExecutionId, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("Held", order.State);
        Assert.Null(order.WorkerAssignment);
        Assert.Null(order.WorkerIncarnation);
        Assert.Equal("Running", invoice.State);
        Assert.NotNull(invoice.WorkerAssignment);
        Assert.Equal("Unknown", (await db.Deliveries.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
        Assert.Equal("Held", (await db.Messages.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "recovery").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal("Stopped", supervisor.GetStatuses().Single(row => row.FlowId == context.FlowId).State);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task CompletedExecutionIsReleasedOnlyAfterConfirmedStop(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context();
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, TestContext.Current.CancellationToken);
        var worker = new FakeWorker { FailDispose = true };
        await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            (_, _) => Task.FromResult<IWorkerProcess>(worker));
        var status = await supervisor.EnsureStartedAsync(context.FlowId, TestContext.Current.CancellationToken);
        var session = await supervisor.AssignFencedJournalAsync(context.FlowId, status.Generation!, context.ExecutionId, pair.Journal, TestContext.Current.CancellationToken);
        await session.FinishAsync(status.Generation!, context, "Completed", null, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<WorkerCleanupException>(() => supervisor.StopAsync(context.FlowId, TestContext.Current.CancellationToken));
        using (var db = fixture.Factory.CreateDbContext())
        {
            var saved = await db.Executions.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal("Completed", saved.State);
            Assert.NotNull(saved.WorkerAssignment);
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.EnsureStartedAsync(context.FlowId, TestContext.Current.CancellationToken));
        worker.FailDispose = false;
        await supervisor.StopAsync(context.FlowId, TestContext.Current.CancellationToken);
        using var after = fixture.Factory.CreateDbContext();
        var completed = await after.Executions.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("Completed", completed.State);
        Assert.Null(completed.WorkerAssignment);
        Assert.Empty(await after.ExecutionEvents.Where(row => row.Stage == "recovery").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task AssignmentWithLostAcknowledgementStopsWorkerAndRemainsHeld(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context();
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, TestContext.Current.CancellationToken);
        var worker = new FakeWorker();
        var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            (_, _) => Task.FromResult<IWorkerProcess>(worker));
        var status = await supervisor.EnsureStartedAsync(context.FlowId, TestContext.Current.CancellationToken);
        fixture.CommitFailure.Fail = true;
        await Assert.ThrowsAsync<FlowDurabilityException>(() => supervisor.AssignFencedJournalAsync(context.FlowId, status.Generation!, context.ExecutionId, pair.Journal, TestContext.Current.CancellationToken));
        fixture.CommitFailure.Fail = false;
        Assert.Equal("Held", Assert.Single(supervisor.GetStatuses()).State);
        await Assert.ThrowsAsync<WorkerCleanupException>(() => supervisor.StopAsync(context.FlowId, TestContext.Current.CancellationToken));
        Assert.True(worker.HasExited);
        await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.EnsureStartedAsync(context.FlowId, TestContext.Current.CancellationToken));
        var restarted = fixture.Journal();
        var retained = await restarted.Journal.RecoverAsync(TestContext.Current.CancellationToken);
        Assert.Equal((context.FlowId, context.ExecutionId), Assert.Single(retained));
        using var db = fixture.Factory.CreateDbContext();
        Assert.NotNull((await db.Executions.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).WorkerAssignment);
        await Assert.ThrowsAsync<WorkerCleanupException>(async () => await supervisor.DisposeAsync());
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task LostReconciliationAcknowledgementDoesNotRepeatRecovery(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context();
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, TestContext.Current.CancellationToken);
        var worker = new FakeWorker();
        var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            (_, _) => Task.FromResult<IWorkerProcess>(worker));
        var status = await supervisor.EnsureStartedAsync(context.FlowId, TestContext.Current.CancellationToken);
        var session = await supervisor.AssignFencedJournalAsync(context.FlowId, status.Generation!, context.ExecutionId, pair.Journal, TestContext.Current.CancellationToken);
        fixture.CommitFailure.Fail = true;
        await Assert.ThrowsAsync<WorkerCleanupException>(() => supervisor.StopAsync(context.FlowId, TestContext.Current.CancellationToken));
        fixture.CommitFailure.Fail = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.StageAsync(status.Generation!, context, "late", "Started", null, null, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.EnsureStartedAsync(context.FlowId, TestContext.Current.CancellationToken));
        var restarted = fixture.Journal();
        using var db = fixture.Factory.CreateDbContext();
        var saved = await db.Executions.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("Held", saved.State);
        Assert.Null(saved.WorkerAssignment);
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "recovery").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.True(await restarted.Journal.IsBlockedAsync(context.FlowId, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<WorkerCleanupException>(() => supervisor.ReconcileHeldWorkerAsync(context.FlowId, TestContext.Current.CancellationToken));
        Assert.Equal("Held", Assert.Single(supervisor.GetStatuses()).State);
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "recovery").ToArrayAsync(TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<WorkerCleanupException>(async () => await supervisor.DisposeAsync());
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task FailedReconciliationRollsBackAssignmentReleaseAndKeepsOtherFlowUsable(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context();
        var independent = Context("invoices", "run-2");
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, TestContext.Current.CancellationToken);
        await pair.Journal.BeginAsync(new() { Id = independent.FlowId }, independent, TestContext.Current.CancellationToken);
        var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            (_, _) => Task.FromResult<IWorkerProcess>(new FakeWorker()));
        var status = await supervisor.EnsureStartedAsync(context.FlowId, TestContext.Current.CancellationToken);
        var otherStatus = await supervisor.EnsureStartedAsync(independent.FlowId, TestContext.Current.CancellationToken);
        await supervisor.AssignFencedJournalAsync(context.FlowId, status.Generation!, context.ExecutionId, pair.Journal, TestContext.Current.CancellationToken);
        var other = await supervisor.AssignFencedJournalAsync(independent.FlowId, otherStatus.Generation!, independent.ExecutionId, pair.Journal, TestContext.Current.CancellationToken);
        fixture.Failure.OnExecutionEventWrite = _ => Task.FromException(new IOException("Simulated recovery write failure."));
        try { await Assert.ThrowsAsync<WorkerCleanupException>(() => supervisor.StopAsync(context.FlowId, TestContext.Current.CancellationToken)); }
        finally { fixture.Failure.OnExecutionEventWrite = null; }
        using (var db = fixture.Factory.CreateDbContext())
        {
            var saved = await db.Executions.SingleAsync(row => row.ExecutionId == context.ExecutionId, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal("Running", saved.State);
            Assert.NotNull(saved.WorkerAssignment);
            Assert.Empty(await db.ExecutionEvents.Where(row => row.Stage == "recovery").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        }
        Assert.Equal("Held", supervisor.GetStatuses().Single(row => row.FlowId == context.FlowId).State);
        Assert.Equal(2, supervisor.GetDiagnostics().AllocatedWorkers);
        await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.EnsureStartedAsync(context.FlowId, TestContext.Current.CancellationToken));
        await other.StageAsync(otherStatus.Generation!, independent, "fetch:independent", "Started", null, null, TestContext.Current.CancellationToken);
        var recovered = await supervisor.ReconcileHeldWorkerAsync(context.FlowId, TestContext.Current.CancellationToken);
        Assert.Equal("Stopped", recovered.State);
        Assert.Equal(1, supervisor.GetDiagnostics().AllocatedWorkers);
        using (var after = fixture.Factory.CreateDbContext())
        {
            var saved = await after.Executions.SingleAsync(row => row.ExecutionId == context.ExecutionId, TestContext.Current.CancellationToken);
            Assert.Equal("Held", saved.State);
            Assert.Null(saved.WorkerAssignment);
            Assert.Single(await after.ExecutionEvents.Where(row => row.Stage == "recovery" && row.ExecutionKey == saved.Key).ToArrayAsync(TestContext.Current.CancellationToken));
            Assert.Contains(await after.ExecutionEvents.ToArrayAsync(TestContext.Current.CancellationToken), row => row.Stage == "fetch:independent");
        }
        await supervisor.DisposeAsync();
    }

    [Fact]
    public async Task RealWorkerExitWithFailedReconciliationCanBeRetriedWithoutAffectingAnotherFlow()
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture("Sqlite");
        var pair = fixture.Journal();
        var context = Context();
        var independent = Context("invoices", "run-2");
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, TestContext.Current.CancellationToken);
        await pair.Journal.BeginAsync(new() { Id = independent.FlowId }, independent, TestContext.Current.CancellationToken);
        var dotnet = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..",
            OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            async (flow, token) => await WorkerProcess.StartAsync(flow, dotnet, typeof(Mulse.FlowWorker.Program).Assembly.Location, TimeSpan.FromSeconds(10), token));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var status = await supervisor.EnsureStartedAsync(context.FlowId, timeout.Token);
        var otherStatus = await supervisor.EnsureStartedAsync(independent.FlowId, timeout.Token);
        var session = await supervisor.AssignFencedJournalAsync(context.FlowId, status.Generation!, context.ExecutionId, pair.Journal, timeout.Token);
        var other = await supervisor.AssignFencedJournalAsync(independent.FlowId, otherStatus.Generation!, independent.ExecutionId, pair.Journal, timeout.Token);
        fixture.Failure.OnExecutionEventWrite = _ => Task.FromException(new IOException("Simulated recovery write failure."));
        try
        {
            using var process = Process.GetProcessById(status.ProcessId!.Value);
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(timeout.Token);
            while (supervisor.GetStatuses().Single(row => row.FlowId == context.FlowId).State != "Held")
                await Task.Delay(20, timeout.Token);
        }
        finally { fixture.Failure.OnExecutionEventWrite = null; }
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.StageAsync(status.Generation!, context, "late", "Started", null, null, timeout.Token));
        await other.StageAsync(otherStatus.Generation!, independent, "fetch:independent", "Started", null, null, timeout.Token);
        Assert.Equal("Stopped", (await supervisor.ReconcileHeldWorkerAsync(context.FlowId, timeout.Token)).State);
        using var db = fixture.Factory.CreateDbContext();
        var order = await db.Executions.SingleAsync(row => row.ExecutionId == context.ExecutionId, timeout.Token);
        var invoice = await db.Executions.SingleAsync(row => row.ExecutionId == independent.ExecutionId, timeout.Token);
        Assert.Equal("Held", order.State);
        Assert.Null(order.WorkerAssignment);
        Assert.Equal("Running", invoice.State);
        Assert.NotNull(invoice.WorkerAssignment);
        Assert.Single(await db.ExecutionEvents.Where(row => row.ExecutionKey == order.Key && row.Stage == "recovery").ToArrayAsync(timeout.Token));
        Assert.Single(await db.ExecutionEvents.Where(row => row.ExecutionKey == invoice.Key && row.Stage == "fetch:independent").ToArrayAsync(timeout.Token));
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
            await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, TestContext.Current.CancellationToken);
            var worker = new FakeWorker();
            await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
                (_, _) => Task.FromResult<IWorkerProcess>(worker));
            var status = await supervisor.EnsureStartedAsync(context.FlowId, TestContext.Current.CancellationToken);
            using var cancellation = new CancellationTokenSource();
            fixture.CommitFailure.OnCommitted = () => { if (cancel) cancellation.Cancel(); else worker.Exit(); };
            if (cancel)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => supervisor.AssignFencedJournalAsync(context.FlowId, status.Generation!, context.ExecutionId, pair.Journal, cancellation.Token));
            else
                await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.AssignFencedJournalAsync(context.FlowId, status.Generation!, context.ExecutionId, pair.Journal, TestContext.Current.CancellationToken));
            fixture.CommitFailure.OnCommitted = null;
            Assert.True(worker.HasExited);
            Assert.Equal("Backoff", Assert.Single(supervisor.GetStatuses()).State);
            using var db = fixture.Factory.CreateDbContext();
            var saved = await db.Executions.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal("Held", saved.State);
            Assert.Null(saved.WorkerAssignment);
            Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "recovery").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        }
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task StopWaitsForAnAdmittedFencedDatabaseWrite(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context();
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, TestContext.Current.CancellationToken);
        var worker = new FakeWorker();
        await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            (_, _) => Task.FromResult<IWorkerProcess>(worker));
        var status = await supervisor.EnsureStartedAsync(context.FlowId, TestContext.Current.CancellationToken);
        var session = await supervisor.AssignFencedJournalAsync(context.FlowId, status.Generation!, context.ExecutionId, pair.Journal, TestContext.Current.CancellationToken);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Failure.OnExecutionEventWrite = async cancellationToken =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
        };
        var write = session.StageAsync(status.Generation!, context, "fetch:source", "Started", null, null, TestContext.Current.CancellationToken);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var stop = supervisor.StopAsync(context.FlowId, TestContext.Current.CancellationToken);
            Assert.True(worker.HasExited);
            Assert.False(stop.IsCompleted);
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.StageAsync(status.Generation!, context, "late", "Started", null, null, TestContext.Current.CancellationToken));
            fixture.Failure.OnExecutionEventWrite = null;
            release.TrySetResult();
            await write.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await stop.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
        finally
        {
            fixture.Failure.OnExecutionEventWrite = null;
            release.TrySetResult();
        }
        using var db = fixture.Factory.CreateDbContext();
        Assert.Equal("Held", (await db.Executions.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
        Assert.Null((await db.Executions.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).WorkerAssignment);
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "fetch:source").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "recovery").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task FinishedExecutionWithUnknownEffectIsHeldOnStop(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context();
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, TestContext.Current.CancellationToken);
        await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            (_, _) => Task.FromResult<IWorkerProcess>(new FakeWorker()));
        var status = await supervisor.EnsureStartedAsync(context.FlowId, TestContext.Current.CancellationToken);
        var session = await supervisor.AssignFencedJournalAsync(context.FlowId, status.Generation!, context.ExecutionId, pair.Journal, TestContext.Current.CancellationToken);
        const string stage = "delivery:0:deliver:0";
        await session.PrepareDeliveryIntentAsync(status.Generation!, context, stage, new() { Deliver = new() { Module = "deliver" } }, Batch("input"), TestContext.Current.CancellationToken);
        await session.DeliveryStateAsync(status.Generation!, context, stage, "InFlight", TestContext.Current.CancellationToken);
        await session.DeliveryStateAsync(status.Generation!, context, stage, "Unknown", TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => session.FinishAsync(status.Generation!, context, "Completed", null, TestContext.Current.CancellationToken));
        await session.FinishAsync(status.Generation!, context, "Failed", null, TestContext.Current.CancellationToken);
        await supervisor.StopAsync(context.FlowId, TestContext.Current.CancellationToken);
        using var db = fixture.Factory.CreateDbContext();
        Assert.Equal("Held", (await db.Executions.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
        Assert.Equal("Unknown", (await db.Deliveries.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
        Assert.Null((await db.Executions.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).WorkerAssignment);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task RealWorkerExitRecoversItsAssignmentWithoutInterruptingIndependentWorker(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context();
        var independent = Context("invoices", "run-2");
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, TestContext.Current.CancellationToken);
        await pair.Journal.BeginAsync(new() { Id = independent.FlowId }, independent, TestContext.Current.CancellationToken);
        var dotnet = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..",
            OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        var assembly = typeof(Mulse.FlowWorker.Program).Assembly.Location;
        await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            async (flow, token) => await WorkerProcess.StartAsync(flow, dotnet, assembly, TimeSpan.FromSeconds(10), token));
        var status = await supervisor.EnsureStartedAsync(context.FlowId, TestContext.Current.CancellationToken);
        var otherStatus = await supervisor.EnsureStartedAsync(independent.FlowId, TestContext.Current.CancellationToken);
        var session = await supervisor.AssignFencedJournalAsync(context.FlowId, status.Generation!, context.ExecutionId, pair.Journal, TestContext.Current.CancellationToken);
        var other = await supervisor.AssignFencedJournalAsync(independent.FlowId, otherStatus.Generation!, independent.ExecutionId, pair.Journal, TestContext.Current.CancellationToken);
        await session.StageAsync(status.Generation!, context, "fetch:source", "Started", null, null, TestContext.Current.CancellationToken);
        using var process = Process.GetProcessById(status.ProcessId!.Value);
        process.Kill(entireProcessTree: true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await process.WaitForExitAsync(timeout.Token);
        while (supervisor.GetStatuses().Single(row => row.FlowId == context.FlowId).State is "Running" or "Draining")
            await Task.Delay(20, timeout.Token);
        Assert.Equal("Backoff", supervisor.GetStatuses().Single(row => row.FlowId == context.FlowId).State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.StageAsync(status.Generation!, context, "late", "Started", null, null, TestContext.Current.CancellationToken));
        await other.StageAsync(otherStatus.Generation!, independent, "fetch:independent", "Started", null, null, TestContext.Current.CancellationToken);
        Assert.Equal(otherStatus.Generation, (await supervisor.EnsureStartedAsync(independent.FlowId, TestContext.Current.CancellationToken)).Generation);
        using var db = fixture.Factory.CreateDbContext();
        var order = await db.Executions.SingleAsync(row => row.ExecutionId == context.ExecutionId, cancellationToken: TestContext.Current.CancellationToken);
        var invoice = await db.Executions.SingleAsync(row => row.ExecutionId == independent.ExecutionId, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("Held", order.State);
        Assert.Null(order.WorkerAssignment);
        Assert.Equal("Running", invoice.State);
        Assert.NotNull(invoice.WorkerAssignment);
        Assert.Contains(await db.ExecutionEvents.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken), row => row.Stage == "fetch:independent");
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
