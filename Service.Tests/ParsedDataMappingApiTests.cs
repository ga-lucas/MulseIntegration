using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Mulse.Excel;
using Mulse.Modules.Abstractions;
using Mulse.Modules.BuiltIn.Parse;
using Mulse.Modules.BuiltIn.Transform;
using Mulse.Modules.Mapping;
using Mulse.Ui.Models;
using Mulse.Ui.Services;
using Service.Endpoints;
using Service.Middleware;

namespace Service.Tests;

public sealed class ParsedDataMappingApiTests
{
    [Fact]
    public async Task StructuredXmlParserDiscoveryOffersNaturalPathsAndExplicitSingletonRecordRepeat()
    {
        var catalog = new SampleCatalog();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddProblemDetails();
        builder.Services.AddExceptionHandler<ApiExceptionHandler>();
        ApiTestValidation.Register(builder.Services);
        builder.Services.AddSingleton<IModuleCatalog>(catalog);
        builder.Services.AddSingleton<IModuleInvoker, ModuleInvoker>();
        builder.Services.AddSingleton<IFlowDesignService>(_ => throw new InvalidOperationException("Sample mapping must not create flows or run source fetching."));
        await using var app = builder.Build();
        app.UseExceptionHandler(); app.MapDesignerEndpoints();
        await app.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var http = new HttpClient { BaseAddress = new Uri(address) };
            var client = new MulseApiClient(http);
            using var inspectResponse = await http.PostAsJsonAsync("/api/flow-designer/parsed-mapping/inspect", new ParsedDataSampleRequestViewModel(
                "<Input xmlns='urn:input' id='42'><Group><Item><Value>Ada</Value></Item></Group></Input>",
                RecordPath: "xml:/{urn:input}Input/{urn:input}Group/{urn:input}Item",
                ParserModule: "structured-xml-parse", AllowTrustedPlugins: true), cancellationToken: TestContext.Current.CancellationToken);
            var inspectBody = await inspectResponse.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            Assert.True(inspectResponse.IsSuccessStatusCode, $"Inspection returned {(int)inspectResponse.StatusCode}: {inspectBody}");
            var inspection = JsonSerializer.Deserialize<ParsedDataInspectionViewModel>(inspectBody, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            Assert.Equal(1, inspection.RecordCount);
            Assert.Contains("xml:/", inspection.Fields);
            Assert.Contains("xml:/{urn:input}Value/text()", inspection.Fields);
            Assert.Contains("xml:/Input/@id", StructuredXml.DiscoverPaths(StructuredXml.Parse("<Input id='42'/>", TestContext.Current.CancellationToken)));
            Assert.DoesNotContain("/children", inspection.Fields);

            var mapping = JsonSerializer.Serialize(new ParsedDataMap
            {
                RecordPath = "xml:/{urn:input}Input/{urn:input}Group/{urn:input}Item",
                Fields = [new ParsedDataFieldMap
                {
                    Kind = "Transform", TargetPath = "/label", TransformModule = "concat-transform",
                    TransformSettings = new() { ["separator"] = "" },
                    TransformInputs = [new() { SourcePath = "xml:/{urn:input}Value/text()" }, new() { Kind = "Constant", ConstantJson = "\" mapped\"" }]
                }]
            }, ParsedDataMapping.JsonOptions);
            var preview = await client.PreviewParsedDataMappingAsync(new(mapping, inspection.ParsedData, "Json", AllowTrustedPlugins: true), TestContext.Current.CancellationToken);
            Assert.Equal("[{\"label\":\"Ada mapped\"}]", preview.OutputJson);
            Assert.Equal(1, catalog.ParserCalls);
        }
        finally { await app.StopAsync(TestContext.Current.CancellationToken); }
    }

    [Fact]
    public async Task DiscoveryAndPreview_ParseSuppliedSamplesOnlyAndShareRuntimeSemantics()
    {
        var catalog = new SampleCatalog();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddProblemDetails();
        builder.Services.AddExceptionHandler<ApiExceptionHandler>();
        ApiTestValidation.Register(builder.Services);
        builder.Services.AddSingleton<IModuleCatalog>(catalog);
        builder.Services.AddSingleton<IModuleInvoker, ModuleInvoker>();
        builder.Services.AddSingleton<IFlowDesignService>(_ => throw new InvalidOperationException("Sample mapping must not create flows or run source fetching."));
        await using var app = builder.Build();
        app.UseExceptionHandler(); app.MapDesignerEndpoints();
        await app.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var http = new HttpClient { BaseAddress = new Uri(address) };
            var client = new MulseApiClient(http);
            var data = await client.InspectParsedDataAsync(new("[{\"id\":\"001\"},{\"id\":\"002\",\"extra\":true}]"), TestContext.Current.CancellationToken);
            Assert.Contains("/extra", data.Fields);
            Assert.Equal(0, catalog.ParserCalls);
            var json = ParsedDataMappingTests.MapJson(new ParsedDataFieldMap { SourcePath = "/id", TargetPath = "/identifier" });
            var preview = await client.PreviewParsedDataMappingAsync(new(json, data.ParsedData), TestContext.Current.CancellationToken);
            Assert.Equal(ParsedDataMapping.Map(json, data.ParsedData, cancellationToken: TestContext.Current.CancellationToken), preview.OutputJson);
            Assert.Null(preview.MatchesExpected);
            var matchingFixture = await client.PreviewParsedDataMappingAsync(new(json, data.ParsedData, "Json", "[{\"identifier\":\"001\"},{\"identifier\":\"002\"}]"), TestContext.Current.CancellationToken);
            Assert.True(matchingFixture.MatchesExpected);
            var mismatchingFixture = await client.PreviewParsedDataMappingAsync(new(json, data.ParsedData, "Json", "[{\"identifier\":\"wrong\"}]"), TestContext.Current.CancellationToken);
            Assert.False(mismatchingFixture.MatchesExpected);
            Assert.Equal(0, catalog.ParserCalls);
            using var deniedParser = await http.PostAsJsonAsync("/api/flow-designer/parsed-mapping/inspect", new { Text = "[{\"id\":1}]", ParserModule = "json-parse" }, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, deniedParser.StatusCode);
            Assert.Contains("AllowTrustedPlugins=true", await deniedParser.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            Assert.Equal(0, catalog.ParserCalls);
            Assert.Equal(0, catalog.Releases);
            var parsed = await client.InspectParsedDataAsync(new("[{\"id\":1}]", ParserModule: "json-parse", AllowTrustedPlugins: true), TestContext.Current.CancellationToken);
            Assert.Equal(1, parsed.RecordCount);
            Assert.Equal(1, catalog.Releases);
            var workbook = await new ExcelRenderModule().RenderAsync(ParsedDataMappingTests.Context, new([ParsedDataMappingTests.Payload("[{\"OrderId\":\"001\",\"Amount\":12.5}]")]), new ModuleStepDefinition { Settings = new() { ["sheetName"] = "Orders" } }, TestContext.Current.CancellationToken);
            var sheet = await client.InspectParsedDataAsync(new("", ParserModule: "excel-parse", ParserSettings: new() { ["sheetName"] = "Orders" },
                BinaryContent: Convert.ToBase64String(workbook.Payloads[0].Content.ToArray()), FileName: "orders.xlsx", AllowTrustedPlugins: true), TestContext.Current.CancellationToken);
            Assert.Contains("/OrderId", sheet.Fields);
            Assert.Contains("001", sheet.ParsedData);
            Assert.Equal(2, catalog.Releases);
            Assert.Equal("Orders", catalog.LastSettings!["sheetName"]);
            var multi = await client.InspectParsedDataAsync(new("supplied sample", ParserModule: "multiple", AllowTrustedPlugins: true), TestContext.Current.CancellationToken);
            Assert.Equal(2, multi.Samples!.Count);
            Assert.Contains("/later", multi.Fields);
            Assert.Equal(2, multi.RecordCount);
            Assert.Equal("[{\"identifier\":2}]", (await client.PreviewParsedDataMappingAsync(new(json, multi.Samples[1]), TestContext.Current.CancellationToken)).OutputJson);
            using var invalid = await http.PostAsJsonAsync("/api/flow-designer/parsed-mapping/preview", new ParsedDataPreviewRequestViewModel(json, "{}"), cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            Assert.Contains("missing", await invalid.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            using var dtd = await http.PostAsJsonAsync("/api/flow-designer/parsed-mapping/inspect", new ParsedDataSampleRequestViewModel("<!DOCTYPE x SYSTEM 'file:///not-read'><x/>"), cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, dtd.StatusCode);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => client.InspectParsedDataAsync(new("", ParserModule: "excel-parse", BinaryContent: "not base64", AllowTrustedPlugins: true), TestContext.Current.CancellationToken));
            Assert.Contains("base64", error.Message);
            var transformMap = ParsedDataMappingTests.MapJson(new ParsedDataFieldMap
            {
                Kind = "Transform", TargetPath = "/value", TransformModule = "concat-transform", TransformSettings = new() { ["separator"] = "-" },
                TransformInputs = [new() { SourcePath = "/id" }, new() { Kind = "Constant", ConstantJson = "\"mapped\"" }]
            });
            var parserCalls = catalog.ParserCalls;
            var releases = catalog.Releases;
            using var deniedTransform = await http.PostAsJsonAsync("/api/flow-designer/parsed-mapping/preview", new { MappingJson = transformMap, ParsedData = data.ParsedData }, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, deniedTransform.StatusCode);
            Assert.Contains("AllowTrustedPlugins=true", await deniedTransform.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            Assert.Equal(0, catalog.TransformCalls);
            Assert.Equal(releases, catalog.Releases);
            var storedMap = ParsedDataMappingTests.MapJson(new ParsedDataFieldMap { Kind = "Transform", TargetPath = "/v", TransformModule = "stored-value-transform", TransformSettings = new() { ["reference"] = "sensitive", ["resolvedValue"] = "synthetic" } });
            using var deniedStored = await http.PostAsJsonAsync("/api/flow-designer/parsed-mapping/preview", new ParsedDataPreviewRequestViewModel(storedMap, "{}", AllowTrustedPlugins: true), cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, deniedStored.StatusCode);
            Assert.Contains("does not resolve stored application values", await deniedStored.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            Assert.Equal(0, catalog.TransformCalls);
            var transformed = await client.PreviewParsedDataMappingAsync(new(transformMap, data.ParsedData, AllowTrustedPlugins: true), TestContext.Current.CancellationToken);
            Assert.Equal("[{\"value\":\"001-mapped\"},{\"value\":\"002-mapped\"}]", transformed.OutputJson);
            Assert.Equal(2, catalog.TransformCalls);
            Assert.Equal(releases + 2, catalog.Releases);
            Assert.Equal(parserCalls, catalog.ParserCalls);
            using var invalidTransform = await http.PostAsJsonAsync("/api/flow-designer/parsed-mapping/preview", new ParsedDataPreviewRequestViewModel(transformMap, "{}", AllowTrustedPlugins: true), cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, invalidTransform.StatusCode);
            Assert.Equal(2, catalog.TransformCalls);
            var nested = ParsedDataMappingTests.MapJson(new ParsedDataFieldMap
            {
                Kind = "Array", SourcePath = "/items", TargetPath = "/rows", Fields = [new()
                {
                    SourcePath = "/name", TargetPath = "/label", Conditions = [new() { SourcePath = "/active", Operator = "Equals", ValueJson = "true" }],
                    Otherwise = "Constant", OtherwiseJson = "\"skipped\"",
                    TransformChain = [new()
                    {
                        Module = "concat-transform", Settings = new() { ["separator"] = "-" },
                        Inputs = [new() { Kind = "Previous" }, new() { SourceScope = "Root", SourcePath = "/id" }]
                    }, new() { Module = "concat-transform" }]
                }]
            });
            const string nestedInput = """{"id":"001","items":[{"name":"Ada","active":true},{"active":false}]}""";
            using var deniedNested = await http.PostAsJsonAsync("/api/flow-designer/parsed-mapping/preview", new ParsedDataPreviewRequestViewModel(nested, nestedInput), cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, deniedNested.StatusCode);
            Assert.Contains("AllowTrustedPlugins=true", await deniedNested.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            Assert.Equal(2, catalog.TransformCalls);
            using var deniedEmpty = await http.PostAsJsonAsync("/api/flow-designer/parsed-mapping/preview", new ParsedDataPreviewRequestViewModel(nested, "[]"), cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, deniedEmpty.StatusCode);
            Assert.Equal(2, catalog.TransformCalls);
            var nestedPreview = await client.PreviewParsedDataMappingAsync(new(nested, nestedInput, AllowTrustedPlugins: true), TestContext.Current.CancellationToken);
            Assert.Equal("""[{"rows":[{"label":"Ada-001"},{"label":"skipped"}]}]""", nestedPreview.OutputJson);
            Assert.Equal(4, catalog.TransformCalls);
            Assert.Equal(releases + 4, catalog.Releases);
            Assert.Equal(parserCalls, catalog.ParserCalls);
            using var invalidArray = await http.PostAsJsonAsync("/api/flow-designer/parsed-mapping/preview", new ParsedDataPreviewRequestViewModel(nested, "{\"items\":1}", AllowTrustedPlugins: true), cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, invalidArray.StatusCode);
            Assert.Contains("must be an array", await invalidArray.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

            var secondMap = ParsedDataMappingTests.MapJson(new ParsedDataFieldMap { SourcePath = "/identifier", TargetPath = "/result" });
            var upstream = new ParsedDataUpstreamRequestViewModel("orders", "ORDERS", [
                new("parsed-data-map-augment", new() { ["sourceId"] = "other", ["mappingJson"] = secondMap }),
                new("parsed-data-map-augment", new() { ["sourceId"] = "ORDERS", ["mappingJson"] = json }),
                new("parsed-data-map-augment", new() { ["mappingJson"] = secondMap })]);
            var request = new ParsedDataSampleRequestViewModel("[{\"id\":\"A\"}]", ParserModule: "json-parse", AllowTrustedPlugins: true, Upstream: upstream);
            var fromUpstream = await client.InspectParsedDataAsync(request, TestContext.Current.CancellationToken);
            Assert.Equal("[{\"result\":\"A\"}]", fromUpstream.ParsedData);
            Assert.Contains("/result", fromUpstream.Fields);
            using var tooMany = await http.PostAsJsonAsync("/api/flow-designer/parsed-mapping/inspect", request with { ParserModule = "many" }, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, tooMany.StatusCode);
            Assert.Contains("128 payloads", await tooMany.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            var expandingMap = ParsedDataMappingTests.MapJson(new ParsedDataFieldMap { SourcePath = "/id", TargetPath = "/first" }, new ParsedDataFieldMap { SourcePath = "/id", TargetPath = "/second" });
            var expanding = request with { Text = "{\"id\":\"" + new string('a', 600_000) + "\"}", Upstream = upstream with { Steps = [new("parsed-data-map-augment", new() { ["mappingJson"] = expandingMap })] } };
            using var tooLarge = await http.PostAsJsonAsync("/api/flow-designer/parsed-mapping/inspect", expanding, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, tooLarge.StatusCode);
            Assert.Contains("aggregate size limit", await tooLarge.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            var beforeRejected = catalog.ParserCalls;
            using var deniedStoredUpstream = await http.PostAsJsonAsync("/api/flow-designer/parsed-mapping/inspect", request with { Upstream = upstream with { Steps = [new("parsed-data-map-augment", new() { ["mappingJson"] = storedMap })] } }, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, deniedStoredUpstream.StatusCode);
            Assert.Contains("does not resolve stored application values", await deniedStoredUpstream.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            Assert.Equal(beforeRejected, catalog.ParserCalls);
            foreach (var rejected in new[]
            {
                request with { AllowTrustedPlugins = false },
                request with { Upstream = upstream with { TargetSourceId = "other" } },
                request with { Upstream = upstream with { Steps = [new("join-augment", [])] } },
                request with { Upstream = upstream with { Steps = [new("parsed-data-map-augment", new() { ["mappingJson"] = json, ["ConditionJson"] = "[]" })] } },
                request with { ParserSettings = new() { ["conditionJson"] = "[]" } },
                request with { Upstream = upstream with { TargetHasCondition = true } },
                request with { ParserSettings = new() { ["value"] = "{{secret:name}}" } },
                request with { ParserSettings = new() { ["value"] = "a", ["VALUE"] = "b" } },
                request with { Upstream = upstream with { Steps = Enumerable.Repeat(upstream.Steps[1], 17).ToArray() } }
            })
            {
                using var response = await http.PostAsJsonAsync("/api/flow-designer/parsed-mapping/inspect", rejected, cancellationToken: TestContext.Current.CancellationToken);
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            }
            Assert.Equal(beforeRejected, catalog.ParserCalls);
        }
        finally { await app.StopAsync(TestContext.Current.CancellationToken); }
    }

    private sealed class SampleCatalog : IModuleCatalog
    {
        public int ParserCalls, TransformCalls, Releases;
        public Dictionary<string, string>? LastSettings;
        public ValueTask<ModuleLease<IParseModule>> LeaseParseAsync(string moduleId, CancellationToken cancellationToken)
        {
            IParseModule module = moduleId switch { "json-parse" => new JsonParseModule(), "excel-parse" => new ExcelParseModule(), "structured-xml-parse" => new StructuredXmlParseModule(), "multiple" => new MultipleParser(), "many" => new ManyParser(), _ => throw new KeyNotFoundException(moduleId) };
            ParserCalls++;
            return ValueTask.FromResult(new ModuleLease<IParseModule>(new RecordingParser(module, this),
                new("sample", RuntimePackageSourceKind.BuiltIn, "", module.Descriptor), () => { Releases++; return ValueTask.CompletedTask; }));
        }
        private sealed class MultipleParser : IParseModule
        {
            public ModuleDescriptor Descriptor { get; } = new("multiple", "Multiple sample documents", ModuleKind.Parse, "Test parser");
            public Task<IntegrationBatch> ParseAsync(FlowExecutionContext context, IntegrationBatch batch, ModuleStepDefinition step, CancellationToken cancellationToken)
                => Task.FromResult(new IntegrationBatch([ParsedDataMappingTests.Payload("{\"id\":1}"), ParsedDataMappingTests.Payload("{\"id\":2,\"later\":true}")]));
        }
        private sealed class ManyParser : IParseModule
        {
            public ModuleDescriptor Descriptor { get; } = new("many", "Many sample documents", ModuleKind.Parse, "Test parser");
            public Task<IntegrationBatch> ParseAsync(FlowExecutionContext context, IntegrationBatch batch, ModuleStepDefinition step, CancellationToken cancellationToken)
                => Task.FromResult(new IntegrationBatch(Enumerable.Range(0, 129).Select(_ => ParsedDataMappingTests.Payload("{}")).ToArray()));
        }
        private sealed class RecordingParser(IParseModule inner, SampleCatalog owner) : IParseModule
        {
            public ModuleDescriptor Descriptor => inner.Descriptor;
            public Task<IntegrationBatch> ParseAsync(FlowExecutionContext context, IntegrationBatch batch, ModuleStepDefinition step, CancellationToken cancellationToken)
            { owner.LastSettings = step.Settings; return inner.ParseAsync(context, batch, step, cancellationToken); }
        }
        public IReadOnlyList<ModuleCatalogEntry> GetAll() => throw new NotSupportedException();
        public IReadOnlyList<ModulePackageInfo> GetPackages() => throw new NotSupportedException();
        public IDisposable PinFlowModules(PipelineDefinition flow) => throw new NotSupportedException();
        public ValueTask<ModuleLease<IFetchModule>> LeaseFetchAsync(string id, CancellationToken ct) => throw new NotSupportedException();
        public ValueTask<ModuleLease<IOrchestrationAugmentModule>> LeaseOrchestrationAugmentAsync(string id, CancellationToken ct) => throw new NotSupportedException();
        public ValueTask<ModuleLease<IRenderModule>> LeaseRenderAsync(string id, CancellationToken ct) => throw new NotSupportedException();
        public ValueTask<ModuleLease<IDeliverModule>> LeaseDeliverAsync(string id, CancellationToken ct) => throw new NotSupportedException();
        public ValueTask<ModuleLease<ITransformModule>> LeaseTransformAsync(string id, CancellationToken ct)
        {
            if (id != "concat-transform") throw new KeyNotFoundException(id);
            TransformCalls++;
            var module = new ConcatTransformModule();
            return ValueTask.FromResult(new ModuleLease<ITransformModule>(module,
                new("sample", RuntimePackageSourceKind.BuiltIn, "", module.Descriptor), () => { Releases++; return ValueTask.CompletedTask; }));
        }
        public Task SynchronizeAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<ModulePackageInfo> UpsertManagedPackageAsync(ManagedModulePackageDefinition package, CancellationToken ct) => throw new NotSupportedException();
        public Task<ModulePackageInfo> ReloadPackageAsync(string id, CancellationToken ct) => throw new NotSupportedException();
        public Task RemoveManagedPackageAsync(string id, CancellationToken ct) => throw new NotSupportedException();
    }
}
