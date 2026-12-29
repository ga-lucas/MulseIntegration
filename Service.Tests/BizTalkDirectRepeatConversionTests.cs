using System.Reflection;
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
    [InlineData("missing-record-link")]
    [InlineData("nested-record")]
    [InlineData("repeated-scalar")]
    [InlineData("wrong-target")]
    [InlineData("default")]
    [InlineData("nillable")]
    [InlineData("attribute")]
    [InlineData("choice")]
    [InlineData("duplicate-id")]
    public void UnprovenRepeatsUseValidatedFallback(string variant)
    {
        var document = Map();
        var source = SourceSchema;
        var target = TargetSchema;
        switch (variant)
        {
            case "missing-record-link": document.Descendants("Link").Single(link => (string?)link.Attribute("LinkID") == "1").Remove(); break;
            case "nested-record": target = target.Replace("<xs:element name=\"Value\" type=\"xs:string\"/>", "<xs:element name=\"Other\"><xs:complexType><xs:sequence><xs:element name=\"Value\" type=\"xs:string\"/></xs:sequence></xs:complexType></xs:element>", StringComparison.Ordinal); break;
            case "repeated-scalar": source = source.Replace("name=\"Id\" type=\"xs:string\"", "name=\"Id\" type=\"xs:string\" maxOccurs=\"unbounded\"", StringComparison.Ordinal); break;
            case "wrong-target": document.Descendants("Link").First().SetAttributeValue("LinkTo", NativeMapImportTests.Path("Out/Row/Code")); break;
            case "default": source = source.Replace("name=\"Id\" type=\"xs:string\"", "name=\"Id\" type=\"xs:string\" default=\"d\"", StringComparison.Ordinal); break;
            case "nillable": source = source.Replace("name=\"Id\" type=\"xs:string\"", "name=\"Id\" type=\"xs:string\" nillable=\"true\"", StringComparison.Ordinal); break;
            case "attribute": source = source.Replace("</xs:sequence></xs:complexType></xs:element></xs:sequence>", "</xs:sequence><xs:attribute name=\"extra\" type=\"xs:string\"/></xs:complexType></xs:element></xs:sequence>", StringComparison.Ordinal); break;
            case "choice": source = source.Replace("<xs:sequence><xs:element name=\"Id\"", "<xs:choice><xs:element name=\"Id\"", StringComparison.Ordinal).Replace("name=\"Text\" type=\"xs:string\"/></xs:sequence>", "name=\"Text\" type=\"xs:string\"/></xs:choice>", StringComparison.Ordinal); break;
            case "duplicate-id": document.Descendants("Link").First().SetAttributeValue("LinkID", "2"); break;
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
