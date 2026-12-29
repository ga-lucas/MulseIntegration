using System.Reflection;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Mulse.CompatibilityPack;
using Mulse.Modules.Mapping;
using Service.Mapping;

namespace Service.Tests;

public sealed class BizTalkDirectConstantConversionTests
{
    private const string SourceSchema = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="In"><xs:complexType><xs:sequence><xs:element name="Id" type="xs:string"/></xs:sequence></xs:complexType></xs:element></xs:schema>""";
    private const string TargetSchema = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="Out"><xs:complexType><xs:sequence><xs:element name="First" type="xs:string"/><xs:element name="Second" type="xs:string" minOccurs="0"/></xs:sequence><xs:attribute name="code" type="xs:string" use="required"/></xs:complexType></xs:element></xs:schema>""";

    private static XDocument Map(string value) => new(new XElement("mapsource",
        new XElement("SrcTree", new XAttribute("RootNode_Name", "In")),
        new XElement("TrgTree", new XAttribute("RootNode_Name", "Out")),
        new XElement("Pages", new XElement("Page", new XAttribute("Name", "page"), new XElement("Links",
            new XElement("Link", new XAttribute("LinkID", "1"), new XAttribute("LinkFrom", NativeMapImportTests.Path("In/Id")), new XAttribute("LinkTo", NativeMapImportTests.Path("Out/First")))))),
        new XElement("TreeValues", new XElement("ConstantValues",
            new XElement("Value", new XAttribute("Query", NativeMapImportTests.Path("Out/Second")), new XAttribute("value", value)),
            new XElement("Value", new XAttribute("Query", NativeMapImportTests.Path("Out/@code")), new XAttribute("value", value))))));

    private static bool IsDirect(string map, string target = TargetSchema)
    {
        var type = typeof(BizTalkSharedMapConverter).Assembly.GetType("Service.Mapping.BizTalkDirectScalarMapConverter", throwOnError: true)!;
        var method = type.GetMethod("TryConvert", BindingFlags.NonPublic | BindingFlags.Static)!;
        object?[] args = [map, new[] { SourceSchema }, new[] { target }, TestContext.Current.CancellationToken, null];
        var accepted = (bool)method.Invoke(null, args)!;
        Assert.Equal(accepted, args[4] is BizTalkSharedMapConversion);
        return accepted;
    }

    [Theory]
    [InlineData("")]
    [InlineData("literal <&> 'quoted' \"double\"")]
    [InlineData("  trailing and leading  ")]
    [InlineData("international: café ☃")]
    public async Task ConstantsMatchExistingSharedArtifactsAndLegacyOutput(string value)
    {
        var token = TestContext.Current.CancellationToken;
        var map = Map(value).ToString();
        Assert.True(IsDirect(map));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(previous.Warnings, actual.Shared.Warnings);
        Assert.Equal(native.Warnings, actual.Warnings);
        Assert.Equal(native.PendingFunctions, actual.PendingFunctions);
        const string input = "<In><Id>input</Id></In>";
        var source = StructuredXml.Parse(input, token);
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(actual.Shared.MappingJson, source.ToJsonString(), "Json", token,
            ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var output = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(actual.Shared.ShapeJson).Build(rows[0], token), token));
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        Assert.Equal(expected.Root!.Name, output.Root!.Name);
        Assert.Equal(expected.Root.Attributes().Select(attribute => (attribute.Name, attribute.Value)), output.Root.Attributes().Select(attribute => (attribute.Name, attribute.Value)));
        Assert.Equal(expected.Root.Elements().Select(element => (element.Name, element.Value)), output.Root.Elements().Select(element => (element.Name, element.Value)));
        Assert.Equal(value, output.Root.Element("Second")!.Value);
        Assert.Equal(value, output.Root.Attribute("code")!.Value);
    }

    [Fact]
    public void ConstantOnlyMapMatchesTheExistingSharedArtifacts()
    {
        var document = Map("value");
        document.Descendants("Link").Single().Remove();
        document.Descendants("ConstantValues").Single().Add(new XElement("Value",
            new XAttribute("Query", NativeMapImportTests.Path("Out/First")), new XAttribute("value", "first")));
        var map = document.ToString();
        var token = TestContext.Current.CancellationToken;
        Assert.True(IsDirect(map));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(previous.Warnings, actual.Shared.Warnings);
        Assert.Equal(native.Warnings, actual.Warnings);
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("missing-value")]
    [InlineData("unknown-attribute")]
    [InlineData("unknown-query")]
    [InlineData("unexpected-text")]
    [InlineData("extra-collection")]
    [InlineData("target-default")]
    public void UnsupportedOrAmbiguousConstantsFallBackWithoutPartialConversion(string variant)
    {
        var document = Map("value");
        var values = document.Descendants("Value").ToArray();
        var target = TargetSchema;
        switch (variant)
        {
            case "duplicate": values[0].SetAttributeValue("Query", NativeMapImportTests.Path("Out/First")); break;
            case "missing-value": values[0].Attribute("value")!.Remove(); break;
            case "unknown-attribute": values[0].SetAttributeValue("future", "x"); break;
            case "unknown-query": values[0].SetAttributeValue("Query", NativeMapImportTests.Path("Out/Missing")); break;
            case "unexpected-text": values[0].Value = "unexpected"; break;
            case "extra-collection": document.Descendants("TreeValues").Single().Add(new XElement("TestValues")); break;
            case "target-default": target = target.Replace("name=\"Second\" type=\"xs:string\"", "name=\"Second\" type=\"xs:string\" default=\"x\"", StringComparison.Ordinal); break;
        }
        var map = document.ToString();
        var token = TestContext.Current.CancellationToken;
        Assert.False(IsDirect(map, target));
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
            Assert.Equal(previous!.Warnings, actual.Shared.Warnings);
            Assert.Equal(native!.Warnings, actual.Warnings);
        }
    }
}
