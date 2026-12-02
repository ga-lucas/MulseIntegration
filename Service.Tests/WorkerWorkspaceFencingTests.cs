using Microsoft.EntityFrameworkCore;

namespace Service.Tests;

public sealed class WorkerWorkspaceFencingTests
{
    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task AssignedFlowAndCheckpointsArePreservedWithoutBlockingIndependentChanges(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal(encrypted: true);
        var flow = new PipelineDefinition { Id = "orders" };
        var checkpoint = new FlowOrchestrationCheckpoint { FlowId = flow.Id, CorrelationKey = "a", Bookmark = "original" };
        await pair.Store.UpsertFlowAsync(flow, default);
        await pair.Store.UpsertFlowAsync(new() { Id = "invoices" }, default);
        await pair.Store.UpsertOrchestrationCheckpointAsync(checkpoint, default);
        await pair.Store.UpsertOrchestrationCheckpointAsync(new() { FlowId = "invoices", CorrelationKey = "b" }, default);
        var context = new FlowExecutionContext(flow.Id, "run", DateTimeOffset.UtcNow);
        await pair.Journal.BeginAsync(flow, context, default);
        var incarnation = Guid.NewGuid();
        var assignment = await pair.Journal.SeedLegacyWorkerAssignmentAsync(flow.Id, context.ExecutionId, incarnation, default);
        var restarted = fixture.Journal();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.Store.UpsertOrchestrationCheckpointAsync(
            new() { FlowId = "ORDERS", CorrelationKey = "a", Bookmark = "changed" }, default));
        Assert.Contains("recorded worker assignment", error.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.Store.UpsertOrchestrationCheckpointAsync(
            new() { FlowId = flow.Id, CorrelationKey = "new" }, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.Store.DeleteOrchestrationCheckpointAsync(flow.Id, "a", default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.Store.DeleteFlowAsync(flow.Id, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.Store.DeleteAllFlowsAsync(default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.Store.RestoreWorkspaceAsync(new(), true, default));
        await restarted.Store.UpsertOrchestrationCheckpointAsync(checkpoint, default);
        await restarted.Store.DeleteOrchestrationCheckpointAsync("invoices", "b", default);
        await restarted.Store.DeleteFlowAsync("invoices", default);
        await restarted.Store.SetConfigValueAsync("unrelated", "value", default);
        Assert.False((await restarted.Store.SetEncryptionAsync(false, default)).Enabled);
        Assert.True((await restarted.Store.SetEncryptionAsync(true, default)).Enabled);
        Assert.Equal("original", Assert.Single(restarted.Store.GetState().OrchestrationCheckpoints).Bookmark);
        Assert.Equal("orders", Assert.Single(restarted.Store.GetState().Pipelines).Id);
        using (var db = fixture.Factory.CreateDbContext())
        {
            Assert.Equal(assignment, (await db.Executions.AsNoTracking().SingleAsync()).WorkerAssignment);
            Assert.Equal(1, await db.Flows.CountAsync());
            Assert.Equal(1, await db.Checkpoints.CountAsync());
        }
        await restarted.Journal.ReconcileStoppedWorkerAsync(flow.Id, context.ExecutionId, incarnation, assignment, default);
        await restarted.Store.DeleteOrchestrationCheckpointAsync(flow.Id, "a", default);
        await restarted.Store.DeleteFlowAsync(flow.Id, default);
        Assert.Empty(restarted.Store.GetState().Pipelines);
        Assert.Empty(restarted.Store.GetState().OrchestrationCheckpoints);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task FlowDeletionIsFencedEvenWithoutRetriesOrCheckpointsAndAfterWorkerFinish(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = new FlowExecutionContext("orders", "run", DateTimeOffset.UtcNow);
        await pair.Store.UpsertFlowAsync(new() { Id = context.FlowId }, default);
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, default);
        var incarnation = Guid.NewGuid();
        var assignment = await pair.Journal.SeedLegacyWorkerAssignmentAsync(context.FlowId, context.ExecutionId, incarnation, default);
        await pair.Journal.FinishForWorkerAsync(context, "Completed", null, incarnation, assignment, default);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => pair.Store.DeleteFlowAsync(context.FlowId, default));
        Assert.Contains("recorded worker assignment", error.Message);
        Assert.Single(pair.Store.GetState().Pipelines);
        Assert.Empty(pair.Store.GetState().PendingRetries);
        Assert.Empty(pair.Store.GetState().OrchestrationCheckpoints);
        await pair.Journal.ReconcileStoppedWorkerAsync(context.FlowId, context.ExecutionId, incarnation, assignment, default);
        await pair.Store.DeleteFlowAsync(context.FlowId, default);
        Assert.Empty(pair.Store.GetState().Pipelines);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task AssignmentCommittedBeforeCheckpointChangeFencesTheChange(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = new FlowExecutionContext("orders", "run-race", DateTimeOffset.UtcNow);
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, default);
        using (FlowJournal.EnterLocalOwnerScope(context))
            await pair.Store.UpsertOrchestrationCheckpointAsync(new() { FlowId = context.FlowId, CorrelationKey = "a", Bookmark = "original" }, default);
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
            var deletion = pair.Store.DeleteOrchestrationCheckpointAsync(context.FlowId, "a", default);
            Assert.False(deletion.IsCompleted);
            release.Set();
            await assignment.WaitAsync(TimeSpan.FromSeconds(10));
            fixture.CommitFailure.OnCommitted = null;
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => deletion.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Contains("recorded worker assignment", error.Message);
            Assert.Equal("original", Assert.Single(pair.Store.GetState().OrchestrationCheckpoints).Bookmark);
            using var db = fixture.Factory.CreateDbContext();
            Assert.NotNull((await db.Executions.AsNoTracking().SingleAsync()).WorkerAssignment);
            Assert.Single(await db.Checkpoints.ToArrayAsync());
        }
        finally
        {
            fixture.CommitFailure.OnCommitted = null;
            release.Set();
        }
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task StaleWorkspaceInstanceCannotRemoveCheckpointAfterAssignment(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = new FlowExecutionContext("orders", "run", DateTimeOffset.UtcNow);
        await pair.Store.UpsertFlowAsync(new() { Id = context.FlowId }, default);
        await pair.Store.UpsertOrchestrationCheckpointAsync(new() { FlowId = context.FlowId, CorrelationKey = "a" }, default);
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, default);
        var stale = fixture.Journal();
        await pair.Journal.SeedLegacyWorkerAssignmentAsync(context.FlowId, context.ExecutionId, Guid.NewGuid(), default);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => stale.Store.DeleteOrchestrationCheckpointAsync(context.FlowId, "a", default));
        var reloaded = fixture.Journal();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => reloaded.Store.DeleteOrchestrationCheckpointAsync(context.FlowId, "a", default));
        Assert.Contains("recorded worker assignment", error.Message);
        Assert.Single(reloaded.Store.GetState().OrchestrationCheckpoints);
        using var db = fixture.Factory.CreateDbContext();
        Assert.NotNull((await db.Executions.AsNoTracking().SingleAsync()).WorkerAssignment);
        Assert.Single(await db.Checkpoints.ToArrayAsync());
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task LostAssignmentAcknowledgementPreservesFlowAndCheckpointsAfterRestart(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = new FlowExecutionContext("orders", "run", DateTimeOffset.UtcNow);
        await pair.Store.UpsertFlowAsync(new() { Id = context.FlowId }, default);
        await pair.Store.UpsertOrchestrationCheckpointAsync(new() { FlowId = context.FlowId, CorrelationKey = "a" }, default);
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, default);
        fixture.CommitFailure.Fail = true;
        try
        {
            await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.SeedLegacyWorkerAssignmentAsync(context.FlowId, context.ExecutionId, Guid.NewGuid(), default));
        }
        finally { fixture.CommitFailure.Fail = false; }
        var restarted = fixture.Journal();
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.Store.DeleteOrchestrationCheckpointAsync(context.FlowId, "a", default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.Store.DeleteFlowAsync(context.FlowId, default));
        Assert.Single(restarted.Store.GetState().Pipelines);
        Assert.Single(restarted.Store.GetState().OrchestrationCheckpoints);
        using var db = fixture.Factory.CreateDbContext();
        Assert.NotNull((await db.Executions.AsNoTracking().SingleAsync()).WorkerAssignment);
        Assert.Single(await db.Checkpoints.ToArrayAsync());
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task CheckpointCreationWaitingOnFreshWorkerAdmissionIsRejected(string provider)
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
            var checkpoint = pair.Store.UpsertOrchestrationCheckpointAsync(new() { FlowId = "ORDERS", CorrelationKey = "waiting" }, default);
            Assert.False(checkpoint.IsCompleted);
            fixture.CommitFailure.OnCommitted = null;
            release.Set();
            await worker.WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.ThrowsAsync<InvalidOperationException>(() => checkpoint.WaitAsync(TimeSpan.FromSeconds(10)));
            using var db = fixture.Factory.CreateDbContext();
            Assert.Empty(await db.Checkpoints.ToArrayAsync());
            Assert.NotNull((await db.Executions.SingleAsync()).WorkerAssignment);
        }
        finally
        {
            fixture.CommitFailure.OnCommitted = null;
            release.Set();
        }
    }
}
