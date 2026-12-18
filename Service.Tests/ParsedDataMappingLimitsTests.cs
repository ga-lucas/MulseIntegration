using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Mulse.Modules.Mapping;
using Service.Mapping;

namespace Service.Tests;

public sealed class ParsedDataMappingLimitsTests
{
    private static async Task<IResult> Invoke(string method, object request, IServiceProvider services, CancellationToken ct)
    {
        var entry = typeof(ParsedDataMappingEndpoints).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Static)!;
        return await (Task<IResult>)entry.Invoke(null, [request, services, ct])!;
    }

    private static ParsedDataInspection Value(IResult result) => Assert.IsType<ParsedDataInspection>(Assert.IsAssignableFrom<IValueHttpResult>(result).Value);
    private static string Map => ParsedDataMappingTests.MapJson(new ParsedDataFieldMap { SourcePath = "/id", TargetPath = "/id" });
    private static string TransformMap => ParsedDataMappingTests.MapJson(new ParsedDataFieldMap { Kind = "Transform", TargetPath = "/id", TransformModule = "test", TransformInputs = [new() { SourcePath = "/id" }] });

    [Fact]
    public async Task ParserRequestAggregateBoundaryAndInvalidInputsAreCheckedBeforeLease()
    {
        var catalog = new TestCatalog();
        using var services = new ServiceCollection().AddSingleton<IModuleCatalog>(catalog).BuildServiceProvider();
        var request = new ParsedDataSampleRequest("{}", ParserModule: "test", ParserSettings: new() { ["x"] = "" }, AllowTrustedPlugins: true);
        var fixedSize = request.Text.Length + request.Format.Length + request.ParserModule!.Length + 1;
        var atLimit = request with { ParserSettings = new() { ["x"] = new string('a', ParsedDataMapping.MaxCharacters - fixedSize) } };
        Assert.Equal(1, Value(await Invoke("InspectAsync", atLimit, services, TestContext.Current.CancellationToken)).RecordCount);
        Assert.Equal(1, catalog.Leases);
        var rejected = new[]
        {
            atLimit with { ParserSettings = new() { ["x"] = atLimit.ParserSettings!["x"] + "a" } },
            request with { Format = "bad" }, request with { RecordPath = "invalid" },
            request with { BinaryContent = "invalid" },
            request with { ParserSettings = Enumerable.Range(0, 65).ToDictionary(i => i.ToString(), _ => "") }
        };
        foreach (var item in rejected)
            await Assert.ThrowsAsync<ArgumentException>(() => Invoke("InspectAsync", item, services, TestContext.Current.CancellationToken));
        Assert.Equal(1, catalog.Leases);
    }

    [Fact]
    public async Task UpstreamAggregateAndLaterInvalidStageAreRejectedBeforeParser()
    {
        var catalog = new TestCatalog();
        using var services = new ServiceCollection().AddSingleton<IModuleCatalog>(catalog).BuildServiceProvider();
        var stage = new ParsedDataUpstreamStep("parsed-data-map-augment", new() { ["mappingJson"] = Map, ["extra"] = new string('x', 510_000) });
        var request = new ParsedDataSampleRequest("{}", ParserModule: "test", ParserSettings: new() { ["extra"] = new string('x', 490_000) }, AllowTrustedPlugins: true,
            Upstream: new("source", "source", [stage]));
        await Assert.ThrowsAsync<ArgumentException>(() => Invoke("InspectAsync", request, services, TestContext.Current.CancellationToken));
        var badStage = new ParsedDataUpstreamStep("parsed-data-map-augment", new() { ["mappingJson"] = Map, ["inputFormat"] = "invalid" });
        await Assert.ThrowsAsync<ArgumentException>(() => Invoke("InspectAsync", request with { ParserSettings = null, Upstream = request.Upstream! with { Steps = [stage with { Settings = new() { ["mappingJson"] = Map } }, badStage] } }, services, TestContext.Current.CancellationToken));
        Assert.Equal(0, catalog.Leases);
    }

    [Fact]
    public async Task PreviewExpectedAndAggregateAreValidatedBeforeTransform()
    {
        var invoker = new TestInvoker();
        using var services = new ServiceCollection().AddSingleton<IModuleInvoker>(invoker).BuildServiceProvider();
        var request = new ParsedDataPreviewRequest(TransformMap, "{\"id\":1}", ExpectedJson: "{", AllowTrustedPlugins: true);
        await Assert.ThrowsAsync<ArgumentException>(() => Invoke("PreviewAsync", request, services, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() => Invoke("PreviewAsync", request with { ExpectedJson = "null" }, services, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() => Invoke("PreviewAsync", request with { ExpectedJson = new string(' ', ParsedDataMapping.MaxCharacters) }, services, TestContext.Current.CancellationToken));
        Assert.Equal(0, invoker.Calls);
        var fixedSize = request.MappingJson.Length + request.ParsedData.Length + request.Format.Length;
        var exact = request with { ExpectedJson = new string(' ', ParsedDataMapping.MaxCharacters - fixedSize) };
        await Invoke("PreviewAsync", exact, services, TestContext.Current.CancellationToken);
        Assert.Equal(1, invoker.Calls);
        await Assert.ThrowsAsync<ArgumentException>(() => Invoke("PreviewAsync", exact with { ExpectedJson = exact.ExpectedJson + " " }, services, TestContext.Current.CancellationToken));
        Assert.Equal(1, invoker.Calls);
    }

    [Fact]
    public async Task DirectParserPayloadCountAndAggregateSizeHaveExactBoundaries()
    {
        var catalog = new TestCatalog();
        using var services = new ServiceCollection().AddSingleton<IModuleCatalog>(catalog).BuildServiceProvider();
        var request = new ParsedDataSampleRequest("{}", ParserModule: "test", AllowTrustedPlugins: true);
        catalog.Output = new(Enumerable.Range(0, 128).Select(_ => Payload("{}", "", "")).ToArray());
        Assert.Equal(128, Value(await Invoke("InspectAsync", request, services, TestContext.Current.CancellationToken)).Samples!.Count);
        catalog.Output = new(Enumerable.Range(0, 129).Select(_ => Payload("{}", "", "")).ToArray());
        Assert.Contains("128 payloads", (await Assert.ThrowsAsync<ArgumentException>(() => Invoke("InspectAsync", request, services, TestContext.Current.CancellationToken))).Message);
        catalog.Output = new([Payload("\"" + new string('a', 999_998) + "\"", "", "")]);
        Assert.Single(Value(await Invoke("InspectAsync", request, services, TestContext.Current.CancellationToken)).Samples!);
        catalog.Output = new([Payload("\"" + new string('a', 999_999) + "\"", "", "")]);
        Assert.Contains("aggregate size", (await Assert.ThrowsAsync<ArgumentException>(() => Invoke("InspectAsync", request, services, TestContext.Current.CancellationToken))).Message);
    }

    [Fact]
    public async Task MetadataEntryLimitIsCheckedBeforeInspection()
    {
        var catalog = new TestCatalog();
        using var services = new ServiceCollection().AddSingleton<IModuleCatalog>(catalog).BuildServiceProvider();
        var request = new ParsedDataSampleRequest("{}", ParserModule: "test", AllowTrustedPlugins: true);
        var metadata = Enumerable.Range(0, 1024).ToDictionary(i => i.ToString(), _ => "");
        catalog.Output = new([Payload("{}") with { Metadata = metadata }]);
        Assert.Equal(1, Value(await Invoke("InspectAsync", request, services, TestContext.Current.CancellationToken)).RecordCount);
        metadata["extra"] = "";
        Assert.Contains("1024", (await Assert.ThrowsAsync<ArgumentException>(() => Invoke("InspectAsync", request, services, TestContext.Current.CancellationToken))).Message);
    }

    [Fact]
    public async Task BinaryLimitIsCheckedBeforeParserLease()
    {
        var catalog = new TestCatalog();
        using var services = new ServiceCollection().AddSingleton<IModuleCatalog>(catalog).BuildServiceProvider();
        var request = new ParsedDataSampleRequest("", ParserModule: "test", BinaryContent: Convert.ToBase64String(new byte[10 * 1024 * 1024]), AllowTrustedPlugins: true);
        await Invoke("InspectAsync", request, services, TestContext.Current.CancellationToken);
        Assert.Equal(1, catalog.Leases);
        var tooLarge = request with { BinaryContent = Convert.ToBase64String(new byte[10 * 1024 * 1024 + 1]) };
        await Assert.ThrowsAsync<ArgumentException>(() => Invoke("InspectAsync", tooLarge, services, TestContext.Current.CancellationToken));
        Assert.Equal(1, catalog.Leases);
    }

    [Fact]
    public async Task InvalidLaterPayloadAndNormalizedExpansionProduceNoInspection()
    {
        var catalog = new TestCatalog { Output = new([Payload("{}"), Payload("invalid")]) };
        using var services = new ServiceCollection().AddSingleton<IModuleCatalog>(catalog).BuildServiceProvider();
        var request = new ParsedDataSampleRequest("{}", ParserModule: "test", AllowTrustedPlugins: true);
        await Assert.ThrowsAsync<ArgumentException>(() => Invoke("InspectAsync", request, services, TestContext.Current.CancellationToken));
        Assert.Equal(1, catalog.Releases);
        catalog.Output = new([Payload(new string('\n', 300_000), "", ""), Payload(new string('\n', 300_000), "", "")]);
        Assert.Contains("Parsed sample output", (await Assert.ThrowsAsync<ArgumentException>(() => Invoke("InspectAsync", request with { Format = "Text" }, services, TestContext.Current.CancellationToken))).Message);
        Assert.Equal(2, catalog.Releases);
    }

    [Fact]
    public async Task LateParserResultIsCancelledAndLeaseReleasedWithoutRunningStages()
    {
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = new TaskCompletionSource<IntegrationBatch>(TaskCreationOptions.RunContinuationsAsynchronously);
        var catalog = new TestCatalog { OnParse = () => { entered.SetResult(); return result.Task; } };
        var invoker = new TestInvoker();
        using var services = new ServiceCollection().AddSingleton<IModuleCatalog>(catalog).AddSingleton<IModuleInvoker>(invoker).BuildServiceProvider();
        var request = new ParsedDataSampleRequest("{}", ParserModule: "test", AllowTrustedPlugins: true,
            Upstream: new("source", "source", [new("parsed-data-map-augment", new() { ["mappingJson"] = TransformMap })]));
        var operation = Invoke("InspectAsync", request, services, cancelled.Token);
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        cancelled.Cancel();
        result.SetResult(new([Payload("{}") ]));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
        Assert.Equal(1, catalog.Releases);
        Assert.Equal(0, invoker.Calls);
    }

    [Fact]
    public async Task LateTransformResultDoesNotPublishPreview()
    {
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var invoker = new TestInvoker { OnInvoke = () => { entered.SetResult(); return result.Task; } };
        using var services = new ServiceCollection().AddSingleton<IModuleInvoker>(invoker).BuildServiceProvider();
        var request = new ParsedDataPreviewRequest(TransformMap, "{\"id\":1}", AllowTrustedPlugins: true);
        var operation = Invoke("PreviewAsync", request, services, cancelled.Token);
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        cancelled.Cancel();
        result.SetResult(JsonValue.Create(1));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
        Assert.Equal(1, invoker.Calls);
    }

    [Fact]
    public async Task LateUpstreamTransformDoesNotInvokeFollowingStage()
    {
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var invoker = new TestInvoker { OnInvoke = () => { entered.SetResult(); return result.Task; } };
        var catalog = new TestCatalog { Output = new([Payload("{\"id\":1}")]) };
        using var services = new ServiceCollection().AddSingleton<IModuleCatalog>(catalog).AddSingleton<IModuleInvoker>(invoker).BuildServiceProvider();
        var stage = new ParsedDataUpstreamStep("parsed-data-map-augment", new() { ["mappingJson"] = TransformMap });
        var request = new ParsedDataSampleRequest("{}", ParserModule: "test", AllowTrustedPlugins: true, Upstream: new("source", "source", [stage, stage]));
        var operation = Invoke("InspectAsync", request, services, cancelled.Token);
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        cancelled.Cancel();
        result.SetResult(JsonValue.Create(1));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
        Assert.Equal(1, invoker.Calls);
        Assert.Equal(1, catalog.Releases);
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Production")]
    public async Task PluginFailuresAreSanitizedInHttpResponsesAndLogs(string environment)
    {
        const string secret = "plugin-secret-should-not-leak";
        var catalog = new TestCatalog();
        var invoker = new TestInvoker();
        var logs = new CapturingLoggerProvider();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);
        builder.Services.AddSingleton<IModuleCatalog>(catalog);
        builder.Services.AddSingleton<IModuleInvoker>(invoker);
        await using var app = builder.Build();
        app.MapParsedDataMappingEndpoints();
        await app.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var http = new HttpClient { BaseAddress = new Uri(address) };
            var sample = new ParsedDataSampleRequest("{}", ParserModule: "test", AllowTrustedPlugins: true);
            var preview = new ParsedDataPreviewRequest(TransformMap, "[{\"id\":1},{\"id\":2}]", AllowTrustedPlugins: true);
            async Task AssertSanitized(string path, object request)
            {
                using var response = await http.PostAsJsonAsync(path, request, TestContext.Current.CancellationToken);
                var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
                Assert.Contains("trusted sample plugin failed", body);
                Assert.DoesNotContain(secret, body);
                Assert.DoesNotContain("outputJson", body, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("parsedData", body, StringComparison.OrdinalIgnoreCase);
            }
            const string inspectPath = "/api/flow-designer/parsed-mapping/inspect";
            const string previewPath = "/api/flow-designer/parsed-mapping/preview";
            catalog.OnLease = () => throw new ArgumentException(secret);
            await AssertSanitized(inspectPath, sample);
            catalog.OnLease = null;
            catalog.OnParse = () => Task.FromException<IntegrationBatch>(new ArgumentException(secret));
            await AssertSanitized(inspectPath, sample);
            Assert.Equal(1, catalog.Releases);
            catalog.OnParse = null;
            catalog.OnRelease = () => throw new InvalidOperationException(secret);
            await AssertSanitized(inspectPath, sample);
            catalog.OnRelease = null;
            invoker.OnInvoke = () => invoker.Calls == 1 ? Task.FromResult<JsonNode?>(JsonValue.Create(1)) : Task.FromException<JsonNode?>(new ArgumentException(secret));
            await AssertSanitized(previewPath, preview);
            Assert.Equal(2, invoker.Calls);
            invoker.Calls = 0;
            catalog.Output = new([Payload("{\"id\":1}"), Payload("{\"id\":2}")]);
            var stage = new ParsedDataUpstreamStep("parsed-data-map-augment", new() { ["mappingJson"] = TransformMap });
            await AssertSanitized(inspectPath, sample with { Upstream = new("source", "source", [stage, stage]) });
            Assert.Equal(2, invoker.Calls);
            Assert.Equal(3, catalog.Releases);
            using var invalid = await http.PostAsJsonAsync(previewPath, preview with { ExpectedJson = "{" }, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            Assert.Contains("Expected output must be valid JSON", await invalid.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            Assert.Equal(2, invoker.Calls);
            using var missing = await http.PostAsJsonAsync(previewPath, new ParsedDataPreviewRequest(Map, "{}"), TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
            Assert.Contains("missing", await missing.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            invoker.OnInvoke = () => Task.FromException<JsonNode?>(new OperationCanceledException(secret));
            await AssertSanitized(previewPath, preview);
            Assert.Contains(logs.Messages, message => message.Contains("parser", StringComparison.Ordinal) && message.Contains("ArgumentException", StringComparison.Ordinal));
            Assert.Contains(logs.Messages, message => message.Contains("transform", StringComparison.Ordinal) && message.Contains("ArgumentException", StringComparison.Ordinal));
            Assert.All(logs.Messages, message => Assert.DoesNotContain(secret, message));
            Assert.All(logs.Exceptions, Assert.Null);
        }
        finally { await app.StopAsync(TestContext.Current.CancellationToken); }
    }

    [Fact]
    public async Task CancelledPluginFailureDoesNotLeakOrOverrideCancellation()
    {
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = new TaskCompletionSource<IntegrationBatch>(TaskCreationOptions.RunContinuationsAsynchronously);
        var catalog = new TestCatalog { OnParse = () => { entered.SetResult(); return result.Task; } };
        using var services = new ServiceCollection().AddSingleton<IModuleCatalog>(catalog).BuildServiceProvider();
        var operation = Invoke("InspectAsync", new ParsedDataSampleRequest("{}", ParserModule: "test", AllowTrustedPlugins: true), services, cancelled.Token);
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        cancelled.Cancel();
        result.SetException(new ArgumentException("plugin-secret"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
        Assert.Equal(1, catalog.Releases);
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentBag<string> Messages { get; } = [];
        public ConcurrentBag<Exception?> Exceptions { get; } = [];
        public ILogger CreateLogger(string categoryName) => new CapturingLogger(this);
        public void Dispose() { }
        private sealed class CapturingLogger(CapturingLoggerProvider owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                owner.Messages.Add(formatter(state, exception));
                owner.Exceptions.Add(exception);
            }
        }
    }

    private static IntegrationPayload Payload(string text, string name = "sample", string type = "application/json") => new(name, BinaryData.FromString(text), type, new Dictionary<string, string>());

    private sealed class TestInvoker : IModuleInvoker
    {
        public int Calls;
        public Func<Task<JsonNode?>>? OnInvoke;
        public Task<JsonNode?> InvokeTransformAsync(string moduleId, FlowExecutionContext context, IReadOnlyList<JsonNode?> inputs, IReadOnlyDictionary<string, string> settings, CancellationToken cancellationToken)
        {
            Calls++;
            return OnInvoke?.Invoke() ?? Task.FromResult<JsonNode?>(JsonValue.Create(1));
        }
    }

    private sealed class TestCatalog : IModuleCatalog, IParseModule
    {
        public int Leases, Releases;
        public Action? OnLease, OnRelease;
        public Func<Task<IntegrationBatch>>? OnParse;
        public IntegrationBatch Output = new([Payload("{}")]);
        public ModuleDescriptor Descriptor { get; } = new("test", "Test", ModuleKind.Parse, "Test");
        public Task<IntegrationBatch> ParseAsync(FlowExecutionContext context, IntegrationBatch batch, ModuleStepDefinition step, CancellationToken cancellationToken)
            => OnParse?.Invoke() ?? Task.FromResult(Output);
        public ValueTask<ModuleLease<IParseModule>> LeaseParseAsync(string moduleId, CancellationToken cancellationToken)
        {
            Leases++;
            OnLease?.Invoke();
            return ValueTask.FromResult(new ModuleLease<IParseModule>(this, new("test", RuntimePackageSourceKind.BuiltIn, "", Descriptor), () => { Releases++; OnRelease?.Invoke(); return ValueTask.CompletedTask; }));
        }
        public IReadOnlyList<ModuleCatalogEntry> GetAll() => throw new NotSupportedException();
        public IReadOnlyList<ModulePackageInfo> GetPackages() => throw new NotSupportedException();
        public IDisposable PinFlowModules(PipelineDefinition flow) => throw new NotSupportedException();
        public ValueTask<ModuleLease<IFetchModule>> LeaseFetchAsync(string id, CancellationToken ct) => throw new NotSupportedException();
        public ValueTask<ModuleLease<IOrchestrationAugmentModule>> LeaseOrchestrationAugmentAsync(string id, CancellationToken ct) => throw new NotSupportedException();
        public ValueTask<ModuleLease<IRenderModule>> LeaseRenderAsync(string id, CancellationToken ct) => throw new NotSupportedException();
        public ValueTask<ModuleLease<IDeliverModule>> LeaseDeliverAsync(string id, CancellationToken ct) => throw new NotSupportedException();
        public ValueTask<ModuleLease<ITransformModule>> LeaseTransformAsync(string id, CancellationToken ct) => throw new NotSupportedException();
        public Task SynchronizeAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<ModulePackageInfo> UpsertManagedPackageAsync(ManagedModulePackageDefinition package, CancellationToken ct) => throw new NotSupportedException();
        public Task<ModulePackageInfo> ReloadPackageAsync(string id, CancellationToken ct) => throw new NotSupportedException();
        public Task RemoveManagedPackageAsync(string id, CancellationToken ct) => throw new NotSupportedException();
    }
}
