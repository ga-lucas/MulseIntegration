using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using Mulse.CompatibilityPack;
using Mulse.Modules.BuiltIn.Render;
using Mulse.Modules.Mapping;
using Service.Mapping;
using Service.Models;

namespace Service.Tests;

public sealed class XmlMapPipelinePreviewTests
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    internal const string Input = "<Input><Value>42</Value></Input>";
    private const string VisualMap = """{"version":1,"targetRoot":"Final","fields":[{"sourcePath":"/Result/Value","targetPath":"Text"}]}""";
    private const string Identity = """
        <xsl:stylesheet version="1.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform"><xsl:output omit-xml-declaration="yes"/>
          <xsl:template match="/"><xsl:copy-of select="."/></xsl:template>
        </xsl:stylesheet>
        """;
    internal static Dictionary<string, string> Settings() => Pipeline(
        new("xslt-render", XmlMapWorkspaceTests.XsltSettings()),
        new("xml-mapping-render", new Dictionary<string, string> { ["mappingJson"] = VisualMap }));
    private static Dictionary<string, string> Pipeline(params RenderPipelineStage[] stages) => new() { ["stagesJson"] = JsonSerializer.Serialize(stages, Options) };
    private static RenderPipelineStage Xslt(string stylesheet) => new("xslt-render", new Dictionary<string, string> { ["xsltText"] = stylesheet });
    private static XmlMapWorkspaceResponse Preview(Dictionary<string, string> settings, string input = Input, string? expected = null) =>
        XmlMapWorkspacePreview.Evaluate(new("render-pipeline", settings, input, expected), TestContext.Current.CancellationToken);

    [Theory]
    [InlineData("xslt-render")]
    [InlineData("render-pipeline")]
    [InlineData("render-dispatch")]
    [InlineData("map-dispatch-augment")]
    public void InlinePreview_ExecutesWithoutLegacyAdapter(string module)
    {
        var pipeline = Pipeline(Xslt(Identity), Xslt(Identity));
        var settings = module switch
        {
            "xslt-render" => new Dictionary<string, string> { ["xsltText"] = Identity },
            "render-pipeline" => pipeline,
            _ => new Dictionary<string, string>
            {
                ["metadataKey"] = "MapName",
                ["casesJson"] = JsonSerializer.Serialize(new[] { new RenderDispatchCase { Value = "map", Module = "render-pipeline", Settings = pipeline } }, Options)
            }
        };
        var request = new XmlMapWorkspaceRequest(module, settings, Input, Input, module.Contains("dispatch", StringComparison.Ordinal) ? "map" : null);
        var result = InlineXmlWorkspacePreview.Evaluate(request, TestContext.Current.CancellationToken);
        Assert.True(result.MatchesExpected);
        Assert.True(XNode.DeepEquals(XDocument.Parse(Input), XDocument.Parse(result.OutputXml)));
        Assert.Equal(module == "xslt-render" ? null : 2, result.Stages?.Count);
        var adapted = XmlMapWorkspacePreview.Evaluate(request, TestContext.Current.CancellationToken);
        Assert.Equal(JsonSerializer.Serialize(adapted, Options), JsonSerializer.Serialize(result, Options));
    }

    [Fact]
    public void InlinePreview_RejectsLegacyStagesBeforeExecutingAnyXslt()
    {
        var settings = Pipeline(Xslt("invalid stylesheet"), new("xml-mapping-render", new Dictionary<string, string> { ["mappingJson"] = VisualMap }));
        var error = Assert.Throws<ArgumentException>(() => InlineXmlWorkspacePreview.Evaluate(new("render-pipeline", settings, Input), TestContext.Current.CancellationToken));
        Assert.Contains("Pipeline stage 2", error.Message);
        Assert.Contains("Legacy XML maps are not supported", error.Message);
        Assert.Contains("No partial pipeline result", error.Message);
        Assert.Contains("Legacy XML maps are not supported", Assert.Throws<ArgumentException>(() =>
            InlineXmlWorkspacePreview.Evaluate(new("xml-mapping-render", new() { ["mappingJson"] = VisualMap }, Input), TestContext.Current.CancellationToken)).Message);
    }

    [Theory]
    [InlineData("render-pipeline")]
    [InlineData("render-dispatch")]
    [InlineData("map-dispatch-augment")]
    public async Task MixedMaps_ComposeInSavedOrderWithTraceAndRuntimeParity(string module)
    {
        var pipelineSettings = Settings();
        var settings = module == "render-pipeline" ? pipelineSettings : new Dictionary<string, string>
        {
            ["metadataKey"] = "MapName", ["batchMode"] = "PerSelection", ["casesJson"] = JsonSerializer.Serialize(new[]
            {
                new RenderDispatchCase { Value = "Billing", Module = "render-pipeline", Settings = pipelineSettings }
            }, Options)
        };
        var original = JsonSerializer.Serialize(settings);
        var preview = XmlMapWorkspacePreview.Evaluate(new(module, settings, Input, "<Final><Text>id:42</Text></Final>", module == "render-pipeline" ? null : "Billing"), TestContext.Current.CancellationToken);
        Assert.True(preview.MatchesExpected);
        Assert.Equal("render-pipeline", preview.Renderer);
        Assert.Equal(module == "render-pipeline" ? null : "Billing", preview.SelectionValue);
        Assert.Null(preview.Xslt);
        Assert.NotNull(preview.Stages);
        Assert.Equal(new[] { 1, 2 }, preview.Stages.Select(stage => stage.Stage));
        Assert.Equal(new[] { "xslt-render", "xml-mapping-render" }, preview.Stages.Select(stage => stage.Renderer));
        Assert.Equal("id:42", XDocument.Parse(preview.Stages[0].OutputXml).Root!.Element("Value")!.Value);
        Assert.Equal(XmlMapWorkspaceTests.Stylesheet, preview.Stages[0].Xslt);
        Assert.Equal(new XmlMappingEngine(VisualMap).Xslt, preview.Stages[1].Xslt);
        Assert.Equal(preview.OutputXml, preview.Stages[1].OutputXml);
        var catalog = new FakeExecutableModuleCatalog().AddRender(new XsltRenderModule()).AddRender(new XmlMappingRenderModule());
        await using var services = new ServiceCollection().AddSingleton<IModuleCatalog>(catalog).BuildServiceProvider();
        var renderer = new RenderPipelineModule(new Service.Modules.RenderModuleInvoker(services));
        var runtime = await renderer.RenderAsync(new("synthetic", "pipeline-preview", DateTimeOffset.UtcNow),
            new([new("sample.xml", BinaryData.FromString(Input), "application/xml", new Dictionary<string, string>())]),
            new() { Module = "render-pipeline", Settings = pipelineSettings }, TestContext.Current.CancellationToken);
        Assert.Equal(Assert.Single(runtime.Payloads).GetText(), preview.OutputXml);
        Assert.Equal(original, JsonSerializer.Serialize(settings));
        Assert.False(Preview(pipelineSettings, expected: "<Final><Text>different</Text></Final>").MatchesExpected);
    }

    [Fact]
    public void ReorderingMaps_ChangesExecutionOrder_NotJustTraceLabels()
    {
        var stages = RenderPipelineDefinition.Read(Settings()["stagesJson"]).Reverse().ToArray();
        var error = Assert.Throws<ArgumentException>(() => Preview(Pipeline(stages)));
        Assert.Contains("Pipeline stage 1 (xml-mapping-render)", error.Message);
        Assert.Contains("No partial pipeline result", error.Message);
    }

    [Fact]
    public void FinalTextOutputIsAllowed_ButTextCannotFeedAnotherXmlStage()
    {
        const string text = """
            <xsl:stylesheet version="1.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform"><xsl:output method="text"/>
              <xsl:template match="/">done:<xsl:value-of select="/Input/Value"/></xsl:template>
            </xsl:stylesheet>
            """;
        Assert.Equal("done:42", Preview(Pipeline(Xslt(text))).OutputXml);
        var error = Assert.Throws<ArgumentException>(() => Preview(Pipeline(Xslt(text), Xslt(Identity))));
        Assert.Contains("Pipeline stage 2 (xslt-render)", error.Message);
        Assert.Contains("No partial pipeline result", error.Message);
        var comparison = Preview(Pipeline(Xslt(text)), expected: "<Expected/>");
        Assert.False(comparison.MatchesExpected);
        Assert.Equal("Text", comparison.ComparisonDiagnostics!.ActualFormat);
        Assert.True(comparison.ComparisonDiagnostics.ExpectedFormatValid);
        Assert.Equal("Text content differs.", comparison.ComparisonDiagnostics.Diagnostic);
    }

    [Theory]
    [InlineData("plugin-renderer")]
    [InlineData("json-render")]
    [InlineData("file-system-deliver")]
    public void EveryStageIsAllowlistedBeforeAnyMapRuns(string unsupported)
    {
        // If stage one ran, its malformed XSLT would fail first instead of the unsupported-module diagnostic.
        var settings = Pipeline(Xslt("invalid stylesheet"), new(unsupported, new Dictionary<string, string>()));
        var original = JsonSerializer.Serialize(settings);
        var error = Assert.Throws<ArgumentException>(() => Preview(settings));
        Assert.Contains($"Pipeline stage 2 ({unsupported})", error.Message);
        Assert.Contains("not invoked", error.Message);
        Assert.Equal(original, JsonSerializer.Serialize(settings));
    }

    [Theory]
    [InlineData("render-pipeline")]
    [InlineData("render-dispatch")]
    public void NestedPipelineOrDispatchIsRejected(string module)
        => Assert.Throws<ArgumentException>(() => Preview(Pipeline(new RenderPipelineStage(module, new Dictionary<string, string>()))));

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(32, false)]
    [InlineData(33, true)]
    public void StageCountUsesRuntimeLimits(int count, bool rejected)
    {
        var settings = Pipeline(Enumerable.Repeat(Xslt(Identity), count).ToArray());
        if (rejected) Assert.Throws<ArgumentException>(() => Preview(settings));
        else Assert.Equal(count, Preview(settings).Stages!.Count);
    }

    [Fact]
    public void PathsAndReferencesAreNeverResolved_AndOriginalSettingsArePreserved()
    {
        var settings = Pipeline(Xslt(Identity), new("xslt-render", new Dictionary<string, string> { ["xsltPath"] = @"C:\not-read.xslt" }));
        var original = JsonSerializer.Serialize(settings);
        Assert.Contains("does not read", Assert.Throws<ArgumentException>(() => Preview(settings)).Message);
        Assert.Equal(original, JsonSerializer.Serialize(settings));
        settings = Pipeline(Xslt(Identity), new("xslt-render", new Dictionary<string, string> { ["xsltText"] = "{{secret:map}}" }));
        original = JsonSerializer.Serialize(settings);
        Assert.Contains("never resolves", Assert.Throws<ArgumentException>(() => Preview(settings)).Message);
        Assert.Equal(original, JsonSerializer.Serialize(settings));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecutionCheckpointBudgetIsSharedAcrossStages(bool independent)
    {
        const string work = """
            <xsl:stylesheet version="1.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform"><xsl:output omit-xml-declaration="yes"/>
              <xsl:template match="/"><xsl:for-each select="/Input/Item"><xsl:if test="false()"><Never/></xsl:if></xsl:for-each><xsl:copy-of select="."/></xsl:template>
            </xsl:stylesheet>
            """;
        var input = "<Input>" + string.Concat(Enumerable.Repeat("<Item/>", 6000)) + "</Input>";
        XmlMapWorkspaceResponse Run(Dictionary<string, string> settings) => independent
            ? InlineXmlWorkspacePreview.Evaluate(new("render-pipeline", settings, input), TestContext.Current.CancellationToken)
            : Preview(settings, input);
        Assert.NotNull(Run(Pipeline(Xslt(work))));
        var error = Assert.Throws<ArgumentException>(() => Run(Pipeline(Xslt(work), Xslt(work))));
        Assert.Contains("Pipeline stage 2", error.Message);
        Assert.Contains("10,000 execution checkpoints", error.Message);
    }

    [Fact]
    public void RetainedTraceAndStageOutputsAreBounded()
    {
        var input = "<Input>" + new string('a', 600_000) + "</Input>";
        var allowed = Preview(Pipeline(Enumerable.Repeat(Xslt(Identity), 6).ToArray()), input);
        Assert.True(allowed.Stages!.Sum(stage => (long)stage.OutputXml.Length + stage.Xslt.Length) <= 4_000_000);
        Assert.Contains("4,000,000 characters", Assert.Throws<ArgumentException>(() => Preview(Pipeline(Enumerable.Repeat(Xslt(Identity), 7).ToArray()), input)).Message);
        const string doubleMap = """{"version":1,"targetRoot":"Result","fields":[{"sourcePath":"/Input","targetPath":"First"},{"sourcePath":"/Input","targetPath":"Second"}]}""";
        var error = Assert.Throws<ArgumentException>(() => Preview(Pipeline(new RenderPipelineStage("xml-mapping-render", new Dictionary<string, string> { ["mappingJson"] = doubleMap })), input));
        Assert.Contains("Pipeline stage 1", error.Message);
        Assert.Contains("output exceeds 1,000,000", error.Message);
    }
}
