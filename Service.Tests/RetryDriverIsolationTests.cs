using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Service.Triggers;

namespace Service.Tests;

public sealed class RetryDriverIsolationTests
{
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task<InMemoryFlowRetryStateStore> StoreAsync(params string[] flows)
    {
        var store = new InMemoryFlowRetryStateStore();
        for (var index = 0; index < flows.Length; index++)
            await store.UpsertAsync(new FlowRetryState
            {
                FlowId = flows[index], ExecutionId = $"execution-{index}", StageId = "fetch:source",
                NextAttemptAt = DateTimeOffset.MinValue
            }, default);
        return store;
    }

    private static RetryDrivenFlowService Driver(IFlowRuntime runtime, IFlowRetryStateStore store, int limit)
        => new(runtime, store, TimeProvider.System, NullLogger<RetryDrivenFlowService>.Instance,
            options: Options.Create(new ProcessingOptions { MaxConcurrentExecutions = limit }));

    [Fact]
    public async Task BlockedRetryDoesNotPreventIndependentFlowAndIsNotStartedTwice()
    {
        var store = await StoreAsync("orders", "ORDERS", "invoices");
        var release = Signal();
        var orderStarted = Signal();
        var invoiceStarted = Signal();
        var runtime = new RetryRuntime(async (retry, _) =>
        {
            if (retry.FlowId.Equals("orders", StringComparison.OrdinalIgnoreCase))
            {
                orderStarted.TrySetResult();
                await release.Task;
            }
            else invoiceStarted.TrySetResult();
            return null;
        });
        using var service = Driver(runtime, store, 2);
        await service.StartAsync(default);
        try
        {
            await Task.WhenAll(orderStarted.Task, invoiceStarted.Task).WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(TimeSpan.FromSeconds(3));
            Assert.Equal(1, runtime.Calls.Count(flow => flow.Equals("orders", StringComparison.OrdinalIgnoreCase)));
            Assert.Contains("invoices", runtime.Calls);
            Assert.False(service.ExecuteTask!.IsFaulted);
        }
        finally
        {
            release.TrySetResult();
            await service.StopAsync(default);
        }
    }

    [Fact]
    public async Task BoundedDriverRotatesDueFlowsWhenCapacityIsOne()
    {
        var store = await StoreAsync("orders", "ORDERS", "orders", "invoices");
        var orderStarted = Signal();
        var invoiceStarted = Signal();
        var release = Signal();
        var runtime = new RetryRuntime(async (retry, _) =>
        {
            if (retry.FlowId == "orders")
            {
                orderStarted.TrySetResult();
                await release.Task;
            }
            else invoiceStarted.TrySetResult();
            return null;
        });
        using var service = Driver(runtime, store, 1);
        await service.StartAsync(default);
        try
        {
            await orderStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(invoiceStarted.Task.IsCompleted);
            release.TrySetResult();
            await invoiceStarted.Task.WaitAsync(TimeSpan.FromSeconds(6));
            Assert.Equal(new[] { "orders", "invoices" }, runtime.Calls.Take(2));
        }
        finally
        {
            release.TrySetResult();
            await service.StopAsync(default);
        }
    }

    [Fact]
    public async Task UnavailableRetryDoesNotStarveAnotherRetryOfTheSameFlow()
    {
        var store = await StoreAsync("orders", "ORDERS");
        var first = Signal();
        var second = Signal();
        var runtime = new RetryRuntime((retry, _) =>
        {
            if (retry.ExecutionId == "execution-0") first.TrySetResult();
            if (retry.ExecutionId == "execution-1") second.TrySetResult();
            return Task.FromResult<FlowExecutionResult?>(null);
        });
        using var service = Driver(runtime, store, 1);
        await service.StartAsync(default);
        try
        {
            await first.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await second.Task.WaitAsync(TimeSpan.FromSeconds(6));
            Assert.Equal(new[] { "orders", "ORDERS" }, runtime.Calls.Take(2));
        }
        finally { await service.StopAsync(default); }
    }

    [Fact]
    public async Task SynchronouslyBlockedRetryDoesNotBlockDispatchOfAnotherFlow()
    {
        var store = await StoreAsync("orders", "invoices");
        using var release = new ManualResetEventSlim();
        var orderStarted = Signal();
        var invoiceStarted = Signal();
        var runtime = new RetryRuntime((retry, _) =>
        {
            if (retry.FlowId == "orders")
            {
                orderStarted.TrySetResult();
                release.Wait();
            }
            else invoiceStarted.TrySetResult();
            return Task.FromResult<FlowExecutionResult?>(null);
        });
        using var service = Driver(runtime, store, 2);
        await service.StartAsync(default);
        try
        {
            await Task.WhenAll(orderStarted.Task, invoiceStarted.Task).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(service.ExecuteTask!.IsFaulted);
        }
        finally
        {
            release.Set();
            await service.StopAsync(default);
        }
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task MaintenanceDrainsActiveRetryAndDefersOtherFlowsUntilResumed(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        using var lifetime = new ProcessingCoordinatorTests.TestLifetime();
        var options = Options.Create(new ProcessingOptions { MaxConcurrentExecutions = 1 });
        using var coordinator = new ProcessingCoordinator(pair.Store, lifetime, options, NullLogger<ProcessingCoordinator>.Instance);
        var store = await StoreAsync("orders", "invoices");
        var started = Signal();
        var independentStarted = Signal();
        var release = Signal();
        var inner = new RetryRuntime(async (retry, _) =>
        {
            if (retry.FlowId == "orders")
            {
                started.TrySetResult();
                await release.Task;
            }
            else independentStarted.TrySetResult();
            return null;
        });
        using var service = new RetryDrivenFlowService(new CoordinatedFlowRuntime(inner, coordinator), store,
            TimeProvider.System, NullLogger<RetryDrivenFlowService>.Instance, processing: coordinator, options: options);
        await service.StartAsync(default);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("Draining", (await coordinator.SetMaintenanceAsync(true, default)).State);
            Assert.False(independentStarted.Task.IsCompleted);
            release.TrySetResult();
            await coordinator.WaitForDrainAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("Paused", coordinator.GetStatus().State);
            await Task.Delay(TimeSpan.FromSeconds(3));
            Assert.False(independentStarted.Task.IsCompleted);
            await coordinator.SetMaintenanceAsync(false, default);
            await independentStarted.Task.WaitAsync(TimeSpan.FromSeconds(6));
        }
        finally
        {
            release.TrySetResult();
            await service.StopAsync(default);
        }
    }

    [Fact]
    public async Task ShutdownWaitsForTrackedRetryThatHasNotStopped()
    {
        var store = await StoreAsync("orders");
        var started = Signal();
        var release = Signal();
        var runtime = new RetryRuntime(async (_, _) =>
        {
            started.TrySetResult();
            await release.Task;
            return null;
        });
        using var service = Driver(runtime, store, 1);
        await service.StartAsync(default);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
            await service.StopAsync(timeout.Token);
            Assert.False(service.ExecuteTask!.IsCompleted);
            release.TrySetResult();
            await service.ExecuteTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            release.TrySetResult();
            await service.StopAsync(default);
        }
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task AssignedRetryIsNotDispatchedWhileIndependentRetryProceeds(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var assigned = new FlowExecutionContext("orders", "execution-0", DateTimeOffset.UtcNow);
        await pair.Journal.BeginAsync(new() { Id = assigned.FlowId }, assigned, default);
        var incarnation = Guid.NewGuid();
        var assignment = await pair.Journal.SeedLegacyWorkerAssignmentAsync(assigned.FlowId, assigned.ExecutionId, incarnation, default);
        var restarted = fixture.Journal();
        Assert.Single(await restarted.Journal.RecoverAsync(default));
        var store = await StoreAsync("orders", "invoices");
        var independentStarted = Signal();
        var runtime = new RetryRuntime((_, _) =>
        {
            independentStarted.TrySetResult();
            return Task.FromResult<FlowExecutionResult?>(null);
        });
        using var service = new RetryDrivenFlowService(runtime, store, TimeProvider.System,
            NullLogger<RetryDrivenFlowService>.Instance, restarted.Journal,
            options: Options.Create(new ProcessingOptions { MaxConcurrentExecutions = 2 }));
        await service.StartAsync(default);
        try
        {
            await independentStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(TimeSpan.FromSeconds(3));
            Assert.All(runtime.Calls, flow => Assert.Equal("invoices", flow));
            Assert.True(await restarted.Journal.IsDeliveryHeldAsync(assigned.ExecutionId, default));
        }
        finally { await service.StopAsync(default); }
        await restarted.Journal.ReconcileStoppedWorkerAsync(assigned.FlowId, assigned.ExecutionId, incarnation, assignment, default);
        Assert.False(await restarted.Journal.IsDeliveryHeldAsync(assigned.ExecutionId, default));
    }

    private sealed class RetryRuntime(Func<FlowRetryState, CancellationToken, Task<FlowExecutionResult?>> resume) : IFlowRuntime
    {
        public ConcurrentQueue<string> Calls { get; } = new();
        public Task<FlowExecutionResult?> ResumeRetryAsync(FlowRetryState retry, CancellationToken token)
        {
            Calls.Enqueue(retry.FlowId);
            return resume(retry, token);
        }
        public IReadOnlyList<PipelineDefinition> GetConfiguredFlows() => [];
        public Task<FlowExecutionResult> ExecuteAsync(string flowId, CancellationToken token) => throw new NotSupportedException();
        public Task<FlowExecutionResult?> ReleaseDueBatchAsync(string flowId, CancellationToken token) => throw new NotSupportedException();
        public Task<FlowExecutionResult> ReleaseCollectedBatchAsync(string flowId, string instanceId, int count, CancellationToken token) => throw new NotSupportedException();
        public Task<FlowExecutionResult> RetrySourceOutcomesAsync(string flowId, CancellationToken token) => throw new NotSupportedException();
    }
}
