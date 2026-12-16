using System.Text.Json;
using System.Xml.Linq;
using Mulse.CompatibilityPack;
using Mulse.Modules.Mapping;
using Service.Mapping;

namespace Service.Tests;

public sealed class MappingSchemaAuthorityTests
{
    private const string SourceSchema = """
        <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:source" elementFormDefault="qualified">
          <xs:element name="Order"><xs:complexType><xs:sequence>
            <xs:element name="Id" type="xs:int" minOccurs="1" maxOccurs="2" />
          </xs:sequence></xs:complexType></xs:element>
        </xs:schema>
        """;

    private const string TargetSchema = """
        <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:target" elementFormDefault="qualified">
          <xs:element name="Result"><xs:complexType><xs:sequence>
            <xs:element name="Number" type="xs:int" />
          </xs:sequence></xs:complexType></xs:element>
        </xs:schema>
        """;

    [Fact]
    public async Task ParsedDataSampleDiscovery_IsAnAuthoringHintNotATypeOrCardinalityContract()
    {
        const string sample = """{"items":[{"amount":7}]}""";
        var inspection = ParsedDataMapping.Inspect(sample, "Json", "/items", TestContext.Current.CancellationToken);
        Assert.Equal(new[] { "", "/amount" }, inspection.Fields);

        var map = new ParsedDataMap
        {
            RecordPath = "/items",
            InputFields = inspection.Fields.ToList(),
            Fields = [new() { SourcePath = "/amount", TargetPath = "/amount" }]
        };
        var mapJson = JsonSerializer.Serialize(map, ParsedDataMapping.JsonOptions);
        var output = await ParsedDataMapping.MapAsync(mapJson,
            """{"items":[{"amount":"seven","newField":true},{"amount":9,"anotherField":false}]}""",
            "Json", TestContext.Current.CancellationToken);

        Assert.Equal("[{\"amount\":\"seven\"},{\"amount\":9}]", output);
    }

    [Fact]
    public void XmlSchemaInspection_ExposesNamespaceAndOccurrenceHintsForAuthoring()
    {
        var tree = XmlSchemaInspector.Analyze([SourceSchema], TestContext.Current.CancellationToken);
        var id = Assert.Single(Assert.Single(tree.Roots).Fields.Where(field => field.LocalPath == "/Order/Id"));

        Assert.Contains("urn:source", tree.Namespaces.Values);
        Assert.True(id.Scalar);
        Assert.True(id.Required);
        Assert.True(id.Repeating);
    }

    [Fact]
    public void AttachedXmlSchemas_EnforceNamespaceTypeAndCardinalityAtRuntime()
    {
        var engine = new XmlMappingEngine(XmlMappingTests.Json(ValidatedMap()));
        var validOutput = XDocument.Parse(engine.Transform(
            "<Order xmlns='urn:source'><Id>12</Id></Order>", TestContext.Current.CancellationToken));
        Assert.Equal("12", validOutput.Root!.Element(XName.Get("Number", "urn:target"))!.Value);

        Assert.Contains("Source XSD validation failed", Assert.Throws<ArgumentException>(() => engine.Transform(
            "<Order xmlns='urn:wrong'><Id>12</Id></Order>", TestContext.Current.CancellationToken)).Message);
        Assert.Contains("Source XSD validation failed", Assert.Throws<ArgumentException>(() => engine.Transform(
            "<Order xmlns='urn:source'><Id>not-an-int</Id></Order>", TestContext.Current.CancellationToken)).Message);
        Assert.Contains("Source XSD validation failed", Assert.Throws<ArgumentException>(() => engine.Transform(
            "<Order xmlns='urn:source' />", TestContext.Current.CancellationToken)).Message);
        Assert.Contains("Source XSD validation failed", Assert.Throws<ArgumentException>(() => engine.Transform(
            "<Order xmlns='urn:source'><Id>1</Id><Id>2</Id><Id>3</Id></Order>", TestContext.Current.CancellationToken)).Message);

        var invalidTargetMap = ValidatedMap() with
        {
            Fields = [new() { TargetPath = "t:Number", Constant = "not-an-int" }]
        };
        Assert.Contains("Target XSD validation failed", Assert.Throws<ArgumentException>(() =>
            new XmlMappingEngine(XmlMappingTests.Json(invalidTargetMap)).Transform(
                "<Order xmlns='urn:source'><Id>12</Id></Order>", TestContext.Current.CancellationToken)).Message);
    }

    [Fact]
    public void BizTalkImportedSchemas_AreEmbeddedButValidationRemainsOptIn()
    {
        var integerSourceSchema = NativeMapImportTests.SourceXsd.Replace(
            "name=\"Id\" type=\"xs:string\"", "name=\"Id\" type=\"xs:int\"", StringComparison.Ordinal);
        var conversion = BizTalkNativeMapConverter.Convert(NativeMapImportTests.Map(), [integerSourceSchema],
            [NativeMapImportTests.TargetXsd], TestContext.Current.CancellationToken);
        var imported = JsonSerializer.Deserialize<XmlMappingDefinition>(conversion.MappingJson,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        Assert.False(imported.ValidateSource);
        Assert.Single(imported.SourceSchemas);
        var input = "<Order xmlns='urn:source' code='x'><Id>not-an-int</Id></Order>";
        _ = new XmlMappingEngine(conversion.MappingJson).Transform(input, TestContext.Current.CancellationToken);
        Assert.Contains("Source XSD validation failed", Assert.Throws<ArgumentException>(() =>
            new XmlMappingEngine(XmlMappingTests.Json(imported with { ValidateSource = true }))
                .Transform(input, TestContext.Current.CancellationToken)).Message);
    }

    [Fact]
    public void UnattachedOrDisabledXmlSchemas_DoNotConstrainRuntimeInputOrOutput()
    {
        var unvalidated = new XmlMappingDefinition
        {
            TargetRoot = "t:Result",
            Namespaces = new() { ["t"] = "urn:target" },
            Fields = [new() { TargetPath = "t:Number", Constant = "not-an-int" }]
        };
        var plainOutput = XDocument.Parse(new XmlMappingEngine(XmlMappingTests.Json(unvalidated)).Transform(
            "<AnyDocument />", TestContext.Current.CancellationToken));
        Assert.Equal("not-an-int", plainOutput.Root!.Element(XName.Get("Number", "urn:target"))!.Value);

        var attachedButDisabled = unvalidated with
        {
            Version = 2,
            SourceSchemas = [SourceSchema],
            TargetSchemas = [TargetSchema],
            ValidateSource = false,
            ValidateTarget = false
        };
        var disabledOutput = XDocument.Parse(new XmlMappingEngine(XmlMappingTests.Json(attachedButDisabled)).Transform(
            "<WrongNamespace><Anything /></WrongNamespace>", TestContext.Current.CancellationToken));
        Assert.Equal("not-an-int", disabledOutput.Root!.Element(XName.Get("Number", "urn:target"))!.Value);

        var firstOccurrenceMap = attachedButDisabled with
        {
            Fields = [new() { SourcePath = "/s:Order/s:Id", TargetPath = "t:Number", FirstOccurrence = true }],
            Namespaces = new() { ["s"] = "urn:source", ["t"] = "urn:target" }
        };
        var cardinalityOutput = XDocument.Parse(new XmlMappingEngine(XmlMappingTests.Json(firstOccurrenceMap)).Transform(
            "<Order xmlns='urn:source'><Id>not-an-int</Id><Id>2</Id><Id>3</Id></Order>", TestContext.Current.CancellationToken));
        Assert.Equal("not-an-int", cardinalityOutput.Root!.Element(XName.Get("Number", "urn:target"))!.Value);
    }

    [Fact]
    public async Task XmlParser_ValidatesOnlyWithExplicitSchemaPaths()
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, SourceSchema, TestContext.Current.CancellationToken);
            var parser = new XmlXsdParseModule();
            var context = new FlowExecutionContext("test", "schema-authority", DateTimeOffset.UtcNow);
            var batch = new IntegrationBatch([new IntegrationPayload("sample.xml",
                BinaryData.FromString("<Order xmlns='urn:source'><Id>not-an-int</Id></Order>"),
                "application/xml", new Dictionary<string, string>())]);
            var withoutSchema = await parser.ParseAsync(context, batch, new ModuleStepDefinition(), TestContext.Current.CancellationToken);
            Assert.Equal("False", Assert.Single(withoutSchema.Payloads).Metadata["schemaValidated"]);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => parser.ParseAsync(context, batch,
                new ModuleStepDefinition { Settings = new() { ["schemaPaths"] = path } }, TestContext.Current.CancellationToken));
            Assert.Contains("failed schema validation", error.Message, StringComparison.Ordinal);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task XsltRenderer_UsesStylesheetSemanticsWithoutSchemaValidation()
    {
        const string stylesheet = """
            <xsl:stylesheet version="1.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform">
              <xsl:output method="xml" omit-xml-declaration="yes" />
              <xsl:template match="/"><Result><xsl:value-of select="/*/*[local-name()='Value']" /></Result></xsl:template>
            </xsl:stylesheet>
            """;
        var module = new XsltRenderModule();
        var batch = new IntegrationBatch([new IntegrationPayload("input.xml",
            BinaryData.FromString("<Arbitrary xmlns='urn:unmodeled'><Value>text</Value><Extra>ignored</Extra></Arbitrary>"),
            "application/xml", new Dictionary<string, string>())]);
        var output = await module.RenderAsync(new("test", "execution", DateTimeOffset.UtcNow), batch,
            new() { Module = module.Descriptor.Id, Settings = new() { ["xsltText"] = stylesheet } },
            TestContext.Current.CancellationToken);

        Assert.Contains("<Result>text</Result>", Assert.Single(output.Payloads).GetText());
    }

    private static XmlMappingDefinition ValidatedMap() => new()
    {
        Version = 2,
        TargetRoot = "t:Result",
        Namespaces = new() { ["s"] = "urn:source", ["t"] = "urn:target" },
        SourceSchemas = [SourceSchema],
        TargetSchemas = [TargetSchema],
        Fields = [new() { SourcePath = "/s:Order/s:Id", TargetPath = "t:Number" }]
    };
}
