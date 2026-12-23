using System.Text.Json.Nodes;
using System.Xml.Linq;
using Mulse.Modules.BuiltIn;
using Mulse.Modules.BuiltIn.Parse;
using Mulse.Modules.BuiltIn.Render;
using Mulse.Modules.Mapping;

namespace Service.Tests;

public sealed class StructuredXmlShapeTests
{
    public const string InvoiceShape = """
        {"version":1,"root":{"name":"{urn:invoice}invoice","attributes":[{"name":"id","path":"/id"}],"children":[
          {"name":"{urn:invoice}line","path":"/lines","repeat":true,"attributes":[{"name":"sku","path":"/sku"}],"children":[
            {"name":"{urn:invoice}quantity","text":{"path":"/quantity"}},
            {"name":"{urn:invoice}note","text":{"path":"/note","missing":"Empty","null":"Empty"}}
          ]},
          {"name":"{urn:invoice}empty"}
        ]}}
        """;

    [Fact]
    public void BuildsNamespacedNestedElementsAttributesRepeatsAndEmptyValues()
    {
        var input = JsonNode.Parse("""{"id":"A&1","lines":[{"sku":"X","quantity":2,"note":null},{"sku":"Y","quantity":true}]}""")!;
        var original = input.ToJsonString();
        var shape = StructuredXmlShape.Read(InvoiceShape);
        var tree = shape.Build(input, TestContext.Current.CancellationToken);
        var actual = XDocument.Parse(StructuredXml.Render(tree, TestContext.Current.CancellationToken));
        XNamespace ns = "urn:invoice";
        var root = Assert.IsType<XElement>(actual.Root);
        Assert.Equal(ns + "invoice", root.Name);
        Assert.Equal("A&1", root.Attribute("id")!.Value);
        Assert.Equal(new[] { ns + "line", ns + "line", ns + "empty" }, root.Elements().Select(element => element.Name));
        var lines = root.Elements(ns + "line").ToArray();
        Assert.Equal(new[] { "X", "Y" }, lines.Select(line => line.Attribute("sku")!.Value));
        Assert.Equal(new[] { "2", "true" }, lines.Select(line => line.Element(ns + "quantity")!.Value));
        Assert.All(lines, line => Assert.Equal(string.Empty, line.Element(ns + "note")!.Value));
        Assert.Empty(root.Element(ns + "empty")!.Elements());
        Assert.Equal(original, input.ToJsonString());
        tree["children"]![0]!["attributes"]![0]!["value"] = "changed";
        Assert.Equal("A&1", input["id"]!.GetValue<string>());
    }

    [Fact]
    public void NaturalXmlPathsMapExpandedNamesAttributesTextAndNestedRepeats()
    {
        const string source = "<i:Input xmlns:i='urn:input' id='root'><i:Group><i:Item code='A'><i:Value>one</i:Value></i:Item><i:Item code='B'><i:Value>two</i:Value></i:Item></i:Group><i:Group><i:Item code='C'><i:Value>three</i:Value></i:Item></i:Group></i:Input>";
        var data = StructuredXml.Parse(source, TestContext.Current.CancellationToken);
        var shape = StructuredXmlShape.Read("""{"root":{"name":"Result","children":[{"name":"group","path":"xml:/{urn:input}Input/{urn:input}Group","repeat":true,"children":[{"name":"item","path":"xml:/{urn:input}Item","repeat":true,"attributes":[{"name":"code","path":"xml:/@code"}],"children":[{"name":"value","text":{"path":"xml:/{urn:input}Value/text()"}}]}]}]}}""");
        var output = XDocument.Parse(StructuredXml.Render(shape.Build(data, TestContext.Current.CancellationToken), TestContext.Current.CancellationToken));
        var groups = output.Root!.Elements("group").ToArray();
        Assert.Equal(2, groups.Length);
        Assert.Equal(new[] { "A", "B" }, groups[0].Elements("item").Select(item => item.Attribute("code")!.Value));
        Assert.Equal(new[] { "one", "two" }, groups[0].Elements("item").Select(item => item.Element("value")!.Value));
        Assert.Equal(new[] { "C" }, groups[1].Elements("item").Select(item => item.Attribute("code")!.Value));
        Assert.Equal("three", groups[1].Element("item")!.Element("value")!.Value);
    }

    [Fact]
    public void ExplicitPoliciesDistinguishMissingNullEmptyAndRepeatedNullItems()
    {
        var shape = StructuredXmlShape.Read("""{"root":{"name":"r","children":[{"name":"missing","path":"/missing","missing":"Omit"},{"name":"null","path":"/value","null":"Empty"},{"name":"item","path":"/items","repeat":true,"null":"Empty","text":{"path":""}}]}}""");
        var token = TestContext.Current.CancellationToken;
        Assert.Equal("<r><null /><item /><item>x</item></r>", StructuredXml.Render(shape.Build(JsonNode.Parse("""{"value":null,"items":[null,"x"]}"""), token), token));
        Assert.Equal("<r><null /></r>", StructuredXml.Render(shape.Build(JsonNode.Parse("""{"value":null,"items":[]}"""), token), token));
        var strict = StructuredXmlShape.Read("""{"root":{"name":"r","children":[{"name":"x","path":"/x"}]}}""");
        Assert.Contains("missing", Assert.Throws<ArgumentException>(() => strict.Build(new JsonObject(), token)).Message);
        Assert.Contains("null", Assert.Throws<ArgumentException>(() => strict.Build(JsonNode.Parse("""{"x":null}"""), token)).Message);
    }

    [Fact]
    public void NestedRepeatsAndValuePoliciesAreExplicit()
    {
        var shape = StructuredXmlShape.Read("""{"root":{"name":"r","attributes":[{"name":"absent","path":"/absent","missing":"Omit"},{"name":"blank","path":"/null","null":"Empty"}],"children":[{"name":"group","path":"/groups","repeat":true,"children":[{"name":"entry","path":"/entries","repeat":true,"text":{"path":""}}]}]}}""");
        var input = JsonNode.Parse("""{"null":null,"groups":[{"entries":["a","b"]},{"entries":[]}]}""");
        var token = TestContext.Current.CancellationToken;
        var output = XDocument.Parse(StructuredXml.Render(shape.Build(input, token), token));
        Assert.Null(output.Root!.Attribute("absent"));
        Assert.Equal(string.Empty, output.Root.Attribute("blank")!.Value);
        var groups = output.Root.Elements("group").ToArray();
        Assert.Equal(2, groups.Length);
        Assert.Equal(new[] { "a", "b" }, groups[0].Elements("entry").Select(element => element.Value));
        Assert.Empty(groups[1].Elements());
        shape.Root!.Children[0].Path = "invalid";
        Assert.Throws<ArgumentException>(() => shape.Build(input, token));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"version\":2,\"root\":{\"name\":\"r\"}}")]
    [InlineData("{\"root\":{\"name\":\"r\",\"repeat\":true}}")]
    [InlineData("{\"root\":{\"name\":\"bad:name\"}}")]
    [InlineData("{\"root\":{\"name\":\"r\",\"text\":{},\"children\":[{\"name\":\"x\"}]}}")]
    [InlineData("{\"root\":{\"name\":\"r\",\"children\":[{\"name\":\"x\",\"path\":\"/bad~2\"}]}}")]
    [InlineData("{\"root\":{\"name\":\"r\",\"children\":[{\"name\":\"x\",\"path\":\"xml:/Input//Name\"}]}}")]
    [InlineData("{\"root\":{\"name\":\"r\",\"attributes\":[{\"name\":\"a\",\"path\":\"xml:/Input/@xmlns\"}]}}")]
    [InlineData("{\"root\":{\"name\":\"r\",\"attributes\":[{\"name\":\"a\"},{\"name\":\"a\"}]}}")]
    [InlineData("{\"root\":{\"name\":\"r\",\"attributes\":[{\"name\":\"xmlns\"}]}}")]
    [InlineData("{\"root\":{\"name\":\"r\",\"unexpected\":true}}")]
    [InlineData("{\"root\":{\"name\":\"r\",\"children\":null}}")]
    public void RejectsInvalidAndUnsupportedShapes(string shape)
        => Assert.Throws<ArgumentException>(() => StructuredXmlShape.Read(shape));

    [Fact]
    public void RejectsIncompatibleValuesAndHonorsLimitsAndCancellation()
    {
        var token = TestContext.Current.CancellationToken;
        var repeated = StructuredXmlShape.Read("""{"root":{"name":"r","children":[{"name":"item","path":"/items","repeat":true}]}}""");
        Assert.Throws<ArgumentException>(() => repeated.Build(JsonNode.Parse("""{"items":{}}"""), token));
        var scalar = StructuredXmlShape.Read("""{"root":{"name":"r","text":{"path":"/value"}}}""");
        Assert.Throws<ArgumentException>(() => scalar.Build(JsonNode.Parse("""{"value":{}}"""), token));
        var tooMany = new JsonArray(Enumerable.Range(0, StructuredXml.MaxNodes).Select(_ => (JsonNode?)JsonValue.Create(1)).ToArray());
        Assert.Throws<ArgumentException>(() => repeated.Build(new JsonObject { ["items"] = tooMany }, token));
        var expanded = StructuredXmlShape.Read("""{"root":{"name":"r","children":[{"name":"a","text":{"path":"/v"}},{"name":"b","text":{"path":"/v"}},{"name":"c","text":{"path":"/v"}},{"name":"d","text":{"path":"/v"}}]}}""");
        var largeInput = new JsonObject { ["v"] = new string('x', 300_000) };
        Assert.Contains("size limit", Assert.Throws<ArgumentException>(() => expanded.Build(largeInput, token)).Message);
        var omitted = StructuredXmlShape.Read("""{"root":{"name":"r","children":[{"name":"item","path":"/items","repeat":true,"null":"Omit"}]}}""");
        var nulls = new JsonArray(Enumerable.Repeat<JsonNode?>(null, ParsedDataMapping.MaxOperations).ToArray());
        Assert.Contains("operations", Assert.Throws<ArgumentException>(() => omitted.Build(new JsonObject { ["items"] = nulls }, token)).Message);
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(token);
        cancelled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => repeated.Build(new JsonObject(), cancelled.Token));
    }

    [Fact]
    public async Task StructuredXmlParserFeedsTheStructuredShapeRendererWithoutLegacyProjection()
    {
        var token = TestContext.Current.CancellationToken;
        var input = new IntegrationPayload("input.xml", BinaryData.FromString("<Input id='42'><Name>Ada</Name></Input>"), "application/xml", new Dictionary<string, string>());
        var parsed = await new StructuredXmlParseModule().ParseAsync(ParsedDataMappingTests.Context, new([input]), new(), token);
        var shapeJson = """{"root":{"name":"Result","attributes":[{"name":"id","path":"xml:/Input/@id"}],"children":[{"name":"Name","text":{"path":"xml:/Input/Name/text()"}}]}}""";
        var rendered = await new StructuredXmlShapeRenderModule().RenderAsync(ParsedDataMappingTests.Context, parsed,
            new() { Settings = new() { ["shapeJson"] = shapeJson } }, token);
        var output = Assert.Single(rendered.Payloads);
        Assert.Equal("<Result id=\"42\"><Name>Ada</Name></Result>", output.GetText());
        Assert.Equal("structured-xml-parse", output.Metadata["parsedBy"]);
        Assert.Equal("structured-xml-shape-render", output.Metadata["renderedBy"]);
    }

    [Fact]
    public async Task RendererUsesExistingPayloadContractAndRejectsAmbiguousRecords()
    {
        var builder = new ModuleRegistryBuilder();
        new BuiltInModuleInstaller().Install(builder);
        Assert.Contains(builder.Registrations, registration => registration.ImplementationType == typeof(StructuredXmlShapeRenderModule) && registration.Kind == ModuleKind.Render);
        var renderer = new StructuredXmlShapeRenderModule();
        Assert.Null(renderer.Descriptor.Recommendation);
        var step = new ModuleStepDefinition { Settings = new() { ["shapeJson"] = InvoiceShape } };
        var payload = new IntegrationPayload("invoice.json", BinaryData.FromString("""[{"id":"a","lines":[]}]"""), "application/json", new Dictionary<string, string> { ["sourceId"] = "source" });
        var token = TestContext.Current.CancellationToken;
        var output = Assert.Single((await renderer.RenderAsync(ParsedDataMappingTests.Context, new([payload]), step, token)).Payloads);
        Assert.Equal("invoice.xml", output.Name);
        Assert.Equal("application/xml", output.ContentType);
        Assert.Equal("source", output.Metadata["sourceId"]);
        Assert.Equal("structured-xml-shape-render", output.Metadata["renderedBy"]);
        Assert.Equal("a", XDocument.Load(output.Content.ToStream()).Root!.Attribute("id")!.Value);
        foreach (var invalid in new[] { "[]", "[{},{}]" })
            await Assert.ThrowsAsync<ArgumentException>(() => renderer.RenderAsync(ParsedDataMappingTests.Context, new([payload with { Content = BinaryData.FromString(invalid) }]), step, token));
    }
}
