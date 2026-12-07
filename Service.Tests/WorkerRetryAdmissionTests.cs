using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Service.Tests;

public sealed class WorkerRetryAdmissionTests
{
    private static WorkerSupervisorOptions Options() => new(2, 8, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2));

    private static async Task<(RuntimeConfigurationStore Store, FlowJournal Journal, FlowExecutionContext Context, FlowRetryState Retry)> PrepareAsync(WorkspacePersistenceTests.DatabaseFixture fixture, bool replaySafe = false, string stageState = "Failed", bool encrypted = false)
    {
        var pair = fixture.Journal(encrypted: encrypted);
        var context = new FlowExecutionContext("orders", "run-1", DateTimeOffset.UtcNow);
        var pipeline = new PipelineDefinition { Id = context.FlowId, Enabled = true };
        var retry = new FlowRetryState { FlowId = context.FlowId, ExecutionId = context.ExecutionId, StageId = "parse:source",
            ExecutionStartedAt = context.StartedAt, PipelineSnapshot = pipeline, ReplaySafeStage = replaySafe, AttemptsMade = 1 };
        await pair.Journal.BeginAsync(pipeline, context, TestContext.Current.CancellationToken);
        await pair.Journal.StageAsync(context, retry.StageId, stageState, null, null, TestContext.Current.CancellationToken, replaySafe);
        await pair.Store.UpsertRetryStateAsync(retry, TestContext.Current.CancellationToken);
        await pair.Journal.FinishAsync(context, "Retrying", null, TestContext.Current.CancellationToken);
        return (pair.Store, pair.Journal, context, retry);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task ResumptionValidatesSavedContinuationAndFencesAtomically(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var prepared = await PrepareAsync(fixture);
        var incarnation = Guid.NewGuid();
        var stale = new FlowRetryState { FlowId = prepared.Retry.FlowId, ExecutionId = prepared.Retry.ExecutionId,
            StageId = prepared.Retry.StageId, ExecutionStartedAt = prepared.Retry.ExecutionStartedAt,
            PipelineSnapshot = prepared.Retry.PipelineSnapshot, AttemptsMade = 2 };
        await Assert.ThrowsAsync<FlowDurabilityException>(() => prepared.Journal.ResumeAndAssignWorkerAsync(stale, false, incarnation, TestContext.Current.CancellationToken));
        var assignment = await prepared.Journal.ResumeAndAssignWorkerAsync(prepared.Retry, false, incarnation, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => prepared.Journal.ResumeAndAssignWorkerAsync(prepared.Retry, false, Guid.NewGuid(), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => prepared.Journal.StageAsync(prepared.Context, "parse:source", "Started", null, null, TestContext.Current.CancellationToken));
        await prepared.Journal.StageForWorkerAsync(prepared.Context, "parse:source", "Started", null, null, incarnation, assignment, TestContext.Current.CancellationToken);
        using var db = fixture.Factory.CreateDbContext();
        var execution = Assert.Single(await db.Executions.ToArrayAsync(TestContext.Current.CancellationToken));
        Assert.Equal("Running", execution.State);
        Assert.Equal(incarnation, execution.WorkerIncarnation);
        Assert.Equal(assignment, execution.WorkerAssignment);
        Assert.Single(await db.Retries.ToArrayAsync(TestContext.Current.CancellationToken));
        Assert.Equal(2, await db.ExecutionEvents.CountAsync(row => row.Stage == "execution" && row.State == "Running", TestContext.Current.CancellationToken));
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task EncryptedContinuationCanBeAdmitted(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var prepared = await PrepareAsync(fixture, encrypted: true);
        var incarnation = Guid.NewGuid();
        var assignment = await prepared.Journal.ResumeAndAssignWorkerAsync(prepared.Retry, false, incarnation, TestContext.Current.CancellationToken);
        using var db = fixture.Factory.CreateDbContext();
        var execution = Assert.Single(await db.Executions.ToArrayAsync(TestContext.Current.CancellationToken));
        Assert.Equal(incarnation, execution.WorkerIncarnation);
        Assert.Equal(assignment, execution.WorkerAssignment);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task FailedWriteRollsBackResumeAndConcurrentAttemptsAdmitOnlyOne(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var prepared = await PrepareAsync(fixture);
        fixture.Failure.OnExecutionEventWrite = _ => Task.FromException(new IOException("Simulated execution write failure."));
        try
        {
            await Assert.ThrowsAsync<FlowDurabilityException>(() => prepared.Journal.ResumeAndAssignWorkerAsync(prepared.Retry, false, Guid.NewGuid(), TestContext.Current.CancellationToken));
        }
        finally { fixture.Failure.OnExecutionEventWrite = null; }
        using (var db = fixture.Factory.CreateDbContext())
        {
            var execution = Assert.Single(await db.Executions.ToArrayAsync(TestContext.Current.CancellationToken));
            Assert.Equal("Retrying", execution.State);
            Assert.Null(execution.WorkerAssignment);
            Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "execution" && row.State == "Running").ToArrayAsync(TestContext.Current.CancellationToken));
        }
        async Task<bool> TryResume()
        {
            try
            {
                await prepared.Journal.ResumeAndAssignWorkerAsync(prepared.Retry, false, Guid.NewGuid(), TestContext.Current.CancellationToken);
                return true;
            }
            catch (FlowDurabilityException exception)
            {
                Assert.Contains("worker assignment", exception.Message);
                return false;
            }
        }
        Assert.Single(await Task.WhenAll(TryResume(), TryResume()), admitted => admitted);
        using var after = fixture.Factory.CreateDbContext();
        Assert.Equal(2, await after.ExecutionEvents.CountAsync(row => row.Stage == "execution" && row.State == "Running", TestContext.Current.CancellationToken));
        Assert.NotNull((await after.Executions.SingleAsync(TestContext.Current.CancellationToken)).WorkerAssignment);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task UnsafeInterruptedStageAndMissingReplayCapabilityAreRejected(string provider)
    {
        using (var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider))
        {
            var prepared = await PrepareAsync(fixture, stageState: "Started");
            await Assert.ThrowsAsync<FlowDurabilityException>(() => prepared.Journal.ResumeAndAssignWorkerAsync(prepared.Retry, false, Guid.NewGuid(), TestContext.Current.CancellationToken));
            using var db = fixture.Factory.CreateDbContext();
            var execution = Assert.Single(await db.Executions.ToArrayAsync(TestContext.Current.CancellationToken));
            Assert.Equal("Retrying", execution.State);
            Assert.Null(execution.WorkerAssignment);
        }
        using (var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider))
        {
            var prepared = await PrepareAsync(fixture, replaySafe: true, stageState: "Started");
            await Assert.ThrowsAsync<FlowDurabilityException>(() => prepared.Journal.ResumeAndAssignWorkerAsync(prepared.Retry, false, Guid.NewGuid(), TestContext.Current.CancellationToken));
            var assignment = await prepared.Journal.ResumeAndAssignWorkerAsync(prepared.Retry, true, Guid.NewGuid(), TestContext.Current.CancellationToken);
            Assert.NotEqual(Guid.Empty, assignment);
        }
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task MissingContinuationAndUncertainDeliveryCannotResume(string provider)
    {
        using (var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider))
        {
            var prepared = await PrepareAsync(fixture);
            await prepared.Store.DeleteRetryStateAsync(prepared.Retry.FlowId, prepared.Retry.ExecutionId, prepared.Retry.StageId, TestContext.Current.CancellationToken);
            await Assert.ThrowsAsync<FlowDurabilityException>(() => prepared.Journal.ResumeAndAssignWorkerAsync(prepared.Retry, false, Guid.NewGuid(), TestContext.Current.CancellationToken));
        }
        using (var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider))
        {
            var prepared = await PrepareAsync(fixture);
            var batch = new IntegrationBatch([new("item", BinaryData.FromString("input"), "text/plain", new Dictionary<string, string>())]);
            const string stage = "delivery:0:deliver:0";
            await prepared.Journal.PrepareDeliveryIntentAsync(prepared.Context, stage, new() { Deliver = new() { Module = "deliver" } }, batch, TestContext.Current.CancellationToken);
            await prepared.Journal.DeliveryStateAsync(prepared.Context, stage, "InFlight", TestContext.Current.CancellationToken);
            await Assert.ThrowsAsync<FlowDurabilityException>(() => prepared.Journal.ResumeAndAssignWorkerAsync(prepared.Retry, false, Guid.NewGuid(), TestContext.Current.CancellationToken));
            using var db = fixture.Factory.CreateDbContext();
            Assert.Equal("InFlight", (await db.Deliveries.SingleAsync(TestContext.Current.CancellationToken)).State);
            Assert.Null((await db.Executions.SingleAsync(TestContext.Current.CancellationToken)).WorkerAssignment);
        }
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task HeldInputAndChangedPinnedDefinitionCannotResume(string provider)
    {
        using (var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider))
        {
            var prepared = await PrepareAsync(fixture);
            var batch = new IntegrationBatch([new("item", BinaryData.FromString("input"), "text/plain", new Dictionary<string, string>())]);
            await prepared.Journal.BeginAsync(prepared.Retry.PipelineSnapshot!, prepared.Context, TestContext.Current.CancellationToken);
            await prepared.Journal.EnqueueConfirmedAsync("flow-link:orders", Guid.NewGuid(), batch, TestContext.Current.CancellationToken);
            await prepared.Journal.ClaimAsync("flow-link:orders", prepared.Context, TestContext.Current.CancellationToken);
            await prepared.Journal.RecoverInterruptedExecutionAsync(prepared.Context.FlowId, prepared.Context.ExecutionId, TestContext.Current.CancellationToken);
            var error = await Assert.ThrowsAsync<FlowDurabilityException>(() => prepared.Journal.ResumeAndAssignWorkerAsync(prepared.Retry, false, Guid.NewGuid(), TestContext.Current.CancellationToken));
            Assert.Contains("held input", error.Message);
            using var db = fixture.Factory.CreateDbContext();
            Assert.Equal("Retrying", (await db.Executions.SingleAsync(TestContext.Current.CancellationToken)).State);
            Assert.Equal("Held", (await db.Messages.SingleAsync(TestContext.Current.CancellationToken)).State);
        }
        using (var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider))
        {
            var prepared = await PrepareAsync(fixture);
            var changed = new FlowRetryState { FlowId = prepared.Retry.FlowId, ExecutionId = prepared.Retry.ExecutionId,
                StageId = prepared.Retry.StageId, ExecutionStartedAt = prepared.Retry.ExecutionStartedAt,
                PipelineSnapshot = new() { Id = prepared.Retry.FlowId, Enabled = false }, AttemptsMade = 1 };
            await prepared.Store.UpsertRetryStateAsync(changed, TestContext.Current.CancellationToken);
            var error = await Assert.ThrowsAsync<FlowDurabilityException>(() => prepared.Journal.ResumeAndAssignWorkerAsync(changed, false, Guid.NewGuid(), TestContext.Current.CancellationToken));
            Assert.Contains("pinned definition", error.Message);
            using var db = fixture.Factory.CreateDbContext();
            Assert.Null((await db.Executions.SingleAsync(TestContext.Current.CancellationToken)).WorkerAssignment);
        }
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task LostResumeCommitHoldsSupervisorAndPersistedAssignment(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var prepared = await PrepareAsync(fixture);
        var worker = new FakeWorker();
        var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            (_, _) => Task.FromResult<IWorkerProcess>(worker));
        var status = await supervisor.EnsureStartedAsync(prepared.Context.FlowId, TestContext.Current.CancellationToken);
        fixture.CommitFailure.Fail = true;
        try
        {
            await Assert.ThrowsAsync<FlowDurabilityException>(() => supervisor.ResumeFencedExecutionAsync(prepared.Context.FlowId,
                status.Generation!, prepared.Retry, false, prepared.Journal, TestContext.Current.CancellationToken));
        }
        finally { fixture.CommitFailure.Fail = false; }
        Assert.Equal("Held", Assert.Single(supervisor.GetStatuses()).State);
        await Assert.ThrowsAsync<WorkerCleanupException>(() => supervisor.StopAsync(prepared.Context.FlowId, TestContext.Current.CancellationToken));
        Assert.True(worker.HasExited);
        using var db = fixture.Factory.CreateDbContext();
        var execution = Assert.Single(await db.Executions.ToArrayAsync(TestContext.Current.CancellationToken));
        Assert.Equal("Running", execution.State);
        Assert.NotNull(execution.WorkerAssignment);
        Assert.Single(await db.Retries.ToArrayAsync(TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await supervisor.DisposeAsync());
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task WorkerExitAfterResumeCommitRecoversWithoutDiscardingContinuation(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var prepared = await PrepareAsync(fixture);
        var worker = new FakeWorker();
        await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            (_, _) => Task.FromResult<IWorkerProcess>(worker));
        var status = await supervisor.EnsureStartedAsync(prepared.Context.FlowId, TestContext.Current.CancellationToken);
        fixture.CommitFailure.OnCommitted = worker.Exit;
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.ResumeFencedExecutionAsync(prepared.Context.FlowId,
                status.Generation!, prepared.Retry, false, prepared.Journal, TestContext.Current.CancellationToken));
        }
        finally { fixture.CommitFailure.OnCommitted = null; }
        Assert.True(worker.HasExited);
        Assert.Equal("Backoff", Assert.Single(supervisor.GetStatuses()).State);
        using var db = fixture.Factory.CreateDbContext();
        var execution = Assert.Single(await db.Executions.ToArrayAsync(TestContext.Current.CancellationToken));
        Assert.Equal("Retrying", execution.State);
        Assert.Null(execution.WorkerAssignment);
        Assert.Single(await db.Retries.ToArrayAsync(TestContext.Current.CancellationToken));
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "recovery").ToArrayAsync(TestContext.Current.CancellationToken));
    }

    private sealed class FakeWorker : IWorkerProcess
    {
        public int ProcessId => 1;
        public string Generation { get; } = Guid.NewGuid().ToString("N");
        public bool HasExited { get; private set; }
        public void Exit() => HasExited = true;
        public Task PingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(TimeSpan timeout, CancellationToken cancellationToken) => Task.CompletedTask;
        public ValueTask DisposeAsync() { HasExited = true; return ValueTask.CompletedTask; }
    }
}
