using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Service.ConfigValues;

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
        var order = await db.Executions.SingleAsync(row => row.ExecutionId == orders.ExecutionId, cancellationToken: TestContext.Current.CancellationToken);
        var invoice = await db.Executions.SingleAsync(row => row.ExecutionId == invoices.ExecutionId, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("Held", order.State);
        Assert.Null(order.WorkerAssignment);
        Assert.Equal("Running", invoice.State);
        Assert.NotNull(invoice.WorkerAssignment);
        var events = await db.ExecutionEvents.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains(events, row => row.Stage == "fetch:orders");
        Assert.Contains(events, row => row.Stage == "fetch:invoices");
        Assert.Contains(events, row => row.Stage == "fetch:still-running");
        Assert.Single(events, row => row.Stage == "recovery");
    }

    [Theory]
    [InlineData("parse")]
    [InlineData("render")]
    [InlineData("retry")]
    public async Task HostRejectsControlExecutionDifferentFromFencedJournal(string operation)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture("Sqlite");
        var pair = fixture.Journal();
        var orders = Context("orders", "run-1");
        var invoices = Context("invoices", "run-2");
        var workers = new Dictionary<string, WorkerProcess>();
        await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            async (flow, token) => workers[flow] = await WorkerProcess.StartAsync(flow, DotnetHost, typeof(Mulse.FlowWorker.Program).Assembly.Location, TimeSpan.FromSeconds(10), token));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        foreach (var context in new[] { orders, invoices })
        {
            var status = await supervisor.EnsureStartedAsync(context.FlowId, timeout.Token);
            var session = await supervisor.BeginFencedExecutionAsync(context.FlowId, status.Generation!, new() { Id = context.FlowId }, context, pair.Journal, timeout.Token);
            await supervisor.ConnectFencedJournalAsync(context.FlowId, status.Generation!, session, timeout.Token);
        }
        var envelope = new Mulse.WorkerProtocol.WorkerBatchEnvelope([]);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            if (operation == "parse")
                await workers[orders.FlowId].InvokeParseStageAsync("wrong-execution", orders.StartedAt, "parse:wrong", "json-parse", new Dictionary<string, string>(), envelope, [], [], timeout.Token);
            else if (operation == "render")
                await workers[orders.FlowId].InvokeRenderStageAsync("wrong-execution", orders.StartedAt, "render:wrong", "json-render", new Dictionary<string, string>(), envelope, [], timeout.Token);
            else
                await workers[orders.FlowId].ResumeParseRetryAsync("wrong-execution", "parse:wrong", timeout.Token);
        });
        Assert.Contains("does not match", error.Message, StringComparison.Ordinal);
        await workers[orders.FlowId].ProbeJournalAsync("fetch:still-running", timeout.Token);
        await workers[invoices.FlowId].ProbeJournalAsync("fetch:independent", timeout.Token);
        using var db = fixture.Factory.CreateDbContext();
        var order = await db.Executions.SingleAsync(row => row.ExecutionId == orders.ExecutionId, timeout.Token);
        var invoice = await db.Executions.SingleAsync(row => row.ExecutionId == invoices.ExecutionId, timeout.Token);
        Assert.Equal("Running", order.State);
        Assert.NotNull(order.WorkerAssignment);
        Assert.Equal("Running", invoice.State);
        Assert.NotNull(invoice.WorkerAssignment);
        Assert.Empty(await db.ExecutionEvents.Where(row => row.ExecutionKey == order.Key && row.Stage.EndsWith(":wrong")).ToArrayAsync(timeout.Token));
        Assert.Single(await db.ExecutionEvents.Where(row => row.ExecutionKey == order.Key && row.Stage == "fetch:still-running").ToArrayAsync(timeout.Token));
        Assert.Single(await db.ExecutionEvents.Where(row => row.ExecutionKey == invoice.Key && row.Stage == "fetch:independent").ToArrayAsync(timeout.Token));
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task RealWorkerRunsDiagnosticStageAfterFencedRetryAdmission(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context("orders", "run-1");
        var pipeline = new PipelineDefinition { Id = context.FlowId, Enabled = true };
        var retry = new FlowRetryState { FlowId = context.FlowId, ExecutionId = context.ExecutionId, StageId = "parse:records",
            PipelineSnapshot = pipeline, ExecutionStartedAt = context.StartedAt, AttemptsMade = 1 };
        await pair.Journal.BeginAsync(pipeline, context, TestContext.Current.CancellationToken);
        await pair.Journal.StageAsync(context, retry.StageId, "Failed", null, null, TestContext.Current.CancellationToken);
        await pair.Store.UpsertRetryStateAsync(retry, TestContext.Current.CancellationToken);
        await pair.Journal.FinishAsync(context, "Retrying", null, TestContext.Current.CancellationToken);
        WorkerProcess? worker = null;
        await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            async (flow, token) => worker = await WorkerProcess.StartAsync(flow, DotnetHost, typeof(Mulse.FlowWorker.Program).Assembly.Location, TimeSpan.FromSeconds(10), token));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var status = await supervisor.EnsureStartedAsync(context.FlowId, timeout.Token);
        var session = await supervisor.ResumeFencedExecutionAsync(context.FlowId, status.Generation!, retry, false, pair.Journal, timeout.Token);
        await supervisor.ConnectFencedJournalAsync(context.FlowId, status.Generation!, session, timeout.Token);
        var bytes = System.Text.Encoding.UTF8.GetBytes("{\"status\":\"ready\"}");
        var envelope = new Mulse.WorkerProtocol.WorkerBatchEnvelope(
            [new Mulse.WorkerProtocol.WorkerPayloadDescriptor("record.txt", "text/plain", bytes.Length, new Dictionary<string, string>())]);
        await using var input = new MemoryStream(bytes, writable: false);
        await using var output = new MemoryStream();
        await worker!.InvokeParseStageAsync(context.ExecutionId, context.StartedAt, retry.StageId, "json-parse",
            new Dictionary<string, string>(), envelope, [input], [output], timeout.Token);
        Assert.Equal("{\"status\":\"ready\"}", System.Text.Encoding.UTF8.GetString(output.ToArray()));
        await worker.FinishJournalAsync("Retrying", "continuation retained", timeout.Token);
        await supervisor.StopAsync(context.FlowId, timeout.Token);
        using var db = fixture.Factory.CreateDbContext();
        var execution = await db.Executions.SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal("Retrying", execution.State);
        Assert.Null(execution.WorkerAssignment);
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == retry.StageId && row.State == "Succeeded").ToArrayAsync(TestContext.Current.CancellationToken));
        Assert.Single(await db.Retries.ToArrayAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task RealWorkerResumesSavedParseContinuation(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal(encrypted: true);
        var context = Context("orders", "run-1");
        var pipeline = new PipelineDefinition
        {
            Id = context.FlowId, Enabled = true,
            Fetches = [new FetchNodeDefinition { Id = "files", Fetch = new() { Module = "unused-fetch" } }, new FetchNodeDefinition { Id = "other", Fetch = new() { Module = "unused-fetch" } }],
            Parses = [new ParseNodeDefinition { Id = "records", Parse = new() { Module = "json-parse" }, FetchNodeIds = ["files", "other"] }],
            Augments = [new() { Module = "augment" }],
            Deliveries = [new() { Render = new() { Module = "render" }, Delivers = [new() { Deliver = new() { Module = "deliver" } }] }]
        };
        var input = new IntegrationPayload("record.txt", BinaryData.FromString("{ \"status\" : \"ready\" }"), "application/json", new Dictionary<string, string> { ["sourceId"] = "old", ["key"] = "value" });
        var retry = new FlowRetryState { FlowId = context.FlowId, ExecutionId = context.ExecutionId, StageId = "parse:records",
            PipelineSnapshot = pipeline, ExecutionStartedAt = context.StartedAt, AttemptsMade = 1, ReplaySafeStage = true,
            ResolvedFetchPayloads = new() { ["files"] = [FlowOrchestrationPayloadSnapshot.Capture(input)], ["other"] = [FlowOrchestrationPayloadSnapshot.Capture(input)] } };
        await pair.Journal.BeginAsync(pipeline, context, TestContext.Current.CancellationToken);
        await pair.Journal.StageAsync(context, retry.StageId, "Failed", null, null, TestContext.Current.CancellationToken, true);
        await pair.Store.UpsertRetryStateAsync(retry, TestContext.Current.CancellationToken);
        await pair.Journal.FinishAsync(context, "Retrying", null, TestContext.Current.CancellationToken);
        WorkerProcess? worker = null;
        await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            async (flow, token) => worker = await WorkerProcess.StartAsync(flow, DotnetHost, typeof(Mulse.FlowWorker.Program).Assembly.Location, TimeSpan.FromSeconds(10), token));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var status = await supervisor.EnsureStartedAsync(context.FlowId, timeout.Token);
        var session = await supervisor.ResumeParseRetryAsync(context.FlowId, status.Generation!, retry, true, pair.Journal, timeout.Token);
        await supervisor.ConnectFencedJournalAsync(context.FlowId, status.Generation!, session, timeout.Token);
        Assert.Equal(2, await worker!.ResumeParseRetryAsync(context.ExecutionId, retry.StageId, timeout.Token));
        await supervisor.StopAsync(context.FlowId, timeout.Token);
        using (var db = fixture.Factory.CreateDbContext())
        {
            var execution = await db.Executions.SingleAsync(timeout.Token);
            Assert.Equal("Retrying", execution.State);
            Assert.Null(execution.WorkerAssignment);
            Assert.Single(await db.Retries.ToArrayAsync(timeout.Token));
            Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == retry.StageId && row.State == "Succeeded").ToArrayAsync(timeout.Token));
        }
        var restarted = fixture.Journal(encrypted: true);
        var saved = Assert.Single(restarted.Store.GetState().PendingRetries);
        Assert.False(saved.ReplaySafeStage);
        Assert.Equal(2, saved.ResolvedParsePayloads["records"].Count);
        foreach (var snapshot in saved.ResolvedParsePayloads["records"])
        {
            var payload = snapshot.Restore();
            Assert.Equal("record.json", payload.Name);
            Assert.Equal("{\"status\":\"ready\"}", payload.GetText());
            Assert.Equal("records", payload.Metadata["sourceId"]);
            Assert.Equal("value", payload.Metadata["key"]);
            Assert.Equal("json-parse", payload.Metadata["parsedBy"]);
        }
        var delivered = new List<IntegrationBatch>();
        var catalog = new FakeExecutableModuleCatalog()
            .AddFetch(new DelegateFetchModule("unused-fetch", (_, _, _, _) => throw new InvalidOperationException("Fetch was replayed.")))
            .AddParse(new DelegateParseModule("json-parse", (_, _, _, _) => throw new InvalidOperationException("Parse was replayed.")))
            .AddAugment(new DelegateAugmentModule("augment", (_, batch, _, _) => Task.FromResult(batch)))
            .AddRender(new DelegateRenderModule("render", (_, batch, _, _) => Task.FromResult(batch)))
            .AddDeliver(new DelegateDeliverModule("deliver", (_, batch, _, _) => { delivered.Add(batch); return Task.CompletedTask; }));
        var runtime = new FlowRuntime(new FakeFlowDefinitionService(pipeline), catalog, new FlowOrchestrationStateStore(restarted.Store),
            new FlowRetryStateStore(restarted.Store), new ConfigValueResolver(restarted.Store), TimeProvider.System,
            NullLogger<FlowRuntime>.Instance, restarted.Journal);
        var result = await runtime.ResumeRetryAsync(saved, timeout.Token);
        Assert.Equal(FlowExecutionOutcome.Completed, result!.Outcome);
        Assert.Equal(2, result.PayloadCount);
        Assert.Equal(2, Assert.Single(delivered).Count);
        Assert.All(delivered[0].Payloads, payload => Assert.Equal("records", payload.Metadata["sourceId"]));
        Assert.Empty(restarted.Store.GetState().PendingRetries);
        using var completed = fixture.Factory.CreateDbContext();
        Assert.Equal("Completed", (await completed.Executions.SingleAsync(timeout.Token)).State);
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(3, false)]
    public async Task WorkerLossDuringParseHandoffRetainsOutputAndRespectsCursor(int commitToInterrupt, bool held)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture("Sqlite");
        var pair = fixture.Journal();
        var context = Context("orders", "run-1");
        var pipeline = new PipelineDefinition
        {
            Id = context.FlowId, Fetches = [new FetchNodeDefinition { Id = "files" }],
            Parses = [new ParseNodeDefinition { Id = "records", Parse = new() { Module = "json-parse" }, FetchNodeIds = ["files"] }]
        };
        var input = new IntegrationPayload("record.txt", BinaryData.FromString("{\"value\":1}"), "application/json", new Dictionary<string, string>());
        var retry = new FlowRetryState { FlowId = context.FlowId, ExecutionId = context.ExecutionId, StageId = "parse:records",
            PipelineSnapshot = pipeline, ExecutionStartedAt = context.StartedAt,
            ResolvedFetchPayloads = new() { ["files"] = [FlowOrchestrationPayloadSnapshot.Capture(input)] } };
        await pair.Journal.BeginAsync(pipeline, context, TestContext.Current.CancellationToken);
        await pair.Journal.StageAsync(context, retry.StageId, "Failed", null, null, TestContext.Current.CancellationToken);
        await pair.Store.UpsertRetryStateAsync(retry, TestContext.Current.CancellationToken);
        await pair.Journal.FinishAsync(context, "Retrying", null, TestContext.Current.CancellationToken);
        WorkerProcess? worker = null;
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddConsole());
        await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, loggerFactory.CreateLogger<WorkerSupervisor>(),
            async (flow, token) => worker = await WorkerProcess.StartAsync(flow, DotnetHost, typeof(Mulse.FlowWorker.Program).Assembly.Location, TimeSpan.FromSeconds(10), token));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var status = await supervisor.EnsureStartedAsync(context.FlowId, timeout.Token);
        var session = await supervisor.ResumeParseRetryAsync(context.FlowId, status.Generation!, retry, false, pair.Journal, timeout.Token);
        await supervisor.ConnectFencedJournalAsync(context.FlowId, status.Generation!, session, timeout.Token);
        using var process = Process.GetProcessById(status.ProcessId!.Value);
        var commits = 0;
        fixture.CommitFailure.OnCommitted = () =>
        {
            if (Interlocked.Increment(ref commits) != commitToInterrupt) return;
            fixture.CommitFailure.OnCommitted = null;
            process.Kill(entireProcessTree: true);
            Assert.True(process.WaitForExit(5000), "The worker did not exit before the journal reply.");
        };
        try { await Assert.ThrowsAnyAsync<IOException>(() => worker!.ResumeParseRetryAsync(context.ExecutionId, retry.StageId, timeout.Token)); }
        finally { fixture.CommitFailure.OnCommitted = null; }
        while (supervisor.GetStatuses().Single().State is "Running" or "Draining") await Task.Delay(20, timeout.Token);
        Assert.Equal("Backoff", Assert.Single(supervisor.GetStatuses()).State);
        var restarted = fixture.Journal();
        var saved = Assert.Single(restarted.Store.GetState().PendingRetries);
        Assert.Equal("{\"value\":1}", Assert.Single(saved.ResolvedParsePayloads["records"]).Restore().GetText());
        Assert.Equal(held, await restarted.Journal.IsDeliveryHeldAsync(context.ExecutionId, timeout.Token));
        using var db = fixture.Factory.CreateDbContext();
        Assert.Null((await db.Executions.SingleAsync(timeout.Token)).WorkerAssignment);
        Assert.Equal(held ? 0 : 1, await db.ExecutionEvents.CountAsync(row => row.Stage == retry.StageId && row.State == "Succeeded", timeout.Token));
    }

    [Fact]
    public async Task WorkerHoldsFailedSavedParseAndRetainsContinuation()
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture("Sqlite");
        var pair = fixture.Journal();
        var context = Context("orders", "run-1");
        var pipeline = new PipelineDefinition
        {
            Id = context.FlowId, Fetches = [new FetchNodeDefinition { Id = "files" }],
            Parses = [new ParseNodeDefinition { Id = "records", Parse = new() { Module = "json-parse" }, FetchNodeIds = ["files"] }]
        };
        var input = new IntegrationPayload("bad.txt", BinaryData.FromString("not-json"), "application/json", new Dictionary<string, string>());
        var retry = new FlowRetryState { FlowId = context.FlowId, ExecutionId = context.ExecutionId, StageId = "parse:records",
            PipelineSnapshot = pipeline, ExecutionStartedAt = context.StartedAt, AttemptsMade = 1,
            ResolvedFetchPayloads = new() { ["files"] = [FlowOrchestrationPayloadSnapshot.Capture(input)] } };
        await pair.Journal.BeginAsync(pipeline, context, TestContext.Current.CancellationToken);
        await pair.Journal.StageAsync(context, retry.StageId, "Failed", null, null, TestContext.Current.CancellationToken);
        await pair.Store.UpsertRetryStateAsync(retry, TestContext.Current.CancellationToken);
        await pair.Journal.FinishAsync(context, "Retrying", null, TestContext.Current.CancellationToken);
        WorkerProcess? worker = null;
        await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            async (flow, token) => worker = await WorkerProcess.StartAsync(flow, DotnetHost, typeof(Mulse.FlowWorker.Program).Assembly.Location, TimeSpan.FromSeconds(10), token));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var status = await supervisor.EnsureStartedAsync(context.FlowId, timeout.Token);
        var session = await supervisor.ResumeParseRetryAsync(context.FlowId, status.Generation!, retry, false, pair.Journal, timeout.Token);
        await supervisor.ConnectFencedJournalAsync(context.FlowId, status.Generation!, session, timeout.Token);
        await Assert.ThrowsAsync<WorkerStageException>(() => worker!.ResumeParseRetryAsync(context.ExecutionId, retry.StageId, timeout.Token));
        await supervisor.StopAsync(context.FlowId, timeout.Token);
        using var db = fixture.Factory.CreateDbContext();
        Assert.Equal("Held", (await db.Executions.SingleAsync(timeout.Token)).State);
        Assert.Equal(retry.StageId, Assert.Single(pair.Store.GetState().PendingRetries).StageId);
        Assert.Single(await db.Retries.ToArrayAsync(timeout.Token));
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task RealWorkerCanFinishItsAssignedExecution(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context("orders", "run-1");
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, TestContext.Current.CancellationToken);
        WorkerProcess? worker = null;
        await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            async (flow, token) => worker = await WorkerProcess.StartAsync(flow, DotnetHost, typeof(Mulse.FlowWorker.Program).Assembly.Location, TimeSpan.FromSeconds(10), token));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var status = await supervisor.EnsureStartedAsync(context.FlowId, timeout.Token);
        var session = await supervisor.AssignFencedJournalAsync(context.FlowId, status.Generation!, context.ExecutionId, pair.Journal, timeout.Token);
        await supervisor.ConnectFencedJournalAsync(context.FlowId, status.Generation!, session, timeout.Token);
        await worker!.ProbeJournalAsync("fetch:source", timeout.Token);
        var inputBytes = System.Text.Encoding.UTF8.GetBytes("{\"status\":\"ready\"}");
        var inputEnvelope = new Mulse.WorkerProtocol.WorkerBatchEnvelope(
            [new Mulse.WorkerProtocol.WorkerPayloadDescriptor("record.txt", "text/plain", inputBytes.Length, new Dictionary<string, string>())]);
        await using var input = new MemoryStream(inputBytes, writable: false);
        await using var output = new MemoryStream();
        await worker.InvokeParseStageAsync(context.ExecutionId, context.StartedAt, "parse:records", "json-parse",
            new Dictionary<string, string>(), inputEnvelope, [input], [output], timeout.Token);
        await worker.FinishJournalAsync("Completed", "done", timeout.Token);
        await supervisor.StopAsync(context.FlowId, timeout.Token);
        using var db = fixture.Factory.CreateDbContext();
        var execution = await db.Executions.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("Completed", execution.State);
        Assert.Null(execution.WorkerAssignment);
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "fetch:source").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(new[] { "Started", "Succeeded" }, (await db.ExecutionEvents
            .Where(row => row.Stage == "parse:records").OrderBy(row => row.CreatedUtcTicks).ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken)).Select(row => row.State));
        Assert.Empty(await db.ExecutionEvents.Where(row => row.Stage == "recovery").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task FailedWorkerStageIsJournaledAndIndependentFlowCompletes(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var orders = Context("orders", "run-1");
        var invoices = Context("invoices", "run-2");
        await pair.Journal.BeginAsync(new() { Id = orders.FlowId }, orders, TestContext.Current.CancellationToken);
        await pair.Journal.BeginAsync(new() { Id = invoices.FlowId }, invoices, TestContext.Current.CancellationToken);
        var workers = new Dictionary<string, WorkerProcess>();
        await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            async (flow, token) => workers[flow] = await WorkerProcess.StartAsync(flow, DotnetHost,
                typeof(Mulse.FlowWorker.Program).Assembly.Location, TimeSpan.FromSeconds(10), token));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));

        foreach (var context in new[] { orders, invoices })
        {
            var status = await supervisor.EnsureStartedAsync(context.FlowId, timeout.Token);
            var session = await supervisor.AssignFencedJournalAsync(context.FlowId, status.Generation!, context.ExecutionId,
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
        Assert.Equal("Failed", (await db.Executions.SingleAsync(row => row.ExecutionId == orders.ExecutionId, cancellationToken: TestContext.Current.CancellationToken)).State);
        Assert.Equal("Completed", (await db.Executions.SingleAsync(row => row.ExecutionId == invoices.ExecutionId, cancellationToken: TestContext.Current.CancellationToken)).State);
        Assert.Equal(new[] { "Started", "Failed" }, (await db.ExecutionEvents.Where(row => row.Stage == "parse:orders")
            .OrderBy(row => row.CreatedUtcTicks).ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken)).Select(row => row.State));
        Assert.Equal(new[] { "Started", "Succeeded" }, (await db.ExecutionEvents.Where(row => row.Stage == "parse:invoices")
            .OrderBy(row => row.CreatedUtcTicks).ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken)).Select(row => row.State));
        Assert.Empty(await db.ExecutionEvents.Where(row => row.Stage == "recovery").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task RevokedJournalStopsWorkerAndDoesNotAffectIndependentWorker(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var orders = Context("orders", "run-1");
        var invoices = Context("invoices", "run-2");
        await pair.Journal.BeginAsync(new() { Id = orders.FlowId }, orders, TestContext.Current.CancellationToken);
        await pair.Journal.BeginAsync(new() { Id = invoices.FlowId }, invoices, TestContext.Current.CancellationToken);
        var workers = new Dictionary<string, WorkerProcess>();
        var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            async (flow, token) => workers[flow] = await WorkerProcess.StartAsync(flow, DotnetHost, typeof(Mulse.FlowWorker.Program).Assembly.Location, TimeSpan.FromSeconds(10), token));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        try
        {
            var first = await supervisor.EnsureStartedAsync(orders.FlowId, timeout.Token);
            var second = await supervisor.EnsureStartedAsync(invoices.FlowId, timeout.Token);
            var session = await supervisor.AssignFencedJournalAsync(orders.FlowId, first.Generation!, orders.ExecutionId, pair.Journal, timeout.Token);
            var other = await supervisor.AssignFencedJournalAsync(invoices.FlowId, second.Generation!, invoices.ExecutionId, pair.Journal, timeout.Token);
            await supervisor.ConnectFencedJournalAsync(orders.FlowId, first.Generation!, session, timeout.Token);
            await supervisor.ConnectFencedJournalAsync(invoices.FlowId, second.Generation!, other, timeout.Token);
            await session.RevokeAsync();
            var rejectedProbe = await Record.ExceptionAsync(() => workers[orders.FlowId].ProbeJournalAsync("fetch:rejected", timeout.Token));
            Assert.True(rejectedProbe is null or IOException or InvalidOperationException, rejectedProbe?.ToString());
            await workers[invoices.FlowId].ProbeJournalAsync("fetch:independent", timeout.Token);
            while (supervisor.GetStatuses().Single(row => row.FlowId == orders.FlowId).State is "Running" or "Draining")
                await Task.Delay(20, timeout.Token);
            var state = supervisor.GetStatuses().Single(row => row.FlowId == orders.FlowId).State;
            Assert.Contains(state, new[] { "Held", "Backoff" });
            using var db = fixture.Factory.CreateDbContext();
            Assert.Empty(await db.ExecutionEvents.Where(row => row.Stage == "fetch:rejected").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
            Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "fetch:independent").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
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
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, TestContext.Current.CancellationToken);
        WorkerProcess? worker = null;
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddConsole());
        await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, loggerFactory.CreateLogger<WorkerSupervisor>(),
            async (flow, token) => worker = await WorkerProcess.StartAsync(flow, DotnetHost, typeof(Mulse.FlowWorker.Program).Assembly.Location, TimeSpan.FromSeconds(10), token));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var status = await supervisor.EnsureStartedAsync(context.FlowId, timeout.Token);
        var session = await supervisor.AssignFencedJournalAsync(context.FlowId, status.Generation!, context.ExecutionId, pair.Journal, timeout.Token);
        await supervisor.ConnectFencedJournalAsync(context.FlowId, status.Generation!, session, timeout.Token);
        using var process = Process.GetProcessById(status.ProcessId!.Value);
        fixture.CommitFailure.OnCommitted = () =>
        {
            fixture.CommitFailure.OnCommitted = null;
            process.Kill(entireProcessTree: true);
            Assert.True(process.WaitForExit(5000), "The worker did not exit before the journal reply.");
        };
        try { await Assert.ThrowsAnyAsync<IOException>(() => worker!.ProbeJournalAsync("fetch:lost-reply", timeout.Token)); }
        finally { fixture.CommitFailure.OnCommitted = null; }
        while (supervisor.GetStatuses().Single().State is "Running" or "Draining") await Task.Delay(20, timeout.Token);
        Assert.Equal("Backoff", Assert.Single(supervisor.GetStatuses()).State);
        using var db = fixture.Factory.CreateDbContext();
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "fetch:lost-reply").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "recovery").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        var execution = await db.Executions.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("Held", execution.State);
        Assert.Null(execution.WorkerAssignment);
    }
}
