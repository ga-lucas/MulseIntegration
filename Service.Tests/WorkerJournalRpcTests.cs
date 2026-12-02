using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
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
        var assignment = await journal.AssignWorkerAsync(Flow, Execution, incarnation, default);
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
        Assert.Equal(new[] { "Started", "Succeeded" }, (await db.ExecutionEvents.Where(row => row.Stage == "fetch:source").OrderBy(row => row.CreatedUtcTicks).ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken)).Select(row => row.State));
        Assert.NotNull((await db.Executions.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).WorkerAssignment);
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
            if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(TestContext.Current.CancellationToken); }
        }
        using var db = fixture.Factory.CreateDbContext();
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "fetch:process" && row.State == "Started").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.NotNull((await db.Executions.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).WorkerAssignment);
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
        Assert.Single(await db.ExecutionEvents.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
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
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "first").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(await db.ExecutionEvents.Where(row => row.Stage == "invalid").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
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
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "fetch:source").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.NotNull((await db.Executions.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).WorkerAssignment);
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
            var saved = await db.Executions.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
            incarnation = saved.WorkerIncarnation!.Value;
            assignment = saved.WorkerAssignment!.Value;
        }
        var token = Token();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var (serverPipe, clientPipe) = await PipesAsync(timeout.Token);
        var serving = new WorkerJournalRpcServer(session, token).ServeAsync(serverPipe, timeout.Token);
        await using var client = await WorkerJournalClient.ConnectAsync(clientPipe, token, Flow, Execution, Generation, timeout.Token);
        await pair.Journal.RevokeWorkerAssignmentAsync(Flow, Execution, incarnation, assignment, TestContext.Current.CancellationToken);
        var replacement = await pair.Journal.AssignWorkerAsync(Flow, Execution, incarnation, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<IOException>(() => client.StageAsync("stale", "Started", null, false, timeout.Token));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => serving);
        await pair.Journal.StageForWorkerAsync(Context(), "current", "Started", null, null, incarnation, replacement, TestContext.Current.CancellationToken);
        using var after = fixture.Factory.CreateDbContext();
        Assert.Empty(await after.ExecutionEvents.Where(row => row.Stage == "stale").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Single(await after.ExecutionEvents.Where(row => row.Stage == "current").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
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
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "fetch:source").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(await db.ExecutionEvents.Where(row => row.Stage == "late" || row.Stage == "other").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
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
        var execution = await db.Executions.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("Completed", execution.State);
        Assert.NotNull(execution.WorkerAssignment);
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "execution" && row.State == "Completed").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(await db.ExecutionEvents.Where(row => row.Stage == "late").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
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
        var execution = await db.Executions.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("Completed", execution.State);
        Assert.NotNull(execution.WorkerAssignment);
        Assert.Single(await db.ExecutionEvents.Where(row => row.Stage == "execution" && row.State == "Completed").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task PayloadTransferStreamsTenMiBWithDigestVerification()
    {
        var payload = new byte[10 * 1024 * 1024];
        RandomNumberGenerator.Fill(payload);
        await using var source = new MemoryStream(payload, writable: false);
        await using var frame = new MemoryStream();
        await WorkerPayloadTransfer.WriteAsync(frame, source, payload.Length, TestContext.Current.CancellationToken);
        frame.Position = 0;
        await using var restored = new MemoryStream();
        var length = await WorkerPayloadTransfer.ReadAsync(frame, restored, TestContext.Current.CancellationToken);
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
        await Assert.ThrowsAsync<InvalidDataException>(() => WorkerPayloadTransfer.WriteAsync(empty, source, WorkerPayloadTransfer.MaxPayloadBytes + 1, TestContext.Current.CancellationToken));
        Assert.Equal(0, empty.Length);

        var invalidHeader = new byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(invalidHeader, WorkerPayloadTransfer.MaxPayloadBytes + 1);
        await using var oversized = new MemoryStream(invalidHeader);
        await using var rejected = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => WorkerPayloadTransfer.ReadAsync(oversized, rejected, TestContext.Current.CancellationToken));
        Assert.Equal(0, rejected.Length);

        await using var frame = new MemoryStream();
        await using var payload = new MemoryStream([1, 2, 3, 4]);
        await WorkerPayloadTransfer.WriteAsync(frame, payload, payload.Length, TestContext.Current.CancellationToken);
        var bytes = frame.ToArray();
        bytes[^1] ^= 0xFF;
        await using var corrupted = new MemoryStream(bytes);
        await using var output = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => WorkerPayloadTransfer.ReadAsync(corrupted, output, TestContext.Current.CancellationToken));

        await using var truncated = new MemoryStream(bytes[..^1]);
        await using var truncatedOutput = new MemoryStream();
        await Assert.ThrowsAsync<EndOfStreamException>(() => WorkerPayloadTransfer.ReadAsync(truncated, truncatedOutput, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task OversizedFramesAndUnfencedSessionsAreRejected()
    {
        var session = new WorkerJournalSession(new WorkerJournalSessionTests.BlockingJournal(), Flow, Execution, Generation);
        Assert.Throws<ArgumentException>(() => new WorkerJournalRpcServer(session, Token()));
        await using var stream = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => WorkerJournalProtocol.WriteAsync(stream, new("stage", WorkerJournalProtocol.Version, 1, Detail: new string('x', WorkerJournalProtocol.MaxFrameBytes)), TestContext.Current.CancellationToken));
        Assert.Equal(0, stream.Length);
        var oversizedHeader = new byte[] { 0, 1, 0, 1 };
        await using var malformed = new MemoryStream(oversizedHeader);
        await Assert.ThrowsAsync<InvalidDataException>(() => WorkerJournalProtocol.ReadAsync(malformed, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ServerCannotBeReusedAfterFailedAuthentication()
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture("Sqlite");
        var pair = fixture.Journal();
        var session = await SessionAsync(pair.Journal);
        var server = new WorkerJournalRpcServer(session, Token());
        await using var first = new MemoryStream();
        await Assert.ThrowsAsync<EndOfStreamException>(() => server.ServeAsync(first, TestContext.Current.CancellationToken));
        await using var second = new MemoryStream();
        await Assert.ThrowsAsync<InvalidOperationException>(() => server.ServeAsync(second, TestContext.Current.CancellationToken));
    }
}
