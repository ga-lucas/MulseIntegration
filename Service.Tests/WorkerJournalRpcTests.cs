using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Mulse.Persistence;
using Mulse.WorkerProtocol;

namespace Service.Tests;

public sealed class WorkerJournalRpcTests
{
    private const string Flow = "orders";
    private const string Execution = "run-1";
    private const string Generation = "generation-1";
    private static FlowExecutionContext Context() => new(Flow, Execution, DateTimeOffset.UtcNow);
    private static string Token() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    private static async Task<(NamedPipeServerStream Server, NamedPipeClientStream Client)> PipesAsync(CancellationToken cancellationToken)
    {
        var name = "mulse-journal-test-" + Guid.NewGuid().ToString("N");
        var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var wait = server.WaitForConnectionAsync(cancellationToken);
        await client.ConnectAsync(cancellationToken);
        await wait;
        return (server, client);
    }

    private static async Task<WorkerJournalSession> SessionAsync(FlowJournal journal)
    {
        var context = Context();
        await journal.BeginAsync(new() { Id = Flow }, context, default);
        var incarnation = Guid.NewGuid();
        var assignment = await journal.SeedLegacyWorkerAssignmentAsync(Flow, Execution, incarnation, default);
        return new WorkerJournalSession(new FencedWorkerExecutionJournal(journal, incarnation, assignment), Flow, Execution, Generation);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task AuthenticatedStageWritesUsePersistedSession(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var session = await SessionAsync(pair.Journal);
        var token = Token();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var (serverPipe, clientPipe) = await PipesAsync(timeout.Token);
        var serving = new WorkerJournalRpcServer(session, token).ServeAsync(serverPipe, timeout.Token);
        var client = await WorkerJournalClient.ConnectAsync(clientPipe, token, Flow, Execution, Generation, timeout.Token);
        await client.StageAsync("fetch:source", "Started", null, false, timeout.Token);
        await client.StageAsync("fetch:source", "Succeeded", "done", false, timeout.Token);
        await client.DisposeAsync();
        await Assert.ThrowsAsync<EndOfStreamException>(() => serving);
        using var db = fixture.Factory.CreateDbContext();
        Assert.Equal(new[] { "Started", "Succeeded" }, (await db.ExecutionEvents.Where(row => row.Stage == "fetch:source").OrderBy(row => row.CreatedUtcTicks).ToArrayAsync()).Select(row => row.State));
        Assert.NotNull((await db.Executions.SingleAsync()).WorkerAssignment);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task DeliveryIntentAndStateTransitionsAreFencedAndNeverReplayed(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var session = await SessionAsync(pair.Journal);
        var token = Token();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var (serverPipe, clientPipe) = await PipesAsync(timeout.Token);
        var serving = new WorkerJournalRpcServer(session, token).ServeAsync(serverPipe, timeout.Token);
        var client = await WorkerJournalClient.ConnectAsync(clientPipe, token, Flow, Execution, Generation, timeout.Token);
        var bytes = System.Text.Encoding.UTF8.GetBytes("delivery payload");
        var envelope = new WorkerBatchEnvelope([new WorkerPayloadDescriptor("delivery.txt", "text/plain", bytes.Length,
            new Dictionary<string, string> { ["source"] = "worker" })]);
        var action = new WorkerDeliveryAction("file-system-deliver", "Target", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["path"] = "outbox", ["mode"] = "replace"
        }, true, new WorkerReceiptRetry(3, TimeSpan.FromSeconds(2).Ticks, 2, TimeSpan.FromSeconds(8).Ticks), false);
        await using var payload = new MemoryStream(bytes, writable: false);
        var prepared = await client.PrepareDeliveryIntentAsync("delivery:0:deliver:0", action, envelope, [payload], timeout.Token);
        Assert.NotEqual(Guid.Empty, prepared.Id);
        Assert.Equal("Prepared", prepared.State);
        await client.DeliveryStateAsync("delivery:0:deliver:0", "InFlight", timeout.Token);
        await client.DeliveryStateAsync("delivery:0:deliver:0", "Succeeded", timeout.Token);
        payload.Position = 0;
        var completed = await client.PrepareDeliveryIntentAsync("delivery:0:deliver:0", action, envelope, [payload], timeout.Token);
        Assert.Equal(prepared.Id, completed.Id);
        Assert.Equal("Succeeded", completed.State);
        await client.DisposeAsync();
        await Assert.ThrowsAsync<EndOfStreamException>(() => serving);
        using var db = fixture.Factory.CreateDbContext();
        var delivery = Assert.Single(await db.Deliveries.ToArrayAsync());
        Assert.Equal("Succeeded", delivery.State);
        Assert.Equal(WorkspaceDocument.Identity(Execution, "delivery:0:deliver:0"), delivery.Key);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task LostDeliveryIntentAcknowledgementIsNotRetried(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var session = await SessionAsync(pair.Journal);
        var token = Token();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var (serverPipe, clientPipe) = await PipesAsync(timeout.Token);
        var serving = new WorkerJournalRpcServer(session, token).ServeAsync(serverPipe, timeout.Token);
        var client = await WorkerJournalClient.ConnectAsync(clientPipe, token, Flow, Execution, Generation, timeout.Token);
        fixture.CommitFailure.OnCommitted = clientPipe.Dispose;
        var bytes = System.Text.Encoding.UTF8.GetBytes("delivery payload");
        var envelope = new WorkerBatchEnvelope([new WorkerPayloadDescriptor("delivery.txt", "text/plain", bytes.Length, new Dictionary<string, string>())]);
        await using var payload = new MemoryStream(bytes, writable: false);
        var action = new WorkerDeliveryAction("file-system-deliver", null, new Dictionary<string, string>(), false, null, false);
        try
        {
            var failure = await Assert.ThrowsAsync<IOException>(() => client.PrepareDeliveryIntentAsync(
                "delivery:lost-ack", action, envelope, [payload], timeout.Token));
            Assert.Contains("not retried", failure.Message);
        }
        finally { fixture.CommitFailure.OnCommitted = null; }
        await Assert.ThrowsAnyAsync<IOException>(() => serving);
        using var db = fixture.Factory.CreateDbContext();
        Assert.Equal("Prepared", Assert.Single(await db.Deliveries.ToArrayAsync()).State);
    }

    [Fact]
    public async Task ResponseCapturingDeliveryIsRejectedBeforeIntentIsCreated()
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture("Sqlite");
        var pair = fixture.Journal();
        var session = await SessionAsync(pair.Journal);
        var token = Token();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var (serverPipe, clientPipe) = await PipesAsync(timeout.Token);
        await using var client = clientPipe;
        var serving = new WorkerJournalRpcServer(session, token).ServeAsync(serverPipe, timeout.Token);
        await WorkerJournalProtocol.WriteAsync(client, new("hello", WorkerJournalProtocol.Version, 0, token, Flow, Execution, Generation), timeout.Token);
        Assert.Equal("ready", (await WorkerJournalProtocol.ReadAsync(client, timeout.Token)).Type);
        var action = new WorkerDeliveryAction("request-response", "reply", new Dictionary<string, string>(), false, null, false);
        await WorkerJournalProtocol.WriteAsync(client, new("delivery-prepare", WorkerJournalProtocol.Version, 1,
            FlowId: Flow, ExecutionId: Execution, Generation: Generation, Stage: "delivery:response",
            HasBatch: true, DeliveryAction: action, ExpectsResponse: true), timeout.Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => serving);
        using var db = fixture.Factory.CreateDbContext();
        Assert.Empty(await db.Deliveries.ToArrayAsync());
    }

    [Fact]
    public async Task BatchIsNotPersistedWhenStageCaptureIsDisabled()
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture("Sqlite");
        var pair = fixture.Journal(history: new FlowHistoryOptions { CaptureStagePayloads = false });
        var session = await SessionAsync(pair.Journal);
        var token = Token();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var (serverPipe, clientPipe) = await PipesAsync(timeout.Token);
        var serving = new WorkerJournalRpcServer(session, token).ServeAsync(serverPipe, timeout.Token);
        var client = await WorkerJournalClient.ConnectAsync(clientPipe, token, Flow, Execution, Generation, timeout.Token);
        var envelope = new WorkerBatchEnvelope([new WorkerPayloadDescriptor("input", "text/plain", 3, new Dictionary<string, string>())]);
        await using var payload = new MemoryStream([1, 2, 3]);
        await client.StageWithBatchAsync("parse:input", "Started", null, false, envelope, [payload], timeout.Token);
        await client.DisposeAsync();
        await Assert.ThrowsAsync<EndOfStreamException>(() => serving);
        using var db = fixture.Factory.CreateDbContext();
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "parse:input").ToArrayAsync());
        Assert.Empty(await db.Messages.ToArrayAsync());
    }

    [Fact]
    public async Task LargeBatchSnapshotUsesHostEncryption()
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture("Sqlite");
        var pair = fixture.Journal(history: new FlowHistoryOptions { CaptureStagePayloads = true });
        await pair.Store.SetEncryptionAsync(true, default);
        var session = await SessionAsync(pair.Journal);
        var token = Token();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var (serverPipe, clientPipe) = await PipesAsync(timeout.Token);
        var serving = new WorkerJournalRpcServer(session, token).ServeAsync(serverPipe, timeout.Token);
        var client = await WorkerJournalClient.ConnectAsync(clientPipe, token, Flow, Execution, Generation, timeout.Token);
        var bytes = new byte[10 * 1024 * 1024];
        RandomNumberGenerator.Fill(bytes);
        var envelope = new WorkerBatchEnvelope([new WorkerPayloadDescriptor("input", "application/octet-stream", bytes.Length, new Dictionary<string, string>())]);
        await using var payload = new MemoryStream(bytes, writable: false);
        await client.StageWithBatchAsync("parse:large", "Started", null, false, envelope, [payload], timeout.Token);
        await client.DisposeAsync();
        await Assert.ThrowsAsync<EndOfStreamException>(() => serving);
        using (var encrypted = fixture.Factory.CreateDbContext())
        {
            var saved = await encrypted.Messages.SingleAsync();
            Assert.DoesNotContain(Convert.ToBase64String(bytes.AsSpan(0, 100)), System.Text.Encoding.UTF8.GetString(saved.Payload));
        }
        await pair.Store.SetEncryptionAsync(false, timeout.Token);
        using var db = fixture.Factory.CreateDbContext();
        var snapshot = System.Text.Json.JsonSerializer.Deserialize<Mulse.Modules.Execution.FlowOrchestrationPayloadSnapshot[]>(
            (await db.Messages.SingleAsync()).Payload, System.Text.Json.JsonSerializerOptions.Web)!;
        Assert.Equal(bytes, Assert.Single(snapshot).Restore().Content.ToArray());
    }

    [Fact]
    public async Task CorruptBatchCannotWriteStageOrSnapshot()
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture("Sqlite");
        var pair = fixture.Journal(history: new FlowHistoryOptions { CaptureStagePayloads = true });
        var session = await SessionAsync(pair.Journal);
        var token = Token();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var (serverPipe, clientPipe) = await PipesAsync(timeout.Token);
        await using var client = clientPipe;
        var serving = new WorkerJournalRpcServer(session, token).ServeAsync(serverPipe, timeout.Token);
        await WorkerJournalProtocol.WriteAsync(client, new("hello", WorkerJournalProtocol.Version, 0, token, Flow, Execution, Generation), timeout.Token);
        Assert.Equal("ready", (await WorkerJournalProtocol.ReadAsync(client, timeout.Token)).Type);
        await WorkerJournalProtocol.WriteAsync(client, new("stage", WorkerJournalProtocol.Version, 1, FlowId: Flow, ExecutionId: Execution,
            Generation: Generation, Stage: "parse:corrupt", State: "Started", HasBatch: true), timeout.Token);
        var envelope = new WorkerBatchEnvelope([new WorkerPayloadDescriptor("input", "text/plain", 3, new Dictionary<string, string>())]);
        await WorkerBatchProtocol.WriteEnvelopeAsync(client, envelope, timeout.Token);
        await using var payload = new MemoryStream([1, 2, 3]);
        await using var frame = new MemoryStream();
        await WorkerPayloadTransfer.WriteAsync(frame, payload, 3, timeout.Token);
        var corrupted = frame.ToArray();
        corrupted[^1] ^= 1;
        await client.WriteAsync(corrupted, timeout.Token);
        await client.FlushAsync(timeout.Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => serving);
        using var db = fixture.Factory.CreateDbContext();
        Assert.Empty(await db.ExecutionEvents.Where(row => row.Stage == "parse:corrupt").ToArrayAsync());
        Assert.Empty(await db.Messages.ToArrayAsync());
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task BatchCommitWithoutReplyIsNotRetried(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal(history: new FlowHistoryOptions { CaptureStagePayloads = true });
        var session = await SessionAsync(pair.Journal);
        var token = Token();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var (serverPipe, clientPipe) = await PipesAsync(timeout.Token);
        var serving = new WorkerJournalRpcServer(session, token).ServeAsync(serverPipe, timeout.Token);
        await using var client = await WorkerJournalClient.ConnectAsync(clientPipe, token, Flow, Execution, Generation, timeout.Token);
        var envelope = new WorkerBatchEnvelope([new WorkerPayloadDescriptor("input", "text/plain", 3, new Dictionary<string, string>())]);
        await using var payload = new MemoryStream([1, 2, 3]);
        fixture.CommitFailure.OnCommitted = clientPipe.Dispose;
        try
        {
            var failure = await Assert.ThrowsAsync<IOException>(() => client.StageWithBatchAsync("parse:input", "Started", null, false, envelope, [payload], timeout.Token));
            Assert.Contains("outcome is unknown", failure.Message);
        }
        finally { fixture.CommitFailure.OnCommitted = null; }
        await Assert.ThrowsAnyAsync<IOException>(() => serving);
        payload.Position = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.StageWithBatchAsync("parse:input", "Started", null, false, envelope, [payload], timeout.Token));
        using var db = fixture.Factory.CreateDbContext();
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "parse:input").ToArrayAsync());
        Assert.Single(await db.Messages.Where(row => row.Channel == "parse:input:Started").ToArrayAsync());
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task SeparateProcessCanWriteThroughAuthenticatedFencedChannel(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var session = await SessionAsync(pair.Journal);
        var token = Token();
        var name = "mulse-journal-process-" + Guid.NewGuid().ToString("N");
        await using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var dotnet = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..",
            OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        using var process = new Process { StartInfo = new ProcessStartInfo(dotnet) { UseShellExecute = false, RedirectStandardInput = true } };
        process.StartInfo.ArgumentList.Add(typeof(Service.WorkerTestHost.Program).Assembly.Location);
        process.StartInfo.ArgumentList.Add("journal-client");
        process.StartInfo.ArgumentList.Add(name);
        process.StartInfo.ArgumentList.Add(Flow);
        process.StartInfo.ArgumentList.Add(Execution);
        process.StartInfo.ArgumentList.Add(Generation);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Assert.True(process.Start());
        try
        {
            await process.StandardInput.WriteLineAsync(token.AsMemory(), timeout.Token);
            process.StandardInput.Close();
            await pipe.WaitForConnectionAsync(timeout.Token);
            var serving = new WorkerJournalRpcServer(session, token).ServeAsync(pipe, timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            Assert.Equal(0, process.ExitCode);
            await Assert.ThrowsAsync<EndOfStreamException>(() => serving);
        }
        finally
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
        }
        using var db = fixture.Factory.CreateDbContext();
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "fetch:process" && row.State == "Started").ToArrayAsync());
        Assert.NotNull((await db.Executions.SingleAsync()).WorkerAssignment);
    }

    [Theory]
    [InlineData("token")]
    [InlineData("flow")]
    [InlineData("execution")]
    [InlineData("generation")]
    public async Task WrongAuthenticationOrIdentityCannotWrite(string variant)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture("Sqlite");
        var pair = fixture.Journal();
        var session = await SessionAsync(pair.Journal);
        var token = Token();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var (serverPipe, clientPipe) = await PipesAsync(timeout.Token);
        var serving = new WorkerJournalRpcServer(session, token).ServeAsync(serverPipe, timeout.Token);
        await Assert.ThrowsAnyAsync<IOException>(() => WorkerJournalClient.ConnectAsync(clientPipe,
            variant == "token" ? Token() : token, variant == "flow" ? "invoices" : Flow,
            variant == "execution" ? "run-2" : Execution, variant == "generation" ? "stale" : Generation, timeout.Token));
        if (variant == "token") await Assert.ThrowsAsync<InvalidDataException>(() => serving);
        else await Assert.ThrowsAsync<InvalidOperationException>(() => serving);
        using var db = fixture.Factory.CreateDbContext();
        Assert.Single(await db.ExecutionEvents.ToArrayAsync());
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("identity")]
    [InlineData("version")]
    [InlineData("replay-safe")]
    public async Task InvalidRequestCannotMutateJournal(string variant)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture("Sqlite");
        var pair = fixture.Journal();
        var session = await SessionAsync(pair.Journal);
        var token = Token();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var (serverPipe, clientPipe) = await PipesAsync(timeout.Token);
        await using var client = clientPipe;
        var serving = new WorkerJournalRpcServer(session, token).ServeAsync(serverPipe, timeout.Token);
        await WorkerJournalProtocol.WriteAsync(client, new("hello", WorkerJournalProtocol.Version, 0, token, Flow, Execution, Generation), timeout.Token);
        Assert.Equal("ready", (await WorkerJournalProtocol.ReadAsync(client, timeout.Token)).Type);
        await WorkerJournalProtocol.WriteAsync(client, new("stage", WorkerJournalProtocol.Version, 1, FlowId: Flow, ExecutionId: Execution, Generation: Generation, Stage: "first", State: "Started"), timeout.Token);
        Assert.Equal("ok", (await WorkerJournalProtocol.ReadAsync(client, timeout.Token)).Type);
        await WorkerJournalProtocol.WriteAsync(client, new("stage", variant == "version" ? 99 : WorkerJournalProtocol.Version,
            variant == "duplicate" ? 1 : 2, FlowId: variant == "identity" ? "invoices" : Flow,
            ExecutionId: Execution, Generation: Generation, Stage: "invalid", State: "Started", ReplaySafe: variant == "replay-safe"), timeout.Token);
        if (variant == "identity") await Assert.ThrowsAsync<InvalidOperationException>(() => serving);
        else await Assert.ThrowsAsync<InvalidDataException>(() => serving);
        using var db = fixture.Factory.CreateDbContext();
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "first").ToArrayAsync());
        Assert.Empty(await db.ExecutionEvents.Where(row => row.Stage == "invalid").ToArrayAsync());
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task CommitWithoutReplyIsNotRetriedAndRequiresInspection(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var session = await SessionAsync(pair.Journal);
        var token = Token();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var (serverPipe, clientPipe) = await PipesAsync(timeout.Token);
        var serving = new WorkerJournalRpcServer(session, token).ServeAsync(serverPipe, timeout.Token);
        var client = await WorkerJournalClient.ConnectAsync(clientPipe, token, Flow, Execution, Generation, timeout.Token);
        fixture.CommitFailure.OnCommitted = clientPipe.Dispose;
        try
        {
            var failure = await Assert.ThrowsAsync<IOException>(() => client.StageAsync("fetch:source", "Started", null, false, timeout.Token));
            Assert.Contains("outcome is unknown", failure.Message);
        }
        finally { fixture.CommitFailure.OnCommitted = null; }
        await Assert.ThrowsAnyAsync<IOException>(() => serving);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.StageAsync("fetch:source", "Started", null, false, timeout.Token));
        await client.DisposeAsync();
        using var db = fixture.Factory.CreateDbContext();
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "fetch:source").ToArrayAsync());
        Assert.NotNull((await db.Executions.SingleAsync()).WorkerAssignment);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task AuthenticatedConnectionCannotWriteAfterAssignmentReplacement(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var session = await SessionAsync(pair.Journal);
        Guid incarnation;
        Guid assignment;
        using (var db = fixture.Factory.CreateDbContext())
        {
            var saved = await db.Executions.SingleAsync();
            incarnation = saved.WorkerIncarnation!.Value;
            assignment = saved.WorkerAssignment!.Value;
        }
        var token = Token();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var (serverPipe, clientPipe) = await PipesAsync(timeout.Token);
        var serving = new WorkerJournalRpcServer(session, token).ServeAsync(serverPipe, timeout.Token);
        await using var client = await WorkerJournalClient.ConnectAsync(clientPipe, token, Flow, Execution, Generation, timeout.Token);
        await pair.Journal.ClearLegacyWorkerAssignmentAsync(Flow, Execution, incarnation, assignment, default);
        var replacement = await pair.Journal.SeedLegacyWorkerAssignmentAsync(Flow, Execution, incarnation, default);
        await Assert.ThrowsAsync<IOException>(() => client.StageAsync("stale", "Started", null, false, timeout.Token));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => serving);
        await pair.Journal.StageForWorkerAsync(Context(), "current", "Started", null, null, incarnation, replacement, default);
        using var after = fixture.Factory.CreateDbContext();
        Assert.Empty(await after.ExecutionEvents.Where(row => row.Stage == "stale").ToArrayAsync());
        Assert.Single(await after.ExecutionEvents.Where(row => row.Stage == "current").ToArrayAsync());
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task RevocationAndSingleFlightFenceAnAdmittedRpc(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var session = await SessionAsync(pair.Journal);
        var token = Token();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var (serverPipe, clientPipe) = await PipesAsync(timeout.Token);
        var serving = new WorkerJournalRpcServer(session, token).ServeAsync(serverPipe, timeout.Token);
        var client = await WorkerJournalClient.ConnectAsync(clientPipe, token, Flow, Execution, Generation, timeout.Token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Failure.OnExecutionEventWrite = async cancellationToken =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
        };
        var write = client.StageAsync("fetch:source", "Started", null, false, timeout.Token);
        try
        {
            await entered.Task.WaitAsync(timeout.Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.StageAsync("other", "Started", null, false, timeout.Token));
            var drain = session.RevokeAsync();
            Assert.False(drain.IsCompleted);
            fixture.Failure.OnExecutionEventWrite = null;
            release.TrySetResult();
            await write.WaitAsync(timeout.Token);
            await drain.WaitAsync(timeout.Token);
            await Assert.ThrowsAsync<IOException>(() => client.StageAsync("late", "Started", null, false, timeout.Token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => serving);
        }
        finally
        {
            fixture.Failure.OnExecutionEventWrite = null;
            release.TrySetResult();
            await client.DisposeAsync();
        }
        using var db = fixture.Factory.CreateDbContext();
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "fetch:source").ToArrayAsync());
        Assert.Empty(await db.ExecutionEvents.Where(row => row.Stage == "late" || row.Stage == "other").ToArrayAsync());
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task FinishIsFencedTerminalAndNotRetried(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var session = await SessionAsync(pair.Journal);
        var token = Token();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var (serverPipe, clientPipe) = await PipesAsync(timeout.Token);
        var serving = new WorkerJournalRpcServer(session, token).ServeAsync(serverPipe, timeout.Token);
        var client = await WorkerJournalClient.ConnectAsync(clientPipe, token, Flow, Execution, Generation, timeout.Token);
        await client.StageAsync("fetch:source", "Succeeded", null, false, timeout.Token);
        await client.FinishAsync("Completed", "done", timeout.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.StageAsync("late", "Started", null, false, timeout.Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.FinishAsync("Failed", null, timeout.Token));
        await WorkerJournalProtocol.WriteAsync(clientPipe, new("stage", WorkerJournalProtocol.Version, 3,
            FlowId: Flow, ExecutionId: Execution, Generation: Generation, Stage: "late", State: "Started"), timeout.Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => serving);
        await client.DisposeAsync();
        using var db = fixture.Factory.CreateDbContext();
        var execution = await db.Executions.SingleAsync();
        Assert.Equal("Completed", execution.State);
        Assert.NotNull(execution.WorkerAssignment);
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "execution" && row.State == "Completed").ToArrayAsync());
        Assert.Empty(await db.ExecutionEvents.Where(row => row.Stage == "late").ToArrayAsync());
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task FinishCommitWithoutReplyIsNotRetried(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var session = await SessionAsync(pair.Journal);
        var token = Token();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var (serverPipe, clientPipe) = await PipesAsync(timeout.Token);
        var serving = new WorkerJournalRpcServer(session, token).ServeAsync(serverPipe, timeout.Token);
        var client = await WorkerJournalClient.ConnectAsync(clientPipe, token, Flow, Execution, Generation, timeout.Token);
        fixture.CommitFailure.OnCommitted = clientPipe.Dispose;
        try
        {
            var failure = await Assert.ThrowsAsync<IOException>(() => client.FinishAsync("Completed", "done", timeout.Token));
            Assert.Contains("outcome is unknown", failure.Message);
        }
        finally { fixture.CommitFailure.OnCommitted = null; }
        await Assert.ThrowsAnyAsync<IOException>(() => serving);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.FinishAsync("Completed", "done", timeout.Token));
        await client.DisposeAsync();
        using var db = fixture.Factory.CreateDbContext();
        var execution = await db.Executions.SingleAsync();
        Assert.Equal("Completed", execution.State);
        Assert.NotNull(execution.WorkerAssignment);
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "execution" && row.State == "Completed").ToArrayAsync());
    }

    [Fact]
    public async Task PayloadTransferStreamsTenMiBWithDigestVerification()
    {
        var payload = new byte[10 * 1024 * 1024];
        RandomNumberGenerator.Fill(payload);
        await using var source = new MemoryStream(payload, writable: false);
        await using var frame = new MemoryStream();
        await WorkerPayloadTransfer.WriteAsync(frame, source, payload.Length, default);
        frame.Position = 0;
        await using var restored = new MemoryStream();
        var length = await WorkerPayloadTransfer.ReadAsync(frame, restored, default);
        Assert.Equal(payload.Length, length);
        Assert.Equal(payload, restored.ToArray());
    }

    [Fact]
    public async Task PayloadTransferWorksOverCurrentUserNamedPipe()
    {
        var payload = new byte[10 * 1024 * 1024];
        RandomNumberGenerator.Fill(payload);
        var name = "mulse-payload-test-" + Guid.NewGuid().ToString("N");
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var accept = server.WaitForConnectionAsync(timeout.Token);
        await client.ConnectAsync(timeout.Token);
        await accept;
        await using var source = new MemoryStream(payload, writable: false);
        await using var destination = new MemoryStream();
        var read = WorkerPayloadTransfer.ReadAsync(server, destination, timeout.Token);
        await WorkerPayloadTransfer.WriteAsync(client, source, payload.Length, timeout.Token);
        Assert.Equal(payload.Length, await read);
        Assert.Equal(payload, destination.ToArray());
    }

    [Fact]
    public async Task PayloadTransferRejectsOversizeAndCorruptDigest()
    {
        await using var empty = new MemoryStream();
        await using var source = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => WorkerPayloadTransfer.WriteAsync(empty, source,
            WorkerPayloadTransfer.MaxPayloadBytes + 1, default));
        Assert.Equal(0, empty.Length);

        var invalidHeader = new byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(invalidHeader, WorkerPayloadTransfer.MaxPayloadBytes + 1);
        await using var oversized = new MemoryStream(invalidHeader);
        await using var rejected = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => WorkerPayloadTransfer.ReadAsync(oversized, rejected, default));
        Assert.Equal(0, rejected.Length);

        await using var frame = new MemoryStream();
        await using var payload = new MemoryStream([1, 2, 3, 4]);
        await WorkerPayloadTransfer.WriteAsync(frame, payload, payload.Length, default);
        var bytes = frame.ToArray();
        bytes[^1] ^= 0xFF;
        await using var corrupted = new MemoryStream(bytes);
        await using var output = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => WorkerPayloadTransfer.ReadAsync(corrupted, output, default));

        await using var truncated = new MemoryStream(bytes[..^1]);
        await using var truncatedOutput = new MemoryStream();
        await Assert.ThrowsAsync<EndOfStreamException>(() => WorkerPayloadTransfer.ReadAsync(truncated, truncatedOutput, default));
    }

    [Fact]
    public async Task OversizedFramesAndUnfencedSessionsAreRejected()
    {
        var session = new WorkerJournalSession(new WorkerJournalSessionTests.BlockingJournal(), Flow, Execution, Generation);
        Assert.Throws<ArgumentException>(() => new WorkerJournalRpcServer(session, Token()));
        await using var stream = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => WorkerJournalProtocol.WriteAsync(stream,
            new("stage", WorkerJournalProtocol.Version, 1, Detail: new string('x', WorkerJournalProtocol.MaxFrameBytes)), default));
        Assert.Equal(0, stream.Length);
        var oversizedHeader = new byte[] { 0, 1, 0, 1 };
        await using var malformed = new MemoryStream(oversizedHeader);
        await Assert.ThrowsAsync<InvalidDataException>(() => WorkerJournalProtocol.ReadAsync(malformed, default));
    }

    [Fact]
    public async Task ServerCannotBeReusedAfterFailedAuthentication()
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture("Sqlite");
        var pair = fixture.Journal();
        var session = await SessionAsync(pair.Journal);
        var server = new WorkerJournalRpcServer(session, Token());
        await using var first = new MemoryStream();
        await Assert.ThrowsAsync<EndOfStreamException>(() => server.ServeAsync(first, default));
        await using var second = new MemoryStream();
        await Assert.ThrowsAsync<InvalidOperationException>(() => server.ServeAsync(second, default));
    }
}
