using Microsoft.Extensions.Logging.Abstractions;
using Service.Triggers;

namespace Service.Tests;

public sealed class TriggerAdmissionTests
{
    [Fact]
    public async Task Push_CapacityRejectionRetainsTheOriginalSignalUntilAdmitted()
    {
        var source = new TriggerSource();
        var runtime = new BusyOnceRuntime(PipelineTriggerMode.Push);
        var catalog = new FakeExecutableModuleCatalog().AddFetch(source);
        using var service = new PushTriggeredFlowService(runtime, catalog, NullLogger<PushTriggeredFlowService>.Instance);
        await service.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await runtime.Admitted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(2, runtime.Attempts);
            Assert.Equal(1, source.Signals);
        }
        finally { await service.StopAsync(TestContext.Current.CancellationToken); }
    }

    [Fact]
    public async Task Push_OneFlowRegistrationFailureDoesNotPreventOtherFlowsFromRunning()
    {
        var runtime = new MultiPushFlowRuntime();
        var catalog = new FakeExecutableModuleCatalog()
            .AddFetch(new RegistrationTrigger("broken-source", shouldFail: true))
            .AddFetch(new RegistrationTrigger("healthy-source", shouldFail: false));
        using var service = new PushTriggeredFlowService(runtime, catalog, NullLogger<PushTriggeredFlowService>.Instance);
        await service.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await runtime.HealthyFlowExecuted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(["healthy"], runtime.ExecutedFlowIds);
        }
        finally { await service.StopAsync(TestContext.Current.CancellationToken); }
    }

    [Fact]
    public async Task RetryDriver_ModuleCancellationDoesNotTerminateWorkerOrBlockOtherRetries()
    {
        var store = new InMemoryFlowRetryStateStore();
        await store.UpsertAsync(new FlowRetryState
        {
            FlowId = "orders",
            ExecutionId = "execution-1",
            StageId = "fetch:source",
            NextAttemptAt = DateTimeOffset.MinValue
        }, TestContext.Current.CancellationToken);
        var runtime = new CancellationOnceRuntime();
        using var service = new RetryDrivenFlowService(runtime, store, TimeProvider.System, NullLogger<RetryDrivenFlowService>.Instance);
        await service.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await runtime.SecondAttempt.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(2, runtime.Attempts);
            Assert.False(service.ExecuteTask!.IsFaulted);
        }
        finally { await service.StopAsync(TestContext.Current.CancellationToken); }
    }

    [Fact]
    public async Task Interval_AdmissionRejectionDoesNotPostponeDueWorkByAnEntireInterval()
    {
        var runtime = new BusyOnceRuntime(PipelineTriggerMode.Interval);
        using var service = new ScheduledFlowService(runtime, TimeProvider.System, NullLogger<ScheduledFlowService>.Instance);
        await service.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await runtime.Admitted.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Equal(2, runtime.Attempts);
        }
        finally { await service.StopAsync(TestContext.Current.CancellationToken); }
    }

    private sealed class BusyOnceRuntime(PipelineTriggerMode mode) : IFlowRuntime
    {
        private int _attempts;
        public int Attempts => Volatile.Read(ref _attempts);
        public TaskCompletionSource Admitted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlyList<PipelineDefinition> GetConfiguredFlows() => [new()
        {
            Id = "orders", Enabled = true,
            Trigger = new() { Mode = mode, RunOnStartup = true, Interval = TimeSpan.FromDays(1) },
            Fetches = [new() { Id = "source", Fetch = new() { Module = "push-source" } }]
        }];
        public Task<FlowExecutionResult> ExecuteAsync(string flowId, CancellationToken token)
        {
            if (Interlocked.Increment(ref _attempts) == 1) throw new AdmissionRejectedException("Simulated execution capacity.");
            Admitted.TrySetResult();
            return Task.FromResult(new FlowExecutionResult(flowId, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 0, [], FlowExecutionOutcome.Completed, null));
        }
        public Task<FlowExecutionResult?> ReleaseDueBatchAsync(string flowId, CancellationToken token) => throw new NotSupportedException();
        public Task<FlowExecutionResult> ReleaseCollectedBatchAsync(string flowId, string instanceId, int count, CancellationToken token) => throw new NotSupportedException();
        public Task<FlowExecutionResult?> ResumeRetryAsync(FlowRetryState retry, CancellationToken token) => throw new NotSupportedException();
        public Task<FlowExecutionResult> RetrySourceOutcomesAsync(string flowId, CancellationToken token) => throw new NotSupportedException();
    }

    private sealed class CancellationOnceRuntime : IFlowRuntime
    {
        private int _attempts;
        public int Attempts => Volatile.Read(ref _attempts);
        public TaskCompletionSource SecondAttempt { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlyList<PipelineDefinition> GetConfiguredFlows() => [];
        public Task<FlowExecutionResult> ExecuteAsync(string flowId, CancellationToken token) => throw new NotSupportedException();
        public Task<FlowExecutionResult?> ResumeRetryAsync(FlowRetryState retry, CancellationToken token)
        {
            if (Interlocked.Increment(ref _attempts) == 1) throw new OperationCanceledException("module cancelled its own operation");
            SecondAttempt.TrySetResult();
            return Task.FromResult<FlowExecutionResult?>(null);
        }
        public Task<FlowExecutionResult?> ReleaseDueBatchAsync(string flowId, CancellationToken token) => throw new NotSupportedException();
        public Task<FlowExecutionResult> ReleaseCollectedBatchAsync(string flowId, string instanceId, int count, CancellationToken token) => throw new NotSupportedException();
        public Task<FlowExecutionResult> RetrySourceOutcomesAsync(string flowId, CancellationToken token) => throw new NotSupportedException();
    }

    private sealed class MultiPushFlowRuntime : IFlowRuntime
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _executedFlowIds = new();
        public TaskCompletionSource HealthyFlowExecuted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlyList<string> ExecutedFlowIds => _executedFlowIds.ToArray();
        public IReadOnlyList<PipelineDefinition> GetConfiguredFlows() =>
        [
            PushFlow("broken", "broken-source"),
            PushFlow("healthy", "healthy-source")
        ];
        public Task<FlowExecutionResult> ExecuteAsync(string flowId, CancellationToken token)
        {
            _executedFlowIds.Enqueue(flowId);
            if (flowId == "healthy") HealthyFlowExecuted.TrySetResult();
            return Task.FromResult(new FlowExecutionResult(flowId, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 0, [], FlowExecutionOutcome.Completed, null));
        }
        public Task<FlowExecutionResult?> ReleaseDueBatchAsync(string flowId, CancellationToken token) => throw new NotSupportedException();
        public Task<FlowExecutionResult> ReleaseCollectedBatchAsync(string flowId, string instanceId, int count, CancellationToken token) => throw new NotSupportedException();
        public Task<FlowExecutionResult?> ResumeRetryAsync(FlowRetryState retry, CancellationToken token) => throw new NotSupportedException();
        public Task<FlowExecutionResult> RetrySourceOutcomesAsync(string flowId, CancellationToken token) => throw new NotSupportedException();

        private static PipelineDefinition PushFlow(string id, string moduleId) => new()
        {
            Id = id,
            Enabled = true,
            Trigger = new() { Mode = PipelineTriggerMode.Push },
            Fetches = [new() { Id = "source", Fetch = new() { Module = moduleId } }]
        };
    }

    private sealed class RegistrationTrigger(string id, bool shouldFail) : IPushTriggeredFetchModule, IAsyncDisposable
    {
        public ModuleDescriptor Descriptor { get; } = new(id, id, ModuleKind.Fetch, "Test trigger registration");
        public Task<IAsyncDisposable> RegisterTriggerAsync(PushFlowTriggerContext context, ModuleStepDefinition step, CancellationToken token)
        {
            if (shouldFail) throw new InvalidOperationException("registration failed");
            context.Signal("healthy trigger");
            return Task.FromResult<IAsyncDisposable>(this);
        }
        public Task<IntegrationBatch> FetchAsync(FlowExecutionContext context, IntegrationBatch input, ModuleStepDefinition step, CancellationToken token)
            => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class TriggerSource : IPushTriggeredFetchModule, IAsyncDisposable
    {
        public ModuleDescriptor Descriptor { get; } = new("push-source", "Push source", ModuleKind.Fetch, "Single test signal");
        public int Signals { get; private set; }
        public Task<IAsyncDisposable> RegisterTriggerAsync(PushFlowTriggerContext context, ModuleStepDefinition step, CancellationToken token)
        {
            Signals++;
            context.Signal("one signal only");
            return Task.FromResult<IAsyncDisposable>(this);
        }
        public Task<IntegrationBatch> FetchAsync(FlowExecutionContext context, IntegrationBatch input, ModuleStepDefinition step, CancellationToken token)
            => throw new InvalidOperationException("The fake runtime must not execute a real fetch.");
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
