using Microsoft.EntityFrameworkCore;

namespace Service.Tests;

public sealed class WorkerJournalSessionTests
{
    private static FlowExecutionContext Context(string flow = "orders", string execution = "run-1") => new(flow, execution, DateTimeOffset.UtcNow);
    private static IntegrationBatch Batch(string value) => new([new("message", BinaryData.FromString(value), "text/plain", new Dictionary<string, string>())]);

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task JournalRequestsRejectOtherFlowsExecutionsGenerationsAndPipelines(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var session = new WorkerJournalSession(pair.Journal, "orders", "run-1", "generation-1");
        var context = Context();
        var flow = new PipelineDefinition { Id = "orders" };
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.BeginAsync("old-generation", flow, context, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.BeginAsync("generation-1", new() { Id = "invoices" }, context, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.BeginAsync("generation-1", flow, Context("invoices"), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.BeginAsync("generation-1", flow, Context(execution: "run-2"), TestContext.Current.CancellationToken));
        using (var before = fixture.Factory.CreateDbContext()) Assert.Empty(before.Executions);
        await session.BeginAsync("generation-1", new() { Id = "ORDERS" }, Context("ORDERS", "RUN-1"), TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.FinishAsync("generation-1", Context(execution: "run-2"), "Completed", null, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.StageAsync("generation-1", Context("invoices"), "fetch:a", "Started", null, null, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ValidateStageResumeAsync("generation-1", new() { FlowId = "orders", ExecutionId = "run-2" }, false, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.PrepareDeliveryIntentAsync("old-generation", context, "delivery:0:deliver:0", new() { Deliver = new() { Module = "deliver" } }, Batch("input"), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.DeliveryStateAsync("old-generation", context, "delivery:0:deliver:0", "Succeeded", TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.IsBlockedAsync("generation-1", "invoices", "run-1", TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.EnsureAvailableAsync("old-generation", "orders", "run-1", TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.IsBlockedAsync("generation-1", new string('x', 257), "run-1", TestContext.Current.CancellationToken));
        await session.EnsureAvailableAsync("generation-1", "orders", "run-1", TestContext.Current.CancellationToken);
        using var db = fixture.Factory.CreateDbContext();
        Assert.Equal("Running", (await db.Executions.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
        Assert.Equal(1, await db.ExecutionEvents.CountAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(db.Deliveries);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task AuthorizedJournalRequestsPreserveDeliveryResponsesAndRevocationBlocksWrites(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var session = new WorkerJournalSession(pair.Journal, "orders", "run-1", "generation-1");
        var context = Context();
        var action = new DeliveryActionDefinition { Deliver = new() { Module = "deliver" } };
        var input = Batch("input");
        await session.BeginAsync("generation-1", new() { Id = "orders" }, context, TestContext.Current.CancellationToken);
        await session.StageAsync("generation-1", context, "delivery:0:deliver:0", "Started", input, null, TestContext.Current.CancellationToken);
        var prepared = await session.PrepareDeliveryIntentAsync("generation-1", context, "delivery:0:deliver:0", action, input, TestContext.Current.CancellationToken);
        await session.DeliveryStateAsync("generation-1", context, "delivery:0:deliver:0", "InFlight", TestContext.Current.CancellationToken);
        context.CaptureResponse(Batch("reply"));
        await session.DeliveryStateAsync("generation-1", context, "delivery:0:deliver:0", "Succeeded", TestContext.Current.CancellationToken);
        var resumed = Context();
        var succeeded = await session.PrepareDeliveryIntentAsync("generation-1", resumed, "delivery:0:deliver:0", action, input, TestContext.Current.CancellationToken);
        Assert.Equal(prepared.Id, succeeded.Id);
        Assert.Equal("Succeeded", succeeded.State);
        Assert.Equal("reply", Assert.Single(resumed.CapturedResponses).GetText());
        await session.RevokeAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.FinishAsync("generation-1", context, "Completed", null, TestContext.Current.CancellationToken));
        using var db = fixture.Factory.CreateDbContext();
        Assert.Equal("Running", (await db.Executions.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
        Assert.Equal("Succeeded", (await db.Deliveries.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
    }

    [Fact]
    public async Task RevocationWaitsForAdmittedCallAndRejectsNewCallsWithoutBlockingIndependentSession()
    {
        var journal = new BlockingJournal();
        var session = new WorkerJournalSession(journal, "orders", "run-1", "generation-1");
        var independent = new WorkerJournalSession(journal, "invoices", "run-2", "generation-2");
        var started = session.BeginAsync("generation-1", new() { Id = "orders" }, Context(), TestContext.Current.CancellationToken);
        await journal.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.IsBlockedAsync("generation-1", "orders", "run-1", TestContext.Current.CancellationToken));
        var drained = session.RevokeAsync();
        Assert.False(drained.IsCompleted);
        Assert.Same(drained, session.RevokeAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.IsBlockedAsync("generation-1", "orders", "run-1", TestContext.Current.CancellationToken));
        Assert.False(await independent.IsBlockedAsync("generation-2", "invoices", "run-2", TestContext.Current.CancellationToken));
        journal.Release.SetResult();
        await started.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await drained.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(1, journal.BeginCalls);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.BeginAsync("generation-1", new() { Id = "orders" }, Context(), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CancelledRequestIsNotAdmitted()
    {
        var journal = new BlockingJournal();
        var session = new WorkerJournalSession(journal, "orders", "run-1", "generation-1");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.BeginAsync("generation-1", new() { Id = "orders" }, Context(), cancellation.Token));
        Assert.Equal(0, journal.BeginCalls);
        Assert.True(session.RevokeAsync().IsCompletedSuccessfully);
    }

    [Fact]
    public async Task FailedAdmittedCallStillDrainsAndIsNotRetried()
    {
        var journal = new BlockingJournal { Fail = true };
        var session = new WorkerJournalSession(journal, "orders", "run-1", "generation-1");
        var started = session.BeginAsync("generation-1", new() { Id = "orders" }, Context(), TestContext.Current.CancellationToken);
        await journal.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var drained = session.RevokeAsync();
        journal.Release.SetResult();
        await Assert.ThrowsAsync<IOException>(() => started);
        await drained.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(1, journal.BeginCalls);
    }

    internal sealed class BlockingJournal : IWorkerExecutionJournal
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Func<CancellationToken, Task>? Verify { get; init; }
        public bool Fail { get; init; }
        public int BeginCalls { get; private set; }
        public Task VerifyRunningExecutionAsync(string flowId, string executionId, CancellationToken cancellationToken)
            => Verify?.Invoke(cancellationToken) ?? Task.CompletedTask;
        public void EnsureAvailable() { }
        public Task<bool> IsBlockedAsync(string flowId, CancellationToken cancellationToken) => Task.FromResult(false);
        public async Task BeginAsync(PipelineDefinition pipeline, FlowExecutionContext context, CancellationToken cancellationToken)
        {
            BeginCalls++;
            Started.SetResult();
            await Release.Task;
            if (Fail) throw new IOException("Simulated lost result.");
        }
        public Task FinishAsync(FlowExecutionContext context, string state, string? detail, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task StageAsync(FlowExecutionContext context, string stage, string state, IntegrationBatch? batch, string? detail, CancellationToken cancellationToken, bool replaySafe = false) => throw new NotSupportedException();
        public Task ValidateStageResumeAsync(FlowRetryState retry, bool replaySafeAvailable, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<FlowDeliveryIntent> PrepareDeliveryIntentAsync(FlowExecutionContext context, string stage, DeliveryActionDefinition action, IntegrationBatch batch, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task DeliveryStateAsync(FlowExecutionContext context, string stage, string state, CancellationToken cancellationToken, int responseStart = 0) => throw new NotSupportedException();
    }
}
