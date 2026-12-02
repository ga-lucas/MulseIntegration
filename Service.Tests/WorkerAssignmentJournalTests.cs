using Microsoft.EntityFrameworkCore;

namespace Service.Tests;

public sealed class WorkerAssignmentJournalTests
{
    private static FlowExecutionContext Context(string flow, string execution) => new(flow, execution, DateTimeOffset.UtcNow);

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task FreshExecutionAndAssignmentAreAtomicAndBlockDuplicateAdmission(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context("orders", "run-1");
        var incarnation = Guid.NewGuid();
        var pipeline = new PipelineDefinition { Id = context.FlowId };
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.BeginAndAssignWorkerAsync(new() { Id = "other" }, context, incarnation, TestContext.Current.CancellationToken));
        fixture.Failure.OnExecutionEventWrite = _ => Task.FromException(new IOException("Simulated execution write failure."));
        try
        {
            await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.BeginAndAssignWorkerAsync(pipeline, context, incarnation, TestContext.Current.CancellationToken));
        }
        finally { fixture.Failure.OnExecutionEventWrite = null; }
        using (var afterFailure = fixture.Factory.CreateDbContext())
        {
            Assert.Empty(await afterFailure.Executions.ToArrayAsync(TestContext.Current.CancellationToken));
            Assert.Empty(await afterFailure.ExecutionEvents.ToArrayAsync(TestContext.Current.CancellationToken));
        }

        var assignment = await pair.Journal.BeginAndAssignWorkerAsync(pipeline, context, incarnation, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.BeginAndAssignWorkerAsync(pipeline, context, incarnation, TestContext.Current.CancellationToken));
        var second = Context("ORDERS", "run-2");
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.BeginAndAssignWorkerAsync(new() { Id = second.FlowId }, second, Guid.NewGuid(), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.StageAsync(context, "fetch:host", "Started", null, null, TestContext.Current.CancellationToken));
        await pair.Journal.StageForWorkerAsync(context, "fetch:worker", "Started", null, null, incarnation, assignment, TestContext.Current.CancellationToken);
        using var db = fixture.Factory.CreateDbContext();
        var execution = Assert.Single(await db.Executions.ToArrayAsync(TestContext.Current.CancellationToken));
        Assert.Equal("Running", execution.State);
        Assert.Equal(incarnation, execution.WorkerIncarnation);
        Assert.Equal(assignment, execution.WorkerAssignment);
        var events = await db.ExecutionEvents.ToArrayAsync(TestContext.Current.CancellationToken);
        Assert.Single(events, row => row.Stage == "execution" && row.State == "Running");
        Assert.Single(events, row => row.Stage == "fetch:worker");
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task ConcurrentFreshExecutionsAdmitOnlyOnePerFlow(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var journal = fixture.Journal().Journal;
        async Task<bool> TryBegin(string executionId)
        {
            var context = Context("orders", executionId);
            try
            {
                await journal.BeginAndAssignWorkerAsync(new() { Id = context.FlowId }, context, Guid.NewGuid(), TestContext.Current.CancellationToken);
                return true;
            }
            catch (FlowDurabilityException exception)
            {
                Assert.Contains("active execution", exception.Message);
                return false;
            }
        }
        var results = await Task.WhenAll(TryBegin("one"), TryBegin("two"));
        Assert.Single(results, admitted => admitted);
        using var db = fixture.Factory.CreateDbContext();
        var execution = Assert.Single(await db.Executions.ToArrayAsync(TestContext.Current.CancellationToken));
        Assert.NotNull(execution.WorkerAssignment);
        Assert.Single(await db.ExecutionEvents.ToArrayAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task AssignmentsAreExclusivePersistedAndRequireMatchingOwnerToRevoke(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var orders = Context("orders", "run-1");
        var invoices = Context("invoices", "run-2");
        var completed = Context("orders", "completed");
        await pair.Journal.BeginAsync(new() { Id = orders.FlowId }, orders, TestContext.Current.CancellationToken);
        await pair.Journal.BeginAsync(new() { Id = invoices.FlowId }, invoices, TestContext.Current.CancellationToken);
        await pair.Journal.BeginAsync(new() { Id = completed.FlowId }, completed, TestContext.Current.CancellationToken);
        await pair.Journal.FinishAsync(completed, "Completed", null, TestContext.Current.CancellationToken);
        var incarnation = Guid.NewGuid();
        var otherIncarnation = Guid.NewGuid();
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.AssignWorkerAsync("invoices", "run-1", incarnation, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.AssignWorkerAsync("orders", "missing", incarnation, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.AssignWorkerAsync("orders", "completed", incarnation, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() => pair.Journal.AssignWorkerAsync("orders", "run-1", Guid.Empty, TestContext.Current.CancellationToken));
        var assigned = await pair.Journal.AssignWorkerAsync("ORDERS", "RUN-1", incarnation, TestContext.Current.CancellationToken);
        Assert.NotEqual(Guid.Empty, assigned);
        var independent = await pair.Journal.AssignWorkerAsync("invoices", "run-2", incarnation, TestContext.Current.CancellationToken);
        Assert.NotEqual(assigned, independent);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.AssignWorkerAsync("orders", "run-1", otherIncarnation, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.RevokeWorkerAssignmentAsync("orders", "run-1", otherIncarnation, assigned, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.RevokeWorkerAssignmentAsync("orders", "run-1", incarnation, independent, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.RevokeWorkerAssignmentAsync("invoices", "run-1", incarnation, assigned, TestContext.Current.CancellationToken));
        using (var db = fixture.Factory.CreateDbContext())
        {
            var saved = await db.Executions.AsNoTracking().SingleAsync(row => row.ExecutionId == "run-1", cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(incarnation, saved.WorkerIncarnation);
            Assert.Equal(assigned, saved.WorkerAssignment);
        }

        var restarted = fixture.Journal();
        await Assert.ThrowsAsync<FlowDurabilityException>(() => restarted.Journal.AssignWorkerAsync("orders", "run-1", otherIncarnation, TestContext.Current.CancellationToken));
        await restarted.Journal.RevokeWorkerAssignmentAsync("orders", "run-1", incarnation, assigned, TestContext.Current.CancellationToken);
        var replacement = await restarted.Journal.AssignWorkerAsync("orders", "run-1", otherIncarnation, TestContext.Current.CancellationToken);
        Assert.NotEqual(assigned, replacement);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => restarted.Journal.RevokeWorkerAssignmentAsync("orders", "run-1", incarnation, assigned, TestContext.Current.CancellationToken));
        using var after = fixture.Factory.CreateDbContext();
        var orderRow = await after.Executions.AsNoTracking().SingleAsync(row => row.ExecutionId == "run-1", cancellationToken: TestContext.Current.CancellationToken);
        var invoiceRow = await after.Executions.AsNoTracking().SingleAsync(row => row.ExecutionId == "run-2", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(otherIncarnation, orderRow.WorkerIncarnation);
        Assert.Equal(replacement, orderRow.WorkerAssignment);
        Assert.Equal(incarnation, invoiceRow.WorkerIncarnation);
        Assert.Equal(independent, invoiceRow.WorkerAssignment);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task StageWritesAreFencedByPersistedAssignmentAndRunningState(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal(history: new FlowHistoryOptions { CaptureStagePayloads = true });
        var orders = Context("orders", "run-1");
        var invoices = Context("invoices", "run-2");
        var batch = new IntegrationBatch([new("message", BinaryData.FromString("input"), "text/plain", new Dictionary<string, string>())]);
        await pair.Journal.BeginAsync(new() { Id = orders.FlowId }, orders, TestContext.Current.CancellationToken);
        await pair.Journal.BeginAsync(new() { Id = invoices.FlowId }, invoices, TestContext.Current.CancellationToken);
        var incarnation = Guid.NewGuid();
        var assignment = await pair.Journal.AssignWorkerAsync(orders.FlowId, orders.ExecutionId, incarnation, TestContext.Current.CancellationToken);
        var independent = await pair.Journal.AssignWorkerAsync(invoices.FlowId, invoices.ExecutionId, incarnation, TestContext.Current.CancellationToken);
        await pair.Journal.StageForWorkerAsync(orders, "fetch:a", "Started", batch, null, incarnation, assignment, TestContext.Current.CancellationToken);
        using var before = fixture.Factory.CreateDbContext();
        var original = await before.Executions.AsNoTracking().SingleAsync(row => row.ExecutionId == orders.ExecutionId, cancellationToken: TestContext.Current.CancellationToken);
        var events = await before.ExecutionEvents.CountAsync(cancellationToken: TestContext.Current.CancellationToken);
        var snapshots = await before.Messages.CountAsync(cancellationToken: TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.StageForWorkerAsync(orders, "fetch:b", "Started", batch, null, Guid.NewGuid(), assignment, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.StageForWorkerAsync(orders, "fetch:b", "Started", batch, null, incarnation, independent, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.StageForWorkerAsync(Context("invoices", "run-1"), "fetch:b", "Started", batch, null, incarnation, assignment, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.StageAsync(orders, "fetch:b", "Started", batch, null, TestContext.Current.CancellationToken));
        using (var after = fixture.Factory.CreateDbContext())
        {
            var execution = await after.Executions.AsNoTracking().SingleAsync(row => row.ExecutionId == orders.ExecutionId, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(original.Definition, execution.Definition);
            Assert.Equal(events, await after.ExecutionEvents.CountAsync(cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(snapshots, await after.Messages.CountAsync(cancellationToken: TestContext.Current.CancellationToken));
        }
        await pair.Journal.StageForWorkerAsync(invoices, "fetch:independent", "Started", batch, null, incarnation, independent, TestContext.Current.CancellationToken);
        await pair.Journal.RevokeWorkerAssignmentAsync(orders.FlowId, orders.ExecutionId, incarnation, assignment, TestContext.Current.CancellationToken);
        var replacement = await pair.Journal.AssignWorkerAsync(orders.FlowId, orders.ExecutionId, incarnation, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.StageForWorkerAsync(orders, "fetch:old", "Started", batch, null, incarnation, assignment, TestContext.Current.CancellationToken));
        await pair.Journal.StageForWorkerAsync(orders, "fetch:new", "Started", batch, null, incarnation, replacement, TestContext.Current.CancellationToken);
        await pair.Journal.FinishForWorkerAsync(orders, "Completed", null, incarnation, replacement, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.StageForWorkerAsync(orders, "fetch:late", "Started", batch, null, incarnation, replacement, TestContext.Current.CancellationToken));
        using var final = fixture.Factory.CreateDbContext();
        Assert.DoesNotContain(await final.ExecutionEvents.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken), row => row.Stage is "fetch:b" or "fetch:old" or "fetch:late");
        Assert.Contains(await final.ExecutionEvents.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken), row => row.Stage == "fetch:new");
        Assert.Contains(await final.ExecutionEvents.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken), row => row.Stage == "fetch:independent");
        Assert.Equal(3, await final.Messages.CountAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task FencedStageWithLostCommitAcknowledgementRequiresInspection(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context("orders", "run-1");
        var incarnation = Guid.NewGuid();
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, TestContext.Current.CancellationToken);
        var assignment = await pair.Journal.AssignWorkerAsync(context.FlowId, context.ExecutionId, incarnation, TestContext.Current.CancellationToken);
        fixture.CommitFailure.Fail = true;
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.StageForWorkerAsync(context, "fetch:source", "Started", null, null, incarnation, assignment, TestContext.Current.CancellationToken));
        fixture.CommitFailure.Fail = false;
        var restarted = fixture.Journal();
        using var db = fixture.Factory.CreateDbContext();
        var events = await db.ExecutionEvents.AsNoTracking().Where(row => row.Stage == "fetch:source").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Single(events);
        Assert.Equal("Started", events[0].State);
        var execution = await db.Executions.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(incarnation, execution.WorkerIncarnation);
        Assert.Equal(assignment, execution.WorkerAssignment);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => restarted.Journal.AssignWorkerAsync(context.FlowId, context.ExecutionId, Guid.NewGuid(), TestContext.Current.CancellationToken));
        Assert.Single(await db.ExecutionEvents.AsNoTracking().Where(row => row.Stage == "fetch:source").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task FencedStageAndRevocationAreSerialized(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context("orders", "run-1");
        var incarnation = Guid.NewGuid();
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, TestContext.Current.CancellationToken);
        var assignment = await pair.Journal.AssignWorkerAsync(context.FlowId, context.ExecutionId, incarnation, TestContext.Current.CancellationToken);
        async Task<bool> Write()
        {
            try
            {
                await pair.Journal.StageForWorkerAsync(context, "fetch:race", "Started", null, null, incarnation, assignment, default);
                return true;
            }
            catch (FlowDurabilityException exception)
            {
                Assert.Contains("worker assignment is stale", exception.Message);
                return false;
            }
        }
        var write = Write();
        var revoke = pair.Journal.RevokeWorkerAssignmentAsync(context.FlowId, context.ExecutionId, incarnation, assignment, TestContext.Current.CancellationToken);
        await Task.WhenAll(write, revoke);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.StageForWorkerAsync(context, "fetch:after", "Started", null, null, incarnation, assignment, TestContext.Current.CancellationToken));
        using var db = fixture.Factory.CreateDbContext();
        var events = await db.ExecutionEvents.AsNoTracking().ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(await write ? 1 : 0, events.Count(row => row.Stage == "fetch:race"));
        Assert.DoesNotContain(events, row => row.Stage == "fetch:after");
        var execution = await db.Executions.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Null(execution.WorkerIncarnation);
        Assert.Null(execution.WorkerAssignment);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task LostAssignmentCommitAcknowledgementRemainsHeldAfterRestart(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context("orders", "run-1");
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, TestContext.Current.CancellationToken);
        var incarnation = Guid.NewGuid();
        fixture.CommitFailure.Fail = true;
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.AssignWorkerAsync(context.FlowId, context.ExecutionId, incarnation, TestContext.Current.CancellationToken));
        fixture.CommitFailure.Fail = false;
        var restarted = fixture.Journal();
        await Assert.ThrowsAsync<FlowDurabilityException>(() => restarted.Journal.AssignWorkerAsync(context.FlowId, context.ExecutionId, Guid.NewGuid(), TestContext.Current.CancellationToken));
        using var db = fixture.Factory.CreateDbContext();
        var execution = await db.Executions.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(incarnation, execution.WorkerIncarnation);
        Assert.NotNull(execution.WorkerAssignment);
        Assert.NotEqual(Guid.Empty, execution.WorkerAssignment);
        Assert.Equal("Running", execution.State);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task LostRevocationCommitAcknowledgementRequiresInspectionBeforeReplacement(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context("orders", "run-1");
        var incarnation = Guid.NewGuid();
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, TestContext.Current.CancellationToken);
        var assignment = await pair.Journal.AssignWorkerAsync(context.FlowId, context.ExecutionId, incarnation, TestContext.Current.CancellationToken);
        fixture.CommitFailure.Fail = true;
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.RevokeWorkerAssignmentAsync(context.FlowId, context.ExecutionId, incarnation, assignment, TestContext.Current.CancellationToken));
        fixture.CommitFailure.Fail = false;
        var restarted = fixture.Journal();
        await Assert.ThrowsAsync<FlowDurabilityException>(() => restarted.Journal.RevokeWorkerAssignmentAsync(context.FlowId, context.ExecutionId, incarnation, assignment, TestContext.Current.CancellationToken));
        using (var db = fixture.Factory.CreateDbContext())
        {
            var execution = await db.Executions.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
            Assert.Null(execution.WorkerIncarnation);
            Assert.Null(execution.WorkerAssignment);
            Assert.Equal("Running", execution.State);
        }
        var replacement = await restarted.Journal.AssignWorkerAsync(context.FlowId, context.ExecutionId, Guid.NewGuid(), TestContext.Current.CancellationToken);
        Assert.NotEqual(assignment, replacement);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task ConcurrentAssignmentsOnlyPersistOneOwner(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context("orders", "run-1");
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, TestContext.Current.CancellationToken);
        var incarnations = new[] { Guid.NewGuid(), Guid.NewGuid() };
        async Task<Guid?> Assign(Guid incarnation)
        {
            try { return await pair.Journal.AssignWorkerAsync(context.FlowId, context.ExecutionId, incarnation, default); }
            catch (FlowDurabilityException exception)
            {
                Assert.Contains("already has a worker assignment", exception.Message);
                return null;
            }
        }
        var assignments = await Task.WhenAll(incarnations.Select(Assign));
        Assert.Single(assignments, assignment => assignment is not null);
        var winner = assignments[0] is not null ? 0 : 1;
        using var db = fixture.Factory.CreateDbContext();
        var execution = await db.Executions.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(incarnations[winner], execution.WorkerIncarnation);
        Assert.Equal(assignments[winner], execution.WorkerAssignment);
    }
}
