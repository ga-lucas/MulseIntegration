using Microsoft.EntityFrameworkCore;

namespace Service.Tests;

public sealed class WorkerExecutionFencingTests
{
    private static FlowExecutionContext Context(string flow, string execution) => new(flow, execution, DateTimeOffset.UtcNow);
    private static IntegrationBatch Batch(string text) => new([new("message", BinaryData.FromString(text), "text/plain", new Dictionary<string, string>())]);

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task AssignedExecutionRejectsUnfencedBeginFinishAndRecovery(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context("orders", "run-1");
        var pipeline = new PipelineDefinition { Id = context.FlowId };
        var retry = new FlowRetryState { FlowId = context.FlowId, ExecutionId = context.ExecutionId, StageId = "fetch:source",
            PipelineSnapshot = pipeline, ExecutionStartedAt = context.StartedAt };
        await pair.Store.UpsertRetryStateAsync(retry, default);
        await pair.Journal.BeginAsync(pipeline, context, default);
        await pair.Journal.StageAsync(context, retry.StageId, "Failed", null, null, default);
        var incarnation = Guid.NewGuid();
        var old = await pair.Journal.SeedLegacyWorkerAssignmentAsync(context.FlowId, context.ExecutionId, incarnation, default);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.BeginAsync(pipeline, context, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.FinishAsync(context, "Completed", null, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.ValidateStageResumeAsync(retry, false, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.ReconcileStoppedWorkerAsync(context.FlowId, context.ExecutionId, incarnation, Guid.NewGuid(), default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => ((IWorkerExecutionJournal)pair.Journal).VerifyRunningExecutionAsync(context.FlowId, context.ExecutionId, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.FinishForWorkerAsync(context, "Completed", null, incarnation, Guid.NewGuid(), default));
        await pair.Journal.ValidateStageResumeForWorkerAsync(retry, false, incarnation, old, default);
        using (var before = fixture.Factory.CreateDbContext())
        {
            Assert.Equal("Running", (await before.Executions.SingleAsync()).State);
            Assert.Equal(2, await before.ExecutionEvents.CountAsync());
        }
        await pair.Journal.ClearLegacyWorkerAssignmentAsync(context.FlowId, context.ExecutionId, incarnation, old, default);
        var current = await pair.Journal.SeedLegacyWorkerAssignmentAsync(context.FlowId, context.ExecutionId, incarnation, default);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.FinishForWorkerAsync(context, "Completed", null, incarnation, old, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.ValidateStageResumeForWorkerAsync(retry, false, incarnation, old, default));
        await pair.Journal.FinishForWorkerAsync(context, "Completed", null, incarnation, current, default);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.FinishForWorkerAsync(context, "Failed", null, incarnation, current, default));
        using var after = fixture.Factory.CreateDbContext();
        Assert.Equal("Completed", (await after.Executions.SingleAsync()).State);
        Assert.Equal(3, await after.ExecutionEvents.CountAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkerContinuationRequiresExactPersistedSnapshotAndCursor(bool encrypted)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture("Sqlite");
        var pair = fixture.Journal(encrypted: encrypted);
        var context = Context("orders", "run-1");
        var pipeline = new PipelineDefinition { Id = context.FlowId, Name = "pinned" };
        FlowRetryState Retry(string stage = "fetch:source", int attempts = 1, PipelineDefinition? snapshot = null, DateTimeOffset? started = null)
            => new() { FlowId = context.FlowId, ExecutionId = context.ExecutionId, StageId = stage, AttemptsMade = attempts,
                PipelineSnapshot = snapshot ?? pipeline, ExecutionStartedAt = started ?? context.StartedAt };
        var retry = Retry();
        await pair.Store.UpsertRetryStateAsync(retry, default);
        await pair.Journal.BeginAsync(pipeline, context, default);
        var incarnation = Guid.NewGuid();
        var assignment = await pair.Journal.SeedLegacyWorkerAssignmentAsync(context.FlowId, context.ExecutionId, incarnation, default);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.ValidateStageResumeForWorkerAsync(retry, false, incarnation, assignment, default));
        await pair.Journal.StageForWorkerAsync(context, retry.StageId, "Failed", null, null, incarnation, assignment, default);
        await pair.Journal.ValidateStageResumeForWorkerAsync(retry, false, incarnation, assignment, default);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.ValidateStageResumeForWorkerAsync(Retry(attempts: 2), false, incarnation, assignment, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.ValidateStageResumeForWorkerAsync(Retry(stage: "fetch:other"), false, incarnation, assignment, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.ValidateStageResumeForWorkerAsync(Retry(snapshot: new() { Id = context.FlowId, Name = "changed" }), false, incarnation, assignment, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.ValidateStageResumeForWorkerAsync(Retry(started: context.StartedAt.AddSeconds(1)), false, incarnation, assignment, default));
        await pair.Journal.StageForWorkerAsync(context, retry.StageId, "Started", null, null, incarnation, assignment, default);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.ValidateStageResumeForWorkerAsync(retry, false, incarnation, assignment, default));
        using var db = fixture.Factory.CreateDbContext();
        Assert.Single(await db.Retries.ToArrayAsync());
        Assert.Equal(assignment, (await db.Executions.SingleAsync()).WorkerAssignment);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task AssignedInboxRejectsStaleAndUnfencedClaimAndCompletion(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var orders = Context("orders", "run-1");
        var invoices = Context("invoices", "run-2");
        await pair.Journal.BeginAsync(new() { Id = orders.FlowId }, orders, default);
        await pair.Journal.BeginAsync(new() { Id = invoices.FlowId }, invoices, default);
        var incarnation = Guid.NewGuid();
        var old = await pair.Journal.SeedLegacyWorkerAssignmentAsync(orders.FlowId, orders.ExecutionId, incarnation, default);
        var independent = await pair.Journal.SeedLegacyWorkerAssignmentAsync(invoices.FlowId, invoices.ExecutionId, incarnation, default);
        var id = Guid.NewGuid();
        var otherId = Guid.NewGuid();
        await pair.Journal.EnqueueConfirmedAsync("flow-link:orders", id, Batch("orders"), default);
        await pair.Journal.EnqueueConfirmedAsync("flow-link:invoices", otherId, Batch("invoices"), default);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.ClaimAsync("flow-link:orders", orders, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.ClaimForWorkerAsync("flow-link:orders", orders, incarnation, independent, default));
        Assert.Single((await pair.Journal.ClaimForWorkerAsync("flow-link:orders", orders, incarnation, old, default)).Payloads);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.CompleteAsync(orders, "flow-link:orders", true, default));
        await pair.Journal.ClearLegacyWorkerAssignmentAsync(orders.FlowId, orders.ExecutionId, incarnation, old, default);
        var current = await pair.Journal.SeedLegacyWorkerAssignmentAsync(orders.FlowId, orders.ExecutionId, incarnation, default);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.CompleteForWorkerAsync(orders, "flow-link:orders", true, incarnation, old, default));
        using (var db = fixture.Factory.CreateDbContext())
            Assert.Equal("Claimed", (await db.Messages.SingleAsync(row => row.Id == id)).State);
        Assert.Single((await pair.Journal.ClaimForWorkerAsync("flow-link:invoices", invoices, incarnation, independent, default)).Payloads);
        await pair.Journal.CompleteForWorkerAsync(orders, "flow-link:orders", true, incarnation, current, default);
        await pair.Journal.CompleteForWorkerAsync(invoices, "flow-link:invoices", true, incarnation, independent, default);
        using var after = fixture.Factory.CreateDbContext();
        Assert.All(await after.Messages.ToArrayAsync(), row => Assert.Equal("Completed", row.State));
        Assert.Equal(2, await after.Messages.CountAsync());
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.ClaimForWorkerAsync("flow-link:orders", Context("orders", "missing"), incarnation, current, default));
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task StartupRecoverySkipsAssignedExecutionButRecoversIndependentWork(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var assigned = Context("orders", "run-1");
        var independent = Context("invoices", "run-2");
        await pair.Journal.BeginAsync(new() { Id = assigned.FlowId }, assigned, default);
        await pair.Journal.BeginAsync(new() { Id = independent.FlowId }, independent, default);
        var incarnation = Guid.NewGuid();
        var lease = await pair.Journal.SeedLegacyWorkerAssignmentAsync(assigned.FlowId, assigned.ExecutionId, incarnation, default);
        var action = new DeliveryActionDefinition { Deliver = new() { Module = "deliver" } };
        foreach (var context in new[] { assigned, independent })
        {
            var channel = "flow-link:" + context.FlowId;
            await pair.Journal.EnqueueConfirmedAsync(channel, Guid.NewGuid(), Batch(context.FlowId), default);
            if (context == assigned)
            {
                await pair.Journal.ClaimForWorkerAsync(channel, context, incarnation, lease, default);
                await pair.Journal.PrepareDeliveryIntentForWorkerAsync(context, "delivery:0:deliver:0", action, Batch("input"), incarnation, lease, default);
                await pair.Journal.DeliveryStateForWorkerAsync(context, "delivery:0:deliver:0", "InFlight", incarnation, lease, default);
            }
            else
            {
                await pair.Journal.ClaimAsync(channel, context, default);
                await pair.Journal.PrepareDeliveryIntentAsync(context, "delivery:0:deliver:0", action, Batch("input"), default);
                await pair.Journal.DeliveryStateAsync(context, "delivery:0:deliver:0", "InFlight", default);
            }
        }
        var restarted = fixture.Journal();
        var retained = await restarted.Journal.RecoverAsync(default);
        Assert.Equal((assigned.FlowId, assigned.ExecutionId), Assert.Single(retained));
        Assert.True(await restarted.Journal.IsBlockedAsync(assigned.FlowId, default));
        Assert.True(await restarted.Journal.IsBlockedAsync(independent.FlowId, default));
        using var db = fixture.Factory.CreateDbContext();
        var executions = await db.Executions.AsNoTracking().ToArrayAsync();
        var assignedRow = executions.Single(row => row.ExecutionId == assigned.ExecutionId);
        var independentRow = executions.Single(row => row.ExecutionId == independent.ExecutionId);
        Assert.Equal("Running", assignedRow.State);
        Assert.Equal(lease, assignedRow.WorkerAssignment);
        Assert.Equal("OwnershipUncertain", independentRow.State);
        var messages = await db.Messages.AsNoTracking().ToArrayAsync();
        Assert.Equal("Claimed", messages.Single(row => row.ExecutionId == assigned.ExecutionId).State);
        Assert.Equal("Held", messages.Single(row => row.ExecutionId == independent.ExecutionId).State);
        var deliveries = await db.Deliveries.AsNoTracking().ToArrayAsync();
        Assert.Equal("InFlight", deliveries.Single(row => row.ExecutionKey == assignedRow.Key).State);
        Assert.Equal("Unknown", deliveries.Single(row => row.ExecutionKey == independentRow.Key).State);
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "recovery").ToArrayAsync());
        await Assert.ThrowsAsync<FlowDurabilityException>(() => restarted.Journal.ReconcileStoppedWorkerAsync(assigned.FlowId, assigned.ExecutionId, incarnation, Guid.NewGuid(), default));
        await restarted.Journal.ReconcileStoppedWorkerAsync(assigned.FlowId, assigned.ExecutionId, incarnation, lease, default);
        using var recovered = fixture.Factory.CreateDbContext();
        var finalExecutions = await recovered.Executions.ToArrayAsync();
        Assert.Equal("Held", finalExecutions.Single(row => row.ExecutionId == assigned.ExecutionId).State);
        Assert.Equal("OwnershipUncertain", finalExecutions.Single(row => row.ExecutionId == independent.ExecutionId).State);
        Assert.All(await recovered.Deliveries.ToArrayAsync(), row => Assert.Equal("Unknown", row.State));
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task RetentionDoesNotPurgeCompletedAssignedExecution(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal(history: new FlowHistoryOptions { RetentionDays = -1 });
        var context = Context("orders", "run-1");
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, default);
        var incarnation = Guid.NewGuid();
        var assignment = await pair.Journal.SeedLegacyWorkerAssignmentAsync(context.FlowId, context.ExecutionId, incarnation, default);
        await pair.Journal.FinishForWorkerAsync(context, "Completed", null, incarnation, assignment, default);
        Assert.True(await pair.Journal.IsBlockedAsync(context.FlowId, default));
        Assert.Equal(0, await pair.Journal.PurgeAsync(default));
        using (var db = fixture.Factory.CreateDbContext()) Assert.Equal(assignment, (await db.Executions.SingleAsync()).WorkerAssignment);
        await pair.Journal.ClearLegacyWorkerAssignmentAsync(context.FlowId, context.ExecutionId, incarnation, assignment, default);
        Assert.False(await pair.Journal.IsBlockedAsync(context.FlowId, default));
        Assert.Equal(1, await pair.Journal.PurgeAsync(default));
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task OperatorActionsCannotMutateAssignedHeldExecution(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context("orders", "run-1");
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, default);
        var incarnation = Guid.NewGuid();
        var assignment = await pair.Journal.SeedLegacyWorkerAssignmentAsync(context.FlowId, context.ExecutionId, incarnation, default);
        const string stage = "delivery:0:deliver:0";
        var intent = await pair.Journal.PrepareDeliveryIntentForWorkerAsync(context, stage, new() { Deliver = new() { Module = "deliver" } }, Batch("input"), incarnation, assignment, default);
        await pair.Journal.DeliveryStateForWorkerAsync(context, stage, "Unknown", incarnation, assignment, default);
        await pair.Journal.FinishForWorkerAsync(context, "Held", null, incarnation, assignment, default);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.ConfirmDeliveredAsync(context.ExecutionId, intent.Id, "independent verified evidence", default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.CloseHeldAsync(context.ExecutionId, "independent verified evidence", default));
        using var db = fixture.Factory.CreateDbContext();
        Assert.Equal("Held", (await db.Executions.SingleAsync()).State);
        Assert.Equal("Unknown", (await db.Deliveries.SingleAsync()).State);
    }
}
