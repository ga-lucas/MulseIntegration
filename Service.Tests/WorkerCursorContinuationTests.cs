using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;

namespace Service.Tests;

public sealed class WorkerCursorContinuationTests
{
    public static IEnumerable<object[]> Cases()
    {
        foreach (var encrypted in new[] { false, true })
            foreach (var mode in new[] { "prepared", "ordinal", "succeeded", "unknown", "payload-mismatch", "definition-mismatch", "unsupported", "legacy-comparer", "concurrent", "concurrent-update", "cancelled", "cancel-inflight", "failed-effect", "lost-ack", "cancel-after-commit", "completion-lost-ack", "completion-cancel", "completion-rollback" })
                yield return [encrypted, mode];
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task ResumesOnlySafeSavedDeliveryAndCompletesAtomically(bool encrypted, string mode)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture("Sqlite");
        var pair = fixture.Journal(encrypted: encrypted);
        var marker = Path.Combine(fixture.DirectoryPath, "cursor-effect");
        var step = new ModuleStepDefinition { Module = "test-worker-marker-deliver", Settings = new(mode == "ordinal" ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase) { ["marker"] = marker } };
        if (mode == "failed-effect") step.Settings["mode"] = "fail-after-write";
        if (mode == "prepared") step.Settings["mode"] = "verify-case";
        if (mode == "ordinal") step.Settings["mode"] = "verify-ordinal";
        var signalName = "mulse-cursor-" + Guid.NewGuid().ToString("N");
        if (mode == "cancel-inflight") { step.Settings["mode"] = "tracked"; step.Settings["signal"] = signalName; }
        var pipeline = new PipelineDefinition
        {
            Id = "cursor-orders",
            Fetches = [new() { Id = "source", Fetch = new() { Module = "test-context-fetch" } }],
            Parses = [new() { Id = "records", FetchNodeIds = ["source"], Parse = new() { Module = "json-parse" } }],
            Deliveries = [new() { Render = new() { Module = "unused-render" }, Delivers = [new() { Deliver = step }] }]
        };
        var context = new FlowExecutionContext(pipeline.Id, Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow);
        const string stage = "delivery:0:deliver:0";
        var input = new IntegrationBatch([new("output.txt", BinaryData.FromString("saved rendered payload"), "text/plain", new Dictionary<string, string> { ["sourceId"] = "records" })]);
        var retry = new FlowRetryState
        {
            FlowId = context.FlowId, ExecutionId = context.ExecutionId, ExecutionStartedAt = context.StartedAt,
            PipelineSnapshot = mode == "definition-mismatch" ? new PipelineDefinition { Id = context.FlowId } : pipeline,
            StageId = stage, AttemptsMade = 1, DeliverySettingsCaseInsensitive = mode == "legacy-comparer" ? null : mode != "ordinal",
            InputPayloads = mode == "payload-mismatch"
                ? [FlowOrchestrationPayloadSnapshot.Capture(new("other", BinaryData.FromString("different"), "text/plain", new Dictionary<string, string>()))]
                : input.Payloads.Select(FlowOrchestrationPayloadSnapshot.Capture).ToList(),
            DeliveryFailures = mode == "unsupported" ? ["prior failure"] : []
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        await pair.Journal.BeginAsync(pipeline, context, timeout.Token);
        using (FlowJournal.EnterLocalOwnerScope(context))
            await pair.Store.UpsertRetryStateAsync(retry, timeout.Token);
        await pair.Journal.StageAsync(context, stage, "Started", null, null, timeout.Token);
        await pair.Journal.PrepareDeliveryIntentAsync(context, stage, pipeline.Deliveries[0].Delivers[0], input, timeout.Token);
        if (mode is "unknown" or "succeeded")
        {
            await pair.Journal.DeliveryStateAsync(context, stage, mode == "unknown" ? "Unknown" : "Succeeded", timeout.Token);
            if (mode == "succeeded") await pair.Journal.StageAsync(context, stage, "Succeeded", null, null, timeout.Token);
        }
        var incarnation = Guid.NewGuid();
        // This synthetic historical assignment does not establish a safe production handoff.
        var assignment = await pair.Journal.SeedLegacyWorkerAssignmentAsync(context.FlowId, context.ExecutionId, incarnation, timeout.Token);
        var dotnet = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        await using var worker = await WorkerProcess.StartAsync(context.FlowId, dotnet, typeof(Mulse.FlowWorker.Program).Assembly.Location, TimeSpan.FromSeconds(10), timeout.Token);
        var session = new WorkerJournalSession(new FencedWorkerExecutionJournal(pair.Journal, incarnation, assignment), context.FlowId, context.ExecutionId, worker.Generation);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var server = new WorkerJournalRpcServer(session, token);
        await worker.ConnectFencedJournalAsync(context.ExecutionId, token, server.ServeAsync,
            (definition, execution, ct) => session.ValidatePrototypeDefinitionAsync(worker.Generation, definition, execution, ct),
            (flow, execution, validate, ct) => session.LoadPrototypeDeliveryContinuationAsync(worker.Generation, flow, execution, validate, ct),
            async (saved, ct) =>
            {
                if (mode == "completion-lost-ack") fixture.CommitFailure.Fail = true;
                if (mode == "completion-rollback") fixture.Failure.OnRetryWrite = () => throw new IOException("Simulated retry deletion failure.");
                if (mode == "prepared")
                {
                    await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.CompletePrototypeDeliveryContinuationAsync(saved, incarnation, Guid.NewGuid(), ct));
                    var changed = new FlowRetryState { FlowId = saved.FlowId, ExecutionId = saved.ExecutionId, StageId = saved.StageId, AttemptsMade = saved.AttemptsMade + 1 };
                    await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.CompletePrototypeDeliveryContinuationAsync(changed, incarnation, assignment, ct));
                }
                if (mode == "completion-cancel")
                {
                    using var cancelled = new CancellationTokenSource();
                    cancelled.Cancel();
                    await session.CompletePrototypeDeliveryContinuationAsync(worker.Generation, saved, cancelled.Token);
                }
                else await session.CompletePrototypeDeliveryContinuationAsync(worker.Generation, saved, ct);
            }, timeout.Token);
        const string testPackage = "Service.WorkerTestHost";
        const string generation = "cursor-test";
        await worker.LoadParsePackageAsync(testPackage, generation, typeof(Service.WorkerTestHost.ContextTestInstaller).Assembly.Location, timeout.Token);
        var packages = new WorkerPrototypePackages(new(testPackage, generation), new(testPackage, generation), new(testPackage, generation));
        var stale = mode == "prepared" ? fixture.Journal(encrypted: encrypted) : default;
        Task Run(CancellationToken ct) => WorkerFlowPrototype.ContinueDeliveryAsync(worker, context.FlowId, context.ExecutionId, packages, ct);

        if (mode is "lost-ack" or "cancel-after-commit")
        {
            using var interrupted = new CancellationTokenSource();
            if (mode == "lost-ack") fixture.CommitFailure.Fail = true;
            else fixture.CommitFailure.OnCommitted = interrupted.Cancel;
            if (mode == "lost-ack") await Assert.ThrowsAsync<FlowDurabilityException>(() => Run(timeout.Token));
            else await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(interrupted.Token));
            fixture.CommitFailure.Fail = false;
            fixture.CommitFailure.OnCommitted = null;
            Assert.False(File.Exists(marker));
            await session.RevokeAsync();
            await worker.DisposeAsync();
            var restarted = fixture.Journal(encrypted: encrypted);
            await Assert.ThrowsAsync<FlowDurabilityException>(() => restarted.Journal.LoadPrototypeDeliveryContinuationAsync(context.FlowId, context.ExecutionId, incarnation, assignment, _ => { }, timeout.Token));
            await restarted.Journal.ReconcileStoppedWorkerAsync(context.FlowId, context.ExecutionId, incarnation, assignment, timeout.Token);
            using var after = fixture.Factory.CreateDbContext();
            Assert.Equal("OwnershipUncertain", (await after.Executions.SingleAsync()).State);
            Assert.Equal("Prepared", (await after.Deliveries.SingleAsync()).State);
            Assert.Single(await after.Retries.ToArrayAsync());
            Assert.True(await restarted.Journal.IsDeliveryHeldAsync(context.ExecutionId, timeout.Token));
            return;
        }
        if (mode == "concurrent-update")
        {
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            fixture.Failure.OnRetryWrite = () => { entered.Set(); release.Wait(timeout.Token); };
            var run = Task.Run(() => Run(timeout.Token));
            try
            {
                Assert.True(await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(20)), timeout.Token));
                var update = pair.Store.SetConfigValueAsync("racing-update", "saved", timeout.Token);
                Assert.False(update.IsCompleted);
                release.Set();
                await Task.WhenAll(run, update);
                Assert.Equal("saved", pair.Store.GetState().ConfigValues["racing-update"]);
            }
            finally { release.Set(); fixture.Failure.OnRetryWrite = null; }
        }
        else if (mode == "concurrent")
        {
            var outcomes = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() => Record.ExceptionAsync(() => Run(timeout.Token)))));
            Assert.Single(outcomes, error => error is null);
            Assert.Single(outcomes, error => error is InvalidOperationException);
        }
        else if (mode == "cancelled")
        {
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(cancelled.Token));
            await Run(timeout.Token);
        }
        else if (mode == "cancel-inflight")
        {
            await using var signal = new NamedPipeServerStream(signalName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            using var cancelled = new CancellationTokenSource();
            var run = Run(cancelled.Token);
            await signal.WaitForConnectionAsync(timeout.Token);
            var ready = new byte[1];
            await signal.ReadExactlyAsync(ready, timeout.Token);
            Assert.Equal(1, ready[0]);
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        }
        else if (mode is "succeeded" or "unknown" or "payload-mismatch" or "definition-mismatch" or "unsupported" or "legacy-comparer")
            await Assert.ThrowsAsync<FlowDurabilityException>(() => Run(timeout.Token));
        else if (mode == "failed-effect")
            await Assert.ThrowsAsync<WorkerStageException>(() => Run(timeout.Token));
        else if (mode == "completion-cancel")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(timeout.Token));
        else if (mode == "completion-rollback")
        {
            await Assert.ThrowsAsync<FlowDurabilityException>(() => Run(timeout.Token));
            fixture.Failure.OnRetryWrite = null;
        }
        else if (mode == "completion-lost-ack")
        {
            await Assert.ThrowsAsync<FlowDurabilityException>(() => Run(timeout.Token));
            fixture.CommitFailure.Fail = false;
            Assert.Throws<InvalidOperationException>(() => pair.Store.GetState());
            await session.RevokeAsync();
            await worker.DisposeAsync();
            var restarted = fixture.Journal(encrypted: encrypted);
            await restarted.Journal.ReconcileStoppedWorkerAsync(context.FlowId, context.ExecutionId, incarnation, assignment, timeout.Token);
            using var after = fixture.Factory.CreateDbContext();
            Assert.Equal("Completed", (await after.Executions.SingleAsync()).State);
            Assert.Empty(await after.Retries.ToArrayAsync());
            Assert.Empty(restarted.Store.GetState().PendingRetries);
            Assert.Equal($"{context.FlowId}|{context.ExecutionId}|1{Environment.NewLine}", await File.ReadAllTextAsync(marker, timeout.Token));
            return;
        }
        else await Run(timeout.Token);

        var completed = mode is "prepared" or "ordinal" or "concurrent" or "concurrent-update" or "cancelled";
        var reserved = completed || mode is "succeeded" or "cancel-inflight" or "failed-effect" or "completion-cancel" or "completion-rollback";
        if (mode == "prepared")
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => stale.Store.DeleteRetryStateAsync(context.FlowId, context.ExecutionId, stage, timeout.Token));
        if (mode == "succeeded")
            await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.CompletePrototypeDeliveryContinuationAsync(retry, incarnation, assignment, timeout.Token));
        if (reserved)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => Run(timeout.Token));
            await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.FinishForWorkerAsync(context, "Completed", null, incarnation, assignment, timeout.Token));
        }
        await session.RevokeAsync();
        await worker.DisposeAsync();
        await pair.Journal.ReconcileStoppedWorkerAsync(context.FlowId, context.ExecutionId, incarnation, assignment, timeout.Token);
        using var db = fixture.Factory.CreateDbContext();
        var executionRow = await db.Executions.SingleAsync();
        Assert.Null(executionRow.WorkerAssignment);
        Assert.Equal(completed ? "Completed" : reserved ? "OwnershipUncertain" : mode == "unknown" ? "Held" : "Retrying", executionRow.State);
        if (completed)
        {
            Assert.Empty(await db.Retries.ToArrayAsync());
            Assert.Empty(pair.Store.GetState().PendingRetries);
            await pair.Store.SetConfigValueAsync("independent-test", "saved", timeout.Token);
            Assert.Empty(fixture.Journal(encrypted: encrypted).Store.GetState().PendingRetries);
            var staleContext = new FlowExecutionContext(context.FlowId, context.ExecutionId, context.StartedAt);
            await Assert.ThrowsAsync<FlowDurabilityException>(() => ((IFlowRetryAdmissionJournal)pair.Journal)
                .BeginRetryAsync(pipeline, staleContext, retry, false, timeout.Token));
        }
        else
        {
            Assert.Single(await db.Retries.ToArrayAsync());
            Assert.Single(pair.Store.GetState().PendingRetries);
        }
        Assert.Empty(await db.ExecutionEvents.Where(row => row.Stage.StartsWith("fetch:") || row.Stage.StartsWith("parse:") || row.Stage == "delivery:0:render").ToArrayAsync());
        if (mode == "succeeded")
            Assert.Equal(2, await db.ExecutionEvents.CountAsync(row => row.Stage == stage));
        if (mode is "prepared" or "ordinal" or "concurrent" or "concurrent-update" or "cancelled" or "cancel-inflight" or "failed-effect" or "completion-cancel" or "completion-rollback")
            Assert.Equal($"{context.FlowId}|{context.ExecutionId}|1{Environment.NewLine}", await File.ReadAllTextAsync(marker, timeout.Token));
        else Assert.False(File.Exists(marker));
        Assert.Equal(mode is "unknown" or "failed-effect" or "cancel-inflight" ? "Unknown" : completed || mode is "succeeded" or "completion-cancel" or "completion-rollback" ? "Succeeded" : "Prepared", (await db.Deliveries.SingleAsync()).State);
        if (reserved && !completed)
        {
            Assert.True(await pair.Journal.IsDeliveryHeldAsync(context.ExecutionId, timeout.Token));
            await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.BeginAsync(pipeline, context, timeout.Token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => pair.Store.DeleteRetryStateAsync(context.FlowId, context.ExecutionId, stage, timeout.Token));
            var independent = new FlowExecutionContext("independent", Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow);
            await pair.Journal.BeginAsync(new PipelineDefinition { Id = independent.FlowId }, independent, timeout.Token);
            await pair.Journal.FinishAsync(independent, "Completed", null, timeout.Token);
        }
    }
}
