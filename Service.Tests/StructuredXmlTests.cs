using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Mulse.Modules.BuiltIn.Augment;
using Mulse.Modules.BuiltIn.Parse;
using Mulse.Modules.BuiltIn.Render;
using Mulse.Modules.Mapping;

namespace Service.Tests;

public sealed class StructuredXmlTests
{
    [Fact]
    public void AdaptersAreRegisteredWithoutBeingRecommendedForOrdinaryFormats()
    {
        var builder = new ModuleRegistryBuilder();
        new Mulse.Modules.BuiltIn.BuiltInModuleInstaller().Install(builder);
        Assert.Contains(builder.Registrations, registration => registration.ImplementationType == typeof(StructuredXmlParseModule) && registration.Kind == ModuleKind.Parse);
        Assert.Contains(builder.Registrations, registration => registration.ImplementationType == typeof(StructuredXmlRenderModule) && registration.Kind == ModuleKind.Render);
        Assert.Null(new StructuredXmlParseModule().Descriptor.Recommendation);
        Assert.Null(new StructuredXmlRenderModule().Descriptor.Recommendation);
    }

    [Fact]
    public async Task EmptyBatchesRespectCancellation()
    {
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new StructuredXmlParseModule().ParseAsync(ParsedDataMappingTests.Context, IntegrationBatch.Empty, new(), cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new StructuredXmlRenderModule().RenderAsync(ParsedDataMappingTests.Context, IntegrationBatch.Empty, new(), cancelled.Token));
    }

    [Fact]
    public void RoundTripPreservesOrderedXmlStructureAndMixedContent()
    {
        const string input = """<?xml version="1.0" encoding="utf-8" standalone="yes"?><!--before--><r xmlns="urn:r" xmlns:p="urn:p" p:id="7">before<p:a/>middle<![CDATA[x<y]]><b/>after<p:a>last</p:a><?test data?></r><!--after-->""";
        var tree = StructuredXml.Parse(input, TestContext.Current.CancellationToken);
        var xml = StructuredXml.Render(tree, TestContext.Current.CancellationToken);
        var expected = XDocument.Parse(input, LoadOptions.PreserveWhitespace);
        var actual = XDocument.Parse(xml, LoadOptions.PreserveWhitespace);
        Assert.Equal(expected.Declaration!.Version, actual.Declaration!.Version);
        Assert.Equal(expected.Declaration.Encoding, actual.Declaration.Encoding);
        Assert.Equal(expected.Declaration.Standalone, actual.Declaration.Standalone);
        Assert.True(XNode.DeepEquals(expected, actual));
        var children = tree["children"]!.AsArray();
        Assert.Equal("comment", children[0]!["kind"]!.GetValue<string>());
        var element = children[1]!;
        Assert.Equal("{urn:r}r", element["name"]!.GetValue<string>());
        Assert.Equal(new[] { "text", "element", "text", "cdata", "element", "text", "element", "instruction" },
            element["children"]!.AsArray().Select(node => node!["kind"]!.GetValue<string>()));
    }

    [Theory]
    [InlineData("<root xmlns='urn:root'><item/><plain xmlns=''><empty/></plain><item/></root>")]
    [InlineData("<?pre x?><p:r xmlns:p='urn:r' xmlns:q='urn:r' xml:lang='en' q:a='a&amp;b'><!--c--><?in data?><p:x/>tail</p:r><?post y?>")]
    [InlineData("<r xml:space='preserve'>  <a/> \n <![CDATA[<content>]]> &amp; text </r>")]
    public void SemanticRoundTripPreservesXmlNodes(string input)
    {
        var token = TestContext.Current.CancellationToken;
        var tree = StructuredXml.Parse(input, token);
        var output = StructuredXml.Render(tree, token);
        Assert.True(XNode.DeepEquals(XDocument.Parse(input, LoadOptions.PreserveWhitespace), XDocument.Parse(output, LoadOptions.PreserveWhitespace)), output);
    }

    [Theory]
    [InlineData("<r/>")]
    [InlineData("<r></r>")]
    public void EmptyElementsRemainEmptyRegardlessOfTagSpelling(string input)
    {
        var token = TestContext.Current.CancellationToken;
        var output = StructuredXml.Render(StructuredXml.Parse(input, token), token);
        var root = XElement.Parse(output, LoadOptions.PreserveWhitespace);
        Assert.Equal("r", root.Name.LocalName);
        Assert.Empty(root.Nodes());
    }

    [Fact]
    public async Task StructuredXmlCanPassThroughExistingMapperAndSupplyScalarValues()
    {
        var input = StructuredXml.Parse("<orders><order id='1'>A</order><order id='2'>B</order></orders>", TestContext.Current.CancellationToken);
        var mapping = ParsedDataMappingTests.MapJson(
            new() { TargetPath = "/document" },
            new() { SourcePath = "/children/0/children/1/attributes/0/value", TargetPath = "/secondId" });
        var output = await ParsedDataMapping.MapDataAsync(mapping, input, TestContext.Current.CancellationToken);
        Assert.Equal("2", output[0]!["secondId"]!.GetValue<string>());
        Assert.True(XNode.DeepEquals(XDocument.Parse("<orders><order id='1'>A</order><order id='2'>B</order></orders>"),
            XDocument.Parse(StructuredXml.Render(output[0]!["document"], TestContext.Current.CancellationToken))));
        output[0]!["document"]!["children"]![0]!["children"]![0]!["attributes"]![0]!["value"] = "changed";
        Assert.Equal("1", input["children"]![0]!["children"]![0]!["attributes"]![0]!["value"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ParserReadsDeclaredXmlEncodingsWithoutByteOrderMark(bool unicode)
    {
        var encoding = unicode ? Encoding.Unicode : Encoding.Latin1;
        var declaration = unicode ? "utf-16" : "iso-8859-1";
        var xml = $"<?xml version=\"1.0\" encoding=\"{declaration}\"?><r>caf\u00e9</r>";
        var payload = new IntegrationPayload("input.xml", BinaryData.FromBytes(encoding.GetBytes(xml)), "application/xml", new Dictionary<string, string>());
        var token = TestContext.Current.CancellationToken;
        var parsed = await new StructuredXmlParseModule().ParseAsync(ParsedDataMappingTests.Context, new([payload]), new(), token);
        var rendered = await new StructuredXmlRenderModule().RenderAsync(ParsedDataMappingTests.Context, parsed, new(), token);
        var document = XDocument.Load(Assert.Single(rendered.Payloads).Content.ToStream());
        Assert.Equal("caf\u00e9", document.Root!.Value);
        Assert.Equal("utf-8", document.Declaration!.Encoding);
    }

    [Fact]
    public async Task ParserMapAndRendererWorkTogetherWithoutChangingExistingFlowContracts()
    {
        const string xml = """<?xml version="1.0" encoding="utf-16"?><r xmlns="urn:test" id="1">a<x/>b</r>""";
        var bytes = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(xml)).ToArray();
        var payload = new IntegrationPayload("test.xml", BinaryData.FromBytes(bytes), "application/xml", new Dictionary<string, string> { ["sourceId"] = "source", ["correlationId"] = "keep" });
        var context = ParsedDataMappingTests.Context;
        var token = TestContext.Current.CancellationToken;
        var parsed = await new StructuredXmlParseModule().ParseAsync(context, new([payload]), new(), token);
        var mapping = ParsedDataMappingTests.MapJson(new ParsedDataFieldMap { TargetPath = "/document" });
        var mapped = await new ParsedDataMapAugmentModule().AugmentAsync(context, parsed,
            new ModuleStepDefinition { Settings = new() { ["mappingJson"] = mapping } }, token);
        var renderer = new StructuredXmlRenderModule();
        var rendered = await renderer.RenderAsync(context, mapped,
            new ModuleStepDefinition { Settings = new() { ["documentPath"] = "/document" } }, token);
        var result = Assert.Single(rendered.Payloads);
        Assert.Equal("application/xml", result.ContentType);
        Assert.Equal("keep", result.Metadata["correlationId"]);
        Assert.Equal("source", result.Metadata["sourceId"]);
        var actual = XDocument.Load(result.Content.ToStream(), LoadOptions.PreserveWhitespace);
        Assert.Equal("utf-8", actual.Declaration!.Encoding);
        Assert.True(XNode.DeepEquals(XDocument.Parse(xml, LoadOptions.PreserveWhitespace), actual));
        await Assert.ThrowsAsync<ArgumentException>(() => renderer.RenderAsync(context, mapped,
            new ModuleStepDefinition { Settings = new() { ["documentPath"] = "/missing" } }, token));
        var multiple = mapped.Payloads[0] with { Content = BinaryData.FromString("[" + JsonNode.Parse(mapped.Payloads[0].GetText())![0]!.ToJsonString() + ",null]") };
        await Assert.ThrowsAsync<ArgumentException>(() => renderer.RenderAsync(context, new([multiple]),
            new ModuleStepDefinition { Settings = new() { ["documentPath"] = "/document" } }, token));
        var malformed = JsonNode.Parse(mapped.Payloads[0].GetText())!;
        malformed[0]!["document"]!["declaration"]!.AsObject().Remove("encoding");
        var badPayload = mapped.Payloads[0] with { Content = BinaryData.FromString(malformed.ToJsonString()) };
        await Assert.ThrowsAsync<ArgumentException>(() => renderer.RenderAsync(context, new([badPayload]),
            new ModuleStepDefinition { Settings = new() { ["documentPath"] = "/document" } }, token));
    }

    [Fact]
    public async Task RendererResolvesEscapedPointerAndRejectsEmptyOrNullRecords()
    {
        var token = TestContext.Current.CancellationToken;
        var context = ParsedDataMappingTests.Context;
        var renderer = new StructuredXmlRenderModule();
        var step = new ModuleStepDefinition { Settings = new() { ["documentPath"] = "/a~1b/~0doc" } };
        var tree = StructuredXml.Parse("<r/>", token);
        var row = new JsonObject { ["a/b"] = new JsonObject { ["~doc"] = tree } };
        var payload = new IntegrationPayload("sample.json", BinaryData.FromString(new JsonArray(row).ToJsonString()), "application/json", new Dictionary<string, string>());
        var result = await renderer.RenderAsync(context, new([payload]), step, token);
        Assert.Equal("<r />", Assert.Single(result.Payloads).GetText());
        foreach (var invalid in new[] { "[]", "[null]", "[{\"a/b\":{\"~doc\":null}}]" })
        {
            var bad = payload with { Content = BinaryData.FromString(invalid) };
            await Assert.ThrowsAsync<ArgumentException>(() => renderer.RenderAsync(context, new([bad]), step, token));
        }
        await Assert.ThrowsAsync<ArgumentException>(() => renderer.RenderAsync(context, new([payload]), new() { Settings = new() { ["documentPath"] = "/bad~2path" } }, token));
    }

    [Fact]
    public async Task ParserMapTransformAndRendererBuildAnUpdatedXmlDocument()
    {
        var token = TestContext.Current.CancellationToken;
        var context = ParsedDataMappingTests.Context;
        var payload = new IntegrationPayload("input.xml", BinaryData.FromString("<r id='abc'>hello</r>"), "application/xml", new Dictionary<string, string>());
        var parsed = await new StructuredXmlParseModule().ParseAsync(context, new([payload]), new(), token);
        var document = new ParsedDataFieldMap
        {
            Kind = "Object", TargetPath = "/document",
            Fields =
            [
                new() { SourcePath = "/kind", TargetPath = "/kind" },
                new() { SourcePath = "/version", TargetPath = "/version" },
                new() { SourcePath = "/declaration", TargetPath = "/declaration" },
                new() { Kind = "Array", SourcePath = "/children", TargetPath = "/children", Fields =
                [
                    new() { SourcePath = "/kind", TargetPath = "/kind" },
                    new() { SourcePath = "/name", TargetPath = "/name" },
                    new() { SourcePath = "/children", TargetPath = "/children" },
                    new() { Kind = "Array", SourcePath = "/attributes", TargetPath = "/attributes", Fields =
                    [
                        new() { SourcePath = "/name", TargetPath = "/name" },
                        new() { Kind = "Transform", TargetPath = "/value", TransformModule = "uppercase-transform", TransformInputs = [new() { SourcePath = "/value" }] }
                    ] }
                ] }
            ]
        };
        var mapping = ParsedDataMappingTests.MapJson(document);
        var mapped = await new ParsedDataMapAugmentModule(ParsedDataMappingTests.TransformInvoker()).AugmentAsync(context, parsed,
            new ModuleStepDefinition { Settings = new() { ["mappingJson"] = mapping } }, token);
        var rendered = await new StructuredXmlRenderModule().RenderAsync(context, mapped,
            new ModuleStepDefinition { Settings = new() { ["documentPath"] = "/document" } }, token);
        Assert.Equal("<r id=\"ABC\">hello</r>", Assert.Single(rendered.Payloads).GetText());
    }

    [Fact]
    public void RejectsUnsupportedInvalidAndOversizedData()
    {
        Assert.Throws<ArgumentException>(() => StructuredXml.Parse("<!DOCTYPE r [<!ENTITY x 'test'>]><r>&x;</r>", TestContext.Current.CancellationToken));
        Assert.Throws<ArgumentException>(() => StructuredXml.Parse("<r>", TestContext.Current.CancellationToken));
        Assert.Throws<ArgumentException>(() => StructuredXml.Parse(new string('x', ParsedDataMapping.MaxCharacters + 1), TestContext.Current.CancellationToken));
        var input = StructuredXml.Parse("<r/>", TestContext.Current.CancellationToken);
        input["children"]![0]!["kind"] = "unknown";
        Assert.Throws<ArgumentException>(() => StructuredXml.Render(input, TestContext.Current.CancellationToken));
        input = StructuredXml.Parse("<r/>", TestContext.Current.CancellationToken);
        input["children"]![0]!["extra"] = true;
        Assert.Throws<ArgumentException>(() => StructuredXml.Render(input, TestContext.Current.CancellationToken));
        Assert.Throws<ArgumentException>(() => StructuredXml.Render(JsonNode.Parse("""{"kind":"document","version":1,"declaration":null,"children":[]}"""), TestContext.Current.CancellationToken));
        var unsupportedVersion = StructuredXml.Parse("<r/>", TestContext.Current.CancellationToken);
        unsupportedVersion["version"] = 2;
        Assert.Throws<ArgumentException>(() => StructuredXml.Render(unsupportedVersion, TestContext.Current.CancellationToken));
        var multipleRoots = StructuredXml.Parse("<r/>", TestContext.Current.CancellationToken);
        multipleRoots["children"]!.AsArray().Add(multipleRoots["children"]![0]!.DeepClone());
        Assert.Throws<ArgumentException>(() => StructuredXml.Render(multipleRoots, TestContext.Current.CancellationToken));
        var badName = StructuredXml.Parse("<r/>", TestContext.Current.CancellationToken);
        badName["children"]![0]!["name"] = "bad:name";
        Assert.Throws<ArgumentException>(() => StructuredXml.Render(badName, TestContext.Current.CancellationToken));
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancelled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => StructuredXml.Parse("<r/>", cancelled.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => StructuredXml.Render(input, cancelled.Token));
    }

    [Fact]
    public void ByteParsingEnforcesXmlValidityLimitsAndCancellation()
    {
        var token = TestContext.Current.CancellationToken;
        Assert.Throws<ArgumentException>(() => StructuredXml.ParseBytes(BinaryData.FromString("<!DOCTYPE r [<!ENTITY x 'test'>]><r>&x;</r>"), token));
        var invalidUtf8 = Encoding.UTF8.GetBytes("<r>").Concat(new byte[] { 0xc3, 0x28 }).Concat(Encoding.UTF8.GetBytes("</r>")).ToArray();
        Assert.Throws<ArgumentException>(() => StructuredXml.ParseBytes(BinaryData.FromBytes(invalidUtf8), token));
        var oversized = "<r>" + new string('a', ParsedDataMapping.MaxCharacters) + "</r>";
        Assert.Throws<ArgumentException>(() => StructuredXml.ParseBytes(BinaryData.FromString(oversized), token));
        var tooMany = "<r>" + string.Concat(Enumerable.Repeat("<a/>", StructuredXml.MaxNodes)) + "</r>";
        Assert.Throws<ArgumentException>(() => StructuredXml.ParseBytes(BinaryData.FromString(tooMany), token));
        var tooDeep = string.Concat(Enumerable.Repeat("<a>", StructuredXml.MaxDepth + 2)) + string.Concat(Enumerable.Repeat("</a>", StructuredXml.MaxDepth + 2));
        Assert.Throws<ArgumentException>(() => StructuredXml.ParseBytes(BinaryData.FromString(tooDeep), token));
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(token);
        cancelled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => StructuredXml.ParseBytes(BinaryData.FromString("<r/>"), cancelled.Token));
    }

    [Fact]
    public void EnforcesNodeCountOnParsingAndRendering()
    {
        var atLimit = "<r>" + string.Concat(Enumerable.Repeat("<a/>", StructuredXml.MaxNodes - 1)) + "</r>";
        var tree = StructuredXml.Parse(atLimit, TestContext.Current.CancellationToken);
        Assert.NotEmpty(StructuredXml.Render(tree, TestContext.Current.CancellationToken));
        var tooMany = "<r>" + string.Concat(Enumerable.Repeat("<a/>", StructuredXml.MaxNodes)) + "</r>";
        Assert.Contains("10000", Assert.Throws<ArgumentException>(() => StructuredXml.Parse(tooMany, TestContext.Current.CancellationToken)).Message);
        tree["children"]![0]!["children"]!.AsArray().Add(new JsonObject { ["kind"] = "element", ["name"] = "a", ["attributes"] = new JsonArray(), ["children"] = new JsonArray() });
        Assert.Contains("10000", Assert.Throws<ArgumentException>(() => StructuredXml.Render(tree, TestContext.Current.CancellationToken)).Message);
    }

    [Fact]
    public void EnforcesDepthOnParsingAndRendering()
    {
        var atLimit = string.Concat(Enumerable.Repeat("<a>", StructuredXml.MaxDepth + 1)) + string.Concat(Enumerable.Repeat("</a>", StructuredXml.MaxDepth + 1));
        var tree = StructuredXml.Parse(atLimit, TestContext.Current.CancellationToken);
        Assert.NotEmpty(StructuredXml.Render(JsonNode.Parse(tree.ToJsonString()), TestContext.Current.CancellationToken));
        var mapping = ParsedDataMappingTests.MapJson(new ParsedDataFieldMap { TargetPath = "/document" });
        var mapped = ParsedDataMapping.Map(mapping, tree.ToJsonString(), "Json", TestContext.Current.CancellationToken);
        Assert.NotEmpty(StructuredXml.Render(JsonNode.Parse(mapped)![0]!["document"], TestContext.Current.CancellationToken));
        var tooDeep = "<a>" + atLimit + "</a>";
        Assert.Throws<ArgumentException>(() => StructuredXml.Parse(tooDeep, TestContext.Current.CancellationToken));
        var deepest = tree["children"]![0]!;
        for (var index = 0; index < StructuredXml.MaxDepth; index++) deepest = deepest["children"]![0]!;
        deepest["children"] = new JsonArray(new JsonObject { ["kind"] = "text", ["value"] = "x" });
        Assert.Throws<ArgumentException>(() => StructuredXml.Render(tree, TestContext.Current.CancellationToken));
    }
}
