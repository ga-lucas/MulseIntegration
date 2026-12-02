using Microsoft.EntityFrameworkCore;

namespace Service.Tests;

public sealed class RetryAdmissionAtomicTests
{
    private static FlowRetryState Retry(FlowExecutionContext context, int attempts = 1) => new()
    {
        FlowId = context.FlowId, ExecutionId = context.ExecutionId, ExecutionStartedAt = context.StartedAt,
        StageId = "fetch:source", AttemptsMade = attempts
    };

    private static FlowExecutionContext NewAttempt(FlowExecutionContext context)
        => new(context.FlowId, context.ExecutionId, context.StartedAt);

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task ChangedOrRemovedContinuationCannotBeAdmitted(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal(encrypted: true);
        var context = new FlowExecutionContext("orders", "run-1", DateTimeOffset.UtcNow);
        var pipeline = new PipelineDefinition { Id = context.FlowId };
        await pair.Journal.BeginAsync(pipeline, context, default);
        await pair.Journal.StageAsync(context, "fetch:source", "Failed", null, null, default);
        await pair.Journal.FinishAsync(context, "Retrying", null, default);
        var original = Retry(context);
        await pair.Store.UpsertRetryStateAsync(original, default);
        await pair.Store.UpsertRetryStateAsync(Retry(context, 2), default);
        var admission = (IFlowRetryAdmissionJournal)pair.Journal;
        var error = await Assert.ThrowsAsync<FlowDurabilityException>(() => admission.BeginRetryAsync(pipeline, NewAttempt(context), original, false, default));
        Assert.Contains("changed or was removed", error.Message);
        await pair.Store.DeleteRetryStateAsync(context.FlowId, context.ExecutionId, original.StageId, default);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => admission.BeginRetryAsync(pipeline, NewAttempt(context), original, false, default));
        using var db = fixture.Factory.CreateDbContext();
        Assert.Equal("Retrying", (await db.Executions.SingleAsync()).State);
        Assert.Equal(3, await db.ExecutionEvents.CountAsync());
        Assert.Empty(await db.Retries.ToArrayAsync());
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task ChangedCursorIsRejectedInAdmissionTransaction(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = new FlowExecutionContext("orders", "run-1", DateTimeOffset.UtcNow);
        var pipeline = new PipelineDefinition { Id = context.FlowId };
        var retry = Retry(context);
        await pair.Journal.BeginAsync(pipeline, context, default);
        await pair.Journal.StageAsync(context, retry.StageId, "Failed", null, null, default);
        await pair.Journal.FinishAsync(context, "Retrying", null, default);
        await pair.Store.UpsertRetryStateAsync(retry, default);
        await pair.Journal.ValidateStageResumeAsync(retry, false, default);
        var next = NewAttempt(context);
        await pair.Journal.BeginAsync(pipeline, next, default);
        await pair.Journal.StageAsync(next, "fetch:different", "Started", null, null, default);
        await pair.Journal.FinishAsync(next, "Retrying", null, default);
        var admission = (IFlowRetryAdmissionJournal)pair.Journal;
        var error = await Assert.ThrowsAsync<FlowDurabilityException>(() => admission.BeginRetryAsync(pipeline, NewAttempt(context), retry, false, default));
        Assert.Contains("different stage", error.Message);
        using var db = fixture.Factory.CreateDbContext();
        Assert.Equal("Retrying", (await db.Executions.SingleAsync()).State);
        Assert.Equal(6, await db.ExecutionEvents.CountAsync());
        Assert.Single(await db.Retries.ToArrayAsync());
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task RetryWithDifferentStartTimeCannotReuseExecution(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = new FlowExecutionContext("orders", "run-1", DateTimeOffset.UtcNow);
        var pipeline = new PipelineDefinition { Id = context.FlowId };
        await pair.Journal.BeginAsync(pipeline, context, default);
        await pair.Journal.FinishAsync(context, "Retrying", null, default);
        var wrongContext = new FlowExecutionContext(context.FlowId, context.ExecutionId, context.StartedAt.AddSeconds(1));
        var retry = Retry(wrongContext);
        await pair.Store.UpsertRetryStateAsync(retry, default);
        var error = await Assert.ThrowsAsync<FlowDurabilityException>(() => ((IFlowRetryAdmissionJournal)pair.Journal)
            .BeginRetryAsync(pipeline, wrongContext, retry, false, default));
        Assert.Contains("does not match", error.Message);
        using var db = fixture.Factory.CreateDbContext();
        Assert.Equal("Retrying", (await db.Executions.SingleAsync()).State);
        Assert.Equal(2, await db.ExecutionEvents.CountAsync());
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task ConcurrentRetryAttemptsAdmitOneOwner(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = new FlowExecutionContext("orders", "run-1", DateTimeOffset.UtcNow);
        var pipeline = new PipelineDefinition { Id = context.FlowId };
        var retry = Retry(context);
        await pair.Journal.BeginAsync(pipeline, context, default);
        await pair.Journal.StageAsync(context, retry.StageId, "Failed", null, null, default);
        await pair.Journal.FinishAsync(context, "Retrying", null, default);
        await pair.Store.UpsertRetryStateAsync(retry, default);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<Exception?> Admit()
        {
            await start.Task;
            return await Record.ExceptionAsync(() => ((IFlowRetryAdmissionJournal)pair.Journal).BeginRetryAsync(pipeline, NewAttempt(context), retry, false, default));
        }
        var first = Task.Run(Admit);
        var second = Task.Run(Admit);
        start.SetResult();
        var outcomes = await Task.WhenAll(first, second);
        Assert.Single(outcomes, error => error is null);
        Assert.IsType<FlowDurabilityException>(Assert.Single(outcomes, error => error is not null));
        using var db = fixture.Factory.CreateDbContext();
        Assert.Equal("Running", (await db.Executions.SingleAsync()).State);
        Assert.Equal(4, await db.ExecutionEvents.CountAsync());
        Assert.Single(await db.Retries.ToArrayAsync());
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task LostAdmissionAcknowledgementDoesNotAdmitASecondOwner(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = new FlowExecutionContext("orders", "run-1", DateTimeOffset.UtcNow);
        var pipeline = new PipelineDefinition { Id = context.FlowId };
        var retry = Retry(context);
        await pair.Journal.BeginAsync(pipeline, context, default);
        await pair.Journal.StageAsync(context, retry.StageId, "Failed", null, null, default);
        await pair.Journal.FinishAsync(context, "Retrying", null, default);
        await pair.Store.UpsertRetryStateAsync(retry, default);
        var unacknowledged = NewAttempt(context);
        fixture.CommitFailure.Fail = true;
        try
        {
            await Assert.ThrowsAsync<FlowDurabilityException>(() => ((IFlowRetryAdmissionJournal)pair.Journal).BeginRetryAsync(pipeline, unacknowledged, retry, false, default));
        }
        finally { fixture.CommitFailure.Fail = false; }
        var restarted = fixture.Journal();
        await Assert.ThrowsAsync<FlowDurabilityException>(() => restarted.Journal.StageAsync(unacknowledged, "fetch:late", "Started", null, null, default));
        Assert.Throws<FlowDurabilityException>(() => FlowJournal.EnterLocalOwnerScope(unacknowledged));
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.Store.DeleteRetryStateAsync(context.FlowId, context.ExecutionId, retry.StageId, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => ((IFlowRetryAdmissionJournal)restarted.Journal).BeginRetryAsync(pipeline, NewAttempt(context), retry, false, default));
        using var db = fixture.Factory.CreateDbContext();
        Assert.Equal("Running", (await db.Executions.SingleAsync()).State);
        Assert.Equal(4, await db.ExecutionEvents.CountAsync());
        Assert.Single(await db.Retries.ToArrayAsync());
        await restarted.Journal.RecoverAsync(default);
        await restarted.Journal.RecoverAsync(default);
        Assert.Equal("OwnershipUncertain", (await db.Executions.AsNoTracking().SingleAsync()).State);
        Assert.True(await restarted.Journal.IsBlockedAsync(context.FlowId, default));
        Assert.True(await restarted.Journal.IsDeliveryHeldAsync(context.ExecutionId, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => ((IFlowRetryAdmissionJournal)restarted.Journal).BeginRetryAsync(pipeline, NewAttempt(context), retry, false, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => restarted.Journal.BeginAsync(pipeline, NewAttempt(context), default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => restarted.Journal.BeginWorkerExecutionAsync(pipeline, context, Guid.NewGuid(), default));
        var next = new FlowExecutionContext(context.FlowId, "next", DateTimeOffset.UtcNow);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => restarted.Journal.BeginAsync(pipeline, next, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.Store.DeleteRetryStateAsync(context.FlowId, context.ExecutionId, retry.StageId, default));
        Assert.Equal(5, await db.ExecutionEvents.CountAsync());
        Assert.Single(await db.Retries.ToArrayAsync());
    }
}
