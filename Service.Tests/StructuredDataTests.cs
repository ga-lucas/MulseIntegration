using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mulse.Modules.BuiltIn.Render;
using Mulse.Modules.Mapping;

namespace Service.Tests;

public sealed class StructuredDataTests
{
    private const string SourceSchema = """
        <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
          <xs:element name="Input"><xs:complexType><xs:sequence><xs:element name="Item" minOccurs="0" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Value" type="xs:string"/></xs:sequence></xs:complexType></xs:element></xs:sequence><xs:attribute name="id" type="xs:string" use="required"/></xs:complexType></xs:element>
        </xs:schema>
        """;
    private const string TargetSchema = """
        <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
          <xs:element name="Output"><xs:complexType><xs:sequence><xs:element name="Item" type="xs:string" minOccurs="0" maxOccurs="unbounded"/></xs:sequence><xs:attribute name="id" type="xs:string" use="required"/></xs:complexType></xs:element>
        </xs:schema>
        """;

    [Fact]
    public async Task JsonCanBeParsedMappedAndRenderedThroughTheSameDataModel()
    {
        var token = TestContext.Current.CancellationToken;
        var source = StructuredData.Parse("""{"id":42,"flag":false,"none":null,"items":["a","b"]}""", StructuredDataFormat.Json, token);
        var map = ParsedDataMappingTests.MapJson(
            new() { SourcePath = "/id", TargetPath = "/result/id" },
            new() { SourcePath = "/flag", TargetPath = "/flag" },
            new() { SourcePath = "/none", TargetPath = "/none" },
            new() { SourcePath = "/items", TargetPath = "/items" });
        var output = await ParsedDataMapping.MapDataAsync(map, source, token);
        Assert.Equal("""[{"result":{"id":42},"flag":false,"none":null,"items":["a","b"]}]""", StructuredData.Render(output, StructuredDataFormat.Json, token));
        Assert.True(output[0]!.AsObject().ContainsKey("none"));
        Assert.Null(StructuredData.Parse("null", StructuredDataFormat.Json, token));
        Assert.Equal("null", StructuredData.Render(null, StructuredDataFormat.Json, token));
    }

    [Fact]
    public async Task ParsedDataMapperUsesNaturalXmlPathsAndPreservesNestedRepeats()
    {
        var token = TestContext.Current.CancellationToken;
        var input = StructuredXml.Parse("<Input id='42'><Group><Item><Value>A</Value></Item><Item><Value>B</Value></Item></Group><Group><Item><Value>C</Value></Item></Group><Group/></Input>", token);
        var mapping = ParsedDataMappingTests.MapJson(
            new ParsedDataFieldMap { SourcePath = "xml:/Input/@id", TargetPath = "/id" },
            new ParsedDataFieldMap
            {
                Kind = "Array", SourcePath = "xml:/Input/Group", TargetPath = "/groups", Fields =
                [new ParsedDataFieldMap
                {
                    Kind = "Array", SourcePath = "xml:/Item", TargetPath = "/items", Fields =
                    [new ParsedDataFieldMap { SourcePath = "xml:/Value/text()", TargetPath = "/value" }]
                }]
            });
        var output = await ParsedDataMapping.MapSingleDataAsync(mapping, input, token);
        Assert.Equal("""{"id":"42","groups":[{"items":[{"value":"A"},{"value":"B"}]},{"items":[{"value":"C"}]},{"items":[]}]}""", output.ToJsonString());
    }

    [Fact]
    public async Task SharedXmlMapperCanSelectTheFirstMatchingScalarInDocumentOrder()
    {
        var token = TestContext.Current.CancellationToken;
        var input = StructuredXml.Parse("<Input><Item>A</Item><Item>B</Item></Input>", token);
        var mapping = ParsedDataMappingTests.MapJson(new ParsedDataFieldMap
        {
            SourcePath = "xml:/Input/Item/text()", TargetPath = "/first", FirstOccurrence = true
        });
        var output = await ParsedDataMapping.MapSingleDataAsync(mapping, input, token);
        Assert.Equal("A", output["first"]!.GetValue<string>());
        var allMatches = await ParsedDataMapping.MapSingleDataAsync(ParsedDataMappingTests.MapJson(new ParsedDataFieldMap
        {
            SourcePath = "xml:/Input/Item/text()", TargetPath = "/all"
        }), input, token);
        Assert.Equal(new[] { "A", "B" }, allMatches["all"]!.AsArray().Select(value => value!.GetValue<string>()));

        var invalid = ParsedDataMappingTests.MapJson(new ParsedDataFieldMap
        {
            SourcePath = "/items", TargetPath = "/first", FirstOccurrence = true
        });
        Assert.Throws<ArgumentException>(() => ParsedDataMapping.ReadMap(invalid));
    }

    [Fact]
    public async Task FirstElementStringValueIsOptInAndPreservesMissingPolicies()
    {
        var token = TestContext.Current.CancellationToken;
        var textNodes = new ParsedDataFieldMap { SourcePath = "xml:/Input/Item/text()", TargetPath = "/value", FirstOccurrence = true };
        var elements = new ParsedDataFieldMap { SourcePath = "xml:/Input/Item", TargetPath = "/value", FirstOccurrence = true, FirstElementStringValue = true };
        var input = StructuredXml.Parse("<Input><Item>a<![CDATA[b]]>c</Item><Item>later</Item></Input>", token);
        Assert.Equal("a", (await ParsedDataMapping.MapSingleDataAsync(ParsedDataMappingTests.MapJson(textNodes), input, token))["value"]!.GetValue<string>());
        Assert.Equal("abc", (await ParsedDataMapping.MapSingleDataAsync(ParsedDataMappingTests.MapJson(elements), input, token))["value"]!.GetValue<string>());
        Assert.Equal("", (await ParsedDataMapping.MapSingleDataAsync(ParsedDataMappingTests.MapJson(elements), StructuredXml.Parse("<Input><Item/><Item>later</Item></Input>", token), token))["value"]!.GetValue<string>());
        await Assert.ThrowsAsync<ArgumentException>(() => ParsedDataMapping.MapSingleDataAsync(ParsedDataMappingTests.MapJson(elements), StructuredXml.Parse("<Input><Item><child/></Item></Input>", token), token));
        await Assert.ThrowsAsync<ArgumentException>(() => ParsedDataMapping.MapSingleDataAsync(ParsedDataMappingTests.MapJson(elements), StructuredXml.Parse("<Input xmlns:xsi='http://www.w3.org/2001/XMLSchema-instance'><Item xsi:nil='true'/></Input>", token), token));
        Assert.Equal("ok", (await ParsedDataMapping.MapSingleDataAsync(ParsedDataMappingTests.MapJson(elements), StructuredXml.Parse("<Input xmlns:xsi='http://www.w3.org/2001/XMLSchema-instance'><Item xsi:nil='false'>ok</Item><Item><child/></Item></Input>", token), token))["value"]!.GetValue<string>());
        elements.Missing = "Default";
        elements.DefaultJson = "\"fallback\"";
        Assert.Equal("fallback", (await ParsedDataMapping.MapSingleDataAsync(ParsedDataMappingTests.MapJson(elements), StructuredXml.Parse("<Input/>", token), token))["value"]!.GetValue<string>());
        elements.Missing = "Omit";
        elements.DefaultJson = "null";
        Assert.Null((await ParsedDataMapping.MapSingleDataAsync(ParsedDataMappingTests.MapJson(elements), StructuredXml.Parse("<Input/>", token), token))["value"]);
        elements.SourcePath = "xml:/Input/Item/text()";
        Assert.Throws<ArgumentException>(() => ParsedDataMapping.ReadMap(ParsedDataMappingTests.MapJson(elements)));
        elements.SourcePath = "xml:/Input/@id";
        Assert.Throws<ArgumentException>(() => ParsedDataMapping.ReadMap(ParsedDataMappingTests.MapJson(elements)));
        elements.SourcePath = "xml:/Input/Item";
        elements.FirstOccurrence = false;
        Assert.Throws<ArgumentException>(() => ParsedDataMapping.ReadMap(ParsedDataMappingTests.MapJson(elements)));
    }

    [Fact]
    public async Task SharedXmlMapperUsesDefaultOnlyWhenTheSourcePathIsMissing()
    {
        var token = TestContext.Current.CancellationToken;
        var mapping = ParsedDataMappingTests.MapJson(new ParsedDataFieldMap
        {
            SourcePath = "xml:/Input/@id", TargetPath = "/id", Missing = "Default", DefaultJson = "\"fallback\""
        });
        var missing = await ParsedDataMapping.MapSingleDataAsync(mapping, StructuredXml.Parse("<Input/>", token), token);
        var present = await ParsedDataMapping.MapSingleDataAsync(mapping, StructuredXml.Parse("<Input id=\"\"/>", token), token);
        Assert.Equal("fallback", missing["id"]!.GetValue<string>());
        Assert.Equal(string.Empty, present["id"]!.GetValue<string>());

        var invalid = ParsedDataMappingTests.MapJson(new ParsedDataFieldMap
        {
            Kind = "Array", SourcePath = "/items", TargetPath = "/items", Missing = "Default", DefaultJson = "[]"
        });
        Assert.Throws<ArgumentException>(() => ParsedDataMapping.ReadMap(invalid));
    }

    [Fact]
    public async Task StructuredXmlRendererMapsAndShapesOnePayloadUsingTheSharedEngine()
    {
        var token = TestContext.Current.CancellationToken;
        var mapping = ParsedDataMappingTests.MapJson(
            new ParsedDataFieldMap
            {
                Kind = "Transform", TargetPath = "/id", TransformModule = "test-uppercase",
                TransformInputs = [new() { SourcePath = "xml:/Input/@id" }]
            },
            new ParsedDataFieldMap
            {
                Kind = "Array", SourcePath = "xml:/Input/Item", TargetPath = "/items",
                Fields = [new ParsedDataFieldMap { SourcePath = "xml:/Value/text()", TargetPath = "/value" }]
            });
        var shape = JsonSerializer.Serialize(new StructuredXmlShape
        {
            Root = new StructuredXmlElementShape
            {
                Name = "Output", Path = "", Attributes = [new() { Name = "id", Path = "/id" }],
                Children = [new() { Name = "Item", Path = "/items", Repeat = true, Text = new() { Path = "/value" } }]
            }
        }, ParsedDataMapping.JsonOptions);
        var module = new StructuredXmlMapRenderModule(new UpperCaseInvoker());
        var sourceXml = "<?xml version=\"1.0\" encoding=\"utf-16\"?><Input id='ab'><Item><Value>A</Value></Item><Item><Value>B</Value></Item></Input>";
        var sourceBytes = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(sourceXml)).ToArray();
        var batch = new IntegrationBatch([new IntegrationPayload("source.xml", BinaryData.FromBytes(sourceBytes), "application/xml",
            new Dictionary<string, string> { ["correlationId"] = "corr-1" })]);
        var settings = new Dictionary<string, string>
        {
            ["mappingJson"] = mapping,
            ["shapeJson"] = shape,
            ["sourceSchemasJson"] = JsonSerializer.Serialize(new[] { SourceSchema }),
            ["targetSchemasJson"] = JsonSerializer.Serialize(new[] { TargetSchema })
        };
        var result = await module.RenderAsync(new("flow", "execution", DateTimeOffset.UtcNow), batch,
            new ModuleStepDefinition { Module = StructuredXmlMapRenderModule.ModuleId, Settings = settings }, token);

        var output = Assert.Single(result.Payloads);
        Assert.Equal("source.xml", output.Name);
        Assert.Equal("<Output id=\"AB\"><Item>A</Item><Item>B</Item></Output>", output.GetText());
        Assert.Equal("corr-1", output.Metadata["correlationId"]);
        Assert.Equal(StructuredXmlMapRenderModule.ModuleId, output.Metadata["mappedBy"]);
        Assert.Equal(StructuredXmlMapRenderModule.ModuleId, output.Metadata["renderedBy"]);
        Assert.Equal("Xml", output.Metadata["renderedFormat"]);
    }

    [Fact]
    public async Task StructuredXmlRendererRunsDateAndStringFormulaTransformsThroughTheSharedMapper()
    {
        var token = TestContext.Current.CancellationToken;
        var mapping = ParsedDataMappingTests.MapJson(
            new ParsedDataFieldMap
            {
                Kind = "Transform", TargetPath = "/date", TransformModule = "date-reformat-transform",
                TransformInputs =
                [
                    new() { SourcePath = "xml:/Input/Date/text()" },
                    new() { Kind = "Constant", ConstantJson = JsonSerializer.Serialize("yyyy-MM-dd") },
                    new() { Kind = "Constant", ConstantJson = JsonSerializer.Serialize("MM/dd/yyyy") }
                ]
            },
            new ParsedDataFieldMap
            {
                Kind = "Transform", TargetPath = "/valid", TransformModule = "date-valid-transform",
                TransformInputs =
                [
                    new() { SourcePath = "xml:/Input/Date/text()" },
                    new() { Kind = "Constant", ConstantJson = JsonSerializer.Serialize("MM/dd/yyyy") }
                ]
            },
            new ParsedDataFieldMap
            {
                Kind = "Transform", TargetPath = "/code", TransformModule = "string-replace-transform",
                TransformInputs =
                [
                    new() { SourcePath = "xml:/Input/Code/text()" },
                    new() { Kind = "Constant", ConstantJson = JsonSerializer.Serialize("-") },
                    new() { Kind = "Constant", ConstantJson = JsonSerializer.Serialize(":") }
                ]
            },
            new ParsedDataFieldMap
            {
                Kind = "Transform", TargetPath = "/hasMarker", TransformModule = "logical-transform",
                TransformSettings = new() { ["operation"] = "contains" },
                TransformInputs =
                [
                    new() { SourcePath = "xml:/Input/Code/text()" },
                    new() { Kind = "Constant", ConstantJson = JsonSerializer.Serialize("B-") }
                ]
            },
            new ParsedDataFieldMap
            {
                Kind = "Transform", TargetPath = "/sum", TransformModule = Mulse.Modules.BuiltIn.Transform.ScalarStringMathTransformModule.ModuleId,
                TransformSettings = new() { ["operation"] = "math-add" },
                TransformInputs =
                [
                    new() { Kind = "Constant", ConstantJson = JsonSerializer.Serialize("0.1") },
                    new() { Kind = "Constant", ConstantJson = JsonSerializer.Serialize("0.2") }
                ]
            });
        var shape = JsonSerializer.Serialize(new StructuredXmlShape
        {
            Root = new StructuredXmlElementShape
            {
                Name = "Output", Path = "",
                Children =
                [
                    new() { Name = "Date", Path = "", Text = new() { Path = "/date" } },
                    new() { Name = "Valid", Path = "", Text = new() { Path = "/valid" } },
                    new() { Name = "Code", Path = "", Text = new() { Path = "/code" } },
                    new() { Name = "HasMarker", Path = "", Text = new() { Path = "/hasMarker" } },
                    new() { Name = "Sum", Path = "", Text = new() { Path = "/sum" } }
                ]
            }
        }, ParsedDataMapping.JsonOptions);
        var module = new StructuredXmlMapRenderModule(ParsedDataMappingTests.TransformInvoker());
        var batch = new IntegrationBatch([new IntegrationPayload("source.xml", BinaryData.FromString("<Input><Date>12/31/2024</Date><Code>A-B-a</Code></Input>"),
            "application/xml", new Dictionary<string, string>())]);
        var result = await module.RenderAsync(new("flow", "execution", DateTimeOffset.UtcNow), batch,
            new ModuleStepDefinition
            {
                Module = StructuredXmlMapRenderModule.ModuleId,
                Settings = new() { ["mappingJson"] = mapping, ["shapeJson"] = shape }
            }, token);

        Assert.Equal("<Output><Date>2024-12-31</Date><Valid>true</Valid><Code>A:B:a</Code><HasMarker>true</HasMarker><Sum>0.3</Sum></Output>", Assert.Single(result.Payloads).GetText());
    }

    [Fact]
    public async Task StructuredXmlRendererRejectsSourceAndTargetSchemaViolations()
    {
        var token = TestContext.Current.CancellationToken;
        var mapping = ParsedDataMappingTests.MapJson(new ParsedDataFieldMap { SourcePath = "xml:/Input/@id", TargetPath = "/id" });
        var shape = JsonSerializer.Serialize(new StructuredXmlShape
        {
            Root = new StructuredXmlElementShape { Name = "Output", Path = "", Attributes = [new() { Name = "id", Path = "/id" }] }
        }, ParsedDataMapping.JsonOptions);
        var module = new StructuredXmlMapRenderModule();
        var context = new FlowExecutionContext("flow", "execution", DateTimeOffset.UtcNow);
        var batch = new IntegrationBatch([new IntegrationPayload("source.xml", BinaryData.FromString("<Input/>") , "application/xml", new Dictionary<string, string>())]);
        var sourceSettings = new Dictionary<string, string>
        {
            ["mappingJson"] = mapping,
            ["shapeJson"] = shape,
            ["sourceSchemasJson"] = JsonSerializer.Serialize(new[] { SourceSchema })
        };
        var sourceFailure = await Assert.ThrowsAsync<ArgumentException>(() => module.RenderAsync(context, batch,
            new ModuleStepDefinition { Module = StructuredXmlMapRenderModule.ModuleId, Settings = sourceSettings }, token));
        Assert.Contains("Source XSD validation failed", sourceFailure.Message);

        var targetSettings = new Dictionary<string, string>
        {
            ["mappingJson"] = mapping,
            ["shapeJson"] = shape,
            ["targetSchemasJson"] = JsonSerializer.Serialize(new[] { """
                <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
                  <xs:element name="Output"><xs:complexType><xs:sequence><xs:element name="Required" type="xs:string"/></xs:sequence><xs:attribute name="id" type="xs:string" use="required"/></xs:complexType></xs:element>
                </xs:schema>
                """ })
        };
        var validInput = new IntegrationBatch([new IntegrationPayload("source.xml", BinaryData.FromString("<Input id='1'/>") , "application/xml", new Dictionary<string, string>())]);
        var targetFailure = await Assert.ThrowsAsync<ArgumentException>(() => module.RenderAsync(context, validInput,
            new ModuleStepDefinition { Module = StructuredXmlMapRenderModule.ModuleId, Settings = targetSettings }, token));
        Assert.Contains("Target XSD validation failed", targetFailure.Message);
    }

    [Fact]
    public async Task StructuredXmlRendererEnforcesConfiguredSourceRootExpandedName()
    {
        var token = TestContext.Current.CancellationToken;
        var module = new StructuredXmlMapRenderModule();
        var settings = new Dictionary<string, string>
        {
            ["mappingJson"] = ParsedDataMappingTests.MapJson(new ParsedDataFieldMap { SourcePath = "xml:/{urn:input}Input/@id", TargetPath = "/id" }),
            ["shapeJson"] = JsonSerializer.Serialize(new StructuredXmlShape
            {
                Root = new StructuredXmlElementShape { Name = "Output", Attributes = [new() { Name = "id", Path = "/id" }] }
            }, ParsedDataMapping.JsonOptions),
            ["sourceRoot"] = "{urn:input}Input"
        };
        var batch = new IntegrationBatch([new IntegrationPayload("source.xml", BinaryData.FromString("<Input xmlns='urn:input' id='1'/>") , "application/xml", new Dictionary<string, string>())]);
        var context = new FlowExecutionContext("flow", "execution", DateTimeOffset.UtcNow);
        var valid = await module.RenderAsync(context, batch, new ModuleStepDefinition { Module = StructuredXmlMapRenderModule.ModuleId, Settings = settings }, token);
        Assert.Equal("<Output id=\"1\" />", Assert.Single(valid.Payloads).GetText());

        settings["sourceRoot"] = "{urn:other}Input";
        var failure = await Assert.ThrowsAsync<ArgumentException>(() => module.RenderAsync(context, batch,
            new ModuleStepDefinition { Module = StructuredXmlMapRenderModule.ModuleId, Settings = settings }, token));
        Assert.Contains("must be '{urn:other}Input'", failure.Message);
    }

    [Fact]
    public async Task SingleMappingBuildsAnIndependentXmlDocumentWithoutAnArrayWrapper()
    {
        var token = TestContext.Current.CancellationToken;
        var input = StructuredData.Parse("<r id='x'>hello<a/>world</r>", StructuredDataFormat.Xml, token);
        var mapping = ParsedDataMappingTests.MapJson(new[] { "kind", "version", "declaration", "children" }
            .Select(name => new ParsedDataFieldMap { SourcePath = "/" + name, TargetPath = "/" + name }).ToArray());
        var output = await ParsedDataMapping.MapSingleDataAsync(mapping, input, token);
        Assert.Null(output.Parent);
        Assert.Equal("<r id=\"x\">hello<a />world</r>", StructuredData.Render(output, StructuredDataFormat.Xml, token));
        output["children"]![0]!["attributes"]![0]!["value"] = "changed";
        Assert.Equal("x", input!["children"]![0]!["attributes"]![0]!["value"]!.GetValue<string>());
        var owner = new JsonArray(output);
        Assert.Same(output, owner[0]);
    }

    [Fact]
    public async Task SingleMappingRejectsZeroOrManyRecordsBeforeRunningTransforms()
    {
        var token = TestContext.Current.CancellationToken;
        var mapping = ParsedDataMappingTests.MapJson(new ParsedDataFieldMap
        {
            Kind = "Transform", TargetPath = "/value", TransformModule = "example", TransformInputs = [new() { SourcePath = "" }]
        });
        var invoker = new CountingInvoker();
        await Assert.ThrowsAsync<ArgumentException>(() => ParsedDataMapping.MapSingleDataAsync(mapping, JsonNode.Parse("[]"), token, invoker, ParsedDataMappingTests.Context));
        await Assert.ThrowsAsync<ArgumentException>(() => ParsedDataMapping.MapSingleDataAsync(mapping, JsonNode.Parse("[1,2]"), token, invoker, ParsedDataMappingTests.Context));
        Assert.Equal(0, invoker.Calls);
        var single = await ParsedDataMapping.MapSingleDataAsync(mapping, JsonNode.Parse("[1]"), token, invoker, ParsedDataMappingTests.Context);
        Assert.Equal(1, invoker.Calls);
        Assert.Equal(1, single["value"]!.GetValue<int>());
    }

    [Fact]
    public void TextAndXmlRequireTheirExplicitRepresentations()
    {
        var token = TestContext.Current.CancellationToken;
        var text = StructuredData.Parse("  hello\n", StructuredDataFormat.Text, token);
        Assert.Equal("  hello\n", StructuredData.Render(text, StructuredDataFormat.Text, token));
        var xml = StructuredData.Parse("<r id='x'>hello<a/>world</r>", StructuredDataFormat.Xml, token);
        Assert.Equal("document", xml!["kind"]!.GetValue<string>());
        Assert.Equal("<r id=\"x\">hello<a />world</r>", StructuredData.Render(xml, StructuredDataFormat.Xml, token));
        Assert.Throws<ArgumentException>(() => StructuredData.Render(JsonNode.Parse("""{"r":"hello"}"""), StructuredDataFormat.Xml, token));
        Assert.Throws<ArgumentException>(() => StructuredData.Render(JsonValue.Create(42), StructuredDataFormat.Text, token));
        Assert.Throws<ArgumentException>(() => StructuredData.Render(null, StructuredDataFormat.Text, token));
    }

    [Fact]
    public void EnforcesFormatsLimitsAndCancellation()
    {
        var token = TestContext.Current.CancellationToken;
        Assert.Throws<ArgumentOutOfRangeException>(() => StructuredData.Parse("{}", (StructuredDataFormat)100, token));
        Assert.Throws<ArgumentOutOfRangeException>(() => StructuredData.Render(null, (StructuredDataFormat)100, token));
        Assert.Throws<ArgumentException>(() => StructuredData.Parse("{", StructuredDataFormat.Json, token));
        Assert.Throws<ArgumentException>(() => StructuredData.Parse(new string('x', ParsedDataMapping.MaxCharacters + 1), StructuredDataFormat.Text, token));
        var atLimit = JsonValue.Create(new string('x', ParsedDataMapping.MaxOutputCharacters));
        Assert.Equal(ParsedDataMapping.MaxOutputCharacters, StructuredData.Render(atLimit, StructuredDataFormat.Text, token).Length);
        Assert.Throws<ArgumentException>(() => StructuredData.Render(JsonValue.Create(new string('x', ParsedDataMapping.MaxOutputCharacters + 1)), StructuredDataFormat.Text, token));
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(token);
        cancelled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => StructuredData.Parse("{}", StructuredDataFormat.Json, cancelled.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => StructuredData.Render(null, StructuredDataFormat.Json, cancelled.Token));
    }

    private sealed class UpperCaseInvoker : IModuleInvoker
    {
        public Task<JsonNode?> InvokeTransformAsync(string moduleId, FlowExecutionContext context, IReadOnlyList<JsonNode?> inputs,
            IReadOnlyDictionary<string, string> settings, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal("test-uppercase", moduleId);
            return Task.FromResult<JsonNode?>(JsonValue.Create(inputs[0]!.GetValue<string>().ToUpperInvariant()));
        }
    }

    private sealed class CountingInvoker : IModuleInvoker
    {
        public int Calls { get; private set; }
        public Task<JsonNode?> InvokeTransformAsync(string moduleId, FlowExecutionContext context, IReadOnlyList<JsonNode?> inputs,
            IReadOnlyDictionary<string, string> settings, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            return Task.FromResult(inputs[0]?.DeepClone());
        }
    }
}
