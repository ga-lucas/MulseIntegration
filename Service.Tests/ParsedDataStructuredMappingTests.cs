using System.Text.Json.Nodes;
using Mulse.Modules.Mapping;

namespace Service.Tests;

public sealed class ParsedDataStructuredMappingTests
{
    [Fact]
    public async Task MapsNestedValuesAndChainsWithoutSharingMutableNodes()
    {
        var firstMap = ParsedDataMappingTests.MapJson(
            new() { SourcePath = "/id", TargetPath = "/order/id" },
            new() { SourcePath = "/items", TargetPath = "/items" },
            new() { SourcePath = "/empty", TargetPath = "/empty" },
            new() { SourcePath = "/missing", TargetPath = "/omitted", Missing = "Omit" });
        var secondMap = ParsedDataMappingTests.MapJson(
            new() { SourcePath = "/order/id", TargetPath = "/identifier" },
            new() { SourcePath = "/items", TargetPath = "/lines" },
            new() { SourcePath = "/empty", TargetPath = "/empty" });
        var input = JsonNode.Parse("""{"id":42,"items":[{"sku":"A"}],"empty":null}""")!;
        var first = await ParsedDataMapping.MapDataAsync(firstMap, input, TestContext.Current.CancellationToken);
        var second = await ParsedDataMapping.MapDataAsync(secondMap, first, TestContext.Current.CancellationToken);

        Assert.Equal("""[{"identifier":42,"lines":[{"sku":"A"}],"empty":null}]""", second.ToJsonString());
        Assert.False(first[0]!.AsObject().ContainsKey("omitted"));
        Assert.True(second[0]!.AsObject().ContainsKey("empty"));
        second[0]!["lines"]![0]!["sku"] = "changed";
        Assert.Equal("A", first[0]!["items"]![0]!["sku"]!.GetValue<string>());
        first[0]!["items"]![0]!["sku"] = "different";
        Assert.Equal("A", input["items"]![0]!["sku"]!.GetValue<string>());
    }

    [Fact]
    public async Task StructuredAndSerializedPathsShareRepeatAndTransformBehavior()
    {
        var mapping = ParsedDataMappingTests.MapJson(new ParsedDataFieldMap
        {
            Kind = "Array", SourcePath = "/items", TargetPath = "/lines",
            Fields = [new() { Kind = "Transform", TargetPath = "/name", TransformModule = "uppercase-transform", TransformInputs = [new() { SourcePath = "/name" }] }]
        });
        const string input = """{"items":[{"name":"one"},{"name":"two"}]}""";
        var invoker = ParsedDataMappingTests.TransformInvoker();
        var structured = await ParsedDataMapping.MapDataAsync(mapping, JsonNode.Parse(input), TestContext.Current.CancellationToken, invoker, ParsedDataMappingTests.Context);
        var serialized = await ParsedDataMapping.MapAsync(mapping, input, "Json", TestContext.Current.CancellationToken, invoker, ParsedDataMappingTests.Context);

        Assert.Equal("""[{"lines":[{"name":"ONE"},{"name":"TWO"}]}]""", structured.ToJsonString());
        Assert.Equal(serialized, structured.ToJsonString());
    }

    [Fact]
    public async Task StructuredInputHonorsNullMissingSizeAndCancellation()
    {
        var mapping = ParsedDataMappingTests.MapJson(new ParsedDataFieldMap { TargetPath = "/value" });
        var result = await ParsedDataMapping.MapDataAsync(mapping, null, TestContext.Current.CancellationToken);
        Assert.Equal("""[{"value":null}]""", result.ToJsonString());
        var missing = ParsedDataMappingTests.MapJson(new ParsedDataFieldMap { SourcePath = "/missing", TargetPath = "/value" });
        await Assert.ThrowsAsync<ArgumentException>(() => ParsedDataMapping.MapDataAsync(missing, new JsonObject(), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() => ParsedDataMapping.MapDataAsync(mapping, JsonValue.Create(new string('x', ParsedDataMapping.MaxCharacters)), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() => ParsedDataMapping.MapDataAsync("{}", new JsonObject(), TestContext.Current.CancellationToken));
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ParsedDataMapping.MapDataAsync(mapping, new JsonObject(), cancelled.Token));
    }
}
