using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Service.Tests;

public sealed class WorkerFlowPrototypeRunnerTests
{
    public static IEnumerable<object[]> Cases()
    {
        foreach (var provider in WorkspacePersistenceTests.Providers())
        {
            yield return [provider[0], "success"];
            yield return [provider[0], "failure"];
            yield return [provider[0], "unsupported"];
            yield return [provider[0], "stateful"];
            yield return [provider[0], "outcome"];
            yield return [provider[0], "empty"];
            yield return [provider[0], "concurrent"];
            yield return [provider[0], "snapshot"];
            yield return [provider[0], "legacy-assignment"];
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task RunsRestrictedConfiguredFlowAndHoldsUncertainDelivery(string provider, string mode)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var marker = Path.Combine(fixture.DirectoryPath, "prototype-runner-effect");
        var delivery = new ModuleStepDefinition { Module = "test-worker-marker-deliver", Settings = new(StringComparer.OrdinalIgnoreCase) { ["marker"] = marker } };
        if (mode == "failure") delivery.Settings["mode"] = "fail-after-write";
        var fetch = new ModuleStepDefinition { Module = mode is "stateful" or "empty" or "snapshot" ? "test-stateful-root-fetch"
            : mode == "outcome" ? "test-outcome-fetch" : "sample-plugin-typed-fetch", Settings = new(StringComparer.OrdinalIgnoreCase) { ["marker"] = marker } };
        if (mode == "empty") fetch.Settings["mode"] = "empty";
        var signalName = "mulse-prototype-" + Guid.NewGuid().ToString("N");
        if (mode == "snapshot") { fetch.Settings["mode"] = "wait"; fetch.Settings["signal"] = signalName; }
        var flow = new PipelineDefinition
        {
            Id = "prototype-orders",
            Fetches = [new() { Id = "catalog", Fetch = fetch }],
            Parses = [new() { Id = "records", FetchNodeIds = ["catalog"], Parse = new() { Module = "json-parse" } }],
            Deliveries = [new() { Render = new() { Module = "sample-text-batch-render" },
                Delivers = [new() { Deliver = delivery, RequireConfirmation = mode == "unsupported" }] }]
        };
        var context = new FlowExecutionContext(flow.Id, Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow);
        await pair.Store.UpsertFlowAsync(flow, default);
        var options = new WorkerSupervisorOptions(1, 2, TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(100),
            TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1));
        var dotnet = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..",
            OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        WorkerProcess? worker = null;
        await using var supervisor = new WorkerSupervisor(options, TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            async (id, token) => worker = await WorkerProcess.StartAsync(id, dotnet, typeof(Mulse.FlowWorker.Program).Assembly.Location, TimeSpan.FromSeconds(10), token));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var status = await supervisor.EnsureStartedAsync(flow.Id, timeout.Token);
        const string sample = "Mulse.SamplePlugin";
        const string test = "Service.WorkerTestHost";
        const string generation = "prototype";
        var packages = new WorkerPrototypePackages(new(mode is "stateful" or "outcome" or "empty" or "snapshot" ? test : sample, generation),
            new(sample, generation), new(test, generation));
        if (mode == "success")
            await Assert.ThrowsAsync<InvalidOperationException>(() => WorkerFlowPrototype.RunAsync(worker!, context, flow, packages, timeout.Token));
        if (mode == "legacy-assignment")
        {
            await pair.Journal.BeginAsync(flow, context, timeout.Token);
            await Assert.ThrowsAsync<FlowDurabilityException>(() => supervisor.AssignFencedJournalAsync(flow.Id, status.Generation!, context.ExecutionId, pair.Journal, timeout.Token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => WorkerFlowPrototype.RunAsync(worker!, context, flow, packages, timeout.Token));
            await supervisor.StopAsync(flow.Id, timeout.Token);
            using var legacyDb = fixture.Factory.CreateDbContext();
            var localExecution = await legacyDb.Executions.AsNoTracking().SingleAsync();
            Assert.Equal("Running", localExecution.State);
            Assert.Null(localExecution.WorkerAssignment);
            Assert.Empty(await legacyDb.ExecutionEvents.Where(row => row.Stage.StartsWith("fetch:")).ToArrayAsync());
            Assert.Empty(await legacyDb.Deliveries.ToArrayAsync());
            Assert.False(File.Exists(marker));
            return;
        }
        var session = await supervisor.BeginFencedExecutionAsync(flow.Id, status.Generation!, flow, context, pair.Journal, timeout.Token);
        await supervisor.ConnectFencedJournalAsync(flow.Id, status.Generation!, session, timeout.Token);
        await worker!.LoadParsePackageAsync(sample, generation,
            Path.Combine(AppContext.BaseDirectory, "plugin-fixtures", sample, "net11.0", sample + ".dll"), timeout.Token);
        await worker.LoadParsePackageAsync(test, generation, typeof(Service.WorkerTestHost.ContextTestInstaller).Assembly.Location, timeout.Token);
        if (mode == "success")
        {
            var wrongExecution = new FlowExecutionContext(flow.Id, "wrong-execution", context.StartedAt);
            await Assert.ThrowsAsync<InvalidOperationException>(() => WorkerFlowPrototype.RunAsync(worker, wrongExecution, flow, packages, timeout.Token));
            var stateful = new FlowExecutionContext(flow.Id, context.ExecutionId, context.StartedAt);
            stateful.RecordDeliveryFailure("previous failure");
            await Assert.ThrowsAsync<NotSupportedException>(() => WorkerFlowPrototype.RunAsync(worker, stateful, flow, packages, timeout.Token));
            delivery.Settings["oversized"] = new string('x', 4097);
            await Assert.ThrowsAsync<InvalidDataException>(() => WorkerFlowPrototype.RunAsync(worker, context, flow, packages, timeout.Token));
            delivery.Settings.Remove("oversized");
            delivery.Settings["marker"] = Path.Combine(fixture.DirectoryPath, "wrong-effect");
            var mismatch = await Assert.ThrowsAsync<FlowDurabilityException>(() => WorkerFlowPrototype.RunAsync(worker, context, flow, packages, timeout.Token));
            Assert.Contains("differs", mismatch.Message);
            Assert.DoesNotContain(delivery.Settings["marker"], mismatch.Message);
            delivery.Settings["marker"] = marker;
            var wrongStart = new FlowExecutionContext(flow.Id, context.ExecutionId, context.StartedAt.AddSeconds(1));
            await Assert.ThrowsAsync<FlowDurabilityException>(() => WorkerFlowPrototype.RunAsync(worker, wrongStart, flow, packages, timeout.Token));
            var route = flow.Deliveries[0];
            flow.Deliveries[0] = new DeliveryRouteDefinition
            {
                Render = route.Render,
                Delivers = [new() { Deliver = new() { Module = delivery.Module, Settings = new(delivery.Settings, StringComparer.Ordinal) } }]
            };
            await Assert.ThrowsAsync<NotSupportedException>(() => WorkerFlowPrototype.RunAsync(worker, context, flow, packages, timeout.Token));
            flow.Deliveries[0] = route;
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WorkerFlowPrototype.RunAsync(worker, context, flow, packages, cancelled.Token));
            }
            Assert.False(File.Exists(marker));
            using (var before = fixture.Factory.CreateDbContext())
                Assert.Empty(await before.ExecutionEvents.Where(row => row.Stage.StartsWith("fetch:")).ToArrayAsync());
            var result = await WorkerFlowPrototype.RunAsync(worker, context, flow, packages, timeout.Token);
            Assert.Equal(3, result.ParsedPayloadCount);
            var text = Encoding.UTF8.GetString(Assert.Single(result.RenderedPayloads));
            Assert.Contains("sku-001", text);
            Assert.Contains("sku-002", text);
            Assert.Contains("sku-003", text);
            Assert.Equal("records", Assert.Single(result.Rendered.Payloads).Metadata["sourceId"]);
            await Assert.ThrowsAsync<InvalidOperationException>(() => WorkerFlowPrototype.RunAsync(worker, context, flow, packages, timeout.Token));
            await worker.FinishJournalAsync("Completed", "prototype completed", timeout.Token);
        }
        else if (mode == "snapshot")
        {
            await using var signal = new NamedPipeServerStream(signalName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            var run = WorkerFlowPrototype.RunAsync(worker, context, flow, packages, timeout.Token);
            await signal.WaitForConnectionAsync(timeout.Token);
            var ready = new byte[1];
            await signal.ReadExactlyAsync(ready, timeout.Token);
            Assert.Equal(1, ready[0]);
            delivery.Settings["marker"] = Path.Combine(fixture.DirectoryPath, "unexpected-effect");
            delivery.Settings["oversized"] = new string('x', 4097);
            await signal.WriteAsync(new byte[] { 1 }, timeout.Token);
            var result = await run.WaitAsync(timeout.Token);
            Assert.Equal(1, result.ParsedPayloadCount);
            Assert.False(File.Exists(delivery.Settings["marker"]));
            await worker.FinishJournalAsync("Completed", "prototype completed", timeout.Token);
        }
        else if (mode == "concurrent")
        {
            var attempts = Enumerable.Range(0, 2).Select(_ => Task.Run(async () =>
                await Record.ExceptionAsync(() => WorkerFlowPrototype.RunAsync(worker, context, flow, packages, timeout.Token)))).ToArray();
            var outcomes = await Task.WhenAll(attempts);
            Assert.Single(outcomes, error => error is null);
            Assert.Single(outcomes, error => error is InvalidOperationException);
            await worker.FinishJournalAsync("Completed", "prototype completed", timeout.Token);
        }
        else if (mode == "empty")
        {
            var result = await WorkerFlowPrototype.RunAsync(worker, context, flow, packages, timeout.Token);
            Assert.Equal(0, result.ParsedPayloadCount);
            Assert.Empty(result.RenderedPayloads);
            Assert.False(File.Exists(marker));
            await worker.FinishJournalAsync("Completed", "prototype completed", timeout.Token);
        }
        else if (mode == "failure")
        {
            var error = await Assert.ThrowsAsync<WorkerStageException>(() => WorkerFlowPrototype.RunAsync(worker, context, flow, packages, timeout.Token));
            Assert.Contains("requires reconciliation", error.Message);
            await Assert.ThrowsAsync<InvalidOperationException>(() => WorkerFlowPrototype.RunAsync(worker, context, flow, packages, timeout.Token));
        }
        else if (mode == "outcome")
        {
            var error = await Assert.ThrowsAsync<WorkerStageException>(() => WorkerFlowPrototype.RunAsync(worker, context, flow, packages, timeout.Token));
            Assert.Contains("fetch was not invoked", error.Message);
            Assert.False(File.Exists(marker));
        }
        else
        {
            await Assert.ThrowsAsync<NotSupportedException>(() => WorkerFlowPrototype.RunAsync(worker, context, flow, packages, timeout.Token));
            Assert.False(File.Exists(marker));
        }
        await supervisor.StopAsync(flow.Id, timeout.Token);
        using var db = fixture.Factory.CreateDbContext();
        var execution = await db.Executions.AsNoTracking().SingleAsync();
        Assert.Equal(mode is "success" or "empty" or "concurrent" or "snapshot" ? "Completed" : "Held", execution.State);
        Assert.Null(execution.WorkerAssignment);
        if (mode is "unsupported" or "stateful" or "outcome" or "empty" or "legacy-assignment")
        {
            Assert.Empty(await db.Deliveries.ToArrayAsync());
            Assert.Empty(await db.ExecutionEvents.Where(row => row.Stage.StartsWith("parse:")).ToArrayAsync());
            var fetchEvents = await db.ExecutionEvents.Where(row => row.Stage.StartsWith("fetch:")).OrderBy(row => row.CreatedUtcTicks).ToArrayAsync();
            Assert.Equal(mode is "unsupported" or "legacy-assignment" ? Array.Empty<string>() : mode is "stateful" or "empty" ? ["Started", "Succeeded"] : ["Started", "Failed"],
                fetchEvents.Select(row => row.State));
        }
        else
        {
            Assert.Equal($"{flow.Id}|{context.ExecutionId}|1{Environment.NewLine}", await File.ReadAllTextAsync(marker, timeout.Token));
            Assert.Equal(mode is "success" or "concurrent" or "snapshot" ? "Succeeded" : "Unknown", (await db.Deliveries.SingleAsync()).State);
            Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "fetch:catalog" && row.State == "Started").ToArrayAsync());
        }
    }
}
