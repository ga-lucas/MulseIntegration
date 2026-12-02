using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Mulse.WorkerProtocol;
using Wire = Mulse.WorkerProtocol.WorkerProtocol;

namespace Service.Tests;

public sealed class WorkerProcessTests
{
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(15);
    private static string WorkerAssembly => Environment.GetEnvironmentVariable("MULSE_TEST_WORKER_ASSEMBLY")
        ?? typeof(Mulse.FlowWorker.Program).Assembly.Location;
    private static string DotnetHost => Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..",
        OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));

    [Fact]
    public async Task SeparateWorkersRespondAndStopIndependently()
    {
        await using var first = await WorkerProcess.StartAsync("orders", DotnetHost, WorkerAssembly, StartupTimeout, TestContext.Current.CancellationToken);
        await using var second = await WorkerProcess.StartAsync("invoices", DotnetHost, WorkerAssembly, StartupTimeout, TestContext.Current.CancellationToken);
        Assert.NotEqual(first.ProcessId, second.ProcessId);
        Assert.NotEqual(first.Generation, second.Generation);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await first.PingAsync(timeout.Token);
        await second.PingAsync(timeout.Token);
        await first.StopAsync(TimeSpan.FromSeconds(5), timeout.Token);
        Assert.True(first.HasExited);
        Assert.False(second.HasExited);
        await second.PingAsync(timeout.Token);
        await second.StopAsync(TimeSpan.FromSeconds(5), timeout.Token);
        Assert.True(second.HasExited);
    }

    [Fact]
    public async Task RealWorkerEchoesBatchPayloadAndMetadata()
    {
        await using var worker = await WorkerProcess.StartAsync("orders", DotnetHost, WorkerAssembly, StartupTimeout, TestContext.Current.CancellationToken);
        var payloadBytes = new byte[10 * 1024 * 1024];
        RandomNumberGenerator.Fill(payloadBytes);
        var metadata = new Dictionary<string, string> { ["sourceId"] = "feed-a", ["correlation"] = "batch-1" };
        var receipt = new Dictionary<string, string> { ["cursor"] = "42" };
        var envelope = new WorkerBatchEnvelope(
            [new WorkerPayloadDescriptor("records.bin", "application/octet-stream", payloadBytes.Length, metadata)], receipt);
        await using var input = new MemoryStream(payloadBytes, writable: false);
        await using var output = new MemoryStream();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        await worker.RoundTripBatchAsync(envelope, [input], [output], timeout.Token);

        Assert.Equal(payloadBytes, output.ToArray());
        Assert.False(worker.HasExited);
        await worker.PingAsync(timeout.Token);
    }

    [Fact]
    public async Task RealWorkerExecutesJsonParseModuleWithExecutionIdentity()
    {
        await using var worker = await WorkerProcess.StartAsync("orders", DotnetHost, WorkerAssembly, StartupTimeout, TestContext.Current.CancellationToken);
        var inputBytes = System.Text.Encoding.UTF8.GetBytes("{\"status\":\"ready\"}");
        var inputEnvelope = new WorkerBatchEnvelope(
            [new WorkerPayloadDescriptor("record.txt", "text/plain", inputBytes.Length,
                new Dictionary<string, string> { ["sourceId"] = "feed-a" })]);
        await using var input = new MemoryStream(inputBytes, writable: false);
        await using var output = new MemoryStream();
        var startedAt = DateTimeOffset.Parse("2026-11-27T14:00:00Z");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var parsedEnvelope = await worker.InvokeParseStageAsync("execution-1", startedAt, "parse:records", "json-parse",
            new Dictionary<string, string>(), inputEnvelope, [input], [output], timeout.Token);

        var result = Assert.Single(parsedEnvelope.Payloads);
        Assert.Equal("record.json", result.Name);
        Assert.Equal("application/json", result.ContentType);
        Assert.Equal("{\"status\":\"ready\"}", System.Text.Encoding.UTF8.GetString(output.ToArray()));
        Assert.Equal("feed-a", result.Metadata["sourceId"]);
        Assert.Equal("json-parse", result.Metadata["parsedBy"]);
        Assert.Equal("Json", result.Metadata["parsedFormat"]);
        await worker.PingAsync(timeout.Token);
    }

    [Fact]
    public async Task FailedModuleStageDoesNotAffectIndependentWorker()
    {
        await using var worker = await WorkerProcess.StartAsync("orders", DotnetHost, WorkerAssembly, StartupTimeout, TestContext.Current.CancellationToken);
        await using var independent = await WorkerProcess.StartAsync("invoices", DotnetHost, WorkerAssembly, StartupTimeout, TestContext.Current.CancellationToken);
        var invalidJson = System.Text.Encoding.UTF8.GetBytes("not-json");
        var envelope = new WorkerBatchEnvelope(
            [new WorkerPayloadDescriptor("invalid.json", "application/json", invalidJson.Length, new Dictionary<string, string>())]);
        await using var input = new MemoryStream(invalidJson, writable: false);
        await using var output = new MemoryStream();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var error = await Assert.ThrowsAsync<WorkerStageException>(() => worker.InvokeParseStageAsync("execution-1", DateTimeOffset.UtcNow,
            "parse:invalid", "json-parse", new Dictionary<string, string>(), envelope, [input], [output], timeout.Token));

        Assert.Equal("Stage 'parse:invalid' rejected its input.", error.Message);
        Assert.False(worker.HasExited);
        await worker.PingAsync(timeout.Token);
        Assert.False(independent.HasExited);
        await independent.PingAsync(timeout.Token);
    }

    [Fact]
    public async Task FailedBatchTransferTerminatesOnlyItsWorker()
    {
        await using var worker = await WorkerProcess.StartAsync("orders", DotnetHost, WorkerAssembly, StartupTimeout, TestContext.Current.CancellationToken);
        await using var independent = await WorkerProcess.StartAsync("invoices", DotnetHost, WorkerAssembly, StartupTimeout, TestContext.Current.CancellationToken);
        var envelope = new WorkerBatchEnvelope(
            [new WorkerPayloadDescriptor("short.bin", "application/octet-stream", 5, new Dictionary<string, string>())]);
        await using var shortInput = new MemoryStream([1, 2, 3], writable: false);
        await using var output = new MemoryStream();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await Assert.ThrowsAsync<EndOfStreamException>(() => worker.RoundTripBatchAsync(envelope, [shortInput], [output], timeout.Token));

        Assert.True(worker.HasExited);
        Assert.False(independent.HasExited);
        await independent.PingAsync(timeout.Token);
    }

    [Fact]
    public async Task CrashedWorkerDoesNotStopAnotherWorker()
    {
        await using var first = await WorkerProcess.StartAsync("orders", DotnetHost, WorkerAssembly, StartupTimeout, TestContext.Current.CancellationToken);
        await using var second = await WorkerProcess.StartAsync("invoices", DotnetHost, WorkerAssembly, StartupTimeout, TestContext.Current.CancellationToken);
        using var process = Process.GetProcessById(first.ProcessId);
        process.Kill(entireProcessTree: true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await process.WaitForExitAsync(timeout.Token);
        await Assert.ThrowsAnyAsync<IOException>(() => first.PingAsync(timeout.Token));
        Assert.False(second.HasExited);
        await second.PingAsync(timeout.Token);
        await second.StopAsync(TimeSpan.FromSeconds(5), timeout.Token);
    }

    [Fact]
    public async Task CancelledShutdownTerminatesTheWorkerAndReportsCancellation()
    {
        await using var worker = await WorkerProcess.StartAsync("orders", DotnetHost, WorkerAssembly, StartupTimeout, TestContext.Current.CancellationToken);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker.StopAsync(TimeSpan.FromSeconds(5), cancellation.Token));
        Assert.True(worker.HasExited);
    }

    [Fact]
    public async Task ExitConfirmationHasItsOwnDeadlineAndReportsUncertainty()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = WorkerProcessTerminator.ConfirmExitAsync(async token =>
        {
            started.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { cancelled.TrySetResult(); }
        }, TimeSpan.FromMilliseconds(100));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var error = await Assert.ThrowsAsync<WorkerCleanupException>(() => result.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.IsAssignableFrom<OperationCanceledException>(error.InnerException);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await WorkerProcessTerminator.ConfirmExitAsync(_ => Task.CompletedTask, TimeSpan.FromSeconds(1));
    }

    [Theory]
    [InlineData("hang-stop")]
    [InlineData("ack-stop-hang")]
    public async Task UnresponsiveWorkerIsKilledAfterStopDeadlineWithoutAffectingAnotherWorker(string flow)
    {
        var signalName = "mulse-worker-stop-test-" + Guid.NewGuid().ToString("N");
        await using var signal = new NamedPipeServerStream(signalName, PipeDirection.In, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var testWorker = typeof(Service.WorkerTestHost.Program).Assembly.Location;
        await using var stalled = await WorkerProcess.StartAsync(flow + ":" + signalName, DotnetHost, testWorker, StartupTimeout, TestContext.Current.CancellationToken);
        await using var independent = await WorkerProcess.StartAsync("independent", DotnetHost, WorkerAssembly, StartupTimeout, TestContext.Current.CancellationToken);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await stalled.PingAsync(timeout.Token);
        var stop = stalled.StopAsync(TimeSpan.FromSeconds(5), timeout.Token);
        await signal.WaitForConnectionAsync(timeout.Token);
        var marker = new byte[1];
        await signal.ReadExactlyAsync(marker, timeout.Token);
        Assert.Equal(1, marker[0]);
        Assert.False(stop.IsCompleted);
        await independent.PingAsync(timeout.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stop.WaitAsync(timeout.Token));
        Assert.False(timeout.IsCancellationRequested);
        Assert.True(stalled.HasExited);
        Assert.False(independent.HasExited);
        await independent.PingAsync(timeout.Token);
        await independent.StopAsync(TimeSpan.FromSeconds(5), timeout.Token);
        Assert.True(independent.HasExited);
    }

    [Fact]
    public async Task WorkerExitsWhenControlConnectionCloses()
    {
        var name = "mulse-worker-test-" + Guid.NewGuid().ToString("N");
        await using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(DotnetHost) { UseShellExecute = false, RedirectStandardInput = true }
        };
        process.StartInfo.ArgumentList.Add(WorkerAssembly);
        process.StartInfo.ArgumentList.Add(name);
        Assert.True(process.Start());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var token = new string('A', 64);
            await process.StandardInput.WriteLineAsync(token.AsMemory(), timeout.Token);
            process.StandardInput.Close();
            await pipe.WaitForConnectionAsync(timeout.Token);
            var hello = await Wire.ReadAsync(pipe, timeout.Token);
            Assert.Equal(token, hello.Token);
            Assert.Equal(process.Id, hello.ProcessId);
            await Wire.WriteAsync(pipe, new("initialize", Wire.Version, FlowId: "orders", Generation: "generation"), timeout.Token);
            Assert.Equal("ready", (await Wire.ReadAsync(pipe, timeout.Token)).Type);
            await pipe.DisposeAsync();
            await process.WaitForExitAsync(timeout.Token);
            Assert.True(process.HasExited);
        }
        finally
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(TestContext.Current.CancellationToken); }
        }
    }

    [Fact]
    public async Task WorkerExitsAfterParentProcessIsKilledWithoutKillingItsTree()
    {
        await using var independent = await WorkerProcess.StartAsync("independent", DotnetHost, WorkerAssembly, StartupTimeout, TestContext.Current.CancellationToken);
        using var parent = new Process
        {
            StartInfo = new ProcessStartInfo(DotnetHost)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            }
        };
        parent.StartInfo.ArgumentList.Add(typeof(Service.WorkerTestHost.Program).Assembly.Location);
        parent.StartInfo.ArgumentList.Add(DotnetHost);
        parent.StartInfo.ArgumentList.Add(WorkerAssembly);
        Assert.True(parent.Start());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Process? worker = null;
        try
        {
            var line = await parent.StandardOutput.ReadLineAsync(timeout.Token);
            Assert.True(int.TryParse(line, out var workerId) && workerId > 0, "The test parent did not report a worker PID.");
            worker = Process.GetProcessById(workerId);
            Assert.False(parent.HasExited);
            Assert.False(worker.HasExited);
            parent.Kill(entireProcessTree: false);
            await parent.WaitForExitAsync(timeout.Token);
            await worker.WaitForExitAsync(timeout.Token);
            Assert.True(worker.HasExited);
            Assert.False(independent.HasExited);
            await independent.PingAsync(timeout.Token);
        }
        finally
        {
            if (!parent.HasExited)
            {
                try { parent.Kill(entireProcessTree: worker is null); }
                catch (InvalidOperationException) when (parent.HasExited) { }
                await parent.WaitForExitAsync(TestContext.Current.CancellationToken);
            }
            if (worker is not null)
            {
                try
                {
                    if (!worker.HasExited)
                    {
                        try { worker.Kill(entireProcessTree: true); }
                        catch (InvalidOperationException) when (worker.HasExited) { }
                        await worker.WaitForExitAsync(TestContext.Current.CancellationToken);
                    }
                }
                finally { worker.Dispose(); }
            }
        }
    }

    [Fact]
    public async Task WorkerRejectsIncompatibleProtocolVersion()
    {
        var name = "mulse-worker-test-" + Guid.NewGuid().ToString("N");
        await using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(DotnetHost) { UseShellExecute = false, RedirectStandardInput = true }
        };
        process.StartInfo.ArgumentList.Add(WorkerAssembly);
        process.StartInfo.ArgumentList.Add(name);
        Assert.True(process.Start());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await process.StandardInput.WriteLineAsync(new string('A', 64).AsMemory(), timeout.Token);
            process.StandardInput.Close();
            await pipe.WaitForConnectionAsync(timeout.Token);
            await Wire.ReadAsync(pipe, timeout.Token);
            await Wire.WriteAsync(pipe, new("initialize", Wire.Version + 1, FlowId: "orders", Generation: "generation"), timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            Assert.NotEqual(0, process.ExitCode);
        }
        finally
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(TestContext.Current.CancellationToken); }
        }
    }

    [Fact]
    public void AuthenticationRejectsWrongCredentialProcessOrProtocol()
    {
        var hello = new WorkerMessage("hello", Wire.Version, Token: new string('A', 64), ProcessId: 123);
        WorkerProcess.ValidateHello(hello, 123, new string('A', 64));
        Assert.Throws<InvalidDataException>(() => WorkerProcess.ValidateHello(hello with { Token = new string('B', 64) }, 123, new string('A', 64)));
        Assert.Throws<InvalidDataException>(() => WorkerProcess.ValidateHello(hello with { ProcessId = 124 }, 123, new string('A', 64)));
        Assert.Throws<InvalidDataException>(() => WorkerProcess.ValidateHello(hello with { Version = Wire.Version + 1 }, 123, new string('A', 64)));
        Assert.Throws<InvalidDataException>(() => WorkerProcess.ValidateHello(hello with { Type = "ready" }, 123, new string('A', 64)));
    }

    [Fact]
    public async Task ProtocolRejectsOversizedAndTruncatedFrames()
    {
        var header = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, Wire.MaxFrameBytes + 1);
        await using var oversized = new MemoryStream(header);
        await Assert.ThrowsAsync<InvalidDataException>(() => Wire.ReadAsync(oversized, TestContext.Current.CancellationToken));
        await using var truncated = new MemoryStream([0, 0, 0, 5, 1, 2]);
        await Assert.ThrowsAsync<EndOfStreamException>(() => Wire.ReadAsync(truncated, TestContext.Current.CancellationToken));
        await using var output = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => Wire.WriteAsync(output, new WorkerMessage("ping", Wire.Version, FlowId: new string('a', Wire.MaxFrameBytes)), TestContext.Current.CancellationToken));
        Assert.Equal(0, output.Length);
    }
}
