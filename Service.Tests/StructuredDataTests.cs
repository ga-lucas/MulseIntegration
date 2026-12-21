using System.Text.Json.Nodes;
using Mulse.Modules.Mapping;

namespace Service.Tests;

public sealed class StructuredDataTests
{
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
