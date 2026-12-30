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

    [Theory]
    [InlineData("urn:target")]
    [InlineData("https://example.test/a~b/target")]
    public async Task NestedOutputAttributesUseFullParentPathInFallback(string targetNamespace)
    {
        var target = $"""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="{targetNamespace}" elementFormDefault="qualified" attributeFormDefault="qualified">
              <xs:element name="Result"><xs:complexType><xs:sequence>
                <xs:element name="Outer"><xs:complexType><xs:sequence>
                  <xs:element name="Inner"><xs:complexType><xs:attribute name="code" type="xs:string"/></xs:complexType></xs:element>
                </xs:sequence></xs:complexType></xs:element>
              </xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        var map = Map([Link(Path("Order/Id"), Path("Result/Outer/Inner/@code"), 1)]);
        await Compare(map, [NativeMapImportTests.SourceXsd], [target], "<Order xmlns='urn:source'><Id>&lt;&amp;</Id></Order>");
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

    [Theory]
    [InlineData("CSharp", "public string Join(string a, string b) { return a + b; }")]
    [InlineData("Xslt", "<Number>literal</Number>")]
    [InlineData("XsltCallTemplate", "<xsl:template name='Join'><xsl:param name='a'/><xsl:param name='b'/></xsl:template>")]
    public async Task SingleFlatScriptDirectImportMatchesIntermediate(string language, string code)
    {
        var token = TestContext.Current.CancellationToken;
        var script = Functoid(10, 260, Parameter("link", "1", 0), Parameter("constant", "<&>", 1));
        script.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", language), code)));
        var map = Map([Link(Path("Order/Id"), "10", 1), Link("10", Path("Result/Number"), 2)], script);
        string[] sources = [NativeMapImportTests.SourceXsd.Replace("<xs:element name=\"Item\" type=\"xs:string\" minOccurs=\"0\" maxOccurs=\"unbounded\" />", "", StringComparison.Ordinal)], targets = [NativeMapImportTests.TargetXsd];
        Assert.True(BizTalkDirectScalarMapConverter.TryConvert(map, sources, targets, token, out var direct));
        var native = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
        var old = XmlMappingSharedConverter.Convert(native.MappingJson, sources, targets, token, allowStubs: true);
        Assert.NotNull(direct);
        Assert.Equal(old.MappingJson, direct.Shared.MappingJson);
        Assert.Equal(old.ShapeJson, direct.Shared.ShapeJson);
        Assert.Equal(old.SourceSchemasJson, direct.Shared.SourceSchemasJson);
        Assert.Equal(old.TargetSchemasJson, direct.Shared.TargetSchemasJson);
        Assert.Equal(old.SourceRoot, direct.Shared.SourceRoot);
        Assert.Equal(old.ValidateSource, direct.Shared.ValidateSource);
        Assert.Equal(old.ValidateTarget, direct.Shared.ValidateTarget);
        Assert.Equal(old.Warnings, direct.Shared.Warnings);
        Assert.Equal(native.Warnings, direct.Warnings);
        Assert.Equal(native.PendingFunctions, direct.PendingFunctions);
        var error = await Assert.ThrowsAsync<ArgumentException>(() => RunShared(direct.Shared, "<Order xmlns='urn:source'><Id>x</Id></Order>", token));
        Assert.Contains("unimplemented stub", error.Message, StringComparison.OrdinalIgnoreCase);
        var completed = ParsedDataMapping.ReadMap(direct.Shared.MappingJson);
        var stub = Assert.Single(completed.CustomFunctions);
        stub.Body = new() { Kind = "Parameter", Name = stub.Parameters[0].Name };
        var authored = direct.Shared with { MappingJson = JsonSerializer.Serialize(completed, ParsedDataMapping.JsonOptions) };
        var output = await RunShared(authored, "<Order xmlns='urn:source'><Id>x</Id></Order>", token);
        Assert.Equal("x", output.Element("Number")!.Value);
        var missing = await RunShared(authored, "<Order xmlns='urn:source'/>", token);
        Assert.Equal("", missing.Element("Number")!.Value);
    }

    [Fact]
    public async Task FlatScriptPreservesAlternateSourcesAndAttributeMetadata()
    {
        var token = TestContext.Current.CancellationToken;
        var script = Functoid(10, 260, Parameter("link", "1", 0));
        script.Add(new XElement("ScripterCode",
            new XElement("Script", new XAttribute("Language", "Xslt"), "<value/>"),
            new XElement("Script", new XAttribute("Language", "CSharp"), "public string F(string a) { return a; }")));
        var map = Map([Link(Path("Order/@code"), "10", 1), Link("10", Path("Result/@code"), 2)], script);
        string[] sources = [NativeMapImportTests.SourceXsd.Replace("<xs:element name=\"Item\" type=\"xs:string\" minOccurs=\"0\" maxOccurs=\"unbounded\" />", "", StringComparison.Ordinal)], targets = [NativeMapImportTests.TargetXsd];
        Assert.True(BizTalkDirectScalarMapConverter.TryConvert(map, sources, targets, token, out var direct));
        var native = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
        var old = XmlMappingSharedConverter.Convert(native.MappingJson, sources, targets, token, allowStubs: true);
        Assert.NotNull(direct);
        Assert.Equal(old.MappingJson, direct.Shared.MappingJson);
        Assert.Equal(old.ShapeJson, direct.Shared.ShapeJson);
        Assert.Equal(native.Warnings, direct.Warnings);
        var completed = ParsedDataMapping.ReadMap(direct.Shared.MappingJson);
        var stub = Assert.Single(completed.CustomFunctions);
        Assert.Contains("alternate Xslt script", stub.OriginalSource, StringComparison.Ordinal);
        Assert.Contains("@code", Assert.Single(stub.Usages), StringComparison.Ordinal);
        stub.Body = new() { Kind = "Parameter", Name = Assert.Single(stub.Parameters).Name };
        var authored = direct.Shared with { MappingJson = JsonSerializer.Serialize(completed, ParsedDataMapping.JsonOptions) };
        var output = await RunShared(authored, "<Order xmlns='urn:source' code='A&amp;B'/>", token);
        Assert.Equal("A&B", (string?)output.Attribute("code"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DirectScriptPreservesExplicitPrecedenceAndConstants(bool includeConstant)
    {
        var token = TestContext.Current.CancellationToken;
        var script = Functoid(10, 260, Parameter("link", "1", 0));
        script.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string F(string a) { return a; }"),
            new XElement("Script", new XAttribute("Language", "Xslt"), "<value/>")));
        var document = XElement.Parse(Map([Link(Path("Order/Id"), "10", 1), Link("10", Path("Result/Number"), 2)], script));
        document.Add(new XElement("ScriptTypePrecedence", new XElement("Xslt", new XAttribute("Enabled", "Yes")), new XElement("CSharp", new XAttribute("Enabled", "Yes"))));
        if (includeConstant) document.Add(new XElement("TreeValues", new XElement("ConstantValues", new XElement("Value", new XAttribute("Query", Path("Result/Text")), new XAttribute("value", "fixed")))));
        var map = document.ToString();
        string[] sources = [NativeMapImportTests.SourceXsd.Replace("<xs:element name=\"Item\" type=\"xs:string\" minOccurs=\"0\" maxOccurs=\"unbounded\" />", "", StringComparison.Ordinal)], targets = [NativeMapImportTests.TargetXsd];
        Assert.True(BizTalkDirectScalarMapConverter.TryConvert(map, sources, targets, token, out var direct));
        Assert.NotNull(direct);
        var native = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
        var old = XmlMappingSharedConverter.Convert(native.MappingJson, sources, targets, token, allowStubs: true);
        Assert.Equal(old.MappingJson, direct.Shared.MappingJson);
        Assert.Equal(old.ShapeJson, direct.Shared.ShapeJson);
        Assert.Equal(native.Warnings, direct.Warnings);
        var stub = Assert.Single(ParsedDataMapping.ReadMap(direct.Shared.MappingJson).CustomFunctions);
        Assert.Equal("Xslt", stub.OriginalSourceLanguage);
        Assert.Contains("alternate CSharp script", stub.OriginalSource, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FlatScriptWithMultipleOutputsMatchesIntermediateAndInvalidInputFallsBack()
    {
        var token = TestContext.Current.CancellationToken;
        string[] sources = [NativeMapImportTests.SourceXsd.Replace("<xs:element name=\"Item\" type=\"xs:string\" minOccurs=\"0\" maxOccurs=\"unbounded\" />", "", StringComparison.Ordinal)], targets = [NativeMapImportTests.TargetXsd];
        var script = Functoid(10, 260, Parameter("link", "1", 0));
        script.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string F(string a) { return a; }")));
        var multiOutput = Map([Link(Path("Order/Id"), "10", 1), Link("10", Path("Result/Number"), 2), Link("10", Path("Result/Text"), 3)], script);
        Assert.True(BizTalkDirectScalarMapConverter.TryConvert(multiOutput, sources, targets, token, out var direct));
        Assert.NotNull(direct);
        var native = BizTalkNativeMapConverter.Convert(multiOutput, sources, targets, token, embedSchemas: false);
        var old = XmlMappingSharedConverter.Convert(native.MappingJson, sources, targets, token, allowStubs: true);
        Assert.Equal(old.MappingJson, direct.Shared.MappingJson);
        Assert.Equal(old.ShapeJson, direct.Shared.ShapeJson);
        Assert.Equal(native.Warnings, direct.Warnings);
        Assert.Equal(native.PendingFunctions, direct.PendingFunctions);
        var completed = ParsedDataMapping.ReadMap(direct.Shared.MappingJson);
        var stub = Assert.Single(completed.CustomFunctions);
        Assert.Contains("Number", Assert.Single(stub.Usages), StringComparison.Ordinal);
        Assert.Contains("Text", Assert.Single(stub.Usages), StringComparison.Ordinal);
        stub.Body = new() { Kind = "Parameter", Name = Assert.Single(stub.Parameters).Name };
        var authored = direct.Shared with { MappingJson = JsonSerializer.Serialize(completed, ParsedDataMapping.JsonOptions) };
        var output = await RunShared(authored, "<Order xmlns='urn:source'><Id>x</Id></Order>", token);
        Assert.Equal("x", output.Element("Number")!.Value);
        Assert.Equal("x", output.Element("Text")!.Value);
        var invalidScript = new XElement(script);
        invalidScript.Element("Input-Parameters")!.Add(Parameter("link", "1", 1));
        var malformed = Map([Link(Path("Order/Id"), "10", 1), Link("10", Path("Result/Number"), 2)], invalidScript);
        Assert.False(BizTalkDirectScalarMapConverter.TryConvert(malformed, sources, targets, token, out _));
        Assert.Throws<ArgumentException>(() => BizTalkSharedMapConverter.Convert(malformed, sources, targets, token));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IndependentScriptsPreserveDeduplicationAndOutputOrder(bool identical)
    {
        var token = TestContext.Current.CancellationToken;
        var first = Functoid(10, 260, Parameter("link", "1", 0));
        var second = Functoid(20, 260, Parameter("link", "2", 0));
        first.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string F(string a) { return a; }")));
        second.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), identical ? "public string F(string a) { return a; }" : "public string F(string a) { return a.Trim(); }")));
        var map = Map([Link(Path("Order/Id"), "10", 1), Link(Path("Order/Optional"), "20", 2),
            Link("20", Path("Result/Text"), 3), Link("10", Path("Result/Number"), 4)], first, second);
        string[] sources = [NativeMapImportTests.SourceXsd.Replace("<xs:element name=\"Item\" type=\"xs:string\" minOccurs=\"0\" maxOccurs=\"unbounded\" />", "", StringComparison.Ordinal)], targets = [NativeMapImportTests.TargetXsd];
        Assert.True(BizTalkDirectScalarMapConverter.TryConvert(map, sources, targets, token, out var direct));
        Assert.NotNull(direct);
        var native = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, sources, targets, token, allowStubs: true);
        Assert.Equal(previous.MappingJson, direct.Shared.MappingJson);
        Assert.Equal(previous.ShapeJson, direct.Shared.ShapeJson);
        Assert.Equal(native.Warnings, direct.Warnings);
        Assert.Equal(native.PendingFunctions, direct.PendingFunctions);
        var completed = ParsedDataMapping.ReadMap(direct.Shared.MappingJson);
        Assert.Equal(identical ? 1 : 2, completed.CustomFunctions.Count);
        foreach (var stub in completed.CustomFunctions)
            stub.Body = new() { Kind = "Parameter", Name = Assert.Single(stub.Parameters).Name };
        var authored = direct.Shared with { MappingJson = JsonSerializer.Serialize(completed, ParsedDataMapping.JsonOptions) };
        var output = await RunShared(authored, "<Order xmlns='urn:source'><Id>x</Id><Optional>y</Optional></Order>", token);
        Assert.Equal("x", output.Element("Number")!.Value);
        Assert.Equal("y", output.Element("Text")!.Value);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(9)]
    public async Task NineIndependentFunctoidsMatchIntermediate(int scriptCount)
    {
        var token = TestContext.Current.CancellationToken;
        var functoids = new List<XElement>();
        var links = new List<XElement>();
        for (var index = 0; index < 9; index++)
        {
            var id = 100 + index;
            var input = index + 1;
            var script = index < scriptCount;
            var functoid = Functoid(id, script ? 260 : 110, Parameter("link", input.ToString(), 0));
            if (script) functoid.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), $"public string F{index}(string a) {{ return a; }}")));
            functoids.Add(functoid);
            links.Add(Link(Path("Order/Id"), id.ToString(), input));
            links.Add(Link(id.ToString(), Path($"Result/V{index}"), 20 + index));
        }
        var target = "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\" targetNamespace=\"urn:target\"><xs:element name=\"Result\"><xs:complexType><xs:sequence>"
            + string.Concat(Enumerable.Range(0, 9).Select(index => $"<xs:element name=\"V{index}\" type=\"xs:string\"/>"))
            + "</xs:sequence></xs:complexType></xs:element></xs:schema>";
        var map = Map(links, functoids.ToArray());
        string[] sources = [NativeMapImportTests.SourceXsd.Replace("<xs:element name=\"Item\" type=\"xs:string\" minOccurs=\"0\" maxOccurs=\"unbounded\" />", "", StringComparison.Ordinal)], targets = [target];
        Assert.True(BizTalkDirectScalarMapConverter.TryConvert(map, sources, targets, token, out var direct));
        Assert.NotNull(direct);
        var native = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, sources, targets, token, allowStubs: true);
        Assert.Equal(previous.MappingJson, direct.Shared.MappingJson);
        Assert.Equal(previous.ShapeJson, direct.Shared.ShapeJson);
        Assert.Equal(native.Warnings, direct.Warnings);
        Assert.Equal(native.PendingFunctions, direct.PendingFunctions);
        var completed = ParsedDataMapping.ReadMap(direct.Shared.MappingJson);
        foreach (var stub in completed.CustomFunctions)
            stub.Body = new() { Kind = "Parameter", Name = Assert.Single(stub.Parameters).Name };
        var authored = direct.Shared with { MappingJson = JsonSerializer.Serialize(completed, ParsedDataMapping.JsonOptions) };
        var output = await RunShared(authored, "<Order xmlns='urn:source'><Id>abc</Id></Order>", token);
        for (var index = 0; index < 9; index++)
            Assert.Equal(index < scriptCount ? "abc" : "ABC", output.Element($"V{index}")!.Value);
    }

    [Fact]
    public async Task SixtyFourScriptOutputsMatchIntermediateAtLinkBoundary()
    {
        var token = TestContext.Current.CancellationToken;
        var scripts = Enumerable.Range(0, 64).Select(index =>
        {
            var script = Functoid(100 + index, 260);
            script.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), $"public string F{index}() {{ return \"x\"; }}")));
            return script;
        }).ToArray();
        var links = Enumerable.Range(0, 64).Select(index => Link((100 + index).ToString(), Path($"Result/V{index}"), index + 1));
        var target = "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\" targetNamespace=\"urn:target\"><xs:element name=\"Result\"><xs:complexType><xs:sequence>"
            + string.Concat(Enumerable.Range(0, 64).Select(index => $"<xs:element name=\"V{index}\" type=\"xs:string\"/>"))
            + "</xs:sequence></xs:complexType></xs:element></xs:schema>";
        var map = Map(links, scripts);
        string[] sources = [NativeMapImportTests.SourceXsd.Replace("<xs:element name=\"Item\" type=\"xs:string\" minOccurs=\"0\" maxOccurs=\"unbounded\" />", "", StringComparison.Ordinal)], targets = [target];
        Assert.True(BizTalkDirectScalarMapConverter.TryConvert(map, sources, targets, token, out var direct));
        Assert.NotNull(direct);
        var native = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, sources, targets, token, allowStubs: true);
        Assert.Equal(previous.MappingJson, direct.Shared.MappingJson);
        Assert.Equal(previous.ShapeJson, direct.Shared.ShapeJson);
        Assert.Equal(native.Warnings, direct.Warnings);
        Assert.Equal(native.PendingFunctions, direct.PendingFunctions);
        var completed = ParsedDataMapping.ReadMap(direct.Shared.MappingJson);
        Assert.Equal(64, completed.CustomFunctions.Count);
        foreach (var stub in completed.CustomFunctions)
            stub.Body = new() { Kind = "Constant", Constant = "x" };
        var authored = direct.Shared with { MappingJson = JsonSerializer.Serialize(completed, ParsedDataMapping.JsonOptions) };
        var output = await RunShared(authored, "<Order xmlns='urn:source'><Id>1</Id></Order>", token);
        Assert.Equal(64, output.Elements().Count());
        Assert.All(output.Elements(), element => Assert.Equal("x", element.Value));
    }

    [Fact]
    public async Task IndependentScriptsPreserveRootAndRepeatedScopes()
    {
        var token = TestContext.Current.CancellationToken;
        var rootScript = Functoid(10, 260, Parameter("link", "1", 0));
        var rowScript = Functoid(20, 260, Parameter("link", "2", 0));
        rootScript.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string Root(string a) { return a; }")));
        rowScript.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string Row(string a) { return a; }")));
        var map = Map([Link(Path("Order/Id"), "10", 1), Link(Path("Order/Line/Qty"), "20", 2),
            Link(Path("Order/Line"), Path("Result/Row"), 3), Link("10", Path("Result/Number"), 4),
            Link("20", Path("Result/Row/Label"), 5), Link("20", Path("Result/Row/Copy"), 6)], rootScript, rowScript);
        var target = RepeatTarget.Replace("<xs:element name=\"Label\" type=\"xs:string\"/>", "<xs:element name=\"Label\" type=\"xs:string\"/><xs:element name=\"Copy\" type=\"xs:string\"/>", StringComparison.Ordinal);
        string[] sources = [RepeatSource], targets = [target];
        Assert.True(BizTalkDirectScalarMapConverter.TryConvert(map, sources, targets, token, out var direct));
        Assert.NotNull(direct);
        var native = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, sources, targets, token, allowStubs: true);
        Assert.Equal(previous.MappingJson, direct.Shared.MappingJson);
        Assert.Equal(previous.ShapeJson, direct.Shared.ShapeJson);
        Assert.Equal(native.Warnings, direct.Warnings);
        Assert.Equal(native.PendingFunctions, direct.PendingFunctions);
        var completed = ParsedDataMapping.ReadMap(direct.Shared.MappingJson);
        Assert.Equal(2, completed.CustomFunctions.Count);
        foreach (var stub in completed.CustomFunctions)
            stub.Body = new() { Kind = "Parameter", Name = Assert.Single(stub.Parameters).Name };
        var authored = direct.Shared with { MappingJson = JsonSerializer.Serialize(completed, ParsedDataMapping.JsonOptions) };
        var output = await RunShared(authored, "<Order xmlns='urn:source'><Id>x</Id><Line><Qty>a</Qty></Line><Line><Qty>b</Qty></Line></Order>", token);
        Assert.Equal("x", output.Element("Number")!.Value);
        Assert.Equal(new[] { "a", "b" }, output.Elements("Row").Select(row => row.Element("Label")!.Value));
        Assert.Equal(new[] { "a", "b" }, output.Elements("Row").Select(row => row.Element("Copy")!.Value));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConnectedScriptsAndBuiltInInputsMatchIntermediate(bool scriptToScript)
    {
        var token = TestContext.Current.CancellationToken;
        var first = Functoid(10, scriptToScript ? 260 : 107, Parameter("link", "1", 0));
        if (scriptToScript)
            first.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string First(string a) { return a; }")));
        else
            first.Element("Input-Parameters")!.Add(Parameter("constant", "suffix", 1));
        var second = Functoid(20, 260, Parameter("link", "2", 0));
        second.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string Second(string a) { return a; }")));
        var map = Map([Link(Path("Order/Id"), "10", 1), Link("10", "20", 2), Link("20", Path("Result/Number"), 3)], first, second);
        string[] sources = [NativeMapImportTests.SourceXsd.Replace("<xs:element name=\"Item\" type=\"xs:string\" minOccurs=\"0\" maxOccurs=\"unbounded\" />", "", StringComparison.Ordinal)], targets = [NativeMapImportTests.TargetXsd];
        Assert.True(BizTalkDirectScalarMapConverter.TryConvert(map, sources, targets, token, out var direct));
        Assert.NotNull(direct);
        var native = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, sources, targets, token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, sources, targets, token);
        Assert.Equal(previous.MappingJson, actual.Shared.MappingJson);
        Assert.Equal(previous.ShapeJson, actual.Shared.ShapeJson);
        Assert.Equal(native.Warnings, actual.Warnings);
        Assert.Equal(native.PendingFunctions, actual.PendingFunctions);
        var completed = ParsedDataMapping.ReadMap(actual.Shared.MappingJson);
        foreach (var stub in completed.CustomFunctions)
            stub.Body = new() { Kind = "Parameter", Name = Assert.Single(stub.Parameters).Name };
        var authored = actual.Shared with { MappingJson = JsonSerializer.Serialize(completed, ParsedDataMapping.JsonOptions) };
        var output = await RunShared(authored, "<Order xmlns='urn:source'><Id>x</Id></Order>", token);
        Assert.Equal(scriptToScript ? "x" : "xsuffix", output.Element("Number")!.Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IndependentScriptAndBuiltInComponentsMatchIntermediate(bool repeat)
    {
        var token = TestContext.Current.CancellationToken;
        var script = Functoid(10, 260, Parameter("link", "1", 0));
        script.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string F(string a) { return a; }")));
        var upper = Functoid(20, 110, Parameter("link", "2", 0));
        var links = new List<XElement> { Link(Path("Order/Id"), "10", 1), Link(repeat ? Path("Order/Line/Qty") : Path("Order/Optional"), "20", 2),
            Link("20", repeat ? Path("Result/Row/Label") : Path("Result/Text"), 3), Link("10", Path("Result/Number"), 4) };
        if (repeat) links.Add(Link(Path("Order/Line"), Path("Result/Row"), 5));
        var map = Map(links, upper, script);
        string[] sources = [repeat ? RepeatSource : NativeMapImportTests.SourceXsd.Replace("<xs:element name=\"Item\" type=\"xs:string\" minOccurs=\"0\" maxOccurs=\"unbounded\" />", "", StringComparison.Ordinal)];
        string[] targets = [repeat ? RepeatTarget : NativeMapImportTests.TargetXsd];
        Assert.True(BizTalkDirectScalarMapConverter.TryConvert(map, sources, targets, token, out var direct));
        Assert.NotNull(direct);
        var native = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, sources, targets, token, allowStubs: true);
        Assert.Equal(previous.MappingJson, direct.Shared.MappingJson);
        Assert.Equal(previous.ShapeJson, direct.Shared.ShapeJson);
        Assert.Equal(native.Warnings, direct.Warnings);
        Assert.Equal(native.PendingFunctions, direct.PendingFunctions);
        var completed = ParsedDataMapping.ReadMap(direct.Shared.MappingJson);
        var stub = Assert.Single(completed.CustomFunctions);
        stub.Body = new() { Kind = "Parameter", Name = Assert.Single(stub.Parameters).Name };
        var authored = direct.Shared with { MappingJson = JsonSerializer.Serialize(completed, ParsedDataMapping.JsonOptions) };
        var input = repeat ? "<Order xmlns='urn:source'><Id>x</Id><Line><Qty>abc</Qty></Line></Order>" : "<Order xmlns='urn:source'><Id>x</Id><Optional>abc</Optional></Order>";
        var output = await RunShared(authored, input, token);
        Assert.Equal("x", output.Element("Number")!.Value);
        Assert.Equal("ABC", (repeat ? output.Element("Row")!.Element("Label") : output.Element("Text"))!.Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SharedConnectedScriptExpressionsKeepIndependentRepeatScopes(bool withBuiltIn)
    {
        var token = TestContext.Current.CancellationToken;
        var inner = Functoid(10, 260, Parameter("link", "1", 0));
        var outer = Functoid(20, 260, Parameter("link", "2", 0), Parameter("link", "7", 1));
        inner.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string Inner(string a) { return a; }")));
        outer.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string Outer(string a, string b) { return a; }")));
        var links = new List<XElement> { Link(Path("Order/Id"), "10", 1), Link("10", "20", 2),
            Link(Path("Order/Line"), Path("Result/Row"), 3), Link("20", Path("Result/Row/Label"), 4),
            Link("10", Path("Result/Number"), 5), Link("20", Path("Result/Row/Copy"), 6),
            Link(withBuiltIn ? "30" : Path("Order/Line/Qty"), "20", 7) };
        var functoids = new List<XElement> { outer, inner };
        if (withBuiltIn)
        {
            links.Add(Link(Path("Order/Line/Qty"), "30", 8));
            functoids.Add(Functoid(30, 110, Parameter("link", "8", 0)));
        }
        var map = Map(links, functoids.ToArray());
        var target = RepeatTarget.Replace("<xs:element name=\"Label\" type=\"xs:string\"/>", "<xs:element name=\"Label\" type=\"xs:string\"/><xs:element name=\"Copy\" type=\"xs:string\"/>", StringComparison.Ordinal);
        string[] sources = [RepeatSource], targets = [target];
        Assert.True(BizTalkDirectScalarMapConverter.TryConvert(map, sources, targets, token, out var direct));
        Assert.NotNull(direct);
        var native = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, sources, targets, token, allowStubs: true);
        Assert.Equal(previous.MappingJson, direct.Shared.MappingJson);
        Assert.Equal(previous.ShapeJson, direct.Shared.ShapeJson);
        Assert.Equal(native.Warnings, direct.Warnings);
        Assert.Equal(native.PendingFunctions, direct.PendingFunctions);
        var completed = ParsedDataMapping.ReadMap(direct.Shared.MappingJson);
        foreach (var stub in completed.CustomFunctions)
            stub.Body = new() { Kind = "Parameter", Name = stub.Parameters[0].Name };
        var authored = direct.Shared with { MappingJson = JsonSerializer.Serialize(completed, ParsedDataMapping.JsonOptions) };
        var output = await RunShared(authored, "<Order xmlns='urn:source'><Id>x</Id><Line><Qty>a</Qty></Line><Line><Qty>b</Qty></Line></Order>", token);
        Assert.Equal("x", output.Element("Number")!.Value);
        Assert.Equal(new[] { "x", "x" }, output.Elements("Row").Select(row => row.Element("Label")!.Value));
        Assert.Equal(new[] { "x", "x" }, output.Elements("Row").Select(row => row.Element("Copy")!.Value));
    }

    [Fact]
    public void CyclicScriptsNeverProduceAPartialDirectMapping()
    {
        var token = TestContext.Current.CancellationToken;
        var first = Functoid(10, 260, Parameter("link", "2", 0));
        var second = Functoid(20, 260, Parameter("link", "1", 0));
        first.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string First(string a) { return a; }")));
        second.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string Second(string a) { return a; }")));
        var map = Map([Link("10", "20", 1), Link("20", "10", 2), Link("20", Path("Result/Number"), 3)], first, second);
        string[] sources = [NativeMapImportTests.SourceXsd.Replace("<xs:element name=\"Item\" type=\"xs:string\" minOccurs=\"0\" maxOccurs=\"unbounded\" />", "", StringComparison.Ordinal)], targets = [NativeMapImportTests.TargetXsd];
        Assert.False(BizTalkDirectScalarMapConverter.TryConvert(map, sources, targets, token, out var direct));
        Assert.Null(direct);
        Assert.Contains("cycle", Assert.Throws<ArgumentException>(() => BizTalkSharedMapConverter.Convert(map, sources, targets, token)).Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ScriptAndBuiltInConflictingTargetsAreRejected()
    {
        var token = TestContext.Current.CancellationToken;
        var script = Functoid(10, 260, Parameter("link", "1", 0));
        script.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string F(string a) { return a; }")));
        var upper = Functoid(20, 110, Parameter("link", "2", 0));
        var map = Map([Link(Path("Order/Id"), "10", 1), Link(Path("Order/Id"), "20", 2),
            Link("10", Path("Result/Number"), 3), Link("20", Path("Result/Number"), 4)], script, upper);
        string[] sources = [NativeMapImportTests.SourceXsd.Replace("<xs:element name=\"Item\" type=\"xs:string\" minOccurs=\"0\" maxOccurs=\"unbounded\" />", "", StringComparison.Ordinal)], targets = [NativeMapImportTests.TargetXsd];
        Assert.False(BizTalkDirectScalarMapConverter.TryConvert(map, sources, targets, token, out var direct));
        Assert.Null(direct);
        Assert.Throws<ArgumentException>(() => BizTalkSharedMapConverter.Convert(map, sources, targets, token));
    }

    [Fact]
    public async Task ScriptFeedingBuiltInMatchesIntermediateAndExecutes()
    {
        var token = TestContext.Current.CancellationToken;
        var script = Functoid(10, 260, Parameter("link", "1", 0));
        script.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string F(string a) { return a; }")));
        var upper = Functoid(20, 110, Parameter("link", "2", 0));
        var map = Map([Link(Path("Order/Id"), "10", 1), Link("10", "20", 2), Link("20", Path("Result/Number"), 3)], script, upper);
        string[] sources = [NativeMapImportTests.SourceXsd.Replace("<xs:element name=\"Item\" type=\"xs:string\" minOccurs=\"0\" maxOccurs=\"unbounded\" />", "", StringComparison.Ordinal)], targets = [NativeMapImportTests.TargetXsd];
        Assert.True(BizTalkDirectScalarMapConverter.TryConvert(map, sources, targets, token, out var direct));
        Assert.NotNull(direct);
        var native = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, sources, targets, token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, sources, targets, token);
        Assert.Equal(previous.MappingJson, actual.Shared.MappingJson);
        Assert.Equal(previous.ShapeJson, actual.Shared.ShapeJson);
        Assert.Equal(native.Warnings, actual.Warnings);
        Assert.Equal(native.PendingFunctions, actual.PendingFunctions);
        var completed = ParsedDataMapping.ReadMap(actual.Shared.MappingJson);
        var stub = Assert.Single(completed.CustomFunctions);
        stub.Body = new() { Kind = "Parameter", Name = Assert.Single(stub.Parameters).Name };
        var authored = actual.Shared with { MappingJson = JsonSerializer.Serialize(completed, ParsedDataMapping.JsonOptions) };
        var output = await RunShared(authored, "<Order xmlns='urn:source'><Id>abc</Id></Order>", token);
        Assert.Equal("ABC", output.Element("Number")!.Value);
    }

    [Fact]
    public async Task DirectScalarRecordCountFeedingScriptMatchesIntermediate()
    {
        var token = TestContext.Current.CancellationToken;
        var count = Functoid(10, 322, Parameter("link", "1", 0));
        var script = Functoid(20, 260, Parameter("link", "2", 0));
        script.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string F(string a) { return a; }")));
        var map = Map([Link(Path("Order/Id"), "10", 1), Link("10", "20", 2), Link("20", Path("Result/Number"), 3)], count, script);
        string[] sources = [NativeMapImportTests.SourceXsd.Replace("<xs:element name=\"Item\" type=\"xs:string\" minOccurs=\"0\" maxOccurs=\"unbounded\" />", "", StringComparison.Ordinal)], targets = [NativeMapImportTests.TargetXsd];
        Assert.True(BizTalkDirectScalarMapConverter.TryConvert(map, sources, targets, token, out var direct));
        Assert.NotNull(direct);
        var native = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, sources, targets, token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, sources, targets, token);
        Assert.Equal(previous.MappingJson, actual.Shared.MappingJson);
        Assert.Equal(previous.ShapeJson, actual.Shared.ShapeJson);
        Assert.Equal(native.Warnings, actual.Warnings);
        Assert.Equal(native.PendingFunctions, actual.PendingFunctions);
        var completed = ParsedDataMapping.ReadMap(actual.Shared.MappingJson);
        var stub = Assert.Single(completed.CustomFunctions);
        stub.Body = new() { Kind = "Parameter", Name = Assert.Single(stub.Parameters).Name };
        var authored = actual.Shared with { MappingJson = JsonSerializer.Serialize(completed, ParsedDataMapping.JsonOptions) };
        Assert.Equal("1", (await RunShared(authored, "<Order xmlns='urn:source'><Id>x</Id></Order>", token)).Element("Number")!.Value);
        Assert.Equal("0", (await RunShared(authored, "<Order xmlns='urn:source'/>", token)).Element("Number")!.Value);
    }

    [Fact]
    public async Task NestedRecordCountCanFeedScriptAndBuiltin()
    {
        var token = TestContext.Current.CancellationToken;
        const string source = "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema' targetNamespace='urn:source' elementFormDefault='qualified'><xs:element name='Order'><xs:complexType><xs:sequence><xs:element name='Group' minOccurs='0' maxOccurs='unbounded'><xs:complexType><xs:sequence><xs:element name='Item' minOccurs='0' maxOccurs='unbounded'><xs:complexType><xs:sequence><xs:element name='Value' type='xs:string' minOccurs='0'/></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:schema>";
        var count = Functoid(10, 322, Parameter("link", "1", 0));
        var script = Functoid(20, 260, Parameter("link", "2", 0));
        script.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string F(string a) { return a; }")));
        var add = Functoid(30, 118, Parameter("link", "3", 0), Parameter("constant", "1", 1));
        var map = Map([Link(Path("Order/Group/Item"), "10", 1), Link("10", "20", 2), Link("20", "30", 3), Link("30", Path("Result/Number"), 4)], count, script, add);
        string[] sources = [source], targets = [NativeMapImportTests.TargetXsd];
        Assert.True(BizTalkDirectScalarMapConverter.TryConvert(map, sources, targets, token, out var direct));
        Assert.NotNull(direct);
        var completed = ParsedDataMapping.ReadMap(direct.Shared.MappingJson);
        var stub = Assert.Single(completed.CustomFunctions);
        Assert.Contains("result of functoid 10", Assert.Single(stub.Usages), StringComparison.Ordinal);
        await Assert.ThrowsAsync<ArgumentException>(() => RunShared(direct.Shared, "<Order xmlns='urn:source'/>", token));
        stub.Body = new() { Kind = "Parameter", Name = Assert.Single(stub.Parameters).Name };
        var authored = direct.Shared with { MappingJson = JsonSerializer.Serialize(completed, ParsedDataMapping.JsonOptions) };
        Assert.Equal("4", (await RunShared(authored, "<Order xmlns='urn:source'><Group><Item/><Item/></Group><Group><Item/></Group></Order>", token)).Element("Number")!.Value);
        Assert.Equal("1", (await RunShared(authored, "<Order xmlns='urn:source'/>", token)).Element("Number")!.Value);
    }

    [Theory]
    [InlineData(324, "12", "0")]
    [InlineData(325, "12", "")]
    [InlineData(326, "12", "")]
    [InlineData(327, "12", "")]
    [InlineData(328, "12", "")]
    public async Task ScalarCumulativeFeedingScriptMatchesIntermediate(int fid, string present, string missing)
    {
        var token = TestContext.Current.CancellationToken;
        var cumulative = Functoid(10, fid, Parameter("link", "1", 0));
        var script = Functoid(20, 260, Parameter("link", "2", 0));
        script.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string F(string a) { return a; }")));
        var map = Map([Link(Path("Order/Id"), "10", 1), Link("10", "20", 2), Link("20", Path("Result/Number"), 3)], cumulative, script);
        string[] sources = [NativeMapImportTests.SourceXsd.Replace("<xs:element name=\"Item\" type=\"xs:string\" minOccurs=\"0\" maxOccurs=\"unbounded\" />", "", StringComparison.Ordinal)], targets = [NativeMapImportTests.TargetXsd];
        Assert.True(BizTalkDirectScalarMapConverter.TryConvert(map, sources, targets, token, out var direct));
        Assert.NotNull(direct);
        var native = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, sources, targets, token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, sources, targets, token);
        Assert.Equal(previous.MappingJson, actual.Shared.MappingJson);
        Assert.Equal(previous.ShapeJson, actual.Shared.ShapeJson);
        Assert.Equal(native.Warnings, actual.Warnings);
        Assert.Equal(native.PendingFunctions, actual.PendingFunctions);
        var completed = ParsedDataMapping.ReadMap(actual.Shared.MappingJson);
        var stub = Assert.Single(completed.CustomFunctions);
        stub.Body = new() { Kind = "Parameter", Name = Assert.Single(stub.Parameters).Name };
        var authored = actual.Shared with { MappingJson = JsonSerializer.Serialize(completed, ParsedDataMapping.JsonOptions) };
        Assert.Equal(present, (await RunShared(authored, "<Order xmlns='urn:source'><Id>12</Id></Order>", token)).Element("Number")!.Value);
        Assert.Equal(missing, (await RunShared(authored, "<Order xmlns='urn:source'/>", token)).Element("Number")!.Value);
    }

    [Fact]
    public async Task ScriptTargetInsideSingletonRecordFailsClosedUntilAuthored()
    {
        var token = TestContext.Current.CancellationToken;
        const string target = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:target">
              <xs:element name="Result"><xs:complexType><xs:sequence><xs:element name="Header" minOccurs="0">
                <xs:complexType><xs:sequence><xs:element name="Number" type="xs:string"/></xs:sequence></xs:complexType>
              </xs:element></xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        var script = Functoid(20, 260, Parameter("link", "1", 0));
        script.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string F(string a) { return a; }")));
        var map = Map([Link(Path("Order/Id"), "20", 1), Link("20", Path("Result/Header/Number"), 2)], script);
        string[] sources = [RepeatSource], targets = [target];
        Assert.True(BizTalkDirectScalarMapConverter.TryConvert(map, sources, targets, token, out var direct));
        Assert.NotNull(direct);
        var native = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
        Assert.Equal(native.Warnings, direct.Warnings);
        Assert.Equal(native.PendingFunctions, direct.PendingFunctions);
        await Assert.ThrowsAsync<ArgumentException>(() => RunShared(direct.Shared, "<Order xmlns='urn:source'><Id>12</Id></Order>", token));
        var completed = ParsedDataMapping.ReadMap(direct.Shared.MappingJson);
        var stub = Assert.Single(completed.CustomFunctions);
        stub.Body = new() { Kind = "Parameter", Name = Assert.Single(stub.Parameters).Name };
        var authored = direct.Shared with { MappingJson = JsonSerializer.Serialize(completed, ParsedDataMapping.JsonOptions) };
        Assert.Equal("12", (await RunShared(authored, "<Order xmlns='urn:source'><Id>12</Id></Order>", token)).Element("Header")!.Element("Number")!.Value);
    }

    [Fact]
    public async Task ScriptFeedingSingletonRecordGateFailsClosedUntilAuthored()
    {
        var token = TestContext.Current.CancellationToken;
        const string target = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:target">
              <xs:element name="Result"><xs:complexType><xs:sequence><xs:element name="Header" minOccurs="0">
                <xs:complexType><xs:sequence><xs:element name="Number" type="xs:string"/></xs:sequence></xs:complexType>
              </xs:element></xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        var script = Functoid(10, 260, Parameter("link", "1", 0));
        script.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string F(string a) { return a; }")));
        var gate = Functoid(20, 315, Parameter("link", "2", 0), Parameter("constant", "yes", 1));
        var map = Map([Link(Path("Order/Id"), "10", 1), Link("10", "20", 2), Link("20", Path("Result/Header"), 3),
            Link(Path("Order/Id"), Path("Result/Header/Number"), 4)], script, gate);
        string[] sources = [RepeatSource], targets = [target];
        Assert.True(BizTalkDirectScalarMapConverter.TryConvert(map, sources, targets, token, out var direct));
        Assert.NotNull(direct);
        var native = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, sources, targets, token, allowStubs: true);
        Assert.Equal(native.Warnings, direct.Warnings);
        Assert.Equal(native.PendingFunctions, direct.PendingFunctions);
        Assert.Equal(previous.MappingJson, direct.Shared.MappingJson);
        await Assert.ThrowsAsync<ArgumentException>(() => RunShared(direct.Shared, "<Order xmlns='urn:source'><Id>yes</Id></Order>", token));
        var completed = ParsedDataMapping.ReadMap(direct.Shared.MappingJson);
        var stub = Assert.Single(completed.CustomFunctions);
        stub.Body = new() { Kind = "Parameter", Name = Assert.Single(stub.Parameters).Name };
        var authored = direct.Shared with { MappingJson = JsonSerializer.Serialize(completed, ParsedDataMapping.JsonOptions) };
        Assert.Equal("yes", (await RunShared(authored, "<Order xmlns='urn:source'><Id>yes</Id></Order>", token)).Element("Header")!.Element("Number")!.Value);
        Assert.Null((await RunShared(authored, "<Order xmlns='urn:source'><Id>no</Id></Order>", token)).Element("Header"));
    }

    [Theory]
    [InlineData(322, "2")]
    [InlineData(323, "2")]
    [InlineData(324, "5")]
    public async Task RootSelectorFeedingSingletonGateScriptFailsClosedUntilAuthored(int fid, string expected)
    {
        var token = TestContext.Current.CancellationToken;
        const string target = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:target">
              <xs:element name="Result"><xs:complexType><xs:sequence><xs:element name="Header" minOccurs="0">
                <xs:complexType><xs:sequence><xs:element name="Number" type="xs:string"/></xs:sequence></xs:complexType>
              </xs:element></xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        var selector = fid == 323 ? Functoid(10, fid, Parameter("link", "1", 0), Parameter("constant", "1", 1))
            : Functoid(10, fid, Parameter("link", "1", 0));
        var script = Functoid(20, 260, Parameter("link", "2", 0));
        script.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string F(string a) { return a; }")));
        var gate = Functoid(30, 315, Parameter("link", "3", 0), Parameter("constant", expected, 1));
        var map = Map([Link(Path(fid == 322 ? "Order/Line" : "Order/Line/Qty"), "10", 1), Link("10", "20", 2),
            Link("20", "30", 3), Link("30", Path("Result/Header"), 4), Link(Path("Order/Id"), Path("Result/Header/Number"), 5)], selector, script, gate);
        string[] sources = [RepeatSource], targets = [target];
        Assert.True(BizTalkDirectScalarMapConverter.TryConvert(map, sources, targets, token, out var direct));
        Assert.NotNull(direct);
        var native = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
        Assert.Equal(native.Warnings, direct.Warnings);
        Assert.Equal(native.PendingFunctions, direct.PendingFunctions);
        const string input = "<Order xmlns='urn:source'><Id>x</Id><Line><Qty>2</Qty></Line><Line><Qty>3</Qty></Line></Order>";
        await Assert.ThrowsAsync<ArgumentException>(() => RunShared(direct.Shared, input, token));
        var completed = ParsedDataMapping.ReadMap(direct.Shared.MappingJson);
        var stub = Assert.Single(completed.CustomFunctions);
        stub.Body = new() { Kind = "Parameter", Name = Assert.Single(stub.Parameters).Name };
        var authored = direct.Shared with { MappingJson = JsonSerializer.Serialize(completed, ParsedDataMapping.JsonOptions) };
        Assert.Equal("x", (await RunShared(authored, input, token)).Element("Header")!.Element("Number")!.Value);
        Assert.Null((await RunShared(authored, "<Order xmlns='urn:source'><Id>x</Id></Order>", token)).Element("Header"));
    }

    [Fact]
    public async Task ScriptFeedingRangedSingletonGateFailsClosedUntilAuthored()
    {
        var token = TestContext.Current.CancellationToken;
        const string target = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:target">
              <xs:element name="Result"><xs:complexType><xs:sequence><xs:element name="Header" minOccurs="0">
                <xs:complexType><xs:sequence><xs:element name="Number" type="xs:string"/></xs:sequence></xs:complexType>
              </xs:element></xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        var script = Functoid(10, 260, Parameter("link", "1", 0));
        script.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string F(string a) { return a; }")));
        var gate = Functoid(20, 315, Parameter("link", "2", 0), Parameter("constant", "yes", 1));
        var map = Map([Link(Path("Order/Line/Qty"), "10", 1), Link("10", "20", 2), Link("20", Path("Result/Header"), 3),
            Link(Path("Order/Id"), Path("Result/Header/Number"), 4)], script, gate);
        string[] sources = [RepeatSource], targets = [target];
        Assert.True(BizTalkDirectScalarMapConverter.TryConvert(map, sources, targets, token, out var direct));
        Assert.NotNull(direct);
        var native = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, sources, targets, token, allowStubs: true);
        Assert.Equal(native.Warnings, direct.Warnings);
        Assert.Equal(native.PendingFunctions, direct.PendingFunctions);
        Assert.Equal(previous.MappingJson, direct.Shared.MappingJson);
        const string one = "<Order xmlns='urn:source'><Id>x</Id><Line><Qty>no</Qty></Line><Line><Qty>yes</Qty></Line></Order>";
        await Assert.ThrowsAsync<ArgumentException>(() => RunShared(direct.Shared, one, token));
        var completed = ParsedDataMapping.ReadMap(direct.Shared.MappingJson);
        var stub = Assert.Single(completed.CustomFunctions);
        stub.Body = new() { Kind = "Parameter", Name = Assert.Single(stub.Parameters).Name };
        var authored = direct.Shared with { MappingJson = JsonSerializer.Serialize(completed, ParsedDataMapping.JsonOptions) };
        Assert.Equal("x", (await RunShared(authored, one, token)).Element("Header")!.Element("Number")!.Value);
        Assert.Null((await RunShared(authored, "<Order xmlns='urn:source'><Id>x</Id><Line><Qty>no</Qty></Line></Order>", token)).Element("Header"));
        var failure = await Assert.ThrowsAnyAsync<Exception>(() => RunShared(authored, "<Order xmlns='urn:source'><Id>x</Id><Line><Qty>yes</Qty></Line><Line><Qty>yes</Qty></Line></Order>", token));
        Assert.Contains("more than one", failure.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public async Task RangedGateScriptReceivesSelectorAndCurrentRecord(bool countWithinRecord, bool cumulative, bool scalarOther)
    {
        var token = TestContext.Current.CancellationToken;
        var schema = XDocument.Parse(RepeatSource);
        XNamespace xs = "http://www.w3.org/2001/XMLSchema";
        var line = schema.Descendants(xs + "element").Single(element => (string?)element.Attribute("name") == "Line");
        var other = scalarOther
            ? new XElement(xs + "element", new XAttribute("name", "Other"), new XAttribute("type", "xs:string"), new XAttribute("minOccurs", "0"), new XAttribute("maxOccurs", "unbounded"))
            : new XElement(line);
        other.SetAttributeValue("name", "Other");
        if (countWithinRecord) line.Descendants(xs + "sequence").Single().Add(other);
        else line.AddAfterSelf(other);
        const string target = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:target">
              <xs:element name="Result"><xs:complexType><xs:sequence><xs:element name="Header" minOccurs="0">
                <xs:complexType><xs:sequence><xs:element name="Number" type="xs:string"/></xs:sequence></xs:complexType>
              </xs:element></xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        var selector = Functoid(10, cumulative ? 328 : 322, Parameter("link", "1", 0));
        var script = Functoid(20, 260, Parameter("link", "2", 0), Parameter("link", "3", 1));
        script.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string F(string a, string b) { return a + b; }")));
        var gate = Functoid(30, 315, Parameter("link", "4", 0), Parameter("constant", cumulative ? "yesyes" : "2yes", 1));
        var map = Map([Link(Path(cumulative ? "Order/Line/Qty" : countWithinRecord ? "Order/Line/Other" : "Order/Other"), "10", 1), Link("10", "20", 2), Link(Path("Order/Line/Qty"), "20", 3),
            Link("20", "30", 4), Link("30", Path("Result/Header"), 5), Link(Path("Order/Id"), Path("Result/Header/Number"), 6)], selector, script, gate);
        string[] sources = [schema.ToString()], targets = [target];
        Assert.True(BizTalkDirectScalarMapConverter.TryConvert(map, sources, targets, token, out var direct));
        Assert.NotNull(direct);
        var native = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
        Assert.Equal(native.Warnings, direct.Warnings);
        Assert.Equal(native.PendingFunctions, direct.PendingFunctions);
        string Line(string value, int count) => $"<Line><Qty>{value}</Qty>{(countWithinRecord ? string.Concat(Enumerable.Repeat("<Other/>", count)) : "")}</Line>";
        string Input(string lines, int count) => $"<Order xmlns='urn:source'><Id>x</Id>{lines}{(countWithinRecord ? "" : string.Concat(Enumerable.Repeat("<Other/>", count)))}</Order>";
        var input = Input(Line("no", 1) + Line("yes", 2), 2);
        await Assert.ThrowsAsync<ArgumentException>(() => RunShared(direct.Shared, input, token));
        var completed = ParsedDataMapping.ReadMap(direct.Shared.MappingJson);
        var stub = Assert.Single(completed.CustomFunctions);
        stub.Body = new() { Kind = "Function", Function = "StringConcat", Arguments = stub.Parameters.Select(parameter => new ParsedDataFormulaExpression { Kind = "Parameter", Name = parameter.Name }).ToList() };
        var authored = direct.Shared with { MappingJson = JsonSerializer.Serialize(completed, ParsedDataMapping.JsonOptions) };
        Assert.Equal("x", (await RunShared(authored, input, token)).Element("Header")!.Element("Number")!.Value);
        Assert.Null((await RunShared(authored, Input(Line(cumulative ? "no" : "yes", 1), 1), token)).Element("Header"));
        if (countWithinRecord && !cumulative)
            Assert.Null((await RunShared(authored, Input(Line("yes", 0) + Line("no", 2), 2), token)).Element("Header"));
        var duplicates = Input(Line("yes", 2) + Line("yes", 2), 2);
        Assert.Contains("more than one", (await Assert.ThrowsAnyAsync<Exception>(() => RunShared(authored, duplicates, token))).ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RangedGateScriptReceivesRootAndCurrentRecordArguments()
    {
        var token = TestContext.Current.CancellationToken;
        const string target = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:target">
              <xs:element name="Result"><xs:complexType><xs:sequence><xs:element name="Header" minOccurs="0">
                <xs:complexType><xs:sequence><xs:element name="Number" type="xs:string"/></xs:sequence></xs:complexType>
              </xs:element></xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        var script = Functoid(10, 260, Parameter("link", "1", 0), Parameter("link", "5", 1));
        script.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string F(string a, string b) { return a + b; }")));
        var gate = Functoid(20, 315, Parameter("link", "2", 0), Parameter("constant", "yesx", 1));
        var map = Map([Link(Path("Order/Line/Qty"), "10", 1), Link("10", "20", 2), Link("20", Path("Result/Header"), 3),
            Link(Path("Order/Id"), Path("Result/Header/Number"), 4), Link(Path("Order/Id"), "10", 5)], script, gate);
        string[] sources = [RepeatSource], targets = [target];
        Assert.True(BizTalkDirectScalarMapConverter.TryConvert(map, sources, targets, token, out var direct));
        Assert.NotNull(direct);
        var native = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
        Assert.Equal(native.Warnings, direct.Warnings);
        Assert.Equal(native.PendingFunctions, direct.PendingFunctions);
        const string input = "<Order xmlns='urn:source'><Id>x</Id><Line><Qty>no</Qty></Line><Line><Qty>yes</Qty></Line></Order>";
        await Assert.ThrowsAsync<ArgumentException>(() => RunShared(direct.Shared, input, token));
        var completed = ParsedDataMapping.ReadMap(direct.Shared.MappingJson);
        var stub = Assert.Single(completed.CustomFunctions);
        stub.Body = new() { Kind = "Function", Function = "StringConcat", Arguments = stub.Parameters.Select(parameter => new ParsedDataFormulaExpression { Kind = "Parameter", Name = parameter.Name }).ToList() };
        var authored = direct.Shared with { MappingJson = JsonSerializer.Serialize(completed, ParsedDataMapping.JsonOptions) };
        Assert.Equal("x", (await RunShared(authored, input, token)).Element("Header")!.Element("Number")!.Value);
        Assert.Null((await RunShared(authored, "<Order xmlns='urn:source'><Id>other</Id><Line><Qty>yes</Qty></Line></Order>", token)).Element("Header"));
    }

    [Theory]
    [InlineData(false, "2", false)]
    [InlineData(true, "2", false)]
    [InlineData(true, "0", false)]
    [InlineData(false, "2", true)]
    [InlineData(true, "2", true)]
    [InlineData(true, "0", true)]
    public async Task IndexFeedingScriptMatchesIntermediate(bool dynamicIndex, string selectedIndex, bool singletonAncestor)
    {
        var token = TestContext.Current.CancellationToken;
        var index = Functoid(10, 323, Parameter("link", "1", 0), dynamicIndex ? Parameter("link", "4", 1) : Parameter("constant", selectedIndex, 1));
        var script = Functoid(20, 260, Parameter("link", "2", 0));
        script.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string F(string a) { return a; }")));
        var links = new List<XElement> { Link(Path(singletonAncestor ? "Order/Group/Line/Qty" : "Order/Line/Qty"), "10", 1), Link("10", "20", 2), Link("20", Path("Result/Number"), 3) };
        if (dynamicIndex) links.Add(Link(Path("Order/Id"), "10", 4));
        var map = Map(links, script, index);
        var sourceDocument = XDocument.Parse(RepeatSource);
        if (singletonAncestor)
        {
            XNamespace xs = "http://www.w3.org/2001/XMLSchema";
            var line = sourceDocument.Descendants(xs + "element").Single(element => (string?)element.Attribute("name") == "Line");
            line.ReplaceWith(new XElement(xs + "element", new XAttribute("name", "Group"),
                new XElement(xs + "complexType", new XElement(xs + "sequence", new XElement(line)))));
        }
        string[] sources = [sourceDocument.ToString()], targets = [NativeMapImportTests.TargetXsd];
        Assert.True(BizTalkDirectScalarMapConverter.TryConvert(map, sources, targets, token, out var direct));
        Assert.NotNull(direct);
        var native = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, sources, targets, token, allowStubs: true);
        Assert.Equal(previous.MappingJson, direct.Shared.MappingJson);
        Assert.Equal(previous.ShapeJson, direct.Shared.ShapeJson);
        Assert.Equal(native.Warnings, direct.Warnings);
        Assert.Equal(native.PendingFunctions, direct.PendingFunctions);
        var completed = ParsedDataMapping.ReadMap(direct.Shared.MappingJson);
        var stub = Assert.Single(completed.CustomFunctions);
        stub.Body = new() { Kind = "Parameter", Name = Assert.Single(stub.Parameters).Name };
        var authored = direct.Shared with { MappingJson = JsonSerializer.Serialize(completed, ParsedDataMapping.JsonOptions) };
        var lines = "<Line><Qty>a</Qty></Line><Line><Qty>b</Qty></Line>";
        var output = await RunShared(authored, $"<Order xmlns='urn:source'><Id>{selectedIndex}</Id>{(singletonAncestor ? "<Group>" + lines + "</Group>" : lines)}</Order>", token);
        Assert.Equal(selectedIndex == "2" ? "b" : "", output.Element("Number")!.Value);
    }

    [Theory]
    [InlineData(322, "2")]
    [InlineData(324, "30")]
    public async Task RepeatedSourceAggregateFeedingFlatScriptMatchesIntermediate(int fid, string expected)
    {
        var token = TestContext.Current.CancellationToken;
        var aggregate = Functoid(10, fid, Parameter("link", "1", 0));
        var script = Functoid(20, 260, Parameter("link", "2", 0));
        script.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string F(string a) { return a; }")));
        var map = Map([Link(Path(fid == 322 ? "Order/Line" : "Order/Line/Qty"), "10", 1), Link("10", "20", 2), Link("20", Path("Result/Number"), 3)], aggregate, script);
        string[] sources = [RepeatSource], targets = [NativeMapImportTests.TargetXsd];
        Assert.True(BizTalkDirectScalarMapConverter.TryConvert(map, sources, targets, token, out var direct));
        Assert.NotNull(direct);
        var native = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, sources, targets, token, allowStubs: true);
        Assert.Equal(previous.MappingJson, direct.Shared.MappingJson);
        Assert.Equal(previous.ShapeJson, direct.Shared.ShapeJson);
        Assert.Equal(native.Warnings, direct.Warnings);
        Assert.Equal(native.PendingFunctions, direct.PendingFunctions);
        var completed = ParsedDataMapping.ReadMap(direct.Shared.MappingJson);
        var stub = Assert.Single(completed.CustomFunctions);
        stub.Body = new() { Kind = "Parameter", Name = Assert.Single(stub.Parameters).Name };
        var authored = direct.Shared with { MappingJson = JsonSerializer.Serialize(completed, ParsedDataMapping.JsonOptions) };
        var output = await RunShared(authored, "<Order xmlns='urn:source'><Id>x</Id><Line><Qty>10</Qty></Line><Line><Qty>20</Qty></Line></Order>", token);
        Assert.Equal(expected, output.Element("Number")!.Value);
        var empty = await RunShared(authored, "<Order xmlns='urn:source'><Id>x</Id></Order>", token);
        Assert.Equal("0", empty.Element("Number")!.Value);
    }

    [Theory]
    [InlineData(322, "1", "0")]
    [InlineData(324, "12", "0")]
    public async Task ScopedAggregateFeedingScriptMatchesIntermediate(int fid, string present, string missing)
    {
        var token = TestContext.Current.CancellationToken;
        var aggregate = Functoid(10, fid, Parameter("link", "1", 0));
        var script = Functoid(20, 260, Parameter("link", "2", 0));
        script.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string F(string a) { return a; }")));
        var map = Map([Link(Path("Order/Line/Qty"), "10", 1), Link("10", "20", 2),
            Link("20", Path("Result/Row/Label"), 3), Link(Path("Order/Line"), Path("Result/Row"), 4)], aggregate, script);
        string[] sources = [RepeatSource], targets = [RepeatTarget];
        Assert.True(BizTalkDirectScalarMapConverter.TryConvert(map, sources, targets, token, out var direct));
        Assert.NotNull(direct);
        var native = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, sources, targets, token, allowStubs: true);
        Assert.Equal(previous.MappingJson, direct.Shared.MappingJson);
        Assert.Equal(previous.ShapeJson, direct.Shared.ShapeJson);
        Assert.Equal(native.Warnings, direct.Warnings);
        Assert.Equal(native.PendingFunctions, direct.PendingFunctions);
        var completed = ParsedDataMapping.ReadMap(direct.Shared.MappingJson);
        var stub = Assert.Single(completed.CustomFunctions);
        stub.Body = new() { Kind = "Parameter", Name = Assert.Single(stub.Parameters).Name };
        var authored = direct.Shared with { MappingJson = JsonSerializer.Serialize(completed, ParsedDataMapping.JsonOptions) };
        var output = await RunShared(authored, "<Order xmlns='urn:source'><Id>x</Id><Line><Qty>12</Qty></Line><Line/></Order>", token);
        Assert.Equal(new[] { present, missing }, output.Elements("Row").Select(row => row.Element("Label")!.Value));
    }

    [Fact]
    public async Task IterationFeedingScriptMatchesIntermediateAndRecordPositions()
    {
        var token = TestContext.Current.CancellationToken;
        var iteration = Functoid(10, 474, Parameter("link", "1", 0));
        var script = Functoid(20, 260, Parameter("link", "2", 0));
        script.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string F(string a) { return a; }")));
        var map = Map([Link(Path("Order/Line"), "10", 1), Link("10", "20", 2),
            Link("20", Path("Result/Row/Label"), 3), Link(Path("Order/Line"), Path("Result/Row"), 4)], iteration, script);
        string[] sources = [RepeatSource], targets = [RepeatTarget];
        Assert.True(BizTalkDirectScalarMapConverter.TryConvert(map, sources, targets, token, out var direct));
        Assert.NotNull(direct);
        var native = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, sources, targets, token, allowStubs: true);
        Assert.Equal(previous.MappingJson, direct.Shared.MappingJson);
        Assert.Equal(previous.ShapeJson, direct.Shared.ShapeJson);
        Assert.Equal(native.Warnings, direct.Warnings);
        Assert.Equal(native.PendingFunctions, direct.PendingFunctions);
        var completed = ParsedDataMapping.ReadMap(direct.Shared.MappingJson);
        var stub = Assert.Single(completed.CustomFunctions);
        stub.Body = new() { Kind = "Parameter", Name = Assert.Single(stub.Parameters).Name };
        var authored = direct.Shared with { MappingJson = JsonSerializer.Serialize(completed, ParsedDataMapping.JsonOptions) };
        var output = await RunShared(authored, "<Order xmlns='urn:source'><Id>x</Id><Line><Qty>a</Qty></Line><Line><Qty>b</Qty></Line></Order>", token);
        Assert.Equal(new[] { "1", "2" }, output.Elements("Row").Select(row => row.Element("Label")!.Value));
    }

    [Fact]
    public async Task ScriptFeedingLogicalRecordGateMatchesIntermediate()
    {
        var token = TestContext.Current.CancellationToken;
        var script = Functoid(10, 260, Parameter("link", "1", 0));
        script.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string F(string a) { return a; }")));
        var gate = Functoid(20, 315, Parameter("link", "2", 0), Parameter("constant", "a", 1));
        var map = Map([Link(Path("Order/Line/Qty"), "10", 1), Link("10", "20", 2), Link("20", Path("Result/Row"), 3),
            Link(Path("Order/Line"), Path("Result/Row"), 4), Link(Path("Order/Line/Qty"), Path("Result/Row/Label"), 5)], script, gate);
        string[] sources = [RepeatSource], targets = [RepeatTarget];
        Assert.True(BizTalkDirectScalarMapConverter.TryConvert(map, sources, targets, token, out var direct));
        Assert.NotNull(direct);
        var native = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, sources, targets, token, allowStubs: true);
        Assert.Equal(previous.MappingJson, direct.Shared.MappingJson);
        Assert.Equal(previous.ShapeJson, direct.Shared.ShapeJson);
        Assert.Equal(native.Warnings, direct.Warnings);
        Assert.Equal(native.PendingFunctions, direct.PendingFunctions);
        var completed = ParsedDataMapping.ReadMap(direct.Shared.MappingJson);
        var stub = Assert.Single(completed.CustomFunctions);
        stub.Body = new() { Kind = "Parameter", Name = Assert.Single(stub.Parameters).Name };
        var authored = direct.Shared with { MappingJson = JsonSerializer.Serialize(completed, ParsedDataMapping.JsonOptions) };
        var output = await RunShared(authored, "<Order xmlns='urn:source'><Id>x</Id><Line><Qty>a</Qty></Line><Line><Qty>b</Qty></Line></Order>", token);
        Assert.Equal("a", Assert.Single(output.Elements("Row")).Element("Label")!.Value);
    }

    [Fact]
    public void ScalarScriptRegistrationPrecedesEarlierRecordGate()
    {
        var token = TestContext.Current.CancellationToken;
        var gateScript = Functoid(10, 260, Parameter("link", "1", 0));
        var scalarScript = Functoid(30, 260, Parameter("link", "5", 0));
        gateScript.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string F(string a) { return a.Trim(); }")));
        scalarScript.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string F(string a) { return a; }")));
        var gate = Functoid(20, 315, Parameter("link", "2", 0), Parameter("constant", "a", 1));
        var map = Map([Link(Path("Order/Line/Qty"), "10", 1), Link("10", "20", 2), Link("20", Path("Result/Row"), 3),
            Link(Path("Order/Line"), Path("Result/Row"), 4), Link(Path("Order/Id"), "30", 5), Link("30", Path("Result/Number"), 6),
            Link(Path("Order/Line/Qty"), Path("Result/Row/Label"), 7)], gateScript, gate, scalarScript);
        string[] sources = [RepeatSource], targets = [RepeatTarget];
        Assert.True(BizTalkDirectScalarMapConverter.TryConvert(map, sources, targets, token, out var direct));
        Assert.NotNull(direct);
        var native = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, sources, targets, token, allowStubs: true);
        Assert.Equal(previous.MappingJson, direct.Shared.MappingJson);
        Assert.Equal(previous.ShapeJson, direct.Shared.ShapeJson);
        Assert.Equal(native.Warnings, direct.Warnings);
        Assert.Equal(native.PendingFunctions, direct.PendingFunctions);
        Assert.Equal(new[] { "F", "F_2" }, direct.PendingFunctions);
    }

    [Theory]
    [InlineData(374, true)]
    [InlineData(375, true)]
    [InlineData(374, false)]
    [InlineData(375, false)]
    public async Task ValueMappingWithScriptMatchesIntermediateAndHonorsCondition(int fid, bool scriptCondition)
    {
        var token = TestContext.Current.CancellationToken;
        var script = Functoid(10, 260, Parameter("link", "1", 0));
        script.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string F(string a) { return a; }")));
        var condition = scriptCondition ? Parameter("link", "2", 0) : Parameter("link", "4", 0);
        var value = scriptCondition ? Parameter("constant", "value", 1) : Parameter("link", "2", 1);
        var valueMapping = Functoid(20, fid, condition, value);
        var links = new List<XElement> { Link(Path(scriptCondition ? "Order/Optional" : "Order/Id"), "10", 1),
            Link("10", "20", 2), Link("20", Path("Result/Number"), 3) };
        if (!scriptCondition) links.Add(Link(Path("Order/Optional"), "20", 4));
        var map = Map(links, script, valueMapping);
        string[] sources = [NativeMapImportTests.SourceXsd.Replace("<xs:element name=\"Item\" type=\"xs:string\" minOccurs=\"0\" maxOccurs=\"unbounded\" />", "", StringComparison.Ordinal)], targets = [NativeMapImportTests.TargetXsd];
        Assert.True(BizTalkDirectScalarMapConverter.TryConvert(map, sources, targets, token, out var direct));
        Assert.NotNull(direct);
        var native = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, sources, targets, token, allowStubs: true);
        Assert.Equal(previous.MappingJson, direct.Shared.MappingJson);
        Assert.Equal(previous.ShapeJson, direct.Shared.ShapeJson);
        Assert.Equal(native.Warnings, direct.Warnings);
        Assert.Equal(native.PendingFunctions, direct.PendingFunctions);
        var completed = ParsedDataMapping.ReadMap(direct.Shared.MappingJson);
        var stub = Assert.Single(completed.CustomFunctions);
        stub.Body = new() { Kind = "Parameter", Name = Assert.Single(stub.Parameters).Name };
        var authored = direct.Shared with { MappingJson = JsonSerializer.Serialize(completed, ParsedDataMapping.JsonOptions) };
        var yes = await RunShared(authored, "<Order xmlns='urn:source'><Id>x</Id><Optional>true</Optional></Order>", token);
        var no = await RunShared(authored, "<Order xmlns='urn:source'><Id>x</Id><Optional>false</Optional></Order>", token);
        Assert.Equal(scriptCondition ? "value" : "x", yes.Element("Number")!.Value);
        Assert.Null(no.Element("Number"));
    }

    [Fact]
    public async Task ValueMappingWithScriptPreservesRepeatedConditionAndRootValue()
    {
        var token = TestContext.Current.CancellationToken;
        var script = Functoid(10, 260, Parameter("link", "1", 0));
        script.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string F(string a) { return a; }")));
        var valueMapping = Functoid(20, 374, Parameter("link", "2", 0), Parameter("link", "3", 1));
        var map = Map([Link(Path("Order/Line/Qty"), "10", 1), Link("10", "20", 2), Link(Path("Order/Id"), "20", 3),
            Link("20", Path("Result/Row/Label"), 4), Link(Path("Order/Line"), Path("Result/Row"), 5)], script, valueMapping);
        string[] sources = [RepeatSource], targets = [RepeatTarget];
        Assert.True(BizTalkDirectScalarMapConverter.TryConvert(map, sources, targets, token, out var direct));
        Assert.NotNull(direct);
        var native = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, sources, targets, token, allowStubs: true);
        Assert.Equal(previous.MappingJson, direct.Shared.MappingJson);
        Assert.Equal(previous.ShapeJson, direct.Shared.ShapeJson);
        Assert.Equal(native.Warnings, direct.Warnings);
        Assert.Equal(native.PendingFunctions, direct.PendingFunctions);
        var completed = ParsedDataMapping.ReadMap(direct.Shared.MappingJson);
        var stub = Assert.Single(completed.CustomFunctions);
        stub.Body = new() { Kind = "Parameter", Name = Assert.Single(stub.Parameters).Name };
        var authored = direct.Shared with { MappingJson = JsonSerializer.Serialize(completed, ParsedDataMapping.JsonOptions) };
        var output = await RunShared(authored, "<Order xmlns='urn:source'><Id>x</Id><Line><Qty>true</Qty></Line><Line><Qty>false</Qty></Line></Order>", token);
        var rows = output.Elements("Row").ToArray();
        Assert.Equal("x", rows[0].Element("Label")!.Value);
        Assert.Null(rows[1].Element("Label"));
    }

    [Fact]
    public void ValueMappingFeedingScriptFailsWithoutPartialResult()
    {
        var token = TestContext.Current.CancellationToken;
        var valueMapping = Functoid(10, 374, Parameter("constant", "true", 0), Parameter("link", "1", 1));
        var script = Functoid(20, 260, Parameter("link", "2", 0));
        script.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string F(string a) { return a; }")));
        var map = Map([Link(Path("Order/Id"), "10", 1), Link("10", "20", 2), Link("20", Path("Result/Number"), 3)], valueMapping, script);
        string[] sources = [NativeMapImportTests.SourceXsd.Replace("<xs:element name=\"Item\" type=\"xs:string\" minOccurs=\"0\" maxOccurs=\"unbounded\" />", "", StringComparison.Ordinal)], targets = [NativeMapImportTests.TargetXsd];
        Assert.False(BizTalkDirectScalarMapConverter.TryConvert(map, sources, targets, token, out var direct));
        Assert.Null(direct);
        Assert.Contains("Value Mapping", Assert.Throws<ArgumentException>(() => BizTalkSharedMapConverter.Convert(map, sources, targets, token)).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("RootScope", false)]
    [InlineData("ParentScope", false)]
    [InlineData("AnyRecord", false)]
    [InlineData("RootScope", true)]
    [InlineData("ParentScope", true)]
    [InlineData("AnyRecord", true)]
    public async Task ScriptNamedLikeSharedBuiltInGetsSafeCallableStub(string name, bool flat)
    {
        var token = TestContext.Current.CancellationToken;
        var script = Functoid(10, 260, Parameter("link", "1", 0));
        script.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), $"public string {name}(string a) {{ return a; }}")));
        var map = Map([Link(Path("Order/Id"), "10", 1), Link("10", Path("Result/Number"), 2)], script);
        var source = flat ? NativeMapImportTests.SourceXsd.Replace("<xs:element name=\"Item\" type=\"xs:string\" minOccurs=\"0\" maxOccurs=\"unbounded\" />", "", StringComparison.Ordinal) : NativeMapImportTests.SourceXsd;
        Assert.Equal(flat, BizTalkDirectScalarMapConverter.TryConvert(map, [source], [NativeMapImportTests.TargetXsd], token, out _));
        var result = BizTalkSharedMapConverter.Convert(map, [source], [NativeMapImportTests.TargetXsd], token);
        Assert.Equal(["Script_10"], result.PendingFunctions);
        var sharedMap = ParsedDataMapping.ReadMap(result.Shared.MappingJson);
        var stub = Assert.Single(sharedMap.CustomFunctions);
        Assert.Equal("Script_10", stub.Name);
        Assert.Contains(name, stub.OriginalSource, StringComparison.Ordinal);
        var error = await Assert.ThrowsAsync<ArgumentException>(() => RunShared(result.Shared, "<Order xmlns='urn:source'><Id>x</Id></Order>", token));
        Assert.Contains("unimplemented stub", error.Message, StringComparison.OrdinalIgnoreCase);
        stub.Body = new() { Kind = "Parameter", Name = Assert.Single(stub.Parameters).Name };
        var completed = result.Shared with { MappingJson = JsonSerializer.Serialize(sharedMap, ParsedDataMapping.JsonOptions) };
        var output = await RunShared(completed, "<Order xmlns='urn:source'><Id>x</Id></Order>", token);
        Assert.Equal("x", output.Element("Number")!.Value);
    }

    [Fact]
    public async Task ScriptInputCanDriveAnInferredRepeat()
    {
        var token = TestContext.Current.CancellationToken;
        var script = Functoid(10, 260, Parameter("link", "2", 0));
        script.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string F(string a) { return a; }")));
        var map = Map([Link(Path("Order/Id"), Path("Result/Number"), 1), Link(Path("Order/Line/Qty"), "10", 2), Link("10", Path("Result/Row/Label"), 3)], script);
        Assert.True(BizTalkDirectScalarMapConverter.TryConvert(map, [RepeatSource], [RepeatTarget], token, out var direct));
        Assert.NotNull(direct);
        var native = BizTalkNativeMapConverter.Convert(map, [RepeatSource], [RepeatTarget], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [RepeatSource], [RepeatTarget], token, allowStubs: true);
        Assert.Equal(previous.MappingJson, direct.Shared.MappingJson);
        Assert.Equal(previous.ShapeJson, direct.Shared.ShapeJson);
        Assert.Equal(native.Warnings, direct.Warnings);
        Assert.Contains(direct.Warnings, warning => warning.Contains("record link(s) were inferred", StringComparison.Ordinal));
        var completed = ParsedDataMapping.ReadMap(direct.Shared.MappingJson);
        var stub = Assert.Single(completed.CustomFunctions);
        stub.Body = new() { Kind = "Parameter", Name = Assert.Single(stub.Parameters).Name };
        var authored = direct.Shared with { MappingJson = JsonSerializer.Serialize(completed, ParsedDataMapping.JsonOptions) };
        var output = await RunShared(authored, "<Order xmlns='urn:source'><Id>7</Id><Line><Qty>a</Qty></Line><Line><Qty>b</Qty></Line></Order>", token);
        Assert.Equal(new[] { "a", "b" }, output.Elements("Row").Select(row => row.Element("Label")!.Value));
    }

    [Fact]
    public async Task ScriptWithLoopingFunctoidMatchesIntermediate()
    {
        var token = TestContext.Current.CancellationToken;
        var script = Functoid(10, 260, Parameter("link", "3", 0));
        script.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string F(string a) { return a; }")));
        var loop = Functoid(20, 424, Parameter("link", "2", 0));
        var map = Map([Link(Path("Order/Id"), Path("Result/Number"), 1), Link(Path("Order/Line"), "20", 2),
            Link("20", Path("Result/Row"), 4), Link(Path("Order/Line/Qty"), "10", 3), Link("10", Path("Result/Row/Label"), 5)], script, loop);
        Assert.True(BizTalkDirectScalarMapConverter.TryConvert(map, [RepeatSource], [RepeatTarget], token, out var direct));
        Assert.NotNull(direct);
        var native = BizTalkNativeMapConverter.Convert(map, [RepeatSource], [RepeatTarget], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [RepeatSource], [RepeatTarget], token, allowStubs: true);
        Assert.Equal(previous.MappingJson, direct.Shared.MappingJson);
        Assert.Equal(previous.ShapeJson, direct.Shared.ShapeJson);
        Assert.Equal(native.Warnings, direct.Warnings);
        Assert.Contains(direct.Warnings, warning => warning.Contains("Looping functoid", StringComparison.Ordinal));
        var completed = ParsedDataMapping.ReadMap(direct.Shared.MappingJson);
        var stub = Assert.Single(completed.CustomFunctions);
        stub.Body = new() { Kind = "Parameter", Name = Assert.Single(stub.Parameters).Name };
        var authored = direct.Shared with { MappingJson = JsonSerializer.Serialize(completed, ParsedDataMapping.JsonOptions) };
        var output = await RunShared(authored, "<Order xmlns='urn:source'><Id>7</Id><Line><Qty>a</Qty></Line><Line><Qty>b</Qty></Line></Order>", token);
        Assert.Equal(new[] { "a", "b" }, output.Elements("Row").Select(row => row.Element("Label")!.Value));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepeatedMixedScopeScriptStubFailsClosedAndCanBeImplemented(bool multipleTargets)
    {
        var token = TestContext.Current.CancellationToken;
        const string original = "public string JoinValues(string a, string b) { return a + b; }";
        var script = Functoid(10, 260, Parameter("link", "3", 0), Parameter("link", "4", 1));
        script.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), original)));
        var target = multipleTargets ? RepeatTarget.Replace("<xs:element name=\"Label\" type=\"xs:string\"/>", "<xs:element name=\"Label\" type=\"xs:string\"/><xs:element name=\"Copy\" type=\"xs:string\"/>", StringComparison.Ordinal) : RepeatTarget;
        var links = new List<XElement> {
            Link(Path("Order/Id"), Path("Result/Number"), 1), Link(Path("Order/Line"), Path("Result/Row"), 2),
            Link(Path("Order/Line/Qty"), "10", 3), Link(Path("Order/Id"), "10", 4), Link("10", Path("Result/Row/Label"), 5)
        };
        if (multipleTargets) links.Add(Link("10", Path("Result/Row/Copy"), 6));
        var map = Map(links, script);
        Assert.True(BizTalkDirectScalarMapConverter.TryConvert(map, [RepeatSource], [target], token, out var direct));
        Assert.NotNull(direct);
        var native = BizTalkNativeMapConverter.Convert(map, [RepeatSource], [target], token, embedSchemas: false);
        var old = XmlMappingSharedConverter.Convert(native.MappingJson, [RepeatSource], [target], token, allowStubs: true);
        Assert.Equal(old.MappingJson, direct.Shared.MappingJson);
        Assert.Equal(old.ShapeJson, direct.Shared.ShapeJson);
        Assert.Equal(native.Warnings, direct.Warnings);
        Assert.Equal(native.PendingFunctions, direct.PendingFunctions);
        var result = BizTalkSharedMapConverter.Convert(map, [RepeatSource], [target], token);
        Assert.Equal(["JoinValues"], result.PendingFunctions);
        var sharedMap = JsonSerializer.Deserialize<ParsedDataMap>(result.Shared.MappingJson, ParsedDataMapping.JsonOptions)!;
        var stub = Assert.Single(sharedMap.CustomFunctions);
        Assert.Equal(original, stub.OriginalSource);
        Assert.Equal("CSharp", stub.OriginalSourceLanguage);
        Assert.Null(stub.Body);
        Assert.Equal(2, stub.Parameters.Count);
        var error = await Assert.ThrowsAsync<ArgumentException>(() => RunShared(result.Shared, "<Order xmlns='urn:source'><Id>7</Id></Order>", token));
        Assert.Contains("unimplemented stub", error.Message, StringComparison.OrdinalIgnoreCase);
        stub.Body = new()
        {
            Kind = "Function", Function = "StringConcat",
            Arguments = stub.Parameters.Select(parameter => new ParsedDataFormulaExpression { Kind = "Parameter", Name = parameter.Name }).ToList()
        };
        var completed = result.Shared with { MappingJson = JsonSerializer.Serialize(sharedMap, ParsedDataMapping.JsonOptions) };
        var output = await RunShared(completed, "<Order xmlns='urn:source'><Id>7</Id><Line><Qty>a</Qty></Line><Line><Qty>b</Qty></Line></Order>", token);
        Assert.Equal(new[] { "a7", "b7" }, output.Elements("Row").Select(row => row.Element("Label")!.Value));
        if (multipleTargets) Assert.Equal(new[] { "a7", "b7" }, output.Elements("Row").Select(row => row.Element("Copy")!.Value));
    }

    [Theory]
    [InlineData("<Order xmlns='urn:source'><Id>7</Id><Line><Qty>a</Qty></Line><Line><Qty>b</Qty></Line></Order>")]
    [InlineData("<Order xmlns='urn:source'><Line><Qty>a</Qty></Line></Order>")]
    [InlineData("<Order xmlns='urn:source'><Id>7</Id></Order>")]
    public async Task MixedRepeatAndRootFormulaMatchesLegacy(string input)
    {
        var token = TestContext.Current.CancellationToken;
        var map = Map([
            Link(Path("Order/Id"), Path("Result/Number"), 1),
            Link(Path("Order/Line"), Path("Result/Row"), 2),
            Link(Path("Order/Line/Qty"), "10", 3), Link(Path("Order/Id"), "10", 4),
            Link("10", Path("Result/Row/Label"), 5)
        ], Functoid(10, 107, Parameter("link", "3", 0), Parameter("link", "4", 1)));
        var native = BizTalkNativeMapConverter.Convert(map, [RepeatSource], [RepeatTarget], token);
        var shared = BizTalkSharedMapConverter.Convert(map, [RepeatSource], [RepeatTarget], token);
        Assert.Contains("RootScope", shared.Shared.MappingJson, StringComparison.Ordinal);
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token)).Root!;
        EqualXml(expected, await RunShared(shared.Shared, input, token));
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
