using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging.Abstractions;

namespace Service.Tests;

public sealed class WorkerSupervisorTests
{
    private static WorkerSupervisorOptions Options(int capacity = 2) => new(capacity, 8,
        TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(40), TimeSpan.FromMinutes(1));

    [Fact]
    public async Task CompletedStoppedFlowsCanBeReclaimedRepeatedlyWithoutDuplicateWorkers()
    {
        var starts = 0;
        await using var supervisor = new WorkerSupervisor(Options(capacity: 1) with { MaxTrackedFlows = 1 },
            TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            (_, _) => Task.FromResult<IWorkerProcess>(new FakeWorker(Interlocked.Increment(ref starts))));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        for (var index = 0; index < 5; index++)
        {
            var flow = $"flow-{index}";
            WorkerStatus status;
            while (true)
            {
                try { status = await supervisor.EnsureStartedAsync(flow, timeout.Token); break; }
                catch (AdmissionRejectedException) { await Task.Delay(20, timeout.Token); }
            }
            var concurrent = await Task.WhenAll(Enumerable.Range(0, 20)
                .Select(i => supervisor.EnsureStartedAsync(i % 2 == 0 ? flow : flow.ToUpperInvariant(), timeout.Token)));
            Assert.All(concurrent, item => Assert.Equal(status.Generation, item.Generation));
            Assert.Single(supervisor.GetStatuses());
            await supervisor.StopAsync(flow, timeout.Token);
        }
        Assert.Equal(5, starts);
    }

    [Fact]
    public async Task IdleWorkerIsStoppedAndReleasesCapacityForAnotherFlow()
    {
        var firstWorker = new FakeWorker(1);
        var starts = 0;
        var options = Options(capacity: 1) with
        {
            MaxTrackedFlows = 2,
            HeartbeatInterval = TimeSpan.FromMilliseconds(10),
            IdleTimeout = TimeSpan.FromMilliseconds(50)
        };
        await using var supervisor = new WorkerSupervisor(options, TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            (_, _) => Task.FromResult<IWorkerProcess>(Interlocked.Increment(ref starts) == 1 ? firstWorker : new FakeWorker(starts)));
        await supervisor.EnsureStartedAsync("orders", TestContext.Current.CancellationToken);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (Assert.Single(supervisor.GetStatuses()).State != "Stopped")
            await Task.Delay(10, timeout.Token);

        var second = await supervisor.EnsureStartedAsync("invoices", timeout.Token);

        Assert.Equal("invoices", second.FlowId);
        Assert.True(firstWorker.Disposed);
        Assert.Equal(2, starts);
    }

    [Fact]
    public async Task HostedShutdownStopsAllWorkersAndRejectsNewStarts()
    {
        var worker = new FakeWorker(1);
        var supervisor = new WorkerSupervisor(Options(capacity: 1), TimeProvider.System,
            NullLogger<WorkerSupervisor>.Instance, (_, _) => Task.FromResult<IWorkerProcess>(worker));
        await supervisor.EnsureStartedAsync("orders", TestContext.Current.CancellationToken);

        await supervisor.StopAsync(TestContext.Current.CancellationToken);

        Assert.True(worker.Disposed);
        Assert.Equal("Stopped", Assert.Single(supervisor.GetStatuses()).State);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => supervisor.EnsureStartedAsync("invoices", TestContext.Current.CancellationToken));
        await supervisor.DisposeAsync();
    }

    [Fact]
    public async Task ReclamationDoesNotDiscardFailureBackoffOrHeldEntries()
    {
        var clock = new AdjustableClock();
        var attempts = 0;
        await using var backoff = new WorkerSupervisor(Options(capacity: 1) with { MaxTrackedFlows = 1 }, clock,
            NullLogger<WorkerSupervisor>.Instance, (_, _) => ++attempts != 2
                ? Task.FromException<IWorkerProcess>(new IOException("startup failed"))
                : Task.FromResult<IWorkerProcess>(new FakeWorker(attempts)));
        await Assert.ThrowsAsync<IOException>(() => backoff.EnsureStartedAsync("orders", TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<AdmissionRejectedException>(() => backoff.EnsureStartedAsync("other", TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<AdmissionRejectedException>(() => backoff.EnsureStartedAsync("ORDERS", TestContext.Current.CancellationToken));
        clock.Advance(TimeSpan.FromSeconds(10));
        await backoff.EnsureStartedAsync("orders", TestContext.Current.CancellationToken);
        await backoff.StopAsync("orders", TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<AdmissionRejectedException>(() => backoff.EnsureStartedAsync("other", TestContext.Current.CancellationToken));
        Assert.Equal(1, Assert.Single(backoff.GetStatuses()).ConsecutiveFailures);
        await Assert.ThrowsAsync<IOException>(() => backoff.EnsureStartedAsync("orders", TestContext.Current.CancellationToken));
        Assert.Equal(clock.GetUtcNow().AddSeconds(20), Assert.Single(backoff.GetStatuses()).RetryAfter);

        var worker = new FakeWorker(1) { FailDispose = true };
        var held = new WorkerSupervisor(Options(capacity: 1) with { MaxTrackedFlows = 1 }, TimeProvider.System,
            NullLogger<WorkerSupervisor>.Instance, (_, _) => Task.FromResult<IWorkerProcess>(worker));
        await held.EnsureStartedAsync("orders", TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<WorkerCleanupException>(() => held.StopAsync("orders", TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<AdmissionRejectedException>(() => held.EnsureStartedAsync("other", TestContext.Current.CancellationToken));
        Assert.Equal("Held", Assert.Single(held.GetStatuses()).State);
        worker.FailDispose = false;
        await held.StopAsync("orders", TestContext.Current.CancellationToken);
        await held.DisposeAsync();
    }

    [Fact]
    public async Task CancelledQueuedRequestDoesNotPreventLaterReclamation()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var supervisor = new WorkerSupervisor(Options(capacity: 1) with { MaxTrackedFlows = 1 }, TimeProvider.System,
            NullLogger<WorkerSupervisor>.Instance, async (_, token) =>
            {
                started.TrySetResult();
                await finish.Task.WaitAsync(token);
                return new FakeWorker(1);
            });
        var first = supervisor.EnsureStartedAsync("orders", TestContext.Current.CancellationToken);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        using var cancellation = new CancellationTokenSource();
        var queued = supervisor.EnsureStartedAsync("ORDERS", cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        finish.TrySetResult();
        await first;
        await supervisor.StopAsync("orders", TestContext.Current.CancellationToken);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            try { await supervisor.EnsureStartedAsync("other", timeout.Token); break; }
            catch (AdmissionRejectedException) { await Task.Delay(20, timeout.Token); }
        }
        Assert.Equal("other", Assert.Single(supervisor.GetStatuses()).FlowId);
    }

    [Fact]
    public async Task QueuedRestartCannotLoseItsEntryDuringStop()
    {
        var firstWorker = new BlockingStopWorker();
        var starts = 0;
        await using var supervisor = new WorkerSupervisor(Options(capacity: 1) with { MaxTrackedFlows = 1 }, TimeProvider.System,
            NullLogger<WorkerSupervisor>.Instance, (_, _) => Task.FromResult<IWorkerProcess>(
                Interlocked.Increment(ref starts) == 1 ? firstWorker : new FakeWorker(starts)));
        var first = await supervisor.EnsureStartedAsync("orders", TestContext.Current.CancellationToken);
        var stop = supervisor.StopAsync("orders", TestContext.Current.CancellationToken);
        try
        {
            await firstWorker.Stopping.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var restart = supervisor.EnsureStartedAsync("ORDERS", TestContext.Current.CancellationToken);
            await Assert.ThrowsAsync<AdmissionRejectedException>(() => supervisor.EnsureStartedAsync("other", TestContext.Current.CancellationToken));
            Assert.False(restart.IsCompleted);
            firstWorker.AllowStop.TrySetResult();
            await stop.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var second = await restart.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.NotEqual(first.Generation, second.Generation);
            Assert.Equal(second.Generation, (await supervisor.EnsureStartedAsync("orders", TestContext.Current.CancellationToken)).Generation);
            Assert.Equal(2, starts);
            Assert.Single(supervisor.GetStatuses());
        }
        finally { firstWorker.AllowStop.TrySetResult(); }
    }

    [Fact]
    public async Task ConcurrentRequestsForSameFlowShareOneWorkerAndRespectCapacity()
    {
        var starts = 0;
        var finishStartup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            async (flow, token) =>
            {
                var id = Interlocked.Increment(ref starts);
                await finishStartup.Task.WaitAsync(token);
                return new FakeWorker(id);
            });
        var requests = Enumerable.Range(0, 20).Select(index => supervisor.EnsureStartedAsync(index % 2 == 0 ? "orders" : "ORDERS", default)).ToArray();
        Assert.Equal(1, starts);
        Assert.All(requests, request => Assert.False(request.IsCompleted));
        finishStartup.SetResult();
        var results = await Task.WhenAll(requests);
        Assert.Equal(1, starts);
        Assert.Single(results.Select(result => result.Generation).Distinct());
        Assert.Equal("Ready", results[0].State);
        await supervisor.EnsureStartedAsync("invoices", TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<AdmissionRejectedException>(() => supervisor.EnsureStartedAsync("other", TestContext.Current.CancellationToken));
        await supervisor.StopAsync("orders", TestContext.Current.CancellationToken);
        Assert.Equal("Ready", (await supervisor.EnsureStartedAsync("other", TestContext.Current.CancellationToken)).State);
        Assert.Equal(3, starts);
    }

    [Fact]
    public async Task InvalidInputEnvelopeIsRejectedBeforeStartingAWorker()
    {
        var starts = 0;
        await using var supervisor = new WorkerSupervisor(Options(capacity: 1), TimeProvider.System,
            NullLogger<WorkerSupervisor>.Instance, (_, _) =>
            {
                starts++;
                return Task.FromResult<IWorkerProcess>(new FakeWorker(starts));
            });
        var metadata = Enumerable.Range(0, Mulse.WorkerProtocol.WorkerBatchProtocol.MaxMetadataEntries + 1)
            .ToDictionary(index => $"key-{index}", _ => "value");
        var batch = new IntegrationBatch([new("input.json", BinaryData.FromString("{}"), "application/json", metadata)]);

        await Assert.ThrowsAsync<InvalidDataException>(() => supervisor.ParseAsync(
            new("orders", "execution", DateTimeOffset.UtcNow), "parse", new ModuleStepDefinition { Module = "json-parse" },
            batch, TestContext.Current.CancellationToken));

        Assert.Equal(0, starts);
        Assert.Empty(supervisor.GetStatuses());
    }

    [Fact]
    public async Task StartupFailureBacksOffAndDoesNotExhaustOtherFlowCapacity()
    {
        var clock = new AdjustableClock();
        var attempts = 0;
        await using var supervisor = new WorkerSupervisor(Options(capacity: 1), clock, NullLogger<WorkerSupervisor>.Instance,
            (flow, token) => flow == "orders" && Interlocked.Increment(ref attempts) <= 2
                ? Task.FromException<IWorkerProcess>(new InvalidOperationException("startup failed"))
                : Task.FromResult<IWorkerProcess>(new FakeWorker(42)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.EnsureStartedAsync("orders", TestContext.Current.CancellationToken));
        var failed = Assert.Single(supervisor.GetStatuses());
        Assert.Equal("Backoff", failed.State);
        Assert.Equal(clock.GetUtcNow().AddSeconds(10), failed.RetryAfter);
        await supervisor.StopAsync("orders", TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<AdmissionRejectedException>(() => supervisor.EnsureStartedAsync("orders", TestContext.Current.CancellationToken));
        Assert.Equal(1, attempts);
        await supervisor.EnsureStartedAsync("other", TestContext.Current.CancellationToken);
        await supervisor.StopAsync("other", TestContext.Current.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(10));
        await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.EnsureStartedAsync("orders", TestContext.Current.CancellationToken));
        Assert.Equal(clock.GetUtcNow().AddSeconds(20), supervisor.GetStatuses().Single(s => s.FlowId == "orders").RetryAfter);
        clock.Advance(TimeSpan.FromSeconds(20));
        Assert.Equal("Ready", (await supervisor.EnsureStartedAsync("orders", TestContext.Current.CancellationToken)).State);
        Assert.Equal(3, attempts);
    }

    [Fact]
    public async Task StalledStartupDoesNotPreventIndependentWorkerFromStarting()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            async (flow, token) =>
            {
                if (flow == "orders")
                {
                    started.SetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                return new FakeWorker(flow == "orders" ? 1 : 2);
            });
        using var cancellation = new CancellationTokenSource();
        var stalled = supervisor.EnsureStartedAsync("orders", cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var other = await supervisor.EnsureStartedAsync("invoices", TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal("Ready", other.State);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stalled);
        Assert.Equal(other.Generation, (await supervisor.EnsureStartedAsync("invoices", TestContext.Current.CancellationToken)).Generation);
    }

    [Fact]
    public async Task CallerCancellationDuringStartupDoesNotStartBackoff()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var supervisor = new WorkerSupervisor(Options(capacity: 1), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            async (flow, token) =>
            {
                started.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return new FakeWorker(1);
            });
        using var cancellation = new CancellationTokenSource();
        var attempt = supervisor.EnsureStartedAsync("orders", cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => attempt);
        var status = Assert.Single(supervisor.GetStatuses());
        Assert.Equal("Stopped", status.State);
        Assert.Equal(0, status.ConsecutiveFailures);
        Assert.Null(status.RetryAfter);
    }

    [Fact]
    public async Task StartupTimeoutCreatesBackoffAndReleasesCapacity()
    {
        await using var supervisor = new WorkerSupervisor(Options(capacity: 1) with { StartupTimeout = TimeSpan.FromMilliseconds(100) },
            TimeProvider.System, NullLogger<WorkerSupervisor>.Instance, async (flow, token) =>
            {
                if (flow == "orders") await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return new FakeWorker(1);
            });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => supervisor.EnsureStartedAsync("orders", TestContext.Current.CancellationToken));
        var failed = Assert.Single(supervisor.GetStatuses());
        Assert.Equal("Backoff", failed.State);
        Assert.Equal(1, failed.ConsecutiveFailures);
        Assert.NotNull(failed.RetryAfter);
        Assert.Equal("Ready", (await supervisor.EnsureStartedAsync("invoices", TestContext.Current.CancellationToken)).State);
    }

    [Fact]
    public async Task UnresponsiveWorkerIsTerminatedAndPlacedInBackoff()
    {
        var worker = new FakeWorker(1) { BlockPing = true };
        await using var supervisor = new WorkerSupervisor(Options() with { HeartbeatTimeout = TimeSpan.FromMilliseconds(100) },
            TimeProvider.System, NullLogger<WorkerSupervisor>.Instance, (flow, token) => Task.FromResult<IWorkerProcess>(worker));
        await supervisor.EnsureStartedAsync("orders", TestContext.Current.CancellationToken);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (supervisor.GetStatuses().Single().State is "Ready" or "Draining") await Task.Delay(20, timeout.Token);
        var status = Assert.Single(supervisor.GetStatuses());
        Assert.Equal("Backoff", status.State);
        Assert.Equal(1, status.ConsecutiveFailures);
        Assert.True(worker.Disposed);
        Assert.True(worker.HasExited);
    }

    [Fact]
    public async Task UnconfirmedTerminationHoldsCapacityAndPreventsReplacement()
    {
        var worker = new FakeWorker(1) { FailDispose = true };
        var supervisor = new WorkerSupervisor(Options(capacity: 1), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            (flow, token) => Task.FromResult<IWorkerProcess>(worker));
        await supervisor.EnsureStartedAsync("orders", TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<WorkerCleanupException>(() => supervisor.StopAsync("orders", TestContext.Current.CancellationToken));
        Assert.Equal("Held", Assert.Single(supervisor.GetStatuses()).State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.EnsureStartedAsync("orders", TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<AdmissionRejectedException>(() => supervisor.EnsureStartedAsync("other", TestContext.Current.CancellationToken));
        worker.FailDispose = false;
        await supervisor.StopAsync("orders", TestContext.Current.CancellationToken);
        await supervisor.DisposeAsync();
        Assert.True(worker.Disposed);
    }

    [Fact]
    public async Task UnconfirmedRealWorkerExitHoldsCapacityUntilConfirmationSucceeds()
    {
        var dotnet = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..",
            OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        var assembly = typeof(Mulse.FlowWorker.Program).Assembly.Location;
        var testAssembly = typeof(Service.WorkerTestHost.Program).Assembly.Location;
        var signalName = "mulse-worker-stop-test-" + Guid.NewGuid().ToString("N");
        var flowId = "hang-stop:" + signalName;
        await using var signal = new System.IO.Pipes.NamedPipeServerStream(signalName, System.IO.Pipes.PipeDirection.In, 1,
            System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous | System.IO.Pipes.PipeOptions.CurrentUserOnly);
        var terminator = new UnconfirmedTerminator();
        await using var supervisor = new WorkerSupervisor(Options(capacity: 2) with { HeartbeatInterval = TimeSpan.FromMinutes(1) },
            TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            async (flow, token) => await WorkerProcess.StartAsync(flow, dotnet, flow == flowId ? testAssembly : assembly,
                TimeSpan.FromSeconds(10), token, TimeSpan.FromSeconds(5), flow == flowId ? terminator : null));
        var first = await supervisor.EnsureStartedAsync(flowId, TestContext.Current.CancellationToken);
        var independent = await supervisor.EnsureStartedAsync("invoices", TestContext.Current.CancellationToken);
        using var cancellation = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var stop = supervisor.StopAsync(flowId, cancellation.Token);
            await signal.WaitForConnectionAsync(timeout.Token);
            var marker = new byte[1];
            await signal.ReadExactlyAsync(marker, timeout.Token);
            Assert.Equal(1, marker[0]);
            cancellation.Cancel();
            await Assert.ThrowsAsync<WorkerCleanupException>(() => stop.WaitAsync(timeout.Token));
            Assert.Equal("Held", supervisor.GetStatuses().Single(s => s.FlowId == flowId).State);
            await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.EnsureStartedAsync(flowId, TestContext.Current.CancellationToken));
            await Assert.ThrowsAsync<AdmissionRejectedException>(() => supervisor.EnsureStartedAsync("third", TestContext.Current.CancellationToken));
            Assert.Equal(independent.Generation, (await supervisor.EnsureStartedAsync("invoices", TestContext.Current.CancellationToken)).Generation);
        }
        finally { terminator.AllowConfirmation = true; }
        await supervisor.StopAsync(flowId, TestContext.Current.CancellationToken);
        Assert.Equal("Stopped", supervisor.GetStatuses().Single(s => s.FlowId == flowId).State);
        var replacement = await supervisor.EnsureStartedAsync(flowId, TestContext.Current.CancellationToken);
        Assert.NotEqual(first.Generation, replacement.Generation);
        Assert.Equal(independent.Generation, (await supervisor.EnsureStartedAsync("invoices", TestContext.Current.CancellationToken)).Generation);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => supervisor.StopAsync(flowId, TestContext.Current.CancellationToken));
        Assert.Equal("Stopped", supervisor.GetStatuses().Single(s => s.FlowId == flowId).State);
    }

    [Fact]
    public async Task FailedStartupRetainsProcessForCleanupAndBackoff()
    {
        var dotnet = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..",
            OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        var testAssembly = typeof(Service.WorkerTestHost.Program).Assembly.Location;
        var workerAssembly = typeof(Mulse.FlowWorker.Program).Assembly.Location;
        var signalName = "mulse-worker-start-test-" + Guid.NewGuid().ToString("N");
        var flowId = "hang-startup:" + signalName;
        await using var signal = new System.IO.Pipes.NamedPipeServerStream(signalName, System.IO.Pipes.PipeDirection.In, 1,
            System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous | System.IO.Pipes.PipeOptions.CurrentUserOnly);
        var terminator = new UnconfirmedTerminator();
        var clock = new AdjustableClock();
        var attempts = 0;
        await using var supervisor = new WorkerSupervisor(Options(capacity: 2) with { StartupTimeout = TimeSpan.FromSeconds(15) },
            clock, NullLogger<WorkerSupervisor>.Instance, async (flow, token) =>
            {
                var isFirst = flow == flowId && Interlocked.Increment(ref attempts) == 1;
                return await WorkerProcess.StartAsync(flow, dotnet, isFirst ? testAssembly : workerAssembly,
                    TimeSpan.FromSeconds(15), token, TimeSpan.FromSeconds(5), isFirst ? terminator : null);
            });
        var other = await supervisor.EnsureStartedAsync("invoices", TestContext.Current.CancellationToken);
        using var cancellation = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var startup = supervisor.EnsureStartedAsync(flowId, cancellation.Token);
        try
        {
            await signal.WaitForConnectionAsync(timeout.Token);
            var marker = new byte[1];
            await signal.ReadExactlyAsync(marker, timeout.Token);
            Assert.Equal(1, marker[0]);
            cancellation.Cancel();
            var error = await Assert.ThrowsAsync<WorkerCleanupException>(() => startup.WaitAsync(timeout.Token));
            var retained = Assert.IsType<WorkerProcess>(error.RetainedWorker);
            var held = supervisor.GetStatuses().Single(s => s.FlowId == flowId);
            Assert.Equal("Held", held.State);
            Assert.Equal(retained.ProcessId, held.ProcessId);
            Assert.Equal(retained.Generation, held.Generation);
            await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.EnsureStartedAsync(flowId, TestContext.Current.CancellationToken));
            await Assert.ThrowsAsync<AdmissionRejectedException>(() => supervisor.EnsureStartedAsync("third", TestContext.Current.CancellationToken));
            await Assert.ThrowsAsync<WorkerCleanupException>(() => supervisor.StopAsync(flowId, TestContext.Current.CancellationToken));
            Assert.Equal("Held", supervisor.GetStatuses().Single(s => s.FlowId == flowId).State);
            Assert.Equal(other.Generation, (await supervisor.EnsureStartedAsync("invoices", TestContext.Current.CancellationToken)).Generation);
        }
        finally { terminator.AllowConfirmation = true; }
        await supervisor.StopAsync(flowId, TestContext.Current.CancellationToken);
        var backoff = supervisor.GetStatuses().Single(s => s.FlowId == flowId);
        Assert.Equal("Backoff", backoff.State);
        Assert.Equal(1, backoff.ConsecutiveFailures);
        Assert.Equal(clock.GetUtcNow().AddSeconds(10), backoff.RetryAfter);
        Assert.Null(backoff.ProcessId);
        await Assert.ThrowsAsync<AdmissionRejectedException>(() => supervisor.EnsureStartedAsync(flowId, TestContext.Current.CancellationToken));
        clock.Advance(TimeSpan.FromSeconds(10));
        var replacement = await supervisor.EnsureStartedAsync(flowId, TestContext.Current.CancellationToken);
        Assert.Equal("Ready", replacement.State);
        Assert.Equal(2, attempts);
        Assert.Equal(other.Generation, (await supervisor.EnsureStartedAsync("invoices", TestContext.Current.CancellationToken)).Generation);
    }

    [Fact]
    public async Task StartupCleanupFailureBlocksReplacementAndRetainsCapacity()
    {
        var supervisor = new WorkerSupervisor(Options(capacity: 1), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            (flow, token) => Task.FromException<IWorkerProcess>(new WorkerCleanupException("unknown termination", new IOException())));
        await Assert.ThrowsAsync<WorkerCleanupException>(() => supervisor.EnsureStartedAsync("orders", TestContext.Current.CancellationToken));
        Assert.Equal("Held", Assert.Single(supervisor.GetStatuses()).State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.EnsureStartedAsync("orders", TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<AdmissionRejectedException>(() => supervisor.EnsureStartedAsync("other", TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.DisposeAsync().AsTask());
    }

    [Fact]
    public async Task CrashedRealWorkerIsDetectedWithoutStoppingIndependentWorker()
    {
        var dotnet = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..",
            OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        var assembly = typeof(Mulse.FlowWorker.Program).Assembly.Location;
        var clock = new AdjustableClock();
        await using var supervisor = new WorkerSupervisor(Options(), clock, NullLogger<WorkerSupervisor>.Instance,
            async (flow, token) => await WorkerProcess.StartAsync(flow, dotnet, assembly, TimeSpan.FromSeconds(10), token));
        var first = await supervisor.EnsureStartedAsync("orders", TestContext.Current.CancellationToken);
        var second = await supervisor.EnsureStartedAsync("invoices", TestContext.Current.CancellationToken);
        using var process = Process.GetProcessById(first.ProcessId!.Value);
        process.Kill(entireProcessTree: true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await process.WaitForExitAsync(timeout.Token);
        while (supervisor.GetStatuses().Single(status => status.FlowId == "orders").State is "Ready" or "Draining")
            await Task.Delay(20, timeout.Token);
        var statuses = supervisor.GetStatuses();
        Assert.Equal("Backoff", statuses.Single(status => status.FlowId == "orders").State);
        Assert.Equal("Ready", statuses.Single(status => status.FlowId == "invoices").State);
        Assert.Equal(second.Generation, (await supervisor.EnsureStartedAsync("invoices", TestContext.Current.CancellationToken)).Generation);
        await Assert.ThrowsAsync<AdmissionRejectedException>(() => supervisor.EnsureStartedAsync("orders", TestContext.Current.CancellationToken));
        clock.Advance(TimeSpan.FromSeconds(10));
        var replacement = await supervisor.EnsureStartedAsync("orders", TestContext.Current.CancellationToken);
        Assert.NotEqual(first.Generation, replacement.Generation);
        Assert.Equal("Ready", replacement.State);
        Assert.Equal(second.Generation, (await supervisor.EnsureStartedAsync("invoices", TestContext.Current.CancellationToken)).Generation);
    }

    private sealed class AdjustableClock : TimeProvider
    {
        private long _utcTicks = DateTimeOffset.UtcNow.UtcTicks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);
        public void Advance(TimeSpan duration) => Interlocked.Add(ref _utcTicks, duration.Ticks);
    }

    private sealed class UnconfirmedTerminator : IWorkerProcessTerminator
    {
        public bool AllowConfirmation { get; set; }
        public async Task TerminateAsync(Process process, TimeSpan confirmationTimeout)
        {
            if (AllowConfirmation)
            {
                await WorkerProcessTerminator.Instance.TerminateAsync(process, confirmationTimeout);
                return;
            }
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
            }
            await WorkerProcessTerminator.ConfirmExitAsync(token => Task.Delay(Timeout.InfiniteTimeSpan, token), TimeSpan.FromMilliseconds(100));
        }
    }

    private sealed class BlockingStopWorker : IWorkerProcess
    {
        public int ProcessId => 1;
        public string Generation { get; } = Guid.NewGuid().ToString("N");
        public bool HasExited { get; private set; }
        public TaskCompletionSource Stopping { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowStop { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task PingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public async Task StopAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            Stopping.TrySetResult();
            await AllowStop.Task.WaitAsync(cancellationToken);
            HasExited = true;
        }
        public ValueTask DisposeAsync() { HasExited = true; return ValueTask.CompletedTask; }
    }

    private sealed class FakeWorker(int id) : IWorkerProcess
    {
        public int ProcessId { get; } = id;
        public string Generation { get; } = Guid.NewGuid().ToString("N");
        public bool HasExited { get; private set; }
        public bool FailDispose { get; set; }
        public bool BlockPing { get; set; }
        public bool Disposed { get; private set; }
        public Task PingAsync(CancellationToken cancellationToken)
            => BlockPing ? Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken) : Task.CompletedTask;
        public Task StopAsync(TimeSpan timeout, CancellationToken cancellationToken) { HasExited = true; return Task.CompletedTask; }
        public ValueTask DisposeAsync()
        {
            if (FailDispose) throw new IOException("termination not confirmed");
            HasExited = true;
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
