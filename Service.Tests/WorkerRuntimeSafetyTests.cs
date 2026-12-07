using Microsoft.EntityFrameworkCore;

namespace Service.Tests;

public sealed class WorkerRuntimeSafetyTests
{
    private const string Stage = "delivery:0:deliver:0";
    private static IntegrationBatch Batch(string value) => new([new("message", BinaryData.FromString(value), "text/plain", new Dictionary<string, string>())]);

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task UncertainDeliveryCannotBeReplayedOrDiscardedByWorker(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = new FlowExecutionContext("orders", "run-1", DateTimeOffset.UtcNow);
        var pipeline = new PipelineDefinition { Id = context.FlowId };
        var retry = new FlowRetryState { FlowId = context.FlowId, ExecutionId = context.ExecutionId, StageId = Stage,
            PipelineSnapshot = pipeline, ExecutionStartedAt = context.StartedAt };
        await pair.Store.UpsertRetryStateAsync(retry, TestContext.Current.CancellationToken);
        await pair.Journal.BeginAsync(pipeline, context, TestContext.Current.CancellationToken);
        var incarnation = Guid.NewGuid();
        var assignment = await pair.Journal.AssignWorkerAsync(context.FlowId, context.ExecutionId, incarnation, TestContext.Current.CancellationToken);
        var action = new DeliveryActionDefinition { RequireConfirmation = true, Deliver = new() { Module = "deliver" } };
        await pair.Journal.PrepareDeliveryIntentForWorkerAsync(context, Stage, action, Batch("input"), incarnation, assignment, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.DeliveryStateForWorkerAsync(context, Stage, "Succeeded", incarnation, assignment, TestContext.Current.CancellationToken));
        await pair.Journal.DeliveryStateForWorkerAsync(context, Stage, "InFlight", incarnation, assignment, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.PrepareDeliveryIntentForWorkerAsync(context, Stage, action, Batch("input"), incarnation, assignment, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => pair.Store.MutateWorkerRetryAsync(context.FlowId, context.ExecutionId, Stage, null, incarnation, assignment, TestContext.Current.CancellationToken));
        var altered = new FlowRetryState { FlowId = context.FlowId, ExecutionId = context.ExecutionId, StageId = Stage,
            PipelineSnapshot = pipeline, ExecutionStartedAt = context.StartedAt, AttemptsMade = 5 };
        await Assert.ThrowsAsync<InvalidOperationException>(() => pair.Store.MutateWorkerRetryAsync(context.FlowId, context.ExecutionId, Stage, altered, incarnation, assignment, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.FinishForWorkerAsync(context, "Completed", null, incarnation, assignment, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.FinishForWorkerAsync(context, "Retrying", null, incarnation, assignment, TestContext.Current.CancellationToken));
        await pair.Journal.DeliveryStateForWorkerAsync(context, Stage, "Unknown", incarnation, assignment, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.DeliveryStateForWorkerAsync(context, Stage, "InFlight", incarnation, assignment, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.DeliveryStateForWorkerAsync(context, Stage, "Succeeded", incarnation, assignment, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => pair.Store.MutateWorkerRetryAsync(context.FlowId, context.ExecutionId, null, null, incarnation, assignment, TestContext.Current.CancellationToken));
        await pair.Journal.FinishForWorkerAsync(context, "Held", null, incarnation, assignment, TestContext.Current.CancellationToken);
        using var db = fixture.Factory.CreateDbContext();
        Assert.Equal("Unknown", (await db.Deliveries.SingleAsync(TestContext.Current.CancellationToken)).State);
        Assert.Equal("Held", (await db.Executions.SingleAsync(TestContext.Current.CancellationToken)).State);
        Assert.Equal(Stage, Assert.Single(pair.Store.GetState().PendingRetries).StageId);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task CompletionRequiresRetriesAndClaimedInputsToBeResolved(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = new FlowExecutionContext("orders", "run-1", DateTimeOffset.UtcNow);
        var pipeline = new PipelineDefinition { Id = context.FlowId };
        var retry = new FlowRetryState { FlowId = context.FlowId, ExecutionId = context.ExecutionId, StageId = "parse:source", PipelineSnapshot = pipeline, ExecutionStartedAt = context.StartedAt };
        await pair.Store.UpsertRetryStateAsync(retry, TestContext.Current.CancellationToken);
        await pair.Journal.BeginAsync(pipeline, context, TestContext.Current.CancellationToken);
        var incarnation = Guid.NewGuid();
        var assignment = await pair.Journal.AssignWorkerAsync(context.FlowId, context.ExecutionId, incarnation, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.FinishForWorkerAsync(context, "Completed", null, incarnation, assignment, TestContext.Current.CancellationToken));
        await pair.Store.MutateWorkerRetryAsync(context.FlowId, context.ExecutionId, retry.StageId, null, incarnation, assignment, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.FinishForWorkerAsync(context, "Retrying", null, incarnation, assignment, TestContext.Current.CancellationToken));
        const string channel = "flow-link:orders";
        await pair.Journal.EnqueueConfirmedAsync(channel, Guid.NewGuid(), Batch("input"), TestContext.Current.CancellationToken);
        await pair.Journal.ClaimForWorkerAsync(channel, context, incarnation, assignment, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.FinishForWorkerAsync(context, "Completed", null, incarnation, assignment, TestContext.Current.CancellationToken));
        await pair.Journal.CompleteForWorkerAsync(context, channel, true, incarnation, assignment, TestContext.Current.CancellationToken);
        await pair.Journal.FinishForWorkerAsync(context, "Completed", null, incarnation, assignment, TestContext.Current.CancellationToken);
        using var db = fixture.Factory.CreateDbContext();
        Assert.Equal("Completed", (await db.Executions.SingleAsync(TestContext.Current.CancellationToken)).State);
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "execution" && row.State == "Completed").ToArrayAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public void WorkerParseRetryRejectsChainedFetches()
    {
        var pipeline = new PipelineDefinition
        {
            Id = "orders", Fetches = [new FetchNodeDefinition { Id = "files", InputParseIds = ["records"] }],
            Parses = [new ParseNodeDefinition { Id = "records", Parse = new() { Module = "json-parse" }, FetchNodeIds = ["files"] }],
            Deliveries = [new DeliveryRouteDefinition()]
        };
        var retry = new FlowRetryState { FlowId = "orders", ExecutionId = "run-1", StageId = "parse:records", PipelineSnapshot = pipeline,
            ResolvedFetchPayloads = new() { ["files"] = [] } };
        Assert.Throws<NotSupportedException>(() => WorkerParseRetryAdmission.Validate(retry));
    }

    [Fact]
    public void RetryContextRestoresReceiptsFailuresResponsesAndCheckpoint()
    {
        var receipt = new FetchProcessingReceipt("receipt", "fetch", new ModuleStepDefinition { Module = "source" }, new() { ["id"] = "one" });
        var pending = new FetchProcessingReceipt("pending", "fetch", new ModuleStepDefinition { Module = "source" }, new());
        var started = DateTimeOffset.UtcNow;
        var state = new FlowRetryState { FlowId = "orders", ExecutionId = "run-1", ExecutionStartedAt = started,
            SourceReceipts = [receipt], DeliveryFailures = ["failed"], Responses = [FlowOrchestrationPayloadSnapshot.Capture(Batch("reply").Payloads[0])],
            CheckpointFlowId = "orders", CheckpointCorrelationKey = "key" };
        var restored = FlowRetryContext.Restore(state, "ORDERS", [pending]);
        Assert.Equal("ORDERS", restored.FlowId);
        Assert.Equal("run-1", restored.ExecutionId);
        Assert.Equal(started, restored.StartedAt);
        Assert.Equal(receipt, Assert.Single(restored.SourceReceipts));
        Assert.Equal(pending, Assert.Single(restored.PendingSourceReceipts));
        Assert.Equal("failed", Assert.Single(restored.DeliveryFailures));
        Assert.Equal("reply", Assert.Single(restored.CapturedResponses).GetText());
        Assert.Equal(("orders", "key"), restored.PendingCheckpointCompletion);
        Assert.Throws<ArgumentException>(() => FlowRetryContext.Restore(state, "invoices", []));
    }
}
