using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Mulse.CompatibilityPack;
using Mulse.Modules.Mapping;
using Service.Mapping;

namespace Service.Tests;

public sealed class BizTalkSharedConversionPrerequisiteTests
{
    private const string RepeatSource = """
        <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:source" elementFormDefault="qualified">
          <xs:element name="Order"><xs:complexType><xs:sequence>
            <xs:element name="Id" type="xs:string"/>
            <xs:element name="Line" minOccurs="0" maxOccurs="unbounded"><xs:complexType><xs:sequence>
              <xs:element name="Qty" type="xs:string"/>
            </xs:sequence></xs:complexType></xs:element>
          </xs:sequence></xs:complexType></xs:element>
        </xs:schema>
        """;
    private const string RepeatTarget = """
        <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:target">
          <xs:element name="Result"><xs:complexType><xs:sequence>
            <xs:element name="Number" type="xs:string"/>
            <xs:element name="Row" minOccurs="0" maxOccurs="unbounded"><xs:complexType><xs:sequence>
              <xs:element name="Label" type="xs:string"/>
            </xs:sequence></xs:complexType></xs:element>
          </xs:sequence></xs:complexType></xs:element>
        </xs:schema>
        """;

    private static XElement Link(string from, string to, int id) => new("Link", new XAttribute("LinkID", id),
        new XAttribute("LinkFrom", from), new XAttribute("LinkTo", to));
    private static string Path(string path) => NativeMapImportTests.Path(path);
    private static string Map(IEnumerable<XElement> links, params XElement[] functoids) => new XElement("mapsource",
        new XElement("SrcTree", new XAttribute("RootNode_Name", "Order")),
        new XElement("TrgTree", new XAttribute("RootNode_Name", "Result")),
        new XElement("Pages", new XElement("Page", new XElement("Links", links), new XElement("Functoids", functoids)))).ToString();
    private static XElement Functoid(int id, int fid, params XElement[] inputs) => new("Functoid", new XAttribute("FunctoidID", id),
        new XAttribute("Functoid-FID", fid), new XElement("Input-Parameters", inputs));
    private static XElement Parameter(string type, string value, int index) => new("Parameter", new XAttribute("Type", type),
        new XAttribute("Value", value), new XAttribute("linkIndex", index));

    private static async Task<XElement> RunShared(SharedXmlMappingConversion conversion, string xml, CancellationToken token)
    {
        var source = StructuredXml.Parse(xml, token);
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(conversion.MappingJson, source.ToJsonString(), "Json", token,
            ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        return XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(conversion.ShapeJson).Build(rows[0], token), token)).Root!;
    }

    private static void EqualXml(XElement expected, XElement actual)
    {
        Assert.Equal(expected.Name, actual.Name);
        Assert.Equal(expected.Attributes().Where(attribute => !attribute.IsNamespaceDeclaration).OrderBy(attribute => attribute.Name.ToString()).Select(attribute => (attribute.Name, attribute.Value)),
            actual.Attributes().Where(attribute => !attribute.IsNamespaceDeclaration).OrderBy(attribute => attribute.Name.ToString()).Select(attribute => (attribute.Name, attribute.Value)));
        var expectedChildren = expected.Elements().ToArray();
        var actualChildren = actual.Elements().ToArray();
        Assert.Equal(expectedChildren.Length, actualChildren.Length);
        if (expectedChildren.Length == 0) Assert.Equal(expected.Value, actual.Value);
        for (var index = 0; index < expectedChildren.Length; index++) EqualXml(expectedChildren[index], actualChildren[index]);
    }

    private static async Task Compare(string map, string[] sources, string[] targets, params string[] inputs)
    {
        var token = TestContext.Current.CancellationToken;
        var native = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
        var direct = BizTalkSharedMapConverter.Convert(map, sources, targets, token);
        var sourceDocuments = sources.ToList();
        XNamespace xsd = "http://www.w3.org/2001/XMLSchema";
        var inline = XmlMappingSchemas.ReadXml(map).Root!.Element("SrcTree")!.Element(xsd + "schema");
        if (inline is not null) sourceDocuments.Insert(0, inline.ToString(SaveOptions.DisableFormatting));
        var previousPipeline = XmlMappingSharedConverter.Convert(native.MappingJson, sourceDocuments, targets, token, allowStubs: true);
        Assert.Equal(previousPipeline.MappingJson, direct.Shared.MappingJson);
        Assert.Equal(previousPipeline.ShapeJson, direct.Shared.ShapeJson);
        Assert.Equal(previousPipeline.SourceSchemasJson, direct.Shared.SourceSchemasJson);
        Assert.Equal(previousPipeline.TargetSchemasJson, direct.Shared.TargetSchemasJson);
        Assert.Equal(previousPipeline.SourceRoot, direct.Shared.SourceRoot);
        Assert.Equal(previousPipeline.ValidateSource, direct.Shared.ValidateSource);
        Assert.Equal(previousPipeline.ValidateTarget, direct.Shared.ValidateTarget);
        Assert.Equal(previousPipeline.Warnings, direct.Shared.Warnings);
        Assert.Equal(native.Warnings, direct.Warnings);
        Assert.Equal(native.PendingFunctions, direct.PendingFunctions);
        foreach (var input in inputs)
        {
            var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token)).Root!;
            EqualXml(expected, await RunShared(direct.Shared, input, token));
        }
    }

    [Fact]
    public async Task ScalarAndOptionalLinksMatchLegacyForPresentMissingAndEscapedValues()
    {
        await Compare(NativeMapImportTests.Map("Order/Optional"), [NativeMapImportTests.SourceXsd], [NativeMapImportTests.TargetXsd],
            "<Order xmlns='urn:source' code='A&amp;B'><Id>1</Id><Optional>&lt;&amp;</Optional></Order>",
            "<Order xmlns='urn:source' code='A'><Id>1</Id></Order>");
    }

    [Fact]
    public async Task RepeatedRecordsAndOrderedNestedFormulaMatchLegacy()
    {
        var map = Map([
            Link(Path("Order/Id"), Path("Result/Number"), 1),
            Link(Path("Order/Line"), Path("Result/Row"), 2),
            Link(Path("Order/Line/Qty"), "10", 3), Link("10", Path("Result/Row/Label"), 4)
        ], Functoid(10, 107, Parameter("link", "3", 0), Parameter("constant", "<&>", 1)));
        await Compare(map, [RepeatSource], [RepeatTarget],
            "<Order xmlns='urn:source'><Id>7</Id><Line><Qty>a</Qty></Line><Line><Qty>b</Qty></Line></Order>",
            "<Order xmlns='urn:source'><Id>7</Id></Order>");
    }

    [Fact]
    public async Task InlineAggregateUsesTheSameBundleAndDoesNotMutateCallerSchemas()
    {
        const string aggregate = "http://schemas.microsoft.com/BizTalk/2003/aggschema";
        var wrapper = $"""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" xmlns:a="urn:source" targetNamespace="{aggregate}">
              <xs:import namespace="urn:source"/><xs:element name="Root"><xs:complexType><xs:sequence>
                <xs:element name="InputMessagePart_0"><xs:complexType><xs:sequence><xs:element ref="a:Order"/></xs:sequence></xs:complexType></xs:element>
              </xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        var map = new XElement("mapsource", new XElement("SrcTree", new XAttribute("RootNode_Name", "Root"), XElement.Parse(wrapper)),
            new XElement("TrgTree", new XAttribute("RootNode_Name", "Result")), new XElement("Pages", new XElement("Page", new XElement("Links",
                Link(Path("Root/InputMessagePart_0/Order/@code"), Path("Result/@code"), 1),
                Link(Path("Root/InputMessagePart_0/Order/Id"), Path("Result/Number"), 2))))).ToString();
        string[] sources = [NativeMapImportTests.SourceXsd];
        var conversion = BizTalkSharedMapConverter.Convert(map, sources, [NativeMapImportTests.TargetXsd], TestContext.Current.CancellationToken);
        var actualSources = JsonSerializer.Deserialize<string[]>(conversion.Shared.SourceSchemasJson)!;
        Assert.Equal(2, actualSources.Length);
        Assert.Equal(aggregate, (string?)XElement.Parse(actualSources[0]).Attribute("targetNamespace"));
        Assert.Equal(NativeMapImportTests.SourceXsd, actualSources[1]);
        Assert.Equal([NativeMapImportTests.SourceXsd], sources);
        Assert.Contains(conversion.Warnings, warning => warning.Contains("xml-parts-render", StringComparison.Ordinal));
        await Compare(map, sources, [NativeMapImportTests.TargetXsd],
            $"<Root xmlns='{aggregate}'><InputMessagePart_0 xmlns=''><Order xmlns='urn:source' code='A'><Id>42</Id></Order></InputMessagePart_0></Root>");
    }

    [Fact]
    public async Task ScriptingStubIsRetainedAndSharedRuntimeFailsClosed()
    {
        var script = Functoid(10, 260, Parameter("link", "1", 0));
        script.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string Tidy(string a) { return a.Trim(); }")));
        var map = Map([Link(Path("Order/Id"), "10", 1), Link("10", Path("Result/Number"), 2)], script);
        var result = BizTalkSharedMapConverter.Convert(map, [NativeMapImportTests.SourceXsd], [NativeMapImportTests.TargetXsd], TestContext.Current.CancellationToken);
        Assert.Equal(["Tidy"], result.PendingFunctions);
        Assert.Contains("Tidy", result.Shared.MappingJson, StringComparison.Ordinal);
        var error = await Assert.ThrowsAsync<ArgumentException>(() => RunShared(result.Shared, "<Order xmlns='urn:source'><Id>x</Id></Order>", TestContext.Current.CancellationToken));
        Assert.Contains("unimplemented stub", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MixedRepeatAndRootFormulaIsRejectedEvenWhenLegacyCanExecuteIt()
    {
        var token = TestContext.Current.CancellationToken;
        var map = Map([
            Link(Path("Order/Id"), Path("Result/Number"), 1),
            Link(Path("Order/Line"), Path("Result/Row"), 2),
            Link(Path("Order/Line/Qty"), "10", 3), Link(Path("Order/Id"), "10", 4),
            Link("10", Path("Result/Row/Label"), 5)
        ], Functoid(10, 107, Parameter("link", "3", 0), Parameter("link", "4", 1)));
        var native = BizTalkNativeMapConverter.Convert(map, [RepeatSource], [RepeatTarget], token);
        var output = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(
            "<Order xmlns='urn:source'><Id>7</Id><Line><Qty>a</Qty></Line></Order>", cancellationToken: token));
        Assert.Equal("a7", output.Root!.Element("Row")!.Element("Label")!.Value);
        var error = Assert.Throws<ArgumentException>(() => BizTalkSharedMapConverter.Convert(map, [RepeatSource], [RepeatTarget], token));
        Assert.Contains("scope", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RecordBuildingScriptDoesNotLeakAnIncompleteProposal()
    {
        var script = Functoid(10, 260);
        script.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "Xslt"), "<Row><Label>x</Label></Row>")));
        var map = Map([Link(Path("Order/Id"), Path("Result/Number"), 1), Link("10", Path("Result/Row"), 2)], script);
        var error = Assert.Throws<ArgumentException>(() => BizTalkSharedMapConverter.Convert(map, [RepeatSource], [RepeatTarget], TestContext.Current.CancellationToken));
        Assert.Contains("target records that cannot be converted", error.Message, StringComparison.Ordinal);
        Assert.Contains("no partial choice", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MalformedInlineAggregateAndAmbiguousRootAreRejected()
    {
        var document = XDocument.Parse(NativeMapImportTests.Map());
        XNamespace xsd = "http://www.w3.org/2001/XMLSchema";
        document.Root!.Element("SrcTree")!.Add(new XElement(xsd + "schema", new XAttribute("targetNamespace", "urn:not-aggregate")));
        Assert.Throws<ArgumentException>(() => BizTalkSharedMapConverter.Convert(document.ToString(), [NativeMapImportTests.SourceXsd],
            [NativeMapImportTests.TargetXsd], TestContext.Current.CancellationToken));
        var duplicateRoot = NativeMapImportTests.SourceXsd.Replace("urn:source", "urn:other", StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => BizTalkSharedMapConverter.Convert(NativeMapImportTests.Map(), [NativeMapImportTests.SourceXsd, duplicateRoot],
            [NativeMapImportTests.TargetXsd], TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("<FutureConstruct/>")]
    [InlineData("<Script>not executable</Script>")]
    public void UnsupportedConstructsFailTheEntireSharedProposal(string extra)
    {
        var error = Assert.Throws<ArgumentException>(() => BizTalkSharedMapConverter.Convert(NativeMapImportTests.Map(extra: extra),
            [NativeMapImportTests.SourceXsd], [NativeMapImportTests.TargetXsd], TestContext.Current.CancellationToken));
        Assert.Contains("Unsupported", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DuplicateTargetAndCancellationFailWithoutAProposal()
    {
        var document = XDocument.Parse(NativeMapImportTests.Map());
        document.Descendants("Links").Single().Add(new XElement(document.Descendants("Link").Last()));
        Assert.Throws<ArgumentException>(() => BizTalkSharedMapConverter.Convert(document.ToString(), [NativeMapImportTests.SourceXsd],
            [NativeMapImportTests.TargetXsd], TestContext.Current.CancellationToken));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => BizTalkSharedMapConverter.Convert(NativeMapImportTests.Map(), [NativeMapImportTests.SourceXsd],
            [NativeMapImportTests.TargetXsd], cts.Token));
    }
}
