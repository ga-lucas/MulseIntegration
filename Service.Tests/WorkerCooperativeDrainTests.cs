using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Mulse.WorkerProtocol;

namespace Service.Tests;

public sealed class WorkerCooperativeDrainTests
{
    [Theory]
    [InlineData("fetch", false)]
    [InlineData("fetch", true)]
    [InlineData("fetch-failure", false)]
    [InlineData("delivery", false)]
    [InlineData("delivery", true)]
    public async Task WorkerDoesNotAcknowledgeStageBeforeRegisteredEffectSettles(string kind, bool uncertain)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture("Sqlite");
        var pair = fixture.Journal();
        var context = new FlowExecutionContext("orders", "run-1", DateTimeOffset.UtcNow);
        var options = new WorkerSupervisorOptions(1, 1, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30),
            TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1));
        var dotnet = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..",
            OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        WorkerProcess? worker = null;
        await using var supervisor = new WorkerSupervisor(options, TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            async (flow, token) => worker = await WorkerProcess.StartAsync(flow, dotnet, typeof(Mulse.FlowWorker.Program).Assembly.Location, TimeSpan.FromSeconds(10), token));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var status = await supervisor.EnsureStartedAsync(context.FlowId, timeout.Token);
        var session = await supervisor.BeginFencedExecutionAsync(context.FlowId, status.Generation!, new() { Id = context.FlowId }, context, pair.Journal, timeout.Token);
        await supervisor.ConnectFencedJournalAsync(context.FlowId, status.Generation!, session, timeout.Token);
        const string package = "Service.WorkerTestHost";
        await worker!.LoadParsePackageAsync(package, "test", typeof(Service.WorkerTestHost.ContextTestInstaller).Assembly.Location, timeout.Token);
        var signalName = "mulse-drain-" + Guid.NewGuid().ToString("N");
        await using var signal = new NamedPipeServerStream(signalName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var stage = kind == "delivery" ? "delivery:0:deliver:0" : "fetch:source";
        Task invocation;
        if (kind == "delivery")
        {
            var step = new ModuleStepDefinition { Module = "test-worker-marker-deliver", Settings = new()
            {
                ["mode"] = "tracked", ["signal"] = signalName, ["marker"] = Path.Combine(fixture.DirectoryPath, "effect")
            } };
            invocation = worker.InvokeDeliveryStageAsync(context.ExecutionId, context.StartedAt, stage, step,
                new WorkerBatchEnvelope([]), [], timeout.Token, package, "test");
        }
        else
        {
            invocation = worker.InvokeStageAsync("fetch", context.ExecutionId, context.StartedAt, stage, "test-context-fetch",
                new Dictionary<string, string> { ["mode"] = kind == "fetch-failure" ? "tracked-fail" : "tracked", ["signal"] = signalName },
                new WorkerBatchEnvelope([]), [], timeout.Token, package, "test");
        }
        await signal.WaitForConnectionAsync(timeout.Token);
        var ready = new byte[1];
        await signal.ReadExactlyAsync(ready, timeout.Token);
        Assert.Equal(1, ready[0]);
        Assert.False(invocation.IsCompleted);
        using (var before = fixture.Factory.CreateDbContext())
        {
            var events = await before.ExecutionEvents.Where(row => row.Stage == stage).ToArrayAsync();
            Assert.Equal("Started", Assert.Single(events).State);
            if (kind == "delivery") Assert.Equal("InFlight", (await before.Deliveries.SingleAsync()).State);
        }
        await signal.WriteAsync(new byte[] { uncertain ? (byte)0 : (byte)1 }, timeout.Token);
        if (uncertain)
        {
            Assert.NotNull(await Record.ExceptionAsync(() => invocation));
            await supervisor.StopAsync(context.FlowId, timeout.Token);
            using var after = fixture.Factory.CreateDbContext();
            if (kind == "delivery") Assert.Equal("Unknown", (await after.Deliveries.SingleAsync()).State);
            else Assert.Empty(await after.Deliveries.ToArrayAsync());
            Assert.Equal("Held", (await after.Executions.SingleAsync()).State);
            Assert.DoesNotContain(await after.ExecutionEvents.Where(row => row.Stage == stage).ToArrayAsync(), row => row.State == "Succeeded");
        }
        else
        {
            if (kind == "fetch-failure") await Assert.ThrowsAsync<WorkerStageException>(() => invocation);
            else await invocation;
            using var after = fixture.Factory.CreateDbContext();
            var states = await after.ExecutionEvents.Where(row => row.Stage == stage).OrderBy(row => row.CreatedUtcTicks).Select(row => row.State).ToArrayAsync();
            Assert.Equal(new[] { "Started", kind == "fetch-failure" ? "Failed" : "Succeeded" }, states);
            if (kind == "delivery") Assert.Equal("Succeeded", (await after.Deliveries.SingleAsync()).State);
            await supervisor.StopAsync(context.FlowId, timeout.Token);
        }
    }
}
