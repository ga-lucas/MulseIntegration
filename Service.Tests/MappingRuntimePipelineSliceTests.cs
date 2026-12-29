using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Mulse.CompatibilityPack;
using Mulse.Modules;
using Mulse.Modules.Abstractions;
using Mulse.Modules.BuiltIn.Render;
using Mulse.Modules.Mapping;
using Service.Mapping;

namespace Service.Tests;

public sealed class MappingRuntimePipelineSliceTests
{
    private const string Map = "{\"fields\":[{\"sourcePath\":\"xml:/Input/Value/text()\",\"targetPath\":\"/value\"}]}";
    private const string Shape = "{\"root\":{\"name\":\"Result\",\"children\":[{\"name\":\"Value\",\"text\":{\"path\":\"/value\"}}]}}";
    private const string ToInput = """
        <xsl:stylesheet version="1.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform">
          <xsl:output method="xml" omit-xml-declaration="yes"/>
          <xsl:template match="/"><Input><Value><xsl:value-of select="/Root/First/A"/><xsl:value-of select="/Root/Second/B"/></Value></Input></xsl:template>
        </xsl:stylesheet>
        """;
    private const string ToText = """
        <xsl:stylesheet version="1.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform">
          <xsl:output method="text"/><xsl:template match="/">value=<xsl:value-of select="/Result/Value"/></xsl:template>
        </xsl:stylesheet>
        """;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly FlowExecutionContext Context = new("test", "test", DateTimeOffset.UnixEpoch);

    [Fact]
    public async Task PartsXsltMapXslt_PreservesRuntimeOrderEnvelopeAndFinalOutputMethod()
    {
        var stages = new[] { Parts(), Xslt(ToInput), Mapping(), Xslt(ToText, "XSLTTEXT") };
        var inputs = new[] {
            new MappingRuntimePreviewPayload("a.xml", "<A>1</A>", "application/xml", new() { ["id"] = "a" }),
            new MappingRuntimePreviewPayload("b.xml", "<B>2</B>", "application/xml", new() { ["id"] = "b" }) };
        var request = Request(stages, inputs, ["value=12"]);
        using var services = RenderServices();
        var preview = await MappingRuntimePreview.EvaluateAsync(request, services, TestContext.Current.CancellationToken);
        var batch = new IntegrationBatch(inputs.Select(p => new IntegrationPayload(p.Name, BinaryData.FromString(p.Content), p.ContentType, p.Metadata!)).ToArray());
        var runtime = await new RenderPipelineModule(services.GetRequiredService<IRenderModuleInvoker>()).RenderAsync(Context, batch,
            new ModuleStepDefinition { Module = RenderPipelineDefinition.ModuleId, Settings = request.Settings }, TestContext.Current.CancellationToken);
        var output = Assert.Single(preview.Outputs);
        var actual = Assert.Single(runtime.Payloads);
        Assert.Equal(actual.GetText(), output.Content);
        Assert.Equal("value=12", output.Content);
        Assert.Equal(actual.Name, output.Name);
        Assert.Equal(actual.ContentType, output.ContentType);
        Assert.Equal(actual.Metadata.OrderBy(p => p.Key), output.Metadata.OrderBy(p => p.Key));
        Assert.False(output.Metadata.ContainsKey("id"));
        Assert.Equal("xslt-render", output.Metadata["renderedBy"]);
        Assert.True(preview.MatchesExpected);
        Assert.Equal("Text", Assert.Single(preview.ComparisonDiagnostics!.Outputs).ActualFormat, ignoreCase: true);
        Assert.Equal(stages.Select(s => s.Module), preview.Diagnostics.Calls!.Select(c => c.Module));
        Assert.Equal(new[] { 2, 1, 1, 1 }, preview.Diagnostics.Calls!.Select(c => c.InputCount));
    }

    [Fact]
    public async Task MapThenXslt_ProcessesMultipleInputsAndPreservesMetadata()
    {
        var inputs = new[] {
            new MappingRuntimePreviewPayload("a.xml", "<Input><Value>1</Value></Input>", "application/xml", new() { ["id"] = "a" }),
            new MappingRuntimePreviewPayload("b.xml", "<Input><Value>2</Value></Input>", "application/xml", new() { ["id"] = "b" }) };
        using var services = RenderServices();
        var result = await MappingRuntimePreview.EvaluateAsync(Request([Mapping(), Xslt(ToText)], inputs, ["value=1", "value=2"]), services, TestContext.Current.CancellationToken);
        Assert.True(result.MatchesExpected);
        Assert.Equal(new[] { "a", "b" }, result.Outputs.Select(p => p.Metadata["id"]));
        Assert.Equal(new[] { 2, 2 }, result.Diagnostics.Calls!.Select(c => c.InputCount));
    }

    [Fact]
    public async Task FinalMap_UsesXmlComparisonAfterXslt()
    {
        var request = Request([Parts(), Xslt(ToInput), Mapping()], [new("a.xml", "<A>1</A>", "application/xml"), new("b.xml", "<B>2</B>", "application/xml")], ["<Result> <Value>12</Value> </Result>"]);
        using var services = RenderServices();
        var result = await MappingRuntimePreview.EvaluateAsync(request, services, TestContext.Current.CancellationToken);
        Assert.True(result.MatchesExpected);
        Assert.Equal("XML", Assert.Single(result.ComparisonDiagnostics!.Outputs).ActualFormat, ignoreCase: true);
    }

    [Fact]
    public async Task SinglePartsStage_ComposesOrderedInputsWithoutCopyingMetadata()
    {
        var inputs = new[] { new MappingRuntimePreviewPayload("a.xml", "<A>1</A>", "application/xml", new() { ["id"] = "private" }),
            new MappingRuntimePreviewPayload("b.xml", "<B>2</B>", "application/xml") };
        using var services = RenderServices();
        var result = await MappingRuntimePreview.EvaluateAsync(Request([Parts()], inputs, ["<Root><First><A>1</A></First><Second><B>2</B></Second></Root>"]), services, TestContext.Current.CancellationToken);
        Assert.True(result.MatchesExpected);
        var output = Assert.Single(result.Outputs);
        Assert.Equal("joined.xml", output.Name);
        Assert.Empty(output.Metadata);
        Assert.Equal("xml-parts-render", Assert.Single(result.Diagnostics.Calls!).Module);
    }

    [Fact]
    public async Task InvalidLateStagesAreRejectedBeforeAnyRendererInvocation()
    {
        var invalid = new[] {
            new RenderPipelineStage("plugin-render", new Dictionary<string, string>()),
            new RenderPipelineStage("render-dispatch", new Dictionary<string, string>()),
            new RenderPipelineStage("render-pipeline", new Dictionary<string, string>()),
            Parts(),
            new RenderPipelineStage("xslt-render", new Dictionary<string, string> { ["xsltText"] = ToText, ["XSLTPATH"] = "file.xsl" }),
            new RenderPipelineStage("xslt-render", new Dictionary<string, string> { ["xsltText"] = "{{config:style}}" }),
            new RenderPipelineStage(StructuredXmlMapRenderModule.ModuleId, new Dictionary<string, string> { ["mappingJson"] = "{\"value\":\"\\u007b\\u007bsecret:key\\u007d\\u007d\"}", ["shapeJson"] = Shape }),
            new RenderPipelineStage(StructuredXmlMapRenderModule.ModuleId, new Dictionary<string, string> { ["mappingJson"] = "{", ["shapeJson"] = Shape }),
            new RenderPipelineStage("xslt-render", new Dictionary<string, string>())
        };
        foreach (var late in invalid)
        {
            var invoker = new CountingInvoker();
            using var services = new ServiceCollection().AddSingleton<IModuleInvoker, NoTransforms>().AddSingleton<IRenderModuleInvoker>(invoker).BuildServiceProvider();
            await Assert.ThrowsAsync<ArgumentException>(() => MappingRuntimePreview.EvaluateAsync(Request([Xslt(ToInput), late]), services, TestContext.Current.CancellationToken));
            Assert.Equal(0, invoker.Calls);
        }
    }

    [Fact]
    public async Task PipelineBudgetRejectsOversizedIntermediateBeforeNextStage()
    {
        var invoker = new CountingInvoker(1_000_001);
        using var services = new ServiceCollection().AddSingleton<IModuleInvoker, NoTransforms>().AddSingleton<IRenderModuleInvoker>(invoker).BuildServiceProvider();
        var error = await Assert.ThrowsAsync<ArgumentException>(() => MappingRuntimePreview.EvaluateAsync(Request([Xslt(ToInput), Xslt(ToInput)]), services, TestContext.Current.CancellationToken));
        Assert.Contains("1,000,000", error.Message);
        Assert.Equal(1, invoker.Calls);
    }

    [Fact]
    public async Task StageCountAndCumulativeWorkAreBounded()
    {
        var invoker = new CountingInvoker();
        using var services = new ServiceCollection().AddSingleton<IModuleInvoker, NoTransforms>().AddSingleton<IRenderModuleInvoker>(invoker).BuildServiceProvider();
        var tooMany = Enumerable.Range(0, 33).Select(_ => Xslt(ToInput)).ToArray();
        await Assert.ThrowsAsync<ArgumentException>(() => MappingRuntimePreview.EvaluateAsync(Request(tooMany), services, TestContext.Current.CancellationToken));
        Assert.Equal(0, invoker.Calls);
        var maximum = tooMany[..32];
        var completed = await MappingRuntimePreview.EvaluateAsync(Request(maximum), services, TestContext.Current.CancellationToken);
        Assert.Equal(32, completed.Diagnostics.Calls!.Count);
        Assert.Equal(32, invoker.Calls);
        var inputs = new[] { new MappingRuntimePreviewPayload("large.xml", new string('x', 500_000), "application/xml") };
        var error = await Assert.ThrowsAsync<ArgumentException>(() => MappingRuntimePreview.EvaluateAsync(Request(maximum, inputs), services, TestContext.Current.CancellationToken));
        Assert.Contains("whole-scenario processing budget", error.Message);
        Assert.InRange(invoker.Calls, 33, 63);
    }

    [Fact]
    public async Task CancellationPreventsInvocation()
    {
        using var source = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        source.Cancel();
        var invoker = new CountingInvoker();
        using var services = new ServiceCollection().AddSingleton<IRenderModuleInvoker>(invoker).BuildServiceProvider();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MappingRuntimePreview.EvaluateAsync(Request([Mapping()]), services, source.Token));
        Assert.Equal(0, invoker.Calls);
    }

    [Fact]
    public async Task CancellationAfterFirstStagePreventsNextStage()
    {
        using var source = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var invoker = new CancellingInvoker(source);
        using var services = new ServiceCollection().AddSingleton<IModuleInvoker, NoTransforms>().AddSingleton<IRenderModuleInvoker>(invoker).BuildServiceProvider();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MappingRuntimePreview.EvaluateAsync(Request([Xslt(ToInput), Xslt(ToInput)]), services, source.Token));
        Assert.Equal(1, invoker.Calls);
    }

    private static RenderPipelineStage Parts() => new("xml-parts-render", new Dictionary<string, string> { ["rootName"] = "Root", ["partNames"] = "First,Second", ["outputName"] = "joined.xml" });
    private static RenderPipelineStage Mapping() => new(StructuredXmlMapRenderModule.ModuleId, new Dictionary<string, string> { ["mappingJson"] = Map, ["shapeJson"] = Shape });
    private static RenderPipelineStage Xslt(string stylesheet, string key = "xsltText") => new("xslt-render", new Dictionary<string, string> { [key] = stylesheet });
    private static MappingRuntimePreviewRequest Request(RenderPipelineStage[] stages, MappingRuntimePreviewPayload[]? inputs = null, string[]? expected = null)
        => new(1, RenderPipelineDefinition.ModuleId, "Synthetic", new() { ["stagesJson"] = JsonSerializer.Serialize(stages, JsonOptions) }, inputs ?? [new("a.xml", "<Input><Value>1</Value></Input>", "application/xml")], expected);

    private static ServiceProvider RenderServices()
    {
        var catalog = new FakeExecutableModuleCatalog().AddRender(new XmlPartsRenderModule()).AddRender(new StructuredXmlMapRenderModule()).AddRender(new XsltRenderModule());
        return new ServiceCollection().AddSingleton<IModuleInvoker, NoTransforms>().AddSingleton<IModuleCatalog>(catalog).AddSingleton<IRenderModuleInvoker, Service.Modules.RenderModuleInvoker>().BuildServiceProvider();
    }

    private sealed class NoTransforms : IModuleInvoker
    {
        public Task<System.Text.Json.Nodes.JsonNode?> InvokeTransformAsync(string moduleId, FlowExecutionContext context, IReadOnlyList<System.Text.Json.Nodes.JsonNode?> inputs, IReadOnlyDictionary<string, string> settings, CancellationToken cancellationToken)
            => throw new InvalidOperationException("No transforms should execute.");
    }

    private sealed class CountingInvoker(int size = 0) : IRenderModuleInvoker
    {
        public int Calls { get; private set; }
        public Task<IntegrationBatch> RenderAsync(string moduleId, FlowExecutionContext context, IntegrationBatch batch, IReadOnlyDictionary<string, string> settings, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(size == 0 ? batch : new IntegrationBatch([new IntegrationPayload("large.xml", BinaryData.FromString(new string('x', size)), "application/xml", new Dictionary<string, string>())]));
        }
    }

    private sealed class CancellingInvoker(CancellationTokenSource source) : IRenderModuleInvoker
    {
        public int Calls { get; private set; }
        public Task<IntegrationBatch> RenderAsync(string moduleId, FlowExecutionContext context, IntegrationBatch batch, IReadOnlyDictionary<string, string> settings, CancellationToken cancellationToken)
        {
            Calls++;
            source.Cancel();
            return Task.FromResult(batch);
        }
    }
}
