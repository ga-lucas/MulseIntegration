using System.Xml.Linq;
using Mulse.CompatibilityPack;
using Service.Mapping;

namespace Service.Tests;

public sealed class XsltStructuralInsertionTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string Source = """
        <?xml version='1.0'?>
        <xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform' xmlns:o='urn:out' exclude-result-prefixes='o'>
          <xsl:output method='xml' omit-xml-declaration='yes'/>
          <!-- keep --><?keep context?>
          <xsl:template match='/'><Result xml:space='preserve'>prefix<![CDATA[<raw>]]><xsl:for-each select='/Input/Item'><xsl:if test='Value'><o:Entry><Value><xsl:value-of select='Value'/></Value></o:Entry></xsl:if></xsl:for-each> suffix</Result></xsl:template>
        </xsl:stylesheet>
        """;

    [Fact]
    public async Task Append_PreservesSourceAndRuntimeContextAndReopens()
    {
        var analysis = XsltStructuralInsertion.Analyze(Source, Token);
        var parent = Assert.Single(analysis.Parents, item => item.Name == XName.Get("Entry", "urn:out"));
        var proposed = analysis.Append(Source, parent.Handle, "o:New", false, Token);
        var expected = XDocument.Parse(Source, LoadOptions.PreserveWhitespace);
        expected.Descendants(XName.Get("Entry", "urn:out")).Single().Add(new XElement(XName.Get("New", "urn:out")));
        var actual = XDocument.Parse(proposed, LoadOptions.PreserveWhitespace);
        Assert.True(XNode.DeepEquals(expected, actual), proposed);
        Assert.Equal(expected.Declaration!.Version, actual.Declaration!.Version);
        Assert.Contains("<?keep context?>", proposed);
        Assert.Contains("<!-- keep -->", proposed);
        Assert.Contains("<![CDATA[<raw>]]>", proposed);
        Assert.Single(XsltStructuralInsertion.Analyze(proposed, Token).Parents, item => item.Name == XName.Get("New", "urn:out"));
        Assert.Equal(Source, XsltVisualProposalTests.Analyze(Source).ProposedXslt);

        foreach (var sample in new[] { "<Input/>", "<Input><Item><Value>first</Value></Item><Item/><Item><Value>second</Value></Item></Input>" })
        {
            var before = XDocument.Parse(await Render(Source, sample), LoadOptions.PreserveWhitespace);
            var after = XDocument.Parse(await Render(proposed, sample), LoadOptions.PreserveWhitespace);
            foreach (var entry in before.Descendants(XName.Get("Entry", "urn:out"))) entry.Add(new XElement(XName.Get("New", "urn:out")));
            Assert.True(XNode.DeepEquals(before, after), after.ToString(SaveOptions.DisableFormatting));
        }
    }

    [Fact]
    public void DuplicateParentNames_TargetOnlyTheSelectedAnalysisHandle()
    {
        var source = Source.Replace("<Value><xsl:value-of select='Value'/></Value>", "<Value id='first'>A&#xD;B</Value><Value id='second'/>", StringComparison.Ordinal);
        var analysis = XsltStructuralInsertion.Analyze(source, Token);
        var values = analysis.Parents.Where(item => item.Name == "Value").ToArray();
        Assert.Equal(2, values.Length);
        var firstProposal = analysis.Append(source, values[0].Handle, "Added", false, Token);
        var secondProposal = analysis.Append(source, values[1].Handle, "Added", false, Token);
        var first = XDocument.Parse(firstProposal, LoadOptions.PreserveWhitespace).Descendants("Value").ToArray();
        var second = XDocument.Parse(secondProposal, LoadOptions.PreserveWhitespace).Descendants("Value").ToArray();
        Assert.Equal("A\rB", first[0].Value);
        Assert.Equal("A\rB", second[0].Value);
        Assert.Single(first[0].Elements("Added"));
        Assert.Empty(first[1].Elements());
        Assert.Empty(second[0].Elements());
        Assert.Single(second[1].Elements("Added"));
        Assert.Equal(source, XsltVisualProposalTests.Analyze(source).ProposedXslt);
    }

    [Fact]
    public void Handles_AreAnalysisLocalAndBoundToExactSource()
    {
        var first = XsltStructuralInsertion.Analyze(Source, Token);
        var second = XsltStructuralInsertion.Analyze(Source, Token);
        var parent = Assert.Single(first.Parents, item => item.Name == "Result");
        Assert.Throws<ArgumentException>(() => second.Append(Source, parent.Handle, "New", false, Token));
        Assert.Throws<ArgumentException>(() => first.Append(Source + " ", parent.Handle, "New", false, Token));
        Assert.Throws<ArgumentException>(() => first.Append(Source, Guid.Empty, "New", false, Token));
        var proposal = first.Append(Source, parent.Handle, "New", false, Token);
        Assert.Throws<ArgumentException>(() => first.Append(proposal, parent.Handle, "Another", false, Token));
        Assert.Equal(Source, XsltVisualProposalTests.Analyze(Source).ProposedXslt);
    }

    [Theory]
    [InlineData("")]
    [InlineData("bad name")]
    [InlineData("a:b:c")]
    [InlineData("unknown:Name")]
    [InlineData("xsl:value-of")]
    [InlineData("xml:space")]
    [InlineData("xmlns:bad")]
    public void InvalidNames_RejectWithoutAProposal(string name)
    {
        var analysis = XsltStructuralInsertion.Analyze(Source, Token);
        var parent = Assert.Single(analysis.Parents, item => item.Name == "Result");
        Assert.Throws<ArgumentException>(() => analysis.Append(Source, parent.Handle, name, false, Token));
        Assert.Equal(Source, XsltVisualProposalTests.Analyze(Source).ProposedXslt);
    }

    [Fact]
    public void UnsupportedSourceAndTargetSchema_FailClosed()
    {
        var unsupported = Source.Replace("<Value><xsl:value-of select='Value'/></Value>", "<xsl:copy-of select='.'/>", StringComparison.Ordinal);
        Assert.Contains("fully supported", Assert.Throws<ArgumentException>(() => XsltStructuralInsertion.Analyze(unsupported, Token)).Message);
        var analysis = XsltStructuralInsertion.Analyze(Source, Token);
        var parent = Assert.Single(analysis.Parents, item => item.Name == "Result");
        Assert.Contains("target schema", Assert.Throws<ArgumentException>(() => analysis.Append(Source, parent.Handle, "New", true, Token)).Message);
    }

    [Theory]
    [InlineData("<Root>text<Child/></Root>", "")]
    [InlineData("<Root><xsl:if test='/Input'><Child/></xsl:if></Root>", "")]
    [InlineData("<Root><Child/></Root>", "<xsl:output method='text'/>")]
    [InlineData("<html><Child/></html>", "")]
    public void StaticRootOnly_RejectsUnsupportedOutputContexts(string root, string output)
    {
        var source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'>" + output + "<xsl:template match='/'>" + root + "</xsl:template></xsl:stylesheet>";
        var analysis = XsltStructuralInsertion.Analyze(source, Token);
        var parent = analysis.Parents.First();
        Assert.Throws<ArgumentException>(() => analysis.AppendToStaticRoot(source, parent.Handle, "Added", Token));
    }

    [Fact]
    public void StaticRootOnly_RejectsInputElementTemplate()
    {
        var source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/Input'><Root/></xsl:template></xsl:stylesheet>";
        var analysis = XsltStructuralInsertion.Analyze(source, Token);
        var parent = Assert.Single(analysis.Parents);
        Assert.Throws<ArgumentException>(() => analysis.AppendToStaticRoot(source, parent.Handle, "Added", Token));
    }

    [Fact]
    public void DefaultNamespace_IsInheritedWithoutAddingADeclaration()
    {
        var source = Source.Replace("<Result xml:space='preserve'>", "<Result xmlns='urn:default' xml:space='preserve'>", StringComparison.Ordinal);
        var analysis = XsltStructuralInsertion.Analyze(source, Token);
        var parent = Assert.Single(analysis.Parents, item => item.Name == XName.Get("Result", "urn:default"));
        var result = XDocument.Parse(analysis.Append(source, parent.Handle, "Added", false, Token), LoadOptions.PreserveWhitespace);
        var child = result.Descendants(XName.Get("Added", "urn:default")).Single();
        Assert.Empty(child.Attributes());
    }

    [Fact]
    public void ResultingDocumentLimitsAndCancellation_AreEnforced()
    {
        var source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'><Root>" + string.Concat(Enumerable.Repeat("<A/>", 2045)) + "</Root></xsl:template></xsl:stylesheet>";
        var analysis = XsltStructuralInsertion.Analyze(source, Token);
        var parent = Assert.Single(analysis.Parents, item => item.Name == "Root");
        Assert.Throws<ArgumentException>(() => analysis.Append(source, parent.Handle, "Overflow", false, Token));
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Token);
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => analysis.Append(source, parent.Handle, "New", false, cancelled.Token));
        Assert.Throws<OperationCanceledException>(() => XsltStructuralInsertion.Analyze(source, cancelled.Token));
    }

    private static async Task<string> Render(string stylesheet, string sample)
    {
        var batch = new IntegrationBatch([new("input.xml", BinaryData.FromString(sample), "application/xml", new Dictionary<string, string>())]);
        var output = await new XsltRenderModule().RenderAsync(new("test", "insertion", DateTimeOffset.UtcNow), batch,
            new() { Module = "xslt-render", Settings = new() { ["xsltText"] = stylesheet } }, Token);
        return Assert.Single(output.Payloads).GetText();
    }
}
