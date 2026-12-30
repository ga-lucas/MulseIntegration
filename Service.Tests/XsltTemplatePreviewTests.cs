using System.Text.Json;
using Mulse.CompatibilityPack;
using Mulse.Modules.Mapping;
using Service.Mapping;
using Service.Models;

namespace Service.Tests;

public sealed class XsltTemplatePreviewTests
{
    private const string Input = "<Items><Item group='B' id='2'>two</Item><Item group='A' id='3'>three</Item><Item group='A' id='1'>one</Item></Items>";
    private const string TemplateMap = """
        <xsl:stylesheet version="1.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform" xmlns:n="urn:names" exclude-result-prefixes="n">
          <xsl:output omit-xml-declaration="yes"/>
          <xsl:key name="group" match="Item" use="@group"/>
          <xsl:attribute-set name="flags"><xsl:attribute name="source">sample</xsl:attribute></xsl:attribute-set>
          <xsl:template match="/">
            <Groups xsl:use-attribute-sets="flags">
              <xsl:apply-templates select="/Items/Item[generate-id()=generate-id(key('group', @group)[1])]" mode="groups">
                <xsl:sort select="@group"/>
                <xsl:with-param name="prefix" select="'id:'"/>
              </xsl:apply-templates>
            </Groups>
          </xsl:template>
          <xsl:template match="Item" mode="groups">
            <xsl:param name="prefix">default</xsl:param>
            <Group name="{@group}">
              <xsl:for-each select="key('group', @group)">
                <xsl:sort select="@id" data-type="number"/>
                <xsl:call-template name="n:label"><xsl:with-param name="prefix" select="$prefix"/></xsl:call-template>
              </xsl:for-each>
            </Group>
          </xsl:template>
          <xsl:template name="n:label">
            <xsl:param name="prefix"><xsl:text>fallback:</xsl:text></xsl:param>
            <Value><xsl:attribute name="id"><xsl:value-of select="concat($prefix,@id)"/></xsl:attribute><xsl:number/><xsl:text>:</xsl:text><xsl:value-of select="."/></Value>
          </xsl:template>
        </xsl:stylesheet>
        """;
    private const string Countdown = """
        <xsl:stylesheet version="1.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform">
          <xsl:output omit-xml-declaration="yes"/>
          <xsl:template match="/"><Result><xsl:call-template name="count"><xsl:with-param name="n" select="5"/></xsl:call-template></Result></xsl:template>
          <xsl:template name="count">
            <xsl:param name="n"/>
            <xsl:if test="$n &gt; 0"><Value><xsl:value-of select="$n"/></Value><xsl:call-template name="count"><xsl:with-param name="n" select="$n - 1"/></xsl:call-template></xsl:if>
          </xsl:template>
        </xsl:stylesheet>
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TemplatesModesKeysGroupingSortAndParameters_MatchRuntimeAndPreserveSource(bool dispatch)
    {
        var settings = new Dictionary<string, string> { ["xsltText"] = TemplateMap };
        var module = "xslt-render";
        if (dispatch)
        {
            module = "render-dispatch";
            settings = new() { ["metadataKey"] = "MapName", ["casesJson"] = JsonSerializer.Serialize(new[]
            {
                new RenderDispatchCase { Value = "grouped", Module = "xslt-render", Settings = settings }
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web)) };
        }
        var original = JsonSerializer.Serialize(settings);
        var preview = XmlMapWorkspacePreview.Evaluate(new(module, settings, Input, SelectionValue: dispatch ? "grouped" : null), TestContext.Current.CancellationToken);
        Assert.Equal(await Runtime(TemplateMap, Input), preview.OutputXml);
        Assert.Equal("<Groups source=\"sample\"><Group name=\"A\"><Value id=\"id:1\">3:one</Value><Value id=\"id:3\">2:three</Value></Group><Group name=\"B\"><Value id=\"id:2\">1:two</Value></Group></Groups>", preview.OutputXml);
        Assert.Equal(TemplateMap, preview.Xslt);
        Assert.DoesNotContain("xslt-preview-budget", preview.OutputXml);
        Assert.DoesNotContain("mulsePreview", preview.OutputXml);
        Assert.Equal(original, JsonSerializer.Serialize(settings));
    }

    [Theory]
    [InlineData("xslt-render")]
    [InlineData("render-pipeline")]
    [InlineData("render-dispatch")]
    public void InlineParametersSurviveStandalonePipelineAndDispatch(string module)
    {
        const string stylesheet = """
            <xsl:stylesheet version="1.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform">
              <xsl:output omit-xml-declaration="yes"/><xsl:param name="label"/><xsl:param name="number"/>
              <xsl:template match="/"><Result><xsl:value-of select="$label"/><xsl:value-of select="$number"/></Result></xsl:template>
            </xsl:stylesheet>
            """;
        var inline = new Dictionary<string, string> { ["xsltText"] = stylesheet, ["parametersJson"] = "{\"label\":\"id:\",\"number\":42}" };
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var settings = module switch
        {
            "render-pipeline" => new Dictionary<string, string> { ["stagesJson"] = JsonSerializer.Serialize(new[] { new RenderPipelineStage("xslt-render", inline) }, options) },
            "render-dispatch" => new Dictionary<string, string> { ["metadataKey"] = "MapName", ["casesJson"] = JsonSerializer.Serialize(new[] { new RenderDispatchCase { Value = "selected", Module = "xslt-render", Settings = inline } }, options) },
            _ => inline
        };
        var original = JsonSerializer.Serialize(settings);
        var result = XmlMapWorkspacePreview.Evaluate(new(module, settings, "<Input/>", SelectionValue: module == "render-dispatch" ? "selected" : null), TestContext.Current.CancellationToken);
        Assert.Equal("<Result>id:42</Result>", result.OutputXml);
        Assert.Equal(stylesheet, module == "render-pipeline" ? Assert.Single(result.Stages!).Xslt : result.Xslt);
        Assert.Equal(original, JsonSerializer.Serialize(settings));
    }

    [Fact]
    public async Task FiniteRecursiveNamedTemplates_MatchRuntime()
    {
        var preview = Preview(Countdown, "<Input/>");
        Assert.Equal(await Runtime(Countdown, "<Input/>"), preview.OutputXml);
        Assert.Equal("<Result><Value>5</Value><Value>4</Value><Value>3</Value><Value>2</Value><Value>1</Value></Result>", preview.OutputXml);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" mode='copy'")]
    public async Task IdentityTemplates_KeepAttributesWhitespaceAndModeSemantics(string mode)
    {
        var stylesheet = $$"""
            <xsl:stylesheet version="1.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform">
              <xsl:output omit-xml-declaration="yes"/>
              <xsl:template match="/"><xsl:apply-templates select="node()"{{mode}}/></xsl:template>
              <xsl:template match="@*|node()"{{mode}}><xsl:copy><xsl:apply-templates select="@*|node()"{{mode}}/></xsl:copy></xsl:template>
            </xsl:stylesheet>
            """;
        const string input = "<Root xmlns='urn:test' a='b'>before <Child xml:space='preserve'>  content  </Child> after<!--keep--><?pi data?></Root>";
        Assert.Equal(await Runtime(stylesheet, input), Preview(stylesheet, input).OutputXml);
    }

    [Fact]
    public async Task BuiltInTemplatesAndDefaultParameterContent_KeepRuntimeSemantics()
    {
        const string stylesheet = """
            <xsl:stylesheet version="1.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform">
              <xsl:output method="text"/>
              <xsl:template match="/"><xsl:call-template name="label"/><xsl:apply-templates select="/Items" mode="unspecified"/></xsl:template>
              <xsl:template name="label"><xsl:param name="prefix"><xsl:call-template name="default"/></xsl:param><xsl:value-of select="$prefix"/></xsl:template>
              <xsl:template name="default"><xsl:text>default:</xsl:text></xsl:template>
            </xsl:stylesheet>
            """;
        Assert.Equal("default:twothreeone", Preview(stylesheet, Input).OutputXml);
        Assert.Equal(await Runtime(stylesheet, Input), Preview(stylesheet, Input).OutputXml);
    }

    [Theory]
    [InlineData(63, false)]
    [InlineData(64, true)]
    public void TemplateCallDepth_EnforcesExactBoundary(int countdown, bool rejected)
    {
        var stylesheet = Countdown.Replace("select=\"5\"", $"select=\"{countdown}\"", StringComparison.Ordinal);
        if (rejected)
            Assert.Contains("64 nested template calls", Assert.Throws<ArgumentException>(() => Preview(stylesheet, "<Input/>")).Message);
        else
            Assert.Equal(countdown, System.Xml.Linq.XDocument.Parse(Preview(stylesheet, "<Input/>").OutputXml).Root!.Elements().Count());
    }

    [Theory]
    [InlineData("<xsl:call-template name='again'/>", "<xsl:template name='again'><xsl:call-template name='again'/></xsl:template>")]
    [InlineData("<xsl:apply-templates select='.'/>", "")]
    [InlineData("<xsl:call-template name='again'/>", "<xsl:template name='again'><xsl:param name='p'><xsl:call-template name='again'/></xsl:param><xsl:value-of select='$p'/></xsl:template>")]
    public void NonTerminatingCallsDispatchAndDefaultParameters_FailExplicitlyWithoutPartialResult(string entry, string template)
    {
        var stylesheet = $"<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'><Partial/>{entry}</xsl:template>{template}</xsl:stylesheet>";
        var settings = new Dictionary<string, string> { ["xsltText"] = stylesheet };
        var error = Assert.Throws<ArgumentException>(() => XmlMapWorkspacePreview.Evaluate(new("xslt-render", settings, "<Input/>"), TestContext.Current.CancellationToken));
        Assert.Contains("64 nested template calls", error.Message);
        Assert.Equal(stylesheet, settings["xsltText"]);
        Assert.Single(settings);
    }

    [Theory]
    [InlineData(9999, false)]
    [InlineData(10000, true)]
    public void WorkBudget_CountsIterationsEvenWhenTheyWriteNothing(int iterations, bool rejected)
    {
        const string stylesheet = """
            <xsl:stylesheet version="1.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform">
              <xsl:output omit-xml-declaration="yes"/>
              <xsl:template match="/"><Result/><xsl:for-each select="/Input/Item"><xsl:if test="false()"><Never/></xsl:if></xsl:for-each></xsl:template>
            </xsl:stylesheet>
            """;
        var input = "<Input>" + string.Concat(Enumerable.Repeat("<Item/>", iterations)) + "</Input>";
        if (rejected)
            Assert.Contains("10,000 execution checkpoints", Assert.Throws<ArgumentException>(() => Preview(stylesheet, input)).Message);
        else
            Assert.Equal("<Result />", Preview(stylesheet, input).OutputXml);
    }

    [Theory]
    [InlineData(128, false)]
    [InlineData(129, true)]
    public void XmlNesting_EnforcesBoundaryForBuiltInTemplateTraversal(int depth, bool rejected)
    {
        const string stylesheet = """
            <xsl:stylesheet version="1.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform"><xsl:output method="text"/>
              <xsl:template match="/"><xsl:apply-templates/></xsl:template>
            </xsl:stylesheet>
            """;
        var input = string.Concat(Enumerable.Repeat("<Item>", depth)) + "value" + string.Concat(Enumerable.Repeat("</Item>", depth));
        if (rejected)
            Assert.Contains("128 nested elements", Assert.Throws<ArgumentException>(() => Preview(stylesheet, input)).Message);
        else
            Assert.Equal("value", Preview(stylesheet, input).OutputXml);
    }

    private static XmlMapWorkspaceResponse Preview(string stylesheet, string sample) => XmlMapWorkspacePreview.Evaluate(
        new("xslt-render", new() { ["xsltText"] = stylesheet }, sample), TestContext.Current.CancellationToken);
    private static async Task<string> Runtime(string stylesheet, string sample)
    {
        var module = new XsltRenderModule();
        var output = await module.RenderAsync(new("synthetic", "template-preview", DateTimeOffset.UtcNow),
            new([new("sample.xml", BinaryData.FromString(sample), "application/xml", new Dictionary<string, string>())]),
            new() { Module = "xslt-render", Settings = new() { ["xsltText"] = stylesheet } }, TestContext.Current.CancellationToken);
        return Assert.Single(output.Payloads).GetText();
    }
}
