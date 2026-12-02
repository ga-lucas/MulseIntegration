using System.IO.Pipes;
using Mulse.WorkerProtocol;
using Service.Execution;
using Wire = Mulse.WorkerProtocol.WorkerProtocol;

namespace Service.WorkerTestHost;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args is ["published-smoke", _]) return await RunPublishedSmokeAsync(args[1]);
        if (args is ["journal-client", _, _, _, _]) return await RunJournalClientAsync(args[1], args[2], args[3], args[4]);
        if (args.Length == 1) return await RunUnresponsiveWorkerAsync(args[0]);
        if (args.Length != 2 && args is not [_, _, "hang-plugin", _])
        {
            Console.Error.WriteLine("Expected absolute .NET host and worker assembly paths.");
            return 2;
        }

        await using var worker = await WorkerProcess.StartAsync("parent-loss-test", args[0], args[1], TimeSpan.FromSeconds(15), default);
        await worker.PingAsync(default);
        if (args.Length == 4)
        {
            await ConnectTestJournalAsync(worker, "execution-1", default);
            await worker.LoadParsePackageAsync("Service.WorkerTestHost", "fault-fixture", typeof(ContextTestInstaller).Assembly.Location, default);
        }
        Console.WriteLine(worker.ProcessId);
        await Console.Out.FlushAsync();
        if (args.Length == 4)
            await worker.InvokeStageAsync("augment", "execution-1", DateTimeOffset.UtcNow, "augment:hang", "test-context-augment",
                new Dictionary<string, string> { ["mode"] = "block", ["signal"] = args[3] }, new WorkerBatchEnvelope([]), [],
                default, "Service.WorkerTestHost", "fault-fixture");
        else
            await Task.Delay(Timeout.InfiniteTimeSpan);
        return 0;
    }

    private static async Task<int> RunPublishedSmokeAsync(string executablePath)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var worker = await WorkerProcess.StartExecutableAsync("published-smoke", executablePath,
            TimeSpan.FromSeconds(15), timeout.Token);
        await worker.PingAsync(timeout.Token);
        await ConnectTestJournalAsync(worker, "execution-1", timeout.Token);
        var bytes = System.Text.Encoding.UTF8.GetBytes("{\"status\":\"ready\"}");
        var envelope = new WorkerBatchEnvelope([new WorkerPayloadDescriptor("record.txt", "text/plain", bytes.Length, new Dictionary<string, string>())]);
        await using var input = new MemoryStream(bytes, writable: false);
        var result = await worker.InvokeStageAsync("parse", "execution-1", DateTimeOffset.UtcNow, "parse:smoke",
            "json-parse", new Dictionary<string, string>(), envelope, [input], timeout.Token);
        if (result.Payloads.Count != 1 || !result.Payloads[0].SequenceEqual(bytes)
            || result.Envelope.Payloads.Count != 1 || result.Envelope.Payloads[0].Name != "record.json"
            || result.Envelope.Payloads[0].ContentType != "application/json"
            || !result.Envelope.Payloads[0].Metadata.TryGetValue("parsedBy", out var parser) || parser != "json-parse")
            throw new InvalidDataException("Published worker returned an incorrect parse result.");

        const string packageId = "Service.WorkerTestHost";
        await using (var isolated = await WorkerProcess.StartExecutableAsync("published-fault", executablePath,
            TimeSpan.FromSeconds(15), timeout.Token))
        {
            await ConnectTestJournalAsync(isolated, "execution-2", timeout.Token);
            var packagePath = typeof(ContextTestInstaller).Assembly.Location;
            await isolated.LoadParsePackageAsync(packageId, "first", packagePath, timeout.Token);
            await isolated.LoadParsePackageAsync(packageId, "second", packagePath, timeout.Token);
            var augmented = await isolated.InvokeStageAsync("augment", "execution-2", DateTimeOffset.UtcNow,
                "augment:smoke", "test-context-augment", new Dictionary<string, string> { ["mode"] = "write" },
                new WorkerBatchEnvelope([]), [], timeout.Token, packageId, "second");
            if (augmented.Context.OrchestrationState is null
                || !augmented.Context.OrchestrationState.TryGetValue("stage", out var stage) || stage != "augmented")
                throw new InvalidDataException("Published worker returned an incorrect plugin result.");
            var faultObserved = false;
            try
            {
                await isolated.InvokeStageAsync("augment", "execution-2", DateTimeOffset.UtcNow,
                    "augment:exit", "test-context-augment", new Dictionary<string, string> { ["mode"] = "exit" },
                    new WorkerBatchEnvelope([]), [], timeout.Token, packageId, "second");
            }
            catch (IOException) { faultObserved = true; }
            if (!faultObserved || !isolated.HasExited || worker.HasExited)
                throw new InvalidOperationException("Published worker failure was not isolated.");
            await worker.PingAsync(timeout.Token);
        }
        await worker.StopAsync(TimeSpan.FromSeconds(10), timeout.Token);
        Console.WriteLine("Published worker smoke passed.");
        return 0;
    }

    private static Task ConnectTestJournalAsync(WorkerProcess worker, string executionId, CancellationToken cancellationToken)
    {
        var token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        return worker.ConnectJournalAsync(executionId, token, async (stream, ct) =>
        {
            var hello = await WorkerJournalProtocol.ReadAsync(stream, ct);
            if (hello.Type != "hello" || hello.Token != token || hello.ExecutionId != executionId)
                throw new InvalidDataException("Invalid test journal handshake.");
            await WorkerJournalProtocol.WriteAsync(stream, new("ready", WorkerJournalProtocol.Version, 0), ct);
            long sequence = 0;
            while (true)
            {
                var request = await WorkerJournalProtocol.ReadAsync(stream, ct);
                if (request.Type != "stage" || request.Sequence != ++sequence || request.ExecutionId != executionId)
                    throw new InvalidDataException("Invalid test journal request.");
                if (request.HasBatch)
                {
                    var envelope = await WorkerBatchProtocol.ReadEnvelopeAsync(stream, ct);
                    var outputs = envelope.Payloads.Select(_ => (Stream)new MemoryStream()).ToArray();
                    try { await WorkerBatchProtocol.ReadPayloadsAsync(stream, outputs, envelope, ct); }
                    finally { foreach (var output in outputs) await output.DisposeAsync(); }
                }
                await WorkerJournalProtocol.WriteAsync(stream, new("ok", WorkerJournalProtocol.Version, sequence), ct);
            }
        }, cancellationToken);
    }

    private static async Task<int> RunJournalClientAsync(string pipeName, string flowId, string executionId, string generation)
    {
        var token = await Console.In.ReadLineAsync() ?? throw new InvalidDataException("Missing journal credential.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(timeout.Token);
            await using var client = await WorkerJournalClient.ConnectAsync(pipe, token, flowId, executionId, generation, timeout.Token);
            await client.StageAsync("fetch:process", "Started", null, false, timeout.Token);
            return 0;
        }
        finally { await pipe.DisposeAsync(); }
    }

    private static async Task<int> RunUnresponsiveWorkerAsync(string pipeName)
    {
        var token = await Console.In.ReadLineAsync() ?? throw new InvalidDataException("Missing bootstrap credential.");
        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await pipe.ConnectAsync(timeout.Token);
        await Wire.WriteAsync(pipe, new("hello", Wire.Version, Token: token, ProcessId: Environment.ProcessId), timeout.Token);
        var initialization = await Wire.ReadAsync(pipe, timeout.Token);
        var parts = initialization.FlowId?.Split(':');
        if (initialization.Type != "initialize" || initialization.Version != Wire.Version
            || parts is not ["hang-startup" or "hang-stop" or "ack-stop-hang", { Length: > 0 }] || string.IsNullOrEmpty(initialization.Generation))
            throw new InvalidDataException("Unexpected test worker initialization.");
        if (parts[0] == "hang-startup")
        {
            await SignalAsync(parts[1], timeout.Token);
            await Task.Delay(Timeout.InfiniteTimeSpan);
        }
        await Wire.WriteAsync(pipe, new("ready", Wire.Version, FlowId: initialization.FlowId, Generation: initialization.Generation), timeout.Token);
        while (true)
        {
            var request = await Wire.ReadAsync(pipe, CancellationToken.None);
            if (request.Version != Wire.Version || request.Generation != initialization.Generation || string.IsNullOrEmpty(request.RequestId))
                throw new InvalidDataException("Unexpected test worker request.");
            if (request.Type == "ping")
                await Wire.WriteAsync(pipe, new("pong", Wire.Version, Generation: initialization.Generation, RequestId: request.RequestId), CancellationToken.None);
            else if (request.Type == "stop")
            {
                if (parts[0] == "ack-stop-hang")
                    await Wire.WriteAsync(pipe, new("stopped", Wire.Version, Generation: initialization.Generation, RequestId: request.RequestId), CancellationToken.None);
                await SignalAsync(parts[1], timeout.Token);
                await Task.Delay(Timeout.InfiniteTimeSpan);
            }
            else throw new InvalidDataException("Unexpected test worker request type.");
        }
    }

    private static async Task SignalAsync(string name, CancellationToken cancellationToken)
    {
        await using var signal = new NamedPipeClientStream(".", name, PipeDirection.Out,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await signal.ConnectAsync(cancellationToken);
        await signal.WriteAsync(new byte[] { 1 }, cancellationToken);
        await signal.FlushAsync(cancellationToken);
    }
}
