using System.Xml.Xsl;
using Mulse.CompatibilityPack;
using Mulse.Modules;
using Service.Mapping;

namespace Service.Tests;

public sealed class XsltRuntimeCompatibilityTests
{
    private const string Prefix = "<xsl:stylesheet xmlns:xsl='http://www.w3.org/1999/XSL/Transform' ";
    private const string Body = "<xsl:output omit-xml-declaration='yes'/><xsl:template match='/'><result><xsl:value-of select='/input/value'/></result></xsl:template></xsl:stylesheet>";

    [Fact]
    public async Task ProductionAndWorkspace_ExecuteSupportedXslt10()
    {
        var stylesheet = Prefix + "version='1.0'>" + Body;
        Assert.Equal("<result>42</result>", await RunRuntime(stylesheet));
        Assert.Equal("<result>42</result>", Preview(stylesheet));
    }

    [Theory]
    [InlineData("2.0")]
    [InlineData("3.0")]
    public async Task HigherVersionDeclaration_IsNotEvidenceOfLaterXsltSupport(string version)
    {
        var stylesheet = Prefix + $"version='{version}'>" + Body;
        Assert.Equal("<result>42</result>", await RunRuntime(stylesheet));
        var error = Assert.Throws<ArgumentException>(() => Preview(stylesheet));
        Assert.Contains("XSLT 1.0", error.Message, StringComparison.Ordinal);
        var usesXslt2Function = stylesheet.Replace("/input/value", "upper-case(/input/value)", StringComparison.Ordinal);
        await Assert.ThrowsAnyAsync<XsltException>(() => RunRuntime(usesXslt2Function));
    }

    [Theory]
    [InlineData("include")]
    [InlineData("import")]
    public async Task BothPathsRejectExternalStylesheetResolution(string element)
    {
        var stylesheet = Prefix + "version='1.0'><xsl:" + element + " href='file:///not-read.xslt'/>" + Body;
        await Assert.ThrowsAnyAsync<XsltException>(() => RunRuntime(stylesheet));
        var error = Assert.Throws<ArgumentException>(() => Preview(stylesheet));
        Assert.Contains(element, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BothPathsRejectDocumentFunction()
    {
        var stylesheet = Prefix + "version='1.0'>" + Body.Replace("/input/value", "document(&quot;file:///not-read.xml&quot;)", StringComparison.Ordinal);
        await Assert.ThrowsAnyAsync<XsltException>(() => RunRuntime(stylesheet));
        Assert.Throws<ArgumentException>(() => Preview(stylesheet));
    }

    [Fact]
    public async Task BothPathsRejectScriptBlocks()
    {
        var stylesheet = Prefix + "version='1.0'><msxsl:script xmlns:msxsl='urn:schemas-microsoft-com:xslt'/>" + Body;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => RunRuntime(stylesheet));
        Assert.Contains("msxsl:script", error.Message, StringComparison.Ordinal);
        Assert.Contains("script", Assert.Throws<ArgumentException>(() => Preview(stylesheet)).Message, StringComparison.Ordinal);
    }

    private static string Preview(string stylesheet) => XmlMapWorkspacePreview.Evaluate(
        new("xslt-render", new() { ["xsltText"] = stylesheet }, "<input><value>42</value></input>"), TestContext.Current.CancellationToken).OutputXml;

    private static async Task<string> RunRuntime(string stylesheet)
    {
        var result = await new XsltRenderModule().RenderAsync(new("test", "xslt-contract", DateTimeOffset.UtcNow),
            new([new("input.xml", BinaryData.FromString("<input><value>42</value></input>"), "application/xml", new Dictionary<string, string>())]),
            new() { Module = "xslt-render", Settings = new() { ["xsltText"] = stylesheet } }, TestContext.Current.CancellationToken);
        return Assert.Single(result.Payloads).GetText();
    }
}
