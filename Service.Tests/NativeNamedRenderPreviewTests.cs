using System.Text.Json;
using System.Text.Json.Serialization;
using Mulse.CompatibilityPack;
using Mulse.Modules;
using Mulse.Modules.Abstractions;
using Mulse.Modules.BuiltIn.Augment;
using Mulse.Modules.BuiltIn.Render;
using Mulse.Modules.ControlFlow;
using Mulse.Modules.Mapping;
using Service.Mapping;

namespace Service.Tests;

public sealed class NativeNamedRenderPreviewTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    [Fact]
    public async Task NamedPipelinePreviewMatchesNativeDurableExecutorInputsOutputAndMetadata()
    {
        var flow = Flow();
        var request = new NativeNamedRenderPreviewRequest(flow, "map",
        [
            Payload("first", "first.xml", "<first><Id>42</Id></first>", new() { ["Case"] = "upper", ["case"] = "lower" }),
            Payload("second", "second.xml", "<second><Count>2</Count></second>", new() { ["origin"] = "synthetic" })
        ]);
        var renderers = new ProductionRenderers();

        var preview = await NativeNamedRenderPreview.EvaluateAsync(request, renderers, TestContext.Current.CancellationToken);

        var input = new IntegrationPayload("first.xml", BinaryData.FromString("<first><Id>42</Id></first>"), "application/xml",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["group"] = "A", ["messageId"] = "1", ["channel"] = "in", ["Case"] = "upper", ["case"] = "lower" });
        var actualContext = new FlowExecutionContext("native-preview-parity", Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow);
        var store = new InMemoryFlowOrchestrationStateStore();
        var actual = await new NativeControlFlowAugmentModule(new NoAugments(), renderers, store)
            .AugmentAsync(actualContext, new([input]), Step(flow), TestContext.Current.CancellationToken);

        Assert.Equal(new[] { "first", "second" }, preview.InputMessageNames);
        Assert.Equal("mapped", preview.OutputMessageName);
        var actualOutput = Assert.Single(actual.Payloads);
        Assert.Equal(actualOutput.Name, preview.Output.Name);
        Assert.Equal(actualOutput.ContentType, preview.Output.ContentType);
        Assert.Equal(actualOutput.GetText(), preview.Output.Content);
        Assert.Equal(actualOutput.Metadata, preview.Output.Metadata);
        var document = System.Xml.Linq.XDocument.Parse(preview.Output.Content);
        Assert.Equal("42", document.Root!.Element("Id")!.Value);
        Assert.Equal("2", document.Root.Element("Count")!.Value);
        Assert.Equal(new[] { "first.xml", "second.xml" }, renderers.LastNamedInput!.Payloads.Select(payload => payload.Name));
        Assert.Contains("not sandboxed", preview.ExecutionWarning, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("No preceding flow statements", preview.ExecutionWarning, StringComparison.Ordinal);
        Assert.Equal("upper", request.Inputs[0].Metadata["Case"]);
        Assert.Equal("lower", request.Inputs[0].Metadata["case"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StructuredNamedPreviewMatchesDurableExecution(bool pipeline)
    {
        var definition = JsonSerializer.Deserialize<NativeFlowDefinition>(Flow(), Json)!;
        var node = definition.AllNodes().Single(candidate => candidate.Id == "map");
        node.InputMessages = ["first"];
        var settings = StructuredSettings();
        node.Module = pipeline ? RenderPipelineDefinition.ModuleId : StructuredXmlMapRenderModule.ModuleId;
        node.Settings = pipeline
            ? new() { ["stagesJson"] = JsonSerializer.Serialize(new[] { new RenderPipelineStage(StructuredXmlMapRenderModule.ModuleId, settings) }, Json) }
            : settings;
        var flow = JsonSerializer.Serialize(definition, Json);
        var metadata = new Dictionary<string, string> { ["group"] = "A", ["messageId"] = "1", ["channel"] = "in", ["keep"] = "original" };
        var renderers = new ProductionRenderers();
        var preview = await NativeNamedRenderPreview.EvaluateAsync(new(flow, "map", [Payload("first", "first.xml", "<first><Id>42</Id></first>", metadata)]), renderers, TestContext.Current.CancellationToken);
        var input = new IntegrationPayload("first.xml", BinaryData.FromString("<first><Id>42</Id></first>"), "application/xml", metadata);
        var actual = await new NativeControlFlowAugmentModule(new NoAugments(), renderers, new InMemoryFlowOrchestrationStateStore())
            .AugmentAsync(new FlowExecutionContext("parity", Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow), new([input]), Step(flow), TestContext.Current.CancellationToken);
        var output = Assert.Single(actual.Payloads);
        Assert.Equal(output.Name, preview.Output.Name);
        Assert.Equal(output.ContentType, preview.Output.ContentType);
        Assert.Equal(output.GetText(), preview.Output.Content);
        Assert.Equal(output.Metadata, preview.Output.Metadata);
        Assert.Equal("42", System.Xml.Linq.XDocument.Parse(preview.Output.Content).Root!.Element("Id")!.Value);
        Assert.Equal("original", preview.Output.Metadata["keep"]);
        Assert.Equal(StructuredXmlMapRenderModule.ModuleId, preview.Output.Metadata["renderedBy"]);
    }

    [Theory]
    [InlineData(false, "<first>")]
    [InlineData(true, "<first>")]
    [InlineData(false, "<wrong/>")]
    [InlineData(true, "<wrong/>")]
    public async Task StructuredNamedPreviewPreservesRendererInputFailures(bool pipeline, string content)
    {
        var definition = JsonSerializer.Deserialize<NativeFlowDefinition>(Flow(), Json)!;
        var node = definition.AllNodes().Single(candidate => candidate.Id == "map");
        node.InputMessages = ["first"];
        var settings = StructuredSettings();
        settings["sourceRoot"] = "first";
        node.Module = pipeline ? RenderPipelineDefinition.ModuleId : StructuredXmlMapRenderModule.ModuleId;
        node.Settings = pipeline
            ? new() { ["stagesJson"] = JsonSerializer.Serialize(new[] { new RenderPipelineStage(StructuredXmlMapRenderModule.ModuleId, settings) }, Json) }
            : settings;
        var renderer = new ProductionRenderers();
        var token = TestContext.Current.CancellationToken;
        var expected = await Assert.ThrowsAsync<ArgumentException>(() => renderer.RenderAsync(node.Module,
            new FlowExecutionContext("parity", Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow),
            new IntegrationBatch([new("first.xml", BinaryData.FromString(content), "application/xml", new Dictionary<string, string>())]), node.Settings, token));
        var actual = await Assert.ThrowsAsync<ArgumentException>(() => NativeNamedRenderPreview.EvaluateAsync(
            new(JsonSerializer.Serialize(definition, Json), "map", [Payload("first", "first.xml", content, new())]), renderer, token));
        Assert.Equal(expected.Message, actual.Message);
    }

    [Theory]
    [InlineData(false, "transform")]
    [InlineData(true, "transform")]
    [InlineData(false, "encoded-reference")]
    [InlineData(true, "encoded-reference")]
    [InlineData(false, "encoded-schema-reference")]
    [InlineData(true, "encoded-schema-reference")]
    [InlineData(false, "unsupported-setting")]
    public async Task StructuredNamedPreviewRejectsUnsafeBindingsBeforeAnyStage(bool pipeline, string variation)
    {
        var definition = JsonSerializer.Deserialize<NativeFlowDefinition>(Flow(), Json)!;
        var node = definition.AllNodes().Single(candidate => candidate.Id == "map");
        node.InputMessages = ["first"];
        var settings = StructuredSettings();
        switch (variation)
        {
            case "transform":
                settings["mappingJson"] = "{\"fields\":[{\"kind\":\"Transform\",\"targetPath\":\"/id\",\"transformModule\":\"test-plugin\",\"transformInputs\":[{\"sourcePath\":\"xml:/first/Id/text()\"}]}]}";
                break;
            case "encoded-reference": settings["shapeJson"] = "{\"root\":{\"name\":\"\\u007b\\u007bconfig:secret}}\"}}"; break;
            case "encoded-schema-reference": settings["sourceSchemasJson"] = "[\"\\u007b\\u007bconfig:secret}}\"]"; break;
            case "unsupported-setting": settings["unexpected"] = "value"; break;
        }
        node.Module = pipeline ? RenderPipelineDefinition.ModuleId : StructuredXmlMapRenderModule.ModuleId;
        node.Settings = pipeline
            ? new() { ["stagesJson"] = JsonSerializer.Serialize(new[] { new RenderPipelineStage("xslt-render", new Dictionary<string, string> { ["xsltText"] = "synthetic" }), new RenderPipelineStage(StructuredXmlMapRenderModule.ModuleId, settings) }, Json) }
            : settings;
        var renderer = new StageRenderer("<ok/>");
        var error = await Assert.ThrowsAsync<ArgumentException>(() => NativeNamedRenderPreview.EvaluateAsync(new(JsonSerializer.Serialize(definition, Json), "map", [Payload("first", "first.xml", "<first/>", new())]), renderer, TestContext.Current.CancellationToken));
        Assert.Contains(variation switch { "transform" => "transform modules", "encoded-reference" or "encoded-schema-reference" => "config/secret references", _ => "supported contract settings" }, error.Message, StringComparison.Ordinal);
        Assert.Equal(0, renderer.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetiredRendererIsRejectedBeforeNamedPreviewInvokesAnyStage(bool pipeline)
    {
        var definition = JsonSerializer.Deserialize<NativeFlowDefinition>(Flow(), Json)!;
        var node = definition.AllNodes().Single(candidate => candidate.Id == "map");
        node.InputMessages = ["first"];
        node.Module = pipeline ? RenderPipelineDefinition.ModuleId : "xml-mapping-render";
        node.Settings = pipeline
            ? new() { ["stagesJson"] = JsonSerializer.Serialize(new[]
                {
                    new RenderPipelineStage("xslt-render", new Dictionary<string, string> { ["xsltText"] = "synthetic" }),
                    new RenderPipelineStage("xml-mapping-render", new Dictionary<string, string>())
                }, Json) }
            : new();
        var renderer = new StageRenderer("<ok/>");
        await Assert.ThrowsAsync<ArgumentException>(() => NativeNamedRenderPreview.EvaluateAsync(
            new(JsonSerializer.Serialize(definition, Json), "map", [Payload("first", "first.xml", "<first/>", new())]),
            renderer, TestContext.Current.CancellationToken));
        Assert.Equal(0, renderer.Calls);
    }

    [Fact]
    public async Task RepeatedNativeMessageArgumentsReuseTheSameExplicitPayload()
    {
        var flow = JsonSerializer.Deserialize<NativeFlowDefinition>(Flow(), Json)!;
        var rendererNode = flow.AllNodes().Single(node => node.Id == "map");
        rendererNode.InputMessages = ["first", "second", "first"];
        var renderers = new RecordingRenderer();
        var response = await NativeNamedRenderPreview.EvaluateAsync(new(JsonSerializer.Serialize(flow, Json), "map",
        [
            Payload("first", "one.xml", "<first/>", new()),
            Payload("second", "two.xml", "<second/>", new())
        ]), renderers, TestContext.Current.CancellationToken);

        Assert.Equal(new[] { "first", "second", "first" }, response.InputMessageNames);
        Assert.Equal(new[] { "one.xml", "two.xml", "one.xml" }, renderers.LastInput!.Payloads.Select(payload => payload.Name));
        Assert.Same(renderers.LastInput.Payloads[0], renderers.LastInput.Payloads[2]);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("wrong-order")]
    [InlineData("dynamic")]
    [InlineData("unsupported-renderer")]
    [InlineData("config-reference")]
    [InlineData("encoded-config-reference")]
    public async Task InvalidNamedRendererContractsFailBeforeInvocation(string variation)
    {
        var definition = JsonSerializer.Deserialize<NativeFlowDefinition>(Flow(), Json)!;
        var node = definition.AllNodes().Single(candidate => candidate.Id == "map");
        var inputs = new[]
        {
            Payload("first", "first.xml", "<first><Id>42</Id></first>", new()),
            Payload("second", "second.xml", "<second><Count>2</Count></second>", new())
        };
        switch (variation)
        {
            case "missing": inputs = [inputs[0]]; break;
            case "wrong-order": inputs = [inputs[1], inputs[0]]; break;
            case "dynamic":
                node.Module = "render-dispatch";
                node.Settings = new() { ["casesJson"] = JsonSerializer.Serialize(new[] { new { value = "x", module = "xml-mapping-render", settings = new Dictionary<string, string> { ["mappingJson"] = XmlMappingTests.Json() } } }) };
                node.SelectionExpression = new() { Literal = NativeScalar.From("x") };
                break;
            case "unsupported-renderer": node.Module = "test-plugin-renderer"; node.Settings = new(); break;
            case "config-reference": node.Settings["mappingJson"] = "{{config:secret}}"; break;
            case "encoded-config-reference":
                node.Module = "xml-mapping-render";
                node.Settings = new() { ["mappingJson"] = "{\"targetRoot\":\"\\u007b\\u007bconfig:secret}}\"}" };
                break;
        }
        var renderers = new ProductionRenderers();
        await Assert.ThrowsAsync<ArgumentException>(() => NativeNamedRenderPreview.EvaluateAsync(
            new(JsonSerializer.Serialize(definition, Json), "map", inputs), renderers, TestContext.Current.CancellationToken));
        Assert.Null(renderers.LastNamedInput);
    }

    [Theory]
    [InlineData(1_000_000, true)]
    [InlineData(1_000_001, false)]
    public async Task NamedPipelineChecksIntermediatePayloadBoundaryBeforeNextStage(int size, bool accepted)
    {
        var renderer = new StageRenderer(new string('x', size));
        var request = PipelineRequest(2);
        if (accepted)
        {
            var result = await NativeNamedRenderPreview.EvaluateAsync(request, renderer, TestContext.Current.CancellationToken);
            Assert.Equal(size, result.Output.Content.Length);
            Assert.Equal(2, renderer.Calls);
        }
        else
        {
            var error = await Assert.ThrowsAsync<ArgumentException>(() => NativeNamedRenderPreview.EvaluateAsync(request, renderer, TestContext.Current.CancellationToken));
            Assert.Contains("1,000,000", error.Message);
            Assert.Equal(1, renderer.Calls);
        }
    }

    [Fact]
    public async Task NamedPipelineRejectsOversizedUtf8IntermediateBeforeNextStage()
    {
        var renderer = new StageRenderer(new string('\u00e9', 500_001));
        var error = await Assert.ThrowsAsync<ArgumentException>(() => NativeNamedRenderPreview.EvaluateAsync(PipelineRequest(2), renderer, TestContext.Current.CancellationToken));
        Assert.Contains("1,000,000 bytes", error.Message);
        Assert.Equal(1, renderer.Calls);
    }

    [Fact]
    public async Task ProductionPartsOutputOverLimitStopsBeforeXmlMapping()
    {
        var renderer = new ProductionRenderers();
        var content = new string('x', 500_000);
        var request = new NativeNamedRenderPreviewRequest(Flow(), "map",
        [
            Payload("first", "first.xml", $"<first><Id>{content}</Id></first>", new()),
            Payload("second", "second.xml", $"<second><Count>{content}</Count></second>", new())
        ]);
        var error = await Assert.ThrowsAsync<ArgumentException>(() => NativeNamedRenderPreview.EvaluateAsync(request, renderer, TestContext.Current.CancellationToken));
        Assert.Contains("1,000,000", error.Message);
        Assert.Equal(1, renderer.PartsCalls);
        Assert.Equal(0, renderer.MappingCalls);
    }

    [Fact]
    public async Task InvalidLateNamedPipelineStageIsRejectedBeforeFirstRenderer()
    {
        var request = PipelineRequest(1);
        var definition = JsonSerializer.Deserialize<NativeFlowDefinition>(request.FlowJson, Json)!;
        var node = definition.AllNodes().Single(candidate => candidate.Id == "map");
        node.Settings["stagesJson"] = JsonSerializer.Serialize(new[]
        {
            new RenderPipelineStage("xslt-render", new Dictionary<string, string> { ["xsltText"] = "synthetic" }),
            new RenderPipelineStage("plugin-render", new Dictionary<string, string>())
        }, Json);
        var renderer = new StageRenderer("<ok/>");
        await Assert.ThrowsAsync<ArgumentException>(() => NativeNamedRenderPreview.EvaluateAsync(request with { FlowJson = JsonSerializer.Serialize(definition, Json) }, renderer, TestContext.Current.CancellationToken));
        Assert.Equal(0, renderer.Calls);
    }

    [Fact]
    public async Task NamedPipelineStopsWhenCumulativeStageWorkExceedsBudget()
    {
        var renderer = new StageRenderer(new string('x', 500_000));
        var error = await Assert.ThrowsAsync<ArgumentException>(() => NativeNamedRenderPreview.EvaluateAsync(PipelineRequest(32), renderer, TestContext.Current.CancellationToken));
        Assert.Contains("whole-scenario processing budget", error.Message);
        Assert.InRange(renderer.Calls, 1, 31);
    }

    [Fact]
    public async Task NamedPipelineChecksRepeatedInputAggregateBeforeInvocation()
    {
        var definition = JsonSerializer.Deserialize<NativeFlowDefinition>(Flow(), Json)!;
        definition.AllNodes().Single(node => node.Id == "map").InputMessages = Enumerable.Repeat("first", 5).ToList();
        var renderer = new StageRenderer("<ok/>");
        var request = new NativeNamedRenderPreviewRequest(JsonSerializer.Serialize(definition, Json), "map",
            [Payload("first", "first.xml", new string('x', 800_001), new())]);
        var error = await Assert.ThrowsAsync<ArgumentException>(() => NativeNamedRenderPreview.EvaluateAsync(request, renderer, TestContext.Current.CancellationToken));
        Assert.Contains("aggregate", error.Message);
        Assert.Equal(0, renderer.Calls);
    }

    [Fact]
    public async Task NamedPipelineDiscardsCancelledStageBeforeInvokingNext()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var renderer = new StageRenderer("<ok/>", cancellation);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => NativeNamedRenderPreview.EvaluateAsync(PipelineRequest(2), renderer, cancellation.Token));
        Assert.Equal(1, renderer.Calls);
    }

    private static NativeNamedRenderPreviewRequest PipelineRequest(int count)
    {
        var definition = JsonSerializer.Deserialize<NativeFlowDefinition>(Flow(), Json)!;
        var node = definition.AllNodes().Single(candidate => candidate.Id == "map");
        node.InputMessages = ["first"];
        node.Settings["stagesJson"] = JsonSerializer.Serialize(Enumerable.Range(0, count).Select(_ =>
            new RenderPipelineStage("xslt-render", new Dictionary<string, string> { ["xsltText"] = "synthetic" })), Json);
        return new(JsonSerializer.Serialize(definition, Json), "map", [Payload("first", "first.xml", "<first/>", new())]);
    }

    private static NativeNamedRenderPreviewPayload Payload(string message, string name, string content, Dictionary<string, string> metadata)
        => new(message, name, content, "application/xml", metadata);

    private static Dictionary<string, string> StructuredSettings() => new()
    {
        ["mappingJson"] = JsonSerializer.Serialize(new ParsedDataMap { Fields = [new ParsedDataFieldMap { SourcePath = "xml:/first/Id/text()", TargetPath = "/id" }] }, ParsedDataMapping.JsonOptions),
        ["shapeJson"] = JsonSerializer.Serialize(new StructuredXmlShape { Root = new StructuredXmlElementShape { Name = "Result", Children = [new() { Name = "Id", Text = new() { Path = "/id" } }] } }, ParsedDataMapping.JsonOptions)
    };

    private static string Flow()
    {
        var map = new ParsedDataMap
        {
            Fields =
            [
                new() { SourcePath = "xml:/{urn:parts}Root/source/first/Id/text()", TargetPath = "/id" },
                new() { SourcePath = "xml:/{urn:parts}Root/index/second/Count/text()", TargetPath = "/count" }
            ]
        };
        var shape = new StructuredXmlShape { Root = new StructuredXmlElementShape { Name = "Result", Children = [new() { Name = "Id", Text = new() { Path = "/id" } }, new() { Name = "Count", Text = new() { Path = "/count" } }] } };
        var stages = JsonSerializer.Serialize(new object[]
        {
            new { module = "xml-parts-render", settings = new Dictionary<string, string> { ["rootName"] = "Root", ["rootNamespace"] = "urn:parts", ["partNames"] = "source,index", ["outputName"] = "parts.xml" } },
            new { module = StructuredXmlMapRenderModule.ModuleId, settings = new Dictionary<string, string> { ["mappingJson"] = JsonSerializer.Serialize(map, ParsedDataMapping.JsonOptions), ["shapeJson"] = JsonSerializer.Serialize(shape, ParsedDataMapping.JsonOptions) } }
        }, Json);
        var flow = new NativeFlowDefinition
        {
            Durable = true, OutputMessage = "mapped", Nodes =
            [
                new() { Id = "receive", Kind = NativeFlowNodeKind.Receive, MessageName = "first", Channel = "in" },
                new() { Id = "create", Kind = NativeFlowNodeKind.CreateXmlMessage, MessageName = "second", Expression = new() { Literal = NativeScalar.From("<second><Count>2</Count></second>") } },
                new() { Id = "map", Kind = NativeFlowNodeKind.Render, Module = "render-pipeline", Settings = new() { ["stagesJson"] = stages }, InputMessages = ["first", "second"], MessageName = "mapped" }
            ]
        };
        return JsonSerializer.Serialize(flow, Json);
    }

    private static ModuleStepDefinition Step(string flowJson)
        => new() { Module = NativeFlowDefinition.ModuleId, Settings = new() { ["flowJson"] = flowJson } };

    private sealed class NoAugments : IAugmentModuleInvoker
    {
        public Task<IntegrationBatch> AugmentAsync(string id, FlowExecutionContext context, IntegrationBatch batch, IReadOnlyDictionary<string, string> settings, CancellationToken token)
            => throw new InvalidOperationException("No augment should execute in the native parity test.");
    }

    private sealed class ProductionRenderers : IRenderModuleInvoker
    {
        private readonly XmlPartsRenderModule _parts = new();
        private readonly StructuredXmlMapRenderModule _structured = new();
        public IntegrationBatch? LastNamedInput { get; private set; }
        public int PartsCalls { get; private set; }
        public int MappingCalls { get; private set; }

        public Task<IntegrationBatch> RenderAsync(string id, FlowExecutionContext context, IntegrationBatch batch, IReadOnlyDictionary<string, string> settings, CancellationToken token)
        {
            if (id == "render-pipeline") LastNamedInput = batch;
            if (id == "xml-parts-render") { PartsCalls++; return _parts.RenderAsync(context, batch, Step(id, settings), token); }
            if (id == StructuredXmlMapRenderModule.ModuleId) { MappingCalls++; return _structured.RenderAsync(context, batch, Step(id, settings), token); }
            if (id == "render-pipeline") return new RenderPipelineModule(this).RenderAsync(context, batch, Step(id, settings), token);
            throw new InvalidOperationException($"Unexpected renderer {id}.");
        }

        private static ModuleStepDefinition Step(string id, IReadOnlyDictionary<string, string> settings)
            => new() { Module = id, Settings = new Dictionary<string, string>(settings, StringComparer.OrdinalIgnoreCase) };
    }

    private sealed class RecordingRenderer : IRenderModuleInvoker
    {
        public IntegrationBatch? LastInput { get; private set; }
        public Task<IntegrationBatch> RenderAsync(string id, FlowExecutionContext context, IntegrationBatch batch, IReadOnlyDictionary<string, string> settings, CancellationToken token)
        {
            LastInput ??= batch;
            return Task.FromResult(new IntegrationBatch([new("output.xml", BinaryData.FromString("<ok/>"), "application/xml", new Dictionary<string, string>())]));
        }
    }

    private sealed class StageRenderer(string content, CancellationTokenSource? cancel = null) : IRenderModuleInvoker
    {
        public int Calls { get; private set; }
        public Task<IntegrationBatch> RenderAsync(string id, FlowExecutionContext context, IntegrationBatch batch, IReadOnlyDictionary<string, string> settings, CancellationToken token)
        {
            Calls++;
            cancel?.Cancel();
            return Task.FromResult(new IntegrationBatch([new("output.xml", BinaryData.FromString(content), "application/xml", new Dictionary<string, string>())]));
        }
    }
}
