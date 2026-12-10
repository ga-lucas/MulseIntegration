using System.IO.Pipes;
using Mulse.WorkerProtocol;
using Service.Execution;
using Wire = Mulse.WorkerProtocol.WorkerProtocol;

namespace Service.WorkerTestHost;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args is ["journal-client", _, _, _, _]) return await RunJournalClientAsync(args[1], args[2], args[3], args[4]);
        if (args is ["journal-retry-read", _, _, _, _, _]) return await RunRetryReadAsync(args[1], args[2], args[3], args[4], args[5]);
        if (args.Length == 1) return await RunUnresponsiveWorkerAsync(args[0]);
        if (args.Length != 2)
        {
            Console.Error.WriteLine("Expected absolute .NET host and worker assembly paths.");
            return 2;
        }

        await using var worker = await WorkerProcess.StartAsync("parent-loss-test", args[0], args[1], TimeSpan.FromSeconds(15), default);
        await worker.PingAsync(default);
        Console.WriteLine(worker.ProcessId);
        await Console.Out.FlushAsync();
        await Task.Delay(Timeout.InfiniteTimeSpan);
        return 0;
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

    private static async Task<int> RunRetryReadAsync(string pipeName, string flowId, string executionId, string generation, string stage)
    {
        var token = await Console.In.ReadLineAsync() ?? throw new InvalidDataException("Missing journal credential.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(timeout.Token);
        await using var client = await WorkerJournalClient.ConnectAsync(pipe, token, flowId, executionId, generation, timeout.Token);
        var json = await client.ReadRetryAsync(stage, timeout.Token);
        Console.WriteLine(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(json))));
        return 0;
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
            || parts is not ["hang-startup" or "hang-stop" or "ack-stop-hang" or "hang-stage", { Length: > 0 }] || string.IsNullOrEmpty(initialization.Generation))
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
            else if (parts[0] == "hang-stage" && request.Type is "invoke-parse-stage" or "invoke-render-stage")
            {
                await SignalAsync(parts[1], timeout.Token);
                await Task.Delay(Timeout.InfiniteTimeSpan);
            }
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
