using Microsoft.EntityFrameworkCore;

namespace Service.Tests;

public sealed class WorkerDeliveryFencingTests
{
    private const string Stage = "delivery:0:deliver:0";
    private static FlowExecutionContext Context(string flow, string execution) => new(flow, execution, DateTimeOffset.UtcNow);
    private static IntegrationBatch Batch(string text) => new([new("message", BinaryData.FromString(text), "text/plain", new Dictionary<string, string>())]);
    private static DeliveryActionDefinition Action() => new() { Deliver = new() { Module = "deliver" } };

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task DeliveryOperationsRejectStaleAndUnfencedCallsWithoutChangingIntentOrResponses(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var orders = Context("orders", "run-1");
        var invoices = Context("invoices", "run-2");
        var incarnation = Guid.NewGuid();
        var batch = Batch("input");
        var action = Action();
        await pair.Journal.BeginAsync(new() { Id = orders.FlowId }, orders, default);
        await pair.Journal.BeginAsync(new() { Id = invoices.FlowId }, invoices, default);
        var assignment = await pair.Journal.AssignWorkerAsync(orders.FlowId, orders.ExecutionId, incarnation, default);
        var independent = await pair.Journal.AssignWorkerAsync(invoices.FlowId, invoices.ExecutionId, incarnation, default);
        var intent = await pair.Journal.PrepareDeliveryIntentForWorkerAsync(orders, Stage, action, batch, incarnation, assignment, default);
        Assert.Equal("Prepared", intent.State);
        await pair.Journal.DeliveryStateForWorkerAsync(orders, Stage, "InFlight", incarnation, assignment, default);
        using var before = fixture.Factory.CreateDbContext();
        var original = await before.Deliveries.AsNoTracking().SingleAsync();
        orders.CaptureResponse(Batch("reply"));

        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.PrepareDeliveryIntentForWorkerAsync(orders, Stage, action, batch, Guid.NewGuid(), assignment, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.PrepareDeliveryIntentForWorkerAsync(orders, "another", action, batch, incarnation, independent, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.PrepareDeliveryIntentForWorkerAsync(Context("invoices", "run-1"), Stage, action, batch, incarnation, assignment, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.PrepareDeliveryIntentAsync(orders, Stage, action, batch, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.DeliveryStateForWorkerAsync(orders, Stage, "Succeeded", incarnation, independent, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.DeliveryStateAsync(orders, Stage, "Succeeded", default));
        using (var after = fixture.Factory.CreateDbContext())
        {
            var saved = await after.Deliveries.AsNoTracking().SingleAsync();
            Assert.Equal(original.Id, saved.Id);
            Assert.Equal("InFlight", saved.State);
            Assert.Equal(original.Payload, saved.Payload);
        }
        var otherIntent = await pair.Journal.PrepareDeliveryIntentForWorkerAsync(invoices, Stage, action, batch, incarnation, independent, default);
        await pair.Journal.DeliveryStateForWorkerAsync(invoices, Stage, "Succeeded", incarnation, independent, default);
        Assert.NotEqual(intent.Id, otherIntent.Id);

        await pair.Journal.RevokeWorkerAssignmentAsync(orders.FlowId, orders.ExecutionId, incarnation, assignment, default);
        var replacement = await pair.Journal.AssignWorkerAsync(orders.FlowId, orders.ExecutionId, incarnation, default);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.PrepareDeliveryIntentForWorkerAsync(orders, Stage, action, batch, incarnation, assignment, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.DeliveryStateForWorkerAsync(orders, Stage, "Succeeded", incarnation, assignment, default));
        await pair.Journal.DeliveryStateForWorkerAsync(orders, Stage, "Succeeded", incarnation, replacement, default);
        var resumed = Context("ORDERS", "RUN-1");
        var savedIntent = await pair.Journal.PrepareDeliveryIntentForWorkerAsync(resumed, Stage, action, batch, incarnation, replacement, default);
        Assert.Equal(intent.Id, savedIntent.Id);
        Assert.Equal("Succeeded", savedIntent.State);
        Assert.Equal("reply", Assert.Single(resumed.CapturedResponses).GetText());
        var stale = Context("orders", "run-1");
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.PrepareDeliveryIntentForWorkerAsync(stale, Stage, action, batch, incarnation, assignment, default));
        Assert.Empty(stale.CapturedResponses);
        await pair.Journal.FinishForWorkerAsync(orders, "Completed", null, incarnation, replacement, default);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.DeliveryStateForWorkerAsync(orders, Stage, "Unknown", incarnation, replacement, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.PrepareDeliveryIntentForWorkerAsync(orders, Stage, action, batch, incarnation, replacement, default));
        using var final = fixture.Factory.CreateDbContext();
        Assert.All(await final.Deliveries.AsNoTracking().ToArrayAsync(), delivery => Assert.Equal("Succeeded", delivery.State));
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task LostInFlightAcknowledgementRemainsUncertainAndIsNotReplayed(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context("orders", "run-1");
        var incarnation = Guid.NewGuid();
        var action = Action();
        var batch = Batch("input");
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, default);
        var assignment = await pair.Journal.AssignWorkerAsync(context.FlowId, context.ExecutionId, incarnation, default);
        var intent = await pair.Journal.PrepareDeliveryIntentForWorkerAsync(context, Stage, action, batch, incarnation, assignment, default);
        fixture.CommitFailure.Fail = true;
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.DeliveryStateForWorkerAsync(context, Stage, "InFlight", incarnation, assignment, default));
        fixture.CommitFailure.Fail = false;
        var restarted = fixture.Journal();
        using (var db = fixture.Factory.CreateDbContext())
        {
            var delivery = await db.Deliveries.AsNoTracking().SingleAsync();
            Assert.Equal(intent.Id, delivery.Id);
            Assert.Equal("InFlight", delivery.State);
        }
        await Assert.ThrowsAsync<FlowDurabilityException>(() => restarted.Journal.PrepareDeliveryIntentForWorkerAsync(context, Stage, action, batch, incarnation, assignment, default));
        await restarted.Journal.RevokeWorkerAssignmentAsync(context.FlowId, context.ExecutionId, incarnation, assignment, default);
        await restarted.Journal.RecoverInterruptedExecutionAsync(context.FlowId, context.ExecutionId, default);
        using var after = fixture.Factory.CreateDbContext();
        Assert.Equal("Held", (await after.Executions.AsNoTracking().SingleAsync()).State);
        var recovered = await after.Deliveries.AsNoTracking().SingleAsync();
        Assert.Equal(intent.Id, recovered.Id);
        Assert.Equal("Unknown", recovered.State);
    }
}
