using System.Xml.Linq;
using Mulse.CompatibilityPack;
using Mulse.Modules.Abstractions;
using Service.Mapping;
using Service.Models;

namespace Service.Tests;

public sealed class XsltVisualProposalTests
{
    internal const string Billing = """
        <?xml version='1.0'?>
        <xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform' xmlns:b='urn:billing' exclude-result-prefixes='b'>
          <xsl:output method='xml' omit-xml-declaration='yes' indent='no'/>
          <!-- keep the original mapping context -->
          <xsl:template match='/b:Billing'><Summary category='demo'><Case><xsl:value-of select='b:Details/b:CaseId'/></Case><Note>A &amp; B</Note></Summary></xsl:template>
        </xsl:stylesheet>
        """;
    internal static XsltVisualProposalResponse Analyze(string source, params XsltVisualEdit[] edits)
        => XsltVisualProposal.Analyze(new(source, edits), TestContext.Current.CancellationToken);
    internal static string Preview(string source, string sample)
        => XmlMapWorkspacePreview.Evaluate(new("xslt-render", new() { ["xsltText"] = source }, sample), TestContext.Current.CancellationToken).OutputXml;

    [Fact]
    public void NoOp_PreservesExactLexicalSourceAndReturnsLineAwareFields()
    {
        var result = Analyze(Billing);
        Assert.Equal("FullySupported", result.Classification);
        Assert.Empty(result.Diagnostics);
        Assert.Equal(Billing, result.ProposedXslt);
        Assert.All(result.Outline, node => Assert.True(node.Line > 0));
        Assert.Contains(result.Outline, node => node.Label == "Output Summary" && node.Depth == 2);
        Assert.Contains(result.Fields, field => field.Value == "b:Details/b:CaseId");
        Assert.Equal(Billing, Analyze(Billing, result.Fields.Select(field => new XsltVisualEdit(field.Id, field.Value)).ToArray()).ProposedXslt);
    }

    [Theory]
    [InlineData("DEMO-1001", "CASE-1001", "DemoNorth", "FILE")]
    [InlineData("DEMO-1002", "CASE-1002", "DemoSouth", "SFTP")]
    public void BillingShapedMap_VisualProposalChangesOnlyReviewedField(string caseId, string caseNumber, string group, string transport)
    {
        const string source = """
            <xsl:stylesheet version="1.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform" xmlns:b="http://Shs.SpaceTrax2.Interfaces.Core.Schemas.Services.Billing.CommonBilling" exclude-result-prefixes="b">
              <xsl:output method="xml" indent="yes" omit-xml-declaration="yes" />
              <xsl:template match="/b:Billing"><DemoBillingSummary>
                <CaseId><xsl:value-of select="Details/CaseId" /></CaseId>
                <Group><xsl:value-of select="ConfigurationInfo/GroupID" /></Group>
                <RequestedTransport><xsl:value-of select="ConfigurationInfo/TransportType" /></RequestedTransport>
                <Note>Local demo only.</Note>
              </DemoBillingSummary></xsl:template>
            </xsl:stylesheet>
            """;
        var sample = $"<b:Billing xmlns:b='http://Shs.SpaceTrax2.Interfaces.Core.Schemas.Services.Billing.CommonBilling'><ConfigurationInfo><GroupID>{group}</GroupID><TransportType>{transport}</TransportType></ConfigurationInfo><Details><CaseId>{caseId}</CaseId><CaseNumber>{caseNumber}</CaseNumber></Details></b:Billing>";
        var analysis = Analyze(source);
        Assert.Equal("FullySupported", analysis.Classification);
        Assert.Equal(source, analysis.ProposedXslt);
        var field = Assert.Single(analysis.Fields, item => item.Value == "Details/CaseId");
        var proposed = Analyze(source, new XsltVisualEdit(field.Id, "Details/CaseNumber")).ProposedXslt!;
        var before = XDocument.Parse(Preview(source, sample));
        var after = XDocument.Parse(Preview(proposed, sample));
        Assert.Equal(caseId, before.Root!.Element("CaseId")!.Value);
        Assert.Equal(caseNumber, after.Root!.Element("CaseId")!.Value);
        before.Root.Element("CaseId")!.Value = caseNumber;
        Assert.True(XNode.DeepEquals(before, after));
    }

    [Fact]
    public void ManualConnection_UsesSelectedEmptyLeafAndExistingNamespaceContext()
    {
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform' xmlns:i='urn:input' exclude-result-prefixes='i'><xsl:output omit-xml-declaration='yes'/><xsl:template match='/'><Result><!--keep--><Value/><Value/><Other>unchanged</Other></Result></xsl:template></xsl:stylesheet>";
        var analysis = Analyze(source);
        var targets = analysis.Fields.Where(field => field.CanConnect).ToArray();
        Assert.Equal(2, targets.Length);
        Assert.Equal(source, analysis.ProposedXslt);
        var proposal = XsltVisualProposal.Analyze(new(source, Connection: new(targets[1].Id, "/i:Input/i:Value")), TestContext.Current.CancellationToken).ProposedXslt!;
        Assert.Contains("<!--keep-->", proposal);
        var output = XDocument.Parse(Preview(proposal, "<Input xmlns='urn:input'><Value>first</Value><Value>second</Value></Input>"));
        Assert.Equal(new[] { "", "first" }, output.Root!.Elements("Value").Select(element => element.Value));
        Assert.Equal("unchanged", output.Root.Element("Other")!.Value);
        Assert.Equal("", XDocument.Parse(Preview(proposal, "<Input xmlns='urn:input'/>" )).Root!.Elements("Value").Last().Value);
        Assert.Equal("FullySupported", Analyze(proposal).Classification);
    }

    [Fact]
    public void ManualConnection_LocalNamespacesAreValidatedAndDoNotLeakToOutput()
    {
        var source = Wrap("<Result xmlns:src1='urn:other'><Value/></Result>");
        var field = Assert.Single(Analyze(source).Fields, item => item.CanConnect);
        var namespaces = new Dictionary<string, string> { ["src2"] = "urn:input" };
        var proposal = XsltVisualProposal.Analyze(new(source, Connection: new(field.Id, "/src2:Input/src2:Value", namespaces)), TestContext.Current.CancellationToken).ProposedXslt!;
        var output = Preview(proposal, "<Input xmlns='urn:input'><Value>mapped</Value></Input>");
        Assert.Equal("mapped", XDocument.Parse(output).Root!.Element("Value")!.Value);
        Assert.DoesNotContain("urn:input", output, StringComparison.Ordinal);
        Assert.Equal("FullySupported", Analyze(proposal).Classification);
        Assert.Throws<ArgumentException>(() => XsltVisualProposal.Analyze(new(source, Connection: new(field.Id, "/src1:Input", new Dictionary<string, string> { ["src1"] = "urn:input" })), TestContext.Current.CancellationToken));
        Assert.Throws<ArgumentException>(() => XsltVisualProposal.Analyze(new(source, Connection: new(field.Id, "/Input", namespaces)), TestContext.Current.CancellationToken));
        Assert.Throws<ArgumentException>(() => XsltVisualProposal.Analyze(new(source, Connection: new(field.Id, "/xml:Input", new Dictionary<string, string> { ["xml"] = "urn:input" })), TestContext.Current.CancellationToken));
        Assert.Equal(source, Analyze(source).ProposedXslt);
    }

    [Fact]
    public async Task ManualConnection_InRepeatAndConditionUsesProductionRendererContext()
    {
        var source = Wrap("<Result><xsl:for-each select='/Input/Item'><xsl:if test='@enabled'><Value/></xsl:if></xsl:for-each><Other>keep</Other></Result>");
        var field = Assert.Single(Analyze(source).Fields, item => item.CanConnect);
        var proposal = XsltVisualProposal.Analyze(new(source, Connection: new(field.Id, "Name")), TestContext.Current.CancellationToken).ProposedXslt!;
        var batch = new IntegrationBatch([new("input.xml", BinaryData.FromString("<Input><Item enabled='yes'><Name>A</Name><Name>B</Name></Item><Item/><Item enabled='yes'/></Input>"), "application/xml", new Dictionary<string, string>())]);
        var output = await new XsltRenderModule().RenderAsync(new("test", "manual-connection", DateTimeOffset.UtcNow), batch,
            new() { Module = "xslt-render", Settings = new() { ["xsltText"] = proposal } }, TestContext.Current.CancellationToken);
        var xml = XDocument.Parse(Assert.Single(output.Payloads).GetText());
        Assert.Equal(new[] { "A", "" }, xml.Root!.Elements("Value").Select(element => element.Value));
        Assert.Equal("keep", xml.Root.Element("Other")!.Value);
    }

    [Fact]
    public async Task AttributeConnection_PreservesRepeatContextNamespacesAndExistingChildren()
    {
        var source = Wrap("<Result xmlns:o='urn:out'><xsl:for-each select='/Input/Item'><Row o:code='' keep='literal'><Child>keep</Child></Row></xsl:for-each></Result>");
        var field = Assert.Single(Analyze(source).Fields, item => item.Label == "Output attribute Row/@{urn:out}code");
        Assert.True(field.CanConnect);
        var namespaces = new Dictionary<string, string> { ["src"] = "urn:input" };
        var proposed = XsltVisualProposal.Analyze(new(source, Connection: new(field.Id, "src:Name", namespaces)), TestContext.Current.CancellationToken).ProposedXslt!;
        var analysis = Analyze(proposed);
        Assert.Equal("FullySupported", analysis.Classification);
        var connected = Assert.Single(analysis.Fields, item => item.Label == "Source attribute path Row/@{urn:out}code");
        Assert.Equal("src:Name", connected.Value);
        Assert.Equal("none", connected.Transform);
        var batch = new IntegrationBatch([new("input.xml", BinaryData.FromString("<Input><Item><Name xmlns='urn:input'>first</Name><Name xmlns='urn:input'>ignored</Name></Item><Item/></Input>"), "application/xml", new Dictionary<string, string>())]);
        var rendered = await new XsltRenderModule().RenderAsync(new("test", "attribute-connection", DateTimeOffset.UtcNow), batch,
            new() { Module = "xslt-render", Settings = new() { ["xsltText"] = proposed } }, TestContext.Current.CancellationToken);
        var text = Assert.Single(rendered.Payloads).GetText();
        var rows = XDocument.Parse(text).Root!.Elements("Row").ToArray();
        Assert.Equal(new[] { "first", "" }, rows.Select(row => (string?)row.Attribute(XName.Get("code", "urn:out"))));
        Assert.All(rows, row => { Assert.Equal("literal", (string?)row.Attribute("keep")); Assert.Equal("keep", row.Element("Child")!.Value); });
        Assert.DoesNotContain("urn:input", text, StringComparison.Ordinal);
        var transformed = XsltVisualProposal.Analyze(new(proposed, Transform: new(connected.Id, "upper-ascii")), TestContext.Current.CancellationToken).ProposedXslt!;
        Assert.Equal("FIRST", (string?)XDocument.Parse(Preview(transformed, "<Input><Item><Name xmlns='urn:input'>first</Name></Item></Input>")).Root!.Element("Row")!.Attribute(XName.Get("code", "urn:out")));
    }

    [Fact]
    public void AttributeConnection_LeavesEmptyElementTextConnectableAndRejectsReplacingLiterals()
    {
        var source = Wrap("<Result><Value code='' fixed='keep'/></Result>");
        var analysis = Analyze(source);
        var attribute = Assert.Single(analysis.Fields, item => item.Label == "Output attribute Value/@code");
        var fixedAttribute = Assert.Single(analysis.Fields, item => item.Label == "Output attribute Value/@fixed");
        Assert.False(fixedAttribute.CanConnect);
        Assert.Throws<ArgumentException>(() => XsltVisualProposal.Analyze(new(source, Connection: new(fixedAttribute.Id, "/Input/Code")), TestContext.Current.CancellationToken));
        var withAttribute = XsltVisualProposal.Analyze(new(source, Connection: new(attribute.Id, "/Input/Code")), TestContext.Current.CancellationToken).ProposedXslt!;
        var body = Assert.Single(Analyze(withAttribute).Fields, item => item.Label == "Text in Value");
        Assert.True(body.CanConnect);
        var withBody = XsltVisualProposal.Analyze(new(withAttribute, Connection: new(body.Id, "/Input/Text")), TestContext.Current.CancellationToken).ProposedXslt!;
        var result = XDocument.Parse(Preview(withBody, "<Input><Code>A</Code><Text>B</Text></Input>")).Root!.Element("Value")!;
        Assert.Equal("A", (string?)result.Attribute("code"));
        Assert.Equal("keep", (string?)result.Attribute("fixed"));
        Assert.Equal("B", result.Value);
        var reopened = Analyze(withBody);
        Assert.Equal("FullySupported", reopened.Classification);
        var attributePath = Assert.Single(reopened.Fields, item => item.Label == "Source attribute path Value/@code");
        var edited = Analyze(withBody, new XsltVisualEdit(attributePath.Id, "/Input/Other")).ProposedXslt!;
        Assert.Equal("C", (string?)XDocument.Parse(Preview(edited, "<Input><Code>A</Code><Text>B</Text><Other>C</Other></Input>")).Root!.Element("Value")!.Attribute("code"));
    }

    [Fact]
    public void AttributeRemoval_OnlyRemovesTheSelectedLiteralOrConnectedAttribute()
    {
        var source = Wrap("<Result><xsl:for-each select='/Input/Item'><Row code='' keep='literal'><Value><xsl:value-of select='Name'/></Value></Row></xsl:for-each></Result>");
        var analysis = Analyze(source);
        var empty = Assert.Single(analysis.Fields, item => item.Label == "Output attribute Row/@code");
        var literal = Assert.Single(analysis.Fields, item => item.Label == "Output attribute Row/@keep");
        var withoutLiteral = XsltVisualProposal.Analyze(new(source, RemoveAttributeId: literal.Id), TestContext.Current.CancellationToken).ProposedXslt!;
        var input = "<Input><Item><Name>A</Name></Item><Item><Name>B</Name></Item></Input>";
        var expected = XDocument.Parse(Preview(source, input));
        foreach (var row in expected.Root!.Elements("Row")) row.Attribute("keep")!.Remove();
        Assert.True(XNode.DeepEquals(expected, XDocument.Parse(Preview(withoutLiteral, input))));
        var connected = XsltVisualProposal.Analyze(new(source, Connection: new(empty.Id, "Name")), TestContext.Current.CancellationToken).ProposedXslt!;
        var connectedField = Assert.Single(Analyze(connected).Fields, item => item.Label == "Source attribute path Row/@code");
        var removed = XsltVisualProposal.Analyze(new(connected, RemoveAttributeId: connectedField.Id), TestContext.Current.CancellationToken).ProposedXslt!;
        var expectedConnected = XDocument.Parse(Preview(connected, input));
        foreach (var row in expectedConnected.Root!.Elements("Row")) row.Attribute("code")!.Remove();
        Assert.True(XNode.DeepEquals(expectedConnected, XDocument.Parse(Preview(removed, input))));
        Assert.Equal("FullySupported", Analyze(removed).Classification);
        var value = Assert.Single(analysis.Fields, item => item.Label == "Source value path");
        Assert.Throws<ArgumentException>(() => XsltVisualProposal.Analyze(new(source, RemoveAttributeId: value.Id), TestContext.Current.CancellationToken));
        Assert.Throws<ArgumentException>(() => XsltVisualProposal.Analyze(new(source, RemoveAttributeId: "missing"), TestContext.Current.CancellationToken));
        Assert.Throws<ArgumentException>(() => XsltVisualProposal.Analyze(new(source, [new(literal.Id, "changed")], RemoveAttributeId: literal.Id), TestContext.Current.CancellationToken));
        Assert.Equal(source, Analyze(source).ProposedXslt);
    }

    [Fact]
    public void AttributeRemoval_PreservesNamespacedSiblingsAndRejectsAnnotations()
    {
        var source = Wrap("<Result xmlns:o='urn:out'><Row o:code='' o:keep='yes'><Child/></Row></Result>");
        var field = Assert.Single(Analyze(source).Fields, item => item.Label == "Output attribute Row/@{urn:out}code");
        var connected = XsltVisualProposal.Analyze(new(source, Connection: new(field.Id, "/Input/Code")), TestContext.Current.CancellationToken).ProposedXslt!;
        var connectedField = Assert.Single(Analyze(connected).Fields, item => item.Label == "Source attribute path Row/@{urn:out}code");
        var removed = XsltVisualProposal.Analyze(new(connected, RemoveAttributeId: connectedField.Id), TestContext.Current.CancellationToken).ProposedXslt!;
        var row = XDocument.Parse(Preview(removed, "<Input><Code>A</Code></Input>")).Root!.Element("Row")!;
        Assert.Null(row.Attribute(XName.Get("code", "urn:out")));
        Assert.Equal("yes", (string?)row.Attribute(XName.Get("keep", "urn:out")));
        Assert.NotNull(row.Element("Child"));
        var annotated = Wrap("<Result><xsl:attribute name='code'><xsl:value-of select='/Input'><!--keep--></xsl:value-of></xsl:attribute></Result>");
        var annotatedField = Assert.Single(Analyze(annotated).Fields, item => item.Label == "Source attribute path Result/@code");
        Assert.Throws<ArgumentException>(() => XsltVisualProposal.Analyze(new(annotated, RemoveAttributeId: annotatedField.Id), TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("<Result><xsl:attribute name='{Name}'><xsl:value-of select='/Input'/></xsl:attribute></Result>")]
    [InlineData("<Result><xsl:attribute name='code'>literal</xsl:attribute></Result>")]
    [InlineData("<Result><Child/><xsl:attribute name='code'><xsl:value-of select='/Input'/></xsl:attribute></Result>")]
    [InlineData("<Result code='literal'><xsl:attribute name='code'><xsl:value-of select='/Input'/></xsl:attribute></Result>")]
    [InlineData("<Result><xsl:attribute name='code'><xsl:value-of select='/Input'/></xsl:attribute><xsl:attribute name='code'><xsl:value-of select='/Input'/></xsl:attribute></Result>")]
    [InlineData("<Result xmlns:a='urn:o' xmlns:b='urn:o'><xsl:attribute name='a:code'><xsl:value-of select='/Input'/></xsl:attribute><xsl:attribute name='b:code'><xsl:value-of select='/Input'/></xsl:attribute></Result>")]
    [InlineData("<Result><xsl:if test='/Input'><xsl:attribute name='code'><xsl:value-of select='/Input'/></xsl:attribute></xsl:if></Result>")]
    [InlineData("<Result><xsl:attribute name='xml:space'><xsl:value-of select='/Input'/></xsl:attribute></Result>")]
    [InlineData("<Result code='{/Input}'/>")]
    public void AttributeConnection_UnsupportedFormsRemainReadOnly(string output)
    {
        var source = Wrap(output);
        var analysis = Analyze(source);
        Assert.NotEqual("FullySupported", analysis.Classification);
        Assert.Throws<ArgumentException>(() => XsltVisualProposal.Analyze(new(source, Connection: new("0", "/Input")), TestContext.Current.CancellationToken));
        Assert.Throws<ArgumentException>(() => XsltVisualProposal.Analyze(new(source, RemoveAttributeId: "0"), TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("//Value")]
    [InlineData("/Input/Value[1]")]
    [InlineData("concat('a','b')")]
    [InlineData("/unknown:Input")]
    public void ManualConnection_RejectsUnsupportedOrUnboundPaths(string path)
    {
        var source = Wrap("<Result><Value/></Result>");
        var field = Assert.Single(Analyze(source).Fields, field => field.CanConnect);
        Assert.Throws<ArgumentException>(() => XsltVisualProposal.Analyze(new(source, Connection: new(field.Id, path)), TestContext.Current.CancellationToken));
        Assert.Equal(source, Analyze(source).ProposedXslt);
    }

    [Fact]
    public void ManualConnection_RejectsNonemptyUnknownAndCombinedEdits()
    {
        var source = Wrap("<Result><Empty/><Text>keep</Text><Whitespace> </Whitespace><!--comment--></Result>");
        var fields = Analyze(source).Fields;
        var empty = Assert.Single(fields, field => field.CanConnect);
        var text = Assert.Single(fields, field => field.Value == "keep");
        foreach (var id in new[] { text.Id, "missing" })
            Assert.Throws<ArgumentException>(() => XsltVisualProposal.Analyze(new(source, Connection: new(id, "/Input")), TestContext.Current.CancellationToken));
        Assert.Throws<ArgumentException>(() => XsltVisualProposal.Analyze(new(source, [new(text.Id, "changed")], new(empty.Id, "/Input")), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void OutlineAssociatesFieldsWithExactNodesEvenWhenAllShareOneLine()
    {
        var source = Wrap("<Result category='old'><A><xsl:value-of select='/Input/A'/></A><B><xsl:value-of select='/Input/B'/></B><Note>text</Note></Result>");
        var result = Analyze(source);
        var attribute = Assert.Single(result.Fields, field => field.Value == "old");
        var first = Assert.Single(result.Fields, field => field.Value == "/Input/A");
        var second = Assert.Single(result.Fields, field => field.Value == "/Input/B");
        var text = Assert.Single(result.Fields, field => field.Value == "text");
        Assert.Equal("Output Result", result.Outline[attribute.NodeIndex].Label);
        Assert.Equal("xsl:value-of", result.Outline[first.NodeIndex].Label);
        Assert.Equal("xsl:value-of", result.Outline[second.NodeIndex].Label);
        Assert.NotEqual(first.NodeIndex, second.NodeIndex);
        Assert.Equal("Output Note", result.Outline[text.NodeIndex].Label);
        Assert.All(result.Fields, field => Assert.InRange(field.NodeIndex, 0, result.Outline.Count - 1));
        var proposed = Analyze(source, new XsltVisualEdit(second.Id, "/Input/C")).ProposedXslt!;
        Assert.Equal("<Result category=\"old\"><A>first</A><B>third</B><Note>text</Note></Result>", Preview(proposed, "<Input><A>first</A><B>second</B><C>third</C></Input>"));
    }

    [Fact]
    public void NodeEdits_PreserveNamespacesCommentsWhitespaceAndUnselectedContent()
    {
        var result = Analyze(Billing);
        var field = Assert.Single(result.Fields, field => field.Value == "A & B");
        var proposed = Analyze(Billing, new XsltVisualEdit(field.Id, "Changed & <literal>")).ProposedXslt!;
        Assert.Contains("keep the original mapping context", proposed);
        var expected = XDocument.Parse(Billing, LoadOptions.PreserveWhitespace);
        expected.Descendants("Note").Single().Value = "Changed & <literal>";
        var actual = XDocument.Parse(proposed, LoadOptions.PreserveWhitespace);
        Assert.True(XNode.DeepEquals(expected, actual));
        Assert.Equal(expected.Declaration!.Version, actual.Declaration!.Version);
        Assert.Equal(expected.Declaration.Encoding, actual.Declaration.Encoding);
        Assert.Contains("<Note>Changed &amp; &lt;literal&gt;</Note>", Preview(proposed, "<b:Billing xmlns:b='urn:billing'><b:Details><b:CaseId>42</b:CaseId></b:Details></b:Billing>"));
    }

    [Theory]
    [InlineData("<b:Billing xmlns:b='urn:billing'/>", "")]
    [InlineData("<b:Billing xmlns:b='urn:billing'><b:Details><b:CaseId>first</b:CaseId><b:CaseId>second</b:CaseId></b:Details></b:Billing>", "first")]
    public void Proposal_UsesOriginalXsltMissingAndRepeatedValueSemantics(string sample, string value)
    {
        var fields = Analyze(Billing).Fields;
        var category = Assert.Single(fields, field => field.Value == "demo");
        var proposed = Analyze(Billing, new XsltVisualEdit(category.Id, "reviewed")).ProposedXslt!;
        var originalOutput = XDocument.Parse(Preview(Billing, sample));
        var proposedOutput = XDocument.Parse(Preview(proposed, sample));
        Assert.Equal(value, proposedOutput.Root!.Element("Case")!.Value);
        originalOutput.Root!.SetAttributeValue("category", "reviewed");
        Assert.True(XNode.DeepEquals(originalOutput, proposedOutput));
    }

    [Fact]
    public void SupportedControlFlow_PreservesChooseRepeatsWhitespaceAndOutputDirectives()
    {
        var source = Wrap("<Result><xsl:for-each select='/Input/Item'><xsl:if test=\"@enabled = 'yes'\"><xsl:choose><xsl:when test='Value &gt; 2'><xsl:text> high </xsl:text></xsl:when><xsl:otherwise><xsl:value-of select='Value'/></xsl:otherwise></xsl:choose></xsl:if></xsl:for-each></Result>");
        var result = Analyze(source);
        Assert.Equal("FullySupported", result.Classification);
        Assert.Contains(result.Fields, field => field.Label == "Repeat source path");
        var constant = Assert.Single(result.Fields, field => field.Value == " high ");
        var proposal = Analyze(source, new XsltVisualEdit(constant.Id, " large ")).ProposedXslt!;
        Assert.Equal("<Result> large 2</Result>", Preview(proposal, "<Input><Item enabled='yes'><Value>3</Value></Item><Item enabled='yes'><Value>2</Value></Item><Item enabled='no'><Value>7</Value></Item></Input>"));
    }

    [Theory]
    [InlineData("none", "  a\tB é  ")]
    [InlineData("normalize-space", "a B é")]
    [InlineData("upper-ascii", "  A\tB é  ")]
    [InlineData("lower-ascii", "  a\tb é  ")]
    public async Task StringTransform_UsesNativeFirstMatchAndRepeatContext(string operation, string expected)
    {
        var source = Wrap("<Result><xsl:for-each select='/i:Input/i:Item'><Value><xsl:value-of select='i:Name'/></Value></xsl:for-each></Result>")
            .Replace("xmlns:xsl=", "xmlns:i='urn:input' exclude-result-prefixes='i' xmlns:xsl=", StringComparison.Ordinal);
        var field = Assert.Single(Analyze(source).Fields, item => item.Label == "Source value path");
        var proposed = XsltVisualProposal.Analyze(new(source, Transform: new(field.Id, operation)), TestContext.Current.CancellationToken).ProposedXslt!;
        if (operation == "none") Assert.Equal(source, proposed);
        var reopened = Assert.Single(Analyze(proposed).Fields, item => item.Label == "Source value path");
        Assert.Equal(operation, reopened.Transform);
        Assert.Equal("i:Name", reopened.Value);
        var batch = new IntegrationBatch([new("input.xml", BinaryData.FromString("<Input xmlns='urn:input'><Item><Name>  a&#9;B é  </Name><Name>ignored</Name></Item><Item/></Input>"), "application/xml", new Dictionary<string, string>())]);
        var output = await new XsltRenderModule().RenderAsync(new("test", "string-transform", DateTimeOffset.UtcNow), batch,
            new() { Module = "xslt-render", Settings = new() { ["xsltText"] = proposed } }, TestContext.Current.CancellationToken);
        Assert.Equal(new[] { expected, "" }, XDocument.Parse(Assert.Single(output.Payloads).GetText()).Root!.Elements("Value").Select(item => item.Value));
    }

    [Fact]
    public void StringTransform_ChangingPathReplacingAndRemovingPreservesSupportedOperations()
    {
        var field = Assert.Single(Analyze(Billing).Fields, item => item.Label == "Source value path");
        var upper = XsltVisualProposal.Analyze(new(Billing, Transform: new(field.Id, "upper-ascii")), TestContext.Current.CancellationToken).ProposedXslt!;
        var upperField = Assert.Single(Analyze(upper).Fields, item => item.Label == "Source value path");
        Assert.Equal(upper, XsltVisualProposal.Analyze(new(upper, Transform: new(upperField.Id, "upper-ascii")), TestContext.Current.CancellationToken).ProposedXslt);
        Assert.Equal(upper, Analyze(upper, new XsltVisualEdit(upperField.Id, upperField.Value)).ProposedXslt);
        var changed = Analyze(upper, new XsltVisualEdit(upperField.Id, "b:Details/b:Other")).ProposedXslt!;
        Assert.Equal("upper-ascii", Assert.Single(Analyze(changed).Fields, item => item.Label == "Source value path").Transform);
        Assert.Equal("XYZ é", XDocument.Parse(Preview(changed, "<b:Billing xmlns:b='urn:billing'><b:Details><b:Other>xyz é</b:Other></b:Details></b:Billing>")).Root!.Element("Case")!.Value);
        var lower = XsltVisualProposal.Analyze(new(upper, Transform: new(upperField.Id, "lower-ascii")), TestContext.Current.CancellationToken).ProposedXslt!;
        Assert.Equal("lower-ascii", Assert.Single(Analyze(lower).Fields, item => item.Label == "Source value path").Transform);
        var plain = XsltVisualProposal.Analyze(new(upper, Transform: new(upperField.Id, "none")), TestContext.Current.CancellationToken).ProposedXslt!;
        Assert.Equal("none", Assert.Single(Analyze(plain).Fields, item => item.Label == "Source value path").Transform);
    }

    [Fact]
    public void StringTransform_RejectsInvalidAndCombinedRequests()
    {
        var fields = Analyze(Billing).Fields;
        var source = Assert.Single(fields, item => item.Label == "Source value path");
        var constant = Assert.Single(fields, item => item.Value == "demo");
        Assert.Throws<ArgumentException>(() => XsltVisualProposal.Analyze(new(Billing, Transform: new("missing", "none")), TestContext.Current.CancellationToken));
        Assert.Throws<ArgumentException>(() => XsltVisualProposal.Analyze(new(Billing, Transform: new(constant.Id, "none")), TestContext.Current.CancellationToken));
        Assert.Throws<ArgumentException>(() => XsltVisualProposal.Analyze(new(Billing, Transform: new(source.Id, "trim")), TestContext.Current.CancellationToken));
        Assert.Throws<ArgumentException>(() => XsltVisualProposal.Analyze(new(Billing, [new(constant.Id, "changed")], Transform: new(source.Id, "none")), TestContext.Current.CancellationToken));
        Assert.Throws<ArgumentException>(() => XsltVisualProposal.Analyze(new(Billing, Connection: new(source.Id, "/Input"), Transform: new(source.Id, "none")), TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("<xsl:value-of select='normalize-space( /Input/A )'/>")]
    [InlineData("<xsl:value-of select='/Input/A&#10;'/>")]
    [InlineData("<xsl:value-of select='normalize-space(concat(/Input/A,/Input/B))'/>")]
    [InlineData("<xsl:value-of select=\"translate(/Input/A, 'abc', 'ABC')\"/>")]
    [InlineData("<xsl:value-of select='concat(/Input/A, /Input/B)'/>")]
    [InlineData("<xsl:value-of select='/Input/Item[1]'/>")]
    [InlineData("<xsl:value-of select='//Item'/>")]
    [InlineData("<xsl:apply-templates/>")]
    [InlineData("<xsl:call-template name='other'/>")]
    [InlineData("<Output attr='{/Input/Value}'/>")]
    [InlineData("<xsl:copy-of select='.'/>")]
    public void UnsupportedConstructs_AreReadOnlyNotPartiallyRewritten(string fragment)
    {
        var source = Wrap("<Result>keep</Result>" + fragment);
        var result = Analyze(source);
        Assert.NotEqual("FullySupported", result.Classification);
        Assert.NotEmpty(result.Diagnostics);
        Assert.NotEmpty(result.Outline);
        Assert.Empty(result.Fields);
        Assert.Null(result.ProposedXslt);
        Assert.Null(Analyze(source, Array.Empty<XsltVisualEdit>()).ProposedXslt);
        Assert.Contains("read-only", Assert.Throws<ArgumentException>(() => Analyze(source, new XsltVisualEdit("0", "changed"))).Message);
    }

    [Theory]
    [InlineData("<xsl:include href='file:///not-read.xslt'/>")]
    [InlineData("<xsl:import href='https://invalid.example/not-read.xslt'/>")]
    [InlineData("<xsl:param name='p'/>")]
    [InlineData("<xsl:template name='other'>other</xsl:template>")]
    public void ExternalAndMultiTemplateFeatures_LeaveWholeStylesheetSourceOnly(string declaration)
    {
        var source = Wrap("<Result>keep</Result>").Replace("<xsl:template", declaration + "<xsl:template", StringComparison.Ordinal);
        Assert.Null(Analyze(source).ProposedXslt);
    }

    [Fact]
    public void Edits_RejectInvalidIdsDuplicatesInvalidXPathAndNewUnsupportedSyntax()
    {
        var field = Assert.Single(Analyze(Billing).Fields, field => field.Label == "Source value path");
        Assert.Throws<ArgumentException>(() => Analyze(Billing, new XsltVisualEdit("missing", "value")));
        Assert.Throws<ArgumentException>(() => Analyze(Billing, new XsltVisualEdit(field.Id, "b:A"), new XsltVisualEdit(field.Id, "b:B")));
        Assert.Throws<ArgumentException>(() => Analyze(Billing, new XsltVisualEdit(field.Id, "bad:Unbound")));
        Assert.Throws<ArgumentException>(() => Analyze(Billing, new XsltVisualEdit(field.Id, "document('file.xml')")));
        var category = Assert.Single(Analyze(Billing).Fields, field => field.Value == "demo");
        Assert.Throws<ArgumentException>(() => Analyze(Billing, new XsltVisualEdit(category.Id, "{/Input}")));
        Assert.Throws<ArgumentException>(() => Analyze(Billing, new XsltVisualEdit(category.Id, new string('a', 65_537))));
    }

    [Theory]
    [InlineData("")]
    [InlineData("<broken>")]
    [InlineData("<!DOCTYPE x [<!ENTITY x SYSTEM 'file:///not-read'>]><x>&x;</x>")]
    [InlineData("{{secret:unresolved}}")]
    public void MalformedAndExternalInput_FailsExplicitly(string source) => Assert.Throws<ArgumentException>(() => Analyze(source));

    [Fact]
    public void LimitsAndCancellation_AreEnforced()
    {
        Assert.Throws<ArgumentException>(() => Analyze(new string(' ', 1_000_001)));
        Assert.Throws<ArgumentException>(() => Analyze(Wrap(string.Concat(Enumerable.Repeat("<A/>", 2048)))));
        Assert.Throws<ArgumentException>(() => Analyze(Wrap(string.Concat(Enumerable.Repeat("<A>", 64)) + string.Concat(Enumerable.Repeat("</A>", 64)))));
        Assert.Throws<ArgumentException>(() => Analyze(Wrap(string.Concat(Enumerable.Repeat("<A>text</A>", 513)))));
        Assert.Throws<ArgumentException>(() => Analyze(Billing, Enumerable.Range(0, 513).Select(i => new XsltVisualEdit(i.ToString(), "x")).ToArray()));
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => XsltVisualProposal.Analyze(new(Billing), cancelled.Token));
    }

    [Theory]
    [InlineData("<Text>initial</Text>", "Text in Text")]
    [InlineData("<Text><xsl:text>initial</xsl:text></Text>", "Text in text")]
    [InlineData("<Text><![CDATA[initial]]></Text>", "Text in Text")]
    public async Task ClearedText_RemainsEditableAfterSourceReopenAndExecutesOnProductionRenderer(string fragment, string label)
    {
        var source = Wrap("<Result>" + fragment + "<Unchanged>keep</Unchanged></Result>");
        var field = Assert.Single(Analyze(source).Fields, field => field.Value == "initial");
        var cleared = Analyze(source, new XsltVisualEdit(field.Id, "")).ProposedXslt!;
        var reopened = Analyze(cleared);
        var empty = Assert.Single(reopened.Fields, field => field.Label == label && field.Value == "");
        Assert.Equal(cleared, reopened.ProposedXslt);
        var restored = Analyze(cleared, new XsltVisualEdit(empty.Id, "restored & reviewed")).ProposedXslt!;
        Assert.Equal("FullySupported", Analyze(restored).Classification);
        var runtime = new Mulse.CompatibilityPack.XsltRenderModule();
        async Task<string> Render(string stylesheet)
        {
            var batch = new IntegrationBatch([new("input.xml", BinaryData.FromString("<Input/>"), "application/xml", new Dictionary<string, string>())]);
            var result = await runtime.RenderAsync(new("test", "round-trip", DateTimeOffset.UtcNow), batch,
                new() { Module = "xslt-render", Settings = new() { ["xsltText"] = stylesheet } }, TestContext.Current.CancellationToken);
            return Assert.Single(result.Payloads).GetText();
        }
        var clearedOutput = XDocument.Parse(await Render(cleared));
        var restoredOutput = XDocument.Parse(await Render(restored));
        Assert.Equal("", clearedOutput.Root!.Element("Text")!.Value);
        Assert.Equal("restored & reviewed", restoredOutput.Root!.Element("Text")!.Value);
        Assert.Equal("keep", clearedOutput.Root.Element("Unchanged")!.Value);
        Assert.Equal("keep", restoredOutput.Root.Element("Unchanged")!.Value);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData(" xml:space='preserve'", "  ")]
    public void WhitespaceOnlyLiteral_RetainsXsltSemanticsAndCanBeReopened(string spaceAttribute, string expectedOutput)
    {
        var source = Wrap("<Result><Text" + spaceAttribute + ">initial</Text></Result>");
        var initial = Assert.Single(Analyze(source).Fields, field => field.Value == "initial");
        var proposed = Analyze(source, new XsltVisualEdit(initial.Id, "  ")).ProposedXslt!;
        var reopened = Assert.Single(Analyze(proposed).Fields, field => field.Label == "Text in Text");
        Assert.Equal("  ", reopened.Value);
        Assert.Equal(expectedOutput, XDocument.Parse(Preview(proposed, "<Input/>"), LoadOptions.PreserveWhitespace).Root!.Element("Text")!.Value);
        var restored = Analyze(proposed, new XsltVisualEdit(reopened.Id, "again")).ProposedXslt!;
        Assert.Equal("again", XDocument.Parse(Preview(restored, "<Input/>"), LoadOptions.PreserveWhitespace).Root!.Element("Text")!.Value);
    }

    [Fact]
    public void EmptyTextFields_DoNotReplaceChildrenCommentsOrFormattingWhitespace()
    {
        var source = Wrap("<Result><Empty/><WithComment><!-- keep --></WithComment><WithChild><Child/></WithChild><Space>  </Space><xsl:text/></Result>");
        var analysis = Analyze(source);
        Assert.Equal(source, analysis.ProposedXslt);
        Assert.Equal(new[] { "Text in Empty", "Text in Child", "Text in Space", "Text in text" }, analysis.Fields.Select(field => field.Label));
        Assert.Equal("  ", analysis.Fields[2].Value);
        var proposal = Analyze(source, new XsltVisualEdit(analysis.Fields[0].Id, "new")).ProposedXslt!;
        var document = XDocument.Parse(proposal, LoadOptions.PreserveWhitespace);
        Assert.Equal("new", document.Descendants("Empty").Single().Value);
        Assert.NotNull(document.Descendants("WithComment").Single().Nodes().OfType<XComment>().Single());
        Assert.Equal("  ", document.Descendants("Space").Single().Value);
    }

    [Fact]
    public void EmptyTextFields_AvailableAtTheFieldBudget()
    {
        var leaves = string.Concat(Enumerable.Range(0, 511).Select(index => $"<E{index}/>"));
        var source = Wrap("<Result>" + leaves + "<Value><xsl:value-of select='/Input/A'/></Value></Result>");
        var analysis = Analyze(source);
        Assert.Equal("FullySupported", analysis.Classification);
        Assert.Empty(analysis.Diagnostics);
        Assert.Equal(512, analysis.Fields.Count);
        var empty = Assert.Single(analysis.Fields, field => field.Label == "Text in E0");
        var path = Assert.Single(analysis.Fields, field => field.Value == "/Input/A");
        var proposal = Analyze(source, new XsltVisualEdit(empty.Id, "added"), new XsltVisualEdit(path.Id, "/Input/B")).ProposedXslt!;
        var document = XDocument.Parse(proposal);
        Assert.Equal("added", document.Descendants("E0").Single().Value);
        Assert.Contains("select=\"/Input/B\"", proposal);
    }

    [Fact]
    public void EmptyTextFields_OmittedWithNoticeWhenTheyExceedTheFieldBudget()
    {
        var leaves = string.Concat(Enumerable.Range(0, 512).Select(index => $"<E{index}/>"));
        var source = Wrap("<Result>" + leaves + "<Value><xsl:value-of select='/Input/A'/></Value></Result>");
        var analysis = Analyze(source);
        Assert.Equal("FullySupported", analysis.Classification);
        Assert.Contains(analysis.Diagnostics, notice => notice.Contains("text controls are unavailable", StringComparison.Ordinal));
        var field = Assert.Single(analysis.Fields);
        Assert.Equal("/Input/A", field.Value);
        var proposal = Analyze(source, new XsltVisualEdit(field.Id, "/Input/B")).ProposedXslt!;
        Assert.Contains("<E511", proposal);
        Assert.Contains("select=\"/Input/B\"", proposal);
    }

    [Fact]
    public void AdjacentTextAndAttributeEdits_PreserveUntouchedContentAndExactValues()
    {
        var source = Wrap("<Result category='old'><Text>first<![CDATA[middle]]>last</Text><xsl:text> </xsl:text></Result>");
        var fields = Analyze(source).Fields;
        var category = Assert.Single(fields, field => field.Value == "old");
        var middle = Assert.Single(fields, field => field.Value == "middle");
        var space = Assert.Single(fields, field => field.Value == " ");
        var proposed = Analyze(source, new XsltVisualEdit(category.Id, "tab\tcr\rline\n"), new XsltVisualEdit(middle.Id, "<new & ]]>\r"), new XsltVisualEdit(space.Id, "")).ProposedXslt!;
        var document = XDocument.Parse(proposed, LoadOptions.PreserveWhitespace);
        var result = document.Descendants("Result").Single();
        Assert.Equal("tab\tcr\rline\n", result.Attribute("category")!.Value);
        Assert.Equal("first<new & ]]>\rlast", result.Element("Text")!.Value);
        Assert.Equal("", result.Elements().Single(element => element.Name.LocalName == "text").Value);
        Assert.Equal("FullySupported", Analyze(proposed).Classification);
    }

    [Theory]
    [InlineData(0x0001)]
    [InlineData(0xD800)]
    public void InvalidXmlCharactersInEdit_FailWithoutProposal(int codeUnit)
    {
        var field = Assert.Single(Analyze(Billing).Fields, field => field.Value == "demo");
        var value = new string((char)codeUnit, 1);
        Assert.Throws<ArgumentException>(() => Analyze(Billing, new XsltVisualEdit(field.Id, value)));
        Assert.Equal(Billing, Analyze(Billing).ProposedXslt);
    }

    [Fact]
    public void LongNearMatchXPath_IsExplicitlyReadOnly()
    {
        var invalidPath = string.Concat(Enumerable.Repeat("a/", 1000)) + "!";
        var result = Analyze(Wrap("<Result><xsl:value-of select='" + invalidPath + "'/></Result>"));
        Assert.NotEqual("FullySupported", result.Classification);
        Assert.Null(result.ProposedXslt);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Contains("simple namespace-aware path", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("<Text>A&#xD;B</Text>")]
    [InlineData("<Text><xsl:text>A&#xD;B&#xA;C</xsl:text></Text>")]
    [InlineData("<Text xml:space='preserve'>  spaced\ntext  </Text>")]
    [InlineData("<Text data='A&#xD;B&#x9;C&#xA;D'/>")]
    [InlineData("<Text><![CDATA[raw < & >]]></Text>")]
    [InlineData("<!-- comment --><?kept context?><p:Text xmlns:p='urn:out'>kept</p:Text>")]
    public void UnrelatedEdit_PreservesSignificantXmlContent(string body)
    {
        var source = Wrap("<Result category='demo'>" + body + "</Result>");
        var category = Analyze(source).Fields.Single(field => field.Value == "demo");
        var proposed = Analyze(source, new XsltVisualEdit(category.Id, "reviewed")).ProposedXslt!;
        var expectedSource = XDocument.Parse(source, LoadOptions.PreserveWhitespace);
        expectedSource.Descendants("Result").Single().SetAttributeValue("category", "reviewed");
        Assert.True(XNode.DeepEquals(expectedSource, XDocument.Parse(proposed, LoadOptions.PreserveWhitespace)), proposed);
        Assert.Equal(Preview(source, "<Input/>").Replace("category=\"demo\"", "category=\"reviewed\"", StringComparison.Ordinal), Preview(proposed, "<Input/>"));
    }

    [Theory]
    [InlineData("method='text'", "kept\ntext")]
    [InlineData("method='html'", "<Result category=\"reviewed\">kept\ntext</Result>")]
    [InlineData("method='xml' cdata-section-elements='Result'", "<Result category=\"reviewed\"><![CDATA[kept\ntext]]></Result>")]
    public void UnrelatedEdit_PreservesOutputDirectives(string directive, string expected)
    {
        var source = Wrap("<Result category='demo'>kept&#xA;text</Result>").Replace("omit-xml-declaration='yes'", "omit-xml-declaration='yes' " + directive, StringComparison.Ordinal);
        var category = Analyze(source).Fields.Single(field => field.Value == "demo");
        var proposed = Analyze(source, new XsltVisualEdit(category.Id, "reviewed")).ProposedXslt!;
        Assert.Equal(expected.Replace("\n", Environment.NewLine, StringComparison.Ordinal), Preview(proposed, "<Input/>"));
    }

    [Theory]
    [InlineData("A\rB")]
    [InlineData("A]]>B")]
    public void EditedCdata_RetainsExactRequestedValueAfterReparse(string value)
    {
        var source = Wrap("<Result><![CDATA[original]]></Result>");
        var field = Assert.Single(Analyze(source).Fields);
        var proposed = Analyze(source, new XsltVisualEdit(field.Id, value)).ProposedXslt!;
        Assert.Equal(value, XDocument.Parse(proposed).Descendants("Result").Single().Value);
    }

    [Fact]
    public void SpaceTraxBillingDemoShape_SupportsRelativeUnqualifiedChildPathsWithoutNativeConversion()
    {
        const string source = """
            <?xml version="1.0" encoding="utf-8"?>
            <xsl:stylesheet version="1.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform" xmlns:b="http://Shs.SpaceTrax2.Interfaces.Core.Schemas.Services.Billing.CommonBilling" exclude-result-prefixes="b">
              <xsl:output method="xml" indent="yes" omit-xml-declaration="yes" />
              <xsl:template match="/b:Billing">
                <DemoBillingSummary>
                  <CaseId><xsl:value-of select="Details/CaseId" /></CaseId>
                  <Group><xsl:value-of select="ConfigurationInfo/GroupID" /></Group>
                  <RequestedTransport><xsl:value-of select="ConfigurationInfo/TransportType" /></RequestedTransport>
                  <RequestedTarget><xsl:value-of select="ConfigurationInfo/TargetLocation" /></RequestedTarget>
                  <Note>Demo only: delivered to a local folder, not this requested target.</Note>
                </DemoBillingSummary>
              </xsl:template>
            </xsl:stylesheet>
            """;
        const string sample = "<b:Billing xmlns:b='http://Shs.SpaceTrax2.Interfaces.Core.Schemas.Services.Billing.CommonBilling'><Details><CaseId>synthetic</CaseId></Details><ConfigurationInfo><GroupID>north</GroupID><AlternativeGroup>south</AlternativeGroup><TransportType>synthetic</TransportType><TargetLocation>never-deliver</TargetLocation></ConfigurationInfo></b:Billing>";
        var result = Analyze(source);
        Assert.Equal("FullySupported", result.Classification);
        Assert.Equal(source, result.ProposedXslt);
        var field = result.Fields.Single(field => field.Value == "ConfigurationInfo/GroupID");
        var proposed = Analyze(source, new XsltVisualEdit(field.Id, "ConfigurationInfo/AlternativeGroup")).ProposedXslt!;
        var originalOutput = XDocument.Parse(Preview(source, sample));
        var proposedOutput = XDocument.Parse(Preview(proposed, sample));
        Assert.Equal("north", originalOutput.Root!.Element("Group")!.Value);
        Assert.Equal("south", proposedOutput.Root!.Element("Group")!.Value);
        originalOutput.Root.Element("Group")!.Value = "south";
        Assert.True(XNode.DeepEquals(originalOutput, proposedOutput));
        Assert.Equal("never-deliver", proposedOutput.Root.Element("RequestedTarget")!.Value);
    }

    private static string Wrap(string body) => "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:output omit-xml-declaration='yes'/><xsl:template match='/'>" + body + "</xsl:template></xsl:stylesheet>";
}
