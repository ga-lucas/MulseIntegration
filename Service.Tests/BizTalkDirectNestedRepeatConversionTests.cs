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

public sealed class BizTalkDirectNestedRepeatConversionTests
{
    private const string SourceSchema = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:source" elementFormDefault="qualified"><xs:element name="In"><xs:complexType><xs:sequence><xs:element name="Group" minOccurs="0" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Item" minOccurs="0" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Id" type="xs:string"/><xs:element name="Text" type="xs:string" minOccurs="0"/></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:schema>""";
    private const string TargetSchema = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:target" elementFormDefault="qualified"><xs:element name="Out"><xs:complexType><xs:sequence><xs:element name="Block" minOccurs="0" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Row" minOccurs="0" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Code" type="xs:string"/><xs:element name="Value" type="xs:string" minOccurs="0"/></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:schema>""";
    private static XElement Link(string from, string to, int id) => new("Link", new XAttribute("LinkID", id), new XAttribute("LinkFrom", NativeMapImportTests.Path(from)), new XAttribute("LinkTo", NativeMapImportTests.Path(to)));
    private static XDocument Map() => new(new XElement("mapsource", new XElement("SrcTree", new XAttribute("RootNode_Name", "In")), new XElement("TrgTree", new XAttribute("RootNode_Name", "Out")),
        new XElement("Pages", new XElement("Page", new XAttribute("Name", "page"), new XElement("Links", Link("In/Group/Item/Text", "Out/Block/Row/Value", 4), Link("In/Group/Item", "Out/Block/Row", 2), Link("In/Group", "Out/Block", 1), Link("In/Group/Item/Id", "Out/Block/Row/Code", 3))))));
    private static bool IsDirect(string map, string source, string target)
    {
        var type = typeof(BizTalkSharedMapConverter).Assembly.GetType("Service.Mapping.BizTalkDirectScalarMapConverter", throwOnError: true)!;
        object?[] args = [map, new[] { source }, new[] { target }, TestContext.Current.CancellationToken, null];
        return (bool)type.GetMethod("TryConvert", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, args)!;
    }

    [Fact]
    public async Task RootToRootLinkWithNestedRepeatsMatchesLegacy()
    {
        var token = TestContext.Current.CancellationToken;
        var document = Map();
        document.Descendants("Links").Single().Add(Link("In", "Out", 99));
        var map = document.ToString();
        Assert.True(IsDirect(map, SourceSchema, TargetSchema));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [TargetSchema], token, embedSchemas: false);
        var prior = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [TargetSchema], token, allowStubs: true);
        var direct = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [TargetSchema], token);
        Assert.Equal(prior, direct.Shared with { Warnings = prior.Warnings });
        Assert.Equal(native.Warnings, direct.Warnings);
        Assert.Equal(native.PendingFunctions, direct.PendingFunctions);
        foreach (var input in new[] { "<In xmlns='urn:source'/>", "<In xmlns='urn:source'><Group/><Group><Item><Id>A</Id><Text>x</Text></Item><Item><Id>B</Id></Item></Group></In>" })
        {
            var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(direct.Shared.MappingJson, StructuredXml.Parse(input, token).ToJsonString(), "Json", token,
                ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
            var actual = StructuredXml.Render(StructuredXmlShape.Read(direct.Shared.ShapeJson).Build(rows[0], token), token);
            var expected = new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token);
            Assert.True(MappingOutputComparison.Compare(actual, "XML", expected, "XML", token).Matches);
        }
    }

    [Fact]
    public async Task NestedScriptWithRootParentAndCurrentInputsMatchesIntermediate()
    {
        var token = TestContext.Current.CancellationToken;
        var source = SourceSchema.Replace("<xs:element name=\"Group\"", "<xs:element name=\"Header\" type=\"xs:string\"/><xs:element name=\"Group\"", StringComparison.Ordinal)
            .Replace("<xs:element name=\"Item\"", "<xs:element name=\"GroupId\" type=\"xs:string\"/><xs:element name=\"Item\"", StringComparison.Ordinal);
        var target = TargetSchema.Replace("<xs:element name=\"Row\"", "<xs:element name=\"Label\" type=\"xs:string\"/><xs:element name=\"Row\"", StringComparison.Ordinal);
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == "4").SetAttributeValue("LinkTo", "10");
        links.Add(new XElement("Link", new XAttribute("LinkID", "5"), new XAttribute("LinkFrom", NativeMapImportTests.Path("In/Group/GroupId")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "6"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Out/Block/Row/Value"))),
            new XElement("Link", new XAttribute("LinkID", "7"), new XAttribute("LinkFrom", NativeMapImportTests.Path("In/Header")), new XAttribute("LinkTo", "10")),
            Link("In/Group/GroupId", "Out/Block/Label", 8));
        links.AddAfterSelf(new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", "260"),
            new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "4"), new XAttribute("linkIndex", "0")),
                new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "5"), new XAttribute("linkIndex", "1")),
                new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "7"), new XAttribute("linkIndex", "2"))),
            new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string Join(string a, string b, string c) { return a + b + c; }")))));
        var map = document.ToString();
        Assert.True(IsDirect(map, source, target));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [target], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [target], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        Assert.Equal(native.PendingFunctions, actual.PendingFunctions);
        var shared = ParsedDataMapping.ReadMap(actual.Shared.MappingJson);
        var stub = Assert.Single(shared.CustomFunctions);
        Assert.Null(stub.Body);
        var empty = StructuredXml.Parse("<In xmlns='urn:source'><Header>H</Header></In>", token).ToJsonString();
        var error = await Assert.ThrowsAsync<ArgumentException>(() => ParsedDataMapping.MapAsync(actual.Shared.MappingJson, empty, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context));
        Assert.Contains("unimplemented stub", error.Message, StringComparison.OrdinalIgnoreCase);
        stub.Body = new() { Kind = "Function", Function = "StringConcat", Arguments = stub.Parameters.Select(parameter => new ParsedDataFormulaExpression { Kind = "Parameter", Name = parameter.Name }).ToList() };
        const string input = "<In xmlns='urn:source'><Header>H</Header><Group><GroupId>G</GroupId><Item><Id>A</Id><Text>x</Text></Item><Item><Id>B</Id></Item></Group><Group><GroupId>Q</GroupId><Item><Id>C</Id><Text>z</Text></Item></Group></In>";
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(JsonSerializer.Serialize(shared, ParsedDataMapping.JsonOptions), StructuredXml.Parse(input, token).ToJsonString(), "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        Assert.Equal(new[] { "xGH", "GH", "zQH" }, output.Root!.Elements().SelectMany(block => block.Elements(XName.Get("Row", "urn:target"))).Select(row => row.Element(XName.Get("Value", "urn:target"))?.Value));
    }

    [Fact]
    public async Task RootFieldsAlongsideNestedRepeatsPreserveGroupingAndOrder()
    {
        var token = TestContext.Current.CancellationToken;
        var source = SourceSchema.Replace("<xs:element name=\"Group\"", "<xs:element name=\"Header\" type=\"xs:string\"/><xs:element name=\"Group\"", StringComparison.Ordinal);
        var target = TargetSchema.Replace("<xs:element name=\"Block\"", "<xs:element name=\"Head\" type=\"xs:string\"/><xs:element name=\"Block\"", StringComparison.Ordinal);
        var document = Map();
        document.Descendants("Links").Single().Add(Link("In/Header", "Out/Head", 5));
        var map = document.ToString();
        Assert.True(IsDirect(map, source, target));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [target], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [target], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        const string input = "<In xmlns='urn:source'><Header>h</Header><Group><Item><Id>A</Id><Text>x</Text></Item><Item><Id>B</Id></Item></Group><Group/><Group><Item><Id>C</Id></Item></Group></In>";
        var structured = StructuredXml.Parse(input, token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        Assert.Equal(expected.Root!.Elements().Select(element => (element.Name, element.Value)), output.Root!.Elements().Select(element => (element.Name, element.Value)));
        Assert.Equal(new[] { "Head", "Block", "Block", "Block" }, output.Root.Elements().Select(element => element.Name.LocalName));
        Assert.Equal(new[] { 2, 0, 1 }, output.Root.Elements(XName.Get("Block", "urn:target")).Select(block => block.Elements().Count()));
    }

    [Fact]
    public async Task NestedRepeatFormulaCanCombineRootAndCurrentFields()
    {
        var token = TestContext.Current.CancellationToken;
        var source = SourceSchema.Replace("<xs:element name=\"Group\"", "<xs:element name=\"Header\" type=\"xs:string\"/><xs:element name=\"Group\"", StringComparison.Ordinal);
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == "4").SetAttributeValue("LinkTo", "10");
        links.Add(new XElement("Link", new XAttribute("LinkID", "5"), new XAttribute("LinkFrom", NativeMapImportTests.Path("In/Header")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "6"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Out/Block/Row/Value"))));
        links.AddAfterSelf(new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", "107"),
            new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "4"), new XAttribute("linkIndex", "0")),
                new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "5"), new XAttribute("linkIndex", "1"))))));
        var map = document.ToString();
        Assert.True(IsDirect(map, source, TargetSchema));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        const string input = "<In xmlns='urn:source'><Header>H</Header><Group><Item><Id>A</Id><Text>x</Text></Item><Item><Id>B</Id></Item></Group><Group><Item><Id>C</Id><Text>z</Text></Item></Group></In>";
        var structured = StructuredXml.Parse(input, token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        Assert.Equal(expected.Root!.Elements().SelectMany(block => block.Elements()).Select(row => row.Element(XName.Get("Value", "urn:target"))?.Value),
            output.Root!.Elements().SelectMany(block => block.Elements()).Select(row => row.Element(XName.Get("Value", "urn:target"))?.Value));
        Assert.Equal(new[] { "xH", "H", "zH" }, output.Root.Elements().SelectMany(block => block.Elements()).Select(row => row.Element(XName.Get("Value", "urn:target"))?.Value));
    }

    [Fact]
    public async Task MixedRootParentAndCurrentFormulaMatchesLegacy()
    {
        var token = TestContext.Current.CancellationToken;
        var source = SourceSchema.Replace("<xs:element name=\"Group\"", "<xs:element name=\"Header\" type=\"xs:string\"/><xs:element name=\"Group\"", StringComparison.Ordinal)
            .Replace("<xs:element name=\"Item\"", "<xs:element name=\"GroupId\" type=\"xs:string\"/><xs:element name=\"Item\"", StringComparison.Ordinal);
        var target = TargetSchema.Replace("<xs:element name=\"Row\"", "<xs:element name=\"Label\" type=\"xs:string\"/><xs:element name=\"Row\"", StringComparison.Ordinal);
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == "4").SetAttributeValue("LinkTo", "10");
        links.Add(new XElement("Link", new XAttribute("LinkID", "5"), new XAttribute("LinkFrom", NativeMapImportTests.Path("In/Group/GroupId")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "6"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Out/Block/Row/Value"))),
            Link("In/Group/GroupId", "Out/Block/Label", 7),
            new XElement("Link", new XAttribute("LinkID", "8"), new XAttribute("LinkFrom", NativeMapImportTests.Path("In/Header")), new XAttribute("LinkTo", "10")));
        links.AddAfterSelf(new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", "107"),
            new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "4"), new XAttribute("linkIndex", "0")),
                new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "5"), new XAttribute("linkIndex", "1")),
                new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "8"), new XAttribute("linkIndex", "2"))))));
        var map = document.ToString();
        Assert.True(IsDirect(map, source, target));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [target], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [target], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        const string input = "<In xmlns='urn:source'><Header>H</Header><Group><GroupId>G1</GroupId><Item><Id>A</Id><Text>x</Text></Item><Item><Id>B</Id></Item></Group><Group><GroupId>G2</GroupId><Item><Id>C</Id><Text>z</Text></Item></Group></In>";
        var structured = StructuredXml.Parse(input, token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        var rowName = XName.Get("Row", "urn:target");
        var valueName = XName.Get("Value", "urn:target");
        Assert.Equal(expected.Root!.Elements().SelectMany(block => block.Elements(rowName)).Select(row => row.Element(valueName)?.Value),
            output.Root!.Elements().SelectMany(block => block.Elements(rowName)).Select(row => row.Element(valueName)?.Value));
        Assert.Equal(new[] { "xG1H", "G1H", "zG2H" }, output.Root.Elements().SelectMany(block => block.Elements(rowName)).Select(row => row.Element(valueName)?.Value));
    }

    [Fact]
    public async Task RequiredFixedValueInNestedRepeatPreservesGrouping()
    {
        var token = TestContext.Current.CancellationToken;
        var target = TargetSchema.Replace("name=\"Value\" type=\"xs:string\" minOccurs=\"0\"", "name=\"Value\" type=\"xs:string\" fixed=\"fixed\"", StringComparison.Ordinal);
        var document = Map();
        document.Descendants("Link").Single(link => (string?)link.Attribute("LinkID") == "4").Remove();
        var map = document.ToString();
        Assert.True(IsDirect(map, SourceSchema, target));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [target], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [target], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [target], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        const string input = "<In xmlns='urn:source'><Group><Item><Id>A</Id></Item><Item><Id>B</Id></Item></Group><Group/><Group><Item><Id>C</Id></Item></Group></In>";
        var structured = StructuredXml.Parse(input, token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        Assert.Equal(expected.Root!.Elements().Select(block => block.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()).ToArray()),
            output.Root!.Elements().Select(block => block.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()).ToArray()));
        Assert.All(output.Root.Elements().SelectMany(block => block.Elements()), row => Assert.Equal("fixed", row.Element(XName.Get("Value", "urn:target"))?.Value));
    }

    [Fact]
    public async Task MassCopyOfNestedRepeatedRecordPreservesGrouping()
    {
        var token = TestContext.Current.CancellationToken;
        var target = TargetSchema.Replace("urn:target", "urn:source", StringComparison.Ordinal).Replace("name=\"Code\"", "name=\"Id\"", StringComparison.Ordinal).Replace("name=\"Value\"", "name=\"Text\"", StringComparison.Ordinal);
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.Elements("Link").Where(link => (string?)link.Attribute("LinkID") != "1").Remove();
        links.Add(new XElement("Link", new XAttribute("LinkID", "2"), new XAttribute("LinkFrom", NativeMapImportTests.Path("In/Group/Item")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "3"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Out/Block/Row"))));
        links.AddAfterSelf(new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", "802"),
            new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "2"), new XAttribute("linkIndex", "0"))))));
        var map = document.ToString();
        Assert.True(IsDirect(map, SourceSchema, target));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [target], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [target], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [target], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        const string input = "<In xmlns='urn:source'><Group><Item><Id>A</Id><Text>x</Text></Item><Item><Id>B</Id></Item></Group><Group><Item><Id>C</Id></Item></Group></In>";
        var structured = StructuredXml.Parse(input, token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        Assert.Equal(expected.Root!.Elements().Select(block => block.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()).ToArray()),
            output.Root!.Elements().Select(block => block.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()).ToArray()));
        Assert.Equal(new[] { 2, 1 }, output.Root.Elements().Select(block => block.Elements().Count()));
    }

    [Fact]
    public async Task NestedLoopingFunctoidsMatchLegacyConversionAndOutput()
    {
        var token = TestContext.Current.CancellationToken;
        var document = Map();
        var links = document.Descendants("Links").Single();
        var functoids = new XElement("Functoids");
        foreach (var (linkId, functoidId, outputId) in new[] { (1, 10, 5), (2, 20, 6) })
        {
            var link = links.Elements("Link").Single(item => (string?)item.Attribute("LinkID") == linkId.ToString());
            var destination = link.Attribute("LinkTo")!.Value;
            link.SetAttributeValue("LinkTo", functoidId);
            links.Add(new XElement("Link", new XAttribute("LinkID", outputId), new XAttribute("LinkFrom", functoidId), new XAttribute("LinkTo", destination)));
            functoids.Add(new XElement("Functoid", new XAttribute("FunctoidID", functoidId), new XAttribute("Functoid-FID", 424),
                new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", linkId), new XAttribute("linkIndex", 0)))));
        }
        links.AddAfterSelf(functoids);
        var map = document.ToString();
        Assert.True(IsDirect(map, SourceSchema, TargetSchema));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        Assert.Contains(actual.Warnings, warning => warning.StartsWith("2 Looping functoid(s)", StringComparison.Ordinal));
        const string input = "<In xmlns='urn:source'><Group><Item><Id>A</Id></Item><Item><Id>B</Id><Text>x</Text></Item></Group><Group><Item><Id>C</Id></Item></Group></In>";
        var structured = StructuredXml.Parse(input, token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        Assert.Equal(expected.Root!.Elements().Select(block => block.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()).ToArray()),
            output.Root!.Elements().Select(block => block.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()).ToArray()));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task IterationWithinNestedRepeatMatchesLegacyPosition(bool parent, bool combined)
    {
        var token = TestContext.Current.CancellationToken;
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == "4").Remove();
        var source = parent ? "In/Group" : "In/Group/Item";
        links.Add(new XElement("Link", new XAttribute("LinkID", "4"), new XAttribute("LinkFrom", NativeMapImportTests.Path(source)), new XAttribute("LinkTo", "10")));
        XElement Parameter(string type, string value, int index) => new("Parameter", new XAttribute("Type", type), new XAttribute("Value", value), new XAttribute("linkIndex", index));
        var functoids = new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", "474"),
            new XElement("Input-Parameters", Parameter("link", "4", 0))));
        if (combined)
        {
            links.Add(new XElement("Link", new XAttribute("LinkID", "5"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", "20")),
                new XElement("Link", new XAttribute("LinkID", "6"), new XAttribute("LinkFrom", NativeMapImportTests.Path("In/Group/Item/Id")), new XAttribute("LinkTo", "20")),
                new XElement("Link", new XAttribute("LinkID", "7"), new XAttribute("LinkFrom", "20"), new XAttribute("LinkTo", NativeMapImportTests.Path("Out/Block/Row/Value"))));
            functoids.Add(new XElement("Functoid", new XAttribute("FunctoidID", "20"), new XAttribute("Functoid-FID", "107"),
                new XElement("Input-Parameters", Parameter("link", "5", 0), Parameter("constant", ":", 1), Parameter("link", "6", 2))));
        }
        else links.Add(new XElement("Link", new XAttribute("LinkID", "5"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Out/Block/Row/Value"))));
        links.AddAfterSelf(functoids);
        var map = document.ToString();
        Assert.True(IsDirect(map, SourceSchema, TargetSchema));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        const string input = "<In xmlns='urn:source'><Group><Item><Id>A</Id></Item><Item><Id>B</Id></Item></Group><Group><Item><Id>C</Id></Item></Group></In>";
        var structured = StructuredXml.Parse(input, token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        Assert.Equal(expected.Root!.Elements().SelectMany(block => block.Elements()).Select(row => row.Element(XName.Get("Value", "urn:target"))!.Value),
            output.Root!.Elements().SelectMany(block => block.Elements()).Select(row => row.Element(XName.Get("Value", "urn:target"))!.Value));
        var positions = parent ? new[] { "1", "1", "2" } : new[] { "1", "2", "1" };
        Assert.Equal(combined ? positions.Zip(new[] { "A", "B", "C" }, (position, id) => position + ":" + id) : positions,
            output.Root.Elements().SelectMany(block => block.Elements()).Select(row => row.Element(XName.Get("Value", "urn:target"))!.Value));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NestedIterationFeedingScriptMatchesIntermediate(bool parent)
    {
        var token = TestContext.Current.CancellationToken;
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == "4").Remove();
        links.Add(new XElement("Link", new XAttribute("LinkID", "4"), new XAttribute("LinkFrom", NativeMapImportTests.Path(parent ? "In/Group" : "In/Group/Item")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "5"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", "20")),
            new XElement("Link", new XAttribute("LinkID", "6"), new XAttribute("LinkFrom", "20"), new XAttribute("LinkTo", NativeMapImportTests.Path("Out/Block/Row/Value"))));
        XElement Parameter(string value) => new("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", value), new XAttribute("linkIndex", "0"));
        links.AddAfterSelf(new XElement("Functoids",
            new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", "474"), new XElement("Input-Parameters", Parameter("4"))),
            new XElement("Functoid", new XAttribute("FunctoidID", "20"), new XAttribute("Functoid-FID", "260"), new XElement("Input-Parameters", Parameter("5")),
                new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string F(string a) { return a; }")))));
        var map = document.ToString();
        Assert.True(IsDirect(map, SourceSchema, TargetSchema));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        Assert.Equal(native.PendingFunctions, actual.PendingFunctions);
        var completed = ParsedDataMapping.ReadMap(actual.Shared.MappingJson);
        var stub = Assert.Single(completed.CustomFunctions);
        stub.Body = new() { Kind = "Parameter", Name = Assert.Single(stub.Parameters).Name };
        var mapping = JsonSerializer.Serialize(completed, ParsedDataMapping.JsonOptions);
        const string input = "<In xmlns='urn:source'><Group><Item><Id>A</Id></Item><Item><Id>B</Id></Item></Group><Group><Item><Id>C</Id></Item></Group></In>";
        var structured = StructuredXml.Parse(input, token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(mapping, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        Assert.Equal(parent ? new[] { "1", "1", "2" } : new[] { "1", "2", "1" },
            output.Root!.Elements().SelectMany(block => block.Elements()).Select(row => row.Element(XName.Get("Value", "urn:target"))!.Value));
    }

    [Theory]
    [InlineData(322, "2", "0", "1")]
    [InlineData(328, "ab", "", "c")]
    public async Task RepeatedScalarAggregateInsideNestedRepeatMatchesLegacy(int fid, string first, string second, string third)
    {
        var token = TestContext.Current.CancellationToken;
        var source = SourceSchema.Replace("<xs:element name=\"Text\" type=\"xs:string\" minOccurs=\"0\"/>", "<xs:element name=\"Text\" type=\"xs:string\" minOccurs=\"0\"/><xs:element name=\"Tag\" type=\"xs:string\" minOccurs=\"0\" maxOccurs=\"unbounded\"/>", StringComparison.Ordinal);
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == "4").Remove();
        links.Add(new XElement("Link", new XAttribute("LinkID", "4"), new XAttribute("LinkFrom", NativeMapImportTests.Path("In/Group/Item/Tag")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "5"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Out/Block/Row/Value"))));
        links.AddAfterSelf(new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", fid),
            new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "4"), new XAttribute("linkIndex", "0"))))));
        var map = document.ToString();
        var native = BizTalkNativeMapConverter.Convert(map, [source], [TargetSchema], token, embedSchemas: false);
        Assert.True(IsDirect(map, source, TargetSchema));
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [TargetSchema], token);
        Assert.Equal(native.Warnings, actual.Warnings);
        const string input = "<In xmlns='urn:source'><Group><Item><Id>A</Id><Tag>a</Tag><Tag>b</Tag></Item><Item><Id>B</Id></Item></Group><Group><Item><Id>C</Id><Tag>c</Tag></Item></Group></In>";
        var structured = StructuredXml.Parse(input, token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        var expected = new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token);
        Assert.True(MappingOutputComparison.Compare(output.ToString(SaveOptions.DisableFormatting), "XML", expected, "XML", token).Matches);
        Assert.Equal(new[] { first, second, third }, output.Root!.Descendants(XName.Get("Value", "urn:target")).Select(value => value.Value));
    }

    [Fact]
    public async Task RecordCountOfChildRepeatMatchesLegacyPerParent()
    {
        var token = TestContext.Current.CancellationToken;
        var source = SourceSchema.Replace("<xs:element name=\"Item\"", "<xs:element name=\"GroupId\" type=\"xs:string\"/><xs:element name=\"Item\"", StringComparison.Ordinal);
        var target = TargetSchema.Replace("<xs:element name=\"Row\"", "<xs:element name=\"Label\" type=\"xs:string\"/><xs:element name=\"Total\" type=\"xs:string\"/><xs:element name=\"Row\"", StringComparison.Ordinal);
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.Add(Link("In/Group/GroupId", "Out/Block/Label", 5),
            new XElement("Link", new XAttribute("LinkID", "6"), new XAttribute("LinkFrom", NativeMapImportTests.Path("In/Group/Item")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "7"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Out/Block/Total"))));
        links.AddAfterSelf(new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", "322"),
            new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "6"), new XAttribute("linkIndex", "0"))))));
        var map = document.ToString();
        Assert.True(IsDirect(map, source, target));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [target], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [target], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        const string input = "<In xmlns='urn:source'><Group><GroupId>G1</GroupId><Item><Id>A</Id></Item><Item><Id>B</Id></Item></Group><Group><GroupId>G2</GroupId><Item><Id>C</Id></Item></Group><Group><GroupId>G3</GroupId></Group></In>";
        var structured = StructuredXml.Parse(input, token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        var name = XName.Get("Total", "urn:target");
        Assert.Equal(expected.Root!.Elements().Select(block => block.Element(name)!.Value), output.Root!.Elements().Select(block => block.Element(name)!.Value));
        Assert.Equal(new[] { "2", "1", "0" }, output.Root.Elements().Select(block => block.Element(name)!.Value));
    }

    [Theory]
    [InlineData(322, "2")]
    [InlineData(324, "30")]
    public async Task ChildAggregateFeedingScriptMatchesIntermediate(int fid, string expected)
    {
        var token = TestContext.Current.CancellationToken;
        var source = SourceSchema.Replace("<xs:element name=\"Item\"", "<xs:element name=\"GroupId\" type=\"xs:string\"/><xs:element name=\"Item\"", StringComparison.Ordinal);
        var target = TargetSchema.Replace("<xs:element name=\"Row\"", "<xs:element name=\"Label\" type=\"xs:string\"/><xs:element name=\"Total\" type=\"xs:string\"/><xs:element name=\"Row\"", StringComparison.Ordinal);
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.Add(Link("In/Group/GroupId", "Out/Block/Label", 5),
            new XElement("Link", new XAttribute("LinkID", "6"), new XAttribute("LinkFrom", NativeMapImportTests.Path(fid == 322 ? "In/Group/Item" : "In/Group/Item/Id")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "7"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", "20")),
            new XElement("Link", new XAttribute("LinkID", "8"), new XAttribute("LinkFrom", "20"), new XAttribute("LinkTo", NativeMapImportTests.Path("Out/Block/Total"))));
        XElement Parameter(string value) => new("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", value), new XAttribute("linkIndex", "0"));
        links.AddAfterSelf(new XElement("Functoids",
            new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", fid), new XElement("Input-Parameters", Parameter("6"))),
            new XElement("Functoid", new XAttribute("FunctoidID", "20"), new XAttribute("Functoid-FID", "260"), new XElement("Input-Parameters", Parameter("7")),
                new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string F(string a) { return a; }")))));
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
        var mapping = JsonSerializer.Serialize(completed, ParsedDataMapping.JsonOptions);
        const string input = "<In xmlns='urn:source'><Group><GroupId>G1</GroupId><Item><Id>10</Id></Item><Item><Id>20</Id></Item></Group><Group><GroupId>G2</GroupId></Group></In>";
        var structured = StructuredXml.Parse(input, token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(mapping, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        Assert.Equal(new[] { expected, "0" }, output.Root!.Elements().Select(block => block.Element(XName.Get("Total", "urn:target"))!.Value));
    }

    [Theory]
    [InlineData(324, "30", "0")]
    [InlineData(325, "15", "")]
    [InlineData(326, "10", "")]
    [InlineData(327, "20", "")]
    [InlineData(328, "1020", "")]
    public async Task CumulativeChildValuesMatchLegacyPerParent(int fid, string total, string empty)
    {
        var token = TestContext.Current.CancellationToken;
        var source = SourceSchema.Replace("<xs:element name=\"Item\"", "<xs:element name=\"GroupId\" type=\"xs:string\"/><xs:element name=\"Item\"", StringComparison.Ordinal);
        var target = TargetSchema.Replace("<xs:element name=\"Row\"", "<xs:element name=\"Label\" type=\"xs:string\"/><xs:element name=\"Total\" type=\"xs:string\"/><xs:element name=\"Row\"", StringComparison.Ordinal);
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.Add(Link("In/Group/GroupId", "Out/Block/Label", 5),
            new XElement("Link", new XAttribute("LinkID", "6"), new XAttribute("LinkFrom", NativeMapImportTests.Path("In/Group/Item/Id")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "7"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Out/Block/Total"))));
        links.AddAfterSelf(new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", fid),
            new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "6"), new XAttribute("linkIndex", "0"))))));
        var map = document.ToString();
        Assert.True(IsDirect(map, source, target));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [target], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [target], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        const string input = "<In xmlns='urn:source'><Group><GroupId>G1</GroupId><Item><Id>10</Id></Item><Item><Id>20</Id></Item></Group><Group><GroupId>G2</GroupId></Group></In>";
        var structured = StructuredXml.Parse(input, token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        var name = XName.Get("Total", "urn:target");
        Assert.Equal(expected.Root!.Elements().Select(block => block.Element(name)!.Value), output.Root!.Elements().Select(block => block.Element(name)!.Value));
        Assert.Equal(new[] { total, empty }, output.Root.Elements().Select(block => block.Element(name)!.Value));
    }

    [Fact]
    public void RecordCountOfActiveRepeatRemainsOnValidatedPath()
    {
        var token = TestContext.Current.CancellationToken;
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == "4").Remove();
        links.Add(new XElement("Link", new XAttribute("LinkID", "4"), new XAttribute("LinkFrom", NativeMapImportTests.Path("In/Group/Item")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "5"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Out/Block/Row/Value"))));
        links.AddAfterSelf(new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", "322"),
            new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "4"), new XAttribute("linkIndex", "0"))))));
        var map = document.ToString();
        Assert.False(IsDirect(map, SourceSchema, TargetSchema));
        var previousError = Record.Exception(() =>
        {
            var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [TargetSchema], token, embedSchemas: false);
            _ = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [TargetSchema], token, allowStubs: true);
        });
        var actualError = Record.Exception(() => BizTalkSharedMapConverter.Convert(map, [SourceSchema], [TargetSchema], token));
        Assert.NotNull(previousError);
        Assert.Equal(previousError.GetType(), actualError?.GetType());
        Assert.Equal(previousError.Message, actualError!.Message);
    }

    [Theory]
    [InlineData("scalar")]
    [InlineData("constant")]
    [InlineData("nonenclosing")]
    public void UnsupportedIterationScopesRemainOnValidatedPath(string variant)
    {
        var token = TestContext.Current.CancellationToken;
        var target = TargetSchema.Replace("<xs:element name=\"Row\"", "<xs:element name=\"Label\" type=\"xs:string\"/><xs:element name=\"Row\"", StringComparison.Ordinal);
        var document = Map();
        var links = document.Descendants("Links").Single();
        var from = variant == "scalar" ? "In/Group/Item/Id" : "In/Group/Item";
        links.Add(new XElement("Link", new XAttribute("LinkID", "5"), new XAttribute("LinkFrom", NativeMapImportTests.Path(from)), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "6"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path(variant == "nonenclosing" ? "Out/Block/Label" : "Out/Block/Row/Value"))));
        if (variant != "nonenclosing") links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == "4").Remove();
        var parameter = new XElement("Parameter", new XAttribute("Type", variant == "constant" ? "constant" : "link"), new XAttribute("Value", "5"), new XAttribute("linkIndex", "0"));
        links.AddAfterSelf(new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", "474"), new XElement("Input-Parameters", parameter))));
        var map = document.ToString();
        Assert.False(IsDirect(map, SourceSchema, target));
        var previousError = Record.Exception(() =>
        {
            var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [target], token, embedSchemas: false);
            _ = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [target], token, allowStubs: true);
        });
        var actualError = Record.Exception(() => BizTalkSharedMapConverter.Convert(map, [SourceSchema], [target], token));
        Assert.NotNull(previousError);
        Assert.Equal(previousError.GetType(), actualError?.GetType());
        Assert.Equal(previousError.Message, actualError!.Message);
    }

    [Fact]
    public async Task NestedLogicalRecordGatesPreserveGroupingAndWarnings()
    {
        var token = TestContext.Current.CancellationToken;
        var source = SourceSchema.Replace("<xs:element name=\"Item\"", "<xs:element name=\"GroupId\" type=\"xs:string\"/><xs:element name=\"Item\"", StringComparison.Ordinal);
        var target = TargetSchema.Replace("<xs:element name=\"Row\"", "<xs:element name=\"Label\" type=\"xs:string\"/><xs:element name=\"Row\"", StringComparison.Ordinal);
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == "4").Remove();
        links.Add(Link("In/Group/GroupId", "Out/Block/Label", 4));
        XElement Parameter(string type, string value, int index) => new("Parameter", new XAttribute("Type", type), new XAttribute("Value", value), new XAttribute("linkIndex", index));
        XElement Gate(int id, int input, string value) => new("Functoid", new XAttribute("FunctoidID", id), new XAttribute("Functoid-FID", 315),
            new XElement("Input-Parameters", Parameter("link", input.ToString(System.Globalization.CultureInfo.InvariantCulture), 0), Parameter("constant", value, 1)));
        links.Add(new XElement("Link", new XAttribute("LinkID", 5), new XAttribute("LinkFrom", NativeMapImportTests.Path("In/Group/Item/Id")), new XAttribute("LinkTo", 10)),
            new XElement("Link", new XAttribute("LinkID", 6), new XAttribute("LinkFrom", 10), new XAttribute("LinkTo", NativeMapImportTests.Path("Out/Block/Row"))),
            new XElement("Link", new XAttribute("LinkID", 7), new XAttribute("LinkFrom", NativeMapImportTests.Path("In/Group/GroupId")), new XAttribute("LinkTo", 20)),
            new XElement("Link", new XAttribute("LinkID", 8), new XAttribute("LinkFrom", 20), new XAttribute("LinkTo", NativeMapImportTests.Path("Out/Block"))));
        links.AddAfterSelf(new XElement("Functoids", Gate(10, 5, "A"), Gate(20, 7, "G1")));
        var map = document.ToString();
        Assert.True(IsDirect(map, source, target));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [target], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [target], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        const string input = "<In xmlns='urn:source'><Group><GroupId>G1</GroupId><Item><Id>A</Id></Item><Item><Id>B</Id></Item></Group><Group><GroupId>G2</GroupId><Item><Id>A</Id></Item></Group></In>";
        var structured = StructuredXml.Parse(input, token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        Assert.Equal(expected.Root!.Elements().Select(block => block.Elements().Select(element => (element.Name, element.Value)).ToArray()),
            output.Root!.Elements().Select(block => block.Elements().Select(element => (element.Name, element.Value)).ToArray()));
        var block = Assert.Single(output.Root.Elements());
        Assert.Equal("G1", block.Element(XName.Get("Label", "urn:target"))!.Value);
        Assert.Equal("A", Assert.Single(block.Elements(XName.Get("Row", "urn:target"))).Element(XName.Get("Code", "urn:target"))!.Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FormulaInfersNestedRepeatWithExplicitParent(bool conditional)
    {
        var token = TestContext.Current.CancellationToken;
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.Elements("Link").Where(link => (string?)link.Attribute("LinkID") is "2" or "3").Remove();
        links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == "4").SetAttributeValue("LinkTo", "10");
        links.Add(new XElement("Link", new XAttribute("LinkID", "5"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Out/Block/Row/Value"))));
        XElement Parameter(string type, string value, int index) => new("Parameter", new XAttribute("Type", type), new XAttribute("Value", value), new XAttribute("linkIndex", index));
        var parameters = conditional
            ? new XElement("Input-Parameters", Parameter("constant", "true", 0), Parameter("link", "4", 1))
            : new XElement("Input-Parameters", Parameter("link", "4", 0), Parameter("constant", "!", 1));
        links.AddAfterSelf(new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", conditional ? 374 : 107), parameters)));
        var map = document.ToString();
        Assert.True(IsDirect(map, SourceSchema, TargetSchema));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        Assert.Contains(actual.Warnings, warning => warning.Contains("record link(s) were inferred", StringComparison.Ordinal));
        const string input = "<In xmlns='urn:source'><Group><Item><Text>x</Text></Item><Item><Text>y</Text></Item></Group><Group><Item><Text>z</Text></Item></Group></In>";
        var structured = StructuredXml.Parse(input, token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        Assert.Equal(expected.Root!.Elements().Select(block => block.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()).ToArray()),
            output.Root!.Elements().Select(block => block.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()).ToArray()));
        Assert.Equal(new[] { 2, 1 }, output.Root.Elements().Select(block => block.Elements().Count()));
    }

    [Fact]
    public async Task FormulaInsideNestedRepeatMatchesLegacyArtifactsAndGrouping()
    {
        var token = TestContext.Current.CancellationToken;
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == "4").SetAttributeValue("LinkTo", "10");
        links.Add(new XElement("Link", new XAttribute("LinkID", "5"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Out/Block/Row/Value"))));
        links.AddAfterSelf(new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", "107"),
            new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "4"), new XAttribute("linkIndex", "0")),
                new XElement("Parameter", new XAttribute("Type", "constant"), new XAttribute("Value", "!"), new XAttribute("linkIndex", "1"))))));
        var map = document.ToString();
        Assert.True(IsDirect(map, SourceSchema, TargetSchema));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        const string input = "<In xmlns='urn:source'><Group><Item><Id>A</Id><Text>x</Text></Item><Item><Id>B</Id></Item></Group><Group><Item><Id>C</Id><Text>z</Text></Item></Group></In>";
        var structured = StructuredXml.Parse(input, token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        Assert.Equal(expected.Root!.Elements().Select(block => block.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()).ToArray()),
            output.Root!.Elements().Select(block => block.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()).ToArray()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ParentAndMixedScopeFormulasMatchLegacy(bool mixed)
    {
        var token = TestContext.Current.CancellationToken;
        var source = SourceSchema.Replace("<xs:element name=\"Item\"", "<xs:element name=\"GroupId\" type=\"xs:string\"/><xs:element name=\"Item\"", StringComparison.Ordinal);
        var target = TargetSchema.Replace("<xs:element name=\"Row\"", "<xs:element name=\"Label\" type=\"xs:string\"/><xs:element name=\"Row\"", StringComparison.Ordinal);
        var document = Map();
        var links = document.Descendants("Links").Single();
        var inputLink = links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == "4");
        inputLink.SetAttributeValue("LinkFrom", NativeMapImportTests.Path("In/Group/GroupId"));
        inputLink.SetAttributeValue("LinkTo", "10");
        links.Add(Link("In/Group/GroupId", "Out/Block/Label", 6));
        links.Add(new XElement("Link", new XAttribute("LinkID", "5"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Out/Block/Row/Value"))));
        var parameters = new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "4"), new XAttribute("linkIndex", "0")),
            new XElement("Parameter", new XAttribute("Type", "constant"), new XAttribute("Value", "!"), new XAttribute("linkIndex", "1")));
        if (mixed)
        {
            links.Add(new XElement("Link", new XAttribute("LinkID", "7"), new XAttribute("LinkFrom", NativeMapImportTests.Path("In/Group/Item/Id")), new XAttribute("LinkTo", "10")));
            parameters.Add(new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "7"), new XAttribute("linkIndex", "2")));
        }
        links.AddAfterSelf(new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", "107"), parameters)));
        var map = document.ToString();
        Assert.True(IsDirect(map, source, target));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [target], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [target], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        const string input = "<In xmlns='urn:source'><Group><GroupId>G1</GroupId><Item><Id>A</Id></Item><Item><Id>B</Id></Item></Group><Group><GroupId>G2</GroupId><Item><Id>C</Id></Item></Group></In>";
        var structured = StructuredXml.Parse(input, token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        var ns = XNamespace.Get("urn:target");
        Assert.Equal(expected.Root!.Elements(ns + "Block").SelectMany(block => block.Elements(ns + "Row")).Select(row => row.Element(ns + "Value")!.Value),
            output.Root!.Elements(ns + "Block").SelectMany(block => block.Elements(ns + "Row")).Select(row => row.Element(ns + "Value")!.Value));
        Assert.Equal(mixed ? new[] { "G1!A", "G1!B", "G2!C" } : new[] { "G1!", "G1!", "G2!" },
            output.Root.Elements(ns + "Block").SelectMany(block => block.Elements(ns + "Row")).Select(row => row.Element(ns + "Value")!.Value));
    }

    [Theory]
    [InlineData("")]
    [InlineData("constant <&> value")]
    public async Task ConstantsInsideNestedRepeatMatchExistingConversion(string value)
    {
        var token = TestContext.Current.CancellationToken;
        var document = Map();
        document.Descendants("Link").Single(link => (string?)link.Attribute("LinkID") == "4").Remove();
        document.Root!.Add(new XElement("TreeValues", new XElement("ConstantValues", new XElement("Value",
            new XAttribute("Query", NativeMapImportTests.Path("Out/Block/Row/Value")), new XAttribute("value", value)))));
        var map = document.ToString();
        Assert.True(IsDirect(map, SourceSchema, TargetSchema));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(previous.Warnings, actual.Shared.Warnings);
        Assert.Equal(native.Warnings, actual.Warnings);
        const string input = "<In xmlns='urn:source'><Group><Item><Id>A</Id></Item><Item><Id>B</Id></Item></Group></In>";
        var structured = StructuredXml.Parse(input, token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        var values = output.Root!.Elements(XName.Get("Block", "urn:target")).SelectMany(block => block.Elements(XName.Get("Row", "urn:target"))).Select(row => row.Element(XName.Get("Value", "urn:target"))!.Value).ToArray();
        Assert.Equal(new[] { value, value }, values);
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        Assert.Equal(expected.Root!.Elements(XName.Get("Block", "urn:target")).SelectMany(block => block.Elements(XName.Get("Row", "urn:target"))).Select(row => row.Element(XName.Get("Value", "urn:target"))!.Value), values);
    }

    [Theory]
    [InlineData("<In xmlns='urn:source'/>")]
    [InlineData("<In xmlns='urn:source'><Group/></In>")]
    [InlineData("<In xmlns='urn:source'><Group><Item><Id>A</Id><Text>x</Text></Item><Item><Id>B</Id></Item></Group><Group><Item><Id>C</Id><Text>z</Text></Item></Group></In>")]
    public async Task PairedNestedRepeatsMatchPreviousArtifactsAndGrouping(string input)
    {
        var token = TestContext.Current.CancellationToken;
        var map = Map().ToString();
        Assert.True(IsDirect(map, SourceSchema, TargetSchema));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(previous.Warnings, actual.Shared.Warnings);
        Assert.Equal(native.Warnings, actual.Warnings);
        var structured = StructuredXml.Parse(input, token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        Assert.Equal(expected.Root!.Name, output.Root!.Name);
        Assert.Equal(expected.Root.Elements().Select(block => block.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()).ToArray()),
            output.Root.Elements().Select(block => block.Elements().Select(row => row.Elements().Select(value => (value.Name, value.Value)).ToArray()).ToArray()));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task NestedRepeatsWithOuterScalarMatchArtifactAndOutputOrder(bool scalarAfterInner, bool optional)
    {
        var token = TestContext.Current.CancellationToken;
        XNamespace xs = "http://www.w3.org/2001/XMLSchema";
        string AddScalar(string schema, string record, string name)
        {
            var document = XDocument.Parse(schema);
            var sequence = document.Descendants(xs + "element").Single(element => (string?)element.Attribute("name") == record)
                .Element(xs + "complexType")!.Element(xs + "sequence")!;
            var scalar = new XElement(xs + "element", new XAttribute("name", name), new XAttribute("type", "xs:string"));
            if (optional) scalar.SetAttributeValue("minOccurs", "0");
            if (scalarAfterInner) sequence.Add(scalar); else sequence.AddFirst(scalar);
            return document.ToString();
        }
        var source = AddScalar(SourceSchema, "Group", "GroupId");
        var target = AddScalar(TargetSchema, "Block", "Label");
        var mapDocument = Map();
        mapDocument.Descendants("Links").Single().Add(Link("In/Group/GroupId", "Out/Block/Label", 5));
        var map = mapDocument.ToString();
        Assert.True(IsDirect(map, source, target));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [target], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [target], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(previous.Warnings, actual.Shared.Warnings);
        Assert.Equal(native.Warnings, actual.Warnings);
        var groupContent = scalarAfterInner ? "<Item><Id>A</Id></Item><GroupId>G</GroupId>" : "<GroupId>G</GroupId><Item><Id>A</Id></Item>";
        var absentGroup = optional ? "<Group><Item><Id>B</Id></Item></Group>" : "";
        var input = $"<In xmlns='urn:source'><Group>{groupContent}</Group>{absentGroup}</In>";
        var structured = StructuredXml.Parse(input, token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        Assert.Equal(expected.Root!.Elements().Select(block => block.Elements().Select(element => (element.Name, element.Value)).ToArray()),
            output.Root!.Elements().Select(block => block.Elements().Select(element => (element.Name, element.Value)).ToArray()));
        if (optional) Assert.Null(output.Root.Elements().Last().Element(XName.Get("Label", "urn:target")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NestedImportRunsWithUnqualifiedAndEscapedHttpNamespaces(bool qualified)
    {
        var token = TestContext.Current.CancellationToken;
        var source = qualified ? SourceSchema.Replace("urn:source", "https://example.test/a~b/source", StringComparison.Ordinal)
            : SourceSchema.Replace(" targetNamespace=\"urn:source\" elementFormDefault=\"qualified\"", "", StringComparison.Ordinal);
        var target = qualified ? TargetSchema.Replace("urn:target", "https://example.test/a~b/target", StringComparison.Ordinal)
            : TargetSchema.Replace(" targetNamespace=\"urn:target\" elementFormDefault=\"qualified\"", "", StringComparison.Ordinal);
        var map = Map().ToString();
        Assert.True(IsDirect(map, source, target));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [target], token, allowStubs: true);
        var converted = BizTalkSharedMapConverter.Convert(map, [source], [target], token).Shared;
        Assert.Equal(previous, converted with { Warnings = previous.Warnings });
        Assert.Equal(previous.Warnings, converted.Warnings);
        var inputNamespace = qualified ? " xmlns='https://example.test/a~b/source'" : "";
        var input = new IntegrationPayload("input.xml", BinaryData.FromString($"<In{inputNamespace}><Group><Item><Id>A</Id></Item></Group><Group><Item><Id>B</Id><Text>x</Text></Item></Group></In>"), "application/xml", new Dictionary<string, string> { ["marker"] = "retained" });
        var step = new ModuleStepDefinition { Module = StructuredXmlMapRenderModule.ModuleId, Settings = new() { ["mappingJson"] = converted.MappingJson, ["shapeJson"] = converted.ShapeJson, ["sourceRoot"] = converted.SourceRoot! } };
        var batch = await new StructuredXmlMapRenderModule(ParsedDataMappingTests.TransformInvoker()).RenderAsync(ParsedDataMappingTests.Context, new IntegrationBatch([input]), step, token);
        var payload = Assert.Single(batch.Payloads);
        Assert.Equal("retained", payload.Metadata["marker"]);
        var ns = qualified ? "https://example.test/a~b/target" : "";
        var blocks = XDocument.Parse(payload.GetText()).Root!.Elements(XName.Get("Block", ns)).ToArray();
        Assert.Equal(new[] { "A", "B" }, blocks.Select(block => block.Element(XName.Get("Row", ns))!.Element(XName.Get("Code", ns))!.Value));
        Assert.Null(blocks[0].Element(XName.Get("Row", ns))!.Element(XName.Get("Value", ns)));
        Assert.Equal("x", blocks[1].Element(XName.Get("Row", ns))!.Element(XName.Get("Value", ns))!.Value);
    }

    [Fact]
    public async Task OptionalSourceToRequiredNestedTargetPreservesWarningAndOmission()
    {
        var token = TestContext.Current.CancellationToken;
        var target = TargetSchema.Replace("name=\"Value\" type=\"xs:string\" minOccurs=\"0\"", "name=\"Value\" type=\"xs:string\"", StringComparison.Ordinal);
        var map = Map().ToString();
        Assert.True(IsDirect(map, SourceSchema, target));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [target], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [target], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [target], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        Assert.Contains(actual.Warnings, warning => warning.Contains("optional source", StringComparison.Ordinal));
        var input = StructuredXml.Parse("<In xmlns='urn:source'><Group><Item><Id>A</Id></Item></Group></In>", token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, input, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        XNamespace ns = "urn:target";
        Assert.Null(output.Root!.Element(ns + "Block")!.Element(ns + "Row")!.Element(ns + "Value"));
    }

    [Theory]
    [InlineData("<In xmlns='urn:source'/>", false, false)]
    [InlineData("<In xmlns='urn:source'><Group><Layer><Item><Id>A</Id><Text>x</Text></Item><Item><Id>B</Id></Item></Layer><Layer><Item><Id>C</Id></Item></Layer></Group></In>", false, false)]
    [InlineData("<In xmlns='urn:source'><Group><Layer><Label>L</Label><Item><Id>A</Id></Item></Layer><Layer><Item><Id>B</Id></Item></Layer></Group></In>", true, false)]
    [InlineData("<In xmlns='urn:source'><Group><Layer><Item><Id>A</Id></Item><Label>L</Label></Layer><Layer><Item><Id>B</Id></Item></Layer></Group></In>", true, true)]
    public async Task ThreePairedRepeatLevelsMatchPreviousArtifactsAndOutput(string input, bool middleScalar, bool afterInner)
    {
        var token = TestContext.Current.CancellationToken;
        XNamespace xs = "http://www.w3.org/2001/XMLSchema";
        string Wrap(string schema, string innerName, string wrapperName)
        {
            var document = XDocument.Parse(schema);
            var inner = document.Descendants(xs + "element").Single(element => (string?)element.Attribute("name") == innerName);
            inner.ReplaceWith(new XElement(xs + "element", new XAttribute("name", wrapperName), new XAttribute("minOccurs", "0"),
                new XAttribute("maxOccurs", "unbounded"), new XElement(xs + "complexType", new XElement(xs + "sequence", new XElement(inner)))));
            return document.ToString();
        }
        var source = Wrap(SourceSchema, "Item", "Layer");
        var target = Wrap(TargetSchema, "Row", "Section");
        string AddMiddleScalar(string schema, string record, string name)
        {
            var tree = XDocument.Parse(schema);
            var sequence = tree.Descendants(xs + "element").Single(element => (string?)element.Attribute("name") == record)
                .Element(xs + "complexType")!.Element(xs + "sequence")!;
            var scalar = new XElement(xs + "element", new XAttribute("name", name), new XAttribute("type", "xs:string"), new XAttribute("minOccurs", "0"));
            if (afterInner) sequence.Add(scalar); else sequence.AddFirst(scalar);
            return tree.ToString();
        }
        if (middleScalar)
        {
            source = AddMiddleScalar(source, "Layer", "Label");
            target = AddMiddleScalar(target, "Section", "Caption");
        }
        var document = Map();
        foreach (var link in document.Descendants("Link"))
        {
            link.SetAttributeValue("LinkFrom", link.Attribute("LinkFrom")!.Value.Replace("/*[local-name()='Item']", "/*[local-name()='Layer']/*[local-name()='Item']", StringComparison.Ordinal));
            link.SetAttributeValue("LinkTo", link.Attribute("LinkTo")!.Value.Replace("/*[local-name()='Row']", "/*[local-name()='Section']/*[local-name()='Row']", StringComparison.Ordinal));
        }
        document.Descendants("Links").Single().Add(Link("In/Group/Layer", "Out/Block/Section", 5));
        if (middleScalar) document.Descendants("Links").Single().Add(Link("In/Group/Layer/Label", "Out/Block/Section/Caption", 6));
        var map = document.ToString();
        Assert.True(IsDirect(map, source, target));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [target], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [target], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(previous.Warnings, actual.Shared.Warnings);
        Assert.Equal(native.Warnings, actual.Warnings);
        var structured = StructuredXml.Parse(input, token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        Assert.True(XNode.DeepEquals(expected.Root, output.Root));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public async Task DeepPairedRepeatsRespectBoundsAndMatchValidatedConversion(int depth)
    {
        var token = TestContext.Current.CancellationToken;
        XNamespace xs = "http://www.w3.org/2001/XMLSchema";
        string Schema(string ns, string root, string prefix, string scalar)
        {
            XElement child = new(xs + "element", new XAttribute("name", scalar), new XAttribute("type", "xs:string"));
            for (var index = depth - 1; index >= 0; index--)
                child = new XElement(xs + "element", new XAttribute("name", prefix + index), new XAttribute("minOccurs", "0"), new XAttribute("maxOccurs", "unbounded"), new XElement(xs + "complexType", new XElement(xs + "sequence", child)));
            return new XElement(xs + "schema", new XAttribute(XNamespace.Xmlns + "xs", xs.NamespaceName), new XAttribute("targetNamespace", ns), new XAttribute("elementFormDefault", "qualified"),
                new XElement(xs + "element", new XAttribute("name", root), new XElement(xs + "complexType", new XElement(xs + "sequence", child)))).ToString();
        }
        var source = Schema("urn:source", "In", "S", "Value");
        var target = Schema("urn:target", "Out", "T", "Result");
        var sourcePath = "In";
        var targetPath = "Out";
        var links = new List<XElement>();
        for (var index = 0; index < depth; index++)
        {
            sourcePath += "/S" + index;
            targetPath += "/T" + index;
            links.Add(Link(sourcePath, targetPath, index + 1));
        }
        links.Add(Link(sourcePath + "/Value", targetPath + "/Result", depth + 1));
        var map = new XElement("mapsource", new XElement("SrcTree", new XAttribute("RootNode_Name", "In")), new XElement("TrgTree", new XAttribute("RootNode_Name", "Out")),
            new XElement("Pages", new XElement("Page", new XElement("Links", links)))).ToString();
        if (depth > 7)
        {
            Assert.False(IsDirect(map, source, target));
            return;
        }
        Assert.True(IsDirect(map, source, target));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [target], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [target], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(previous.Warnings, actual.Shared.Warnings);
        Assert.Equal(native.Warnings, actual.Warnings);
        var content = "<Value>A</Value>";
        for (var index = depth - 1; index >= 0; index--) content = $"<S{index}>{content}</S{index}>";
        foreach (var input in new[] { "<In xmlns='urn:source'/>", $"<In xmlns='urn:source'>{content}</In>" })
        {
            var structured = StructuredXml.Parse(input, token).ToJsonString();
            var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
            var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
            var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
            Assert.True(XNode.DeepEquals(expected.Root, output.Root));
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task UnmappedRepeatedScalarsPreserveArtifactsWarningsAndOutput(bool outer, bool required, bool after)
    {
        var token = TestContext.Current.CancellationToken;
        XNamespace xs = "http://www.w3.org/2001/XMLSchema";
        var schema = XDocument.Parse(TargetSchema);
        var sequence = schema.Descendants(xs + "element").Single(element => (string?)element.Attribute("name") == (outer ? "Block" : "Row"))
            .Element(xs + "complexType")!.Element(xs + "sequence")!;
        var extra = new XElement(xs + "element", new XAttribute("name", "Extra"), new XAttribute("type", "xs:string"), new XAttribute("minOccurs", required ? "1" : "0"));
        if (after) sequence.Add(extra); else sequence.AddFirst(extra);
        var target = schema.ToString();
        var map = Map().ToString();
        Assert.True(IsDirect(map, SourceSchema, target));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [target], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [target], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [target], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(previous.Warnings, actual.Shared.Warnings);
        Assert.Equal(native.Warnings, actual.Warnings);
        Assert.Equal(native.PendingFunctions, actual.PendingFunctions);
        Assert.Equal(required, actual.Warnings.Any(warning => warning.Contains("required target element(s) have no link", StringComparison.Ordinal)));
        foreach (var input in new[] { "<In xmlns='urn:source'/>", "<In xmlns='urn:source'><Group/><Group><Item><Id>A</Id><Text>x</Text></Item><Item><Id>B</Id></Item></Group></In>" })
        {
            var structured = StructuredXml.Parse(input, token).ToJsonString();
            var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
            var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
            var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
            Assert.True(XNode.DeepEquals(expected.Root, output.Root));
            Assert.Empty(output.Descendants(XName.Get("Extra", "urn:target")));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task NestedRepeatAttributesRunThroughProductionRenderer(bool constantInnerAttribute, bool httpNamespace)
    {
        var token = TestContext.Current.CancellationToken;
        XNamespace xs = "http://www.w3.org/2001/XMLSchema";
        string AddAttributes(string text, string record, params (string Name, bool Required)[] attributes)
        {
            var schema = XDocument.Parse(text);
            schema.Root!.SetAttributeValue("attributeFormDefault", "qualified");
            var type = schema.Descendants(xs + "element").Single(element => (string?)element.Attribute("name") == record).Element(xs + "complexType")!;
            foreach (var (name, required) in attributes)
                type.Add(new XElement(xs + "attribute", new XAttribute("name", name), new XAttribute("type", "xs:string"), new XAttribute("use", required ? "required" : "optional")));
            return schema.ToString();
        }
        var sourceNamespace = httpNamespace ? "https://example.test/a~b/source" : "urn:source";
        var targetNamespace = httpNamespace ? "https://example.test/a~b/target" : "urn:target";
        var source = AddAttributes(SourceSchema.Replace("urn:source", sourceNamespace, StringComparison.Ordinal), "Group", ("Key", false));
        var target = AddAttributes(TargetSchema.Replace("urn:target", targetNamespace, StringComparison.Ordinal), "Block", ("KeyOut", true), ("Extra", true));
        var targetDocument = XDocument.Parse(target);
        var row = targetDocument.Descendants(xs + "element").Single(element => (string?)element.Attribute("name") == "Row").Element(xs + "complexType")!;
        row.Element(xs + "sequence")!.Elements(xs + "element").Single(element => (string?)element.Attribute("name") == "Value").Remove();
        row.Add(new XElement(xs + "attribute", new XAttribute("name", "Value"), new XAttribute("type", "xs:string")));
        target = targetDocument.ToString();
        var document = Map();
        document.Descendants("Links").Single().Add(Link("In/Group/@Key", "Out/Block/@KeyOut", 5));
        var valueLink = document.Descendants("Link").Single(link => (string?)link.Attribute("LinkID") == "4");
        if (constantInnerAttribute)
        {
            valueLink.Remove();
            document.Root!.Add(new XElement("TreeValues", new XElement("ConstantValues", new XElement("Value", new XAttribute("Query", NativeMapImportTests.Path("Out/Block/Row/@Value")), new XAttribute("value", "<&")))));
        }
        else valueLink.SetAttributeValue("LinkTo", NativeMapImportTests.Path("Out/Block/Row/@Value"));
        var map = document.ToString();
        Assert.True(IsDirect(map, source, target));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [target], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [target], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(previous.Warnings, actual.Shared.Warnings);
        Assert.Equal(native.Warnings, actual.Warnings);
        Assert.Contains(actual.Warnings, warning => warning.Contains("required target element(s) have no link", StringComparison.Ordinal));
        Assert.Contains(actual.Warnings, warning => warning.Contains("feed a required target from an optional source", StringComparison.Ordinal));
        var payload = new IntegrationPayload("sample.xml", BinaryData.FromString($"<In xmlns='{sourceNamespace}' xmlns:s='{sourceNamespace}'><Group s:Key='G'><Item><Id>A</Id><Text>x</Text></Item><Item><Id>B</Id></Item></Group><Group/></In>"), "application/xml", new Dictionary<string, string> { ["correlation"] = "kept" });
        var step = new ModuleStepDefinition { Module = StructuredXmlMapRenderModule.ModuleId, Settings = new() { ["mappingJson"] = actual.Shared.MappingJson, ["shapeJson"] = actual.Shared.ShapeJson, ["sourceRoot"] = actual.Shared.SourceRoot! } };
        var batch = await new StructuredXmlMapRenderModule(ParsedDataMappingTests.TransformInvoker()).RenderAsync(ParsedDataMappingTests.Context, new IntegrationBatch([payload]), step, token);
        var rendered = Assert.Single(batch.Payloads);
        Assert.Equal("kept", rendered.Metadata["correlation"]);
        var output = XDocument.Parse(rendered.GetText());
        XNamespace ns = targetNamespace;
        var blocks = output.Root!.Elements(ns + "Block").ToArray();
        Assert.Equal(2, blocks.Length);
        Assert.Equal("G", (string?)blocks[0].Attribute(ns + "KeyOut"));
        Assert.Null(blocks[1].Attribute(ns + "KeyOut"));
        Assert.All(blocks, block => Assert.Null(block.Attribute(ns + "Extra")));
        var rows = blocks[0].Elements(ns + "Row").ToArray();
        Assert.Equal(new[] { "A", "B" }, rows.Select(row => (string?)row.Element(ns + "Code")));
        Assert.Equal(constantInnerAttribute ? "<&" : "x", (string?)rows[0].Attribute(ns + "Value"));
        Assert.Equal(constantInnerAttribute ? "<&" : null, (string?)rows[1].Attribute(ns + "Value"));
        Assert.Empty(blocks[1].Elements());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingNestedRecordLinksAreInferredFromSameScopeFields(bool inferOuter)
    {
        var token = TestContext.Current.CancellationToken;
        var document = Map();
        document.Descendants("Link").Single(link => (string?)link.Attribute("LinkID") == "2").Remove();
        var source = SourceSchema;
        var target = TargetSchema;
        if (inferOuter)
        {
            document.Descendants("Link").Single(link => (string?)link.Attribute("LinkID") == "1").Remove();
            source = source.Replace("name=\"Item\" minOccurs", "name=\"Label\" type=\"xs:string\"/><xs:element name=\"Item\" minOccurs", StringComparison.Ordinal);
            target = target.Replace("name=\"Row\" minOccurs", "name=\"Caption\" type=\"xs:string\"/><xs:element name=\"Row\" minOccurs", StringComparison.Ordinal);
            document.Descendants("Links").Single().Add(Link("In/Group/Label", "Out/Block/Caption", 5));
        }
        var map = document.ToString();
        Assert.True(IsDirect(map, source, target));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [target], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [target], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(previous.Warnings, actual.Shared.Warnings);
        Assert.Equal(native.Warnings, actual.Warnings);
        Assert.Equal(native.PendingFunctions, actual.PendingFunctions);
        Assert.Contains(actual.Warnings, warning => warning.StartsWith(inferOuter ? "2 record link(s) were inferred" : "1 record link(s) were inferred", StringComparison.Ordinal));
        var input = inferOuter ? "<In xmlns='urn:source'><Group><Label>G</Label><Item><Id>A</Id></Item></Group><Group><Label>H</Label></Group></In>"
            : "<In xmlns='urn:source'><Group><Item><Id>A</Id><Text>x</Text></Item><Item><Id>B</Id></Item></Group><Group/></In>";
        var structured = StructuredXml.Parse(input, token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        Assert.True(XNode.DeepEquals(expected.Root, output.Root));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ParentScalarLinkIntoNestedRepeatMatchesLegacy(bool requiredGroup, bool missing)
    {
        var token = TestContext.Current.CancellationToken;
        var source = SourceSchema.Replace("name=\"Item\" minOccurs", "name=\"OuterValue\" type=\"xs:string\"/><xs:element name=\"Item\" minOccurs", StringComparison.Ordinal);
        if (requiredGroup) source = source.Replace("name=\"Group\" minOccurs=\"0\"", "name=\"Group\" minOccurs=\"1\"", StringComparison.Ordinal);
        var document = Map();
        document.Descendants("Link").Single(link => (string?)link.Attribute("LinkID") == "3").SetAttributeValue("LinkFrom", NativeMapImportTests.Path("In/Group/OuterValue"));
        var map = document.ToString();
        Assert.True(IsDirect(map, source, TargetSchema));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        var value1 = missing ? "" : "<OuterValue>G1</OuterValue>";
        var value2 = missing ? "" : "<OuterValue>G2</OuterValue>";
        var input = $"<In xmlns='urn:source'><Group>{value1}<Item><Id>A</Id><Text>x</Text></Item><Item><Id>B</Id></Item></Group><Group>{value2}<Item><Id>C</Id></Item></Group></In>";
        var structured = StructuredXml.Parse(input, token).ToJsonString();
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, structured, "Json", token, ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        var ns = XNamespace.Get("urn:target");
        Assert.Equal(expected.Root!.Elements(ns + "Block").SelectMany(block => block.Elements(ns + "Row")).Select(row => row.Element(ns + "Code")?.Value),
            output.Root!.Elements(ns + "Block").SelectMany(block => block.Elements(ns + "Row")).Select(row => row.Element(ns + "Code")?.Value));
        var values = missing ? requiredGroup ? new[] { "", "", "" } : new string?[] { null, null, null } : ["G1", "G1", "G2"];
        Assert.Equal(values, output.Root.Elements(ns + "Block").SelectMany(block => block.Elements(ns + "Row")).Select(row => row.Element(ns + "Code")?.Value));
    }

    [Theory]
    [InlineData("missing-outer-link")]
    [InlineData("empty-inner-repeat")]
    [InlineData("extra-outer-field")]
    [InlineData("wrong-scope")]
    [InlineData("inner-source-to-outer")]
    [InlineData("duplicate-constant")]
    [InlineData("record-constant")]
    [InlineData("unknown-constant")]
    public void UnsupportedNestedRepeatShapesUseValidatedFallback(string variant)
    {
        var document = Map();
        var source = SourceSchema;
        var target = TargetSchema;
        switch (variant)
        {
            case "missing-outer-link": document.Descendants("Link").Single(link => (string?)link.Attribute("LinkID") == "1").Remove(); break;
            case "empty-inner-repeat": document.Descendants("Link").Where(link => (string?)link.Attribute("LinkID") is "3" or "4").Remove(); break;
            case "extra-outer-field": source = source.Replace("name=\"Item\" minOccurs", "name=\"OuterValue\" type=\"xs:string\"/><xs:element name=\"Item\" minOccurs", StringComparison.Ordinal); break;
            case "wrong-scope": document.Descendants("Link").Single(link => (string?)link.Attribute("LinkID") == "2").SetAttributeValue("LinkFrom", NativeMapImportTests.Path("In/Group")); break;
            case "inner-source-to-outer":
                target = target.Replace("name=\"Row\" minOccurs", "name=\"Label\" type=\"xs:string\"/><xs:element name=\"Row\" minOccurs", StringComparison.Ordinal);
                document.Descendants("Links").Single().Add(Link("In/Group/Item/Id", "Out/Block/Label", 5)); break;
            case "duplicate-constant":
            case "record-constant":
            case "unknown-constant":
                document.Descendants("Link").Single(link => (string?)link.Attribute("LinkID") == (variant == "record-constant" ? "2" : "4")).Remove();
                var path = variant switch { "record-constant" => "Out/Block/Row", "unknown-constant" => "Out/Block/Row/Unknown", _ => "Out/Block/Row/Code" };
                document.Root!.Add(new XElement("TreeValues", new XElement("ConstantValues", new XElement("Value", new XAttribute("Query", NativeMapImportTests.Path(path)), new XAttribute("value", "x"))))); break;
        }
        var map = document.ToString();
        Assert.False(IsDirect(map, source, target));
        var token = TestContext.Current.CancellationToken;
        NativeMapConversion? native = null;
        SharedXmlMappingConversion? previous = null;
        BizTalkSharedMapConversion? converted = null;
        var expected = Record.Exception(() =>
        {
            native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
            previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [target], token, allowStubs: true);
        });
        var actual = Record.Exception(() => converted = BizTalkSharedMapConverter.Convert(map, [source], [target], token));
        Assert.Equal(expected?.GetType(), actual?.GetType());
        if (expected is not null) Assert.Equal(expected.Message, actual!.Message);
        else
        {
            Assert.Equal(previous, converted!.Shared with { Warnings = previous!.Warnings });
            Assert.Equal(previous!.Warnings, converted.Shared.Warnings);
            Assert.Equal(native!.Warnings, converted.Warnings);
        }
    }
}
