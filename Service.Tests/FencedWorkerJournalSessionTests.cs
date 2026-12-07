using Microsoft.EntityFrameworkCore;

namespace Service.Tests;

public sealed class FencedWorkerJournalSessionTests
{
    private const string Generation = "generation-1";
    private const string Stage = "delivery:0:deliver:0";
    private static FlowExecutionContext Context(string flow = "orders", string execution = "run-1") => new(flow, execution, DateTimeOffset.UtcNow);
    private static IntegrationBatch Batch(string value) => new([new("message", BinaryData.FromString(value), "text/plain", new Dictionary<string, string>())]);

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task SessionUsesPersistedFenceForJournalAndInbox(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context();
        var independent = Context("invoices", "run-2");
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, TestContext.Current.CancellationToken);
        await pair.Journal.BeginAsync(new() { Id = independent.FlowId }, independent, TestContext.Current.CancellationToken);
        var incarnation = Guid.NewGuid();
        var assignment = await pair.Journal.AssignWorkerAsync(context.FlowId, context.ExecutionId, incarnation, TestContext.Current.CancellationToken);
        var otherAssignment = await pair.Journal.AssignWorkerAsync(independent.FlowId, independent.ExecutionId, incarnation, TestContext.Current.CancellationToken);
        var session = new WorkerJournalSession(new FencedWorkerExecutionJournal(pair.Journal, incarnation, assignment), context.FlowId, context.ExecutionId, Generation);
        var other = new WorkerJournalSession(new FencedWorkerExecutionJournal(pair.Journal, incarnation, otherAssignment), independent.FlowId, independent.ExecutionId, "generation-2");
        var channel = "flow-link:orders";
        await pair.Journal.EnqueueConfirmedAsync(channel, Guid.NewGuid(), Batch("input"), TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.BeginAsync(Generation, new() { Id = context.FlowId }, context, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ClaimAsync("old", channel, context, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ClaimAsync(Generation, channel, independent, TestContext.Current.CancellationToken));
        await session.ValidateStageResumeAsync(Generation, new() { FlowId = context.FlowId, ExecutionId = context.ExecutionId, StageId = "fetch:source" }, false, TestContext.Current.CancellationToken);
        Assert.Equal("input", Assert.Single((await session.ClaimAsync(Generation, channel, context, TestContext.Current.CancellationToken)).Payloads).GetText());
        await session.StageAsync(Generation, context, Stage, "Started", null, null, TestContext.Current.CancellationToken);
        var action = new DeliveryActionDefinition { Deliver = new() { Module = "deliver" } };
        var intent = await session.PrepareDeliveryIntentAsync(Generation, context, Stage, action, Batch("input"), TestContext.Current.CancellationToken);
        await session.DeliveryStateAsync(Generation, context, Stage, "InFlight", TestContext.Current.CancellationToken);
        context.CaptureResponse(Batch("reply"));
        await session.DeliveryStateAsync(Generation, context, Stage, "Succeeded", TestContext.Current.CancellationToken);
        var resumed = Context();
        var saved = await session.PrepareDeliveryIntentAsync(Generation, resumed, Stage, action, Batch("input"), TestContext.Current.CancellationToken);
        Assert.Equal(intent.Id, saved.Id);
        Assert.Equal("Succeeded", saved.State);
        Assert.Equal("reply", Assert.Single(resumed.CapturedResponses).GetText());
        await session.CompleteAsync(Generation, channel, context, true, TestContext.Current.CancellationToken);
        await session.FinishAsync(Generation, context, "Completed", null, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => session.StageAsync(Generation, context, "late", "Started", null, null, TestContext.Current.CancellationToken));
        await other.StageAsync("generation-2", independent, "fetch:independent", "Started", null, null, TestContext.Current.CancellationToken);
        using var db = fixture.Factory.CreateDbContext();
        Assert.Equal("Completed", (await db.Executions.SingleAsync(row => row.ExecutionId == context.ExecutionId, cancellationToken: TestContext.Current.CancellationToken)).State);
        Assert.Equal("Running", (await db.Executions.SingleAsync(row => row.ExecutionId == independent.ExecutionId, cancellationToken: TestContext.Current.CancellationToken)).State);
        Assert.Equal("Completed", (await db.Messages.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
        Assert.Contains(await db.ExecutionEvents.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken), row => row.Stage == "fetch:independent");
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task StaleSessionCannotWriteAfterAssignmentReplacement(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context();
        var incarnation = Guid.NewGuid();
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, TestContext.Current.CancellationToken);
        var assignment = await pair.Journal.AssignWorkerAsync(context.FlowId, context.ExecutionId, incarnation, TestContext.Current.CancellationToken);
        var session = new WorkerJournalSession(new FencedWorkerExecutionJournal(pair.Journal, incarnation, assignment), context.FlowId, context.ExecutionId, Generation);
        await pair.Journal.EnqueueConfirmedAsync("flow-link:orders", Guid.NewGuid(), Batch("input"), TestContext.Current.CancellationToken);
        await pair.Journal.RevokeWorkerAssignmentAsync(context.FlowId, context.ExecutionId, incarnation, assignment, TestContext.Current.CancellationToken);
        var next = await pair.Journal.AssignWorkerAsync(context.FlowId, context.ExecutionId, incarnation, TestContext.Current.CancellationToken);
        var replacement = new WorkerJournalSession(new FencedWorkerExecutionJournal(pair.Journal, incarnation, next), context.FlowId, context.ExecutionId, "generation-2");
        await Assert.ThrowsAsync<FlowDurabilityException>(() => session.ClaimAsync(Generation, "flow-link:orders", context, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => session.StageAsync(Generation, context, "stale", "Started", null, null, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => session.ValidateStageResumeAsync(Generation, new() { FlowId = context.FlowId, ExecutionId = context.ExecutionId, StageId = "fetch:source" }, false, TestContext.Current.CancellationToken));
        Assert.Single((await replacement.ClaimAsync("generation-2", "flow-link:orders", context, TestContext.Current.CancellationToken)).Payloads);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => session.CompleteAsync(Generation, "flow-link:orders", context, true, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => session.PrepareDeliveryIntentAsync(Generation, context, Stage, new() { Deliver = new() { Module = "deliver" } }, Batch("input"), TestContext.Current.CancellationToken));
        var intent = await replacement.PrepareDeliveryIntentAsync("generation-2", context, Stage, new() { Deliver = new() { Module = "deliver" } }, Batch("input"), TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => session.DeliveryStateAsync(Generation, context, Stage, "Succeeded", TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => session.FinishAsync(Generation, context, "Completed", null, TestContext.Current.CancellationToken));
        using (var before = fixture.Factory.CreateDbContext())
        {
            Assert.Equal("Prepared", (await before.Deliveries.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
            Assert.Equal("Claimed", (await before.Messages.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
            Assert.Equal("Running", (await before.Executions.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
        }
        await replacement.DeliveryStateAsync("generation-2", context, Stage, "InFlight", TestContext.Current.CancellationToken);
        await replacement.DeliveryStateAsync("generation-2", context, Stage, "Succeeded", TestContext.Current.CancellationToken);
        await replacement.CompleteAsync("generation-2", "flow-link:orders", context, true, TestContext.Current.CancellationToken);
        await replacement.FinishAsync("generation-2", context, "Completed", null, TestContext.Current.CancellationToken);
        await replacement.RevokeAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => replacement.ClaimAsync("generation-2", "flow-link:orders", context, TestContext.Current.CancellationToken));
        using var db = fixture.Factory.CreateDbContext();
        Assert.Equal("Completed", (await db.Executions.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
        Assert.Equal("Completed", (await db.Messages.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
        Assert.DoesNotContain(await db.ExecutionEvents.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken), row => row.Stage == "stale");
        var delivery = await db.Deliveries.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(intent.Id, delivery.Id);
        Assert.Equal("Succeeded", delivery.State);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task LostSessionWriteAcknowledgementRequiresRestartAndInspection(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context();
        var incarnation = Guid.NewGuid();
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, TestContext.Current.CancellationToken);
        var assignment = await pair.Journal.AssignWorkerAsync(context.FlowId, context.ExecutionId, incarnation, TestContext.Current.CancellationToken);
        var session = new WorkerJournalSession(new FencedWorkerExecutionJournal(pair.Journal, incarnation, assignment), context.FlowId, context.ExecutionId, Generation);
        fixture.CommitFailure.Fail = true;
        await Assert.ThrowsAsync<FlowDurabilityException>(() => session.StageAsync(Generation, context, "fetch:source", "Started", null, null, TestContext.Current.CancellationToken));
        fixture.CommitFailure.Fail = false;
        await session.RevokeAsync();
        var restarted = fixture.Journal();
        var retained = await restarted.Journal.RecoverAsync(TestContext.Current.CancellationToken);
        Assert.Equal((context.FlowId, context.ExecutionId), Assert.Single(retained));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => restarted.Journal.AssignWorkerAsync(context.FlowId, context.ExecutionId, Guid.NewGuid(), TestContext.Current.CancellationToken));
        using var db = fixture.Factory.CreateDbContext();
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "fetch:source").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(assignment, (await db.Executions.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).WorkerAssignment);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task RevocationDrainsAnAdmittedFencedTransaction(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context();
        var incarnation = Guid.NewGuid();
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, TestContext.Current.CancellationToken);
        var assignment = await pair.Journal.AssignWorkerAsync(context.FlowId, context.ExecutionId, incarnation, TestContext.Current.CancellationToken);
        var session = new WorkerJournalSession(new FencedWorkerExecutionJournal(pair.Journal, incarnation, assignment), context.FlowId, context.ExecutionId, Generation);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Failure.OnExecutionEventWrite = async cancellationToken =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
        };
        var write = session.StageAsync(Generation, context, "fetch:source", "Started", null, null, TestContext.Current.CancellationToken);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var drained = session.RevokeAsync();
            Assert.False(drained.IsCompleted);
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.ClaimAsync(Generation, "flow-link:orders", context, TestContext.Current.CancellationToken));
            release.TrySetResult();
            await write.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await drained.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
        finally
        {
            release.TrySetResult();
            fixture.Failure.OnExecutionEventWrite = null;
        }
        using var db = fixture.Factory.CreateDbContext();
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "fetch:source").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(assignment, (await db.Executions.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).WorkerAssignment);
    }

    [Fact]
    public async Task UnfencedSessionCannotUseInboxOperations()
    {
        var session = new WorkerJournalSession(new WorkerJournalSessionTests.BlockingJournal(), "orders", "run-1", Generation);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ClaimAsync(Generation, "flow-link:orders", Context(), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.CompleteAsync(Generation, "flow-link:orders", Context(), true, TestContext.Current.CancellationToken));
    }
}
