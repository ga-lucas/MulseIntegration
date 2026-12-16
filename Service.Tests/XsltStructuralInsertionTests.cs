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
