using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Mulse.Modules;
using Mulse.Modules.Abstractions;
using Mulse.Modules.Execution;
using Mulse.Modules.Mapping;
using Mulse.Modules.Workflow;
using Service.Mapping;
using Service.Modules;

namespace Service.Tests;

public sealed class MappingRuntimePreviewConcurrencyTests
{
    [Fact]
    public async Task ConcurrentDispatchScenarios_KeepInputsSettingsDiagnosticsAndResultsIsolated()
    {
        var invoker = new BlockingRenderInvoker();
        using var services = Services(renderInvoker: invoker);
        var requestA = DispatchRequest("A", "alpha");
        var requestB = DispatchRequest("B", "bravo");

        var previewA = MappingRuntimePreview.EvaluateAsync(requestA, services, TestContext.Current.CancellationToken);
        var previewB = MappingRuntimePreview.EvaluateAsync(requestB, services, TestContext.Current.CancellationToken);
        await invoker.BothEntered.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        requestA.Settings["batchMode"] = "PerSelection";
        requestA.Inputs[0].Metadata!["route"] = "B";
        invoker.Release("A");
        invoker.Release("B");
        var previews = await Task.WhenAll(previewA, previewB);

        var resultA = previews.Single(preview => preview.Outputs.Single().Content.StartsWith("A:", StringComparison.Ordinal));
        var resultB = previews.Single(preview => preview.Outputs.Single().Content.StartsWith("B:", StringComparison.Ordinal));
        Assert.Equal("A:alpha", Assert.Single(resultA.Outputs).Content);
        Assert.Equal("B:bravo", Assert.Single(resultB.Outputs).Content);
        Assert.Equal(new[] { "A" }, resultA.Diagnostics.Calls!.Single().SelectionValues);
        Assert.Equal(new[] { "B" }, resultB.Diagnostics.Calls!.Single().SelectionValues);
        Assert.Equal("PerPayload", resultA.Diagnostics.DispatchBatchMode);
        Assert.Equal("A", resultA.Outputs[0].Metadata["route"]);
        Assert.Equal(1, resultA.Diagnostics.OutputCount);
        Assert.Equal(1, resultB.Diagnostics.OutputCount);

        ((IDictionary<string, string>)resultA.Outputs[0].Metadata)["request"] = "mutated";
        Assert.Equal("B", resultB.Outputs[0].Metadata["request"]);
        Assert.Equal(new[] { "A", "B" }, invoker.Markers.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ConcurrentJoinScenarios_UseCurrentTransformSettingsAndSharedInvokerSafely()
    {
        var invoker = new BlockingTransformInvoker();
        using var services = Services(moduleInvoker: invoker);
        var requestA = JoinRequest("A", 1);
        var requestB = JoinRequest("B", 2);

        var previewA = MappingRuntimePreview.EvaluateAsync(requestA, services, TestContext.Current.CancellationToken);
        var previewB = MappingRuntimePreview.EvaluateAsync(requestB, services, TestContext.Current.CancellationToken);
        await invoker.BothEntered.WaitAsync(TestContext.Current.CancellationToken);
        invoker.Release("B");
        invoker.Release("A");
        var previews = await Task.WhenAll(previewA, previewB);

        var outputA = Assert.Single(previews.Single(preview => preview.Outputs.Single().Content.Contains("\"value\":\"A\"", StringComparison.Ordinal)).Outputs);
        var outputB = Assert.Single(previews.Single(preview => preview.Outputs.Single().Content.Contains("\"value\":\"B\"", StringComparison.Ordinal)).Outputs);
        Assert.Contains("\"id\":1", outputA.Content, StringComparison.Ordinal);
        Assert.Contains("\"id\":2", outputB.Content, StringComparison.Ordinal);
        Assert.Equal(new[] { "A", "B" }, invoker.Markers.Order(StringComparer.Ordinal));
        Assert.Equal(2, invoker.InvocationCount);
    }

    [Fact]
    public async Task CancellingOneConcurrentTransformPreview_DoesNotCancelOrContaminateTheOther()
    {
        var invoker = new BlockingTransformInvoker();
        using var services = Services(moduleInvoker: invoker);
        using var cancellationA = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var cancellationB = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var previewA = MappingRuntimePreview.EvaluateAsync(JoinRequest("cancel", 3), services, cancellationA.Token);
        var previewB = MappingRuntimePreview.EvaluateAsync(JoinRequest("continue", 4), services, cancellationB.Token);

        await invoker.BothEntered.WaitAsync(TestContext.Current.CancellationToken);
        cancellationA.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => previewA);
        invoker.Release("continue");
        var completed = await previewB;

        var output = Assert.Single(completed.Outputs);
        Assert.Contains("\"value\":\"continue\"", output.Content, StringComparison.Ordinal);
        Assert.Contains("\"id\":4", output.Content, StringComparison.Ordinal);
        Assert.Equal(2, invoker.InvocationCount);
    }

    [Fact]
    public async Task NonCooperativeBackends_ContinueAfterDeadlineButCannotPublishLateOutput()
    {
        var renderer = new NonCooperativeRenderInvoker(TestContext.Current.CancellationToken);
        var transform = new NonCooperativeTransformInvoker(TestContext.Current.CancellationToken);
        using var services = Services(renderInvoker: renderer, moduleInvoker: transform);
        var renderPreview = MappingRuntimePreview.EvaluateAsync(DispatchRequest("A", "sample"), services, TestContext.Current.CancellationToken);
        var joinPreview = MappingRuntimePreview.EvaluateAsync(JoinRequest("A", 1), services, TestContext.Current.CancellationToken);
        try
        {
            await Task.WhenAll(renderer.DeadlineObserved, transform.DeadlineObserved).WaitAsync(TimeSpan.FromSeconds(25), TestContext.Current.CancellationToken);
            Assert.False(renderPreview.IsCompleted);
            Assert.False(joinPreview.IsCompleted);
            renderer.Release();
            transform.Release();
            foreach (var preview in new[] { renderPreview, joinPreview })
            {
                var exception = await Assert.ThrowsAsync<ArgumentException>(() => preview);
                Assert.Contains("15-second cooperative execution budget", exception.Message, StringComparison.Ordinal);
                Assert.Contains("not a hard timeout", exception.Message, StringComparison.Ordinal);
            }
        }
        finally
        {
            renderer.Release();
            transform.Release();
        }
    }

    [Fact]
    public async Task ConcurrentPreviews_RealModuleInvokerHoldsIndependentSharedTransformLeasesThroughCompletionAndCancellation()
    {
        var sharedModule = new LeaseTrackingTransform();
        var catalog = new LeaseTrackingCatalog(sharedModule);
        await using var services = new ServiceCollection()
            .AddSingleton<IModuleCatalog>(catalog)
            .AddSingleton<IModuleInvoker, ModuleInvoker>()
            .BuildServiceProvider();
        Assert.IsType<ModuleInvoker>(services.GetRequiredService<IModuleInvoker>());
        using var cancellationA = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var previewA = MappingRuntimePreview.EvaluateAsync(JoinRequest("cancel", 3), services, cancellationA.Token);
        var previewB = MappingRuntimePreview.EvaluateAsync(JoinRequest("complete", 4), services, TestContext.Current.CancellationToken);
        await sharedModule.BothEntered.WaitAsync(TestContext.Current.CancellationToken);

        Assert.Same(sharedModule, catalog.SharedModule);
        Assert.Equal(2, catalog.AcquiredCount);
        Assert.Equal(2, catalog.ActiveLeaseCount);
        Assert.Equal(0, catalog.ReleasedCount);

        cancellationA.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => previewA);
        Assert.Equal("cancel", await sharedModule.CancelledMarker.Task.WaitAsync(TestContext.Current.CancellationToken));
        Assert.Equal(2, catalog.AcquiredCount);
        Assert.Equal(1, catalog.ReleasedCount);
        Assert.Equal(1, catalog.ActiveLeaseCount);
        Assert.False(previewB.IsCompleted);

        sharedModule.Release("complete");
        var completed = await previewB;
        Assert.Contains("\"value\":\"complete\"", Assert.Single(completed.Outputs).Content, StringComparison.Ordinal);
        Assert.Equal("complete", Assert.Single(sharedModule.CompletedMarkers));
        Assert.Equal(2, catalog.AcquiredCount);
        Assert.Equal(2, catalog.ReleasedCount);
        Assert.Equal(0, catalog.ActiveLeaseCount);
        Assert.Equal(new[] { 1, 2 }, catalog.AcquiredLeaseIds.Order());
        Assert.Equal(new[] { 1, 2 }, catalog.ReleasedLeaseIds.Order());
        Assert.Equal(2, catalog.ReleasedLeaseIds.Distinct().Count());
    }

    private static MappingRuntimePreviewRequest DispatchRequest(string marker, string content)
    {
        var choices = System.Text.Json.JsonSerializer.Serialize(new[]
        {
            new { value = marker, module = "xslt-render", settings = new Dictionary<string, string> { ["marker"] = marker, ["xsltText"] = "synthetic" } }
        });
        return new(1, RenderDispatchDefinition.ModuleId, "Synthetic",
            new Dictionary<string, string> { ["metadataKey"] = "route", ["batchMode"] = "PerPayload", ["casesJson"] = choices },
            [new("sample.json", content, "application/json", new Dictionary<string, string> { ["route"] = marker, ["request"] = marker })]);
    }

    private static MappingRuntimePreviewRequest JoinRequest(string marker, int id)
    {
        var settings = new Dictionary<string, string>
        {
            ["leftSourceId"] = "L", ["rightSourceId"] = "R", ["joinKeysJson"] = "[{\"leftPath\":\"$.id\",\"rightPath\":\"$.id\"}]",
            ["joinKind"] = "Inner", ["resultCardinality"] = "FanOut",
            ["mappingJson"] = "[{\"sourceKind\":\"Left\",\"sourcePath\":\"$.id\",\"targetField\":\"id\"},{\"sourceKind\":\"Transform\",\"targetField\":\"value\",\"transformModule\":\"shared-plugin\",\"transformInputs\":[{\"sourceKind\":\"Left\",\"sourcePath\":\"$.id\"}],\"transformSettings\":{\"marker\":\"" + marker + "\"}}]"
        };
        return new(1, MultiSourceJoinMapAugmentModule.ModuleId, "Synthetic", settings,
        [
            new("left.json", "{\"id\":" + id + "}", "application/json", new Dictionary<string, string> { ["sourceId"] = "L" }),
            new("right.json", "{\"id\":" + id + "}", "application/json", new Dictionary<string, string> { ["sourceId"] = "R" })
        ], AllowTrustedPlugins: true);
    }

    private static ServiceProvider Services(IRenderModuleInvoker? renderInvoker = null, IModuleInvoker? moduleInvoker = null)
        => new ServiceCollection()
            .AddSingleton<IRenderModuleInvoker>(renderInvoker ?? new BlockingRenderInvoker())
            .AddSingleton<IModuleInvoker>(moduleInvoker ?? new BlockingTransformInvoker())
            .BuildServiceProvider();

    private sealed class LeaseTrackingCatalog(LeaseTrackingTransform sharedModule) : IModuleCatalog
    {
        private readonly ConcurrentQueue<int> _acquiredLeaseIds = new();
        private readonly ConcurrentQueue<int> _releasedLeaseIds = new();
        private int _nextLeaseId;
        private int _activeLeaseCount;

        public LeaseTrackingTransform SharedModule => sharedModule;
        public int AcquiredCount => Volatile.Read(ref _nextLeaseId);
        public int ActiveLeaseCount => Volatile.Read(ref _activeLeaseCount);
        public int ReleasedCount => _releasedLeaseIds.Count;
        public IReadOnlyCollection<int> AcquiredLeaseIds => _acquiredLeaseIds.ToArray();
        public IReadOnlyCollection<int> ReleasedLeaseIds => _releasedLeaseIds.ToArray();

        public ValueTask<ModuleLease<ITransformModule>> LeaseTransformAsync(string moduleId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.Equals(moduleId, sharedModule.Descriptor.Id, StringComparison.Ordinal))
                throw new KeyNotFoundException(moduleId);

            var leaseId = Interlocked.Increment(ref _nextLeaseId);
            _acquiredLeaseIds.Enqueue(leaseId);
            Interlocked.Increment(ref _activeLeaseCount);
            var entry = new ModuleCatalogEntry("test-package", RuntimePackageSourceKind.BuiltIn, "shared-transform.dll", sharedModule.Descriptor);
            return ValueTask.FromResult(new ModuleLease<ITransformModule>(sharedModule, entry, () =>
            {
                _releasedLeaseIds.Enqueue(leaseId);
                Interlocked.Decrement(ref _activeLeaseCount);
                return ValueTask.CompletedTask;
            }));
        }

        public IReadOnlyList<ModuleCatalogEntry> GetAll() => throw new NotSupportedException();
        public IReadOnlyList<ModulePackageInfo> GetPackages() => throw new NotSupportedException();
        public IDisposable PinFlowModules(PipelineDefinition flow) => throw new NotSupportedException();
        public ValueTask<ModuleLease<IFetchModule>> LeaseFetchAsync(string moduleId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<ModuleLease<IParseModule>> LeaseParseAsync(string moduleId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<ModuleLease<IOrchestrationAugmentModule>> LeaseOrchestrationAugmentAsync(string moduleId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<ModuleLease<IRenderModule>> LeaseRenderAsync(string moduleId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<ModuleLease<IDeliverModule>> LeaseDeliverAsync(string moduleId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task SynchronizeAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ModulePackageInfo> UpsertManagedPackageAsync(ManagedModulePackageDefinition package, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ModulePackageInfo> ReloadPackageAsync(string packageId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task RemoveManagedPackageAsync(string packageId, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class LeaseTrackingTransform : ITransformModule
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _release = new(StringComparer.Ordinal);
        private readonly ConcurrentQueue<string> _completedMarkers = new();
        private readonly TaskCompletionSource _bothEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _entryCount;

        public ModuleDescriptor Descriptor { get; } = new("shared-plugin", "Shared test transform", ModuleKind.Transform, "Tracks concurrent transform invocations.");
        public Task BothEntered => _bothEntered.Task;
        public TaskCompletionSource<string> CancelledMarker { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlyCollection<string> CompletedMarkers => _completedMarkers.ToArray();

        public async Task<JsonNode?> InvokeAsync(FlowExecutionContext context, IReadOnlyList<JsonNode?> inputs,
            ModuleStepDefinition step, CancellationToken cancellationToken)
        {
            var marker = step.Settings["marker"];
            if (Interlocked.Increment(ref _entryCount) == 2)
                _bothEntered.TrySetResult();
            try
            {
                await _release.GetOrAdd(marker, _ => NewSignal()).Task.WaitAsync(cancellationToken);
                _completedMarkers.Enqueue(marker);
                return JsonValue.Create(marker);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                CancelledMarker.TrySetResult(marker);
                throw;
            }
        }

        public void Release(string marker) => _release.GetOrAdd(marker, _ => NewSignal()).TrySetResult();
        private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class NonCooperativeRenderInvoker(CancellationToken testToken) : IRenderModuleInvoker
    {
        private readonly TaskCompletionSource _deadlineObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task DeadlineObserved => _deadlineObserved.Task;
        public void Release() => _release.TrySetResult();

        public async Task<IntegrationBatch> RenderAsync(string moduleId, FlowExecutionContext context, IntegrationBatch batch,
            IReadOnlyDictionary<string, string> settings, CancellationToken cancellationToken)
        {
            using var registration = cancellationToken.Register(() => _deadlineObserved.TrySetResult());
            await _release.Task.WaitAsync(testToken);
            return batch;
        }
    }

    private sealed class NonCooperativeTransformInvoker(CancellationToken testToken) : IModuleInvoker
    {
        private readonly TaskCompletionSource _deadlineObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task DeadlineObserved => _deadlineObserved.Task;
        public void Release() => _release.TrySetResult();

        public async Task<JsonNode?> InvokeTransformAsync(string moduleId, FlowExecutionContext context, IReadOnlyList<JsonNode?> inputs,
            IReadOnlyDictionary<string, string> settings, CancellationToken cancellationToken)
        {
            using var registration = cancellationToken.Register(() => _deadlineObserved.TrySetResult());
            await _release.Task.WaitAsync(testToken);
            return JsonValue.Create("late");
        }
    }

    private sealed class BlockingRenderInvoker : IRenderModuleInvoker
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _release = new(StringComparer.Ordinal);
        private readonly ConcurrentQueue<string> _markers = new();
        private readonly TaskCompletionSource _bothEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _entryCount;

        public Task BothEntered => _bothEntered.Task;
        public IReadOnlyCollection<string> Markers => _markers.ToArray();

        public Task<IntegrationBatch> RenderAsync(string moduleId, FlowExecutionContext context, IntegrationBatch batch,
            IReadOnlyDictionary<string, string> settings, CancellationToken cancellationToken)
        {
            var marker = settings["marker"];
            _markers.Enqueue(marker);
            if (Interlocked.Increment(ref _entryCount) == 2)
                _bothEntered.TrySetResult();
            return RenderAfterReleaseAsync(marker, batch, cancellationToken);
        }

        private async Task<IntegrationBatch> RenderAfterReleaseAsync(string marker, IntegrationBatch batch, CancellationToken cancellationToken)
        {
            await _release.GetOrAdd(marker, _ => NewSignal()).Task.WaitAsync(cancellationToken);
            return new IntegrationBatch(batch.Payloads.Select(payload => payload with
            {
                Content = BinaryData.FromString(marker + ":" + payload.GetText())
            }).ToArray());
        }

        public void Release(string marker) => _release.GetOrAdd(marker, _ => NewSignal()).TrySetResult();

        private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class BlockingTransformInvoker : IModuleInvoker
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _release = new(StringComparer.Ordinal);
        private readonly ConcurrentQueue<string> _markers = new();
        private readonly TaskCompletionSource _bothEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _entryCount;

        public Task BothEntered => _bothEntered.Task;
        public IReadOnlyCollection<string> Markers => _markers.ToArray();
        public int InvocationCount => Volatile.Read(ref _entryCount);

        public async Task<JsonNode?> InvokeTransformAsync(string moduleId, FlowExecutionContext context, IReadOnlyList<JsonNode?> inputs,
            IReadOnlyDictionary<string, string> settings, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var marker = settings["marker"];
            _markers.Enqueue(marker);
            if (Interlocked.Increment(ref _entryCount) == 2)
                _bothEntered.TrySetResult();
            await _release.GetOrAdd(marker, _ => NewSignal()).Task.WaitAsync(cancellationToken);
            return JsonValue.Create(marker);
        }

        public void Release(string marker) => _release.GetOrAdd(marker, _ => NewSignal()).TrySetResult();

        private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
