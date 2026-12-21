using System.Xml.Linq;
using Mulse.CompatibilityPack;
using Mulse.Ui.Models;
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
    public async Task Repeat_ProducesOneEmptyElementPerNamespacedSourceAndPreservesOtherOutput()
    {
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform' xmlns:i='urn:input' xmlns:o='urn:out' exclude-result-prefixes='i'><xsl:output method='xml' omit-xml-declaration='yes'/><!--keep--><?keep yes?><xsl:template match='/'><Result>\n  <Before/>\n  <o:Item xml:space='preserve'/>\n  <After/>\n</Result></xsl:template></xsl:stylesheet>";
        var analysis = XsltStructuralInsertion.Analyze(source, Token, staticRootRepeatOnly: true);
        var target = Assert.Single(analysis.Parents, item => item.Name == XName.Get("Item", "urn:out"));
        var proposed = analysis.RepeatStaticEmptyElement(source, target.Handle, "/i:Input/i:Item", Token);
        var before = XDocument.Parse(source, LoadOptions.PreserveWhitespace);
        var after = XDocument.Parse(proposed, LoadOptions.PreserveWhitespace);
        XNamespace xsl = "http://www.w3.org/1999/XSL/Transform";
        var originalTarget = before.Descendants(XName.Get("Item", "urn:out")).Single();
        var repeatedTarget = after.Descendants(XName.Get("Item", "urn:out")).Single();
        Assert.True(XNode.DeepEquals(originalTarget, repeatedTarget));
        Assert.Equal("/i:Input/i:Item", (string?)repeatedTarget.Parent!.Attribute("select"));
        Assert.Equal(xsl + "for-each", repeatedTarget.Parent.Name);
        Assert.Contains("<!--keep-->", proposed);
        Assert.Contains("<?keep yes?>", proposed);
        Assert.Equal(source, XsltVisualProposalTests.Analyze(source).ProposedXslt);
        foreach (var (sample, count) in new[]
        {
            ("<Input xmlns='urn:input'/>", 0),
            ("<Other/>", 0),
            ("<Input xmlns='urn:input'><Item/></Input>", 1),
            ("<Input xmlns='urn:input'><Item/><Item/><Item/></Input>", 3)
        })
        {
            var rendered = XDocument.Parse(await Render(proposed, sample));
            Assert.Equal(count, rendered.Root!.Elements(XName.Get("Item", "urn:out")).Count());
            Assert.Equal("Before", rendered.Root.Elements().First().Name.LocalName);
            Assert.Equal("After", rendered.Root.Elements().Last().Name.LocalName);
        }
        var reopened = XsltVisualProposal.Analyze(new Service.Models.XsltVisualProposalRequest(proposed), Token);
        var field = Assert.Single(reopened.Fields, item => item.CanConnect && reopened.Outline[item.NodeIndex].Label == "Output {urn:out}Item");
        var connected = XsltVisualProposal.Analyze(new Service.Models.XsltVisualProposalRequest(proposed,
            Connection: new(field.Id, ".")), Token);
        var populated = XDocument.Parse(await Render(connected.ProposedXslt!, "<Input xmlns='urn:input'><Item>one</Item><Item>two</Item></Input>"));
        Assert.Equal(new[] { "one", "two" }, populated.Root!.Elements(XName.Get("Item", "urn:out")).Select(element => element.Value));
    }

    [Fact]
    public async Task Repeat_NewSourceNamespaceDoesNotChangeLiteralResultNamespaces()
    {
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform' xmlns:o='urn:out'><xsl:output omit-xml-declaration='yes'/><xsl:template match='/'><Result><Before xmlns:z='urn:existing'><z:Child/></Before><Row><o:Value/></Row><After/></Result></xsl:template></xsl:stylesheet>";
        var analysis = XsltStructuralInsertion.Analyze(source, Token, staticRootRepeatOnly: true);
        var row = Assert.Single(analysis.Parents, item => item.Name == "Row");
        var namespaces = new Dictionary<string, string> { ["src1"] = "urn:input" };
        var proposal = analysis.RepeatStaticEmptyElement(source, row.Handle, "/src1:Input/src1:Item", Token, namespaces);
        var document = XDocument.Parse(proposal);
        Assert.Equal("urn:input", document.Root!.GetNamespaceOfPrefix("src1")!.NamespaceName);
        Assert.Contains("src1", ((string?)document.Root.Attribute("exclude-result-prefixes"))!.Split(' '));
        var input = "<Input xmlns='urn:input'><Item/></Input>";
        Assert.Equal(await Render(source, input), await Render(proposal, input));
        var two = XDocument.Parse(await Render(proposal, "<Input xmlns='urn:input'><Item/><Item/></Input>"));
        Assert.Equal(2, two.Root!.Elements("Row").Count());
        Assert.DoesNotContain("urn:input", two.ToString());
        Assert.Throws<ArgumentException>(() => analysis.RepeatStaticEmptyElement(source, row.Handle, "/src1:Input/src1:Item", Token, new Dictionary<string, string> { ["src1"] = "urn:existing" }));
        Assert.Throws<ArgumentException>(() => analysis.RepeatStaticEmptyElement(source, row.Handle, "/o:Input/o:Item", Token, new Dictionary<string, string> { ["o"] = "urn:new" }));
        Assert.Throws<ArgumentException>(() => analysis.RepeatStaticEmptyElement(source, row.Handle, "/src1:Input/src1:Item", Token, new Dictionary<string, string> { ["unused"] = "urn:new" }));
        var excludedSource = source.Replace("xmlns:o='urn:out'", "xmlns:o='urn:out' exclude-result-prefixes='o'", StringComparison.Ordinal);
        var excludedAnalysis = XsltStructuralInsertion.Analyze(excludedSource, Token, staticRootRepeatOnly: true);
        var excludedRow = Assert.Single(excludedAnalysis.Parents, item => item.Name == "Row");
        var excludedProposal = excludedAnalysis.RepeatStaticEmptyElement(excludedSource, excludedRow.Handle, "/src1:Input/src1:Item", Token, namespaces);
        Assert.Equal(await Render(excludedSource, input), await Render(excludedProposal, input));
        Assert.Equal(new[] { "o", "src1" }, ((string)XDocument.Parse(excludedProposal).Root!.Attribute("exclude-result-prefixes")!).Split(' '));
    }

    [Fact]
    public async Task Repeat_BlankNestedTemplateAllowsLaterRelativeValueConnections()
    {
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:output omit-xml-declaration='yes'/><xsl:template match='/'><Result><Before/><Row><Group><Value/></Group></Row><After/></Result></xsl:template></xsl:stylesheet>";
        var analysis = XsltStructuralInsertion.Analyze(source, Token, staticRootRepeatOnly: true);
        var row = Assert.Single(analysis.Parents, item => item.Path == "/Result/Row");
        var repeated = analysis.RepeatStaticEmptyElement(source, row.Handle, "/Input/Item", Token);
        var reopened = XsltVisualProposal.Analyze(new Service.Models.XsltVisualProposalRequest(repeated), Token);
        var field = Assert.Single(reopened.Fields, item => item.CanConnect && reopened.Outline[item.NodeIndex].Label == "Output Value");
        var connected = XsltVisualProposal.Analyze(new Service.Models.XsltVisualProposalRequest(repeated, Connection: new(field.Id, "Value")), Token);
        var output = XDocument.Parse(await Render(connected.ProposedXslt!, "<Input><Item><Value>one</Value></Item><Item/><Item><Value>three</Value></Item></Input>"));
        Assert.Equal(new[] { "Before", "Row", "Row", "Row", "After" }, output.Root!.Elements().Select(element => element.Name.LocalName));
        Assert.Equal(new[] { "one", "", "three" }, output.Root.Elements("Row").Select(element => element.Element("Group")!.Element("Value")!.Value));
    }

    [Fact]
    public async Task Repeat_EmptyLiteralAttributesRemainOnEveryOutput()
    {
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform' xmlns:a='urn:attribute'><xsl:output omit-xml-declaration='yes'/><xsl:template match='/'><Result><Before/><Row code=''><Group a:flag=''><Value/></Group></Row><After/></Result></xsl:template></xsl:stylesheet>";
        var analysis = XsltStructuralInsertion.Analyze(source, Token, staticRootRepeatOnly: true);
        var row = Assert.Single(analysis.Parents, item => item.Path == "/Result/Row");
        var proposed = analysis.RepeatStaticEmptyElement(source, row.Handle, "/Input/Item", Token);
        Assert.Equal(await Render(source, "<Input><Item/></Input>"), await Render(proposed, "<Input><Item/></Input>"));
        var output = XDocument.Parse(await Render(proposed, "<Input><Item/><Item/></Input>"));
        var rows = output.Root!.Elements("Row").ToArray();
        Assert.Equal(2, rows.Length);
        Assert.All(rows, item =>
        {
            Assert.Equal("", item.Attribute("code")!.Value);
            Assert.Equal("", item.Element("Group")!.Attribute(XName.Get("flag", "urn:attribute"))!.Value);
        });
        var nonempty = source.Replace("code=''", "code='literal'", StringComparison.Ordinal);
        Assert.DoesNotContain(XsltStructuralInsertion.Analyze(nonempty, Token, staticRootRepeatOnly: true).Parents, item => item.Path == "/Result/Row");
        var dynamicAttribute = source.Replace("code=''", "code='{1}'", StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => XsltStructuralInsertion.Analyze(dynamicAttribute, Token, staticRootRepeatOnly: true));
    }

    [Fact]
    public async Task Repeat_IndependentSiblingsPreserveExistingLoopAndRejectNestedControlScope()
    {
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:output omit-xml-declaration='yes'/><xsl:template match='/'><Result><First/><Second/></Result></xsl:template></xsl:stylesheet>";
        var firstAnalysis = XsltStructuralInsertion.Analyze(source, Token, staticRootRepeatOnly: true);
        var first = Assert.Single(firstAnalysis.Parents, item => item.Name == "First");
        var firstProposal = firstAnalysis.RepeatStaticEmptyElement(source, first.Handle, "/Input/A", Token);
        var secondAnalysis = XsltStructuralInsertion.Analyze(firstProposal, Token, staticRootRepeatOnly: true);
        Assert.DoesNotContain(secondAnalysis.Parents, item => item.Name == "First");
        var second = Assert.Single(secondAnalysis.Parents, item => item.Name == "Second");
        var secondProposal = secondAnalysis.RepeatStaticEmptyElement(firstProposal, second.Handle, "/Input/B", Token);
        var output = XDocument.Parse(await Render(secondProposal, "<Input><A/><A/><B/><B/><B/></Input>"));
        Assert.Equal(new[] { "First", "First", "Second", "Second", "Second" }, output.Root!.Elements().Select(item => item.Name.LocalName));
    }

    [Fact]
    public async Task Repeat_NestedRelativePathPreservesParentGroupingAndSiblingOutput()
    {
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform' xmlns:i='urn:input' exclude-result-prefixes='i'><xsl:output omit-xml-declaration='yes'/><xsl:template match='/'><Result><xsl:for-each select='/i:Input/i:Group'><Group><Before/><Row><Value/></Row><After/></Group></xsl:for-each></Result></xsl:template></xsl:stylesheet>";
        var analysis = XsltStructuralInsertion.Analyze(source, Token, staticRootRepeatOnly: true);
        var row = Assert.Single(analysis.Parents, item => item.Name == "Row");
        Assert.Throws<ArgumentException>(() => analysis.RepeatStaticEmptyElement(source, row.Handle, "/i:Input/i:Group/i:Item", Token));
        var proposal = analysis.RepeatStaticEmptyElement(source, row.Handle, "i:Item", Token);
        var reopened = XsltVisualProposal.Analyze(new Service.Models.XsltVisualProposalRequest(proposal), Token);
        var value = Assert.Single(reopened.Fields, field => field.CanConnect && reopened.Outline[field.NodeIndex].Label == "Output Value");
        var connected = XsltVisualProposal.Analyze(new Service.Models.XsltVisualProposalRequest(proposal, Connection: new(value.Id, "i:Value")), Token);
        var output = XDocument.Parse(await Render(connected.ProposedXslt!, "<Input xmlns='urn:input'><Group><Item><Value>one</Value></Item><Item><Value>two</Value></Item></Group><Group/><Group><Item><Value>three</Value></Item></Group></Input>"));
        var groups = output.Root!.Elements("Group").ToArray();
        Assert.Equal(3, groups.Length);
        Assert.Equal(new[] { "one", "two" }, groups[0].Elements("Row").Select(rowElement => rowElement.Element("Value")!.Value));
        Assert.Empty(groups[1].Elements("Row"));
        Assert.Equal(new[] { "three" }, groups[2].Elements("Row").Select(rowElement => rowElement.Element("Value")!.Value));
        Assert.All(groups, group => { Assert.Equal("Before", group.Elements().First().Name.LocalName); Assert.Equal("After", group.Elements().Last().Name.LocalName); });
        var conditional = source.Replace("<Group><Before/>", "<Group><xsl:if test='i:Enabled'><Before/>", StringComparison.Ordinal).Replace("<After/></Group>", "<After/></xsl:if></Group>", StringComparison.Ordinal);
        Assert.DoesNotContain(XsltStructuralInsertion.Analyze(conditional, Token, staticRootRepeatOnly: true).Parents, item => item.Name == "Row");
    }

    [Fact]
    public void Repeat_RejectsNonemptyTargetsInvalidPathsAndStaleHandles()
    {
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'><Result><Empty/><Text>value</Text><Comment><!--keep--></Comment><WithAttr code='x'/><Control><xsl:value-of select='/Input'/></Control><Space xml:space='preserve'> </Space></Result></xsl:template></xsl:stylesheet>";
        var analysis = XsltStructuralInsertion.Analyze(source, Token, staticRootRepeatOnly: true);
        var target = Assert.Single(analysis.Parents, item => item.Name == "Empty");
        Assert.DoesNotContain(analysis.Parents, item => item.Name == "Text" || item.Name == "Comment" || item.Name == "WithAttr" || item.Name == "Control" || item.Name == "Space");
        foreach (var path in new[] { "Input/Item", "/Input//Item", "/Input/@Id", "/Input/Item[1]", "/missing:Input" })
            Assert.Throws<ArgumentException>(() => analysis.RepeatStaticEmptyElement(source, target.Handle, path, Token));
        Assert.Throws<ArgumentException>(() => analysis.RepeatStaticEmptyElement(source + " ", target.Handle, "/Input/Item", Token));
        Assert.Throws<ArgumentException>(() => analysis.RepeatStaticEmptyElement(source, Guid.Empty, "/Input/Item", Token));
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Token);
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => analysis.RepeatStaticEmptyElement(source, target.Handle, "/Input/Item", cancelled.Token));
    }

    [Fact]
    public async Task Reorder_SwapsOnlyAdjacentStaticOutputElementsAndPreservesWhitespace()
    {
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:output omit-xml-declaration='yes'/><xsl:template match='/'><Result>\n  <A/>\n  <B/>\n  <C/>\n</Result></xsl:template></xsl:stylesheet>";
        var analysis = XsltStructuralInsertion.Analyze(source, Token, staticRootReorderOnly: true);
        var a = Assert.Single(analysis.Parents, item => item.Name == "A");
        var b = Assert.Single(analysis.Parents, item => item.Name == "B");
        var proposed = analysis.ReorderStaticRootSiblings(source, b.Handle, a.Handle, null, Token);
        var document = XDocument.Parse(proposed, LoadOptions.PreserveWhitespace);
        Assert.Equal(new[] { "B", "A", "C" }, document.Descendants("Result").Single().Elements().Select(element => element.Name.LocalName));
        Assert.Equal("\n  \n  \n  \n", string.Concat(document.Descendants("Result").Single().Nodes().OfType<XText>().Select(text => text.Value)));
        Assert.Equal(new[] { "A", "B", "C" }, XDocument.Parse(source, LoadOptions.PreserveWhitespace).Descendants("Result").Single().Elements().Select(element => element.Name.LocalName));
        var before = XDocument.Parse(await Render(source, "<Input/>"));
        var after = XDocument.Parse(await Render(proposed, "<Input/>"));
        Assert.Equal(new[] { "A", "B", "C" }, before.Root!.Elements().Select(element => element.Name.LocalName));
        Assert.Equal(new[] { "B", "A", "C" }, after.Root!.Elements().Select(element => element.Name.LocalName));
    }

    [Fact]
    public void Reorder_RejectsCommentsAsBarriersAndSchemaInvalidOrder()
    {
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'><Result><A/><!--keep--><B/></Result></xsl:template></xsl:stylesheet>";
        var analysis = XsltStructuralInsertion.Analyze(source, Token, staticRootReorderOnly: true);
        var a = Assert.Single(analysis.Parents, item => item.Name == "A");
        var b = Assert.Single(analysis.Parents, item => item.Name == "B");
        Assert.Contains("cannot cross", Assert.Throws<ArgumentException>(() => analysis.ReorderStaticRootSiblings(source, a.Handle, b.Handle, null, Token)).Message);

        const string schemaSource = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'><Result><A/><B/></Result></xsl:template></xsl:stylesheet>";
        const string targetSchema = "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema'><xs:element name='Result'><xs:complexType><xs:sequence><xs:element name='A' type='xs:string'/><xs:element name='B' type='xs:string'/></xs:sequence></xs:complexType></xs:element></xs:schema>";
        var schemaAnalysis = XsltStructuralInsertion.Analyze(schemaSource, Token, staticRootReorderOnly: true);
        var schemaA = Assert.Single(schemaAnalysis.Parents, item => item.Name == "A");
        var schemaB = Assert.Single(schemaAnalysis.Parents, item => item.Name == "B");
        Assert.Contains("out of order", Assert.Throws<ArgumentException>(() => schemaAnalysis.ReorderStaticRootSiblings(schemaSource, schemaB.Handle, schemaA.Handle, targetSchema, Token)).Message);
    }

    [Fact]
    public async Task NestedStaticReorder_UsesExactTargetSequenceAndProductionRenderer()
    {
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'><Result><Group>\n  <A/>\n  <B/>\n</Group></Result></xsl:template></xsl:stylesheet>";
        const string targetSchema = "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema'><xs:element name='Result'><xs:complexType><xs:sequence><xs:element name='Group'><xs:complexType><xs:sequence><xs:element name='A' type='xs:string'/><xs:element name='B' type='xs:string'/></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:schema>";
        var analysis = XsltStructuralInsertion.Analyze(source, Token, staticRootReorderOnly: true);
        var a = Assert.Single(analysis.Parents, item => item.Path == "/Result/Group/A");
        var b = Assert.Single(analysis.Parents, item => item.Path == "/Result/Group/B");
        var proposed = analysis.ReorderStaticRootSiblings(source, b.Handle, a.Handle, null, Token);
        var output = XDocument.Parse(proposed, LoadOptions.PreserveWhitespace);
        Assert.Equal(new[] { "B", "A" }, output.Descendants("Group").Single().Elements().Select(element => element.Name.LocalName));
        Assert.Contains("out of order", Assert.Throws<ArgumentException>(() => analysis.ReorderStaticRootSiblings(source, b.Handle, a.Handle, targetSchema, Token)).Message);
        var rendered = XDocument.Parse(await Render(proposed, "<Input/>"));
        Assert.Equal(new[] { "B", "A" }, rendered.Root!.Element("Group")!.Elements().Select(element => element.Name.LocalName));
    }

    [Fact]
    public void NestedStructuralOperations_DisambiguateRepeatedParentsAndRejectCrossParentReorder()
    {
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'><Result><Group><Item/><Item/></Group><Group><Item/><!--keep--><Item/></Group></Result></xsl:template></xsl:stylesheet>";
        var reorder = XsltStructuralInsertion.Analyze(source, Token, staticRootReorderOnly: true);
        var first = Assert.Single(reorder.Parents, item => item.Path == "/Result/Group[1]/Item[1]");
        var second = Assert.Single(reorder.Parents, item => item.Path == "/Result/Group[1]/Item[2]");
        var otherFirst = Assert.Single(reorder.Parents, item => item.Path == "/Result/Group[2]/Item[1]");
        var otherSecond = Assert.Single(reorder.Parents, item => item.Path == "/Result/Group[2]/Item[2]");
        Assert.Equal(first.ParentNodeIndex, second.ParentNodeIndex);
        Assert.NotEqual(first.ParentNodeIndex, otherFirst.ParentNodeIndex);
        Assert.Throws<ArgumentException>(() => reorder.ReorderStaticRootSiblings(source, first.Handle, otherFirst.Handle, null, Token));
        Assert.Contains("cannot cross", Assert.Throws<ArgumentException>(() => reorder.ReorderStaticRootSiblings(source, otherFirst.Handle, otherSecond.Handle, null, Token)).Message);

        var removal = XsltStructuralInsertion.Analyze(source, Token, staticRootRemovalOnly: true);
        var target = Assert.Single(removal.Parents, item => item.Path == "/Result/Group[1]/Item[2]");
        var proposed = XDocument.Parse(removal.RemoveStaticRootChild(source, target.Handle, null, Token), LoadOptions.PreserveWhitespace);
        var groups = proposed.Descendants("Group").ToArray();
        Assert.Single(groups[0].Elements("Item"));
        Assert.Equal(2, groups[1].Elements("Item").Count());
        Assert.Contains(groups[1].Nodes(), node => node is XComment { Value: "keep" });
    }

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
        Assert.Throws<ArgumentException>(() => analysis.AppendToStaticOutputPath(source, parent.Handle, "Added", Token));
    }

    [Fact]
    public void StaticRootOnly_RejectsInputElementTemplate()
    {
        var source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/Input'><Root/></xsl:template></xsl:stylesheet>";
        var analysis = XsltStructuralInsertion.Analyze(source, Token);
        var parent = Assert.Single(analysis.Parents);
        Assert.Throws<ArgumentException>(() => analysis.AppendToStaticOutputPath(source, parent.Handle, "Added", Token));
    }

    [Fact]
    public void StaticRootAnalysis_ReturnsEligibleStaticOutputContainersWithPaths()
    {
        var source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'><Root><Child/></Root></xsl:template></xsl:stylesheet>";
        var analysis = XsltStructuralInsertion.Analyze(source, Token, staticRootOnly: true);
        Assert.Equal(new[] { "/Root", "/Root/Child" }, analysis.Parents.Select(parent => parent.Path));
        Assert.Equal(XName.Get("Root"), analysis.Parents[0].Name);
    }

    [Fact]
    public void StaticRootAnalysis_ReturnsNoParentsForMixedOutput()
    {
        var source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'><Root>text<Child/></Root></xsl:template></xsl:stylesheet>";
        var analysis = XsltStructuralInsertion.Analyze(source, Token, staticRootOnly: true);
        Assert.Empty(analysis.Parents);
    }

    [Theory]
    [InlineData("<Group>text</Group>")]
    [InlineData("<Group><![CDATA[text]]></Group>")]
    [InlineData("<Group><xsl:if test='/Input'><Value/></xsl:if></Group>")]
    public void NestedStaticAnalysis_ExcludesContainersWithContentBarriers(string nested)
    {
        var source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'><Result>" + nested + "</Result></xsl:template></xsl:stylesheet>";
        var analysis = XsltStructuralInsertion.Analyze(source, Token, staticRootOnly: true);
        Assert.Contains(analysis.Parents, parent => parent.Path == "/Result");
        Assert.DoesNotContain(analysis.Parents, parent => parent.Path == "/Result/Group");
    }

    [Fact]
    public async Task AppendAttribute_PreservesExistingOutputAndSupportsSubsequentConnection()
    {
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform' xmlns:o='urn:out'><xsl:output omit-xml-declaration='yes'/><xsl:template match='/'><Result xmlns='urn:default'><Row existing='keep'><Child/></Row></Result></xsl:template></xsl:stylesheet>";
        var analysis = XsltStructuralInsertion.Analyze(source, Token, staticRootOnly: true);
        var row = Assert.Single(analysis.Parents, item => item.Name == XName.Get("Row", "urn:default"));
        var proposed = analysis.AppendToStaticOutputPath(source, row.Handle, "@o:code", Token);
        var output = XDocument.Parse(await Render(proposed, "<Input/>"));
        var item = output.Root!.Element(XName.Get("Row", "urn:default"))!;
        Assert.Equal("", (string?)item.Attribute(XName.Get("code", "urn:out")));
        Assert.Equal("keep", (string?)item.Attribute("existing"));
        Assert.NotNull(item.Element(XName.Get("Child", "urn:default")));
        var fields = XsltVisualProposalTests.Analyze(proposed).Fields;
        var attr = Assert.Single(fields, field => field.Label == "Output attribute {urn:default}Row/@{urn:out}code");
        Assert.True(attr.CanConnect);
        var connected = XsltVisualProposal.Analyze(new(proposed, Connection: new(attr.Id, "/Input/Code")), Token).ProposedXslt!;
        Assert.Equal("mapped", (string?)XDocument.Parse(await Render(connected, "<Input><Code>mapped</Code></Input>")).Root!.Element(XName.Get("Row", "urn:default"))!.Attribute(XName.Get("code", "urn:out")));
        var reopened = XsltStructuralInsertion.Analyze(connected, Token, staticRootOnly: true);
        var currentRow = Assert.Single(reopened.Parents, item => item.Name == XName.Get("Row", "urn:default"));
        var extended = reopened.AppendToStaticOutputPath(connected, currentRow.Handle, "After", Token);
        var extendedRow = XDocument.Parse(await Render(extended, "<Input><Code>mapped</Code></Input>")).Root!.Element(XName.Get("Row", "urn:default"))!;
        Assert.Equal("mapped", (string?)extendedRow.Attribute(XName.Get("code", "urn:out")));
        Assert.Equal(new[] { "Child", "After" }, extendedRow.Elements().Select(element => element.Name.LocalName));
        Assert.Throws<ArgumentException>(() => reopened.AppendToStaticOutputPath(connected, currentRow.Handle, "@o:code", Token));
        var plain = analysis.AppendToStaticOutputPath(source, row.Handle, "@plain", Token, literalText: "line\n\tvalue");
        Assert.Equal("line\n\tvalue", (string?)XDocument.Parse(await Render(plain, "<Input/>")).Root!.Element(XName.Get("Row", "urn:default"))!.Attribute("plain"));
        Assert.Throws<ArgumentException>(() => analysis.AppendToStaticOutputPath(source, row.Handle, "@existing", Token));
        Assert.Throws<ArgumentException>(() => analysis.AppendToStaticOutputPath(source, row.Handle, "@unknown:code", Token));
        Assert.Throws<ArgumentException>(() => analysis.AppendToStaticOutputPath(source, row.Handle, "@xml:space", Token));
        Assert.Throws<ArgumentException>(() => analysis.AppendToStaticOutputPath(source, row.Handle, "@xmlns", Token));
        Assert.Throws<ArgumentException>(() => analysis.AppendToStaticOutputPath(source, row.Handle, "@plain", Token, literalText: "{not-a-literal}"));
        Assert.Throws<ArgumentException>(() => analysis.AppendWithTargetSchema(source, row.Handle, "@plain", "<schema/>", Token));
        Assert.Equal(source, XsltVisualProposalTests.Analyze(source).ProposedXslt);
    }

    [Fact]
    public async Task Append_InsideSimpleNestedRepeatAddsChildForEachCurrentItem()
    {
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:output omit-xml-declaration='yes'/><xsl:template match='/'><Result><xsl:for-each select='/Input/Group'><Group><xsl:for-each select='Item'><Row><Existing/></Row></xsl:for-each></Group></xsl:for-each></Result></xsl:template></xsl:stylesheet>";
        var analysis = XsltStructuralInsertion.Analyze(source, Token, staticRootOnly: true, allowRepeatAppend: true);
        var row = Assert.Single(analysis.Parents, item => item.Name == "Row");
        Assert.DoesNotContain(analysis.Parents, item => item.Name == "Group");
        Assert.Throws<ArgumentException>(() => analysis.AppendToStaticOutputPath(source, row.Handle, "New", Token));
        var proposal = analysis.AppendToStaticOutputPath(source, row.Handle, "New", Token, allowRepeatAppend: true);
        var output = XDocument.Parse(await Render(proposal, "<Input><Group><Item/><Item/></Group><Group/><Group><Item/></Group></Input>"));
        var groups = output.Root!.Elements("Group").ToArray();
        Assert.Equal(new[] { 2, 0, 1 }, groups.Select(group => group.Elements("Row").Count()));
        Assert.All(groups.SelectMany(group => group.Elements("Row")), element => Assert.Equal(new[] { "Existing", "New" }, element.Elements().Select(child => child.Name.LocalName)));
        var withAttribute = source.Replace("<Row><Existing/></Row>", "<Row><xsl:attribute name='code'><xsl:value-of select='Code'/></xsl:attribute><Existing/></Row>", StringComparison.Ordinal);
        var attributeAnalysis = XsltStructuralInsertion.Analyze(withAttribute, Token, staticRootOnly: true, allowRepeatAppend: true);
        var attributeRow = Assert.Single(attributeAnalysis.Parents, item => item.Name == "Row");
        var extended = attributeAnalysis.AppendToStaticOutputPath(withAttribute, attributeRow.Handle, "New", Token, allowRepeatAppend: true);
        var mapped = XDocument.Parse(await Render(extended, "<Input><Group><Item><Code>one</Code></Item><Item><Code>two</Code></Item></Group></Input>"));
        Assert.Equal(new[] { "one", "two" }, mapped.Root!.Element("Group")!.Elements("Row").Select(item => (string?)item.Attribute("code")));
        Assert.All(mapped.Root.Element("Group")!.Elements("Row"), item => Assert.NotNull(item.Element("New")));
        var conditional = source.Replace("<Row><Existing/></Row>", "<xsl:if test='Flag'><Row><Existing/></Row></xsl:if>", StringComparison.Ordinal);
        Assert.DoesNotContain(XsltStructuralInsertion.Analyze(conditional, Token, staticRootOnly: true, allowRepeatAppend: true).Parents, item => item.Name == "Row");
        Assert.DoesNotContain(XsltStructuralInsertion.Analyze(source, Token, staticRootOnly: true).Parents, item => item.Name == "Row");
    }

    [Fact]
    public async Task NestedStaticOutputAppend_ValidatesTheExactTargetSequenceAndRunsThroughProductionRenderer()
    {
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:output omit-xml-declaration='yes'/><xsl:template match='/'><Result><Group><Value/></Group></Result></xsl:template></xsl:stylesheet>";
        const string targetSchema = "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema'><xs:element name='Result'><xs:complexType><xs:sequence><xs:element name='Group'><xs:complexType><xs:sequence><xs:element name='Value' type='xs:string'/><xs:element name='Extra' type='xs:string' minOccurs='0'/></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:schema>";
        var analysis = XsltStructuralInsertion.Analyze(source, Token, staticRootOnly: true);
        var parent = Assert.Single(analysis.Parents, item => item.Path == "/Result/Group");
        var proposed = analysis.AppendWithTargetSchema(source, parent.Handle, "Extra", targetSchema, Token);
        var proposedDocument = XDocument.Parse(proposed);
        Assert.Equal(new[] { "Value", "Extra" }, proposedDocument.Descendants("Group").Single().Elements().Select(element => element.Name.LocalName));
        Assert.Contains("<Result>", proposed);
        Assert.Equal("FullySupported", XsltVisualProposal.Analyze(new(source), Token).Classification);
        Assert.Throws<ArgumentException>(() => analysis.AppendWithTargetSchema(source, parent.Handle, "Missing", targetSchema, Token));
        var rendered = XDocument.Parse(await Render(proposed, "<Input/>"));
        Assert.Equal(new[] { "Value", "Extra" }, rendered.Root!.Element("Group")!.Elements().Select(element => element.Name.LocalName));
    }

    [Fact]
    public async Task RemoveStaticRootChild_PreservesSiblingsAndRunsThroughProductionRenderer()
    {
        var source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'><Result><!--keep--><First><xsl:value-of select='/Input/Value'/></First><Last>fixed</Last></Result></xsl:template></xsl:stylesheet>";
        var analysis = XsltStructuralInsertion.Analyze(source, Token, staticRootRemovalOnly: true);
        var first = Assert.Single(analysis.Parents, item => item.Name == XName.Get("First"));
        var proposed = analysis.RemoveStaticRootChild(source, first.Handle, null, Token);
        var output = XDocument.Parse(proposed, LoadOptions.PreserveWhitespace);
        Assert.Empty(output.Descendants("First"));
        Assert.Equal("fixed", output.Descendants("Last").Single().Value);
        Assert.Contains("<!--keep-->", proposed);
        Assert.Equal(source, XsltVisualProposal.Analyze(new(source), Token).ProposedXslt);
        var before = XDocument.Parse(await Render(source, "<Input><Value>A</Value></Input>"));
        var after = XDocument.Parse(await Render(proposed, "<Input><Value>A</Value></Input>"));
        Assert.Single(before.Root!.Elements("First"));
        Assert.Empty(after.Root!.Elements("First"));
        Assert.Equal("fixed", after.Root.Element("Last")!.Value);
    }

    [Fact]
    public async Task NestedStaticRemoval_ValidatesTheSelectedParentPathAndRunsThroughProductionRenderer()
    {
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'><Result><Group><First>fixed</First><Last>kept</Last></Group></Result></xsl:template></xsl:stylesheet>";
        const string targetSchema = "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema'><xs:element name='Result'><xs:complexType><xs:sequence><xs:element name='Group'><xs:complexType><xs:sequence><xs:element name='First' type='xs:string' minOccurs='0'/><xs:element name='Last' type='xs:string'/></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:schema>";
        var analysis = XsltStructuralInsertion.Analyze(source, Token, staticRootRemovalOnly: true);
        var first = Assert.Single(analysis.Parents, item => item.Path == "/Result/Group/First");
        var requiredLast = Assert.Single(analysis.Parents, item => item.Path == "/Result/Group/Last");
        var proposed = analysis.RemoveStaticRootChild(source, first.Handle, targetSchema, Token);
        var proposedDocument = XDocument.Parse(proposed);
        Assert.Empty(proposedDocument.Descendants("First"));
        Assert.Equal("kept", proposedDocument.Descendants("Last").Single().Value);
        Assert.Contains("required element", Assert.Throws<ArgumentException>(() => analysis.RemoveStaticRootChild(source, requiredLast.Handle, targetSchema, Token)).Message);
        var rendered = XDocument.Parse(await Render(proposed, "<Input/>"));
        Assert.Empty(rendered.Descendants("First"));
        Assert.Equal("kept", rendered.Descendants("Last").Single().Value);
    }

    [Theory]
    [InlineData("<!--keep-->")]
    [InlineData("<?keep value?>")]
    public void StaticRootRemovalAnalysis_ExcludesSubtreesWithSourceAnnotations(string annotation)
    {
        var source = $"<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'><Root><First>{annotation}<Child/></First><Last/></Root></xsl:template></xsl:stylesheet>";
        var analysis = XsltStructuralInsertion.Analyze(source, Token, staticRootRemovalOnly: true);
        Assert.DoesNotContain(analysis.Parents, item => item.Name == XName.Get("First"));
        Assert.Contains(analysis.Parents, item => item.Name == XName.Get("Last"));
    }

    [Fact]
    public void StaticRootRemoval_WithSchemaRejectsRemovalOfRequiredOutput()
    {
        const string schema = "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema'><xs:element name='Root'><xs:complexType><xs:sequence><xs:element name='First' type='xs:string'/><xs:element name='Last' type='xs:string'/></xs:sequence></xs:complexType></xs:element></xs:schema>";
        var source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'><Root><First/><Last/></Root></xsl:template></xsl:stylesheet>";
        var analysis = XsltStructuralInsertion.Analyze(source, Token, staticRootRemovalOnly: true);
        var target = Assert.Single(analysis.Parents, item => item.Name == XName.Get("Last"));
        Assert.Contains("required element", Assert.Throws<ArgumentException>(() => analysis.RemoveStaticRootChild(source, target.Handle, schema, Token)).Message);
    }

    [Fact]
    public async Task SchemaConnection_MapsAnExplicitStringFieldWithoutInventingRuntimeRules()
    {
        const string sourceSchema = "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema' targetNamespace='urn:input' xmlns:i='urn:input' elementFormDefault='qualified'><xs:element name='Input'><xs:complexType><xs:sequence><xs:element name='Value' type='xs:string'/></xs:sequence></xs:complexType></xs:element></xs:schema>";
        const string targetSchema = "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema'><xs:element name='Result'><xs:complexType><xs:sequence><xs:element name='Value' type='xs:string' minOccurs='0'/></xs:sequence></xs:complexType></xs:element></xs:schema>";
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform' xmlns:i='urn:input'><xsl:template match='/'><Result><Value/></Result></xsl:template></xsl:stylesheet>";
        var sourceField = Assert.Single(XmlSchemaInspector.Analyze([sourceSchema], Token).Roots.Single().Fields, field => field.LocalPath == "/Input/Value");
        var targetField = Assert.Single(XmlSchemaInspector.Analyze([targetSchema], Token).Roots.Single().Fields, field => field.LocalPath == "/Result/Value");
        var analysis = XsltStructuralInsertion.Analyze(source, Token, staticRootConnectOnly: true);
        var target = Assert.Single(analysis.Parents, item => item.Name == XName.Get("Value"));
        var proposed = analysis.ConnectStaticRootField(source, target.Handle, sourceSchema, sourceField.Path, targetSchema, targetField.Path, Token);
        Assert.Contains("<xsl:value-of select=\"/i:Input/i:Value\" />", proposed);
        Assert.Equal(source, XsltVisualProposalTests.Analyze(source).ProposedXslt);
        var output = XDocument.Parse(await Render(proposed, "<i:Input xmlns:i='urn:input'><i:Value>mapped</i:Value></i:Input>"));
        Assert.Equal("mapped", output.Root!.Element("Value")!.Value);

        var existingExpression = source.Replace("<Value/>", "<Value><xsl:value-of select='/i:Input/i:Other'/></Value>", StringComparison.Ordinal);
        var replacementAnalysis = XsltStructuralInsertion.Analyze(existingExpression, Token, staticRootConnectOnly: true);
        var replacementTarget = Assert.Single(replacementAnalysis.Parents, item => item.Name == XName.Get("Value"));
        var replacement = replacementAnalysis.ConnectStaticRootField(existingExpression, replacementTarget.Handle,
            sourceSchema, sourceField.Path, targetSchema, targetField.Path, Token);
        Assert.Contains("<xsl:value-of select=\"/i:Input/i:Value\" />", replacement);
        Assert.DoesNotContain("i:Other", replacement);
    }

    [Fact]
    public async Task SchemaConnection_NestedTargetUsesExactSchemaPathAndRejectsControlFlowBarriers()
    {
        const string sourceSchema = "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema'><xs:element name='Input'><xs:complexType><xs:sequence><xs:element name='Value' type='xs:string'/></xs:sequence></xs:complexType></xs:element></xs:schema>";
        const string targetSchema = "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema'><xs:element name='Result'><xs:complexType><xs:sequence><xs:element name='Group'><xs:complexType><xs:sequence><xs:element name='Value' type='xs:string'/><xs:element name='Other' type='xs:string' minOccurs='0'/></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:schema>";
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'><Result><Group><Value/><Other/></Group></Result></xsl:template></xsl:stylesheet>";
        var sourceField = Assert.Single(XmlSchemaInspector.Analyze([sourceSchema], Token).Roots.Single().Fields, field => field.Path == "/Input/Value");
        var targetTree = XmlSchemaInspector.Analyze([targetSchema], Token);
        var targetField = Assert.Single(targetTree.Roots.Single().Fields, field => field.Path == "/Result/Group/Value");
        var analysis = XsltStructuralInsertion.Analyze(source, Token, staticRootConnectOnly: true);
        var target = Assert.Single(analysis.Parents, item => item.Name == "Value");
        var proposed = analysis.ConnectStaticRootField(source, target.Handle, sourceSchema, sourceField.Path, targetSchema, targetField.Path, Token);
        var parsed = XDocument.Parse(proposed);
        Assert.Equal("/Input/Value", parsed.Descendants("Value").First().Element(XName.Get("value-of", "http://www.w3.org/1999/XSL/Transform"))?.Attribute("select")?.Value);
        Assert.Equal(new[] { "Value", "Other" }, parsed.Descendants("Group").Single().Elements().Select(element => element.Name.LocalName));
        var rendered = XDocument.Parse(await Render(proposed, "<Input><Value>nested-value</Value></Input>"));
        Assert.Equal("nested-value", rendered.Root!.Element("Group")!.Element("Value")!.Value);
        Assert.Throws<ArgumentException>(() => analysis.ConnectStaticRootField(source, target.Handle, sourceSchema, sourceField.Path,
            targetSchema, "/Result/Other", Token));
        var wrongOrder = source.Replace("<Group><Value/><Other/></Group>", "<Group><Other/><Value/></Group>", StringComparison.Ordinal);
        var wrongOrderAnalysis = XsltStructuralInsertion.Analyze(wrongOrder, Token, staticRootConnectOnly: true);
        var wrongOrderTarget = Assert.Single(wrongOrderAnalysis.Parents, item => item.Name == "Value");
        Assert.Contains("out of order", Assert.Throws<ArgumentException>(() => wrongOrderAnalysis.ConnectStaticRootField(wrongOrder,
            wrongOrderTarget.Handle, sourceSchema, sourceField.Path, targetSchema, targetField.Path, Token)).Message);

        var barrierSource = source.Replace("<Group><Value/><Other/></Group>", "<Group><xsl:if test='/Input'><Value/></xsl:if><Other/></Group>", StringComparison.Ordinal);
        var barrierAnalysis = XsltStructuralInsertion.Analyze(barrierSource, Token, staticRootConnectOnly: true);
        Assert.DoesNotContain(barrierAnalysis.Parents, item => item.Name == "Value");
    }

    [Fact]
    public void SchemaConnection_RejectsRepeatsAndBadTypes()
    {
        const string sourceSchema = "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema'><xs:element name='Input'><xs:complexType><xs:sequence><xs:element name='Value' type='xs:string'/></xs:sequence></xs:complexType></xs:element></xs:schema>";
        const string targetSchema = "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema'><xs:element name='Result'><xs:complexType><xs:sequence><xs:element name='Value' type='xs:string'/></xs:sequence></xs:complexType></xs:element></xs:schema>";
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'><Result><Value/></Result></xsl:template></xsl:stylesheet>";
        var sourceField = Assert.Single(XmlSchemaInspector.Analyze([sourceSchema], Token).Roots.Single().Fields, field => field.LocalPath == "/Input/Value");
        var targetField = Assert.Single(XmlSchemaInspector.Analyze([targetSchema], Token).Roots.Single().Fields, field => field.LocalPath == "/Result/Value");
        var analysis = XsltStructuralInsertion.Analyze(source, Token, staticRootConnectOnly: true);
        var target = Assert.Single(analysis.Parents, item => item.Name == XName.Get("Value"));
        Assert.Throws<ArgumentException>(() => analysis.ConnectStaticRootField(source, target.Handle, sourceSchema.Replace("type='xs:string'", "type='xs:int'", StringComparison.Ordinal), sourceField.Path, targetSchema, targetField.Path, Token));
        Assert.Throws<ArgumentException>(() => analysis.ConnectStaticRootField(source, target.Handle, sourceSchema.Replace("type='xs:string'", "type='xs:string' maxOccurs='unbounded'", StringComparison.Ordinal), sourceField.Path, targetSchema, targetField.Path, Token));
        Assert.Equal(source, XsltVisualProposalTests.Analyze(source).ProposedXslt);
    }

    [Theory]
    [InlineData("<Value/>")]
    [InlineData("<Value><xsl:value-of select='/Old'/></Value>")]
    public async Task SchemaConnection_DeclaresMissingPrefixLocallyWithoutChangingOtherOutput(string value)
    {
        const string sourceSchema = "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema' targetNamespace='urn:input' elementFormDefault='qualified'><xs:element name='Input'><xs:complexType><xs:sequence><xs:element name='Value' type='xs:string'/></xs:sequence></xs:complexType></xs:element></xs:schema>";
        const string targetSchema = "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema'><xs:element name='Result'><xs:complexType><xs:sequence><xs:element name='Value' type='xs:string'/><xs:element name='Other' type='xs:string'/></xs:sequence></xs:complexType></xs:element></xs:schema>";
        var source = $"<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform' xmlns:src1='urn:other' exclude-result-prefixes='src1'><xsl:template match='/'><Result>{value}<Other>unchanged</Other></Result></xsl:template></xsl:stylesheet>";
        var sourceField = Assert.Single(XmlSchemaInspector.Analyze([sourceSchema], Token).Roots.Single().Fields, field => field.LocalPath == "/Input/Value");
        var targetField = Assert.Single(XmlSchemaInspector.Analyze([targetSchema], Token).Roots.Single().Fields, field => field.LocalPath == "/Result/Value");
        var analysis = XsltStructuralInsertion.Analyze(source, Token, staticRootConnectOnly: true);
        var target = Assert.Single(analysis.Parents, item => item.Name == XName.Get("Value"));
        var proposed = analysis.ConnectStaticRootField(source, target.Handle, sourceSchema, sourceField.Path, targetSchema, targetField.Path, Token);
        var instruction = XDocument.Parse(proposed).Descendants(XName.Get("value-of", "http://www.w3.org/1999/XSL/Transform")).Single();
        Assert.Equal("urn:input", instruction.GetNamespaceOfPrefix("src2")?.NamespaceName);
        Assert.Equal("/src2:Input/src2:Value", (string?)instruction.Attribute("select"));
        var reopened = XsltVisualProposalTests.Analyze(proposed);
        var view = new XsltVisualProposalResponseViewModel(reopened.Classification, reopened.Diagnostics,
            reopened.Outline.Select(node => new XsltVisualOutlineViewModel(node.Depth, node.Label, node.Line)).ToArray(),
            reopened.Fields.Select(field => new XsltVisualFieldViewModel(field.Id, field.Label, field.Value, field.Line, field.NodeIndex)).ToArray(), reopened.ProposedXslt);
        var graph = XsltTreeMappingProjection.Build(view, new Dictionary<string, string>());
        Assert.Equal(["/{urn:input}Input/{urn:input}Value"], Assert.Single(graph.Connections, connection => connection.Kind == "Field").SourcePaths);
        var output = XDocument.Parse(await Render(proposed, "<Input xmlns='urn:input'><Value>mapped</Value></Input>"));
        Assert.True(XNode.DeepEquals(XDocument.Parse("<Result><Value>mapped</Value><Other>unchanged</Other></Result>"), output));
        Assert.DoesNotContain("urn:input", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(source, XsltVisualProposalTests.Analyze(source).ProposedXslt);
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
