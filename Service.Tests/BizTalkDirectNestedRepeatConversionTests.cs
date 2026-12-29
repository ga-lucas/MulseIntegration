using System.Reflection;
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
    [InlineData("missing-inner-link")]
    [InlineData("extra-outer-field")]
    [InlineData("wrong-scope")]
    [InlineData("outer-source-to-inner")]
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
            case "missing-inner-link": document.Descendants("Link").Single(link => (string?)link.Attribute("LinkID") == "2").Remove(); break;
            case "extra-outer-field": source = source.Replace("name=\"Item\" minOccurs", "name=\"OuterValue\" type=\"xs:string\"/><xs:element name=\"Item\" minOccurs", StringComparison.Ordinal); break;
            case "wrong-scope": document.Descendants("Link").Single(link => (string?)link.Attribute("LinkID") == "2").SetAttributeValue("LinkFrom", NativeMapImportTests.Path("In/Group")); break;
            case "outer-source-to-inner":
                source = source.Replace("name=\"Item\" minOccurs", "name=\"OuterValue\" type=\"xs:string\"/><xs:element name=\"Item\" minOccurs", StringComparison.Ordinal);
                document.Descendants("Link").Single(link => (string?)link.Attribute("LinkID") == "3").SetAttributeValue("LinkFrom", NativeMapImportTests.Path("In/Group/OuterValue")); break;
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
