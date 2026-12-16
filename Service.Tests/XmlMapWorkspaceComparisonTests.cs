using Service.Mapping;
using Service.Models;

namespace Service.Tests;

public sealed class XmlMapWorkspaceComparisonTests
{
    private const string Input = "<Input/>";

    [Fact]
    public void TextOutputMethod_ComparesExactlyWithoutParsingXmlLookingText()
    {
        const string stylesheet = """
            <xsl:stylesheet version="1.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform">
              <xsl:output method="text"/>
              <xsl:template match="/"><xsl:text>&lt;broken&gt;</xsl:text></xsl:template>
            </xsl:stylesheet>
            """;

        var preview = Preview(stylesheet, "<broken>");

        Assert.Equal("<broken>", preview.OutputXml);
        Assert.True(preview.MatchesExpected);
        Assert.Equal("Text", preview.ComparisonDiagnostics!.ActualFormat);
        Assert.True(preview.ComparisonDiagnostics.ActualFormatValid);
        Assert.True(preview.ComparisonDiagnostics.ExpectedFormatValid);
        Assert.True(preview.ComparisonDiagnostics.FormatsMatch);
    }

    [Fact]
    public void HtmlOutputMethod_ComparesExactlyWithoutParsingHtmlAsXml()
    {
        const string stylesheet = """
            <xsl:stylesheet version="1.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform">
              <xsl:output method="html"/>
              <xsl:template match="/"><html><body><br/></body></html></xsl:template>
            </xsl:stylesheet>
            """;
        var firstPreview = Preview(stylesheet);
        var preview = Preview(stylesheet, firstPreview.OutputXml);

        Assert.Equal("HTML", preview.ComparisonDiagnostics!.ActualFormat);
        Assert.Contains("<br>", preview.OutputXml, StringComparison.OrdinalIgnoreCase);
        Assert.True(preview.MatchesExpected);
        Assert.True(preview.ComparisonDiagnostics.ActualFormatValid);
        Assert.True(preview.ComparisonDiagnostics.ExpectedFormatValid);
    }

    [Fact]
    public void XmlOutputMethod_IgnoresPrefixesAttributeOrderAndElementOnlyIndentation_ButPreservesChildOrder()
    {
        const string stylesheet = """
            <xsl:stylesheet version="1.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform">
              <xsl:output method="xml" omit-xml-declaration="yes"/>
              <xsl:template match="/">
                <p:Root xmlns:p="urn:test" first="1" second="2"><p:A/><p:B/></p:Root>
              </xsl:template>
            </xsl:stylesheet>
            """;
        const string equivalent = "<?xml version='1.0'?><q:Root second='2' xmlns:q='urn:test' first='1'>\n <q:A/>\n <q:B/>\n</q:Root>";
        const string reordered = "<q:Root xmlns:q='urn:test' first='1' second='2'><q:B/><q:A/></q:Root>";

        var match = Preview(stylesheet, equivalent);
        var mismatch = Preview(stylesheet, reordered);

        Assert.True(match.MatchesExpected);
        Assert.Equal("XML", match.ComparisonDiagnostics!.ActualFormat);
        Assert.False(mismatch.MatchesExpected);
        Assert.Equal("XML structures differ.", mismatch.ComparisonDiagnostics!.Diagnostic);
    }

    [Fact]
    public void XmlSpacePreserveKeepsWhitespaceSignificant()
    {
        const string stylesheet = """
            <xsl:stylesheet version="1.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform">
              <xsl:output method="xml" omit-xml-declaration="yes"/>
              <xsl:template match="/"><Root xml:space="preserve"><Value><xsl:text> </xsl:text></Value></Root></xsl:template>
            </xsl:stylesheet>
            """;

        var preview = Preview(stylesheet, "<Root xml:space='preserve'><Value/></Root>");

        Assert.False(preview.MatchesExpected);
        Assert.True(preview.ComparisonDiagnostics!.ActualFormatValid);
        Assert.True(preview.ComparisonDiagnostics.ExpectedFormatValid);
    }

    [Fact]
    public void InvalidXmlExpectedFixtureReturnsExplicitValidationDiagnostics()
    {
        const string stylesheet = """
            <xsl:stylesheet version="1.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform">
              <xsl:output method="xml"/>
              <xsl:template match="/"><Root/></xsl:template>
            </xsl:stylesheet>
            """;

        var preview = Preview(stylesheet, "<not-closed>");

        Assert.False(preview.MatchesExpected);
        Assert.True(preview.ComparisonDiagnostics!.ActualFormatValid);
        Assert.False(preview.ComparisonDiagnostics.ExpectedFormatValid);
        Assert.Contains("Expected output is not valid XML", preview.ComparisonDiagnostics.Diagnostic);
    }

    [Fact]
    public void AutoDetectComparisonIsConservativeAndExactText()
    {
        var comparison = MappingOutputComparison.Compare("<unclosed>", "AutoDetect", "<unclosed>", "AutoDetect",
            TestContext.Current.CancellationToken);

        Assert.True(comparison.Matches);
        Assert.Equal("AutoDetect", comparison.ActualFormat);
        Assert.True(comparison.ActualFormatValid);
    }

    [Theory]
    [InlineData("text/html", "HTML")]
    [InlineData("application/xhtml+xml; charset=utf-8", "HTML")]
    [InlineData("application/example+xml", "XML")]
    [InlineData("application/octet-stream", "Unknown")]
    [InlineData(null, "Unknown")]
    [InlineData("", "Unknown")]
    [InlineData("not a media type", "Unknown")]
    public void ContentTypeClassificationRecognizesHtmlBeforeGenericXml(string? contentType, string expectedFormat)
    {
        Assert.Equal(expectedFormat, MappingOutputComparison.FormatFromContentType(contentType));
    }

    private static XmlMapWorkspaceResponse Preview(string stylesheet, string? expected = null)
        => XmlMapWorkspacePreview.Evaluate(new XmlMapWorkspaceRequest(
            "xslt-render", new Dictionary<string, string> { ["xsltText"] = stylesheet }, Input, expected),
            TestContext.Current.CancellationToken);
}
