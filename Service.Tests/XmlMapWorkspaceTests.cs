using System.Text.Json;
using System.Xml.Linq;
using Mulse.CompatibilityPack;
using Mulse.Modules.Mapping;
using Service.Mapping;
using Service.Models;

namespace Service.Tests;

public sealed class XmlMapWorkspaceTests
{
    internal const string Stylesheet = """
        <xsl:stylesheet version="1.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform">
          <xsl:output method="xml" omit-xml-declaration="yes"/>
          <xsl:param name="prefix"/>
          <xsl:template match="/"><Result><Value><xsl:value-of select="concat($prefix, /Input/Value)"/></Value></Result></xsl:template>
        </xsl:stylesheet>
        """;
    private const string Sample = "<Input><Value>42</Value></Input>";
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    internal static Dictionary<string, string> XsltSettings() => new() { ["xsltText"] = Stylesheet, ["parametersJson"] = "{\"prefix\":\"id:\"}", ["outputExtension"] = ".xml" };
    private static XmlMapWorkspaceResponse Preview(string module, Dictionary<string, string> settings, string? expected = null, string? selection = null)
        => XmlMapWorkspacePreview.Evaluate(new(module, settings, Sample, expected, selection), TestContext.Current.CancellationToken);

    [Fact]
    public async Task InlineXslt_PreviewMatchesRuntimeParametersAndNeverMutatesSettings()
    {
        var settings = XsltSettings();
        var original = JsonSerializer.Serialize(settings);
        var preview = Preview("xslt-render", settings, "<Result>\n  <Value>id:42</Value>\n</Result>");
        var module = new XsltRenderModule();
        var actual = await module.RenderAsync(new("synthetic", "preview", DateTimeOffset.UtcNow),
            new([new("sample.xml", BinaryData.FromString(Sample), "application/xml", new Dictionary<string, string>())]),
            new() { Module = "xslt-render", Settings = settings }, TestContext.Current.CancellationToken);
        Assert.Equal(Assert.Single(actual.Payloads).GetText(), preview.OutputXml);
        Assert.True(preview.MatchesExpected);
        Assert.Equal(Stylesheet, preview.Xslt);
        Assert.Equal("xslt-render", preview.Renderer);
        Assert.Null(preview.SelectionValue);
        Assert.Equal(original, JsonSerializer.Serialize(settings));
        Assert.False(Preview("xslt-render", settings, "<Result><Value>different</Value></Result>").MatchesExpected);
    }

    [Fact]
    public void VisualAndGeneratedXslt_ProduceSameSyntheticXmlFromOneDefinition()
    {
        const string map = """{"version":1,"targetRoot":"Result","fields":[{"sourcePath":"/Input/Value","targetPath":"Value"}]}""";
        var visual = Preview("xml-mapping-render", new() { ["mappingJson"] = map }, "<Result><Value>42</Value></Result>");
        Assert.Equal(new XmlMappingEngine(map).Xslt, visual.Xslt);
        var xslt = Preview("xslt-render", new() { ["xsltText"] = visual.Xslt! }, visual.OutputXml);
        Assert.True(visual.MatchesExpected);
        Assert.True(xslt.MatchesExpected);
        Assert.True(XNode.DeepEquals(XDocument.Parse(visual.OutputXml), XDocument.Parse(xslt.OutputXml)));
    }

    [Theory]
    [InlineData("render-dispatch")]
    [InlineData("map-dispatch-augment")]
    public void Choices_UseExactSavedIdentityAndSettings_WithoutFallbackOrMutation(string module)
    {
        var choices = new RenderDispatchCase[]
        {
            new() { Value = "North", Module = "xslt-render", Settings = XsltSettings() },
            new() { Value = "South", Module = "xml-mapping-render", Settings = new() { ["mappingJson"] = XmlMappingTests.Json() } }
        };
        var settings = new Dictionary<string, string> { ["metadataKey"] = "MapName", ["casesJson"] = JsonSerializer.Serialize(choices, Options), ["batchMode"] = "PerSelection" };
        var original = JsonSerializer.Serialize(settings);
        var result = Preview(module, settings, "<Result><Value>id:42</Value></Result>", "North");
        Assert.Equal("North", result.SelectionValue);
        Assert.Equal("xslt-render", result.Renderer);
        Assert.True(result.MatchesExpected);
        var second = XmlMapWorkspacePreview.Evaluate(new(module, settings, XmlMappingTests.Sample, SelectionValue: "South"), TestContext.Current.CancellationToken);
        Assert.Equal("xml-mapping-render", second.Renderer);
        Assert.Equal(new XmlMappingEngine(XmlMappingTests.Json()).Transform(XmlMappingTests.Sample, TestContext.Current.CancellationToken), second.OutputXml);
        foreach (var missing in new string?[] { null, "north", "Unknown", "" })
            Assert.Contains("case-sensitive", Assert.Throws<ArgumentException>(() => Preview(module, settings, selection: missing)).Message);
        Assert.Equal(original, JsonSerializer.Serialize(settings));
        settings["batchMode"] = "Unsupported";
        Assert.Throws<ArgumentException>(() => Preview(module, settings, selection: "North"));
        settings.Remove("metadataKey");
        Assert.Throws<ArgumentException>(() => Preview(module, settings, selection: "North"));
    }

    [Theory]
    [InlineData("<xsl:apply-imports/>", "apply-imports")]
    [InlineData("<xsl:include href='file:///not-read'/>", "include")]
    [InlineData("<xsl:import href='https://invalid.example/not-read'/>", "import")]
    [InlineData("<msxsl:script xmlns:msxsl='urn:schemas-microsoft-com:xslt'/>", "script")]
    public void UnsupportedXslt_IsExplicitAndOriginalStylesheetIsPreserved(string instruction, string diagnostic)
    {
        var text = Stylesheet.Replace("<xsl:value-of select=\"concat($prefix, /Input/Value)\"/>", instruction, StringComparison.Ordinal);
        var settings = new Dictionary<string, string> { ["xsltText"] = text };
        Assert.Contains(diagnostic, Assert.Throws<ArgumentException>(() => Preview("xslt-render", settings)).Message);
        Assert.Equal(text, settings["xsltText"]);
        Assert.Single(settings);
    }

    [Fact]
    public void PreviewRejectsPathsReferencesExternalXmlAndPluginRenderers()
    {
        Assert.Contains("does not read", Assert.Throws<ArgumentException>(() => Preview("xslt-render", new() { ["xsltPath"] = @"C:\not-read.xslt" })).Message);
        Assert.Contains("never resolves", Assert.Throws<ArgumentException>(() => Preview("xslt-render", new() { ["xsltText"] = "{{secret:map}}" })).Message);
        Assert.Throws<ArgumentException>(() => Preview("xslt-render", new() { ["xsltText"] = "<!DOCTYPE x SYSTEM 'file:///not-read'><x/>" }));
        Assert.Throws<ArgumentException>(() => Preview("xslt-render", new() { ["xsltText"] = Stylesheet.Replace("concat($prefix, /Input/Value)", "document('file:///not-read')", StringComparison.Ordinal) }));
        Assert.Throws<ArgumentException>(() => XmlMapWorkspacePreview.Evaluate(new("xslt-render", XsltSettings(), "<!DOCTYPE x SYSTEM 'file:///not-read'><x/>"), TestContext.Current.CancellationToken));
        Assert.Throws<ArgumentException>(() => Preview("plugin-renderer", []));
        Assert.Throws<ArgumentException>(() => Preview("render-pipeline", new() { ["stagesJson"] = "[]" }));
        var invalidExpected = Preview("xslt-render", XsltSettings(), "not XML");
        Assert.False(invalidExpected.MatchesExpected);
        Assert.True(invalidExpected.ComparisonDiagnostics!.ActualFormatValid);
        Assert.False(invalidExpected.ComparisonDiagnostics.ExpectedFormatValid);
        Assert.Contains("Expected output is not valid XML", invalidExpected.ComparisonDiagnostics.Diagnostic, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => Preview("xslt-render", new() { ["xsltText"] = Stylesheet, ["parametersJson"] = "[]" }));
    }

    [Fact]
    public void BillingStyleNamespaceAndRelativePaths_AreSupportedWithoutTouchingDestinations()
    {
        const string stylesheet = """
            <xsl:stylesheet version="1.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform" xmlns:b="urn:billing" exclude-result-prefixes="b">
              <xsl:output method="xml" omit-xml-declaration="yes"/>
              <xsl:template match="/b:Billing"><DemoBillingSummary>
                <CaseId><xsl:value-of select="Details/CaseId"/></CaseId>
                <RequestedTransport><xsl:value-of select="ConfigurationInfo/TransportType"/></RequestedTransport>
                <Note>Demo only: local output.</Note>
              </DemoBillingSummary></xsl:template>
            </xsl:stylesheet>
            """;
        var result = XmlMapWorkspacePreview.Evaluate(new("xslt-render", new() { ["xsltText"] = stylesheet },
            "<b:Billing xmlns:b='urn:billing'><Details><CaseId>demo-42</CaseId></Details><ConfigurationInfo><TransportType>SFTP</TransportType></ConfigurationInfo></b:Billing>",
            "<DemoBillingSummary><CaseId>demo-42</CaseId><RequestedTransport>SFTP</RequestedTransport><Note>Demo only: local output.</Note></DemoBillingSummary>"), TestContext.Current.CancellationToken);
        Assert.True(result.MatchesExpected);
        Assert.Contains("demo-42", result.OutputXml);
        Assert.Contains("SFTP", result.OutputXml);
    }

    [Fact]
    public void EscapedXsltAttributeBraces_AreNotMistakenForConfigReferences()
    {
        var stylesheet = Stylesheet.Replace("<Result>", "<Result marker='{{literal}}'>", StringComparison.Ordinal);
        Assert.True(Preview("xslt-render", new() { ["xsltText"] = stylesheet }, "<Result marker='{literal}'><Value>42</Value></Result>").MatchesExpected);
    }

    [Fact]
    public void NativeXmlPreview_EnforcesOutputLimitDuringGenerationWithoutChangingProductionLimit()
    {
        const string map = """{"version":1,"targetRoot":"Result","fields":[{"sourcePath":"/Input","targetPath":"Value"}]}""";
        var settings = new Dictionary<string, string> { ["mappingJson"] = map };
        var engine = new XmlMappingEngine(map);
        var overhead = engine.Transform("<Input>a</Input>", TestContext.Current.CancellationToken).Length - 1;
        var exact = "<Input>" + new string('a', 1_000_000 - overhead) + "</Input>";
        var tooLarge = "<Input>" + new string('a', 1_000_001 - overhead) + "</Input>";
        var preview = XmlMapWorkspacePreview.Evaluate(new("xml-mapping-render", settings, exact), TestContext.Current.CancellationToken);
        Assert.Equal(1_000_000, preview.OutputXml.Length);
        Assert.Equal(engine.Transform(exact, TestContext.Current.CancellationToken), preview.OutputXml);
        Assert.Equal(1_000_001, engine.Transform(tooLarge, TestContext.Current.CancellationToken).Length);
        var error = Assert.Throws<ArgumentException>(() => XmlMapWorkspacePreview.Evaluate(new("xml-mapping-render", settings, tooLarge), TestContext.Current.CancellationToken));
        Assert.Contains("output exceeds 1,000,000 characters", error.Message);
        var stages = JsonSerializer.Serialize(new[] { new RenderPipelineStage("xml-mapping-render", settings) }, Options);
        var pipeline = new Dictionary<string, string> { ["stagesJson"] = stages };
        var choices = JsonSerializer.Serialize(new[] { new RenderDispatchCase { Value = "map", Module = "render-pipeline", Settings = pipeline } }, Options);
        var dispatch = new Dictionary<string, string> { ["metadataKey"] = "map", ["casesJson"] = choices };
        var nested = XmlMapWorkspacePreview.Evaluate(new("render-dispatch", dispatch, exact, SelectionValue: "map"), TestContext.Current.CancellationToken);
        Assert.Equal(preview.OutputXml, nested.OutputXml);
        var nestedError = Assert.Throws<ArgumentException>(() => XmlMapWorkspacePreview.Evaluate(new("render-dispatch", dispatch, tooLarge, SelectionValue: "map"), TestContext.Current.CancellationToken));
        Assert.Contains("Pipeline stage 1", nestedError.Message);
        Assert.Contains("output exceeds 1,000,000 characters", nestedError.Message);
        Assert.Equal(map, settings["mappingJson"]);
        Assert.Throws<ArgumentOutOfRangeException>(() => engine.Transform("<Input/>", 0, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void OutputAndInputAreBounded_AndCancellationIsObserved()
    {
        var text = Stylesheet.Replace("<xsl:value-of select=\"concat($prefix, /Input/Value)\"/>", "<xsl:value-of select='/Input/Value'/><xsl:value-of select='/Input/Value'/>", StringComparison.Ordinal);
        var settings = new Dictionary<string, string> { ["xsltText"] = text };
        var sample = "<Input><Value>" + new string('a', 600_000) + "</Value></Input>";
        Assert.Contains("output exceeds", Assert.Throws<ArgumentException>(() => XmlMapWorkspacePreview.Evaluate(new("xslt-render", settings, sample), TestContext.Current.CancellationToken)).Message);
        Assert.Throws<ArgumentException>(() => XmlMapWorkspacePreview.Evaluate(new("xslt-render", settings, new string('a', 1_000_001)), TestContext.Current.CancellationToken));
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => XmlMapWorkspacePreview.Evaluate(new("xslt-render", settings, Sample), cancelled.Token));
    }
}
