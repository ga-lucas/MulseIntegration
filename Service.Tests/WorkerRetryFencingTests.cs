using Microsoft.EntityFrameworkCore;

namespace Service.Tests;

public sealed class WorkerRetryFencingTests
{
    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task AssignedRetryCannotBeChangedOrRemovedThroughWorkspaceOperations(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal(encrypted: true);
        var orders = new FlowExecutionContext("orders", "assigned-run", DateTimeOffset.UtcNow);
        var independent = new FlowExecutionContext("invoices", "independent-run", DateTimeOffset.UtcNow);
        var retry = new FlowRetryState { FlowId = orders.FlowId, ExecutionId = orders.ExecutionId, StageId = "fetch:source", AttemptsMade = 1 };
        await pair.Store.UpsertFlowAsync(new() { Id = orders.FlowId }, default);
        await pair.Store.UpsertFlowAsync(new() { Id = independent.FlowId }, default);
        await pair.Store.UpsertRetryStateAsync(retry, default);
        await pair.Store.UpsertRetryStateAsync(new() { FlowId = independent.FlowId, ExecutionId = independent.ExecutionId, StageId = "fetch:source" }, default);
        await pair.Journal.BeginAsync(new() { Id = orders.FlowId }, orders, default);
        var incarnation = Guid.NewGuid();
        var assignment = await pair.Journal.SeedLegacyWorkerAssignmentAsync(orders.FlowId, orders.ExecutionId, incarnation, default);
        var restarted = fixture.Journal();
        Assert.Single(await restarted.Journal.RecoverAsync(default));

        var changed = new FlowRetryState { FlowId = orders.FlowId, ExecutionId = orders.ExecutionId, StageId = retry.StageId, AttemptsMade = 2 };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.Store.UpsertRetryStateAsync(changed, default));
        Assert.Contains("recorded worker assignment", error.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.Store.UpsertRetryStateAsync(new()
            { FlowId = orders.FlowId, ExecutionId = orders.ExecutionId, StageId = "source-outcome" }, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.Store.DeleteRetryStateAsync(orders.FlowId, orders.ExecutionId, retry.StageId, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.Store.DeleteAllRetryStateForExecutionAsync(orders.FlowId, orders.ExecutionId, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.Store.DeleteFlowAsync(orders.FlowId, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.Store.DeleteAllFlowsAsync(default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.Store.RestoreWorkspaceAsync(new(), true, default));
        Assert.Equal(1, restarted.Store.GetState().PendingRetries.Single(row => row.ExecutionId == orders.ExecutionId).AttemptsMade);
        Assert.Equal(2, restarted.Store.GetState().Pipelines.Count);
        using (var db = fixture.Factory.CreateDbContext())
        {
            Assert.Equal(assignment, (await db.Executions.AsNoTracking().SingleAsync()).WorkerAssignment);
            Assert.Equal(2, await db.Retries.CountAsync());
            Assert.Equal(2, await db.Flows.CountAsync());
        }

        await restarted.Store.DeleteAllRetryStateForExecutionAsync(independent.FlowId, independent.ExecutionId, default);
        Assert.Single(restarted.Store.GetState().PendingRetries);
        await restarted.Store.SetConfigValueAsync("independent-setting", "updated", default);
        await restarted.Journal.ReconcileStoppedWorkerAsync(orders.FlowId, orders.ExecutionId, incarnation, assignment, default);
        await restarted.Store.DeleteAllRetryStateForExecutionAsync(orders.FlowId, orders.ExecutionId, default);
        Assert.Empty(restarted.Store.GetState().PendingRetries);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task MissingFlowRetryCleanupCannotDiscardAssignedExecutionState(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = new FlowExecutionContext("orders", "missing-flow-run", DateTimeOffset.UtcNow);
        var retry = new FlowRetryState { FlowId = context.FlowId, ExecutionId = context.ExecutionId, StageId = "fetch:source" };
        await pair.Store.UpsertRetryStateAsync(retry, default);
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, default);
        var incarnation = Guid.NewGuid();
        var assignment = await pair.Journal.SeedLegacyWorkerAssignmentAsync(context.FlowId, context.ExecutionId, incarnation, default);
        var catalog = new FakeExecutableModuleCatalog();
        var runtime = new FlowRuntime(new Service.Flows.FlowDefinitionService(pair.Store, catalog), catalog,
            new FlowOrchestrationStateStore(pair.Store), new FlowRetryStateStore(pair.Store), new ConfigValueResolver(pair.Store),
            TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<FlowRuntime>.Instance, pair.Journal);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.ResumeRetryAsync(retry, default));
        Assert.Contains("recorded worker assignment", error.Message);
        Assert.Single(pair.Store.GetState().PendingRetries);
        await pair.Journal.ReconcileStoppedWorkerAsync(context.FlowId, context.ExecutionId, incarnation, assignment, default);
        Assert.Null(await runtime.ResumeRetryAsync(retry, default));
        Assert.Empty(pair.Store.GetState().PendingRetries);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task LostAssignmentAcknowledgementStillFencesRetryAfterRestart(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = new FlowExecutionContext("orders", "unacknowledged-assignment", DateTimeOffset.UtcNow);
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, default);
        using (FlowJournal.EnterLocalOwnerScope(context))
            await pair.Store.UpsertRetryStateAsync(new() { FlowId = context.FlowId, ExecutionId = context.ExecutionId, StageId = "fetch:source" }, default);
        fixture.CommitFailure.Fail = true;
        try
        {
            await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.SeedLegacyWorkerAssignmentAsync(context.FlowId, context.ExecutionId, Guid.NewGuid(), default));
        }
        finally { fixture.CommitFailure.Fail = false; }
        var restarted = fixture.Journal();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.Store.DeleteAllRetryStateForExecutionAsync(context.FlowId, context.ExecutionId, default));
        Assert.Contains("recorded worker assignment", error.Message);
        Assert.Single(restarted.Store.GetState().PendingRetries);
        using var db = fixture.Factory.CreateDbContext();
        Assert.NotNull((await db.Executions.AsNoTracking().SingleAsync()).WorkerAssignment);
        Assert.Single(await db.Retries.ToArrayAsync());
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task RetryDeletionWaitingForAssignmentCommitSeesTheCommittedFence(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = new FlowExecutionContext("orders", "run-race", DateTimeOffset.UtcNow);
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, default);
        using (FlowJournal.EnterLocalOwnerScope(context))
            await pair.Store.UpsertRetryStateAsync(new() { FlowId = context.FlowId, ExecutionId = context.ExecutionId, StageId = "fetch:source" }, default);
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        fixture.CommitFailure.OnCommitted = () =>
        {
            committed.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("Assignment commit barrier was not released.");
        };
        try
        {
            var assignment = Task.Run(() => pair.Journal.SeedLegacyWorkerAssignmentAsync(context.FlowId, context.ExecutionId, Guid.NewGuid(), default));
            await committed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var deletion = pair.Store.DeleteAllRetryStateForExecutionAsync(context.FlowId, context.ExecutionId, default);
            Assert.False(deletion.IsCompleted);
            release.Set();
            await assignment.WaitAsync(TimeSpan.FromSeconds(10));
            fixture.CommitFailure.OnCommitted = null;
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => deletion.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Contains("recorded worker assignment", error.Message);
            Assert.Single(pair.Store.GetState().PendingRetries);
            using var db = fixture.Factory.CreateDbContext();
            Assert.NotNull((await db.Executions.AsNoTracking().SingleAsync()).WorkerAssignment);
            Assert.Single(await db.Retries.ToArrayAsync());
        }
        finally
        {
            fixture.CommitFailure.OnCommitted = null;
            release.Set();
        }
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task FreshWorkerAdmissionFencesRetryForAnotherExecutionOfSameFlow(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = new FlowExecutionContext("orders", "worker-run", DateTimeOffset.UtcNow);
        var incarnation = Guid.NewGuid();
        var assignment = await pair.Journal.BeginWorkerExecutionAsync(new() { Id = context.FlowId }, context, incarnation, default);
        var competing = new FlowRetryState { FlowId = "ORDERS", ExecutionId = "older-run", StageId = "source-outcome" };
        await Assert.ThrowsAsync<InvalidOperationException>(() => pair.Store.UpsertRetryStateAsync(competing, default));
        var independent = new FlowRetryState { FlowId = "invoices", ExecutionId = "other-run", StageId = "source-outcome" };
        await pair.Store.UpsertRetryStateAsync(independent, default);
        using (var db = fixture.Factory.CreateDbContext())
        {
            Assert.Equal(Mulse.Persistence.WorkspaceDocument.Identity("invoices"), (await db.Retries.SingleAsync()).FlowKey);
            Assert.Equal(assignment, (await db.Executions.SingleAsync()).WorkerAssignment);
        }
        await pair.Journal.ReconcileStoppedWorkerAsync(context.FlowId, context.ExecutionId, incarnation, assignment, default);
        await pair.Store.UpsertRetryStateAsync(competing, default);
        Assert.Equal(2, pair.Store.GetState().PendingRetries.Count);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task RetryForAnotherExecutionWaitingOnWorkerAdmissionIsRejected(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = new FlowExecutionContext("orders", "worker-run", DateTimeOffset.UtcNow);
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        fixture.CommitFailure.OnCommitted = () =>
        {
            committed.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("Worker admission commit barrier was not released.");
        };
        try
        {
            var worker = Task.Run(() => pair.Journal.BeginWorkerExecutionAsync(new() { Id = context.FlowId }, context, Guid.NewGuid(), default));
            await committed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var retry = pair.Store.UpsertRetryStateAsync(new() { FlowId = "ORDERS", ExecutionId = "older-run", StageId = "source-outcome" }, default);
            Assert.False(retry.IsCompleted);
            fixture.CommitFailure.OnCommitted = null;
            release.Set();
            await worker.WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.ThrowsAsync<InvalidOperationException>(() => retry.WaitAsync(TimeSpan.FromSeconds(10)));
            using var db = fixture.Factory.CreateDbContext();
            Assert.Empty(await db.Retries.ToArrayAsync());
            Assert.NotNull((await db.Executions.SingleAsync()).WorkerAssignment);
        }
        finally
        {
            fixture.CommitFailure.OnCommitted = null;
            release.Set();
        }
    }
}
