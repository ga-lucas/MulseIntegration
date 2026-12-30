using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Mulse.CompatibilityPack;
using Mulse.Modules;
using Mulse.Modules.Abstractions;
using Mulse.Modules.Execution;
using Service.Mapping;

namespace Service.Tests;

public sealed class MappingRuntimePreviewOutputMethodTests
{
    [Theory]
    [InlineData("<xsl:output method='xml'/>", "XML")]
    [InlineData("<xsl:output method='text'/>", "Text")]
    [InlineData("<xsl:output method='html'/>", "HTML")]
    [InlineData("", "AutoDetect")]
    public void StandaloneOutputInspectorReportsCompiledMethod(string output, string expected)
    {
        var stylesheet = $"<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'>{output}<xsl:template match='/'><Result/></xsl:template></xsl:stylesheet>";
        Assert.Equal(expected, XsltOutputFormatInspector.Inspect(stylesheet));
    }

    [Fact]
    public void StandaloneOutputInspectorRejectsInvalidStylesheetsAndDtds()
    {
        Assert.Throws<ArgumentException>(() => XsltOutputFormatInspector.Inspect(""));
        Assert.Throws<ArgumentException>(() => XsltOutputFormatInspector.Inspect("<broken>"));
        const string dtd = "<!DOCTYPE xsl:stylesheet [<!ENTITY x 'value'>]><xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'>&x;</xsl:template></xsl:stylesheet>";
        Assert.Throws<ArgumentException>(() => XsltOutputFormatInspector.Inspect(dtd));
    }

    [Fact]
    public async Task DispatchComparisonUsesTextOutputMethodWithoutChangingRuntimeContentType()
    {
        const string stylesheet = """
            <xsl:stylesheet version="1.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform">
              <xsl:output method="text"/>
              <xsl:template match="/"><xsl:text>&lt;not-closed&gt;</xsl:text></xsl:template>
            </xsl:stylesheet>
            """;
        var preview = await PreviewAsync(stylesheet, "<not-closed>", expectedContentType: null);

        var output = Assert.Single(preview.Outputs);
        Assert.Equal("application/xml", output.ContentType);
        Assert.Equal("Xslt", output.Metadata["renderedFormat"]);
        Assert.True(preview.MatchesExpected);
        var comparison = Assert.Single(preview.ComparisonDiagnostics!.Outputs);
        Assert.Equal("Text", comparison.ActualFormat);
        Assert.True(comparison.ActualFormatValid);
        Assert.True(comparison.ExpectedFormatValid);
    }

    [Fact]
    public async Task DispatchComparisonUsesHtmlOutputMethodAndCanRejectDeclaredXmlFixtureFormat()
    {
        const string stylesheet = """
            <xsl:stylesheet version="1.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform">
              <xsl:output method="html"/>
              <xsl:template match="/"><html><body><br/></body></html></xsl:template>
            </xsl:stylesheet>
            """;
        var firstRun = await PreviewAsync(stylesheet, expected: null, expectedContentType: null);
        var html = Assert.Single(firstRun.Outputs).Content;
        var match = await PreviewAsync(stylesheet, html, expectedContentType: null);
        var formatMismatch = await PreviewAsync(stylesheet, html, expectedContentType: "application/xml");

        Assert.Equal("application/xml", Assert.Single(match.Outputs).ContentType);
        Assert.Contains("<br>", html, StringComparison.OrdinalIgnoreCase);
        Assert.True(match.MatchesExpected);
        var comparison = Assert.Single(match.ComparisonDiagnostics!.Outputs);
        Assert.Equal("HTML", comparison.ActualFormat);
        Assert.True(comparison.ActualFormatValid);
        Assert.False(formatMismatch.MatchesExpected);
        var mismatch = Assert.Single(formatMismatch.ComparisonDiagnostics!.Outputs);
        Assert.Equal("HTML", mismatch.ActualFormat);
        Assert.Equal("XML", mismatch.ExpectedFormat);
        Assert.False(mismatch.FormatsMatch);
    }

    private static async Task<MappingRuntimePreviewResponse> PreviewAsync(
        string stylesheet, string? expected, string? expectedContentType)
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var caseSettings = new Dictionary<string, string>
        {
            ["xsltText"] = stylesheet,
            ["outputExtension"] = ".xml"
        };
        var cases = JsonSerializer.Serialize(new[]
        {
            new { value = "A", module = "xslt-render", settings = caseSettings }
        }, options);
        var request = new MappingRuntimePreviewRequest(1, "render-dispatch", "Synthetic",
            new Dictionary<string, string> { ["metadataKey"] = "map", ["casesJson"] = cases },
            [new("sample.xml", "<Input/>", "application/xml", new(StringComparer.OrdinalIgnoreCase) { ["map"] = "A" })],
            expected is null ? null : [expected],
            ExpectedOutputContentTypes: expected is null || expectedContentType is null ? null : [expectedContentType]);

        using var services = new ServiceCollection()
            .AddSingleton<IRenderModuleInvoker>(new XsltRenderInvoker())
            .BuildServiceProvider();
        return await MappingRuntimePreview.EvaluateAsync(request, services, TestContext.Current.CancellationToken);
    }

    private sealed class XsltRenderInvoker : IRenderModuleInvoker
    {
        private readonly XsltRenderModule _module = new();

        public Task<IntegrationBatch> RenderAsync(string moduleId, FlowExecutionContext context, IntegrationBatch batch,
            IReadOnlyDictionary<string, string> settings, CancellationToken cancellationToken)
            => _module.RenderAsync(context, batch,
                new ModuleStepDefinition { Module = moduleId, Settings = settings.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase) },
                cancellationToken);
    }
}
