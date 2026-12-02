using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.EntityFrameworkCore;
using Mulse.WorkerProtocol;
using Microsoft.Extensions.Logging.Abstractions;

namespace Service.Tests;

public sealed class WorkerJournalChannelIntegrationTests
{
    private static WorkerSupervisorOptions Options() => new(2, 8, TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(50),
        TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2));
    private static FlowExecutionContext Context(string flow, string execution) => new(flow, execution, DateTimeOffset.UtcNow);
    private static string DotnetHost => Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..",
        OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task SupervisorConnectsRealWorkerAndRecoversAfterStop(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var orders = Context("orders", "run-1");
        var invoices = Context("invoices", "run-2");
        var workers = new Dictionary<string, WorkerProcess>();
        await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            async (flow, token) => workers[flow] = await WorkerProcess.StartAsync(flow, DotnetHost, typeof(Mulse.FlowWorker.Program).Assembly.Location, TimeSpan.FromSeconds(10), token));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var first = await supervisor.EnsureStartedAsync(orders.FlowId, timeout.Token);
        var second = await supervisor.EnsureStartedAsync(invoices.FlowId, timeout.Token);
        var session = await supervisor.BeginFencedExecutionAsync(orders.FlowId, first.Generation!, new() { Id = orders.FlowId }, orders, pair.Journal, timeout.Token);
        var other = await supervisor.BeginFencedExecutionAsync(invoices.FlowId, second.Generation!, new() { Id = invoices.FlowId }, invoices, pair.Journal, timeout.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.ConnectFencedJournalAsync(orders.FlowId, second.Generation!, session, timeout.Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.ConnectFencedJournalAsync(orders.FlowId, first.Generation!, other, timeout.Token));
        await supervisor.ConnectFencedJournalAsync(orders.FlowId, first.Generation!, session, timeout.Token);
        await supervisor.ConnectFencedJournalAsync(invoices.FlowId, second.Generation!, other, timeout.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.ConnectFencedJournalAsync(orders.FlowId, first.Generation!, session, timeout.Token));
        await workers[orders.FlowId].ProbeJournalAsync("fetch:orders", timeout.Token);
        await workers[invoices.FlowId].ProbeJournalAsync("fetch:invoices", timeout.Token);
        await workers[orders.FlowId].PingAsync(timeout.Token);
        await supervisor.StopAsync(orders.FlowId, timeout.Token);
        await workers[invoices.FlowId].ProbeJournalAsync("fetch:still-running", timeout.Token);
        using var db = fixture.Factory.CreateDbContext();
        var order = await db.Executions.SingleAsync(row => row.ExecutionId == orders.ExecutionId);
        var invoice = await db.Executions.SingleAsync(row => row.ExecutionId == invoices.ExecutionId);
        Assert.Equal("Held", order.State);
        Assert.Null(order.WorkerAssignment);
        Assert.Equal("Running", invoice.State);
        Assert.NotNull(invoice.WorkerAssignment);
        var events = await db.ExecutionEvents.ToArrayAsync();
        Assert.Contains(events, row => row.Stage == "fetch:orders");
        Assert.Contains(events, row => row.Stage == "fetch:invoices");
        Assert.Contains(events, row => row.Stage == "fetch:still-running");
        Assert.Single(events, row => row.Stage == "recovery");
    }

    public static IEnumerable<object[]> BusyWorkerCases()
    {
        foreach (var provider in WorkspacePersistenceTests.Providers())
        {
            yield return [provider[0], "complete"];
            yield return [provider[0], "terminate"];
            yield return [provider[0], "cancel"];
            yield return [provider[0], "journal"];
        }
    }

    [Theory]
    [MemberData(nameof(BusyWorkerCases))]
    public async Task BusyStageDoesNotFailHeartbeatAndWorkerLossIsIsolated(string provider, string outcome)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var orders = Context("orders", "busy-orders");
        var invoices = Context("invoices", "busy-invoices");
        var workers = new Dictionary<string, WorkerProcess>();
        var options = Options() with { HeartbeatInterval = TimeSpan.FromMilliseconds(100), HeartbeatTimeout = TimeSpan.FromMilliseconds(400) };
        await using var supervisor = new WorkerSupervisor(options, TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            async (flow, token) => workers[flow] = await WorkerProcess.StartAsync(flow, DotnetHost,
                typeof(Mulse.FlowWorker.Program).Assembly.Location, TimeSpan.FromSeconds(10), token));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var first = await supervisor.EnsureStartedAsync(orders.FlowId, timeout.Token);
        var second = await supervisor.EnsureStartedAsync(invoices.FlowId, timeout.Token);
        var idleStatus = supervisor.GetStatuses().Single(row => row.FlowId == orders.FlowId);
        Assert.Null(idleStatus.ActiveOperation);
        Assert.Null(idleStatus.ActiveStage);
        var session = await supervisor.BeginFencedExecutionAsync(orders.FlowId, first.Generation!, new() { Id = orders.FlowId }, orders, pair.Journal, timeout.Token);
        var other = await supervisor.BeginFencedExecutionAsync(invoices.FlowId, second.Generation!, new() { Id = invoices.FlowId }, invoices, pair.Journal, timeout.Token);
        var closeJournal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (outcome == "journal")
        {
            var token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            var server = new WorkerJournalRpcServer(session, token);
            await workers[orders.FlowId].ConnectJournalAsync(orders.ExecutionId, token, async (stream, cancellationToken) =>
            {
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var serving = server.ServeAsync(stream, lifetime.Token);
                await closeJournal.Task.WaitAsync(cancellationToken);
                lifetime.Cancel();
                await serving;
            }, timeout.Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() => workers[orders.FlowId].ClaimPrototypeExecutionAsync(
                new PipelineDefinition { Id = orders.FlowId }, orders, timeout.Token));
        }
        else await supervisor.ConnectFencedJournalAsync(orders.FlowId, first.Generation!, session, timeout.Token);
        await supervisor.ConnectFencedJournalAsync(invoices.FlowId, second.Generation!, other, timeout.Token);
        const string packageId = "Service.WorkerTestHost";
        const string generation = "busy-test";
        await workers[orders.FlowId].LoadParsePackageAsync(packageId, generation,
            typeof(Service.WorkerTestHost.ContextTestInstaller).Assembly.Location, timeout.Token);
        var name = "mulse-busy-test-" + Guid.NewGuid().ToString("N");
        await using var signal = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var inputBytes = System.Text.Encoding.UTF8.GetBytes("payload");
        var envelope = new WorkerBatchEnvelope([new WorkerPayloadDescriptor("input.txt", "text/plain", inputBytes.Length, new Dictionary<string, string>())]);
        await using var input = new MemoryStream(inputBytes, writable: false);
        using var stageCancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var stage = workers[orders.FlowId].InvokeStageAsync("augment", orders.ExecutionId, orders.StartedAt,
            "augment:busy", "test-context-augment", new Dictionary<string, string> { ["mode"] = "wait", ["signal"] = name },
            envelope, [input], stageCancellation.Token, packageId, generation);
        await signal.WaitForConnectionAsync(timeout.Token);
        var marker = new byte[1];
        await signal.ReadExactlyAsync(marker, timeout.Token);
        Assert.Equal(1, marker[0]);
        Assert.False(await workers[orders.FlowId].PingIfIdleAsync(timeout.Token));
        var activeStatus = supervisor.GetStatuses().Single(row => row.FlowId == orders.FlowId);
        Assert.Equal("augment", activeStatus.ActiveOperation);
        Assert.Equal(orders.ExecutionId, activeStatus.ActiveExecutionId);
        Assert.Equal("augment:busy", activeStatus.ActiveStage);
        Assert.NotNull(activeStatus.StageStartedAtUtc);
        await Task.Delay(TimeSpan.FromSeconds(2), timeout.Token);
        Assert.False(stage.IsCompleted);
        Assert.False(workers[orders.FlowId].HasExited);
        Assert.Equal("Running", supervisor.GetStatuses().Single(row => row.FlowId == orders.FlowId).State);
        await workers[invoices.FlowId].ProbeJournalAsync("fetch:independent", timeout.Token);
        if (outcome != "complete")
        {
            if (outcome == "terminate")
            {
                using var process = Process.GetProcessById(first.ProcessId!.Value);
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(timeout.Token);
            }
            else if (outcome == "cancel") stageCancellation.Cancel();
            else closeJournal.TrySetResult();
            var error = await Record.ExceptionAsync(() => stage.WaitAsync(timeout.Token));
            Assert.NotNull(error);
            if (outcome == "cancel") Assert.IsAssignableFrom<OperationCanceledException>(error);
            else Assert.True(error is IOException or OperationCanceledException or WorkerCleanupException, error.ToString());
            Assert.False(timeout.IsCancellationRequested);
            while (supervisor.GetStatuses().Single(row => row.FlowId == orders.FlowId).State is "Running" or "Draining")
                await Task.Delay(20, timeout.Token);
            Assert.Contains(supervisor.GetStatuses().Single(row => row.FlowId == orders.FlowId).State, new[] { "Backoff", "Held" });
        }
        else
        {
            await signal.WriteAsync(new byte[] { 1 }, timeout.Token);
            var result = await stage.WaitAsync(timeout.Token);
            Assert.Equal(inputBytes, Assert.Single(result.Payloads));
            var completedStatus = supervisor.GetStatuses().Single(row => row.FlowId == orders.FlowId);
            Assert.Null(completedStatus.ActiveOperation);
            Assert.Null(completedStatus.ActiveExecutionId);
            Assert.Null(completedStatus.ActiveStage);
            Assert.Null(completedStatus.StageStartedAtUtc);
            await workers[orders.FlowId].PingAsync(timeout.Token);
            await workers[orders.FlowId].FinishJournalAsync("Completed", "done", timeout.Token);
            await supervisor.StopAsync(orders.FlowId, timeout.Token);
        }
        await workers[invoices.FlowId].ProbeJournalAsync("fetch:still-independent", timeout.Token);
        await workers[invoices.FlowId].FinishJournalAsync("Completed", "done", timeout.Token);
        await supervisor.StopAsync(invoices.FlowId, timeout.Token);
        using var db = fixture.Factory.CreateDbContext();
        var orderExecution = await db.Executions.SingleAsync(row => row.ExecutionId == orders.ExecutionId);
        Assert.Equal(outcome == "complete" ? "Completed" : "Held", orderExecution.State);
        Assert.Null(orderExecution.WorkerAssignment);
        Assert.Equal("Completed", (await db.Executions.SingleAsync(row => row.ExecutionId == invoices.ExecutionId)).State);
        var events = await db.ExecutionEvents.Where(row => row.Stage == "augment:busy").OrderBy(row => row.CreatedUtcTicks).ToArrayAsync();
        Assert.Equal(outcome == "complete" ? new[] { "Started", "Succeeded" } : new[] { "Started" }, events.Select(row => row.State));
        Assert.Equal(outcome == "complete" ? 0 : 1,
            await db.ExecutionEvents.CountAsync(row => row.ExecutionKey == orderExecution.Key && row.Stage == "recovery"));
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "fetch:still-independent").ToArrayAsync());
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task RealWorkerCanFinishItsAssignedExecution(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal(history: new FlowHistoryOptions { CaptureStagePayloads = true });
        var context = Context("orders", "run-1");
        WorkerProcess? worker = null;
        await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            async (flow, token) => worker = await WorkerProcess.StartAsync(flow, DotnetHost, typeof(Mulse.FlowWorker.Program).Assembly.Location, TimeSpan.FromSeconds(10), token));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var status = await supervisor.EnsureStartedAsync(context.FlowId, timeout.Token);
        var session = await supervisor.BeginFencedExecutionAsync(context.FlowId, status.Generation!, new() { Id = context.FlowId }, context, pair.Journal, timeout.Token);
        await supervisor.ConnectFencedJournalAsync(context.FlowId, status.Generation!, session, timeout.Token);
        await worker!.ProbeJournalAsync("fetch:source", timeout.Token);
        var inputBytes = System.Text.Encoding.UTF8.GetBytes("{\"status\":\"ready\"}");
        var inputEnvelope = new Mulse.WorkerProtocol.WorkerBatchEnvelope(
            [new Mulse.WorkerProtocol.WorkerPayloadDescriptor("record.txt", "text/plain", inputBytes.Length, new Dictionary<string, string> { ["source"] = "test" })]);
        await using var input = new MemoryStream(inputBytes, writable: false);
        await using var output = new MemoryStream();
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.InvokeStageAsync("parse", "different-execution", context.StartedAt,
            "parse:wrong-execution", "json-parse", new Dictionary<string, string>(), inputEnvelope, [input], timeout.Token));
        var parsed = await worker.InvokeParseStageAsync(context.ExecutionId, context.StartedAt, "parse:records", "json-parse",
            new Dictionary<string, string>(), inputEnvelope, [input], [output], timeout.Token);
        const string packageId = "Mulse.SamplePlugin";
        const string packageGeneration = "test-generation";
        var packagePath = Path.Combine(AppContext.BaseDirectory, "plugin-fixtures", packageId, "net11.0", packageId + ".dll");
        await worker.LoadParsePackageAsync(packageId, packageGeneration, packagePath, timeout.Token);
        output.Position = 0;
        var rendered = await worker.InvokeStageAsync("render", context.ExecutionId, context.StartedAt, "render:records",
            "sample-text-batch-render", new Dictionary<string, string>(), parsed, [output], timeout.Token, packageId, packageGeneration);
        Assert.Equal("{\"status\":\"ready\"}", System.Text.Encoding.UTF8.GetString(Assert.Single(rendered.Payloads)));
        await Assert.ThrowsAsync<WorkerPackageLoadException>(() => worker.LoadParsePackageAsync(packageId.ToLowerInvariant(), "replacement", packagePath, timeout.Token));
        using var independentJournal = new WorkerStageJournalFixture();
        await using var independent = await WorkerProcess.StartAsync("invoices", DotnetHost, typeof(Mulse.FlowWorker.Program).Assembly.Location,
            TimeSpan.FromSeconds(10), timeout.Token);
        await independentJournal.ConnectAsync(independent, "invoices", "run-independent", timeout.Token);
        await independent.LoadParsePackageAsync(packageId, "replacement", packagePath, timeout.Token);
        output.Position = 0;
        var independentResult = await independent.InvokeStageAsync("render", "run-independent", context.StartedAt, "render:independent",
            "sample-text-batch-render", new Dictionary<string, string>(), parsed, [output], timeout.Token, packageId, "replacement");
        Assert.Equal("{\"status\":\"ready\"}", System.Text.Encoding.UTF8.GetString(Assert.Single(independentResult.Payloads)));
        output.Position = 0;
        var pinned = await worker.InvokeStageAsync("render", context.ExecutionId, context.StartedAt, "render:pinned",
            "sample-text-batch-render", new Dictionary<string, string>(), parsed, [output], timeout.Token, packageId, packageGeneration);
        Assert.Equal("{\"status\":\"ready\"}", System.Text.Encoding.UTF8.GetString(Assert.Single(pinned.Payloads)));
        input.Position = 0;
        var ambiguousSettings = new Dictionary<string, string> { ["key"] = "one", ["KEY"] = "two" };
        await Assert.ThrowsAsync<InvalidDataException>(() => worker.InvokeStageAsync("parse", context.ExecutionId, context.StartedAt,
            "parse:ambiguous-settings", "json-parse", ambiguousSettings, inputEnvelope, [input], timeout.Token));
        Assert.Equal(0, input.Position);
        await Assert.ThrowsAsync<WorkerStageException>(() => worker.InvokeStageAsync("parse", context.ExecutionId, context.StartedAt,
            "parse:stale", "plugin-parser", new Dictionary<string, string>(), inputEnvelope, [input], timeout.Token, "missing-package", "old"));
        await worker.FinishJournalAsync("Completed", "done", timeout.Token);
        await supervisor.StopAsync(context.FlowId, timeout.Token);
        using var db = fixture.Factory.CreateDbContext();
        var execution = await db.Executions.SingleAsync();
        Assert.Equal("Completed", execution.State);
        Assert.Null(execution.WorkerAssignment);
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "fetch:source").ToArrayAsync());
        Assert.Equal(new[] { "Started", "Succeeded" }, (await db.ExecutionEvents
            .Where(row => row.Stage == "parse:records").OrderBy(row => row.CreatedUtcTicks).ToArrayAsync()).Select(row => row.State));
        Assert.Equal(new[] { "Started", "Succeeded" }, (await db.ExecutionEvents
            .Where(row => row.Stage == "render:records").OrderBy(row => row.CreatedUtcTicks).ToArrayAsync()).Select(row => row.State));
        Assert.Equal(new[] { "Started", "Failed" }, (await db.ExecutionEvents
            .Where(row => row.Stage == "parse:stale").OrderBy(row => row.CreatedUtcTicks).ToArrayAsync()).Select(row => row.State));
        Assert.Equal(new[] { "Started", "Succeeded" }, (await db.ExecutionEvents
            .Where(row => row.Stage == "render:pinned").OrderBy(row => row.CreatedUtcTicks).ToArrayAsync()).Select(row => row.State));
        Assert.Empty(await db.ExecutionEvents.Where(row => row.Stage == "parse:ambiguous-settings").ToArrayAsync());
        Assert.Empty(await db.ExecutionEvents.Where(row => row.Stage == "parse:wrong-execution").ToArrayAsync());
        Assert.Empty(await db.ExecutionEvents.Where(row => row.Stage == "recovery").ToArrayAsync());
        var snapshots = await db.Messages.Where(row => row.Channel == "parse:records:Started" || row.Channel == "parse:records:Succeeded").ToArrayAsync();
        Assert.Equal(2, snapshots.Length);
        foreach (var snapshot in snapshots)
        {
            var payloads = System.Text.Json.JsonSerializer.Deserialize<Mulse.Modules.Execution.FlowOrchestrationPayloadSnapshot[]>(
                snapshot.Payload, System.Text.Json.JsonSerializerOptions.Web)!;
            var payload = Assert.Single(payloads).Restore();
            Assert.Equal(inputBytes, payload.Content.ToArray());
            Assert.Equal(snapshot.Channel.EndsWith(":Started", StringComparison.Ordinal) ? "record.txt" : "record.json", payload.Name);
            Assert.Equal("test", payload.Metadata["source"]);
        }
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task WorkerDeliveryPersistsIntentAndRefusesToReplayUncertainEffect(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal(history: new FlowHistoryOptions { CaptureStagePayloads = true });
        var context = Context("orders", "run-delivery");
        WorkerProcess? worker = null;
        await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            async (flow, token) => worker = await WorkerProcess.StartAsync(flow, DotnetHost,
                typeof(Mulse.FlowWorker.Program).Assembly.Location, TimeSpan.FromSeconds(10), token));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var status = await supervisor.EnsureStartedAsync(context.FlowId, timeout.Token);
        var session = await supervisor.BeginFencedExecutionAsync(context.FlowId, status.Generation!, new() { Id = context.FlowId }, context, pair.Journal, timeout.Token);
        await supervisor.ConnectFencedJournalAsync(context.FlowId, status.Generation!, session, timeout.Token);
        const string packageId = "Service.WorkerTestHost";
        const string packageGeneration = "delivery-fixture";
        await worker!.LoadParsePackageAsync(packageId, packageGeneration,
            typeof(Service.WorkerTestHost.ContextTestInstaller).Assembly.Location, timeout.Token);

        var marker = Path.Combine(Path.GetTempPath(), "mulse-worker-delivery-" + Guid.NewGuid().ToString("N"));
        var bytes = System.Text.Encoding.UTF8.GetBytes("delivery payload");
        var envelope = new WorkerBatchEnvelope([new WorkerPayloadDescriptor("payload.txt", "text/plain", bytes.Length, new Dictionary<string, string>())]);
        var step = new Mulse.Modules.Pipeline.ModuleStepDefinition
        {
            Module = "test-worker-marker-deliver",
            Settings = new Dictionary<string, string> { ["marker"] = marker }
        };
        var expectedEffect = $"{context.FlowId}|{context.ExecutionId}|1{Environment.NewLine}";
        try
        {
            await using (var input = new MemoryStream(bytes, writable: false))
                await worker.InvokeDeliveryStageAsync(context.ExecutionId, context.StartedAt, "delivery:completed-by-worker",
                    step, envelope, [input], timeout.Token, packageId, packageGeneration);
            Assert.Equal(expectedEffect, await File.ReadAllTextAsync(marker, timeout.Token));

            var responseStage = "delivery:response-unsupported";
            var responseStep = new Mulse.Modules.Pipeline.ModuleStepDefinition { Module = "test-worker-response-deliver" };
            await using (var responseInput = new MemoryStream(bytes, writable: false))
            {
                var responseFailure = await Assert.ThrowsAsync<WorkerStageException>(() => worker.InvokeDeliveryStageAsync(context.ExecutionId,
                    context.StartedAt, responseStage, responseStep, envelope, [responseInput], timeout.Token, packageId, packageGeneration));
                Assert.Contains("unsupported response or confirmation contract", responseFailure.Message);
            }
            Assert.Equal(expectedEffect, await File.ReadAllTextAsync(marker, timeout.Token));

            var ambiguousStage = "delivery:ambiguous-effect";
            var ambiguousStep = new Mulse.Modules.Pipeline.ModuleStepDefinition
            {
                Module = step.Module,
                Settings = new Dictionary<string, string> { ["marker"] = marker, ["mode"] = "fail-after-write" }
            };
            await using (var ambiguousInput = new MemoryStream(bytes, writable: false))
                await Assert.ThrowsAsync<WorkerStageException>(() => worker.InvokeDeliveryStageAsync(context.ExecutionId,
                    context.StartedAt, ambiguousStage, ambiguousStep, envelope, [ambiguousInput], timeout.Token, packageId, packageGeneration));
            var twoEffects = expectedEffect + expectedEffect;
            Assert.Equal(twoEffects, await File.ReadAllTextAsync(marker, timeout.Token));

            var uncertainStage = "delivery:uncertain-by-test";
            var deliveryAction = new Mulse.Modules.Pipeline.DeliveryActionDefinition { Deliver = step };
            var batch = new Mulse.Modules.Payloads.IntegrationBatch([new Mulse.Modules.Payloads.IntegrationPayload(
                "payload.txt", BinaryData.FromBytes(bytes), "text/plain", new Dictionary<string, string>())]);
            await session.PrepareDeliveryIntentAsync(status.Generation!, context, uncertainStage, deliveryAction, batch, timeout.Token);
            await session.DeliveryStateAsync(status.Generation!, context, uncertainStage, "InFlight", timeout.Token);
            await using var uncertainInput = new MemoryStream(bytes, writable: false);
            var failure = await Assert.ThrowsAsync<WorkerStageException>(() => worker.InvokeDeliveryStageAsync(context.ExecutionId,
                context.StartedAt, uncertainStage, step, envelope, [uncertainInput], timeout.Token, packageId, packageGeneration));
            Assert.Contains("uncertain prior outcome", failure.Message);
            Assert.Equal(twoEffects, await File.ReadAllTextAsync(marker, timeout.Token));

            await supervisor.StopAsync(context.FlowId, timeout.Token);
            using var db = fixture.Factory.CreateDbContext();
            Assert.Equal("Succeeded", (await db.Deliveries.SingleAsync(row => row.Stage == "delivery:completed-by-worker")).State);
            Assert.Equal("Unknown", (await db.Deliveries.SingleAsync(row => row.Stage == ambiguousStage)).State);
            Assert.Equal("Unknown", (await db.Deliveries.SingleAsync(row => row.Stage == uncertainStage)).State);
            Assert.Empty(await db.Deliveries.Where(row => row.Stage == responseStage).ToArrayAsync());
            Assert.Equal(new[] { "Started", "Failed" }, (await db.ExecutionEvents.Where(row => row.Stage == responseStage)
                .OrderBy(row => row.CreatedUtcTicks).ToArrayAsync()).Select(row => row.State));
            Assert.Equal(new[] { "Started", "Failed" }, (await db.ExecutionEvents.Where(row => row.Stage == ambiguousStage)
                .OrderBy(row => row.CreatedUtcTicks).ToArrayAsync()).Select(row => row.State));
            Assert.Equal(new[] { "Started", "Succeeded" }, (await db.ExecutionEvents.Where(row => row.Stage == "delivery:completed-by-worker")
                .OrderBy(row => row.CreatedUtcTicks).ToArrayAsync()).Select(row => row.State));
            Assert.Equal(new[] { "Started", "Failed" }, (await db.ExecutionEvents.Where(row => row.Stage == uncertainStage)
                .OrderBy(row => row.CreatedUtcTicks).ToArrayAsync()).Select(row => row.State));
        }
        finally
        {
            if (File.Exists(marker)) File.Delete(marker);
        }
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task LostSucceededDeliveryAcknowledgementDoesNotOverwriteCommittedState(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal(history: new FlowHistoryOptions { CaptureStagePayloads = true });
        var context = Context("orders", "run-lost-delivery-ack");
        WorkerProcess? worker = null;
        var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            async (flow, token) => worker = await WorkerProcess.StartAsync(flow, DotnetHost,
                typeof(Mulse.FlowWorker.Program).Assembly.Location, TimeSpan.FromSeconds(10), token));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var status = await supervisor.EnsureStartedAsync(context.FlowId, timeout.Token);
        var session = await supervisor.BeginFencedExecutionAsync(context.FlowId, status.Generation!, new() { Id = context.FlowId }, context, pair.Journal, timeout.Token);
        var token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var server = new WorkerJournalRpcServer(session, token);
        Stream? journalStream = null;
        await worker!.ConnectJournalAsync(context.ExecutionId, token, (stream, cancellationToken) =>
        {
            journalStream = stream;
            return server.ServeAsync(stream, cancellationToken);
        }, timeout.Token);

        const string stage = "delivery:lost-succeeded-ack";
        const string packageId = "Service.WorkerTestHost";
        const string packageGeneration = "lost-ack-fixture";
        await worker.LoadParsePackageAsync(packageId, packageGeneration,
            typeof(Service.WorkerTestHost.ContextTestInstaller).Assembly.Location, timeout.Token);
        var marker = Path.Combine(Path.GetTempPath(), "mulse-worker-lost-ack-" + Guid.NewGuid().ToString("N"));
        var bytes = System.Text.Encoding.UTF8.GetBytes("delivery payload");
        var envelope = new WorkerBatchEnvelope([new WorkerPayloadDescriptor("payload.txt", "text/plain", bytes.Length, new Dictionary<string, string>())]);
        var step = new Mulse.Modules.Pipeline.ModuleStepDefinition
        {
            Module = "test-worker-marker-deliver",
            Settings = new Dictionary<string, string> { ["marker"] = marker }
        };
        using var committed = new ManualResetEventSlim();
        using var releaseCommit = new ManualResetEventSlim();
        fixture.CommitFailure.OnCommitted = () =>
        {
            using var db = fixture.Factory.CreateDbContext();
            if (db.Deliveries.SingleOrDefault(row => row.Stage == stage)?.State != "Succeeded") return;
            committed.Set();
            releaseCommit.Wait(timeout.Token);
        };
        try
        {
            await using var input = new MemoryStream(bytes, writable: false);
            var invocation = worker.InvokeDeliveryStageAsync(context.ExecutionId, context.StartedAt, stage,
                step, envelope, [input], timeout.Token, packageId, packageGeneration);
            Assert.True(committed.Wait(TimeSpan.FromSeconds(30), timeout.Token), "The Succeeded delivery state was not committed.");
            journalStream!.Dispose();
            releaseCommit.Set();
            var error = await Record.ExceptionAsync(() => invocation.WaitAsync(timeout.Token));
            Assert.NotNull(error);
            Assert.True(error is IOException or OperationCanceledException or WorkerCleanupException, error.ToString());

            using var db = fixture.Factory.CreateDbContext();
            Assert.Equal("Succeeded", (await db.Deliveries.SingleAsync(row => row.Stage == stage)).State);
            Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == stage && row.State == "Started").ToArrayAsync());
            Assert.Equal($"{context.FlowId}|{context.ExecutionId}|1{Environment.NewLine}",
                await File.ReadAllTextAsync(marker, timeout.Token));
        }
        finally
        {
            fixture.CommitFailure.OnCommitted = null;
            releaseCommit.Set();
            journalStream?.Dispose();
            if (File.Exists(marker)) File.Delete(marker);
            var cleanup = await Record.ExceptionAsync(() => supervisor.DisposeAsync().AsTask());
            Assert.True(cleanup is null or WorkerCleanupException or InvalidOperationException, cleanup?.ToString());
            if (cleanup is not null)
                Assert.Equal("Held", supervisor.GetStatuses().Single(row => row.FlowId == context.FlowId).State);
        }
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task FetchRunsInWorkerAndRejectsUnsupportedOutcomeBeforeFetching(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal(history: new FlowHistoryOptions { CaptureStagePayloads = true });
        var context = Context("orders", "run-fetch");
        WorkerProcess? worker = null;
        await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            async (flow, token) => worker = await WorkerProcess.StartAsync(flow, DotnetHost,
                typeof(Mulse.FlowWorker.Program).Assembly.Location, TimeSpan.FromSeconds(10), token));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var status = await supervisor.EnsureStartedAsync(context.FlowId, timeout.Token);
        var session = await supervisor.BeginFencedExecutionAsync(context.FlowId, status.Generation!, new() { Id = context.FlowId }, context, pair.Journal, timeout.Token);
        await supervisor.ConnectFencedJournalAsync(context.FlowId, status.Generation!, session, timeout.Token);
        const string packageId = "Service.WorkerTestHost";
        const string generation = "fetch-fixture";
        await worker!.LoadParsePackageAsync(packageId, generation, typeof(Service.WorkerTestHost.ContextTestInstaller).Assembly.Location, timeout.Token);
        await using var independent = await WorkerProcess.StartAsync("invoices", DotnetHost, typeof(Mulse.FlowWorker.Program).Assembly.Location,
            TimeSpan.FromSeconds(10), timeout.Token);
        var bytes = System.Text.Encoding.UTF8.GetBytes("upstream payload");
        var envelope = new Mulse.WorkerProtocol.WorkerBatchEnvelope([new Mulse.WorkerProtocol.WorkerPayloadDescriptor(
            "upstream.txt", "text/plain", bytes.Length, new Dictionary<string, string> { ["sourceId"] = "upstream" })]);
        async Task<(Mulse.WorkerProtocol.WorkerBatchEnvelope Envelope, IReadOnlyList<byte[]> Payloads, Mulse.WorkerProtocol.WorkerStageContext Context)> Invoke(
            string stage, string module, IReadOnlyDictionary<string, string> settings)
        {
            await using var input = new MemoryStream(bytes, writable: false);
            return await worker.InvokeStageAsync("fetch", context.ExecutionId, context.StartedAt, stage, module, settings,
                envelope, [input], timeout.Token, packageId, generation);
        }
        var result = await Invoke("fetch:valid", "test-context-fetch", new Dictionary<string, string>());
        Assert.Equal(bytes, Assert.Single(result.Payloads));
        Assert.Equal("fetched.txt", Assert.Single(result.Envelope.Payloads).Name);
        Assert.Equal(context.FlowId, result.Envelope.Payloads[0].Metadata["flow"]);
        Assert.Equal(context.ExecutionId, result.Envelope.Payloads[0].Metadata["execution"]);
        Assert.Equal("42", result.Envelope.SourceReceipt!["cursor"]);
        Assert.Equal(new[] { "fetch context" }, result.Context.DeliveryFailures);
        var exactStep = new Mulse.Modules.Pipeline.ModuleStepDefinition
        {
            Module = "test-context-fetch", Name = "Orders source",
            Settings = new Dictionary<string, string>(StringComparer.Ordinal) { ["mode"] = "step-exact", ["Key"] = "first", ["KEY"] = "second" },
            Retry = new() { MaxAttempts = null, Delay = TimeSpan.FromTicks(1234567),
                Backoff = Mulse.Modules.Pipeline.RetryBackoffKind.Exponential, MaxDelay = TimeSpan.FromTicks(7654321) }
        };
        await using (var input = new MemoryStream(bytes, writable: false))
        {
            var exact = await worker.InvokeStepAsync("fetch", context.ExecutionId, context.StartedAt, "fetch:step-exact", exactStep,
                envelope, [input], timeout.Token, packageId, generation);
            Assert.Equal(bytes, Assert.Single(exact.Payloads));
        }
        var defaultStep = new Mulse.Modules.Pipeline.ModuleStepDefinition
        {
            Module = "test-context-fetch", Settings = new(StringComparer.OrdinalIgnoreCase) { ["mode"] = "step-null", ["value"] = "case-insensitive" }
        };
        await using (var input = new MemoryStream(bytes, writable: false))
        {
            var defaults = await worker.InvokeStepAsync("fetch", context.ExecutionId, context.StartedAt, "fetch:step-null", defaultStep,
                envelope, [input], timeout.Token, packageId, generation);
            Assert.Equal(bytes, Assert.Single(defaults.Payloads));
        }
        var alternateStep = new Mulse.Modules.Pipeline.ModuleStepDefinition
        {
            Module = "test-context-fetch", Name = "", Settings = new(StringComparer.OrdinalIgnoreCase) { ["mode"] = "step-alternate", ["value"] = "case-insensitive" },
            Retry = new() { MaxAttempts = 3, Delay = TimeSpan.Zero, Backoff = Mulse.Modules.Pipeline.RetryBackoffKind.Linear, MaxDelay = null }
        };
        await using (var input = new MemoryStream(bytes, writable: false))
        {
            var alternate = await worker.InvokeStepAsync("fetch", context.ExecutionId, context.StartedAt, "fetch:step-alternate", alternateStep,
                envelope, [input], timeout.Token, packageId, generation);
            Assert.Equal(bytes, Assert.Single(alternate.Payloads));
        }
        var unsupported = new Mulse.Modules.Pipeline.ModuleStepDefinition
        {
            Module = "test-context-fetch", Settings = new(StringComparer.InvariantCultureIgnoreCase)
        };
        await using (var input = new MemoryStream(bytes, writable: false))
            await Assert.ThrowsAsync<NotSupportedException>(() => worker.InvokeStepAsync("fetch", context.ExecutionId, context.StartedAt,
                "fetch:unsupported-comparer", unsupported, envelope, [input], timeout.Token, packageId, generation));
        var oversized = new Mulse.Modules.Pipeline.ModuleStepDefinition { Module = "test-context-fetch", Name = new string('n', 1025) };
        await using (var input = new MemoryStream(bytes, writable: false))
            await Assert.ThrowsAsync<InvalidDataException>(() => worker.InvokeStepAsync("fetch", context.ExecutionId, context.StartedAt,
                "fetch:oversized-name", oversized, envelope, [input], timeout.Token, packageId, generation));
        await Assert.ThrowsAsync<WorkerStageException>(() => Invoke("fetch:failure", "test-context-fetch", new Dictionary<string, string> { ["mode"] = "fail" }));
        var marker = Path.Combine(fixture.DirectoryPath, "unexpected-fetch");
        var error = await Assert.ThrowsAsync<WorkerStageException>(() => Invoke("fetch:outcome", "test-outcome-fetch", new Dictionary<string, string> { ["marker"] = marker }));
        Assert.Contains("fetch was not invoked", error.Message);
        Assert.False(File.Exists(marker));
        await independent.PingAsync(timeout.Token);
        await worker.PingAsync(timeout.Token);
        await worker.FinishJournalAsync("Completed", "done", timeout.Token);
        await supervisor.StopAsync(context.FlowId, timeout.Token);
        using var db = fixture.Factory.CreateDbContext();
        foreach (var (stage, state) in new[] { ("fetch:valid", "Succeeded"), ("fetch:step-exact", "Succeeded"),
                     ("fetch:step-null", "Succeeded"), ("fetch:step-alternate", "Succeeded"), ("fetch:failure", "Failed"), ("fetch:outcome", "Failed") })
            Assert.Equal(new[] { "Started", state }, (await db.ExecutionEvents.Where(row => row.Stage == stage)
                .OrderBy(row => row.CreatedUtcTicks).ToArrayAsync()).Select(row => row.State));
        Assert.Empty(await db.ExecutionEvents.Where(row => row.Stage == "fetch:unsupported-comparer" || row.Stage == "fetch:oversized-name").ToArrayAsync());
        Assert.Single(await db.Messages.Where(row => row.Channel == "fetch:valid:Succeeded").ToArrayAsync());
        Assert.Empty(await db.Messages.Where(row => row.Channel == "fetch:outcome:Succeeded").ToArrayAsync());
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task AugmentContextRoundTripsAndUnsupportedMutationsAreJournaledAsFailed(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context("orders", "run-context");
        WorkerProcess? worker = null;
        await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            async (flow, token) => worker = await WorkerProcess.StartAsync(flow, DotnetHost,
                typeof(Mulse.FlowWorker.Program).Assembly.Location, TimeSpan.FromSeconds(10), token));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var status = await supervisor.EnsureStartedAsync(context.FlowId, timeout.Token);
        var session = await supervisor.BeginFencedExecutionAsync(context.FlowId, status.Generation!, new() { Id = context.FlowId }, context, pair.Journal, timeout.Token);
        await supervisor.ConnectFencedJournalAsync(context.FlowId, status.Generation!, session, timeout.Token);
        const string packageId = "Service.WorkerTestHost";
        const string generation = "context-fixture";
        var packagePath = typeof(Service.WorkerTestHost.ContextTestInstaller).Assembly.Location;
        await worker!.LoadParsePackageAsync(packageId, "prior", packagePath, timeout.Token);
        var payload = System.Text.Encoding.UTF8.GetBytes("{}");
        var envelope = new Mulse.WorkerProtocol.WorkerBatchEnvelope(
            [new Mulse.WorkerProtocol.WorkerPayloadDescriptor("input.json", "application/json", payload.Length, new Dictionary<string, string>())]);
        var initial = new Mulse.WorkerProtocol.WorkerStageContext(new Dictionary<string, string> { ["initial"] = "present" });
        async Task<(Mulse.WorkerProtocol.WorkerBatchEnvelope Envelope, IReadOnlyList<byte[]> Payloads, Mulse.WorkerProtocol.WorkerStageContext Context)> Invoke(string stage, string mode, Mulse.WorkerProtocol.WorkerStageContext? state)
        {
            await using var stream = new MemoryStream(payload, writable: false);
            return await worker.InvokeStageAsync("augment", context.ExecutionId, context.StartedAt, stage, "test-context-augment",
                new Dictionary<string, string> { ["mode"] = mode }, envelope, [stream], timeout.Token, packageId, generation, state);
        }

        await Assert.ThrowsAsync<WorkerStageException>(() => Invoke("augment:unavailable", "verify", null));
        await worker.LoadParsePackageAsync(packageId, generation, packagePath, timeout.Token);
        await Assert.ThrowsAsync<WorkerStageException>(() => Invoke("augment:fresh", "verify", null));
        await Assert.ThrowsAsync<WorkerPackageLoadException>(() => worker.LoadParsePackageAsync(packageId, "replacement", packagePath, timeout.Token));
        var first = await Invoke("augment:write", "write", initial);
        Assert.Equal(payload, Assert.Single(first.Payloads));
        Assert.Equal("present", first.Context.OrchestrationState!["initial"]);
        Assert.Equal("augmented", first.Context.OrchestrationState["stage"]);
        Assert.Equal("instance-1", first.Context.InstanceId);
        Assert.Equal("correlation-1", first.Context.CorrelationKey);
        Assert.Equal("bookmark-1", first.Context.Bookmark);
        Assert.True(first.Context.IsResumed);
        Assert.Equal("waiting", first.Context.SuspensionReason);
        Assert.Equal("orders", first.Context.CheckpointFlowId);
        Assert.Equal("checkpoint-1", first.Context.CheckpointCorrelationKey);
        var second = await Invoke("augment:verify", "verify", first.Context);
        Assert.Equal("augmented", second.Context.OrchestrationState!["stage"]);
        var withFailure = second.Context with { DeliveryFailures = ["prior failure"] };
        var changed = await Invoke("augment:delivery-write", "delivery-write", withFailure);
        Assert.Equal(new[] { "prior failure", "new failure", "new failure" }, changed.Context.DeliveryFailures);
        Assert.Equal(new[] { "prior failure" }, withFailure.DeliveryFailures);
        var verified = await Invoke("augment:delivery-verify", "delivery-verify", changed.Context);
        Assert.Equal(changed.Context.DeliveryFailures, verified.Context.DeliveryFailures);
        var exact = await Invoke("augment:delivery-exact", "delivery-exact", null);
        Assert.Equal(Mulse.WorkerProtocol.WorkerProtocol.MaxDeliveryFailures, exact.Context.DeliveryFailures!.Count);
        Assert.All(exact.Context.DeliveryFailures.Take(127), failure => Assert.Equal("", failure));
        Assert.Equal(new string('x', Mulse.WorkerProtocol.WorkerProtocol.MaxDeliveryFailureLength), exact.Context.DeliveryFailures.Last());
        var unchanged = await Invoke("augment:delivery-exact-roundtrip", "delivery-noop", exact.Context);
        Assert.Equal(exact.Context.DeliveryFailures, unchanged.Context.DeliveryFailures);

        var receiptContext = new FlowExecutionContext(context.FlowId, context.ExecutionId, context.StartedAt)
        {
            PendingSourceReceipts = [new("pending", "source-1", new() { Module = "source" },
                new Dictionary<string, string>(StringComparer.Ordinal) { ["files"] = "pending" })]
        };
        var retry = new Mulse.Modules.Pipeline.RetryPolicyDefinition
        {
            MaxAttempts = 4, Delay = TimeSpan.FromTicks(1234), Backoff = Mulse.Modules.Pipeline.RetryBackoffKind.Exponential,
            MaxDelay = TimeSpan.FromTicks(9999)
        };
        receiptContext.RegisterSourceReceipt(new("active", "source-1", new()
        {
            Module = "source", Name = "Source name", Retry = retry,
            Settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["path"] = "source-path" }
        }, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["files"] = "active" }));
        var receiptSnapshot = Mulse.FlowWorker.WorkerStageContextMapper.Capture(receiptContext);
        var receiptResult = await Invoke("augment:receipt-write", "receipt-write", receiptSnapshot);
        Assert.Equal("active", receiptContext.SourceReceipts[0].Data["files"]);
        Assert.Equal("pending", receiptContext.PendingSourceReceipts[0].Data["files"]);
        Assert.Equal("active", receiptSnapshot.SourceReceipts![0].Data["files"]);
        var restored = Mulse.FlowWorker.WorkerStageContextMapper.Create(context.FlowId, context.ExecutionId, context.StartedAt, receiptResult.Context);
        Assert.Equal(new[] { "active", "added" }, restored.SourceReceipts.Select(receipt => receipt.Id));
        Assert.Equal("changed", restored.SourceReceipts[0].Data["FILES"]);
        Assert.Equal("source-path", restored.SourceReceipts[0].Step.Settings["PATH"]);
        Assert.Equal("Source name", restored.SourceReceipts[0].Step.Name);
        Assert.Equal(4, restored.SourceReceipts[0].Step.Retry!.MaxAttempts);
        Assert.Equal(TimeSpan.FromTicks(1234), restored.SourceReceipts[0].Step.Retry!.Delay);
        Assert.Equal(Mulse.Modules.Pipeline.RetryBackoffKind.Exponential, restored.SourceReceipts[0].Step.Retry!.Backoff);
        Assert.Equal(TimeSpan.FromTicks(9999), restored.SourceReceipts[0].Step.Retry!.MaxDelay);
        Assert.Equal("pending-changed", Assert.Single(restored.PendingSourceReceipts).Data["files"]);
        Assert.False(restored.PendingSourceReceipts[0].Data.ContainsKey("FILES"));
        var receiptVerified = await Invoke("augment:receipt-verify", "receipt-verify", receiptResult.Context);
        Assert.Equal("changed", receiptVerified.Context.SourceReceipts![0].Data["files"]);
        var duplicate = receiptSnapshot with { SourceReceipts = [receiptSnapshot.SourceReceipts[0], receiptSnapshot.SourceReceipts[0]] };
        await Assert.ThrowsAsync<InvalidDataException>(() => Invoke("augment:receipt-duplicate", "receipt-write", duplicate));
        await Assert.ThrowsAsync<WorkerStageException>(() => Invoke("augment:receipt-oversized", "receipt-oversized", receiptSnapshot));
        await Assert.ThrowsAsync<WorkerStageException>(() => Invoke("augment:receipt-comparer", "receipt-comparer", receiptSnapshot));
        await Assert.ThrowsAsync<WorkerStageException>(() => Invoke("augment:receipt-too-many", "receipt-too-many", receiptSnapshot));
        var ambiguous = new Mulse.WorkerProtocol.WorkerStageContext(new Dictionary<string, string> { ["key"] = "a", ["KEY"] = "b" });
        await Assert.ThrowsAsync<InvalidDataException>(() => Invoke("augment:invalid-context", "verify", ambiguous));
        var invalidFailures = second.Context with { DeliveryFailures = [new string('x', Mulse.WorkerProtocol.WorkerProtocol.MaxDeliveryFailureLength + 1)] };
        await Assert.ThrowsAsync<InvalidDataException>(() => Invoke("augment:invalid-failures", "verify", invalidFailures));
        var tooMany = second.Context with { DeliveryFailures = Enumerable.Repeat("failure", Mulse.WorkerProtocol.WorkerProtocol.MaxDeliveryFailures + 1).ToArray() };
        await Assert.ThrowsAsync<InvalidDataException>(() => Invoke("augment:too-many-input", "verify", tooMany));
        var frameOverflow = second.Context with { DeliveryFailures = Enumerable.Repeat(new string('x', 4096), 16).ToArray() };
        await Assert.ThrowsAsync<InvalidDataException>(() => Invoke("augment:frame-overflow-input", "verify", frameOverflow));
        await Assert.ThrowsAsync<WorkerStageException>(() => Invoke("augment:unsupported", "unsupported", second.Context));
        await Assert.ThrowsAsync<WorkerStageException>(() => Invoke("augment:oversized", "oversized", second.Context));
        await Assert.ThrowsAsync<WorkerStageException>(() => Invoke("augment:delivery-oversized", "delivery-oversized", changed.Context));
        await Assert.ThrowsAsync<WorkerStageException>(() => Invoke("augment:delivery-too-many", "delivery-too-many", changed.Context));
        await Assert.ThrowsAsync<WorkerStageException>(() => Invoke("augment:delivery-frame-oversized", "delivery-frame-oversized", changed.Context));
        Assert.Equal(new[] { "prior failure", "new failure", "new failure" }, changed.Context.DeliveryFailures);
        await worker.PingAsync(timeout.Token);
        await worker.FinishJournalAsync("Held", "Context testing", timeout.Token);
        await supervisor.StopAsync(context.FlowId, timeout.Token);

        using var db = fixture.Factory.CreateDbContext();
        foreach (var stage in new[] { "augment:write", "augment:verify", "augment:delivery-write", "augment:delivery-verify", "augment:delivery-exact", "augment:delivery-exact-roundtrip", "augment:receipt-write", "augment:receipt-verify" })
            Assert.Equal(new[] { "Started", "Succeeded" }, (await db.ExecutionEvents.Where(row => row.Stage == stage)
                .OrderBy(row => row.CreatedUtcTicks).ToArrayAsync()).Select(row => row.State));
        foreach (var stage in new[] { "augment:unavailable", "augment:fresh", "augment:unsupported", "augment:oversized", "augment:delivery-oversized", "augment:delivery-too-many", "augment:delivery-frame-oversized", "augment:receipt-oversized", "augment:receipt-comparer", "augment:receipt-too-many" })
            Assert.Equal(new[] { "Started", "Failed" }, (await db.ExecutionEvents.Where(row => row.Stage == stage)
                .OrderBy(row => row.CreatedUtcTicks).ToArrayAsync()).Select(row => row.State));
        Assert.Empty(await db.ExecutionEvents.Where(row => row.Stage == "augment:invalid-context" || row.Stage == "augment:invalid-failures"
            || row.Stage == "augment:too-many-input" || row.Stage == "augment:frame-overflow-input" || row.Stage == "augment:receipt-duplicate").ToArrayAsync());
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task FailedWorkerStageIsJournaledAndIndependentFlowCompletes(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var orders = Context("orders", "run-1");
        var invoices = Context("invoices", "run-2");
        var workers = new Dictionary<string, WorkerProcess>();
        await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            async (flow, token) => workers[flow] = await WorkerProcess.StartAsync(flow, DotnetHost,
                typeof(Mulse.FlowWorker.Program).Assembly.Location, TimeSpan.FromSeconds(10), token));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));

        foreach (var context in new[] { orders, invoices })
        {
            var status = await supervisor.EnsureStartedAsync(context.FlowId, timeout.Token);
            var session = await supervisor.BeginFencedExecutionAsync(context.FlowId, status.Generation!, new() { Id = context.FlowId }, context,
                pair.Journal, timeout.Token);
            await supervisor.ConnectFencedJournalAsync(context.FlowId, status.Generation!, session, timeout.Token);
        }

        var invalidBytes = System.Text.Encoding.UTF8.GetBytes("not-json");
        var invalidEnvelope = new Mulse.WorkerProtocol.WorkerBatchEnvelope(
            [new Mulse.WorkerProtocol.WorkerPayloadDescriptor("invalid.json", "application/json", invalidBytes.Length,
                new Dictionary<string, string>())]);
        await using var invalidInput = new MemoryStream(invalidBytes, writable: false);
        await using var rejectedOutput = new MemoryStream();
        await Assert.ThrowsAsync<WorkerStageException>(() => workers[orders.FlowId].InvokeParseStageAsync(orders.ExecutionId,
            orders.StartedAt, "parse:orders", "json-parse", new Dictionary<string, string>(), invalidEnvelope,
            [invalidInput], [rejectedOutput], timeout.Token));

        var validBytes = System.Text.Encoding.UTF8.GetBytes("{\"status\":\"ready\"}");
        var validEnvelope = new Mulse.WorkerProtocol.WorkerBatchEnvelope(
            [new Mulse.WorkerProtocol.WorkerPayloadDescriptor("record.txt", "text/plain", validBytes.Length,
                new Dictionary<string, string>())]);
        await using var validInput = new MemoryStream(validBytes, writable: false);
        await using var parsedOutput = new MemoryStream();
        await workers[invoices.FlowId].InvokeParseStageAsync(invoices.ExecutionId, invoices.StartedAt,
            "parse:invoices", "json-parse", new Dictionary<string, string>(), validEnvelope,
            [validInput], [parsedOutput], timeout.Token);
        await workers[orders.FlowId].FinishJournalAsync("Failed", "Invalid input", timeout.Token);
        await workers[invoices.FlowId].FinishJournalAsync("Completed", "done", timeout.Token);
        await supervisor.StopAsync(orders.FlowId, timeout.Token);
        await supervisor.StopAsync(invoices.FlowId, timeout.Token);

        using var db = fixture.Factory.CreateDbContext();
        Assert.Equal("Failed", (await db.Executions.SingleAsync(row => row.ExecutionId == orders.ExecutionId)).State);
        Assert.Equal("Completed", (await db.Executions.SingleAsync(row => row.ExecutionId == invoices.ExecutionId)).State);
        Assert.Equal(new[] { "Started", "Failed" }, (await db.ExecutionEvents.Where(row => row.Stage == "parse:orders")
            .OrderBy(row => row.CreatedUtcTicks).ToArrayAsync()).Select(row => row.State));
        Assert.Equal(new[] { "Started", "Succeeded" }, (await db.ExecutionEvents.Where(row => row.Stage == "parse:invoices")
            .OrderBy(row => row.CreatedUtcTicks).ToArrayAsync()).Select(row => row.State));
        Assert.Empty(await db.ExecutionEvents.Where(row => row.Stage == "recovery").ToArrayAsync());
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task RevokedJournalStopsWorkerAndDoesNotAffectIndependentWorker(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var orders = Context("orders", "run-1");
        var invoices = Context("invoices", "run-2");
        var workers = new Dictionary<string, WorkerProcess>();
        var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            async (flow, token) => workers[flow] = await WorkerProcess.StartAsync(flow, DotnetHost, typeof(Mulse.FlowWorker.Program).Assembly.Location, TimeSpan.FromSeconds(10), token));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        try
        {
            var first = await supervisor.EnsureStartedAsync(orders.FlowId, timeout.Token);
            var second = await supervisor.EnsureStartedAsync(invoices.FlowId, timeout.Token);
            var session = await supervisor.BeginFencedExecutionAsync(orders.FlowId, first.Generation!, new() { Id = orders.FlowId }, orders, pair.Journal, timeout.Token);
            var other = await supervisor.BeginFencedExecutionAsync(invoices.FlowId, second.Generation!, new() { Id = invoices.FlowId }, invoices, pair.Journal, timeout.Token);
            await supervisor.ConnectFencedJournalAsync(orders.FlowId, first.Generation!, session, timeout.Token);
            await supervisor.ConnectFencedJournalAsync(invoices.FlowId, second.Generation!, other, timeout.Token);
            await session.RevokeAsync();
            var rejectedProbe = await Record.ExceptionAsync(() => workers[orders.FlowId].ProbeJournalAsync("fetch:rejected", timeout.Token));
            Assert.True(rejectedProbe is null or IOException or InvalidOperationException or OperationCanceledException, rejectedProbe?.ToString());
            await workers[invoices.FlowId].ProbeJournalAsync("fetch:independent", timeout.Token);
            while (supervisor.GetStatuses().Single(row => row.FlowId == orders.FlowId).State is "Running" or "Draining")
                await Task.Delay(20, timeout.Token);
            var state = supervisor.GetStatuses().Single(row => row.FlowId == orders.FlowId).State;
            Assert.Contains(state, new[] { "Held", "Backoff" });
            using var db = fixture.Factory.CreateDbContext();
            Assert.Empty(await db.ExecutionEvents.Where(row => row.Stage == "fetch:rejected").ToArrayAsync());
            Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "fetch:independent").ToArrayAsync());
            Assert.Equal("Running", supervisor.GetStatuses().Single(row => row.FlowId == invoices.FlowId).State);
            if (state == "Held")
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.EnsureStartedAsync(orders.FlowId, timeout.Token));
                var cleanup = await Record.ExceptionAsync(() => supervisor.StopAsync(orders.FlowId, timeout.Token));
                Assert.True(cleanup is null or InvalidOperationException or WorkerCleanupException, cleanup?.ToString());
                Assert.Contains(supervisor.GetStatuses().Single(row => row.FlowId == orders.FlowId).State, new[] { "Stopped", "Held" });
            }
        }
        finally { await supervisor.DisposeAsync(); }
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task WorkerKilledAfterCommitDoesNotReplayJournalRequest(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context("orders", "run-1");
        WorkerProcess? worker = null;
        await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            async (flow, token) => worker = await WorkerProcess.StartAsync(flow, DotnetHost, typeof(Mulse.FlowWorker.Program).Assembly.Location, TimeSpan.FromSeconds(10), token));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var status = await supervisor.EnsureStartedAsync(context.FlowId, timeout.Token);
        var session = await supervisor.BeginFencedExecutionAsync(context.FlowId, status.Generation!, new() { Id = context.FlowId }, context, pair.Journal, timeout.Token);
        await supervisor.ConnectFencedJournalAsync(context.FlowId, status.Generation!, session, timeout.Token);
        using var process = Process.GetProcessById(status.ProcessId!.Value);
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        fixture.CommitFailure.OnCommitted = () =>
        {
            committed.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException("The post-commit barrier was not released.");
        };
        try
        {
            var probe = worker!.ProbeJournalAsync("fetch:lost-reply", timeout.Token);
            await committed.Task.WaitAsync(timeout.Token);
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(timeout.Token);
            fixture.CommitFailure.OnCommitted = null;
            release.Set();
            var error = await Record.ExceptionAsync(() => probe);
            Assert.True(error is IOException or OperationCanceledException, $"Unexpected probe outcome: {error}");
            Assert.False(timeout.IsCancellationRequested);
        }
        finally
        {
            fixture.CommitFailure.OnCommitted = null;
            release.Set();
        }
        while (supervisor.GetStatuses().Single().State is "Running" or "Draining") await Task.Delay(20, timeout.Token);
        Assert.Contains(Assert.Single(supervisor.GetStatuses()).State, new[] { "Backoff", "Held" });
        using var db = fixture.Factory.CreateDbContext();
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "fetch:lost-reply").ToArrayAsync());
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "recovery").ToArrayAsync());
        var execution = await db.Executions.SingleAsync();
        Assert.Equal("Held", execution.State);
        Assert.Null(execution.WorkerAssignment);
    }
}
