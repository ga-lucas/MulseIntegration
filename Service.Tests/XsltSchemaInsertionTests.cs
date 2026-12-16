using System.Xml.Linq;
using Mulse.CompatibilityPack;
using Mulse.Modules.Mapping;
using Service.Mapping;

namespace Service.Tests;

public sealed class XsltSchemaInsertionTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string Schema = """
        <xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema' targetNamespace='urn:out' elementFormDefault='qualified'>
          <xs:element name='Result'><xs:complexType><xs:sequence>
            <xs:element name='First' type='xs:string'/>
            <xs:element name='Optional' type='xs:string' minOccurs='0'/>
            <xs:element name='Last' type='xs:string'/>
          </xs:sequence></xs:complexType></xs:element>
        </xs:schema>
        """;
    private const string Source = """
        <xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform' xmlns:o='urn:out' exclude-result-prefixes='o'>
          <xsl:output omit-xml-declaration='yes'/><xsl:template match='/'><o:Result><!-- retained --><o:First><xsl:value-of select='/Input/Value'/></o:First></o:Result></xsl:template>
        </xsl:stylesheet>
        """;

    [Theory]
    [InlineData("<Input><Value>A</Value></Input>", "A")]
    [InlineData("<Input/>", "")]
    public async Task AppendTargetSequence_PreservesSourceAndExecutesOnProductionRenderer(string input, string value)
    {
        var analysis = XsltStructuralInsertion.Analyze(Source, Token);
        var root = Assert.Single(analysis.Parents, item => item.Name == XName.Get("Result", "urn:out"));
        var proposal = analysis.AppendWithTargetSchema(Source, root.Handle, "o:Last", Schema, Token);
        var expectedSource = XDocument.Parse(Source, LoadOptions.PreserveWhitespace);
        expectedSource.Descendants(XName.Get("Result", "urn:out")).Single().Add(new XElement(XName.Get("Last", "urn:out")));
        Assert.True(XNode.DeepEquals(expectedSource, XDocument.Parse(proposal, LoadOptions.PreserveWhitespace)));
        Assert.Equal(Source, XsltVisualProposalTests.Analyze(Source).ProposedXslt);
        Assert.Single(XsltStructuralInsertion.Analyze(proposal, Token).Parents, item => item.Name == XName.Get("Last", "urn:out"));
        var originalOutput = XDocument.Parse(await Render(Source, input));
        var outputText = await Render(proposal, input);
        var output = XDocument.Parse(outputText);
        Assert.Equal(value, output.Root!.Element(XName.Get("First", "urn:out"))!.Value);
        originalOutput.Root!.Add(new XElement(XName.Get("Last", "urn:out")));
        Assert.True(XNode.DeepEquals(originalOutput, output));
        XmlMappingSchemas.Validate(outputText, XmlMappingSchemas.Compile([Schema], Token), "target", Token);
    }

    [Theory]
    [InlineData("<Input/>")]
    [InlineData("<Input><Item><Value>one</Value></Item><Item/><Item><Value>two</Value></Item></Input>")]
    public async Task AppendTargetSequence_PreservesNestedRepeatBranchAndMixedContent(string input)
    {
        var source = Source.Replace("<o:First><xsl:value-of select='/Input/Value'/></o:First>",
            "<o:First xml:space='preserve'>prefix<![CDATA[<literal>]]><xsl:for-each select='/Input/Item'><xsl:if test='Value'><xsl:value-of select='Value'/></xsl:if></xsl:for-each> suffix</o:First>", StringComparison.Ordinal);
        var analysis = XsltStructuralInsertion.Analyze(source, Token);
        var root = Assert.Single(analysis.Parents, item => item.Name == XName.Get("Result", "urn:out"));
        var proposal = analysis.AppendWithTargetSchema(source, root.Handle, "o:Last", Schema, Token);
        var expectedSource = XDocument.Parse(source, LoadOptions.PreserveWhitespace);
        expectedSource.Descendants(XName.Get("Result", "urn:out")).Single().Add(new XElement(XName.Get("Last", "urn:out")));
        Assert.True(XNode.DeepEquals(expectedSource, XDocument.Parse(proposal, LoadOptions.PreserveWhitespace)));
        var before = XDocument.Parse(await Render(source, input), LoadOptions.PreserveWhitespace);
        var after = XDocument.Parse(await Render(proposal, input), LoadOptions.PreserveWhitespace);
        before.Root!.Add(new XElement(XName.Get("Last", "urn:out")));
        Assert.True(XNode.DeepEquals(before, after));
        Assert.Contains("prefix<literal>", after.Root!.Element(XName.Get("First", "urn:out"))!.Value);
    }

    [Theory]
    [InlineData("o:Optional")]
    [InlineData("o:First")]
    [InlineData("o:Unknown")]
    [InlineData("Last")]
    public void MissingRequiredOutOfOrderDuplicatesAndNamespaceMismatch_Reject(string child)
    {
        var analysis = XsltStructuralInsertion.Analyze(Source, Token);
        var root = Assert.Single(analysis.Parents, item => item.Name == XName.Get("Result", "urn:out"));
        Assert.Throws<ArgumentException>(() => analysis.AppendWithTargetSchema(Source, root.Handle, child, Schema, Token));
        Assert.Equal(Source, XsltVisualProposalTests.Analyze(Source).ProposedXslt);
    }

    [Theory]
    [InlineData("<xs:choice><xs:element name='Last' type='xs:string'/></xs:choice>")]
    [InlineData("<xs:sequence><xs:any minOccurs='0'/></xs:sequence>")]
    [InlineData("<xs:sequence><xs:element name='Last' type='xs:string' maxOccurs='unbounded'/></xs:sequence>")]
    [InlineData("<xs:sequence><xs:element name='First' type='xs:string'/><xs:element name='First' type='xs:string'/></xs:sequence>")]
    [InlineData("<xs:sequence minOccurs='0'><xs:element name='Last' type='xs:string'/></xs:sequence>")]
    public void AmbiguousOrUnsupportedContentModels_Reject(string content)
    {
        var schema = "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema' targetNamespace='urn:out' elementFormDefault='qualified'><xs:element name='Result'><xs:complexType>" + content + "</xs:complexType></xs:element></xs:schema>";
        var analysis = XsltStructuralInsertion.Analyze(Source, Token);
        var root = Assert.Single(analysis.Parents, item => item.Name == XName.Get("Result", "urn:out"));
        Assert.Throws<ArgumentException>(() => analysis.AppendWithTargetSchema(Source, root.Handle, "o:Last", schema, Token));
    }

    [Theory]
    [InlineData("<xsl:if test='/Input'><o:First/></xsl:if>")]
    [InlineData("<xsl:for-each select='/Input'><o:First/></xsl:for-each>")]
    [InlineData("significant<o:First/>")]
    [InlineData("<![CDATA[ ]]><o:First/>")]
    public void DynamicOrMixedRootChildren_Reject(string children)
    {
        var source = Source.Replace("<!-- retained --><o:First><xsl:value-of select='/Input/Value'/></o:First>", children, StringComparison.Ordinal);
        var analysis = XsltStructuralInsertion.Analyze(source, Token);
        var root = Assert.Single(analysis.Parents, item => item.Name == XName.Get("Result", "urn:out"));
        Assert.Throws<ArgumentException>(() => analysis.AppendWithTargetSchema(source, root.Handle, "o:Last", Schema, Token));
    }

    [Theory]
    [InlineData("text")]
    [InlineData("html")]
    public void NonXmlOutputMethods_RejectSchemaAssistance(string method)
    {
        var source = Source.Replace("<xsl:output omit-xml-declaration='yes'/>", $"<xsl:output method='{method}' omit-xml-declaration='yes'/>", StringComparison.Ordinal);
        var analysis = XsltStructuralInsertion.Analyze(source, Token);
        var root = Assert.Single(analysis.Parents, item => item.Name == XName.Get("Result", "urn:out"));
        Assert.Contains("XML output method", Assert.Throws<ArgumentException>(() => analysis.AppendWithTargetSchema(source, root.Handle, "o:Last", Schema, Token)).Message);
        Assert.Equal(source, XsltVisualProposalTests.Analyze(source).ProposedXslt);
    }

    [Fact]
    public void ImplicitHtmlOutput_RejectsSchemaAssistance()
    {
        var source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'><html/></xsl:template></xsl:stylesheet>";
        var schema = "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema'><xs:element name='html'><xs:complexType><xs:sequence><xs:element name='Last' type='xs:string'/></xs:sequence></xs:complexType></xs:element></xs:schema>";
        var analysis = XsltStructuralInsertion.Analyze(source, Token);
        var root = Assert.Single(analysis.Parents, item => item.Name == "html");
        Assert.Contains("XML output method", Assert.Throws<ArgumentException>(() => analysis.AppendWithTargetSchema(source, root.Handle, "Last", schema, Token)).Message);
    }

    [Fact]
    public void PreservedWhitespaceInRoot_IsNotAssumedToBeFormatting()
    {
        var source = Source.Replace("<o:Result>", "<o:Result xml:space='preserve'>  ", StringComparison.Ordinal);
        var analysis = XsltStructuralInsertion.Analyze(source, Token);
        var root = Assert.Single(analysis.Parents, item => item.Name == XName.Get("Result", "urn:out"));
        Assert.Throws<ArgumentException>(() => analysis.AppendWithTargetSchema(source, root.Handle, "o:Last", Schema, Token));
    }

    [Fact]
    public void NestedRootAndSubstitutionGroup_Reject()
    {
        var nested = Source.Replace("<o:Result>", "<xsl:if test='/Input'><o:Result>", StringComparison.Ordinal)
            .Replace("</o:Result>", "</o:Result></xsl:if>", StringComparison.Ordinal);
        var nestedAnalysis = XsltStructuralInsertion.Analyze(nested, Token);
        var nestedRoot = Assert.Single(nestedAnalysis.Parents, item => item.Name == XName.Get("Result", "urn:out"));
        Assert.Throws<ArgumentException>(() => nestedAnalysis.AppendWithTargetSchema(nested, nestedRoot.Handle, "o:Last", Schema, Token));

        const string schema = """
            <xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema' xmlns:o='urn:out' targetNamespace='urn:out' elementFormDefault='qualified'>
              <xs:complexType name='T'><xs:sequence><xs:element name='First' type='xs:string'/><xs:element name='Last' type='xs:string'/></xs:sequence></xs:complexType>
              <xs:element name='Result' type='o:T'/><xs:element name='Alternative' type='o:T' substitutionGroup='o:Result'/>
            </xs:schema>
            """;
        XmlMappingSchemas.Compile([schema], Token);
        var analysis = XsltStructuralInsertion.Analyze(Source, Token);
        var root = Assert.Single(analysis.Parents, item => item.Name == XName.Get("Result", "urn:out"));
        Assert.Contains("substitutions", Assert.Throws<ArgumentException>(() => analysis.AppendWithTargetSchema(Source, root.Handle, "o:Last", schema, Token)).Message);
    }

    [Fact]
    public void LargeSequence_IsBounded()
    {
        var declarations = string.Concat(Enumerable.Range(0, 513).Select(index => $"<xs:element name='Field{index}' type='xs:string' minOccurs='0'/>"));
        var schema = "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema' targetNamespace='urn:out' elementFormDefault='qualified'><xs:element name='Result'><xs:complexType><xs:sequence>" + declarations + "</xs:sequence></xs:complexType></xs:element></xs:schema>";
        var analysis = XsltStructuralInsertion.Analyze(Source, Token);
        var root = Assert.Single(analysis.Parents, item => item.Name == XName.Get("Result", "urn:out"));
        Assert.Contains("512", Assert.Throws<ArgumentException>(() => analysis.AppendWithTargetSchema(Source, root.Handle, "o:Field1", schema, Token)).Message);
    }

    [Fact]
    public void ExternalSchemasAndStaleHandles_Reject()
    {
        var analysis = XsltStructuralInsertion.Analyze(Source, Token);
        var root = Assert.Single(analysis.Parents, item => item.Name == XName.Get("Result", "urn:out"));
        var imported = Schema.Replace("<xs:element name='Result'>", "<xs:import namespace='urn:elsewhere' schemaLocation='file:///not-read.xsd'/><xs:element name='Result'>", StringComparison.Ordinal);
        Assert.Contains("self-contained", Assert.Throws<ArgumentException>(() => analysis.AppendWithTargetSchema(Source, root.Handle, "o:Last", imported, Token)).Message);
        Assert.Throws<ArgumentException>(() => analysis.AppendWithTargetSchema(Source + " ", root.Handle, "o:Last", Schema, Token));
        Assert.Throws<ArgumentException>(() => XsltStructuralInsertion.Analyze(Source, Token).AppendWithTargetSchema(Source, root.Handle, "o:Last", Schema, Token));
        Assert.Throws<ArgumentException>(() => analysis.AppendWithTargetSchema(Source, root.Handle, "o:Last", "", Token));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => analysis.AppendWithTargetSchema(Source, root.Handle, "o:Last", Schema, cancellation.Token));
    }

    private static async Task<string> Render(string stylesheet, string input)
    {
        var batch = new IntegrationBatch([new("input.xml", BinaryData.FromString(input), "application/xml", new Dictionary<string, string>())]);
        var output = await new XsltRenderModule().RenderAsync(new("test", "schema-insertion", DateTimeOffset.UtcNow), batch,
            new() { Module = "xslt-render", Settings = new() { ["xsltText"] = stylesheet } }, Token);
        return Assert.Single(output.Payloads).GetText();
    }
}
