using System.Reflection;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Mulse.CompatibilityPack;
using Mulse.Modules;
using Mulse.Modules.BuiltIn.Render;
using Mulse.Modules.Mapping;
using Service.Mapping;

namespace Service.Tests;

public sealed class BizTalkDirectScalarConversionTests
{
    private const string SourceSchema = """
        <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:source" elementFormDefault="qualified">
          <xs:element name="Order"><xs:complexType><xs:sequence>
            <xs:element name="Id" type="xs:string"/><xs:element name="Value" type="xs:string"/>
          </xs:sequence></xs:complexType></xs:element>
        </xs:schema>
        """;
    private const string TargetSchema = """
        <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:target" elementFormDefault="qualified">
          <xs:element name="Result"><xs:complexType><xs:sequence>
            <xs:element name="First" type="xs:string"/><xs:element name="Second" type="xs:string"/>
          </xs:sequence></xs:complexType></xs:element>
        </xs:schema>
        """;
    private static XElement Link(string from, string to, string id) => new("Link", new XAttribute("LinkID", id),
        new XAttribute("LinkFrom", NativeMapImportTests.Path(from)), new XAttribute("LinkTo", NativeMapImportTests.Path(to)));
    private static XDocument Map() => new(new XElement("mapsource", new XElement("SrcTree", new XAttribute("RootNode_Name", "Order")),
        new XElement("TrgTree", new XAttribute("RootNode_Name", "Result")), new XElement("Pages", new XElement("Page", new XAttribute("Name", "page"),
            new XElement("Links", Link("Order/Value", "Result/Second", "2"), Link("Order/Id", "Result/First", "1"))))));

    private static bool IsDirect(string map, string[] sources, string[] targets)
    {
        var type = typeof(BizTalkSharedMapConverter).Assembly.GetType("Service.Mapping.BizTalkDirectScalarMapConverter", throwOnError: true)!;
        var method = type.GetMethod("TryConvert", BindingFlags.NonPublic | BindingFlags.Static)!;
        object?[] args = [map, sources, targets, TestContext.Current.CancellationToken, null];
        var accepted = (bool)method.Invoke(null, args)!;
        Assert.Equal(accepted, args[4] is BizTalkSharedMapConversion);
        return accepted;
    }

    private static async Task<XElement> RunShared(SharedXmlMappingConversion conversion, string xml, CancellationToken token)
    {
        var source = StructuredXml.Parse(xml, token);
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(conversion.MappingJson, source.ToJsonString(), "Json", token,
            ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        return XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(conversion.ShapeJson).Build(rows[0], token), token)).Root!;
    }

    [Theory]
    [InlineData("<Order xmlns='urn:source'><Id>1&amp;2</Id><Value>&lt;x&gt;</Value></Order>")]
    [InlineData("<Order xmlns='urn:source'><Id>1</Id></Order>")]
    [InlineData("<Order xmlns='urn:source'><Id/><Value/></Order>")]
    public async Task DirectSliceMatchesLegacyArtifactsWarningsAndRuntimeOutput(string input)
    {
        var token = TestContext.Current.CancellationToken;
        var map = Map().ToString();
        string[] sources = [SourceSchema];
        string[] targets = [TargetSchema];
        Assert.True(IsDirect(map, sources, targets));
        var legacy = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(legacy.MappingJson, sources, targets, token, allowStubs: true);
        var direct = BizTalkSharedMapConverter.Convert(map, sources, targets, token);
        Assert.Equal(previous, direct.Shared with { Warnings = previous.Warnings });
        Assert.Equal(previous.Warnings, direct.Shared.Warnings);
        Assert.Equal(legacy.Warnings, direct.Warnings);
        Assert.Equal(legacy.PendingFunctions, direct.PendingFunctions);
        var expected = XDocument.Parse(new XmlMappingEngine(legacy.MappingJson).Transform(input, cancellationToken: token));
        var actual = await RunShared(direct.Shared, input, token);
        Assert.Equal(expected.Root!.Name, actual.Name);
        Assert.Equal(expected.Root.Elements().Select(element => (element.Name, element.Value)), actual.Elements().Select(element => (element.Name, element.Value)));
    }

    [Fact]
    public async Task HttpNamespaceFlatSliceMatchesPreviousArtifactsAndOutput()
    {
        var token = TestContext.Current.CancellationToken;
        string[] sources = [SourceSchema.Replace("urn:source", "https://example.test/a~b/source", StringComparison.Ordinal)];
        string[] targets = [TargetSchema.Replace("urn:target", "https://example.test/a~b/target", StringComparison.Ordinal)];
        var map = Map().ToString();
        Assert.True(IsDirect(map, sources, targets));
        var native = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, sources, targets, token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, sources, targets, token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(previous.Warnings, actual.Shared.Warnings);
        Assert.Equal(native.Warnings, actual.Warnings);
        var input = "<Order xmlns='https://example.test/a~b/source'><Id>1</Id><Value>2</Value></Order>";
        Assert.True(XNode.DeepEquals(await RunShared(previous, input, token), await RunShared(actual.Shared, input, token)));
    }

    [Fact]
    public async Task DirectSliceExecutesThroughRendererAndRejectsAnInvalidRootWithoutABatch()
    {
        var token = TestContext.Current.CancellationToken;
        var map = Map().ToString();
        Assert.True(IsDirect(map, [SourceSchema], [TargetSchema]));
        var converted = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [TargetSchema], token).Shared;
        var renderer = new StructuredXmlMapRenderModule(ParsedDataMappingTests.TransformInvoker());
        var step = new ModuleStepDefinition { Module = StructuredXmlMapRenderModule.ModuleId, Settings = new()
        {
            ["mappingJson"] = converted.MappingJson, ["shapeJson"] = converted.ShapeJson,
            ["sourceRoot"] = converted.SourceRoot!, ["sourceSchemasJson"] = converted.SourceSchemasJson,
            ["targetSchemasJson"] = converted.TargetSchemasJson, ["validateSource"] = converted.ValidateSource.ToString(),
            ["validateTarget"] = converted.ValidateTarget.ToString()
        } };
        IntegrationPayload Payload(string name, string xml) => new(name, BinaryData.FromString(xml), "application/xml", new Dictionary<string, string> { ["correlation"] = "test" });
        var valid = Payload("one.xml", "<Order xmlns='urn:source'><Id>1</Id><Value>2</Value></Order>");
        var output = await renderer.RenderAsync(ParsedDataMappingTests.Context, new IntegrationBatch([valid]), step, token);
        var item = Assert.Single(output.Payloads);
        Assert.Equal("test", item.Metadata["correlation"]);
        Assert.Equal(StructuredXmlMapRenderModule.ModuleId, item.Metadata["mappedBy"]);
        Assert.Equal("1", XDocument.Parse(item.GetText()).Root!.Element(XName.Get("First", "urn:target"))!.Value);
        var error = await Assert.ThrowsAsync<ArgumentException>(() => renderer.RenderAsync(ParsedDataMappingTests.Context,
            new IntegrationBatch([valid, Payload("bad.xml", "<Unexpected/>")]), step, token));
        Assert.Contains("Source root", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("<Order xmlns='urn:source'><Id>first</Id><Id>second</Id><Value>v</Value></Order>")]
    [InlineData("<Order xmlns='urn:source' xmlns:xsi='http://www.w3.org/2001/XMLSchema-instance'><Id xsi:nil='true'/><Value>v</Value></Order>")]
    [InlineData("<Order xmlns='urn:source'><Id><Nested>x</Nested></Id><Value>v</Value></Order>")]
    public async Task InvalidScalarInputPreservesPreviousSharedRuntimeBehavior(string input)
    {
        var token = TestContext.Current.CancellationToken;
        var map = Map().ToString();
        string[] sources = [SourceSchema];
        string[] targets = [TargetSchema];
        Assert.True(IsDirect(map, sources, targets));
        var native = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
        var oldShared = XmlMappingSharedConverter.Convert(native.MappingJson, sources, targets, token, allowStubs: true);
        var direct = BizTalkSharedMapConverter.Convert(map, sources, targets, token).Shared;
        Assert.Throws<ArgumentException>(() => new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        XElement? oldOutput = null;
        XElement? directOutput = null;
        var oldError = await Record.ExceptionAsync(async () => oldOutput = await RunShared(oldShared, input, token));
        var directError = await Record.ExceptionAsync(async () => directOutput = await RunShared(direct, input, token));
        // Existing shared conversion does not enforce the legacy engine's scalar input guards.
        Assert.Null(oldError);
        Assert.Null(directError);
        Assert.True(XNode.DeepEquals(oldOutput, directOutput));
    }

    [Fact]
    public async Task UnqualifiedSchemasAndReusedSourceRemainEquivalent()
    {
        var source = SourceSchema.Replace(" targetNamespace=\"urn:source\" elementFormDefault=\"qualified\"", "", StringComparison.Ordinal);
        var target = TargetSchema.Replace(" targetNamespace=\"urn:target\" elementFormDefault=\"qualified\"", "", StringComparison.Ordinal);
        var document = Map();
        document.Descendants("Link").First().SetAttributeValue("LinkFrom", NativeMapImportTests.Path("Order/Id"));
        var map = document.ToString();
        string[] sources = [source];
        string[] targets = [target];
        var token = TestContext.Current.CancellationToken;
        Assert.True(IsDirect(map, sources, targets));
        var native = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
        var shared = BizTalkSharedMapConverter.Convert(map, sources, targets, token).Shared;
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform("<Order><Id>x</Id><Value>y</Value></Order>", cancellationToken: token));
        var actual = await RunShared(shared, "<Order><Id>x</Id><Value>y</Value></Order>", token);
        Assert.True(XNode.DeepEquals(expected.Root, actual));
    }

    [Theory]
    [InlineData("1")]
    [InlineData("2")]
    public async Task InertMetadataAndSchemaReferencesMatchThePreviousConversion(string version)
    {
        var document = Map();
        document.Root!.SetAttributeValue("Version", version);
        document.Root.SetAttributeValue("Name", "Map name");
        document.Root.SetAttributeValue("BizTalkServerMapperTool_Version", "3.0");
        document.Root.SetAttributeValue("XRange", "100");
        document.Root.SetAttributeValue("YRange", "200");
        document.Root.Element("SrcTree")!.Add(new XElement("Reference", new XAttribute("Location", "unused-source.xsd")));
        document.Root.Element("TrgTree")!.Add(new XElement("Reference", new XAttribute("Location", "unused-target.xsd")));
        document.Descendants("Link").First().SetAttributeValue("Label", "visual label");
        var map = document.ToString();
        var token = TestContext.Current.CancellationToken;
        Assert.True(IsDirect(map, [SourceSchema], [TargetSchema]));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(previous.Warnings, actual.Shared.Warnings);
        Assert.Equal(native.Warnings, actual.Warnings);
        const string input = "<Order xmlns='urn:source'><Id>1</Id><Value>2</Value></Order>";
        Assert.True(XNode.DeepEquals(await RunShared(previous, input, token), await RunShared(actual.Shared, input, token)));
    }

    [Theory]
    [InlineData("repeating")]
    [InlineData("duplicate-id")]
    [InlineData("missing-id")]
    [InlineData("unused-target")]
    [InlineData("functoid")]
    [InlineData("constant")]
    [InlineData("wide-schema")]
    [InlineData("namespace-outside-slice")]
    [InlineData("reserved-xslt-namespace")]
    [InlineData("reserved-xml-namespace")]
    [InlineData("reserved-xmlns-namespace")]
    public void UnsupportedButPotentiallyValidInputsUseTheOriginalValidatedPipeline(string variant)
    {
        var document = Map();
        var source = SourceSchema;
        var target = TargetSchema;
        switch (variant)
        {
            case "repeating": source = source.Replace("name=\"Value\" type=\"xs:string\"", "name=\"Value\" type=\"xs:string\" maxOccurs=\"unbounded\"", StringComparison.Ordinal); break;
            case "duplicate-id": document.Descendants("Link").First().SetAttributeValue("LinkID", "1"); break;
            case "missing-id": document.Descendants("Link").First().Attribute("LinkID")!.Remove(); break;
            case "unused-target": target = target.Replace("</xs:sequence></xs:complexType>", "<xs:element name=\"Extra\" type=\"xs:string\" minOccurs=\"0\"/></xs:sequence></xs:complexType>", StringComparison.Ordinal); break;
            case "functoid": document.Descendants("Page").Single().Add(new XElement("Functoids")); break;
            case "constant": document.Root!.Add(new XElement("TreeValues", new XElement("ConstantValues"))); break;
            case "wide-schema": source = source.Replace("</xs:sequence>", string.Concat(Enumerable.Range(0, 7).Select(i => $"<xs:element name='Extra{i}' type='xs:string'/>")) + "</xs:sequence>", StringComparison.Ordinal); break;
            case "namespace-outside-slice": source = source.Replace("urn:source", "ftp://example.test/source", StringComparison.Ordinal); break;
            case "reserved-xslt-namespace": source = source.Replace("urn:source", "http://www.w3.org/1999/XSL/Transform", StringComparison.Ordinal); break;
            case "reserved-xml-namespace": source = source.Replace("urn:source", "http://www.w3.org/XML/1998/namespace", StringComparison.Ordinal); break;
            case "reserved-xmlns-namespace": source = source.Replace("urn:source", "http://www.w3.org/2000/xmlns/", StringComparison.Ordinal); break;
        }
        var map = document.ToString();
        string[] sources = [source];
        string[] targets = [target];
        Assert.False(IsDirect(map, sources, targets));
        var token = TestContext.Current.CancellationToken;
        NativeMapConversion? native = null;
        SharedXmlMappingConversion? previous = null;
        BizTalkSharedMapConversion? current = null;
        var legacy = Record.Exception(() =>
        {
            native = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
            previous = XmlMappingSharedConverter.Convert(native.MappingJson, sources, targets, token, allowStubs: true);
        });
        var actual = Record.Exception(() => current = BizTalkSharedMapConverter.Convert(map, sources, targets, token));
        Assert.Equal(legacy?.GetType(), actual?.GetType());
        if (legacy is not null) Assert.Equal(legacy.Message, actual!.Message);
        else
        {
            Assert.Equal(previous, current!.Shared with { Warnings = previous!.Warnings });
            Assert.Equal(previous!.Warnings, current.Shared.Warnings);
            Assert.Equal(native!.Warnings, current.Warnings);
            Assert.Equal(native.PendingFunctions, current.PendingFunctions);
        }
    }

    [Theory]
    [InlineData("duplicate-target")]
    [InlineData("unknown-setting")]
    [InlineData("unknown-element")]
    [InlineData("ambiguous-root")]
    [InlineData("unsupported-xpath")]
    [InlineData("unsupported-version")]
    [InlineData("reference-setting")]
    public void InvalidInputsNeverEnterDirectSliceOrProduceAProposal(string variant)
    {
        var document = Map();
        string[] sources = [SourceSchema];
        var links = document.Descendants("Link").ToArray();
        switch (variant)
        {
            case "duplicate-target": links[0].SetAttributeValue("LinkTo", (string?)links[1].Attribute("LinkTo")); break;
            case "unknown-setting": document.Root!.SetAttributeValue("CopyPIs", "Yes"); break;
            case "unknown-element": document.Root!.Add(new XElement("FutureConstruct")); break;
            case "ambiguous-root": sources = [SourceSchema, SourceSchema.Replace("urn:source", "urn:other", StringComparison.Ordinal)]; break;
            case "unsupported-xpath": links[0].SetAttributeValue("LinkFrom", "/*"); break;
            case "unsupported-version": document.Root!.SetAttributeValue("Version", "3"); break;
            case "reference-setting": document.Root!.Element("SrcTree")!.Add(new XElement("Reference", new XAttribute("unknown", "x"))); break;
        }
        var map = document.ToString();
        Assert.False(IsDirect(map, sources, [TargetSchema]));
        Assert.Throws<ArgumentException>(() => BizTalkSharedMapConverter.Convert(map, sources, [TargetSchema], TestContext.Current.CancellationToken));
    }

    [Fact]
    public void DtdAndCancellationNeverProduceADirectProposal()
    {
        var map = "<!DOCTYPE mapsource [<!ENTITY x 'unsafe'>]>" + Map();
        Assert.False(IsDirect(map, [SourceSchema], [TargetSchema]));
        Assert.Throws<ArgumentException>(() => BizTalkSharedMapConverter.Convert(map, [SourceSchema], [TargetSchema], TestContext.Current.CancellationToken));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => BizTalkSharedMapConverter.Convert(Map().ToString(), [SourceSchema], [TargetSchema], cts.Token));
    }
}
