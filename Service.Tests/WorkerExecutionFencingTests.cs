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
        await pair.Journal.BeginAsync(pipeline, context, TestContext.Current.CancellationToken);
        var incarnation = Guid.NewGuid();
        var old = await pair.Journal.AssignWorkerAsync(context.FlowId, context.ExecutionId, incarnation, TestContext.Current.CancellationToken);
        var retry = new FlowRetryState { FlowId = context.FlowId, ExecutionId = context.ExecutionId, StageId = "fetch:source" };
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.BeginAsync(pipeline, context, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.FinishAsync(context, "Completed", null, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.ValidateStageResumeAsync(retry, false, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.RecoverInterruptedExecutionAsync(context.FlowId, context.ExecutionId, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => ((IWorkerExecutionJournal)pair.Journal).VerifyRunningExecutionAsync(context.FlowId, context.ExecutionId, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.FinishForWorkerAsync(context, "Completed", null, incarnation, Guid.NewGuid(), TestContext.Current.CancellationToken));
        await pair.Journal.ValidateStageResumeForWorkerAsync(retry, false, incarnation, old, TestContext.Current.CancellationToken);
        using (var before = fixture.Factory.CreateDbContext())
        {
            Assert.Equal("Running", (await before.Executions.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
            Assert.Single(await before.ExecutionEvents.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        }
        await pair.Journal.RevokeWorkerAssignmentAsync(context.FlowId, context.ExecutionId, incarnation, old, TestContext.Current.CancellationToken);
        var current = await pair.Journal.AssignWorkerAsync(context.FlowId, context.ExecutionId, incarnation, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.FinishForWorkerAsync(context, "Completed", null, incarnation, old, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.ValidateStageResumeForWorkerAsync(retry, false, incarnation, old, TestContext.Current.CancellationToken));
        await pair.Journal.FinishForWorkerAsync(context, "Completed", null, incarnation, current, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.FinishForWorkerAsync(context, "Failed", null, incarnation, current, TestContext.Current.CancellationToken));
        using var after = fixture.Factory.CreateDbContext();
        Assert.Equal("Completed", (await after.Executions.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
        Assert.Equal(2, await after.ExecutionEvents.CountAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task AssignedInboxRejectsStaleAndUnfencedClaimAndCompletion(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var orders = Context("orders", "run-1");
        var invoices = Context("invoices", "run-2");
        await pair.Journal.BeginAsync(new() { Id = orders.FlowId }, orders, TestContext.Current.CancellationToken);
        await pair.Journal.BeginAsync(new() { Id = invoices.FlowId }, invoices, TestContext.Current.CancellationToken);
        var incarnation = Guid.NewGuid();
        var old = await pair.Journal.AssignWorkerAsync(orders.FlowId, orders.ExecutionId, incarnation, TestContext.Current.CancellationToken);
        var independent = await pair.Journal.AssignWorkerAsync(invoices.FlowId, invoices.ExecutionId, incarnation, TestContext.Current.CancellationToken);
        var id = Guid.NewGuid();
        var otherId = Guid.NewGuid();
        await pair.Journal.EnqueueConfirmedAsync("flow-link:orders", id, Batch("orders"), TestContext.Current.CancellationToken);
        await pair.Journal.EnqueueConfirmedAsync("flow-link:invoices", otherId, Batch("invoices"), TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.ClaimAsync("flow-link:orders", orders, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.ClaimForWorkerAsync("flow-link:orders", orders, incarnation, independent, TestContext.Current.CancellationToken));
        Assert.Single((await pair.Journal.ClaimForWorkerAsync("flow-link:orders", orders, incarnation, old, TestContext.Current.CancellationToken)).Payloads);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.CompleteAsync(orders, "flow-link:orders", true, TestContext.Current.CancellationToken));
        await pair.Journal.RevokeWorkerAssignmentAsync(orders.FlowId, orders.ExecutionId, incarnation, old, TestContext.Current.CancellationToken);
        var current = await pair.Journal.AssignWorkerAsync(orders.FlowId, orders.ExecutionId, incarnation, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.CompleteForWorkerAsync(orders, "flow-link:orders", true, incarnation, old, TestContext.Current.CancellationToken));
        using (var db = fixture.Factory.CreateDbContext())
            Assert.Equal("Claimed", (await db.Messages.SingleAsync(row => row.Id == id, cancellationToken: TestContext.Current.CancellationToken)).State);
        Assert.Single((await pair.Journal.ClaimForWorkerAsync("flow-link:invoices", invoices, incarnation, independent, TestContext.Current.CancellationToken)).Payloads);
        await pair.Journal.CompleteForWorkerAsync(orders, "flow-link:orders", true, incarnation, current, TestContext.Current.CancellationToken);
        await pair.Journal.CompleteForWorkerAsync(invoices, "flow-link:invoices", true, incarnation, independent, TestContext.Current.CancellationToken);
        using var after = fixture.Factory.CreateDbContext();
        Assert.All(await after.Messages.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken), row => Assert.Equal("Completed", row.State));
        Assert.Equal(2, await after.Messages.CountAsync(cancellationToken: TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.ClaimForWorkerAsync("flow-link:orders", Context("orders", "missing"), incarnation, current, TestContext.Current.CancellationToken));
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task StartupRecoverySkipsAssignedExecutionButRecoversIndependentWork(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var assigned = Context("orders", "run-1");
        var independent = Context("invoices", "run-2");
        await pair.Journal.BeginAsync(new() { Id = assigned.FlowId }, assigned, TestContext.Current.CancellationToken);
        await pair.Journal.BeginAsync(new() { Id = independent.FlowId }, independent, TestContext.Current.CancellationToken);
        var incarnation = Guid.NewGuid();
        var lease = await pair.Journal.AssignWorkerAsync(assigned.FlowId, assigned.ExecutionId, incarnation, TestContext.Current.CancellationToken);
        var action = new DeliveryActionDefinition { Deliver = new() { Module = "deliver" } };
        foreach (var context in new[] { assigned, independent })
        {
            var channel = "flow-link:" + context.FlowId;
            await pair.Journal.EnqueueConfirmedAsync(channel, Guid.NewGuid(), Batch(context.FlowId), TestContext.Current.CancellationToken);
            if (context == assigned)
            {
                await pair.Journal.ClaimForWorkerAsync(channel, context, incarnation, lease, TestContext.Current.CancellationToken);
                await pair.Journal.PrepareDeliveryIntentForWorkerAsync(context, "delivery:0:deliver:0", action, Batch("input"), incarnation, lease, TestContext.Current.CancellationToken);
                await pair.Journal.DeliveryStateForWorkerAsync(context, "delivery:0:deliver:0", "InFlight", incarnation, lease, TestContext.Current.CancellationToken);
            }
            else
            {
                await pair.Journal.ClaimAsync(channel, context, TestContext.Current.CancellationToken);
                await pair.Journal.PrepareDeliveryIntentAsync(context, "delivery:0:deliver:0", action, Batch("input"), TestContext.Current.CancellationToken);
                await pair.Journal.DeliveryStateAsync(context, "delivery:0:deliver:0", "InFlight", TestContext.Current.CancellationToken);
            }
        }
        var restarted = fixture.Journal();
        var retained = await restarted.Journal.RecoverAsync(TestContext.Current.CancellationToken);
        Assert.Equal((assigned.FlowId, assigned.ExecutionId), Assert.Single(retained));
        Assert.True(await restarted.Journal.IsBlockedAsync(assigned.FlowId, TestContext.Current.CancellationToken));
        Assert.True(await restarted.Journal.IsBlockedAsync(independent.FlowId, TestContext.Current.CancellationToken));
        using var db = fixture.Factory.CreateDbContext();
        var executions = await db.Executions.AsNoTracking().ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken);
        var assignedRow = executions.Single(row => row.ExecutionId == assigned.ExecutionId);
        var independentRow = executions.Single(row => row.ExecutionId == independent.ExecutionId);
        Assert.Equal("Running", assignedRow.State);
        Assert.Equal(lease, assignedRow.WorkerAssignment);
        Assert.Equal("Held", independentRow.State);
        var messages = await db.Messages.AsNoTracking().ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("Claimed", messages.Single(row => row.ExecutionId == assigned.ExecutionId).State);
        Assert.Equal("Held", messages.Single(row => row.ExecutionId == independent.ExecutionId).State);
        var deliveries = await db.Deliveries.AsNoTracking().ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("InFlight", deliveries.Single(row => row.ExecutionKey == assignedRow.Key).State);
        Assert.Equal("Unknown", deliveries.Single(row => row.ExecutionKey == independentRow.Key).State);
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "recovery").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => restarted.Journal.RecoverInterruptedExecutionAsync(assigned.FlowId, assigned.ExecutionId, TestContext.Current.CancellationToken));
        await restarted.Journal.RevokeWorkerAssignmentAsync(assigned.FlowId, assigned.ExecutionId, incarnation, lease, TestContext.Current.CancellationToken);
        await restarted.Journal.RecoverInterruptedExecutionAsync(assigned.FlowId, assigned.ExecutionId, TestContext.Current.CancellationToken);
        using var recovered = fixture.Factory.CreateDbContext();
        Assert.All(await recovered.Executions.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken), row => Assert.Equal("Held", row.State));
        Assert.All(await recovered.Deliveries.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken), row => Assert.Equal("Unknown", row.State));
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task RetentionDoesNotPurgeCompletedAssignedExecution(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal(history: new FlowHistoryOptions { RetentionDays = -1 });
        var context = Context("orders", "run-1");
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, TestContext.Current.CancellationToken);
        var incarnation = Guid.NewGuid();
        var assignment = await pair.Journal.AssignWorkerAsync(context.FlowId, context.ExecutionId, incarnation, TestContext.Current.CancellationToken);
        await pair.Journal.FinishForWorkerAsync(context, "Completed", null, incarnation, assignment, TestContext.Current.CancellationToken);
        Assert.True(await pair.Journal.IsBlockedAsync(context.FlowId, TestContext.Current.CancellationToken));
        Assert.Equal(0, await pair.Journal.PurgeAsync(TestContext.Current.CancellationToken));
        using (var db = fixture.Factory.CreateDbContext()) Assert.Equal(assignment, (await db.Executions.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).WorkerAssignment);
        await pair.Journal.RevokeWorkerAssignmentAsync(context.FlowId, context.ExecutionId, incarnation, assignment, TestContext.Current.CancellationToken);
        Assert.False(await pair.Journal.IsBlockedAsync(context.FlowId, TestContext.Current.CancellationToken));
        Assert.Equal(1, await pair.Journal.PurgeAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task OperatorActionsCannotMutateAssignedHeldExecution(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context("orders", "run-1");
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, TestContext.Current.CancellationToken);
        var incarnation = Guid.NewGuid();
        var assignment = await pair.Journal.AssignWorkerAsync(context.FlowId, context.ExecutionId, incarnation, TestContext.Current.CancellationToken);
        const string stage = "delivery:0:deliver:0";
        var intent = await pair.Journal.PrepareDeliveryIntentForWorkerAsync(context, stage, new() { Deliver = new() { Module = "deliver" } }, Batch("input"), incarnation, assignment, TestContext.Current.CancellationToken);
        await pair.Journal.DeliveryStateForWorkerAsync(context, stage, "InFlight", incarnation, assignment, TestContext.Current.CancellationToken);
        await pair.Journal.DeliveryStateForWorkerAsync(context, stage, "Unknown", incarnation, assignment, TestContext.Current.CancellationToken);
        await pair.Journal.FinishForWorkerAsync(context, "Held", null, incarnation, assignment, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.ConfirmDeliveredAsync(context.ExecutionId, intent.Id, "independent verified evidence", TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.CloseHeldAsync(context.ExecutionId, "independent verified evidence", TestContext.Current.CancellationToken));
        using var db = fixture.Factory.CreateDbContext();
        Assert.Equal("Held", (await db.Executions.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
        Assert.Equal("Unknown", (await db.Deliveries.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
    }
}
