using System.Reflection;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Mulse.CompatibilityPack;
using Mulse.Modules.BuiltIn.Render;
using Mulse.Modules.Mapping;
using Service.Mapping;

namespace Service.Tests;

public sealed class BizTalkDirectOptionalScalarTests
{
    private const string SourceSchema = """
        <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:source" elementFormDefault="qualified">
          <xs:element name="Order"><xs:complexType><xs:sequence>
            <xs:element name="Required" type="xs:string"/>
            <xs:element name="Optional" type="xs:string" minOccurs="0"/>
          </xs:sequence></xs:complexType></xs:element>
        </xs:schema>
        """;
    private const string TargetSchema = """
        <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:target" elementFormDefault="qualified">
          <xs:element name="Result"><xs:complexType><xs:sequence>
            <xs:element name="First" type="xs:string" minOccurs="0"/>
            <xs:element name="Second" type="xs:string" minOccurs="0"/>
          </xs:sequence></xs:complexType></xs:element>
        </xs:schema>
        """;

    private static XElement Link(string from, string to, int id) => new("Link", new XAttribute("LinkID", id),
        new XAttribute("LinkFrom", NativeMapImportTests.Path("Order/" + from)),
        new XAttribute("LinkTo", NativeMapImportTests.Path("Result/" + to)));
    private static XDocument Map(string secondSource = "Required") => new(new XElement("mapsource",
        new XElement("SrcTree", new XAttribute("RootNode_Name", "Order")), new XElement("TrgTree", new XAttribute("RootNode_Name", "Result")),
        new XElement("Pages", new XElement("Page", new XAttribute("Name", "page"),
            new XElement("Links", Link(secondSource, "Second", 2), Link("Optional", "First", 1))))));

    private static bool IsDirect(string map, string source, string target)
    {
        var type = typeof(BizTalkSharedMapConverter).Assembly.GetType("Service.Mapping.BizTalkDirectScalarMapConverter", throwOnError: true)!;
        var method = type.GetMethod("TryConvert", BindingFlags.NonPublic | BindingFlags.Static)!;
        object?[] args = [map, new[] { source }, new[] { target }, TestContext.Current.CancellationToken, null];
        var accepted = (bool)method.Invoke(null, args)!;
        Assert.Equal(accepted, args[4] is BizTalkSharedMapConversion);
        return accepted;
    }

    private static async Task<XElement> RunShared(SharedXmlMappingConversion conversion, string input, CancellationToken token)
    {
        var source = StructuredXml.Parse(input, token);
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(conversion.MappingJson, source.ToJsonString(), "Json", token,
            ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        return XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(conversion.ShapeJson).Build(rows[0], token), token)).Root!;
    }

    [Theory]
    [InlineData("<Order xmlns='urn:source'><Required>R</Required><Optional>&lt;&amp;</Optional></Order>", "<&", "R")]
    [InlineData("<Order xmlns='urn:source'><Required>R</Required></Order>", null, "R")]
    [InlineData("<Order xmlns='urn:source'><Required>R</Required><Optional/></Order>", "", "R")]
    [InlineData("<Order xmlns='urn:source'><Optional>O</Optional></Order>", "O", "")]
    [InlineData("<Order xmlns='urn:source'/>", null, "")]
    public async Task OptionalSourceAndTargetMatchPreviousSharedAndLegacyOutputs(string input, string? first, string second)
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
        Assert.Equal(native.PendingFunctions, actual.PendingFunctions);
        var oldOutput = await RunShared(previous, input, token);
        var directOutput = await RunShared(actual.Shared, input, token);
        var legacyOutput = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token)).Root!;
        var name = XNamespace.Get("urn:target");
        Assert.Equal(first, directOutput.Element(name + "First")?.Value);
        Assert.Equal(second, directOutput.Element(name + "Second")?.Value);
        Assert.Equal(legacyOutput.Elements().Select(element => (element.Name, element.Value)), directOutput.Elements().Select(element => (element.Name, element.Value)));
        Assert.Equal(oldOutput.Elements().Select(element => (element.Name, element.Value)), directOutput.Elements().Select(element => (element.Name, element.Value)));
    }

    [Theory]
    [InlineData("<Order xmlns='urn:source'/>")]
    [InlineData("<Order xmlns='urn:source'><Optional>x</Optional></Order>")]
    public async Task OptionalSourcesToRequiredTargetsPreserveWarningsAndOutput(string input)
    {
        var token = TestContext.Current.CancellationToken;
        var target = TargetSchema.Replace(" minOccurs=\"0\"", "", StringComparison.Ordinal);
        var map = Map("Optional").ToString();
        Assert.True(IsDirect(map, SourceSchema, target));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [target], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [target], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [target], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(previous.Warnings, actual.Shared.Warnings);
        Assert.Equal(native.Warnings, actual.Warnings);
        Assert.Contains(actual.Warnings, warning => warning.StartsWith("2 link(s) feed a required target", StringComparison.Ordinal));
        var output = await RunShared(actual.Shared, input, token);
        var old = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token)).Root!;
        Assert.Equal(old.Elements().Select(element => (element.Name, element.Value)), output.Elements().Select(element => (element.Name, element.Value)));
    }

    [Fact]
    public async Task ReusedOptionalSourceOmitsBothTargetsWhenAbsent()
    {
        var token = TestContext.Current.CancellationToken;
        var map = Map("Optional").ToString();
        Assert.True(IsDirect(map, SourceSchema, TargetSchema));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [TargetSchema], token, allowStubs: true);
        var current = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [TargetSchema], token).Shared;
        Assert.Equal(previous.MappingJson, current.MappingJson);
        Assert.Equal(previous.ShapeJson, current.ShapeJson);
        var missing = await RunShared(current, "<Order xmlns='urn:source'><Required>R</Required></Order>", token);
        Assert.Empty(missing.Elements());
        var present = await RunShared(current, "<Order xmlns='urn:source'><Optional>x</Optional></Order>", token);
        Assert.Equal(["x", "x"], present.Elements().Select(element => element.Value));
    }

    [Fact]
    public async Task RequiredSourceToOptionalTargetStillWritesEmptyValueWhenSourceIsMissing()
    {
        var token = TestContext.Current.CancellationToken;
        var document = Map("Required");
        document.Descendants("Link").Last().SetAttributeValue("LinkFrom", NativeMapImportTests.Path("Order/Required"));
        var map = document.ToString();
        Assert.True(IsDirect(map, SourceSchema, TargetSchema));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [TargetSchema], token, allowStubs: true);
        var current = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [TargetSchema], token).Shared;
        Assert.Equal(previous.MappingJson, current.MappingJson);
        Assert.Equal(previous.ShapeJson, current.ShapeJson);
        var output = await RunShared(current, "<Order xmlns='urn:source'/>", token);
        Assert.Equal(["", ""], output.Elements().Select(element => element.Value));
    }

    [Theory]
    [InlineData("<Order xmlns='urn:source'><Required>R</Required><Optional>a</Optional><Optional>b</Optional></Order>")]
    [InlineData("<Order xmlns='urn:source' xmlns:xsi='http://www.w3.org/2001/XMLSchema-instance'><Required>R</Required><Optional xsi:nil='true'/></Order>")]
    [InlineData("<Order xmlns='urn:source'><Required>R</Required><Optional><Nested>x</Nested></Optional></Order>")]
    public async Task InvalidOptionalValuesPreserveExistingSharedRuntimeBehavior(string input)
    {
        var token = TestContext.Current.CancellationToken;
        var map = Map().ToString();
        Assert.True(IsDirect(map, SourceSchema, TargetSchema));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [TargetSchema], token, allowStubs: true);
        var direct = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [TargetSchema], token).Shared;
        Assert.Equal(previous.MappingJson, direct.MappingJson);
        Assert.Equal(previous.ShapeJson, direct.ShapeJson);
        Assert.Throws<ArgumentException>(() => new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        var priorOutput = await RunShared(previous, input, token);
        var directOutput = await RunShared(direct, input, token);
        Assert.True(XNode.DeepEquals(priorOutput, directOutput));
    }

    [Fact]
    public async Task ProductionRendererOmitsMissingOptionalFieldAndRetainsOtherFields()
    {
        var token = TestContext.Current.CancellationToken;
        var map = Map().ToString();
        Assert.True(IsDirect(map, SourceSchema, TargetSchema));
        var conversion = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [TargetSchema], token).Shared;
        var step = new ModuleStepDefinition { Module = StructuredXmlMapRenderModule.ModuleId, Settings = new()
        {
            ["mappingJson"] = conversion.MappingJson, ["shapeJson"] = conversion.ShapeJson,
            ["sourceRoot"] = conversion.SourceRoot!, ["validateSource"] = "false", ["validateTarget"] = "false"
        } };
        var payload = new IntegrationPayload("order.xml", BinaryData.FromString("<Order xmlns='urn:source'><Required>A&amp;B</Required></Order>"),
            "application/xml", new Dictionary<string, string> { ["correlation"] = "x" });
        var output = await new StructuredXmlMapRenderModule(ParsedDataMappingTests.TransformInvoker()).RenderAsync(
            ParsedDataMappingTests.Context, new IntegrationBatch([payload]), step, token);
        var item = Assert.Single(output.Payloads);
        var root = XDocument.Parse(item.GetText()).Root!;
        Assert.Null(root.Element(XName.Get("First", "urn:target")));
        Assert.Equal("A&B", root.Element(XName.Get("Second", "urn:target"))!.Value);
        Assert.Equal("x", item.Metadata["correlation"]);
    }

    [Theory]
    [InlineData("optional-group")]
    [InlineData("default-source")]
    [InlineData("fixed-target")]
    [InlineData("nil-source")]
    [InlineData("repeat-source")]
    [InlineData("nested-record")]
    public void OutsideOptionalSliceFallsBackWithoutChangingLegacyResultOrError(string variant)
    {
        var source = SourceSchema;
        var target = TargetSchema;
        switch (variant)
        {
            case "optional-group": source = source.Replace("<xs:sequence>", "<xs:sequence minOccurs=\"0\">", StringComparison.Ordinal); break;
            case "default-source": source = source.Replace("name=\"Optional\" type=\"xs:string\"", "name=\"Optional\" type=\"xs:string\" default=\"x\"", StringComparison.Ordinal); break;
            case "fixed-target": target = target.Replace("name=\"First\" type=\"xs:string\"", "name=\"First\" type=\"xs:string\" fixed=\"x\"", StringComparison.Ordinal); break;
            case "nil-source": source = source.Replace("name=\"Optional\" type=\"xs:string\"", "name=\"Optional\" type=\"xs:string\" nillable=\"true\"", StringComparison.Ordinal); break;
            case "repeat-source": source = source.Replace("name=\"Optional\" type=\"xs:string\"", "name=\"Optional\" type=\"xs:string\" maxOccurs=\"unbounded\"", StringComparison.Ordinal); break;
            case "nested-record": source = source.Replace("<xs:element name=\"Optional\" type=\"xs:string\" minOccurs=\"0\"/>", "<xs:element name=\"Optional\" minOccurs=\"0\"><xs:complexType><xs:sequence><xs:element name=\"Child\" type=\"xs:string\"/></xs:sequence></xs:complexType></xs:element>", StringComparison.Ordinal); break;
        }
        var token = TestContext.Current.CancellationToken;
        var map = Map().ToString();
        Assert.False(IsDirect(map, source, target));
        NativeMapConversion? native = null;
        SharedXmlMappingConversion? previous = null;
        BizTalkSharedMapConversion? actual = null;
        var oldError = Record.Exception(() =>
        {
            native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
            previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [target], token, allowStubs: true);
        });
        var newError = Record.Exception(() => actual = BizTalkSharedMapConverter.Convert(map, [source], [target], token));
        Assert.Equal(oldError?.GetType(), newError?.GetType());
        if (oldError is not null) Assert.Equal(oldError.Message, newError!.Message);
        else
        {
            Assert.Equal(previous, actual!.Shared with { Warnings = previous!.Warnings });
            Assert.Equal(previous!.Warnings, actual.Shared.Warnings);
            Assert.Equal(native!.Warnings, actual.Warnings);
        }
    }
}
