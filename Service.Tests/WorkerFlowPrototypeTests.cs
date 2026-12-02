using System.Runtime.InteropServices;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Mulse.WorkerProtocol;

namespace Service.Tests;

public sealed class WorkerFlowPrototypeTests
{
    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task SupervisedWorkerExecutesFetchParseRenderAndOneWayDelivery(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal(history: new FlowHistoryOptions { CaptureStagePayloads = true });
        var flow = new PipelineDefinition { Id = "prototype-orders" };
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
        var session = await supervisor.BeginFencedExecutionAsync(flow.Id, status.Generation!, flow, context, pair.Journal, timeout.Token);
        await supervisor.ConnectFencedJournalAsync(flow.Id, status.Generation!, session, timeout.Token);
        const string sample = "Mulse.SamplePlugin";
        const string test = "Service.WorkerTestHost";
        const string generation = "prototype";
        await worker!.LoadParsePackageAsync(sample, generation,
            Path.Combine(AppContext.BaseDirectory, "plugin-fixtures", sample, "net11.0", sample + ".dll"), timeout.Token);
        await worker.LoadParsePackageAsync(test, generation, typeof(Service.WorkerTestHost.ContextTestInstaller).Assembly.Location, timeout.Token);

        var empty = new WorkerBatchEnvelope([]);
        var fetched = await worker.InvokeStepAsync("fetch", context.ExecutionId, context.StartedAt, "fetch:catalog",
            new() { Module = "sample-plugin-typed-fetch" }, empty, [], timeout.Token, sample, generation);
        Assert.Equal(3, fetched.Payloads.Count);
        Assert.Contains("sku-001", Encoding.UTF8.GetString(fetched.Payloads[0]));
        var inputs = fetched.Payloads.Select(bytes => new MemoryStream(bytes, writable: false)).ToArray();
        (WorkerBatchEnvelope Envelope, IReadOnlyList<byte[]> Payloads, WorkerStageContext Context) parsed;
        try
        {
            parsed = await worker.InvokeStepAsync("parse", context.ExecutionId, context.StartedAt, "parse:catalog",
                new() { Module = "json-parse" }, fetched.Envelope, inputs, timeout.Token, context: fetched.Context);
        }
        finally { foreach (var input in inputs) input.Dispose(); }
        Assert.Equal(3, parsed.Payloads.Count);
        Assert.All(parsed.Envelope.Payloads, payload => Assert.Equal("Json", payload.Metadata["parsedFormat"]));
        inputs = parsed.Payloads.Select(bytes => new MemoryStream(bytes, writable: false)).ToArray();
        (WorkerBatchEnvelope Envelope, IReadOnlyList<byte[]> Payloads, WorkerStageContext Context) rendered;
        try
        {
            rendered = await worker.InvokeStepAsync("render", context.ExecutionId, context.StartedAt, "delivery:0:render",
                new() { Module = "sample-text-batch-render", Settings = new() { ["separator"] = "\n" } },
                parsed.Envelope, inputs, timeout.Token, sample, generation, parsed.Context);
        }
        finally { foreach (var input in inputs) input.Dispose(); }
        var text = Encoding.UTF8.GetString(Assert.Single(rendered.Payloads));
        Assert.Contains("sku-001", text);
        Assert.Contains("sku-002", text);
        Assert.Contains("sku-003", text);
        Assert.Equal("3", Assert.Single(rendered.Envelope.Payloads).Metadata["batch.count"]);

        var marker = Path.Combine(fixture.DirectoryPath, "prototype-delivery.txt");
        await using (var input = new MemoryStream(rendered.Payloads[0], writable: false))
            await worker.InvokeDeliveryStageAsync(context.ExecutionId, context.StartedAt, "delivery:0:deliver:0",
                new() { Module = "test-worker-marker-deliver", Settings = new() { ["marker"] = marker } },
                rendered.Envelope, [input], timeout.Token, test, generation, rendered.Context);
        Assert.Equal($"{flow.Id}|{context.ExecutionId}|1{Environment.NewLine}", await File.ReadAllTextAsync(marker, timeout.Token));
        await worker.FinishJournalAsync("Completed", "prototype completed", timeout.Token);
        await supervisor.StopAsync(flow.Id, timeout.Token);
        using var db = fixture.Factory.CreateDbContext();
        var execution = await db.Executions.AsNoTracking().SingleAsync();
        Assert.Equal("Completed", execution.State);
        Assert.Null(execution.WorkerAssignment);
        Assert.Null(execution.WorkerIncarnation);
        Assert.Equal("Succeeded", (await db.Deliveries.AsNoTracking().SingleAsync()).State);
        foreach (var stage in new[] { "fetch:catalog", "parse:catalog", "delivery:0:render", "delivery:0:deliver:0" })
            Assert.Equal(new[] { "Started", "Succeeded" }, (await db.ExecutionEvents.Where(row => row.Stage == stage)
                .OrderBy(row => row.CreatedUtcTicks).ToArrayAsync()).Select(row => row.State));
    }
}
