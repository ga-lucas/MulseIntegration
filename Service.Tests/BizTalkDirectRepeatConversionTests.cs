using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Mulse.CompatibilityPack;
using Mulse.Modules;
using Mulse.Modules.BuiltIn.Render;
using Mulse.Modules.Mapping;
using Service.Mapping;

namespace Service.Tests;

public sealed class BizTalkDirectRepeatConversionTests
{
    private const string SourceSchema = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:source" elementFormDefault="qualified"><xs:element name="In"><xs:complexType><xs:sequence><xs:element name="Item" minOccurs="0" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Id" type="xs:string"/><xs:element name="Text" type="xs:string"/></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:schema>""";
    private const string TargetSchema = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:target" elementFormDefault="qualified"><xs:element name="Out"><xs:complexType><xs:sequence><xs:element name="Row" minOccurs="0" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Code" type="xs:string"/><xs:element name="Value" type="xs:string"/></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:schema>""";

    private static XElement Link(string from, string to, int id) => new("Link", new XAttribute("LinkID", id),
        new XAttribute("LinkFrom", NativeMapImportTests.Path(from)), new XAttribute("LinkTo", NativeMapImportTests.Path(to)));
    private static XDocument Map() => new(new XElement("mapsource", new XElement("SrcTree", new XAttribute("RootNode_Name", "In")),
        new XElement("TrgTree", new XAttribute("RootNode_Name", "Out")), new XElement("Pages", new XElement("Page", new XAttribute("Name", "page"),
            new XElement("Links", Link("In/Item/Text", "Out/Row/Value", 3), Link("In/Item", "Out/Row", 1), Link("In/Item/Id", "Out/Row/Code", 2))))));

    private static bool IsDirect(string map, string source = SourceSchema, string target = TargetSchema)
    {
        var type = typeof(BizTalkSharedMapConverter).Assembly.GetType("Service.Mapping.BizTalkDirectScalarMapConverter", throwOnError: true)!;
        var method = type.GetMethod("TryConvert", BindingFlags.NonPublic | BindingFlags.Static)!;
        object?[] args = [map, new[] { source }, new[] { target }, TestContext.Current.CancellationToken, null];
        var accepted = (bool)method.Invoke(null, args)!;
        Assert.Equal(accepted, args[4] is BizTalkSharedMapConversion);
        return accepted;
    }

    private static XDocument LoopMap()
    {
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == "1").Remove();
        links.Add(new XElement("Link", new XAttribute("LinkID", "1"), new XAttribute("LinkFrom", NativeMapImportTests.Path("In/Item")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "4"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Out/Row"))));
        links.AddAfterSelf(new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", "424"),
            new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "1"), new XAttribute("linkIndex", "0"))))));
        return document;
    }

    [Theory]
    [InlineData(322, "2", "1", "0")]
    [InlineData(324, "5", "4", "0")]
    [InlineData(325, "2.5", "4", "")]
    [InlineData(326, "2", "4", "")]
    [InlineData(327, "3", "4", "")]
    [InlineData(328, "23", "4", "")]
    public async Task RepeatedScalarAggregateInsidePairedRepeatMatchesLegacy(int fid, string first, string second, string third)
    {
        var token = TestContext.Current.CancellationToken;
        var source = SourceSchema.Replace("<xs:element name=\"Text\" type=\"xs:string\"/>", "<xs:element name=\"Text\" type=\"xs:string\"/><xs:element name=\"Tag\" type=\"xs:string\" minOccurs=\"0\" maxOccurs=\"unbounded\"/>", StringComparison.Ordinal);
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == "3").Remove();
        links.Add(new XElement("Link", new XAttribute("LinkID", "3"), new XAttribute("LinkFrom", NativeMapImportTests.Path("In/Item/Tag")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "4"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Out/Row/Value"))));
        links.AddAfterSelf(new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", fid),
            new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "3"), new XAttribute("linkIndex", "0"))))));
        var map = document.ToString();
        var native = BizTalkNativeMapConverter.Convert(map, [source], [TargetSchema], token, embedSchemas: false);
        Assert.True(IsDirect(map, source));
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [TargetSchema], token);
        Assert.Equal(native.Warnings, actual.Warnings);
        const string input = "<In xmlns='urn:source'><Item><Id>A</Id><Text>x</Text><Tag>2</Tag><Tag>3</Tag></Item><Item><Id>B</Id><Text>y</Text><Tag>4</Tag></Item><Item><Id>C</Id><Text>z</Text></Item></In>";
        var structured = StructuredXml.Parse(input, token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        var expected = new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token);
        Assert.True(MappingOutputComparison.Compare(output.ToString(SaveOptions.DisableFormatting), "XML", expected, "XML", token).Matches);
        Assert.Equal(new[] { first, second, third }, output.Root!.Elements().Select(row => row.Element(XName.Get("Value", "urn:target"))!.Value));
        var invalid = input.Replace("<Tag>2</Tag>", "<Tag>invalid</Tag>", StringComparison.Ordinal);
        var invalidStructured = StructuredXml.Parse(invalid, token).ToJsonString();
        var invalidRows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, invalidStructured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var invalidOutput = StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(invalidRows[0], token), token);
        var invalidExpected = new XmlMappingEngine(native.MappingJson).Transform(invalid, cancellationToken: token);
        Assert.True(MappingOutputComparison.Compare(invalidOutput, "XML", invalidExpected, "XML", token).Matches);
        links.Add(Link("In/Item/Tag", "Out/Row/Value", 5));
        Assert.False(IsDirect(document.ToString(), source));
    }

    [Theory]
    [InlineData(false, "<In xmlns='urn:source' code='c'><Header>h</Header><Item><Id>A</Id><Text>x</Text></Item><Item><Id>B</Id></Item><Footer>f</Footer></In>")]
    [InlineData(false, "<In xmlns='urn:source'/>")]
    [InlineData(true, "<In xmlns='urn:source' code='c'><Header>h</Header><Item><Id>A</Id><Text>x</Text></Item><Footer>f</Footer></In>")]
    [InlineData(true, "<In xmlns='urn:source'/>")]
    public async Task RootFieldsAndAttributesAlongsideRepeatMatchLegacy(bool formula, string input)
    {
        var token = TestContext.Current.CancellationToken;
        var source = SourceSchema.Replace("<xs:element name=\"Item\"", "<xs:element name=\"Header\" type=\"xs:string\" minOccurs=\"0\"/><xs:element name=\"Item\"", StringComparison.Ordinal)
            .Replace("</xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType>", "</xs:sequence></xs:complexType></xs:element><xs:element name=\"Footer\" type=\"xs:string\" minOccurs=\"0\"/></xs:sequence><xs:attribute name=\"code\" type=\"xs:string\"/></xs:complexType>", StringComparison.Ordinal);
        var target = TargetSchema.Replace("<xs:element name=\"Row\"", "<xs:element name=\"Head\" type=\"xs:string\"/><xs:element name=\"Row\"", StringComparison.Ordinal)
            .Replace("</xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType>", "</xs:sequence></xs:complexType></xs:element><xs:element name=\"Tail\" type=\"xs:string\"/></xs:sequence><xs:attribute name=\"outCode\" type=\"xs:string\"/></xs:complexType>", StringComparison.Ordinal);
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.Add(Link("In/Header", "Out/Head", 4), Link("In/Footer", "Out/Tail", 5), Link("In/@code", "Out/@outCode", 6));
        if (formula)
        {
            links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == "4").SetAttributeValue("LinkTo", "10");
            links.Add(new XElement("Link", new XAttribute("LinkID", "7"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Out/Head"))));
            links.AddAfterSelf(new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", "110"),
                new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "4"), new XAttribute("linkIndex", "0"))))));
        }
        var map = document.ToString();
        Assert.True(IsDirect(map, source, target));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [target], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [target], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        var structured = StructuredXml.Parse(input, token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        Assert.Equal((string?)expected.Root!.Attribute("outCode"), (string?)output.Root!.Attribute("outCode"));
        Assert.Equal(expected.Root.Elements().Select(element => (element.Name, element.Value)), output.Root.Elements().Select(element => (element.Name, element.Value)));
        Assert.Equal(expected.Root.Elements().Select(element => element.Elements().Select(child => (child.Name, child.Value)).ToArray()),
            output.Root.Elements().Select(element => element.Elements().Select(child => (child.Name, child.Value)).ToArray()));
    }

    [Theory]
    [InlineData(false, "<In xmlns='urn:source'><Header>H</Header><Item><Id>A</Id></Item><Item><Id>B</Id></Item></In>")]
    [InlineData(true, "<In xmlns='urn:source'><Item><Id>A</Id></Item></In>")]
    public async Task RootScalarLinkIntoRepeatMatchesLegacy(bool optional, string input)
    {
        var token = TestContext.Current.CancellationToken;
        var header = optional ? "<xs:element name=\"Header\" type=\"xs:string\" minOccurs=\"0\"/>" : "<xs:element name=\"Header\" type=\"xs:string\"/>";
        var source = SourceSchema.Replace("<xs:element name=\"Item\"", header + "<xs:element name=\"Item\"", StringComparison.Ordinal);
        var document = Map();
        document.Descendants("Link").Single(link => (string?)link.Attribute("LinkID") == "3").SetAttributeValue("LinkFrom", NativeMapImportTests.Path("In/Header"));
        var map = document.ToString();
        Assert.True(IsDirect(map, source));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        var structured = StructuredXml.Parse(input, token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        Assert.Equal(expected.Root!.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()),
            output.Root!.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()));
    }

    [Theory]
    [InlineData("<In xmlns='urn:source' code='K'><Item><Id>A</Id></Item></In>", "K")]
    [InlineData("<In xmlns='urn:source'><Item><Id>A</Id></Item></In>", null)]
    public async Task RootAttributeLinkIntoRepeatMatchesLegacy(string input, string? value)
    {
        var token = TestContext.Current.CancellationToken;
        var source = SourceSchema.Replace("</xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType>",
            "</xs:sequence></xs:complexType></xs:element></xs:sequence><xs:attribute name=\"code\" type=\"xs:string\"/></xs:complexType>", StringComparison.Ordinal);
        var document = Map();
        document.Descendants("Link").Single(link => (string?)link.Attribute("LinkID") == "3").SetAttributeValue("LinkFrom", NativeMapImportTests.Path("In/@code"));
        var map = document.ToString();
        Assert.True(IsDirect(map, source));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        var structured = StructuredXml.Parse(input, token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        var valueName = XName.Get("Value", "urn:target");
        Assert.Equal(expected.Root!.Elements().Select(row => row.Element(valueName)?.Value), output.Root!.Elements().Select(row => row.Element(valueName)?.Value));
        Assert.Equal(value, Assert.Single(output.Root.Elements()).Element(valueName)?.Value);
    }

    [Fact]
    public void RepeatedScalarLinkIntoRootDoesNotUseDirectImporter()
    {
        var target = TargetSchema.Replace("<xs:element name=\"Row\"", "<xs:element name=\"Head\" type=\"xs:string\"/><xs:element name=\"Row\"", StringComparison.Ordinal);
        var document = Map();
        document.Descendants("Links").Single().Add(Link("In/Item/Text", "Out/Head", 4));
        Assert.False(IsDirect(document.ToString(), SourceSchema, target));
    }

    [Fact]
    public void MixedRootAndRepeatFormulaUsesDirectImporter()
    {
        var source = SourceSchema.Replace("<xs:element name=\"Item\"", "<xs:element name=\"Header\" type=\"xs:string\"/><xs:element name=\"Item\"", StringComparison.Ordinal);
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == "3").SetAttributeValue("LinkTo", "10");
        links.Add(new XElement("Link", new XAttribute("LinkID", "4"), new XAttribute("LinkFrom", NativeMapImportTests.Path("In/Header")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "5"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Out/Row/Value"))));
        links.AddAfterSelf(new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", "107"),
            new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "3"), new XAttribute("linkIndex", "0")),
                new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "4"), new XAttribute("linkIndex", "1"))))));
        var map = document.ToString();
        Assert.True(IsDirect(map, source));
        var token = TestContext.Current.CancellationToken;
        var native = BizTalkNativeMapConverter.Convert(map, [source], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
    }

    [Fact]
    public async Task RequiredRootFixedValueAlongsideRepeatMatchesLegacy()
    {
        var token = TestContext.Current.CancellationToken;
        var target = TargetSchema.Replace("<xs:element name=\"Row\"", "<xs:element name=\"Head\" type=\"xs:string\" fixed=\"fixed\"/><xs:element name=\"Row\"", StringComparison.Ordinal);
        var map = Map().ToString();
        Assert.True(IsDirect(map, SourceSchema, target));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [target], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [target], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [target], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        var input = "<In xmlns='urn:source'><Item><Id>A</Id><Text>x</Text></Item></In>";
        var structured = StructuredXml.Parse(input, token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        Assert.Equal(expected.Root!.Elements().Select(element => (element.Name, element.Value)), output.Root!.Elements().Select(element => (element.Name, element.Value)));
        Assert.Equal("fixed", output.Root.Element(XName.Get("Head", "urn:target"))?.Value);
    }

    [Theory]
    [InlineData(false, "<In xmlns='urn:source'/>")]
    [InlineData(false, "<In xmlns='urn:source'><Item><Id>A</Id></Item><Item><Id>B</Id></Item></In>")]
    [InlineData(true, "<In xmlns='urn:source'><Item><Id>A</Id></Item><Item><Id>B</Id></Item></In>")]
    public async Task RequiredFixedValueInRepeatMatchesLegacy(bool inferred, string input)
    {
        var token = TestContext.Current.CancellationToken;
        var target = TargetSchema.Replace("name=\"Value\" type=\"xs:string\"", "name=\"Value\" type=\"xs:string\" fixed=\"F &amp; G\"", StringComparison.Ordinal);
        var document = Map();
        document.Descendants("Link").Where(link => (string?)link.Attribute("LinkID") == "3" || (inferred && (string?)link.Attribute("LinkID") == "1")).Remove();
        var map = document.ToString();
        Assert.True(IsDirect(map, SourceSchema, target));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [target], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [target], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [target], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        var structured = StructuredXml.Parse(input, token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        Assert.Equal(expected.Root!.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()),
            output.Root!.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()));
        Assert.All(output.Root.Elements(), row => Assert.Equal("F & G", row.Element(XName.Get("Value", "urn:target"))?.Value));
    }

    [Theory]
    [InlineData(false, "<In xmlns='urn:source'/>")]
    [InlineData(false, "<In xmlns='urn:source'><Item><Id>A</Id><Text>x</Text></Item><Item><Id>B</Id></Item></In>")]
    [InlineData(true, "<In xmlns='urn:source'/>")]
    [InlineData(true, "<In xmlns='urn:source'><Item><Id>A</Id><Text>x</Text></Item><Item><Id>B</Id></Item></In>")]
    public async Task FunctoidWithinRepeatMatchesPreviousArtifactsAndOutput(bool looping, string input)
    {
        var token = TestContext.Current.CancellationToken;
        var document = looping ? LoopMap() : Map();
        var links = document.Descendants("Links").Single();
        var inputLink = links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == "3");
        inputLink.SetAttributeValue("LinkTo", "20");
        links.Add(new XElement("Link", new XAttribute("LinkID", "5"), new XAttribute("LinkFrom", "20"), new XAttribute("LinkTo", NativeMapImportTests.Path("Out/Row/Value"))));
        var formula = new XElement("Functoid", new XAttribute("FunctoidID", "20"), new XAttribute("Functoid-FID", "107"),
            new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "3"), new XAttribute("linkIndex", "0")),
                new XElement("Parameter", new XAttribute("Type", "constant"), new XAttribute("Value", "!"), new XAttribute("linkIndex", "1"))));
        if (looping) document.Descendants("Functoids").Single().Add(formula);
        else links.AddAfterSelf(new XElement("Functoids", formula));
        var map = document.ToString();
        Assert.True(IsDirect(map));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(previous.Warnings, actual.Shared.Warnings);
        Assert.Equal(native.Warnings, actual.Warnings);
        var structured = StructuredXml.Parse(input, token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token,
            ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        Assert.Equal(expected.Root!.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()),
            output.Root!.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FormulaOnlyInputInfersRepeatAndMatchesLegacy(bool conditional)
    {
        var token = TestContext.Current.CancellationToken;
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.Elements("Link").Where(link => (string?)link.Attribute("LinkID") is "1" or "2").Remove();
        links.Elements("Link").Single().SetAttributeValue("LinkTo", "10");
        links.Add(new XElement("Link", new XAttribute("LinkID", "4"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Out/Row/Value"))));
        XElement Parameter(string type, string value, int index) => new("Parameter", new XAttribute("Type", type), new XAttribute("Value", value), new XAttribute("linkIndex", index));
        var parameters = conditional
            ? new XElement("Input-Parameters", Parameter("constant", "true", 0), Parameter("link", "3", 1))
            : new XElement("Input-Parameters", Parameter("link", "3", 0), Parameter("constant", "!", 1));
        links.AddAfterSelf(new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", conditional ? 374 : 107), parameters)));
        var map = document.ToString();
        Assert.True(IsDirect(map));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        Assert.Contains(actual.Warnings, warning => warning.Contains("record link(s) were inferred", StringComparison.Ordinal));
        const string input = "<In xmlns='urn:source'><Item><Text>x</Text></Item><Item><Text>y</Text></Item></In>";
        var structured = StructuredXml.Parse(input, token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        Assert.Equal(expected.Root!.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()),
            output.Root!.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()));
        Assert.Equal(conditional ? new[] { "x", "y" } : new[] { "x!", "y!" }, output.Root.Elements().Select(row => row.Element(XName.Get("Value", "urn:target"))!.Value));
    }

    [Fact]
    public void ConstantOnlyFormulaDoesNotInferARepeat()
    {
        var token = TestContext.Current.CancellationToken;
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.RemoveNodes();
        links.Add(new XElement("Link", new XAttribute("LinkID", "1"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Out/Row/Value"))));
        links.AddAfterSelf(new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", "107"),
            new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "constant"), new XAttribute("Value", "a"), new XAttribute("linkIndex", "0")),
                new XElement("Parameter", new XAttribute("Type", "constant"), new XAttribute("Value", "b"), new XAttribute("linkIndex", "1"))))));
        var map = document.ToString();
        Assert.False(IsDirect(map));
        NativeMapConversion? native = null;
        SharedXmlMappingConversion? previous = null;
        BizTalkSharedMapConversion? actual = null;
        var previousError = Record.Exception(() =>
        {
            native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [TargetSchema], token, embedSchemas: false);
            previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [TargetSchema], token, allowStubs: true);
        });
        var actualError = Record.Exception(() => actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [TargetSchema], token));
        Assert.Equal(previousError?.GetType(), actualError?.GetType());
        if (previousError is not null) Assert.Equal(previousError.Message, actualError!.Message);
        else
        {
            Assert.Equal(previous, actual!.Shared with { Warnings = previous!.Warnings });
            Assert.Equal(native!.Warnings, actual.Warnings);
        }
    }

    [Theory]
    [InlineData(374)]
    [InlineData(375)]
    public async Task ValueMappingWithNestedConditionInsideRepeatMatchesLegacy(int fid)
    {
        var token = TestContext.Current.CancellationToken;
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == "3").SetAttributeValue("LinkTo", "10");
        links.Add(new XElement("Link", new XAttribute("LinkID", "4"), new XAttribute("LinkFrom", NativeMapImportTests.Path("In/Item/Id")), new XAttribute("LinkTo", "20")),
            new XElement("Link", new XAttribute("LinkID", "5"), new XAttribute("LinkFrom", "20"), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "6"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Out/Row/Value"))));
        XElement Parameter(string type, string value, int index) => new("Parameter", new XAttribute("Type", type), new XAttribute("Value", value), new XAttribute("linkIndex", index));
        links.AddAfterSelf(new XElement("Functoids",
            new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", fid), new XElement("Input-Parameters", Parameter("link", "5", 0), Parameter("link", "3", 1))),
            new XElement("Functoid", new XAttribute("FunctoidID", "20"), new XAttribute("Functoid-FID", "315"), new XElement("Input-Parameters", Parameter("link", "4", 0), Parameter("constant", "A", 1)))));
        var map = document.ToString();
        Assert.True(IsDirect(map));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        const string input = "<In xmlns='urn:source'><Item><Id>A</Id><Text>x</Text></Item><Item><Id>B</Id><Text>y</Text></Item><Item><Id>A</Id></Item></In>";
        var structured = StructuredXml.Parse(input, token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        Assert.Equal(expected.Root!.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()),
            output.Root!.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()));
        var resultRows = output.Root.Elements(XName.Get("Row", "urn:target")).ToArray();
        Assert.Equal("x", resultRows[0].Element(XName.Get("Value", "urn:target"))!.Value);
        Assert.Null(resultRows[1].Element(XName.Get("Value", "urn:target")));
        Assert.Equal("", resultRows[2].Element(XName.Get("Value", "urn:target"))!.Value);
    }

    [Theory]
    [InlineData("yes", true)]
    [InlineData("no", false)]
    public async Task RootConditionControlsRepeatedValue(string header, bool expectedValue)
    {
        var token = TestContext.Current.CancellationToken;
        var source = SourceSchema.Replace("<xs:element name=\"Item\"", "<xs:element name=\"Header\" type=\"xs:string\"/><xs:element name=\"Item\"", StringComparison.Ordinal);
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == "3").SetAttributeValue("LinkTo", "10");
        links.Add(new XElement("Link", new XAttribute("LinkID", "4"), new XAttribute("LinkFrom", NativeMapImportTests.Path("In/Header")), new XAttribute("LinkTo", "20")),
            new XElement("Link", new XAttribute("LinkID", "5"), new XAttribute("LinkFrom", "20"), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "6"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Out/Row/Value"))));
        XElement Parameter(string type, string value, int index) => new("Parameter", new XAttribute("Type", type), new XAttribute("Value", value), new XAttribute("linkIndex", index));
        links.AddAfterSelf(new XElement("Functoids",
            new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", "374"), new XElement("Input-Parameters", Parameter("link", "5", 0), Parameter("link", "3", 1))),
            new XElement("Functoid", new XAttribute("FunctoidID", "20"), new XAttribute("Functoid-FID", "315"), new XElement("Input-Parameters", Parameter("link", "4", 0), Parameter("constant", "yes", 1)))));
        var map = document.ToString();
        Assert.True(IsDirect(map, source));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        var input = $"<In xmlns='urn:source'><Header>{header}</Header><Item><Id>A</Id><Text>x</Text></Item></In>";
        var structured = StructuredXml.Parse(input, token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        Assert.Equal(expected.Root!.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()),
            output.Root!.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()));
        Assert.Equal(expectedValue ? "x" : null, output.Root.Element(XName.Get("Row", "urn:target"))?.Element(XName.Get("Value", "urn:target"))?.Value);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task LogicalFunctoidGatesRepeatPerRecord(bool required, bool looping)
    {
        var token = TestContext.Current.CancellationToken;
        var target = required ? TargetSchema.Replace("name=\"Row\" minOccurs=\"0\"", "name=\"Row\" minOccurs=\"1\"", StringComparison.Ordinal) : TargetSchema;
        var document = looping ? LoopMap() : Map();
        var links = document.Descendants("Links").Single();
        links.Add(new XElement("Link", new XAttribute("LinkID", "5"), new XAttribute("LinkFrom", NativeMapImportTests.Path("In/Item/Id")), new XAttribute("LinkTo", "20")),
            new XElement("Link", new XAttribute("LinkID", "6"), new XAttribute("LinkFrom", "20"), new XAttribute("LinkTo", NativeMapImportTests.Path("Out/Row"))));
        var gate = new XElement("Functoid", new XAttribute("FunctoidID", "20"), new XAttribute("Functoid-FID", "315"),
            new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "5"), new XAttribute("linkIndex", "0")),
                new XElement("Parameter", new XAttribute("Type", "constant"), new XAttribute("Value", "A"), new XAttribute("linkIndex", "1"))));
        if (looping) document.Descendants("Functoids").Single().Add(gate); else links.AddAfterSelf(new XElement("Functoids", gate));
        var map = document.ToString();
        Assert.True(IsDirect(map, SourceSchema, target));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [target], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [target], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [target], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        var examples = new (string Input, string[] Values)[]
        {
            ("<In xmlns='urn:source'/>", []),
            ("<In xmlns='urn:source'><Item><Id>B</Id><Text>y</Text></Item></In>", []),
            ("<In xmlns='urn:source'><Item><Id>A</Id><Text>x</Text></Item><Item><Id>B</Id><Text>y</Text></Item><Item><Id>A</Id><Text>z</Text></Item></In>", ["x", "z"])
        };
        foreach (var (input, values) in examples)
        {
            var structured = StructuredXml.Parse(input, token).ToJsonString();
            var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
            var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
            var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
            Assert.Equal(expected.Root!.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()),
                output.Root!.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()));
            Assert.Equal(values, output.Root.Elements(XName.Get("Row", "urn:target")).Select(row => row.Element(XName.Get("Value", "urn:target"))!.Value));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordGateCanReadRootAndCurrentScalars(bool mixed)
    {
        var token = TestContext.Current.CancellationToken;
        var source = SourceSchema.Replace("<xs:element name=\"Item\"", "<xs:element name=\"Header\" type=\"xs:string\"/><xs:element name=\"Item\"", StringComparison.Ordinal);
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.Add(new XElement("Link", new XAttribute("LinkID", "5"), new XAttribute("LinkFrom", NativeMapImportTests.Path("In/Header")), new XAttribute("LinkTo", "20")),
            new XElement("Link", new XAttribute("LinkID", "6"), new XAttribute("LinkFrom", "20"), new XAttribute("LinkTo", NativeMapImportTests.Path("Out/Row"))));
        XElement Parameter(string type, string value, int index) => new("Parameter", new XAttribute("Type", type), new XAttribute("Value", value), new XAttribute("linkIndex", index));
        if (mixed) links.Add(new XElement("Link", new XAttribute("LinkID", "7"), new XAttribute("LinkFrom", NativeMapImportTests.Path("In/Item/Id")), new XAttribute("LinkTo", "20")));
        links.AddAfterSelf(new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "20"), new XAttribute("Functoid-FID", "315"),
            new XElement("Input-Parameters", Parameter("link", "5", 0), mixed ? Parameter("link", "7", 1) : Parameter("constant", "A", 1)))));
        var map = document.ToString();
        Assert.True(IsDirect(map, source));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        foreach (var header in new[] { "A", "B" })
        {
            var input = $"<In xmlns='urn:source'><Header>{header}</Header><Item><Id>A</Id><Text>x</Text></Item><Item><Id>B</Id><Text>y</Text></Item></In>";
            var structured = StructuredXml.Parse(input, token).ToJsonString();
            var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
            var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
            var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
            Assert.Equal(expected.Root!.Elements().Select(row => row.Element(XName.Get("Code", "urn:target"))?.Value),
                output.Root!.Elements().Select(row => row.Element(XName.Get("Code", "urn:target"))?.Value));
            Assert.Equal(mixed ? new[] { header } : header == "A" ? ["A", "B"] : Array.Empty<string>(),
                output.Root.Elements().Select(row => row.Element(XName.Get("Code", "urn:target"))!.Value));
        }
    }

    [Fact]
    public async Task FixedValuesInGatedRepeatAreEmittedOnlyForMatchingRecords()
    {
        var token = TestContext.Current.CancellationToken;
        var target = TargetSchema.Replace("name=\"Row\" minOccurs=\"0\"", "name=\"Row\" minOccurs=\"1\"", StringComparison.Ordinal)
            .Replace("name=\"Value\" type=\"xs:string\"", "name=\"Value\" type=\"xs:string\" fixed=\"fixed\"", StringComparison.Ordinal);
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == "3").Remove();
        links.Add(new XElement("Link", new XAttribute("LinkID", "5"), new XAttribute("LinkFrom", NativeMapImportTests.Path("In/Item/Id")), new XAttribute("LinkTo", "20")),
            new XElement("Link", new XAttribute("LinkID", "6"), new XAttribute("LinkFrom", "20"), new XAttribute("LinkTo", NativeMapImportTests.Path("Out/Row"))));
        links.AddAfterSelf(new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "20"), new XAttribute("Functoid-FID", "315"),
            new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "5"), new XAttribute("linkIndex", "0")),
                new XElement("Parameter", new XAttribute("Type", "constant"), new XAttribute("Value", "A"), new XAttribute("linkIndex", "1"))))));
        var map = document.ToString();
        Assert.True(IsDirect(map, SourceSchema, target));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [target], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [target], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [target], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        const string input = "<In xmlns='urn:source'><Item><Id>B</Id></Item><Item><Id>A</Id></Item></In>";
        var structured = StructuredXml.Parse(input, token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        Assert.Equal(expected.Root!.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()),
            output.Root!.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()));
        var emitted = Assert.Single(output.Root.Elements());
        Assert.Equal("fixed", emitted.Element(XName.Get("Value", "urn:target"))?.Value);
    }

    [Fact]
    public async Task RequiredFixedAttributeInRepeatMatchesLegacy()
    {
        var token = TestContext.Current.CancellationToken;
        var target = TargetSchema.Replace("</xs:sequence></xs:complexType></xs:element></xs:sequence>",
            "</xs:sequence><xs:attribute name=\"status\" type=\"xs:string\" use=\"required\" fixed=\"ok\"/></xs:complexType></xs:element></xs:sequence>", StringComparison.Ordinal);
        var map = Map().ToString();
        Assert.True(IsDirect(map, SourceSchema, target));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [target], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [target], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [target], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        const string input = "<In xmlns='urn:source'><Item><Id>A</Id><Text>x</Text></Item><Item><Id>B</Id></Item></In>";
        var structured = StructuredXml.Parse(input, token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        Assert.Equal(expected.Root!.Elements().Select(row => (string?)row.Attribute("status")), output.Root!.Elements().Select(row => (string?)row.Attribute("status")));
        Assert.Equal(expected.Root.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()),
            output.Root.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()));
        Assert.All(output.Root.Elements(), row => Assert.Equal("ok", (string?)row.Attribute("status")));
    }

    [Theory]
    [InlineData("fixed=\"F\"")]
    [InlineData("default=\"F\"")]
    [InlineData("fixed=\"F\" minOccurs=\"0\"")]
    public void LinkedOrUnsupportedRepeatSchemaValuesUseFallback(string constraint)
    {
        var target = TargetSchema.Replace("name=\"Value\" type=\"xs:string\"", $"name=\"Value\" type=\"xs:string\" {constraint}", StringComparison.Ordinal);
        Assert.False(IsDirect(Map().ToString(), SourceSchema, target));
    }

    [Fact]
    public async Task IterationCanGateRepeatedRecords()
    {
        var token = TestContext.Current.CancellationToken;
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.Add(new XElement("Link", new XAttribute("LinkID", "4"), new XAttribute("LinkFrom", NativeMapImportTests.Path("In/Item")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "5"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", "20")),
            new XElement("Link", new XAttribute("LinkID", "6"), new XAttribute("LinkFrom", "20"), new XAttribute("LinkTo", NativeMapImportTests.Path("Out/Row"))));
        XElement Parameter(string type, string value, int index) => new("Parameter", new XAttribute("Type", type), new XAttribute("Value", value), new XAttribute("linkIndex", index));
        links.AddAfterSelf(new XElement("Functoids",
            new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", "474"), new XElement("Input-Parameters", Parameter("link", "4", 0))),
            new XElement("Functoid", new XAttribute("FunctoidID", "20"), new XAttribute("Functoid-FID", "315"), new XElement("Input-Parameters", Parameter("link", "5", 0), Parameter("constant", "2", 1)))));
        var map = document.ToString();
        Assert.True(IsDirect(map));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        const string input = "<In xmlns='urn:source'><Item><Id>A</Id><Text>x</Text></Item><Item><Id>B</Id><Text>y</Text></Item><Item><Id>C</Id><Text>z</Text></Item></In>";
        var structured = StructuredXml.Parse(input, token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        Assert.Equal(expected.Root!.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()),
            output.Root!.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()));
        Assert.Equal("B", Assert.Single(output.Root.Elements()).Element(XName.Get("Code", "urn:target"))!.Value);
    }

    private static XDocument MassCopyMap()
    {
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.RemoveNodes();
        links.Add(new XElement("Link", new XAttribute("LinkID", "1"), new XAttribute("LinkFrom", NativeMapImportTests.Path("In/Item")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "2"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Out/Row"))));
        links.AddAfterSelf(new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", "802"),
            new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "1"), new XAttribute("linkIndex", "0"))))));
        return document;
    }

    [Fact]
    public async Task ScriptAlongsideMassCopyMatchesIntermediate()
    {
        var token = TestContext.Current.CancellationToken;
        var source = SourceSchema.Replace("<xs:element name=\"Item\"", "<xs:element name=\"Header\" type=\"xs:string\"/><xs:element name=\"Item\"", StringComparison.Ordinal);
        var target = TargetSchema.Replace("urn:target", "urn:source", StringComparison.Ordinal).Replace("name=\"Code\"", "name=\"Id\"", StringComparison.Ordinal)
            .Replace("name=\"Value\"", "name=\"Text\"", StringComparison.Ordinal)
            .Replace("<xs:element name=\"Row\"", "<xs:element name=\"Title\" type=\"xs:string\"/><xs:element name=\"Row\"", StringComparison.Ordinal);
        var document = MassCopyMap();
        var links = document.Descendants("Links").Single();
        links.Add(new XElement("Link", new XAttribute("LinkID", "3"), new XAttribute("LinkFrom", NativeMapImportTests.Path("In/Header")), new XAttribute("LinkTo", "20")),
            new XElement("Link", new XAttribute("LinkID", "4"), new XAttribute("LinkFrom", "20"), new XAttribute("LinkTo", NativeMapImportTests.Path("Out/Title"))));
        document.Descendants("Functoids").Single().Add(new XElement("Functoid", new XAttribute("FunctoidID", "20"), new XAttribute("Functoid-FID", "260"),
            new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "3"), new XAttribute("linkIndex", "0"))),
            new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string F(string a) { return a; }"))));
        var map = document.ToString();
        Assert.True(IsDirect(map, source, target));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [target], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [target], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        Assert.Equal(native.PendingFunctions, actual.PendingFunctions);
        var completed = ParsedDataMapping.ReadMap(actual.Shared.MappingJson);
        var stub = Assert.Single(completed.CustomFunctions);
        stub.Body = new() { Kind = "Parameter", Name = Assert.Single(stub.Parameters).Name };
        const string input = "<In xmlns='urn:source'><Header>H</Header><Item><Id>A</Id><Text>x</Text></Item></In>";
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(JsonSerializer.Serialize(completed, ParsedDataMapping.JsonOptions), StructuredXml.Parse(input, token).ToJsonString(), "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        XNamespace ns = "urn:source";
        Assert.Equal("H", output.Root!.Element(ns + "Title")!.Value);
        Assert.Equal("A", output.Root.Element(ns + "Row")!.Element(ns + "Id")!.Value);
        Assert.Equal("x", output.Root.Element(ns + "Row")!.Element(ns + "Text")!.Value);
    }

    [Theory]
    [InlineData("<In xmlns='urn:source'/>")]
    [InlineData("<In xmlns='urn:source'><Item><Id>A</Id><Text>x</Text></Item><Item><Id>B</Id></Item></In>")]
    public async Task MassCopyOfRepeatedRecordMatchesPreviousConversion(string input)
    {
        var token = TestContext.Current.CancellationToken;
        var source = SourceSchema.Replace("name=\"Text\" type=\"xs:string\"", "name=\"Text\" type=\"xs:string\" minOccurs=\"0\"", StringComparison.Ordinal);
        var target = TargetSchema.Replace("urn:target", "urn:source", StringComparison.Ordinal).Replace("name=\"Code\"", "name=\"Id\"", StringComparison.Ordinal)
            .Replace("name=\"Value\" type=\"xs:string\"", "name=\"Text\" type=\"xs:string\" minOccurs=\"0\"", StringComparison.Ordinal);
        var map = MassCopyMap().ToString();
        Assert.True(IsDirect(map, source, target));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [target], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [target], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        Assert.Contains(actual.Warnings, warning => warning.Contains("Mass Copy functoid(s) (FID 802) were expanded into 3", StringComparison.Ordinal));
        var structured = StructuredXml.Parse(input, token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        Assert.Equal(expected.Root!.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()),
            output.Root!.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()));
    }

    [Fact]
    public async Task MassCopyIncludesOptionalQualifiedAttributes()
    {
        var token = TestContext.Current.CancellationToken;
        XNamespace xs = "http://www.w3.org/2001/XMLSchema";
        string AddAttribute(string schema, string record)
        {
            var document = XDocument.Parse(schema);
            document.Root!.SetAttributeValue("attributeFormDefault", "qualified");
            document.Descendants(xs + "element").Single(element => (string?)element.Attribute("name") == record)
                .Element(xs + "complexType")!.Add(new XElement(xs + "attribute", new XAttribute("name", "kind"), new XAttribute("type", "xs:string")));
            return document.ToString();
        }
        var source = AddAttribute(SourceSchema, "Item");
        var target = AddAttribute(TargetSchema.Replace("urn:target", "urn:source", StringComparison.Ordinal).Replace("name=\"Code\"", "name=\"Id\"", StringComparison.Ordinal).Replace("name=\"Value\"", "name=\"Text\"", StringComparison.Ordinal), "Row");
        var map = MassCopyMap().ToString();
        Assert.True(IsDirect(map, source, target));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [target], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [target], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        const string input = "<In xmlns='urn:source' xmlns:s='urn:source'><Item s:kind='K'><Id>A</Id><Text>x</Text></Item><Item><Id>B</Id><Text>y</Text></Item></In>";
        var structured = StructuredXml.Parse(input, token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        Assert.Equal(expected.Root!.Elements().Select(row => row.Attributes().Where(attribute => !attribute.IsNamespaceDeclaration).Select(attribute => (attribute.Name, attribute.Value)).ToArray()),
            output.Root!.Elements().Select(row => row.Attributes().Where(attribute => !attribute.IsNamespaceDeclaration).Select(attribute => (attribute.Name, attribute.Value)).ToArray()));
        var outputRows = output.Root.Elements().ToArray();
        Assert.Equal("K", (string?)outputRows[0].Attribute(XName.Get("kind", "urn:source")));
        Assert.Null(outputRows[1].Attribute(XName.Get("kind", "urn:source")));
    }

    [Theory]
    [InlineData("different-schema")]
    [InlineData("duplicate-target")]
    [InlineData("bad-parameter")]
    [InlineData("whole-root")]
    public void AmbiguousMassCopyFallsBackWithoutDroppingLinks(string variant)
    {
        var token = TestContext.Current.CancellationToken;
        var target = TargetSchema.Replace("urn:target", "urn:source", StringComparison.Ordinal).Replace("name=\"Code\"", "name=\"Id\"", StringComparison.Ordinal).Replace("name=\"Value\"", "name=\"Text\"", StringComparison.Ordinal);
        var document = MassCopyMap();
        switch (variant)
        {
            case "different-schema": target = target.Replace("name=\"Text\"", "name=\"Other\"", StringComparison.Ordinal); break;
            case "duplicate-target": document.Descendants("Links").Single().Add(Link("In/Item/Id", "Out/Row/Id", 3)); break;
            case "bad-parameter": document.Descendants("Parameter").Single().SetAttributeValue("Value", "999"); break;
            case "whole-root": document.Descendants("Link").First().SetAttributeValue("LinkFrom", NativeMapImportTests.Path("In")); break;
        }
        var map = document.ToString();
        Assert.False(IsDirect(map, SourceSchema, target));
        NativeMapConversion? native = null;
        SharedXmlMappingConversion? previous = null;
        BizTalkSharedMapConversion? actual = null;
        var previousError = Record.Exception(() =>
        {
            native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [target], token, embedSchemas: false);
            previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [target], token, allowStubs: true);
        });
        var actualError = Record.Exception(() => actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [target], token));
        Assert.Equal(previousError?.GetType(), actualError?.GetType());
        if (previousError is not null) Assert.Equal(previousError.Message, actualError!.Message);
        else
        {
            Assert.Equal(previous, actual!.Shared with { Warnings = previous!.Warnings });
            Assert.Equal(native!.Warnings, actual.Warnings);
        }
    }

    [Theory]
    [InlineData("<In xmlns='urn:source'/>")]
    [InlineData("<In xmlns='urn:source'><Item><Id>A</Id><Text>x</Text></Item><Item><Id>B</Id></Item></In>")]
    public async Task LoopingFunctoidDirectlyProducesEquivalentSharedMapping(string input)
    {
        var token = TestContext.Current.CancellationToken;
        var map = LoopMap().ToString();
        Assert.True(IsDirect(map));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(previous.Warnings, actual.Shared.Warnings);
        Assert.Equal(native.Warnings, actual.Warnings);
        Assert.Equal(native.PendingFunctions, actual.PendingFunctions);
        Assert.Contains(actual.Warnings, warning => warning.Contains("Looping functoid(s) (FID 424)", StringComparison.Ordinal));
        var source = StructuredXml.Parse(input, token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, source, "Json", token,
            ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        Assert.Equal(expected.Root!.Name, output.Root!.Name);
        Assert.Equal(expected.Root.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()),
            output.Root.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()));
    }

    [Fact]
    public void LoopingWithOptionalAndOmittedTargetsPreservesWarningOrder()
    {
        var token = TestContext.Current.CancellationToken;
        var source = SourceSchema.Replace("name=\"Id\" type=\"xs:string\"", "name=\"Id\" type=\"xs:string\" minOccurs=\"0\"", StringComparison.Ordinal);
        var target = TargetSchema.Replace("name=\"Value\" type=\"xs:string\"/>", "name=\"Value\" type=\"xs:string\"/><xs:element name=\"Extra\" type=\"xs:string\"/>", StringComparison.Ordinal);
        var map = LoopMap().ToString();
        Assert.True(IsDirect(map, source, target));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [target], token);
        Assert.Equal(native.Warnings, actual.Warnings);
        Assert.Contains(actual.Warnings, warning => warning.Contains("optional source", StringComparison.Ordinal));
        Assert.Contains(actual.Warnings, warning => warning.Contains("required target element(s) have no link", StringComparison.Ordinal));
        Assert.Contains(actual.Warnings, warning => warning.Contains("Looping functoid(s)", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("bad-input")]
    [InlineData("bad-index")]
    [InlineData("cycle")]
    [InlineData("extra-input")]
    [InlineData("extra-output")]
    [InlineData("constant")]
    [InlineData("unknown-fid")]
    [InlineData("extra-functoid")]
    [InlineData("scalar-input")]
    public void AmbiguousOrUnsupportedFunctoidGraphsAreNotHandledDirectly(string variant)
    {
        var document = LoopMap();
        var links = document.Descendants("Links").Single();
        var functoid = document.Descendants("Functoid").Single();
        switch (variant)
        {
            case "bad-input": document.Descendants("Parameter").Single().SetAttributeValue("Value", "99"); break;
            case "bad-index": document.Descendants("Parameter").Single().SetAttributeValue("linkIndex", "1"); break;
            case "cycle": links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == "1").SetAttributeValue("LinkFrom", "10"); break;
            case "extra-input": links.Add(new XElement("Link", new XAttribute("LinkID", "5"), new XAttribute("LinkFrom", NativeMapImportTests.Path("In/Item")), new XAttribute("LinkTo", "10"))); break;
            case "extra-output": links.Add(new XElement("Link", new XAttribute("LinkID", "5"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Out/Row")))); break;
            case "constant": document.Descendants("Parameter").Single().SetAttributeValue("Type", "constant"); break;
            case "unknown-fid": functoid.SetAttributeValue("Functoid-FID", "107"); break;
            case "extra-functoid": functoid.AddAfterSelf(new XElement(functoid)); break;
            case "scalar-input": links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == "1").SetAttributeValue("LinkFrom", NativeMapImportTests.Path("In/Item/Id")); break;
        }
        Assert.False(IsDirect(document.ToString()));
    }

    [Theory]
    [InlineData("<In xmlns='urn:source'/>")]
    [InlineData("<In xmlns='urn:source'><Item><Id>A</Id><Text>x</Text></Item></In>")]
    [InlineData("<In xmlns='urn:source'><Item><Id>A</Id><Text>x</Text></Item><Item><Id>B</Id></Item></In>")]
    public async Task PairedRepeatMatchesExistingArtifactsAndGrouping(string input)
    {
        var token = TestContext.Current.CancellationToken;
        var map = Map().ToString();
        Assert.True(IsDirect(map));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(previous.Warnings, actual.Shared.Warnings);
        Assert.Equal(native.Warnings, actual.Warnings);
        Assert.Equal(native.PendingFunctions, actual.PendingFunctions);
        var source = StructuredXml.Parse(input, token);
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, source.ToJsonString(), "Json", token,
            ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        Assert.Equal(expected.Root!.Name, output.Root!.Name);
        Assert.Equal(expected.Root.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()),
            output.Root.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SingleRepeatIsInferredFromFieldLinksWithMatchingWarningsAndOutput(bool optionalSource, bool unmappedRequired)
    {
        var token = TestContext.Current.CancellationToken;
        var source = optionalSource ? SourceSchema.Replace("name=\"Id\" type=\"xs:string\"", "name=\"Id\" type=\"xs:string\" minOccurs=\"0\"", StringComparison.Ordinal) : SourceSchema;
        var target = unmappedRequired ? TargetSchema.Replace("name=\"Value\" type=\"xs:string\"/>", "name=\"Value\" type=\"xs:string\"/><xs:element name=\"Extra\" type=\"xs:string\"/>", StringComparison.Ordinal) : TargetSchema;
        var document = Map();
        document.Descendants("Link").Single(link => (string?)link.Attribute("LinkID") == "1").Remove();
        var map = document.ToString();
        Assert.True(IsDirect(map, source, target));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [target], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [target], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(previous.Warnings, actual.Shared.Warnings);
        Assert.Equal(native.Warnings, actual.Warnings);
        Assert.Equal(native.PendingFunctions, actual.PendingFunctions);
        Assert.Contains(actual.Warnings, warning => warning.Contains("record link(s) were inferred", StringComparison.Ordinal));
        Assert.Equal(optionalSource, actual.Warnings.Any(warning => warning.Contains("feed a required target from an optional source", StringComparison.Ordinal)));
        Assert.Equal(unmappedRequired, actual.Warnings.Any(warning => warning.Contains("required target element(s) have no link", StringComparison.Ordinal)));
        foreach (var input in new[] { "<In xmlns='urn:source'/>", "<In xmlns='urn:source'><Item><Id>A</Id><Text>x</Text></Item><Item><Text>y</Text></Item></In>" })
        {
            var structured = StructuredXml.Parse(input, token).ToJsonString();
            var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
            var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
            var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
            Assert.Equal(expected.Root!.Name, output.Root!.Name);
            Assert.Equal(expected.Root.Elements().Select(row => row.Elements().Select(field => (field.Name, field.Value)).ToArray()),
                output.Root.Elements().Select(row => row.Elements().Select(field => (field.Name, field.Value)).ToArray()));
        }
    }

    [Fact]
    public void UnqualifiedRepeatMatchesPreviousArtifacts()
    {
        var token = TestContext.Current.CancellationToken;
        var source = SourceSchema.Replace(" targetNamespace=\"urn:source\" elementFormDefault=\"qualified\"", "", StringComparison.Ordinal);
        var target = TargetSchema.Replace(" targetNamespace=\"urn:target\" elementFormDefault=\"qualified\"", "", StringComparison.Ordinal);
        var map = Map().ToString();
        Assert.True(IsDirect(map, source, target));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [target], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [target], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(previous.Warnings, actual.Shared.Warnings);
        Assert.Equal(native.Warnings, actual.Warnings);
    }

    [Fact]
    public async Task HttpNamespaceRepeatPreservesEscapedSelectors()
    {
        var token = TestContext.Current.CancellationToken;
        var source = SourceSchema.Replace("urn:source", "https://example.test/a~b/source", StringComparison.Ordinal);
        var target = TargetSchema.Replace("urn:target", "https://example.test/a~b/target", StringComparison.Ordinal);
        var map = Map().ToString();
        Assert.True(IsDirect(map, source, target));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [target], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [target], token).Shared;
        Assert.Equal(previous, actual with { Warnings = previous.Warnings });
        Assert.Equal(previous.Warnings, actual.Warnings);
        var input = StructuredXml.Parse("<In xmlns='https://example.test/a~b/source'><Item><Id>A</Id><Text>x</Text></Item></In>", token).ToJsonString();
        var records = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.MappingJson, input, "Json", token,
            ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.ShapeJson).Build(records[0], token), token));
        Assert.Equal("A", output.Root!.Element(XName.Get("Row", "https://example.test/a~b/target"))!.Element(XName.Get("Code", "https://example.test/a~b/target"))!.Value);
    }

    [Theory]
    [InlineData(false, "<In xmlns='urn:source'><Item><Text>x</Text></Item></In>")]
    [InlineData(true, "<In xmlns='urn:source'><Item><Text>x</Text></Item><Item><Id>B</Id><Text>y</Text></Item></In>")]
    public async Task OptionalTargetFieldsMatchPreviousSharedArtifacts(bool sourceOptional, string input)
    {
        var token = TestContext.Current.CancellationToken;
        var source = sourceOptional ? SourceSchema.Replace("name=\"Id\" type=\"xs:string\"", "name=\"Id\" type=\"xs:string\" minOccurs=\"0\"", StringComparison.Ordinal) : SourceSchema;
        var target = TargetSchema.Replace("name=\"Code\" type=\"xs:string\"", "name=\"Code\" type=\"xs:string\" minOccurs=\"0\"", StringComparison.Ordinal);
        var map = Map().ToString();
        Assert.True(IsDirect(map, source, target));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [target], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [target], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(previous.Warnings, actual.Shared.Warnings);
        Assert.Equal(native.Warnings, actual.Warnings);
        var structured = StructuredXml.Parse(input, token).ToJsonString();
        var records = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token,
            ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var actualXml = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(records[0], token), token));
        var previousXml = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        Assert.Equal(previousXml.Root!.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()),
            actualXml.Root!.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()));
    }

    [Fact]
    public async Task OptionalSourceToRequiredRepeatTargetPreservesWarningAndOmission()
    {
        var token = TestContext.Current.CancellationToken;
        var source = SourceSchema.Replace("name=\"Id\" type=\"xs:string\"", "name=\"Id\" type=\"xs:string\" minOccurs=\"0\"", StringComparison.Ordinal);
        var map = Map().ToString();
        Assert.True(IsDirect(map, source, TargetSchema));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        Assert.Contains(actual.Warnings, warning => warning.Contains("optional source", StringComparison.Ordinal));
        var input = StructuredXml.Parse("<In xmlns='urn:source'><Item><Text>x</Text></Item></In>", token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, input, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        Assert.Null(output.Root!.Element(XName.Get("Row", "urn:target"))!.Element(XName.Get("Code", "urn:target")));
    }

    [Fact]
    public void CancelledRepeatConversionDoesNotProduceAResult()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => BizTalkSharedMapConverter.Convert(Map().ToString(), [SourceSchema], [TargetSchema], cancellation.Token));
    }

    [Theory]
    [InlineData(9)]
    [InlineData(31)]
    [InlineData(32)]
    [InlineData(63)]
    [InlineData(64)]
    public async Task LargerRepeatMapsRespectBoundAndMatchPreviousConversion(int count)
    {
        var token = TestContext.Current.CancellationToken;
        string Schema(string root, string record, string ns) => $"<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema' targetNamespace='{ns}' elementFormDefault='qualified'><xs:element name='{root}'><xs:complexType><xs:sequence><xs:element name='{record}' minOccurs='0' maxOccurs='unbounded'><xs:complexType><xs:sequence>{string.Concat(Enumerable.Range(0, count).Select(i => $"<xs:element name='F{i}' type='xs:string'/>"))}</xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:schema>";
        var source = Schema("In", "Item", "urn:source");
        var target = Schema("Out", "Row", "urn:target");
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.RemoveNodes();
        links.Add(Link("In/Item", "Out/Row", 1));
        foreach (var i in Enumerable.Range(0, count).Reverse())
            links.Add(Link($"In/Item/F{i}", $"Out/Row/F{i}", i + 2));
        var map = document.ToString();
        Assert.Equal(count <= 63, IsDirect(map, source, target));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [target], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [target], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        var input = $"<In xmlns='urn:source'><Item>{string.Concat(Enumerable.Range(0, count).Select(i => $"<F{i}>v{i}</F{i}>"))}</Item></In>";
        var structured = StructuredXml.Parse(input, token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        Assert.Equal(expected.Root!.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()),
            output.Root!.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()));
        Assert.Equal(count, Assert.Single(output.Root.Elements()).Elements().Count());
    }

    [Fact]
    public async Task RepeatedImportRunsThroughProductionRendererWithMetadata()
    {
        var token = TestContext.Current.CancellationToken;
        var map = Map().ToString();
        Assert.True(IsDirect(map));
        var shared = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [TargetSchema], token).Shared;
        var step = new ModuleStepDefinition { Module = StructuredXmlMapRenderModule.ModuleId, Settings = new()
        {
            ["mappingJson"] = shared.MappingJson, ["shapeJson"] = shared.ShapeJson, ["sourceRoot"] = shared.SourceRoot!
        } };
        var input = new IntegrationPayload("input.xml", BinaryData.FromString("<In xmlns='urn:source'><Item><Id>A</Id><Text>x</Text></Item><Item><Id>B</Id><Text>y</Text></Item></In>"),
            "application/xml", new Dictionary<string, string> { ["correlation"] = "retained" });
        var batch = await new StructuredXmlMapRenderModule(ParsedDataMappingTests.TransformInvoker()).RenderAsync(
            ParsedDataMappingTests.Context, new IntegrationBatch([input]), step, token);
        var payload = Assert.Single(batch.Payloads);
        Assert.Equal("retained", payload.Metadata["correlation"]);
        var rows = XDocument.Parse(payload.GetText()).Root!.Elements(XName.Get("Row", "urn:target")).ToArray();
        Assert.Equal(new[] { "A", "B" }, rows.Select(row => row.Element(XName.Get("Code", "urn:target"))!.Value));
        Assert.Equal(new[] { "x", "y" }, rows.Select(row => row.Element(XName.Get("Value", "urn:target"))!.Value));
    }

    [Theory]
    [InlineData("<In xmlns='urn:source'><Item><Id>A</Id><Id>B</Id><Text>x</Text></Item></In>")]
    [InlineData("<In xmlns='urn:source' xmlns:xsi='http://www.w3.org/2001/XMLSchema-instance'><Item><Id xsi:nil='true'/><Text>x</Text></Item></In>")]
    [InlineData("<In xmlns='urn:source'><Item><Id><Nested>x</Nested></Id><Text>x</Text></Item></In>")]
    public async Task InvalidRepeatedScalarsPreserveExistingSharedBehavior(string input)
    {
        var token = TestContext.Current.CancellationToken;
        var map = Map().ToString();
        Assert.True(IsDirect(map));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [TargetSchema], token).Shared;
        Assert.Throws<ArgumentException>(() => new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        var source = StructuredXml.Parse(input, token).ToJsonString();
        string? previousOutput = null, actualOutput = null;
        var previousError = await Record.ExceptionAsync(async () => previousOutput = await ParsedDataMapping.MapAsync(previous.MappingJson, source, "Json", token,
            ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context));
        var actualError = await Record.ExceptionAsync(async () => actualOutput = await ParsedDataMapping.MapAsync(actual.MappingJson, source, "Json", token,
            ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context));
        Assert.Equal(previousError?.GetType(), actualError?.GetType());
        Assert.Equal(previousOutput, actualOutput);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RepeatedAttributeLinksMatchExistingConversion(bool sourceAttribute, bool targetAttribute)
    {
        var token = TestContext.Current.CancellationToken;
        XNamespace xs = "http://www.w3.org/2001/XMLSchema";
        string AsAttribute(string original, string record, string name)
        {
            var schema = XDocument.Parse(original);
            schema.Root!.SetAttributeValue("attributeFormDefault", "qualified");
            var parent = schema.Descendants(xs + "element").Single(element => (string?)element.Attribute("name") == record).Element(xs + "complexType")!;
            parent.Element(xs + "sequence")!.Elements(xs + "element").Single(element => (string?)element.Attribute("name") == name).Remove();
            parent.Add(new XElement(xs + "attribute", new XAttribute("name", name), new XAttribute("type", "xs:string")));
            return schema.ToString();
        }
        var source = sourceAttribute ? AsAttribute(SourceSchema, "Item", "Id") : SourceSchema.Replace("name=\"Id\" type=\"xs:string\"", "name=\"Id\" type=\"xs:string\" minOccurs=\"0\"", StringComparison.Ordinal);
        var target = targetAttribute ? AsAttribute(TargetSchema, "Row", "Code") : TargetSchema;
        var document = Map();
        var link = document.Descendants("Link").Single(item => (string?)item.Attribute("LinkID") == "2");
        if (sourceAttribute) link.SetAttributeValue("LinkFrom", NativeMapImportTests.Path("In/Item/@Id"));
        if (targetAttribute) link.SetAttributeValue("LinkTo", NativeMapImportTests.Path("Out/Row/@Code"));
        var map = document.ToString();
        Assert.True(IsDirect(map, source, target));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [target], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [target], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(previous.Warnings, actual.Shared.Warnings);
        Assert.Equal(native.Warnings, actual.Warnings);
        var first = sourceAttribute ? "<Item xmlns:s='urn:source' s:Id='A'><Text>x</Text></Item>" : "<Item><Id>A</Id><Text>x</Text></Item>";
        var input = $"<In xmlns='urn:source'>{first}<Item><Text>y</Text></Item></In>";
        var sourceJson = StructuredXml.Parse(input, token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, sourceJson, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        Assert.Equal(expected.Root!.Name, output.Root!.Name);
        var expectedRows = expected.Root.Elements().ToArray();
        var actualRows = output.Root.Elements().ToArray();
        Assert.Equal(expectedRows.Length, actualRows.Length);
        for (var index = 0; index < expectedRows.Length; index++)
        {
            Assert.Equal(expectedRows[index].Name, actualRows[index].Name);
            Assert.Equal(expectedRows[index].Attributes().Where(attribute => !attribute.IsNamespaceDeclaration).Select(attribute => (attribute.Name, attribute.Value)),
                actualRows[index].Attributes().Where(attribute => !attribute.IsNamespaceDeclaration).Select(attribute => (attribute.Name, attribute.Value)));
            Assert.Equal(expectedRows[index].Elements().Select(element => (element.Name, element.Value)), actualRows[index].Elements().Select(element => (element.Name, element.Value)));
        }
        XNamespace ns = "urn:target";
        var records = output.Root.Elements(ns + "Row").ToArray();
        Assert.Equal("A", targetAttribute ? (string?)records[0].Attribute(ns + "Code") : (string?)records[0].Element(ns + "Code"));
        Assert.Null(targetAttribute ? (string?)records[1].Attribute(ns + "Code") : (string?)records[1].Element(ns + "Code"));
    }

    [Theory]
    [InlineData("nonlogical")]
    [InlineData("conditional")]
    [InlineData("duplicate")]
    public void UnsupportedRecordGatesUseValidatedFallback(string variant)
    {
        var document = Map();
        var links = document.Descendants("Links").Single();
        XElement Parameter(string type, string value, int index) => new("Parameter", new XAttribute("Type", type), new XAttribute("Value", value), new XAttribute("linkIndex", index));
        XElement Gate(string id, string fid, string input) => new("Functoid", new XAttribute("FunctoidID", id), new XAttribute("Functoid-FID", fid),
            new XElement("Input-Parameters", Parameter("link", input, 0), Parameter("constant", "A", 1)));
        links.Add(new XElement("Link", new XAttribute("LinkID", "5"), new XAttribute("LinkFrom", NativeMapImportTests.Path("In/Item/Id")), new XAttribute("LinkTo", "20")),
            new XElement("Link", new XAttribute("LinkID", "6"), new XAttribute("LinkFrom", "20"), new XAttribute("LinkTo", NativeMapImportTests.Path("Out/Row"))));
        var functoids = new XElement("Functoids", Gate("20", variant switch { "nonlogical" => "107", "conditional" => "374", _ => "315" }, "5"));
        if (variant == "duplicate")
        {
            links.Add(new XElement("Link", new XAttribute("LinkID", "7"), new XAttribute("LinkFrom", NativeMapImportTests.Path("In/Item/Text")), new XAttribute("LinkTo", "30")),
                new XElement("Link", new XAttribute("LinkID", "8"), new XAttribute("LinkFrom", "30"), new XAttribute("LinkTo", NativeMapImportTests.Path("Out/Row"))));
            functoids.Add(Gate("30", "315", "7"));
        }
        links.AddAfterSelf(functoids);
        var map = document.ToString();
        var token = TestContext.Current.CancellationToken;
        Assert.False(IsDirect(map));
        BizTalkSharedMapConversion? actual = null;
        SharedXmlMappingConversion? previous = null;
        NativeMapConversion? native = null;
        var previousError = Record.Exception(() =>
        {
            native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [TargetSchema], token, embedSchemas: false);
            previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [TargetSchema], token, allowStubs: true);
        });
        var actualError = Record.Exception(() => actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [TargetSchema], token));
        Assert.Equal(previousError?.GetType(), actualError?.GetType());
        if (previousError is not null) Assert.Equal(previousError.Message, actualError!.Message);
        else
        {
            Assert.Equal(previous, actual!.Shared with { Warnings = previous!.Warnings });
            Assert.Equal(native!.Warnings, actual.Warnings);
        }
    }

    [Theory]
    [InlineData("nested-record")]
    [InlineData("repeated-scalar")]
    [InlineData("wrong-target")]
    [InlineData("default")]
    [InlineData("nillable")]
    [InlineData("target-name-collision")]
    [InlineData("choice")]
    [InlineData("duplicate-id")]
    [InlineData("constant-only-no-record")]
    public void UnprovenRepeatsUseValidatedFallback(string variant)
    {
        var document = Map();
        var source = SourceSchema;
        var target = TargetSchema;
        switch (variant)
        {
            case "nested-record": target = target.Replace("<xs:element name=\"Value\" type=\"xs:string\"/>", "<xs:element name=\"Other\"><xs:complexType><xs:sequence><xs:element name=\"Value\" type=\"xs:string\"/></xs:sequence></xs:complexType></xs:element>", StringComparison.Ordinal); break;
            case "repeated-scalar": source = source.Replace("name=\"Id\" type=\"xs:string\"", "name=\"Id\" type=\"xs:string\" maxOccurs=\"unbounded\"", StringComparison.Ordinal); break;
            case "wrong-target": document.Descendants("Link").First().SetAttributeValue("LinkTo", NativeMapImportTests.Path("Out/Row/Code")); break;
            case "default": source = source.Replace("name=\"Id\" type=\"xs:string\"", "name=\"Id\" type=\"xs:string\" default=\"d\"", StringComparison.Ordinal); break;
            case "nillable": source = source.Replace("name=\"Id\" type=\"xs:string\"", "name=\"Id\" type=\"xs:string\" nillable=\"true\"", StringComparison.Ordinal); break;
            case "target-name-collision": target = target.Replace("elementFormDefault=\"qualified\"", "elementFormDefault=\"qualified\" attributeFormDefault=\"qualified\"", StringComparison.Ordinal).Replace("</xs:sequence></xs:complexType></xs:element></xs:sequence>", "</xs:sequence><xs:attribute name=\"Code\" type=\"xs:string\"/></xs:complexType></xs:element></xs:sequence>", StringComparison.Ordinal); break;
            case "choice": source = source.Replace("<xs:sequence><xs:element name=\"Id\"", "<xs:choice><xs:element name=\"Id\"", StringComparison.Ordinal).Replace("name=\"Text\" type=\"xs:string\"/></xs:sequence>", "name=\"Text\" type=\"xs:string\"/></xs:choice>", StringComparison.Ordinal); break;
            case "duplicate-id": document.Descendants("Link").First().SetAttributeValue("LinkID", "2"); break;
            case "constant-only-no-record":
                document.Descendants("Link").Remove();
                document.Root!.Add(new XElement("TreeValues", new XElement("ConstantValues", new XElement("Value", new XAttribute("Query", NativeMapImportTests.Path("Out/Row/Code")), new XAttribute("value", "x")))));
                break;
        }
        var map = document.ToString();
        var token = TestContext.Current.CancellationToken;
        Assert.False(IsDirect(map, source, target));
        NativeMapConversion? native = null;
        SharedXmlMappingConversion? previous = null;
        BizTalkSharedMapConversion? actual = null;
        var previousError = Record.Exception(() =>
        {
            native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
            previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [target], token, allowStubs: true);
        });
        var actualError = Record.Exception(() => actual = BizTalkSharedMapConverter.Convert(map, [source], [target], token));
        Assert.Equal(previousError?.GetType(), actualError?.GetType());
        if (previousError is not null) Assert.Equal(previousError.Message, actualError!.Message);
        else
        {
            Assert.Equal(previous, actual!.Shared with { Warnings = previous!.Warnings });
            Assert.Equal(previous!.Warnings, actual.Shared.Warnings);
            Assert.Equal(native!.Warnings, actual.Warnings);
        }
    }
}
