using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Mulse.CompatibilityPack;
using Mulse.Modules;
using Mulse.Modules.Abstractions;
using Mulse.Modules.BuiltIn.Augment;
using Mulse.Modules.BuiltIn.Render;
using Mulse.Modules.Execution;
using Mulse.Modules.Mapping;
using Mulse.Modules.Workflow;
using Service.Mapping;

namespace Service.Tests;

public sealed class MappingRuntimeBackendParityTests
{
    private static readonly JsonSerializerOptions WebOptions = new(JsonSerializerDefaults.Web);
    private static readonly FlowExecutionContext Context = new("mapping-parity", "synthetic", DateTimeOffset.UnixEpoch);

    [Fact]
    public async Task HostCatalog_RegistersSharedRendererButNotRetiredXmlRenderer()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddMulsePlatform(new ConfigurationBuilder().Build(), AppContext.BaseDirectory);
        services.AddSingleton<IHostEnvironment>(new FakeHostEnvironment());
        services.AddSingleton<IRuntimeConfigurationStore>(new FakeRuntimeConfigurationStore(new RuntimeMulseState()));
        await using var provider = services.BuildServiceProvider();
        var catalog = provider.GetRequiredService<IModuleCatalog>();
        var modules = catalog.GetAll();
        Assert.DoesNotContain(modules, entry => entry.Descriptor.Id == "xml-mapping-render");
        Assert.Null(typeof(XmlMappingEngine).Assembly.GetType("Mulse.CompatibilityPack.XmlMappingRenderModule"));
        Assert.NotEqual(typeof(XmlMappingEngine).Assembly, typeof(XmlMappingRenderModule).Assembly);
        Assert.Contains(modules, entry => entry.Descriptor.Id == StructuredXmlMapRenderModule.ModuleId);
        Assert.Contains(modules, entry => entry.Descriptor.Id == "xslt-render");
        Assert.Contains(modules, entry => entry.Descriptor.Id == "flat-file-render");

        var settings = new Dictionary<string, string>
        {
            ["mappingJson"] = ParsedDataMappingTests.MapJson(new ParsedDataFieldMap { SourcePath = "xml:/Input/Value/text()", TargetPath = "/value" }),
            ["shapeJson"] = "{\"root\":{\"name\":\"Result\",\"children\":[{\"name\":\"Value\",\"text\":{\"path\":\"/value\"}}]}}"
        };
        await using var lease = await catalog.LeaseRenderAsync(StructuredXmlMapRenderModule.ModuleId, TestContext.Current.CancellationToken);
        var result = await lease.Module.RenderAsync(Context, new IntegrationBatch([Payload("input.xml", "<Input><Value>42</Value></Input>", "application/xml")]),
            new ModuleStepDefinition { Module = StructuredXmlMapRenderModule.ModuleId, Settings = settings }, TestContext.Current.CancellationToken);
        Assert.True(System.Xml.Linq.XNode.DeepEquals(System.Xml.Linq.XElement.Parse("<Result><Value>42</Value></Result>"), System.Xml.Linq.XElement.Parse(Assert.Single(result.Payloads).GetText())));
    }

    [Fact]
    public async Task ParsedDataPreview_EqualsAugmentRuntimeOutputAndRetainsPayloadEnvelope()
    {
        const string input = "[{\"id\":\"001\",\"amount\":12.5},{\"id\":\"002\",\"amount\":3}]";
        var mapping = ParsedDataMappingTests.MapJson(
            new ParsedDataFieldMap { SourcePath = "/id", TargetPath = "/identifier" },
            new ParsedDataFieldMap { SourcePath = "/amount", TargetPath = "/amount" });
        var payload = Payload("orders.json", input, "application/json", ("sourceId", "orders"), ("correlationId", "corr-17"));

        // The parsed-data preview endpoint delegates to this mapping API and returns JSON only; runtime wraps it in a payload,
        // preserving caller metadata and adding its mappedBy marker.
        var previewOutput = await ParsedDataMapping.MapAsync(mapping, payload.GetText(), "Json",
            cancellationToken: TestContext.Current.CancellationToken);
        var runtime = await new ParsedDataMapAugmentModule().AugmentAsync(Context, new IntegrationBatch([payload]),
            new ModuleStepDefinition { Settings = new() { ["mappingJson"] = mapping, ["sourceId"] = "orders" } },
            TestContext.Current.CancellationToken);
        var actual = Assert.Single(runtime.Payloads);

        Assert.Equal(previewOutput, actual.GetText());
        Assert.Equal("orders.json", actual.Name);
        Assert.Equal("application/json", actual.ContentType);
        AssertMetadataContains(payload.Metadata, actual.Metadata);
        Assert.Equal("parsed-data-map-augment", actual.Metadata["mappedBy"]);
        Assert.Equal("[{\"identifier\":\"001\",\"amount\":12.5},{\"identifier\":\"002\",\"amount\":3}]", actual.GetText());
    }

    [Fact]
    public async Task XmlMapWorkspacePreview_EqualsRuntimeRendererOutput()
    {
        const string input = "<Input><Value>42</Value></Input>";
        const string mapping = "{\"version\":1,\"targetRoot\":\"Result\",\"fields\":[{\"sourcePath\":\"/Input/Value\",\"targetPath\":\"Value\"}]}";
        var settings = new Dictionary<string, string> { ["mappingJson"] = mapping };
        var preview = XmlMapWorkspacePreview.Evaluate(
            new("xml-mapping-render", settings, input), TestContext.Current.CancellationToken);
        var source = Payload("input.xml", input, "application/xml", ("requestId", "req-xml"));
        var runtime = await new XmlMappingRenderModule().RenderAsync(Context, new IntegrationBatch([source]),
            new ModuleStepDefinition { Module = "xml-mapping-render", Settings = settings }, TestContext.Current.CancellationToken);

        AssertRuntimePayloadMatchesWorkspacePreview(Assert.Single(runtime.Payloads), preview.OutputXml, source, "xml-mapping-render");
        Assert.True(System.Xml.Linq.XNode.DeepEquals(System.Xml.Linq.XElement.Parse("<Result><Value>42</Value></Result>"), System.Xml.Linq.XElement.Parse(preview.OutputXml)));
    }

    [Theory]
    [InlineData("standalone")]
    [InlineData("pipeline")]
    [InlineData("dispatch")]
    public async Task XmlContextValues_UseRuntimeContextAndSyntheticWorkspaceContext(string owner)
    {
        var map = XmlMappingTests.Json(new XmlMappingDefinition
        {
            Version = 2, TargetRoot = "Result",
            Fields =
            [
                new() { TargetPath = "Flow", Expression = new() { Kind = XmlValueExpressionKind.Function, Function = XmlMappingFunction.FlowId } },
                new() { TargetPath = "Execution", Expression = new() { Kind = XmlValueExpressionKind.Function, Function = XmlMappingFunction.ExecutionId } },
                new() { TargetPath = "Start", Expression = new() { Kind = XmlValueExpressionKind.Function, Function = XmlMappingFunction.ExecutionStartUtc } }
            ]
        });
        var mapSettings = new Dictionary<string, string> { ["mappingJson"] = map };
        var module = owner switch { "pipeline" => "render-pipeline", "dispatch" => "render-dispatch", _ => "xml-mapping-render" };
        var settings = owner switch
        {
            "pipeline" => new Dictionary<string, string> { ["stagesJson"] = JsonSerializer.Serialize(new[] { new RenderPipelineStage("xml-mapping-render", mapSettings) }, WebOptions) },
            "dispatch" => new Dictionary<string, string> { ["metadataKey"] = "route", ["casesJson"] = JsonSerializer.Serialize(new[] { new RenderDispatchCase { Value = "map", Module = "xml-mapping-render", Settings = mapSettings } }, WebOptions) },
            _ => mapSettings
        };
        var preview = XmlMapWorkspacePreview.Evaluate(new(module, settings, "<Input/>", SelectionValue: owner == "dispatch" ? "map" : null), TestContext.Current.CancellationToken);
        var synthetic = System.Xml.Linq.XElement.Parse(preview.OutputXml);
        Assert.Equal("mapping-preview", synthetic.Element("Flow")!.Value);
        Assert.True(Guid.TryParseExact(synthetic.Element("Execution")!.Value, "N", out _));
        Assert.True(DateTimeOffset.TryParse(synthetic.Element("Start")!.Value, out var previewStart));
        Assert.Equal(TimeSpan.Zero, previewStart.Offset);

        using var services = RenderServices();
        var invoker = services.GetRequiredService<IRenderModuleInvoker>();
        var source = Payload("input.xml", "<Input/>", "application/xml", ("route", "map"));
        var batch = new IntegrationBatch([source]);
        var step = new ModuleStepDefinition { Module = module, Settings = settings };
        var result = owner switch
        {
            "pipeline" => await new RenderPipelineModule(invoker).RenderAsync(Context, batch, step, TestContext.Current.CancellationToken),
            "dispatch" => await new RenderDispatchModule(invoker).RenderAsync(Context, batch, step, TestContext.Current.CancellationToken),
            _ => await invoker.RenderAsync(module, Context, batch, settings, TestContext.Current.CancellationToken)
        };
        var output = System.Xml.Linq.XElement.Parse(Assert.Single(result.Payloads).GetText());
        Assert.Equal("mapping-parity", output.Element("Flow")!.Value);
        Assert.Equal("synthetic", output.Element("Execution")!.Value);
        Assert.Equal("1970-01-01T00:00:00.0000000+00:00", output.Element("Start")!.Value);
    }

    [Fact]
    public async Task XmlRuntimePreview_UsesSyntheticExecutionContext()
    {
        var map = ParsedDataMappingTests.MapJson(
            new ParsedDataFieldMap { Kind = "Formula", TargetPath = "/flow", Formula = new() { Kind = "Function", Function = "FlowId" } },
            new ParsedDataFieldMap { Kind = "Formula", TargetPath = "/execution", Formula = new() { Kind = "Function", Function = "ExecutionId" } });
        const string shape = "{\"root\":{\"name\":\"Result\",\"children\":[{\"name\":\"Flow\",\"text\":{\"path\":\"/flow\"}},{\"name\":\"Execution\",\"text\":{\"path\":\"/execution\"}}]}}";
        var stages = new[] { new RenderPipelineStage(StructuredXmlMapRenderModule.ModuleId, new Dictionary<string, string> { ["mappingJson"] = map, ["shapeJson"] = shape }) };
        var request = new MappingRuntimePreviewRequest(1, "render-pipeline", "Synthetic",
            new Dictionary<string, string> { ["stagesJson"] = JsonSerializer.Serialize(stages, WebOptions) }, [PreviewPayload("input.xml", "<Input/>", "application/xml")], AllowTrustedPlugins: true);
        using var services = RenderServices();
        var preview = await MappingRuntimePreview.EvaluateAsync(request, services, TestContext.Current.CancellationToken);
        var output = System.Xml.Linq.XElement.Parse(Assert.Single(preview.Outputs).Content);
        Assert.Equal("mapping-preview", output.Element("Flow")!.Value);
        Assert.True(Guid.TryParseExact(output.Element("Execution")!.Value, "N", out _));
    }

    [Fact]
    public void XmlPipelineWorkspacePreview_SharesSyntheticExecutionContextAcrossStages()
    {
        var first = XmlMappingTests.Json(new XmlMappingDefinition
        {
            Version = 2, TargetRoot = "First",
            Fields = [new() { TargetPath = "Execution", Expression = new() { Kind = XmlValueExpressionKind.Function, Function = XmlMappingFunction.ExecutionId } }]
        });
        var second = XmlMappingTests.Json(new XmlMappingDefinition
        {
            Version = 2, TargetRoot = "Second",
            Fields =
            [
                new() { TargetPath = "Previous", SourcePath = "/First/Execution" },
                new() { TargetPath = "Current", Expression = new() { Kind = XmlValueExpressionKind.Function, Function = XmlMappingFunction.ExecutionId } }
            ]
        });
        var stages = new[]
        {
            new RenderPipelineStage("xml-mapping-render", new Dictionary<string, string> { ["mappingJson"] = first }),
            new RenderPipelineStage("xml-mapping-render", new Dictionary<string, string> { ["mappingJson"] = second })
        };
        var settings = new Dictionary<string, string> { ["stagesJson"] = JsonSerializer.Serialize(stages, WebOptions) };
        var preview = XmlMapWorkspacePreview.Evaluate(new("render-pipeline", settings, "<Input/>"), TestContext.Current.CancellationToken);
        var output = System.Xml.Linq.XElement.Parse(preview.OutputXml);
        Assert.True(Guid.TryParseExact(output.Element("Previous")!.Value, "N", out _));
        Assert.Equal(output.Element("Previous")!.Value, output.Element("Current")!.Value);
    }

    [Fact]
    public async Task XsltWorkspacePreview_EqualsRuntimeRendererOutput()
    {
        const string input = "<Input><Value>42</Value></Input>";
        const string stylesheet = """
            <xsl:stylesheet version="1.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform">
              <xsl:output method="xml" omit-xml-declaration="yes"/>
              <xsl:param name="prefix"/>
              <xsl:template match="/"><Result><Value><xsl:value-of select="concat($prefix, /Input/Value)"/></Value></Result></xsl:template>
            </xsl:stylesheet>
            """;
        var settings = new Dictionary<string, string>
        {
            ["xsltText"] = stylesheet,
            ["parametersJson"] = "{\"prefix\":\"id:\"}",
            ["outputExtension"] = ".xml"
        };
        var preview = XmlMapWorkspacePreview.Evaluate(
            new("xslt-render", settings, input), TestContext.Current.CancellationToken);
        var source = Payload("input.xml", input, "application/xml", ("requestId", "req-xslt"));
        var runtime = await new XsltRenderModule().RenderAsync(Context, new IntegrationBatch([source]),
            new ModuleStepDefinition { Module = "xslt-render", Settings = settings }, TestContext.Current.CancellationToken);

        AssertRuntimePayloadMatchesWorkspacePreview(Assert.Single(runtime.Payloads), preview.OutputXml, source, "xslt-render");
        Assert.Equal("<Result><Value>id:42</Value></Result>", preview.OutputXml);
    }

    [Fact]
    public async Task XmlPipelineWorkspacePreview_EqualsRuntimePipelineOutputAndStages()
    {
        const string input = "<Input><Value>42</Value></Input>";
        const string stylesheet = """
            <xsl:stylesheet version="1.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform">
              <xsl:output method="xml" omit-xml-declaration="yes"/>
              <xsl:template match="/"><Result><Value>id:<xsl:value-of select="/Input/Value"/></Value></Result></xsl:template>
            </xsl:stylesheet>
            """;
        const string mapping = "{\"version\":1,\"targetRoot\":\"Final\",\"fields\":[{\"sourcePath\":\"/Result/Value\",\"targetPath\":\"Text\"}]}";
        var stages = new[]
        {
            new RenderPipelineStage("xslt-render", new Dictionary<string, string> { ["xsltText"] = stylesheet }),
            new RenderPipelineStage("xml-mapping-render", new Dictionary<string, string> { ["mappingJson"] = mapping })
        };
        var settings = new Dictionary<string, string> { ["stagesJson"] = JsonSerializer.Serialize(stages, WebOptions) };
        var preview = XmlMapWorkspacePreview.Evaluate(
            new("render-pipeline", settings, input), TestContext.Current.CancellationToken);
        using var services = RenderServices();
        var source = Payload("input.xml", input, "application/xml", ("requestId", "req-pipeline"));
        var runtime = await new RenderPipelineModule(services.GetRequiredService<IRenderModuleInvoker>()).RenderAsync(
            Context, new IntegrationBatch([source]),
            new ModuleStepDefinition { Module = RenderPipelineDefinition.ModuleId, Settings = settings },
            TestContext.Current.CancellationToken);

        AssertRuntimePayloadMatchesWorkspacePreview(Assert.Single(runtime.Payloads), preview.OutputXml, source, "xml-mapping-render");
        var previewStages = preview.Stages;
        Assert.NotNull(previewStages);
        Assert.Equal(new[] { "xslt-render", "xml-mapping-render" }, previewStages.Select(stage => stage.Renderer));
        Assert.Equal(preview.OutputXml, previewStages[^1].OutputXml);
        Assert.True(System.Xml.Linq.XNode.DeepEquals(System.Xml.Linq.XElement.Parse("<Final><Text>id:42</Text></Final>"), System.Xml.Linq.XElement.Parse(preview.OutputXml)));
    }

    [Fact]
    public async Task RuntimePipelinePreview_EqualsSelectedPipelineBackendIncludingMetadata()
    {
        const string aggregateNamespace = "http://schemas.microsoft.com/BizTalk/2003/aggschema";
        var pathNamespace = aggregateNamespace.Replace("/", "~1", StringComparison.Ordinal);
        var mapping = ParsedDataMappingTests.MapJson(
            new ParsedDataFieldMap { SourcePath = $"xml:/{{{pathNamespace}}}Root/InputMessagePart_0/{{{pathNamespace}}}Billing/{{{pathNamespace}}}Id/text()", TargetPath = "/billingId" },
            new ParsedDataFieldMap { SourcePath = $"xml:/{{{pathNamespace}}}Root/InputMessagePart_1/{{{pathNamespace}}}Index/{{{pathNamespace}}}Count/text()", TargetPath = "/indexCount" });
        const string shape = "{\"root\":{\"name\":\"Result\",\"children\":[{\"name\":\"BillingId\",\"text\":{\"path\":\"/billingId\"}},{\"name\":\"IndexCount\",\"text\":{\"path\":\"/indexCount\"}}]}}";
        var stages = new[]
        {
            new RenderPipelineStage("xml-parts-render", new Dictionary<string, string>
            {
                ["rootName"] = "Root", ["rootNamespace"] = aggregateNamespace,
                ["partNames"] = "InputMessagePart_0,InputMessagePart_1", ["outputName"] = "aggregate.xml"
            }),
            new RenderPipelineStage(StructuredXmlMapRenderModule.ModuleId, new Dictionary<string, string> { ["mappingJson"] = mapping, ["shapeJson"] = shape })
        };
        var settings = new Dictionary<string, string> { ["stagesJson"] = JsonSerializer.Serialize(stages, WebOptions) };
        var inputs = new[]
        {
            PreviewPayload("billing.xml", "<Billing xmlns='http://schemas.microsoft.com/BizTalk/2003/aggschema'><Id>42</Id></Billing>", "application/xml", ("source", "billing")),
            PreviewPayload("index.xml", "<Index xmlns='http://schemas.microsoft.com/BizTalk/2003/aggschema'><Count>2</Count></Index>", "application/xml", ("source", "index"))
        };
        var request = new MappingRuntimePreviewRequest(1, RenderPipelineDefinition.ModuleId, "Synthetic", settings, inputs);
        using var services = RenderServices();
        var preview = await MappingRuntimePreview.EvaluateAsync(request, services, TestContext.Current.CancellationToken);
        var runtime = await new RenderPipelineModule(services.GetRequiredService<IRenderModuleInvoker>()).RenderAsync(
            Context, ToBatch(inputs), new ModuleStepDefinition { Module = RenderPipelineDefinition.ModuleId, Settings = settings },
            TestContext.Current.CancellationToken);

        AssertBatchParity(runtime, preview.Outputs);
        var calls = preview.Diagnostics.Calls;
        Assert.NotNull(calls);
        Assert.Equal(new[] { "xml-parts-render", StructuredXmlMapRenderModule.ModuleId }, calls.Select(call => call.Module));
        Assert.Equal(new[] { 2, 1 }, calls.Select(call => call.InputCount));
        Assert.True(System.Xml.Linq.XNode.DeepEquals(System.Xml.Linq.XElement.Parse("<Result><BillingId>42</BillingId><IndexCount>2</IndexCount></Result>"), System.Xml.Linq.XElement.Parse(Assert.Single(preview.Outputs).Content)));
    }

    [Fact]
    public async Task RuntimeDispatchPreview_EqualsSelectedDispatchBackendIncludingMetadataAndGrouping()
    {
        var map = ParsedDataMappingTests.MapJson(new ParsedDataFieldMap { SourcePath = "xml:/Input/Value/text()", TargetPath = "/value" });
        const string shape = "{\"root\":{\"name\":\"Result\",\"children\":[{\"name\":\"Value\",\"text\":{\"path\":\"/value\"}}]}}";
        const string stylesheet = """
            <xsl:stylesheet version="1.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform">
              <xsl:output method="xml" omit-xml-declaration="yes"/>
              <xsl:template match="/"><Xslt><Value><xsl:value-of select="/Input/Value"/></Value></Xslt></xsl:template>
            </xsl:stylesheet>
            """;
        var cases = new[]
        {
            new RenderDispatchCase { Value = "map", Module = StructuredXmlMapRenderModule.ModuleId, Settings = new() { ["mappingJson"] = map, ["shapeJson"] = shape } },
            new RenderDispatchCase { Value = "xslt", Module = "xslt-render", Settings = new() { ["xsltText"] = stylesheet, ["outputExtension"] = ".xml" } }
        };
        var settings = new Dictionary<string, string>
        {
            ["metadataKey"] = "route", ["batchMode"] = "PerSelection", ["casesJson"] = JsonSerializer.Serialize(cases, WebOptions)
        };
        var inputs = new[]
        {
            PreviewPayload("one.xml", "<Input><Value>1</Value></Input>", "application/xml", ("route", "map"), ("requestId", "r1")),
            PreviewPayload("two.xml", "<Input><Value>2</Value></Input>", "application/xml", ("route", "xslt"), ("requestId", "r2")),
            PreviewPayload("three.xml", "<Input><Value>3</Value></Input>", "application/xml", ("route", "map"), ("requestId", "r3"))
        };
        var request = new MappingRuntimePreviewRequest(1, RenderDispatchDefinition.ModuleId, "Synthetic", settings, inputs);
        using var services = RenderServices();
        var preview = await MappingRuntimePreview.EvaluateAsync(request, services, TestContext.Current.CancellationToken);
        var runtime = await new RenderDispatchModule(services.GetRequiredService<IRenderModuleInvoker>()).RenderAsync(
            Context, ToBatch(inputs), new ModuleStepDefinition { Module = RenderDispatchDefinition.ModuleId, Settings = settings },
            TestContext.Current.CancellationToken);

        AssertBatchParity(runtime, preview.Outputs);
        Assert.Equal("PerSelection", preview.Diagnostics.DispatchBatchMode);
        Assert.Equal(new[] { "map", "xslt" }, preview.Diagnostics.Calls!.SelectMany(call => call.SelectionValues));
        Assert.Equal(new[] { "one.xml", "three.xml", "two.xml" }, preview.Outputs.Select(output => output.Name));
        var expectedXml = new[]
        {
            "<Result><Value>1</Value></Result>", "<Result><Value>3</Value></Result>", "<Xslt><Value>2</Value></Xslt>"
        };
        for (var index = 0; index < expectedXml.Length; index++)
            Assert.True(System.Xml.Linq.XNode.DeepEquals(System.Xml.Linq.XElement.Parse(expectedXml[index]), System.Xml.Linq.XElement.Parse(preview.Outputs[index].Content)));
    }

    [Fact]
    public async Task RuntimeJoinPreview_EqualsSelectedJoinBackendIncludingEveryOutputAndDiagnostic()
    {
        var settings = new Dictionary<string, string>
        {
            ["leftSourceId"] = "left", ["rightSourceId"] = "right", ["joinKind"] = "Full",
            ["resultCardinality"] = "FanOut", ["nestedTargetPath"] = "items",
            ["joinKeysJson"] = "[{\"leftPath\":\"id\",\"rightPath\":\"id\"}]",
            ["mappingJson"] = "[{\"sourceKind\":\"Left\",\"sourcePath\":\"label\",\"targetField\":\"left\"},{\"sourceKind\":\"Right\",\"sourcePath\":\"label\",\"targetField\":\"right\"}]"
        };
        var inputs = new[]
        {
            PreviewPayload("left.json", "[{\"id\":1,\"label\":\"L1\"},{\"id\":1,\"label\":\"L2\"},{\"id\":2,\"label\":\"L3\"}]", "application/json", ("sourceId", "left"), ("correlationId", "join-1")),
            PreviewPayload("right.json", "[{\"id\":1,\"label\":\"R1\"},{\"id\":1,\"label\":\"R2\"},{\"id\":3,\"label\":\"R3\"}]", "application/json", ("sourceId", "right"), ("correlationId", "join-2"))
        };
        var request = new MappingRuntimePreviewRequest(1, MultiSourceJoinMapAugmentModule.ModuleId, "Synthetic", settings, inputs);
        using var services = new ServiceCollection().AddSingleton<IModuleInvoker, NoTransforms>().BuildServiceProvider();
        var preview = await MappingRuntimePreview.EvaluateAsync(request, services, TestContext.Current.CancellationToken);
        var runtimeResult = await new MultiSourceJoinMapAugmentModule(services.GetRequiredService<IModuleInvoker>())
            .AugmentWithDiagnosticsAsync(Context, ToBatch(inputs),
                new ModuleStepDefinition { Module = MultiSourceJoinMapAugmentModule.ModuleId, Settings = settings },
                TestContext.Current.CancellationToken);

        AssertBatchParity(runtimeResult.Batch, preview.Outputs);
        Assert.Equal(3, preview.Diagnostics.LeftRowCount);
        Assert.Equal(3, preview.Diagnostics.RightRowCount);
        Assert.Equal(4, preview.Diagnostics.MatchedPairCount);
        Assert.Equal(1, preview.Diagnostics.UnmatchedLeftCount);
        Assert.Equal(1, preview.Diagnostics.UnmatchedRightCount);
        Assert.Equal("Full", preview.Diagnostics.JoinKind);
        Assert.Equal("FanOut", preview.Diagnostics.Cardinality);
        Assert.Equal(runtimeResult.Diagnostics.LeftRowCount, preview.Diagnostics.LeftRowCount);
        Assert.Equal(runtimeResult.Diagnostics.RightRowCount, preview.Diagnostics.RightRowCount);
        Assert.Equal(runtimeResult.Diagnostics.MatchedPairCount, preview.Diagnostics.MatchedPairCount);
        Assert.Equal(runtimeResult.Diagnostics.UnmatchedLeftCount, preview.Diagnostics.UnmatchedLeftCount);
        Assert.Equal(runtimeResult.Diagnostics.UnmatchedRightCount, preview.Diagnostics.UnmatchedRightCount);
        Assert.Equal(runtimeResult.Diagnostics.OutputCount, preview.Diagnostics.OutputCount);
    }

    private static ServiceProvider RenderServices()
    {
        var transforms = ParsedDataMappingTests.TransformInvoker();
        var catalog = new FakeExecutableModuleCatalog()
            .AddRender(new XmlMappingRenderModule())
            .AddRender(new StructuredXmlMapRenderModule(transforms))
            .AddRender(new XsltRenderModule())
            .AddRender(new XmlPartsRenderModule());
        return new ServiceCollection().AddSingleton<IModuleInvoker>(transforms).AddSingleton<IModuleCatalog>(catalog)
            .AddSingleton<IRenderModuleInvoker, Service.Modules.RenderModuleInvoker>().BuildServiceProvider();
    }

    private static MappingRuntimePreviewPayload PreviewPayload(string name, string content, string contentType,
        params (string Key, string Value)[] metadata)
        => new(name, content, contentType, metadata.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase));

    private static IntegrationPayload Payload(string name, string content, string contentType,
        params (string Key, string Value)[] metadata)
        => new(name, BinaryData.FromString(content), contentType,
            metadata.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase));

    private static IntegrationBatch ToBatch(IReadOnlyList<MappingRuntimePreviewPayload> payloads)
        => new(payloads.Select(payload => new IntegrationPayload(payload.Name, BinaryData.FromString(payload.Content),
            payload.ContentType, new Dictionary<string, string>(payload.Metadata ?? [], StringComparer.OrdinalIgnoreCase))).ToArray());

    private static void AssertBatchParity(IntegrationBatch runtime, IReadOnlyList<MappingRuntimePreviewOutput> preview)
    {
        Assert.Equal(runtime.Payloads.Count, preview.Count);
        for (var index = 0; index < runtime.Payloads.Count; index++)
        {
            var actual = runtime.Payloads[index];
            var expected = preview[index];
            Assert.Equal(actual.Name, expected.Name);
            Assert.Equal(actual.GetText(), expected.Content);
            Assert.Equal(actual.ContentType, expected.ContentType);
            AssertMetadataEqual(actual.Metadata, expected.Metadata);
        }
    }

    private static void AssertRuntimePayloadMatchesWorkspacePreview(IntegrationPayload actual, string previewOutput,
        IntegrationPayload source, string renderer)
    {
        Assert.Equal(previewOutput, actual.GetText());
        Assert.Equal(source.Name, actual.Name);
        Assert.Equal(source.ContentType, actual.ContentType);
        AssertMetadataContains(source.Metadata, actual.Metadata);
        Assert.Equal(renderer, actual.Metadata["renderedBy"]);
        Assert.Equal(renderer == "xslt-render" ? "Xslt" : "Xml", actual.Metadata["renderedFormat"]);
    }

    private static void AssertMetadataContains(IReadOnlyDictionary<string, string> expected, IReadOnlyDictionary<string, string> actual)
    {
        foreach (var pair in expected)
            Assert.Equal(pair.Value, actual[pair.Key]);
    }

    private static void AssertMetadataEqual(IReadOnlyDictionary<string, string> expected, IReadOnlyDictionary<string, string> actual)
        => Assert.Equal(expected.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase),
            actual.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase));

    private sealed class NoTransforms : IModuleInvoker
    {
        public Task<System.Text.Json.Nodes.JsonNode?> InvokeTransformAsync(string moduleId, FlowExecutionContext context,
            IReadOnlyList<System.Text.Json.Nodes.JsonNode?> inputs, IReadOnlyDictionary<string, string> settings, CancellationToken cancellationToken)
            => throw new InvalidOperationException("These join fixtures contain no transform mappings.");
    }
}
