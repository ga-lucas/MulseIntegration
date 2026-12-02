using Microsoft.EntityFrameworkCore;

namespace Service.Tests;

public sealed class WorkerAtomicStartTests
{
    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task WorkerStartRejectsExistingLocalExecutionWithoutChangingIt(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = new FlowExecutionContext("orders", "run-1", DateTimeOffset.UtcNow);
        var flow = new PipelineDefinition { Id = context.FlowId };
        await pair.Journal.BeginAsync(flow, context, default);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.BeginWorkerExecutionAsync(flow, context, Guid.NewGuid(), default));
        await pair.Journal.StageAsync(context, "fetch:local", "Started", null, null, default);
        using var db = fixture.Factory.CreateDbContext();
        var execution = await db.Executions.SingleAsync();
        Assert.Null(execution.WorkerAssignment);
        Assert.Null(execution.WorkerIncarnation);
        Assert.Equal("Running", execution.State);
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "fetch:local").ToArrayAsync());
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task WorkerStartAtomicallyFencesLocalBeginAndLeavesOtherFlowsAvailable(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = new FlowExecutionContext("orders", "run-1", DateTimeOffset.UtcNow);
        var flow = new PipelineDefinition { Id = context.FlowId };
        var incarnation = Guid.NewGuid();
        var assignment = await pair.Journal.BeginWorkerExecutionAsync(flow, context, incarnation, default);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.BeginAsync(flow, context, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.BeginWorkerExecutionAsync(flow, context, Guid.NewGuid(), default));
        var independent = new FlowExecutionContext("invoices", "run-2", DateTimeOffset.UtcNow);
        await pair.Journal.BeginAsync(new() { Id = independent.FlowId }, independent, default);
        await pair.Journal.StageForWorkerAsync(context, "fetch:worker", "Started", null, null, incarnation, assignment, default);
        using var db = fixture.Factory.CreateDbContext();
        var execution = await db.Executions.SingleAsync(row => row.ExecutionId == context.ExecutionId);
        Assert.Equal(incarnation, execution.WorkerIncarnation);
        Assert.Equal(assignment, execution.WorkerAssignment);
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "fetch:worker").ToArrayAsync());
        Assert.Equal("Running", (await db.Executions.SingleAsync(row => row.ExecutionId == independent.ExecutionId)).State);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task ConcurrentLocalAndWorkerStartsNeverBothSucceed(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = new FlowExecutionContext("orders", "run-1", DateTimeOffset.UtcNow);
        var flow = new PipelineDefinition { Id = context.FlowId };
        var incarnation = Guid.NewGuid();
        async Task<Exception?> StartLocal() => await Record.ExceptionAsync(() => pair.Journal.BeginAsync(flow, context, default));
        async Task<Exception?> StartWorker() => await Record.ExceptionAsync(() => pair.Journal.BeginWorkerExecutionAsync(flow, context, incarnation, default));
        var starts = await Task.WhenAll(Task.Run(StartLocal), Task.Run(StartWorker));
        Assert.Single(starts, error => error is null);
        Assert.Single(starts, error => error is FlowDurabilityException);
        using var db = fixture.Factory.CreateDbContext();
        var execution = await db.Executions.SingleAsync();
        Assert.Equal(starts[1] is null, execution.WorkerAssignment is not null);
        Assert.Equal(starts[1] is null, execution.WorkerIncarnation == incarnation);
        Assert.Single(await db.ExecutionEvents.ToArrayAsync());
    }

    public static IEnumerable<object[]> RetainedWorkCases()
    {
        foreach (var provider in WorkspacePersistenceTests.Providers())
        {
            yield return [provider[0], "retry"];
            yield return [provider[0], "claimed-message"];
        }
    }

    [Theory]
    [MemberData(nameof(RetainedWorkCases))]
    public async Task WorkerStartRejectsRetainedExecutionWork(string provider, string kind)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = new FlowExecutionContext("orders", "run-1", DateTimeOffset.UtcNow);
        var flow = new PipelineDefinition { Id = context.FlowId };
        if (kind == "retry")
            await pair.Store.UpsertRetryStateAsync(new() { FlowId = context.FlowId, ExecutionId = context.ExecutionId, StageId = "fetch:source" }, default);
        else
        {
            var batch = new IntegrationBatch([new("message", BinaryData.FromString("payload"), "text/plain", new Dictionary<string, string>())]);
            await pair.Journal.EnqueueAsync("inbox", context.FlowId, Guid.NewGuid(), batch, default);
            Assert.Single((await pair.Journal.ClaimAsync("inbox", context, default)).Payloads);
        }
        var error = await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.BeginWorkerExecutionAsync(flow, context, Guid.NewGuid(), default));
        Assert.Contains("retained retry or message", error.Message);
        using var db = fixture.Factory.CreateDbContext();
        Assert.Empty(await db.Executions.ToArrayAsync());
        Assert.Empty(await db.ExecutionEvents.ToArrayAsync());
        if (kind == "retry") Assert.Single(await db.Retries.ToArrayAsync());
        else Assert.Equal("Claimed", (await db.Messages.SingleAsync()).State);
    }

    public static IEnumerable<object[]> OtherContinuationCases()
    {
        foreach (var provider in WorkspacePersistenceTests.Providers())
        {
            yield return [provider[0], "retry"];
            yield return [provider[0], "checkpoint"];
        }
    }

    [Theory]
    [MemberData(nameof(OtherContinuationCases))]
    public async Task WorkerStartRejectsOtherContinuationForSameFlowWithoutBlockingIndependentFlow(string provider, string kind)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = new FlowExecutionContext("orders", "new-run", DateTimeOffset.UtcNow);
        if (kind == "retry")
            await pair.Store.UpsertRetryStateAsync(new() { FlowId = "ORDERS", ExecutionId = "older-run", StageId = "source-outcome" }, default);
        else
            await pair.Store.UpsertOrchestrationCheckpointAsync(new() { FlowId = "ORDERS", CorrelationKey = "waiting", Bookmark = "retain" }, default);
        var error = await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.BeginWorkerExecutionAsync(new() { Id = context.FlowId }, context, Guid.NewGuid(), default));
        Assert.Contains("retained retry or checkpoint", error.Message);
        var independent = new FlowExecutionContext("invoices", "independent", DateTimeOffset.UtcNow);
        await pair.Journal.BeginWorkerExecutionAsync(new() { Id = independent.FlowId }, independent, Guid.NewGuid(), default);
        using var db = fixture.Factory.CreateDbContext();
        Assert.Equal("invoices", (await db.Executions.SingleAsync()).FlowId);
        Assert.Single(await db.ExecutionEvents.ToArrayAsync());
        if (kind == "retry") Assert.Single(await db.Retries.ToArrayAsync());
        else Assert.Single(await db.Checkpoints.ToArrayAsync());
    }

    public static IEnumerable<object[]> AdmissionOrderCases()
    {
        foreach (var provider in WorkspacePersistenceTests.Providers())
        {
            yield return [provider[0], true];
            yield return [provider[0], false];
        }
    }

    [Theory]
    [MemberData(nameof(AdmissionOrderCases))]
    public async Task CommittedStartExcludesCompetingOwner(string provider, bool workerFirst)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = new FlowExecutionContext("orders", "run-1", DateTimeOffset.UtcNow);
        var flow = new PipelineDefinition { Id = context.FlowId };
        var incarnation = Guid.NewGuid();
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        fixture.CommitFailure.OnCommitted = () =>
        {
            committed.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("The admission commit barrier was not released.");
        };
        try
        {
            var first = Task.Run(async () =>
            {
                if (workerFirst) await pair.Journal.BeginWorkerExecutionAsync(flow, context, incarnation, default);
                else await pair.Journal.BeginAsync(flow, context, default);
            });
            await committed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var second = workerFirst
                ? pair.Journal.BeginAsync(flow, context, default)
                : pair.Journal.BeginWorkerExecutionAsync(flow, context, Guid.NewGuid(), default);
            Assert.False(second.IsCompleted);
            fixture.CommitFailure.OnCommitted = null;
            release.Set();
            await first.WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.ThrowsAsync<FlowDurabilityException>(() => second.WaitAsync(TimeSpan.FromSeconds(10)));
            using var db = fixture.Factory.CreateDbContext();
            var execution = await db.Executions.SingleAsync();
            Assert.Equal(workerFirst, execution.WorkerAssignment is not null);
            Assert.Single(await db.ExecutionEvents.ToArrayAsync());
        }
        finally
        {
            fixture.CommitFailure.OnCommitted = null;
            release.Set();
        }
    }

    [Theory]
    [MemberData(nameof(AdmissionOrderCases))]
    public async Task CommittedStartExcludesStaleIndependentInstance(string provider, bool workerFirst)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var first = fixture.Journal();
        var second = fixture.Journal();
        var context = new FlowExecutionContext("orders", "run-1", DateTimeOffset.UtcNow);
        var flow = new PipelineDefinition { Id = context.FlowId };
        var incarnation = Guid.NewGuid();
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        fixture.CommitFailure.OnCommitted = () =>
        {
            committed.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("The admission commit barrier was not released.");
        };
        try
        {
            var admitted = Task.Run(async () =>
            {
                if (workerFirst) await first.Journal.BeginWorkerExecutionAsync(flow, context, incarnation, default);
                else await first.Journal.BeginAsync(flow, context, default);
            });
            await committed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var competing = Task.Run(async () =>
            {
                if (workerFirst) await second.Journal.BeginAsync(flow, context, default);
                else await second.Journal.BeginWorkerExecutionAsync(flow, context, Guid.NewGuid(), default);
            });
            fixture.CommitFailure.OnCommitted = null;
            release.Set();
            await admitted.WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.ThrowsAsync<FlowDurabilityException>(() => competing.WaitAsync(TimeSpan.FromSeconds(10)));
            using var db = fixture.Factory.CreateDbContext();
            var execution = await db.Executions.SingleAsync();
            Assert.Equal(workerFirst, execution.WorkerAssignment is not null);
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
    public async Task LostWorkerStartAcknowledgementKeepsOwnershipAfterRestart(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = new FlowExecutionContext("orders", "run-1", DateTimeOffset.UtcNow);
        var flow = new PipelineDefinition { Id = context.FlowId };
        var incarnation = Guid.NewGuid();
        fixture.CommitFailure.Fail = true;
        try { await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.BeginWorkerExecutionAsync(flow, context, incarnation, default)); }
        finally { fixture.CommitFailure.Fail = false; }
        var restarted = fixture.Journal();
        await Assert.ThrowsAsync<FlowDurabilityException>(() => restarted.Journal.BeginAsync(flow, context, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => restarted.Journal.BeginWorkerExecutionAsync(flow, context, Guid.NewGuid(), default));
        var retained = await restarted.Journal.RecoverAsync(default);
        Assert.Equal((context.FlowId, context.ExecutionId), Assert.Single(retained));
        using var db = fixture.Factory.CreateDbContext();
        var execution = await db.Executions.SingleAsync();
        Assert.Equal(incarnation, execution.WorkerIncarnation);
        Assert.NotNull(execution.WorkerAssignment);
        Assert.Single(await db.ExecutionEvents.ToArrayAsync());
    }
}
