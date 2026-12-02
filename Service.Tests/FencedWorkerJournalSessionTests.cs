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
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, default);
        await pair.Journal.BeginAsync(new() { Id = independent.FlowId }, independent, default);
        var incarnation = Guid.NewGuid();
        var assignment = await pair.Journal.SeedLegacyWorkerAssignmentAsync(context.FlowId, context.ExecutionId, incarnation, default);
        var otherAssignment = await pair.Journal.SeedLegacyWorkerAssignmentAsync(independent.FlowId, independent.ExecutionId, incarnation, default);
        var session = new WorkerJournalSession(new FencedWorkerExecutionJournal(pair.Journal, incarnation, assignment), context.FlowId, context.ExecutionId, Generation);
        var other = new WorkerJournalSession(new FencedWorkerExecutionJournal(pair.Journal, incarnation, otherAssignment), independent.FlowId, independent.ExecutionId, "generation-2");
        var channel = "flow-link:orders";
        await pair.Journal.EnqueueConfirmedAsync(channel, Guid.NewGuid(), Batch("input"), default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.BeginAsync(Generation, new() { Id = context.FlowId }, context, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ClaimAsync("old", channel, context, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ClaimAsync(Generation, channel, independent, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => session.ValidateStageResumeAsync(Generation, new() { FlowId = context.FlowId, ExecutionId = context.ExecutionId, StageId = "fetch:source" }, false, default));
        Assert.Equal("input", Assert.Single((await session.ClaimAsync(Generation, channel, context, default)).Payloads).GetText());
        await session.StageAsync(Generation, context, Stage, "Started", null, null, default);
        var action = new DeliveryActionDefinition { Deliver = new() { Module = "deliver" } };
        var intent = await session.PrepareDeliveryIntentAsync(Generation, context, Stage, action, Batch("input"), default);
        await session.DeliveryStateAsync(Generation, context, Stage, "InFlight", default);
        context.CaptureResponse(Batch("reply"));
        await session.DeliveryStateAsync(Generation, context, Stage, "Succeeded", default);
        var resumed = Context();
        var saved = await session.PrepareDeliveryIntentAsync(Generation, resumed, Stage, action, Batch("input"), default);
        Assert.Equal(intent.Id, saved.Id);
        Assert.Equal("Succeeded", saved.State);
        Assert.Equal("reply", Assert.Single(resumed.CapturedResponses).GetText());
        await session.CompleteAsync(Generation, channel, context, true, default);
        await session.FinishAsync(Generation, context, "Completed", null, default);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => session.StageAsync(Generation, context, "late", "Started", null, null, default));
        await other.StageAsync("generation-2", independent, "fetch:independent", "Started", null, null, default);
        using var db = fixture.Factory.CreateDbContext();
        Assert.Equal("Completed", (await db.Executions.SingleAsync(row => row.ExecutionId == context.ExecutionId)).State);
        Assert.Equal("Running", (await db.Executions.SingleAsync(row => row.ExecutionId == independent.ExecutionId)).State);
        Assert.Equal("Completed", (await db.Messages.SingleAsync()).State);
        Assert.Contains(await db.ExecutionEvents.ToArrayAsync(), row => row.Stage == "fetch:independent");
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task StaleSessionCannotWriteAfterAssignmentReplacement(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context();
        var incarnation = Guid.NewGuid();
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, default);
        var assignment = await pair.Journal.SeedLegacyWorkerAssignmentAsync(context.FlowId, context.ExecutionId, incarnation, default);
        var session = new WorkerJournalSession(new FencedWorkerExecutionJournal(pair.Journal, incarnation, assignment), context.FlowId, context.ExecutionId, Generation);
        await pair.Journal.EnqueueConfirmedAsync("flow-link:orders", Guid.NewGuid(), Batch("input"), default);
        await pair.Journal.ClearLegacyWorkerAssignmentAsync(context.FlowId, context.ExecutionId, incarnation, assignment, default);
        var next = await pair.Journal.SeedLegacyWorkerAssignmentAsync(context.FlowId, context.ExecutionId, incarnation, default);
        var replacement = new WorkerJournalSession(new FencedWorkerExecutionJournal(pair.Journal, incarnation, next), context.FlowId, context.ExecutionId, "generation-2");
        await Assert.ThrowsAsync<FlowDurabilityException>(() => session.ClaimAsync(Generation, "flow-link:orders", context, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => session.StageAsync(Generation, context, "stale", "Started", null, null, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => session.ValidateStageResumeAsync(Generation, new() { FlowId = context.FlowId, ExecutionId = context.ExecutionId, StageId = "fetch:source" }, false, default));
        Assert.Single((await replacement.ClaimAsync("generation-2", "flow-link:orders", context, default)).Payloads);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => session.CompleteAsync(Generation, "flow-link:orders", context, true, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => session.PrepareDeliveryIntentAsync(Generation, context, Stage, new() { Deliver = new() { Module = "deliver" } }, Batch("input"), default));
        var intent = await replacement.PrepareDeliveryIntentAsync("generation-2", context, Stage, new() { Deliver = new() { Module = "deliver" } }, Batch("input"), default);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => session.DeliveryStateAsync(Generation, context, Stage, "Succeeded", default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => session.FinishAsync(Generation, context, "Completed", null, default));
        using (var before = fixture.Factory.CreateDbContext())
        {
            Assert.Equal("Prepared", (await before.Deliveries.SingleAsync()).State);
            Assert.Equal("Claimed", (await before.Messages.SingleAsync()).State);
            Assert.Equal("Running", (await before.Executions.SingleAsync()).State);
        }
        await replacement.DeliveryStateAsync("generation-2", context, Stage, "InFlight", default);
        await replacement.DeliveryStateAsync("generation-2", context, Stage, "Succeeded", default);
        await replacement.CompleteAsync("generation-2", "flow-link:orders", context, true, default);
        await replacement.FinishAsync("generation-2", context, "Completed", null, default);
        await replacement.RevokeAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => replacement.ClaimAsync("generation-2", "flow-link:orders", context, default));
        using var db = fixture.Factory.CreateDbContext();
        Assert.Equal("Completed", (await db.Executions.SingleAsync()).State);
        Assert.Equal("Completed", (await db.Messages.SingleAsync()).State);
        Assert.DoesNotContain(await db.ExecutionEvents.ToArrayAsync(), row => row.Stage == "stale");
        var delivery = await db.Deliveries.SingleAsync();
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
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, default);
        var assignment = await pair.Journal.SeedLegacyWorkerAssignmentAsync(context.FlowId, context.ExecutionId, incarnation, default);
        var session = new WorkerJournalSession(new FencedWorkerExecutionJournal(pair.Journal, incarnation, assignment), context.FlowId, context.ExecutionId, Generation);
        fixture.CommitFailure.Fail = true;
        await Assert.ThrowsAsync<FlowDurabilityException>(() => session.StageAsync(Generation, context, "fetch:source", "Started", null, null, default));
        fixture.CommitFailure.Fail = false;
        await session.RevokeAsync();
        var restarted = fixture.Journal();
        var retained = await restarted.Journal.RecoverAsync(default);
        Assert.Equal((context.FlowId, context.ExecutionId), Assert.Single(retained));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => restarted.Journal.SeedLegacyWorkerAssignmentAsync(context.FlowId, context.ExecutionId, Guid.NewGuid(), default));
        using var db = fixture.Factory.CreateDbContext();
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "fetch:source").ToArrayAsync());
        Assert.Equal(assignment, (await db.Executions.SingleAsync()).WorkerAssignment);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task RevocationDrainsAnAdmittedFencedTransaction(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context();
        var incarnation = Guid.NewGuid();
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, default);
        var assignment = await pair.Journal.SeedLegacyWorkerAssignmentAsync(context.FlowId, context.ExecutionId, incarnation, default);
        var session = new WorkerJournalSession(new FencedWorkerExecutionJournal(pair.Journal, incarnation, assignment), context.FlowId, context.ExecutionId, Generation);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Failure.OnExecutionEventWrite = async cancellationToken =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
        };
        var write = session.StageAsync(Generation, context, "fetch:source", "Started", null, null, default);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var drained = session.RevokeAsync();
            Assert.False(drained.IsCompleted);
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.ClaimAsync(Generation, "flow-link:orders", context, default));
            release.TrySetResult();
            await write.WaitAsync(TimeSpan.FromSeconds(5));
            await drained.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            release.TrySetResult();
            fixture.Failure.OnExecutionEventWrite = null;
        }
        using var db = fixture.Factory.CreateDbContext();
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "fetch:source").ToArrayAsync());
        Assert.Equal(assignment, (await db.Executions.SingleAsync()).WorkerAssignment);
    }

    public static IEnumerable<object[]> PrototypeDefinitionCases()
    {
        foreach (var provider in WorkspacePersistenceTests.Providers())
        {
            yield return [provider[0], false];
            yield return [provider[0], true];
        }
    }

    [Theory]
    [MemberData(nameof(PrototypeDefinitionCases))]
    public async Task PrototypeDefinitionRequiresCurrentAssignmentAndFreshMatchingExecution(string provider, bool encrypted)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal(encrypted: encrypted);
        var context = Context();
        var definition = new PipelineDefinition
        {
            Id = context.FlowId,
            Fetches = [new() { Id = "source", Fetch = new() { Module = "fetch", Settings = new() { ["value"] = "original" } } }]
        };
        await pair.Journal.BeginAsync(definition, context, default);
        var incarnation = Guid.NewGuid();
        var assignment = await pair.Journal.SeedLegacyWorkerAssignmentAsync(context.FlowId, context.ExecutionId, incarnation, default);
        var session = new WorkerJournalSession(new FencedWorkerExecutionJournal(pair.Journal, incarnation, assignment), context.FlowId, context.ExecutionId, Generation);
        await session.ValidatePrototypeDefinitionAsync(Generation, definition, context, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ValidatePrototypeDefinitionAsync("old", definition, context, default));
        definition.Fetches[0].Fetch.Settings["value"] = "changed secret";
        var mismatch = await Assert.ThrowsAsync<FlowDurabilityException>(() => session.ValidatePrototypeDefinitionAsync(Generation, definition, context, default));
        Assert.DoesNotContain("changed secret", mismatch.Message);
        definition.Fetches[0].Fetch.Settings["value"] = "original";
        var wrongStart = new FlowExecutionContext(context.FlowId, context.ExecutionId, context.StartedAt.AddSeconds(1));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => session.ValidatePrototypeDefinitionAsync(Generation, definition, wrongStart, default));
        await session.StageAsync(Generation, context, "fetch:source", "Started", null, null, default);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => session.ValidatePrototypeDefinitionAsync(Generation, definition, context, default));
        await pair.Journal.ClearLegacyWorkerAssignmentAsync(context.FlowId, context.ExecutionId, incarnation, assignment, default);
        var next = await pair.Journal.SeedLegacyWorkerAssignmentAsync(context.FlowId, context.ExecutionId, incarnation, default);
        var replacement = new WorkerJournalSession(new FencedWorkerExecutionJournal(pair.Journal, incarnation, next), context.FlowId, context.ExecutionId, "next");
        await Assert.ThrowsAsync<FlowDurabilityException>(() => session.ValidatePrototypeDefinitionAsync(Generation, definition, context, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => replacement.ValidatePrototypeDefinitionAsync("next", definition, context, default));
        await replacement.RevokeAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => replacement.ValidatePrototypeDefinitionAsync("next", definition, context, default));
        using var db = fixture.Factory.CreateDbContext();
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "fetch:source").ToArrayAsync());
        Assert.Equal(next, (await db.Executions.SingleAsync()).WorkerAssignment);
    }

    public static IEnumerable<object[]> PrototypeHistoryCases()
    {
        foreach (var provider in WorkspacePersistenceTests.Providers())
            foreach (var history in new[] { "restarted", "missing", "unexpected" })
                yield return [provider[0], history];
    }

    [Theory]
    [MemberData(nameof(PrototypeHistoryCases))]
    public async Task PrototypeDefinitionRejectsPriorOrMissingHistoryWithoutStageCursor(string provider, string history)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context();
        var definition = new PipelineDefinition { Id = context.FlowId };
        await pair.Journal.BeginAsync(definition, context, default);
        if (history == "restarted")
        {
            await pair.Journal.FinishAsync(context, "Retrying", null, default);
            context = new(context.FlowId, context.ExecutionId, context.StartedAt);
            await pair.Journal.BeginAsync(definition, context, default);
        }
        else
        {
            using var setupDb = fixture.Factory.CreateDbContext();
            var row = await setupDb.ExecutionEvents.SingleAsync();
            if (history == "missing") setupDb.ExecutionEvents.Remove(row);
            else row.Stage = "fetch:earlier";
            await setupDb.SaveChangesAsync();
        }
        var incarnation = Guid.NewGuid();
        var assignment = await pair.Journal.SeedLegacyWorkerAssignmentAsync(context.FlowId, context.ExecutionId, incarnation, default);
        var session = new WorkerJournalSession(new FencedWorkerExecutionJournal(pair.Journal, incarnation, assignment), context.FlowId, context.ExecutionId, Generation);
        var error = await Assert.ThrowsAsync<FlowDurabilityException>(() => session.ValidatePrototypeDefinitionAsync(Generation, definition, context, default));
        Assert.Contains("prior or missing history", error.Message);
        using var db = fixture.Factory.CreateDbContext();
        Assert.Equal(history == "restarted" ? 3 : history == "missing" ? 0 : 1, await db.ExecutionEvents.CountAsync());
        Assert.Equal(assignment, (await db.Executions.SingleAsync()).WorkerAssignment);
    }

    [Fact]
    public async Task UnfencedSessionCannotUseInboxOperations()
    {
        var session = new WorkerJournalSession(new WorkerJournalSessionTests.BlockingJournal(), "orders", "run-1", Generation);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ClaimAsync(Generation, "flow-link:orders", Context(), default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.CompleteAsync(Generation, "flow-link:orders", Context(), true, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ValidatePrototypeDefinitionAsync(Generation, new() { Id = "orders" }, Context(), default));
    }
}
