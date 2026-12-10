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
        await pair.Journal.BeginAsync(new() { Id = orders.FlowId }, orders, TestContext.Current.CancellationToken);
        await pair.Journal.BeginAsync(new() { Id = invoices.FlowId }, invoices, TestContext.Current.CancellationToken);
        var assignment = await pair.Journal.AssignWorkerAsync(orders.FlowId, orders.ExecutionId, incarnation, TestContext.Current.CancellationToken);
        var independent = await pair.Journal.AssignWorkerAsync(invoices.FlowId, invoices.ExecutionId, incarnation, TestContext.Current.CancellationToken);
        var intent = await pair.Journal.PrepareDeliveryIntentForWorkerAsync(orders, Stage, action, batch, incarnation, assignment, TestContext.Current.CancellationToken);
        Assert.Equal("Prepared", intent.State);
        await pair.Journal.DeliveryStateForWorkerAsync(orders, Stage, "InFlight", incarnation, assignment, TestContext.Current.CancellationToken);
        using var before = fixture.Factory.CreateDbContext();
        var original = await before.Deliveries.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        orders.CaptureResponse(Batch("reply"));

        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.PrepareDeliveryIntentForWorkerAsync(orders, Stage, action, batch, Guid.NewGuid(), assignment, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.PrepareDeliveryIntentForWorkerAsync(orders, "another", action, batch, incarnation, independent, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.PrepareDeliveryIntentForWorkerAsync(Context("invoices", "run-1"), Stage, action, batch, incarnation, assignment, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.PrepareDeliveryIntentAsync(orders, Stage, action, batch, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.DeliveryStateForWorkerAsync(orders, Stage, "Succeeded", incarnation, independent, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.DeliveryStateAsync(orders, Stage, "Succeeded", TestContext.Current.CancellationToken));
        using (var after = fixture.Factory.CreateDbContext())
        {
            var saved = await after.Deliveries.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(original.Id, saved.Id);
            Assert.Equal("InFlight", saved.State);
            Assert.Equal(original.Payload, saved.Payload);
        }
        var otherIntent = await pair.Journal.PrepareDeliveryIntentForWorkerAsync(invoices, Stage, action, batch, incarnation, independent, TestContext.Current.CancellationToken);
        await pair.Journal.DeliveryStateForWorkerAsync(invoices, Stage, "InFlight", incarnation, independent, TestContext.Current.CancellationToken);
        await pair.Journal.DeliveryStateForWorkerAsync(invoices, Stage, "Succeeded", incarnation, independent, TestContext.Current.CancellationToken);
        Assert.NotEqual(intent.Id, otherIntent.Id);

        await pair.Journal.RevokeWorkerAssignmentAsync(orders.FlowId, orders.ExecutionId, incarnation, assignment, TestContext.Current.CancellationToken);
        var replacement = await pair.Journal.AssignWorkerAsync(orders.FlowId, orders.ExecutionId, incarnation, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.PrepareDeliveryIntentForWorkerAsync(orders, Stage, action, batch, incarnation, assignment, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.DeliveryStateForWorkerAsync(orders, Stage, "Succeeded", incarnation, assignment, TestContext.Current.CancellationToken));
        await pair.Journal.DeliveryStateForWorkerAsync(orders, Stage, "Succeeded", incarnation, replacement, TestContext.Current.CancellationToken);
        var resumed = Context("ORDERS", "RUN-1");
        var savedIntent = await pair.Journal.PrepareDeliveryIntentForWorkerAsync(resumed, Stage, action, batch, incarnation, replacement, TestContext.Current.CancellationToken);
        Assert.Equal(intent.Id, savedIntent.Id);
        Assert.Equal("Succeeded", savedIntent.State);
        Assert.Equal("reply", Assert.Single(resumed.CapturedResponses).GetText());
        var stale = Context("orders", "run-1");
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.PrepareDeliveryIntentForWorkerAsync(stale, Stage, action, batch, incarnation, assignment, TestContext.Current.CancellationToken));
        Assert.Empty(stale.CapturedResponses);
        await pair.Journal.FinishForWorkerAsync(orders, "Completed", null, incarnation, replacement, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.DeliveryStateForWorkerAsync(orders, Stage, "Unknown", incarnation, replacement, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.PrepareDeliveryIntentForWorkerAsync(orders, Stage, action, batch, incarnation, replacement, TestContext.Current.CancellationToken));
        using var final = fixture.Factory.CreateDbContext();
        Assert.All(await final.Deliveries.AsNoTracking().ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken), delivery => Assert.Equal("Succeeded", delivery.State));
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
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, TestContext.Current.CancellationToken);
        var assignment = await pair.Journal.AssignWorkerAsync(context.FlowId, context.ExecutionId, incarnation, TestContext.Current.CancellationToken);
        var intent = await pair.Journal.PrepareDeliveryIntentForWorkerAsync(context, Stage, action, batch, incarnation, assignment, TestContext.Current.CancellationToken);
        fixture.CommitFailure.Fail = true;
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.DeliveryStateForWorkerAsync(context, Stage, "InFlight", incarnation, assignment, TestContext.Current.CancellationToken));
        fixture.CommitFailure.Fail = false;
        var restarted = fixture.Journal();
        using (var db = fixture.Factory.CreateDbContext())
        {
            var delivery = await db.Deliveries.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(intent.Id, delivery.Id);
            Assert.Equal("InFlight", delivery.State);
        }
        await Assert.ThrowsAsync<FlowDurabilityException>(() => restarted.Journal.PrepareDeliveryIntentForWorkerAsync(context, Stage, action, batch, incarnation, assignment, TestContext.Current.CancellationToken));
        await restarted.Journal.RevokeWorkerAssignmentAsync(context.FlowId, context.ExecutionId, incarnation, assignment, TestContext.Current.CancellationToken);
        await restarted.Journal.RecoverInterruptedExecutionAsync(context.FlowId, context.ExecutionId, TestContext.Current.CancellationToken);
        using var after = fixture.Factory.CreateDbContext();
        Assert.Equal("Held", (await after.Executions.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
        var recovered = await after.Deliveries.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(intent.Id, recovered.Id);
        Assert.Equal("Unknown", recovered.State);
    }
}
