using Microsoft.EntityFrameworkCore;

namespace Service.Tests;

public sealed class WorkerAdmissionFencingTests
{
    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task AssignmentFencesOtherExecutionsOfSameFlowIncludingAfterFinish(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var first = new FlowExecutionContext("orders", "first", DateTimeOffset.UtcNow);
        var second = new FlowExecutionContext("ORDERS", "second", DateTimeOffset.UtcNow);
        var independent = new FlowExecutionContext("invoices", "independent", DateTimeOffset.UtcNow);
        var incarnation = Guid.NewGuid();
        var assignment = await pair.Journal.BeginWorkerExecutionAsync(new() { Id = first.FlowId }, first, incarnation, default);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.BeginAsync(new() { Id = second.FlowId }, new(second.FlowId, second.ExecutionId, second.StartedAt), default));
        await pair.Journal.BeginAsync(new() { Id = independent.FlowId }, independent, default);
        await pair.Journal.FinishForWorkerAsync(first, "Completed", null, incarnation, assignment, default);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.BeginAsync(new() { Id = second.FlowId }, new(second.FlowId, second.ExecutionId, second.StartedAt), default));
        using (var db = fixture.Factory.CreateDbContext())
        {
            Assert.Equal(2, await db.Executions.CountAsync());
            Assert.Equal(1, await db.ExecutionEvents.CountAsync(row => row.ExecutionKey == Mulse.Persistence.WorkspaceDocument.Identity(first.ExecutionId) && row.State == "Running"));
        }
        await pair.Journal.ReconcileStoppedWorkerAsync(first.FlowId, first.ExecutionId, incarnation, assignment, default);
        await pair.Journal.BeginAsync(new() { Id = second.FlowId }, second, default);
        using var after = fixture.Factory.CreateDbContext();
        Assert.Equal(3, await after.Executions.CountAsync());
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task WorkerCannotTakeOverExistingExecutionEvenAfterCompletion(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var first = new FlowExecutionContext("orders", "first", DateTimeOffset.UtcNow);
        var second = new FlowExecutionContext("ORDERS", "second", DateTimeOffset.UtcNow);
        await pair.Journal.BeginAsync(new() { Id = first.FlowId }, first, default);
        var incarnation = Guid.NewGuid();
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.BeginWorkerExecutionAsync(new() { Id = first.FlowId }, first, incarnation, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.BeginWorkerExecutionAsync(new() { Id = second.FlowId }, second, incarnation, default));
        using (var db = fixture.Factory.CreateDbContext())
            Assert.All(await db.Executions.ToArrayAsync(), execution => Assert.Null(execution.WorkerAssignment));
        await pair.Journal.FinishAsync(first, "Completed", null, default);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.BeginWorkerExecutionAsync(new() { Id = first.FlowId }, first, incarnation, default));
        var assignment = await pair.Journal.BeginWorkerExecutionAsync(new() { Id = second.FlowId }, second, incarnation, default);
        Assert.NotEqual(Guid.Empty, assignment);
        await pair.Journal.ReconcileStoppedWorkerAsync(second.FlowId, second.ExecutionId, incarnation, assignment, default);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task BeginWaitingForAssignmentCommitCannotStartAnotherExecution(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var first = new FlowExecutionContext("orders", "first", DateTimeOffset.UtcNow);
        var second = new FlowExecutionContext("orders", "second", DateTimeOffset.UtcNow);
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        fixture.CommitFailure.OnCommitted = () =>
        {
            committed.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("Assignment commit barrier was not released.");
        };
        try
        {
            var assignment = Task.Run(() => pair.Journal.BeginWorkerExecutionAsync(new() { Id = first.FlowId }, first, Guid.NewGuid(), default));
            await committed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var begin = pair.Journal.BeginAsync(new() { Id = second.FlowId }, second, default);
            Assert.False(begin.IsCompleted);
            release.Set();
            await assignment.WaitAsync(TimeSpan.FromSeconds(10));
            fixture.CommitFailure.OnCommitted = null;
            await Assert.ThrowsAsync<FlowDurabilityException>(() => begin.WaitAsync(TimeSpan.FromSeconds(10)));
            using var db = fixture.Factory.CreateDbContext();
            Assert.Single(await db.Executions.ToArrayAsync());
            Assert.NotNull((await db.Executions.SingleAsync()).WorkerAssignment);
        }
        finally
        {
            fixture.CommitFailure.OnCommitted = null;
            release.Set();
        }
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task AssignmentWaitingForOtherExecutionCommitIsRejected(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var first = new FlowExecutionContext("orders", "first", DateTimeOffset.UtcNow);
        var second = new FlowExecutionContext("orders", "second", DateTimeOffset.UtcNow);
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        fixture.CommitFailure.OnCommitted = () =>
        {
            committed.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("Begin commit barrier was not released.");
        };
        try
        {
            var begin = Task.Run(() => pair.Journal.BeginAsync(new() { Id = second.FlowId }, second, default));
            await committed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var assignment = pair.Journal.BeginWorkerExecutionAsync(new() { Id = first.FlowId }, first, Guid.NewGuid(), default);
            Assert.False(assignment.IsCompleted);
            release.Set();
            await begin.WaitAsync(TimeSpan.FromSeconds(10));
            fixture.CommitFailure.OnCommitted = null;
            await Assert.ThrowsAsync<FlowDurabilityException>(() => assignment.WaitAsync(TimeSpan.FromSeconds(10)));
            using var db = fixture.Factory.CreateDbContext();
            Assert.Single(await db.Executions.ToArrayAsync());
            Assert.All(await db.Executions.ToArrayAsync(), execution => Assert.Null(execution.WorkerAssignment));
        }
        finally
        {
            fixture.CommitFailure.OnCommitted = null;
            release.Set();
        }
    }
}
