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

    private static NativeNamedRenderPreviewPayload Payload(string message, string name, string content, Dictionary<string, string> metadata)
        => new(message, name, content, "application/xml", metadata);

    private static string Flow()
    {
        var map = new XmlMappingDefinition
        {
            TargetRoot = "Result",
            Namespaces = new() { ["a"] = "urn:parts" },
            Fields =
            [
                new() { SourcePath = "/a:Root/source/first/Id", TargetPath = "Id" },
                new() { SourcePath = "/a:Root/index/second/Count", TargetPath = "Count" }
            ]
        };
        var stages = JsonSerializer.Serialize(new object[]
        {
            new { module = "xml-parts-render", settings = new Dictionary<string, string> { ["rootName"] = "Root", ["rootNamespace"] = "urn:parts", ["partNames"] = "source,index", ["outputName"] = "parts.xml" } },
            new { module = "xml-mapping-render", settings = new Dictionary<string, string> { ["mappingJson"] = XmlMappingTests.Json(map) } }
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
        private readonly XmlMappingRenderModule _mapping = new();
        private readonly XmlPartsRenderModule _parts = new();
        public IntegrationBatch? LastNamedInput { get; private set; }

        public Task<IntegrationBatch> RenderAsync(string id, FlowExecutionContext context, IntegrationBatch batch, IReadOnlyDictionary<string, string> settings, CancellationToken token)
        {
            if (id == "render-pipeline") LastNamedInput = batch;
            if (id == "xml-parts-render") return _parts.RenderAsync(context, batch, Step(id, settings), token);
            if (id == "xml-mapping-render") return _mapping.RenderAsync(context, batch, Step(id, settings), token);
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
            LastInput = batch;
            return Task.FromResult(new IntegrationBatch([new("output.xml", BinaryData.FromString("<ok/>"), "application/xml", new Dictionary<string, string>())]));
        }
    }
}
