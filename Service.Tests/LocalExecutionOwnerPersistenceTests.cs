using Microsoft.EntityFrameworkCore;

namespace Service.Tests;

public sealed class LocalExecutionOwnerPersistenceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalOwnerFencesRetryAndCheckpointChangesAcrossAttempts(bool encrypted)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture("Sqlite");
        var pair = fixture.Journal(encrypted: encrypted);
        var pipeline = new PipelineDefinition { Id = "orders" };
        var old = new FlowExecutionContext("orders", "run-1", DateTimeOffset.UtcNow);
        var current = new FlowExecutionContext(old.FlowId, old.ExecutionId, old.StartedAt);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await pair.Journal.BeginAsync(pipeline, old, default);
        Task<Exception?> detached;
        using (FlowJournal.EnterLocalOwnerScope(old))
        {
            await pair.Store.UpsertRetryStateAsync(new() { FlowId = "orders", ExecutionId = "run-1", StageId = "fetch:old" }, default);
            detached = Task.Run(async () =>
            {
                await release.Task;
                return await Record.ExceptionAsync(() => pair.Store.UpsertOrchestrationCheckpointAsync(
                    new() { FlowId = "orders", CorrelationKey = "stale", Bookmark = "stale" }, default));
            });
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => pair.Store.DeleteAllRetryStateForExecutionAsync("orders", "run-1", default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => pair.Store.UpsertOrchestrationCheckpointAsync(
            new() { FlowId = "orders", CorrelationKey = "unscoped" }, default));
        await pair.Journal.FinishAsync(old, "Retrying", null, default);
        await pair.Journal.BeginAsync(pipeline, current, default);
        release.SetResult();
        Assert.IsType<InvalidOperationException>(await detached);
        using (FlowJournal.EnterLocalOwnerScope(old))
            await Assert.ThrowsAsync<InvalidOperationException>(() => pair.Store.DeleteAllRetryStateForExecutionAsync("orders", "run-1", default));
        using (FlowJournal.EnterLocalOwnerScope(current))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => pair.Store.UpsertRetryStateAsync(
                new() { FlowId = "orders", ExecutionId = "another", StageId = "fetch:other" }, default));
            await Assert.ThrowsAsync<InvalidOperationException>(() => pair.Store.UpsertOrchestrationCheckpointAsync(
                new() { FlowId = "invoices", CorrelationKey = "other" }, default));
            await pair.Store.UpsertOrchestrationCheckpointAsync(
                new() { FlowId = "orders", CorrelationKey = "current", Bookmark = "saved" }, default);
            await pair.Store.DeleteAllRetryStateForExecutionAsync("orders", "run-1", default);
        }
        await pair.Journal.FinishAsync(current, "Completed", null, default);
        using (FlowJournal.EnterLocalOwnerScope(current))
            await Assert.ThrowsAsync<InvalidOperationException>(() => pair.Store.DeleteOrchestrationCheckpointAsync("orders", "current", default));
        using var db = fixture.Factory.CreateDbContext();
        Assert.Empty(await db.Retries.ToArrayAsync());
        Assert.Single(await db.Checkpoints.ToArrayAsync());
        Assert.Equal("saved", Assert.Single(pair.Store.GetState().OrchestrationCheckpoints).Bookmark);
    }
}
