using System.Reflection;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Mulse.CompatibilityPack;
using Mulse.Modules.BuiltIn.Render;
using Mulse.Modules.Mapping;
using Service.Mapping;

namespace Service.Tests;

public sealed class BizTalkDirectAttributeConversionTests
{
    private const string SourceSchema = """
        <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:source" elementFormDefault="qualified" attributeFormDefault="qualified">
          <xs:element name="Order"><xs:complexType><xs:sequence>
            <xs:element name="Value" type="xs:string"/>
          </xs:sequence><xs:attribute name="code" type="xs:string" use="required"/>
            <xs:attribute name="note" type="xs:string"/>
          </xs:complexType></xs:element>
        </xs:schema>
        """;
    private const string TargetSchema = """
        <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:target" elementFormDefault="qualified" attributeFormDefault="qualified">
          <xs:element name="Result"><xs:complexType><xs:sequence>
            <xs:element name="Output" type="xs:string"/>
          </xs:sequence><xs:attribute name="codeOut" type="xs:string" use="required"/>
            <xs:attribute name="noteOut" type="xs:string"/>
          </xs:complexType></xs:element>
        </xs:schema>
        """;

    private static XElement Link(string from, string to, int id) => new("Link", new XAttribute("LinkID", id),
        new XAttribute("LinkFrom", NativeMapImportTests.Path("Order/" + from)),
        new XAttribute("LinkTo", NativeMapImportTests.Path("Result/" + to)));
    private static XDocument Map() => new(new XElement("mapsource", new XElement("SrcTree", new XAttribute("RootNode_Name", "Order")),
        new XElement("TrgTree", new XAttribute("RootNode_Name", "Result")), new XElement("Pages", new XElement("Page", new XAttribute("Name", "page"),
            new XElement("Links", Link("Value", "Output", 3), Link("@note", "@noteOut", 2), Link("@code", "@codeOut", 1))))));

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

    private static void EqualXml(XElement expected, XElement actual)
    {
        Assert.Equal(expected.Name, actual.Name);
        Assert.Equal(expected.Attributes().Where(attribute => !attribute.IsNamespaceDeclaration).OrderBy(attribute => attribute.Name.ToString()).Select(attribute => (attribute.Name, attribute.Value)),
            actual.Attributes().Where(attribute => !attribute.IsNamespaceDeclaration).OrderBy(attribute => attribute.Name.ToString()).Select(attribute => (attribute.Name, attribute.Value)));
        Assert.Equal(expected.Elements().Select(element => (element.Name, element.Value)), actual.Elements().Select(element => (element.Name, element.Value)));
    }

    [Theory]
    [InlineData("<Order xmlns='urn:source' xmlns:s='urn:source' s:code='A&amp;B' s:note='&lt;&amp;'><Value>v</Value></Order>", "A&B", "<&")]
    [InlineData("<Order xmlns='urn:source' xmlns:s='urn:source' s:code='A'><Value>v</Value></Order>", "A", null)]
    [InlineData("<Order xmlns='urn:source' xmlns:s='urn:source' s:code='A' s:note=''><Value>v</Value></Order>", "A", "")]
    [InlineData("<Order xmlns='urn:source' code='unqualified' note='wrong'><Value>v</Value></Order>", "", null)]
    [InlineData("<Order xmlns='urn:source'><Value>v</Value></Order>", "", null)]
    public async Task RequiredAndOptionalNamespacedAttributesMatchPreviousPipelineAndLegacy(string input, string code, string? note)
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
        var output = await RunShared(actual.Shared, input, token);
        EqualXml(await RunShared(previous, input, token), output);
        EqualXml(XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token)).Root!, output);
        Assert.Equal(code, output.Attribute(XName.Get("codeOut", "urn:target"))?.Value);
        Assert.Equal(note, output.Attribute(XName.Get("noteOut", "urn:target"))?.Value);
    }

    [Fact]
    public async Task RequiredFixedAttributeMatchesPreviousPipelineAndLegacy()
    {
        var token = TestContext.Current.CancellationToken;
        var target = TargetSchema.Replace("name=\"codeOut\" type=\"xs:string\" use=\"required\"", "name=\"codeOut\" type=\"xs:string\" use=\"required\" fixed=\"A &amp; B\"", StringComparison.Ordinal);
        var document = Map();
        document.Descendants("Link").Single(link => (string?)link.Attribute("LinkID") == "1").Remove();
        var map = document.ToString();
        Assert.True(IsDirect(map, SourceSchema, target));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [target], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [target], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [target], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        const string input = "<Order xmlns='urn:source'><Value>v</Value></Order>";
        var output = await RunShared(actual.Shared, input, token);
        EqualXml(XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token)).Root!, output);
        Assert.Equal("A & B", output.Attribute(XName.Get("codeOut", "urn:target"))?.Value);
    }

    [Fact]
    public async Task HttpNamespaceAttributesMatchTheValidatedPipeline()
    {
        var token = TestContext.Current.CancellationToken;
        var source = SourceSchema.Replace("urn:source", "https://example.test/a~b/source", StringComparison.Ordinal);
        var target = TargetSchema.Replace("urn:target", "https://example.test/a~b/target", StringComparison.Ordinal);
        var map = Map().ToString();
        Assert.True(IsDirect(map, source, target));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [target], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [target], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(previous.Warnings, actual.Shared.Warnings);
        Assert.Equal(native.Warnings, actual.Warnings);
        const string input = "<Order xmlns='https://example.test/a~b/source' xmlns:s='https://example.test/a~b/source' s:code='A' s:note='B'><Value>v</Value></Order>";
        var output = await RunShared(actual.Shared, input, token);
        EqualXml(XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token)).Root!, output);
        Assert.Equal("A", output.Attribute(XName.Get("codeOut", "https://example.test/a~b/target"))!.Value);
    }

    [Fact]
    public async Task UnqualifiedAttributesAndElementAttributeCrossLinksMatchExistingConversion()
    {
        var source = SourceSchema.Replace(" attributeFormDefault=\"qualified\"", "", StringComparison.Ordinal);
        var target = TargetSchema.Replace(" attributeFormDefault=\"qualified\"", "", StringComparison.Ordinal);
        var document = Map();
        var links = document.Descendants("Link").ToArray();
        links[0].SetAttributeValue("LinkFrom", NativeMapImportTests.Path("Order/@code"));
        links[2].SetAttributeValue("LinkFrom", NativeMapImportTests.Path("Order/Value"));
        var map = document.ToString();
        var token = TestContext.Current.CancellationToken;
        Assert.True(IsDirect(map, source, target));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [target], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [target], token).Shared;
        Assert.Equal(previous.MappingJson, actual.MappingJson);
        Assert.Equal(previous.ShapeJson, actual.ShapeJson);
        const string input = "<Order xmlns='urn:source' code='c' note='n'><Value>v</Value></Order>";
        var output = await RunShared(actual, input, token);
        EqualXml(XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token)).Root!, output);
        Assert.Equal("v", output.Attribute("codeOut")!.Value);
        Assert.Equal("c", output.Element(XName.Get("Output", "urn:target"))!.Value);
    }

    [Fact]
    public async Task OptionalAttributeCanFeedAnOptionalElementWithoutCreatingItWhenMissing()
    {
        var target = TargetSchema.Replace("name=\"Output\" type=\"xs:string\"", "name=\"Output\" type=\"xs:string\" minOccurs=\"0\"", StringComparison.Ordinal);
        var document = Map();
        document.Descendants("Link").First().SetAttributeValue("LinkFrom", NativeMapImportTests.Path("Order/@note"));
        var map = document.ToString();
        var token = TestContext.Current.CancellationToken;
        Assert.True(IsDirect(map, SourceSchema, target));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [target], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [target], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [target], token).Shared;
        Assert.Equal(previous.MappingJson, actual.MappingJson);
        Assert.Equal(previous.ShapeJson, actual.ShapeJson);
        const string input = "<Order xmlns='urn:source' xmlns:s='urn:source' s:code='c'><Value>v</Value></Order>";
        var output = await RunShared(actual, input, token);
        EqualXml(XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token)).Root!, output);
        Assert.Null(output.Element(XName.Get("Output", "urn:target")));
        Assert.Null(output.Attribute(XName.Get("noteOut", "urn:target")));
    }

    [Fact]
    public async Task ActualRendererOmitsMissingOptionalAttributeAndPreservesMetadata()
    {
        var token = TestContext.Current.CancellationToken;
        var map = Map().ToString();
        Assert.True(IsDirect(map, SourceSchema, TargetSchema));
        var converted = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [TargetSchema], token).Shared;
        var step = new ModuleStepDefinition { Module = StructuredXmlMapRenderModule.ModuleId, Settings = new()
        {
            ["mappingJson"] = converted.MappingJson, ["shapeJson"] = converted.ShapeJson,
            ["sourceRoot"] = converted.SourceRoot!, ["validateSource"] = "false", ["validateTarget"] = "false"
        } };
        var payload = new IntegrationPayload("order.xml", BinaryData.FromString("<Order xmlns='urn:source' xmlns:s='urn:source' s:code='C'><Value>42</Value></Order>"),
            "application/xml", new Dictionary<string, string> { ["correlation"] = "x" });
        var batch = await new StructuredXmlMapRenderModule(ParsedDataMappingTests.TransformInvoker()).RenderAsync(
            ParsedDataMappingTests.Context, new IntegrationBatch([payload]), step, token);
        var item = Assert.Single(batch.Payloads);
        var output = XDocument.Parse(item.GetText()).Root!;
        Assert.Equal("C", output.Attribute(XName.Get("codeOut", "urn:target"))!.Value);
        Assert.Null(output.Attribute(XName.Get("noteOut", "urn:target")));
        Assert.Equal("x", item.Metadata["correlation"]);
    }

    [Fact]
    public async Task OptionalAttributeToRequiredTargetPreservesWarningAndOmission()
    {
        var token = TestContext.Current.CancellationToken;
        var target = TargetSchema.Replace("name=\"noteOut\" type=\"xs:string\"/>", "name=\"noteOut\" type=\"xs:string\" use=\"required\"/>", StringComparison.Ordinal);
        var map = Map().ToString();
        Assert.True(IsDirect(map, SourceSchema, target));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [target], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [target], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [target], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        Assert.Contains(actual.Warnings, warning => warning.Contains("optional source", StringComparison.Ordinal));
        const string input = "<Order xmlns='urn:source' xmlns:s='urn:source' s:code='A'><Value>v</Value></Order>";
        var output = await RunShared(actual.Shared, input, token);
        EqualXml(XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token)).Root!, output);
        Assert.Null(output.Attribute(XName.Get("noteOut", "urn:target")));
    }

    [Theory]
    [InlineData("default-source")]
    [InlineData("fixed-target")]
    [InlineData("unmapped-attribute")]
    [InlineData("wildcard-attribute")]
    [InlineData("duplicate-target")]
    [InlineData("bad-attribute-xpath")]
    [InlineData("pointer-collision")]
    [InlineData("ambiguous-local-name")]
    [InlineData("xml-reserved-attribute")]
    [InlineData("reserved-namespace")]
    public void AttributeEdgeCasesPreserveValidatedConversion(string variant)
    {
        var document = Map();
        var source = SourceSchema;
        var target = TargetSchema;
        switch (variant)
        {
            case "default-source": source = source.Replace("name=\"note\" type=\"xs:string\"/>", "name=\"note\" type=\"xs:string\" default=\"x\"/>", StringComparison.Ordinal); break;
            case "fixed-target": target = target.Replace("name=\"noteOut\" type=\"xs:string\"/>", "name=\"noteOut\" type=\"xs:string\" fixed=\"x\"/>", StringComparison.Ordinal); break;
            case "unmapped-attribute": target = target.Replace("</xs:complexType></xs:element>", "<xs:attribute name=\"extra\" type=\"xs:string\"/></xs:complexType></xs:element>", StringComparison.Ordinal); break;
            case "wildcard-attribute": source = source.Replace("</xs:complexType></xs:element>", "<xs:anyAttribute processContents=\"skip\"/></xs:complexType></xs:element>", StringComparison.Ordinal); break;
            case "duplicate-target": document.Descendants("Link").First().SetAttributeValue("LinkTo", NativeMapImportTests.Path("Result/@codeOut")); break;
            case "bad-attribute-xpath": document.Descendants("Link").Last().SetAttributeValue("LinkFrom", "/*[local-name()='<Schema>']/*[local-name()='Order']/*[local-name()='@code']"); break;
            case "pointer-collision": target = target.Replace("name=\"Output\"", "name=\"codeOut\"", StringComparison.Ordinal); document.Descendants("Link").First().SetAttributeValue("LinkTo", NativeMapImportTests.Path("Result/codeOut")); break;
            case "ambiguous-local-name": source = source.Replace("<xs:attribute name=\"note\"", "<xs:attribute name=\"code\" form=\"unqualified\" type=\"xs:string\"/><xs:attribute name=\"note\"", StringComparison.Ordinal); break;
            case "xml-reserved-attribute": source = source.Replace("<xs:attribute name=\"note\"", "<xs:attribute name=\"lang\" form=\"qualified\" type=\"xs:string\"/><xs:attribute name=\"note\"", StringComparison.Ordinal).Replace("urn:source", "http://www.w3.org/XML/1998/namespace", StringComparison.Ordinal); break;
            case "reserved-namespace": source = source.Replace("urn:source", "urn:mulse:xml-mapping-functions", StringComparison.Ordinal); break;
        }
        var map = document.ToString();
        var token = TestContext.Current.CancellationToken;
        Assert.Equal(variant == "unmapped-attribute", IsDirect(map, source, target));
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
