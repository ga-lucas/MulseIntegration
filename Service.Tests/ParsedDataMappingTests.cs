using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Mulse.Excel;
using Mulse.Modules.Abstractions;
using Mulse.Modules.BuiltIn.Augment;
using Mulse.Modules.BuiltIn.Transform;
using Mulse.Modules.Mapping;

namespace Service.Tests;

public sealed class ParsedDataMappingTests
{
    internal static string MapJson(params ParsedDataFieldMap[] fields) => JsonSerializer.Serialize(new ParsedDataMap { Fields = fields.ToList() }, ParsedDataMapping.JsonOptions);
    internal static FlowExecutionContext Context => new("mapping", "test", DateTimeOffset.UtcNow);
    internal static IntegrationPayload Payload(string text, string source = "sheet") => new("sample.json", BinaryData.FromString(text), "application/json", new Dictionary<string, string> { ["sourceId"] = source, ["correlationId"] = "kept" });

    [Fact]
    public void Discovery_UnionsRowsAndFindsNestedAndHeaderlessFieldsWithoutSavingValues()
    {
        var result = ParsedDataMapping.Inspect("""[{"id":1,"a/b":{"~x":null},"items":[{"sku":"x"}]},{"later":true}]""", "Auto", "", TestContext.Current.CancellationToken);
        Assert.Equal(2, result.RecordCount);
        Assert.Contains("/later", result.Fields);
        Assert.Contains("/a~1b/~0x", result.Fields);
        Assert.Contains("/items", result.Fields);
        Assert.Contains("/items/0/sku", result.Fields);
        Assert.Contains("/0", ParsedDataMapping.Inspect("""[["id",12,true],["next",null,false]]""", "Json", "", TestContext.Current.CancellationToken).Fields);
        Assert.Equal(0, ParsedDataMapping.Inspect("[]", "Json", "", TestContext.Current.CancellationToken).RecordCount);
        Assert.Contains("", ParsedDataMapping.Inspect("null", "Json", "", TestContext.Current.CancellationToken).Fields);
    }

    [Fact]
    public void Mapping_PreservesTypesEmptyValuesNullNestedStructuresAndEscapedNames()
    {
        var json = MapJson(new() { SourcePath = "/id", TargetPath = "/order/id" },
            new() { SourcePath = "/amount", TargetPath = "/amount" }, new() { SourcePath = "/active", TargetPath = "/active" },
            new() { SourcePath = "/blank", TargetPath = "/blank" }, new() { SourcePath = "/nil", TargetPath = "/nil" },
            new() { SourcePath = "/items", TargetPath = "/items" }, new() { SourcePath = "/a~1b/~0name", TargetPath = "/out~1name" });
        var output = JsonNode.Parse(ParsedDataMapping.Map(json, """[{"id":"00123","amount":12.5,"active":true,"blank":"","nil":null,"items":[{"sku":"x"}],"a/b":{"~name":"exact"}}]""", cancellationToken: TestContext.Current.CancellationToken))![0]!;
        Assert.Equal("00123", output["order"]!["id"]!.GetValue<string>());
        Assert.Equal(12.5m, output["amount"]!.GetValue<decimal>());
        Assert.True(output["active"]!.GetValue<bool>());
        Assert.Equal("", output["blank"]!.GetValue<string>());
        Assert.True(output.AsObject().ContainsKey("nil"));
        Assert.Null(output["nil"]);
        Assert.Equal("x", output["items"]![0]!["sku"]!.GetValue<string>());
        Assert.Equal("exact", output["out/name"]!.GetValue<string>());
    }

    [Fact]
    public void MissingValues_AreExplicitAndDifferentFromPresentNull()
    {
        var fields = new ParsedDataFieldMap[] { new() { SourcePath = "/absent", TargetPath = "/value" } };
        Assert.Contains("record 1", Assert.Throws<ArgumentException>(() => ParsedDataMapping.Map(MapJson(fields), "{}", cancellationToken: TestContext.Current.CancellationToken)).Message);
        fields[0].Missing = "Omit";
        Assert.Equal("[{}]", ParsedDataMapping.Map(MapJson(fields), "{}", cancellationToken: TestContext.Current.CancellationToken));
        fields[0].Missing = "Null";
        Assert.Equal("[{\"value\":null}]", ParsedDataMapping.Map(MapJson(fields), "{}", cancellationToken: TestContext.Current.CancellationToken));
        fields[0].Missing = "Error";
        Assert.Equal("[{\"value\":null}]", ParsedDataMapping.Map(MapJson(fields), "{\"absent\":null}", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void ObjectOnNull_IsOptInAndHonorsChildScopesAndMissingPolicies()
    {
        var field = new ParsedDataFieldMap
        {
            Kind = "Object", SourcePath = "/details", TargetPath = "/out",
            Fields =
            [
                new() { Kind = "Constant", TargetPath = "/blank", ConstantJson = "\"\"" },
                new() { SourceScope = "Parent", SourcePath = "/id", TargetPath = "/id" },
                new() { SourcePath = "/absent", TargetPath = "/optional", Missing = "Null" },
                new() { SourcePath = "/absent", TargetPath = "/omitted", Missing = "Omit" }
            ]
        };
        var legacy = MapJson(field);
        Assert.DoesNotContain("emitObjectOnNull", legacy, StringComparison.Ordinal);
        Assert.Equal("[{\"out\":null}]", ParsedDataMapping.Map(legacy, "{\"id\":7,\"details\":null}", cancellationToken: TestContext.Current.CancellationToken));
        field.EmitObjectOnNull = true;
        var mapping = MapJson(field);
        Assert.True(ParsedDataMapping.ReadMap(mapping).Fields[0].EmitObjectOnNull);
        Assert.Equal("[{\"out\":{\"blank\":\"\",\"id\":7,\"optional\":null}}]", ParsedDataMapping.Map(mapping, "{\"id\":7,\"details\":null}", cancellationToken: TestContext.Current.CancellationToken));
        field.Missing = "Omit";
        Assert.Equal("[{}]", ParsedDataMapping.Map(MapJson(field), "{\"id\":7}", cancellationToken: TestContext.Current.CancellationToken));
        field.Missing = "Null";
        Assert.Equal("[{\"out\":{\"blank\":\"\",\"id\":7,\"optional\":null}}]", ParsedDataMapping.Map(MapJson(field), "{\"id\":7}", cancellationToken: TestContext.Current.CancellationToken));
        field.Fields.Add(new() { SourcePath = "/required", TargetPath = "/required" });
        Assert.Throws<ArgumentException>(() => ParsedDataMapping.Map(MapJson(field), "{\"id\":7,\"details\":null}", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void RecordSelection_MapsArraysObjectsScalarsNullAndConstants()
    {
        var map = new ParsedDataMap { RecordPath = "/data/rows", Fields = [new() { SourcePath = "", TargetPath = "/value" }, new() { Kind = "Constant", TargetPath = "/tag", ConstantJson = "true" }] };
        var json = JsonSerializer.Serialize(map, ParsedDataMapping.JsonOptions);
        Assert.Equal("[{\"value\":1,\"tag\":true},{\"value\":null,\"tag\":true}]", ParsedDataMapping.Map(json, "{\"data\":{\"rows\":[1,null]}}", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal("[]", ParsedDataMapping.Map(json, "{\"data\":{\"rows\":[]}}", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("not found", Assert.Throws<ArgumentException>(() => ParsedDataMapping.Map(json, "{}", cancellationToken: TestContext.Current.CancellationToken)).Message);
        Assert.Equal("[{\"text\":\"plain parsed text\"}]", ParsedDataMapping.Map(MapJson(new ParsedDataFieldMap { TargetPath = "/text" }), "plain parsed text", "Text", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void XmlNormalization_UsesExpandedNamesAttributesAndRepeatedRecords()
    {
        const string xml = "<x:Orders xmlns:x='urn:orders'><x:Order id='1'><x:Amount>12</x:Amount></x:Order><x:Order id='2'><x:Amount>20</x:Amount></x:Order></x:Orders>";
        var path = "/{urn:orders}Orders/{urn:orders}Order";
        var inspection = ParsedDataMapping.Inspect(xml, "Auto", path, TestContext.Current.CancellationToken);
        Assert.Equal(2, inspection.RecordCount);
        Assert.Contains("/@id", inspection.Fields);
        Assert.Contains("/{urn:orders}Amount", inspection.Fields);
        var map = new ParsedDataMap { RecordPath = path, Fields = [new() { SourcePath = "/@id", TargetPath = "/id" }, new() { SourcePath = "/{urn:orders}Amount", TargetPath = "/amount" }] };
        var json = JsonSerializer.Serialize(map, ParsedDataMapping.JsonOptions);
        var result = ParsedDataMapping.Map(json, xml, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("[{\"id\":\"1\",\"amount\":\"12\"},{\"id\":\"2\",\"amount\":\"20\"}]", result);
        Assert.Equal(result, ParsedDataMapping.Map(json, inspection.ParsedData, "Json", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal("\"x\"", ParsedDataMapping.Normalize("<r xmlns='u'>x</r>")!["{u}r"]!.ToJsonString());
        Assert.Equal("  ", ParsedDataMapping.Normalize("<r>  </r>")!["r"]!.GetValue<string>());
        Assert.Equal("  ", ParsedDataMapping.Normalize("<r id='x'>  </r>")!["r"]!["#text"]!.GetValue<string>());
        Assert.Contains("DTD", Assert.Throws<ArgumentException>(() => ParsedDataMapping.Normalize("<!DOCTYPE x SYSTEM 'file:///not-read'><x/>" )).Message);
    }

    [Theory]
    [InlineData("/a", "/a")]
    [InlineData("/a", "/a/b")]
    [InlineData("/a/b", "/a")]
    public void InvalidMappings_RejectOverlappingTargets(string first, string second)
        => Assert.Contains("overlapping", Assert.Throws<ArgumentException>(() => ParsedDataMapping.ReadMap(MapJson(new() { TargetPath = first }, new() { TargetPath = second }))).Message);

    [Theory]
    [InlineData("{\"version\":2}")]
    [InlineData("{\"fields\":null}")]
    [InlineData("{\"fields\":[null]}")]
    [InlineData("{\"unknown\":true}")]
    [InlineData("{\"fields\":[{\"targetPath\":\"bad\"}]}")]
    [InlineData("{\"fields\":[{\"targetPath\":\"/a~2b\"}]}")]
    [InlineData("{\"fields\":[{\"targetPath\":\"/a\",\"missing\":\"Ignore\"}]}")]
    [InlineData("{\"fields\":[{\"targetPath\":\"/a\",\"kind\":\"Function\"}]}")]
    [InlineData("{\"fields\":[{\"targetPath\":\"/a\",\"kind\":\"Constant\",\"constantJson\":\"bad\"}]}")]
    public void InvalidDefinitions_AreRejected(string json) => Assert.Throws<ArgumentException>(() => ParsedDataMapping.ReadMap(json));

    [Fact]
    public void LimitsAndCancellation_AreEnforcedWithoutTruncation()
    {
        Assert.Throws<ArgumentException>(() => ParsedDataMapping.Normalize(new string('x', 1_000_001), "Text"));
        var sample = new JsonObject();
        for (var index = 0; index < 256; index++) sample[index.ToString()] = index;
        Assert.Throws<ArgumentException>(() => ParsedDataMapping.Inspect(sample.ToJsonString(), "Json", "", TestContext.Current.CancellationToken));
        var fields = Enumerable.Range(0, 257).Select(index => new ParsedDataFieldMap { TargetPath = "/v" + index }).ToArray();
        Assert.Throws<ArgumentException>(() => ParsedDataMapping.ReadMap(MapJson(fields)));
        using var cts = new CancellationTokenSource(); cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => ParsedDataMapping.Map(MapJson(new ParsedDataFieldMap { TargetPath = "/v" }), "{}", cancellationToken: cts.Token));
        var large = JsonSerializer.Serialize(new string('x', 900_000));
        Assert.Throws<ArgumentException>(() => ParsedDataMapping.Map(MapJson(Enumerable.Range(0, 5).Select(index => new ParsedDataFieldMap { TargetPath = "/v" + index }).ToArray()), large, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void OutputSize_AcceptsExactlyTheLimitAndRejectsLargerResults()
    {
        var mapping = MapJson(new[] { "aaa", "b", "c", "d", "e" }.Select(name => new ParsedDataFieldMap { SourcePath = "/v", TargetPath = "/" + name }).ToArray());
        var input = new JsonObject { ["v"] = new string('x', 799_992) };
        Assert.Equal(4_000_000, ParsedDataMapping.Map(mapping, input.ToJsonString(), cancellationToken: TestContext.Current.CancellationToken).Length);
        input["v"] = new string('x', 799_993);
        Assert.Throws<ArgumentException>(() => ParsedDataMapping.Map(mapping, input.ToJsonString(), cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task FlatFileParser_MapsAllPayloadsWithoutASecondSource()
    {
        var parser = new Mulse.CompatibilityPack.FlatFileParseModule();
        var parsed = await parser.ParseAsync(Context, new([Payload("Id,Amount\n001,12"), Payload("Id,Amount\n002,20")]), new(), TestContext.Current.CancellationToken);
        var mapping = new ParsedDataMap { RecordPath = "/records", Fields = [new() { SourcePath = "/Id", TargetPath = "/Identifier" }] };
        var step = new ModuleStepDefinition { Settings = new() { ["mappingJson"] = JsonSerializer.Serialize(mapping, ParsedDataMapping.JsonOptions) } };
        var result = await new ParsedDataMapAugmentModule().AugmentAsync(Context, parsed, step, TestContext.Current.CancellationToken);
        Assert.Equal(2, result.Count);
        Assert.Equal("001", JsonNode.Parse(result.Payloads[0].GetText())![0]!["Identifier"]!.GetValue<string>());
        Assert.Equal("002", JsonNode.Parse(result.Payloads[1].GetText())![0]!["Identifier"]!.GetValue<string>());
    }

    internal static IModuleInvoker TransformInvoker() => new ModuleInvoker(new ServiceCollection()
        .AddSingleton<IModuleCatalog>(new FakeExecutableModuleCatalog()
            .AddTransform(new ConcatTransformModule()).AddTransform(new MultiplyTransformModule()).AddTransform(new UpperCaseTransformModule())
            .AddTransform(new StringReplaceTransformModule()).AddTransform(new DateReformatTransformModule()).AddTransform(new DateValidTransformModule())
            .AddTransform(new LogicalTransformModule()).AddTransform(new ScalarStringMathTransformModule()).AddTransform(new RuntimeValueTransformModule()))
        .BuildServiceProvider());

    [Fact]
    public async Task Transforms_CombineOrderedFieldsAndTypedConstants_WithRuntimePreviewParity()
    {
        var mapping = MapJson(new ParsedDataFieldMap
        {
            Kind = "Transform", TargetPath = "/name", TransformModule = "concat-transform", TransformSettings = new() { ["separator"] = "-" },
            TransformInputs = [new() { SourcePath = "/first" }, new() { Kind = "Constant", ConstantJson = "\"fixed\"" }, new() { SourcePath = "/last" }]
        }, new ParsedDataFieldMap
        {
            Kind = "Transform", TargetPath = "/total", TransformModule = "multiply-transform",
            TransformInputs = [new() { SourcePath = "/amount" }, new() { Kind = "Constant", ConstantJson = "2" }]
        });
        const string input = """[{"first":"A","last":"B","amount":12.5},{"first":"C","last":"D","amount":3}]""";
        var invoker = TransformInvoker();
        var preview = await ParsedDataMapping.MapAsync(mapping, input, moduleInvoker: invoker, cancellationToken: TestContext.Current.CancellationToken, context: Context);
        var unrelated = Payload("{}", "other");
        var runtime = await new ParsedDataMapAugmentModule(invoker).AugmentAsync(Context, new([Payload(input), unrelated]), new() { Settings = new() { ["mappingJson"] = mapping, ["sourceId"] = "sheet" } }, TestContext.Current.CancellationToken);
        Assert.Equal("""[{"name":"A-fixed-B","total":25.0},{"name":"C-fixed-D","total":6}]""", preview);
        Assert.Equal(preview, runtime.Payloads[0].GetText());
        Assert.Equal("kept", runtime.Payloads[0].Metadata["correlationId"]);
        Assert.Same(unrelated, runtime.Payloads[1]);
        Assert.Throws<InvalidOperationException>(() => ParsedDataMapping.Map(mapping, input, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task FormulaTreesAndCustomFunctionsExecuteThroughSharedMappingAndTransformModules()
    {
        var map = new ParsedDataMap
        {
            Fields =
            [
                new()
                {
                    Kind = "Formula", TargetPath = "/display",
                    Formula = new()
                    {
                        Kind = "Function", Function = "StringConcat",
                        Arguments =
                        [
                            new() { Kind = "Source", SourcePath = "/first" },
                            new() { Kind = "Constant", Constant = "-" },
                            new() { Kind = "Function", Function = "StringUpperCase", Arguments = [new() { Kind = "Source", SourcePath = "/last" }] }
                        ]
                    }
                },
                new()
                {
                    Kind = "Formula", TargetPath = "/custom",
                    Formula = new() { Kind = "Custom", Name = "Prefix", Arguments = [new() { Kind = "Source", SourcePath = "/last" }] }
                },
                new()
                {
                    Kind = "Formula", TargetPath = "/exists",
                    Formula = new() { Kind = "Function", Function = "LogicalExistence", Arguments = [new() { Kind = "Source", SourcePath = "/nil" }] }
                },
                new()
                {
                    Kind = "Formula", TargetPath = "/missingExists",
                    Formula = new() { Kind = "Function", Function = "LogicalExistence", Arguments = [new() { Kind = "Source", SourcePath = "/missing" }] }
                },
                new()
                {
                    Kind = "Formula", TargetPath = "/count",
                    Formula = new() { Kind = "Function", Function = "RecordCount", Arguments = [new() { Kind = "Source", SourcePath = "/items" }] }
                },
                new()
                {
                    Kind = "Formula", TargetPath = "/flow",
                    Formula = new() { Kind = "Function", Function = "FlowId" }
                },
                new()
                {
                    Kind = "Formula", TargetPath = "/date",
                    Formula = new() { Kind = "Function", Function = "DateNow", Arguments = [new() { Kind = "Constant", Constant = "'fixed'" }] }
                },
                new()
                {
                    Kind = "Formula", TargetPath = "/repeated",
                    Formula = new() { Kind = "Custom", Name = "Repeat", Arguments = [new() { Kind = "Function", Function = "NewGuid" }] }
                }
            ],
            CustomFunctions =
            [
                new()
                {
                    Name = "Prefix", Parameters = [new() { Name = "value" }],
                    Body = new()
                    {
                        Kind = "Function", Function = "StringConcat",
                        Arguments = [new() { Kind = "Constant", Constant = "item:" }, new() { Kind = "Function", Function = "StringUpperCase", Arguments = [new() { Kind = "Parameter", Name = "value" }] }]
                    }
                },
                new()
                {
                    Name = "Repeat", Parameters = [new() { Name = "value" }],
                    Body = new()
                    {
                        Kind = "Function", Function = "StringConcat",
                        Arguments = [new() { Kind = "Parameter", Name = "value" }, new() { Kind = "Constant", Constant = "|" }, new() { Kind = "Parameter", Name = "value" }]
                    }
                }
            ]
        };
        var json = JsonSerializer.Serialize(map, ParsedDataMapping.JsonOptions);
        var result = await ParsedDataMapping.MapAsync(json, "{\"first\":\"ab\",\"last\":\"cd\",\"nil\":null,\"items\":[1,2,3]}",
            moduleInvoker: TransformInvoker(), cancellationToken: TestContext.Current.CancellationToken, context: Context);

        var output = JsonNode.Parse(result)![0]!.AsObject();
        Assert.Equal("ab-CD", output["display"]!.GetValue<string>());
        Assert.Equal("item:CD", output["custom"]!.GetValue<string>());
        Assert.Equal("true", output["exists"]!.GetValue<string>());
        Assert.Equal("false", output["missingExists"]!.GetValue<string>());
        Assert.Equal("3", output["count"]!.GetValue<string>());
        Assert.Equal("mapping", output["flow"]!.GetValue<string>());
        Assert.Equal("fixed", output["date"]!.GetValue<string>());
        var repeated = output["repeated"]!.GetValue<string>().Split('|');
        Assert.Equal(2, repeated.Length);
        Assert.NotEqual(repeated[0], repeated[1]);
        Assert.Contains("scalar-string-math-transform", ParsedDataMapping.TransformModules(ParsedDataMapping.ReadMap(json)));
        Assert.Contains("runtime-value-transform", ParsedDataMapping.TransformModules(ParsedDataMapping.ReadMap(json)));
        Assert.Throws<InvalidOperationException>(() => ParsedDataMapping.Map(json, "{}", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RecordPositionIndexValueAndCumulativeFunctionsUseNestedRepeatScopes()
    {
        var map = new ParsedDataMap
        {
            Fields =
            [
                new()
                {
                    Kind = "Array", SourcePath = "/items", TargetPath = "/rows",
                    Fields = [new() { Kind = "Formula", TargetPath = "/position", Formula = new() { Kind = "Function", Function = "RecordPosition", Arguments = [new() { Kind = "Source", SourcePath = "/items" }] } }]
                },
                new() { Kind = "Formula", TargetPath = "/count", Formula = new() { Kind = "Function", Function = "RecordCount", Arguments = [new() { Kind = "Source", SourcePath = "/items" }] } },
                new() { Kind = "Formula", TargetPath = "/sum", Formula = new() { Kind = "Function", Function = "CumulativeSum", Arguments = [new() { Kind = "Source", SourcePath = "/numbers" }] } },
                new() { Kind = "Formula", TargetPath = "/average", Formula = new() { Kind = "Function", Function = "CumulativeAverage", Arguments = [new() { Kind = "Source", SourcePath = "/numbers" }] } },
                new() { Kind = "Formula", TargetPath = "/minimum", Formula = new() { Kind = "Function", Function = "CumulativeMin", Arguments = [new() { Kind = "Source", SourcePath = "/numbers" }] } },
                new() { Kind = "Formula", TargetPath = "/maximum", Formula = new() { Kind = "Function", Function = "CumulativeMax", Arguments = [new() { Kind = "Source", SourcePath = "/numbers" }] } },
                new() { Kind = "Formula", TargetPath = "/invalidSum", Formula = new() { Kind = "Function", Function = "CumulativeSum", Arguments = [new() { Kind = "Source", SourcePath = "/invalid" }] } },
                new() { Kind = "Formula", TargetPath = "/missingSum", Formula = new() { Kind = "Function", Function = "CumulativeSum", Arguments = [new() { Kind = "Source", SourcePath = "/missing" }] } },
                new() { Kind = "Formula", TargetPath = "/joined", Formula = new() { Kind = "Function", Function = "CumulativeConcat", Arguments = [new() { Kind = "Source", SourcePath = "/words" }] } },
                new() { Kind = "Formula", TargetPath = "/fold", Formula = new() { Kind = "Function", Function = "CumulativeSum", Arguments = [new() { Kind = "Source", SourcePath = "/items" }, new() { Kind = "Source", SourcePath = "/amount" }] } },
                new() { Kind = "Formula", TargetPath = "/conditionalFold", Formula = new() { Kind = "Function", Function = "CumulativeSum", Arguments =
                    [new() { Kind = "Source", SourcePath = "/items" }, new() { Kind = "Function", Function = "LogicalGt", Arguments = [new() { Kind = "Source", SourcePath = "/amount" }, new() { Kind = "Constant", Constant = "1" }] }, new() { Kind = "Source", SourcePath = "/amount" }] } },
                new() { Kind = "Formula", TargetPath = "/numericConditionFold", Formula = new() { Kind = "Function", Function = "CumulativeSum", Arguments =
                    [new() { Kind = "Source", SourcePath = "/items" }, new() { Kind = "Constant", Constant = "1" }, new() { Kind = "Source", SourcePath = "/amount" }] } },
                new() { Kind = "Formula", TargetPath = "/indexed", Formula = new() { Kind = "Function", Function = "IndexValue", Arguments =
                    [new() { Kind = "Source", SourcePath = "/items/name" }, new() { Kind = "Source", SourcePath = "/items" }, new() { Kind = "Constant", Constant = "2" }] } }
            ]
        };
        var json = JsonSerializer.Serialize(map, ParsedDataMapping.JsonOptions);
        var input = "{\"numbers\":[1,2,3],\"invalid\":[2,\"x\"],\"words\":[\"a\",\"b\",\"c\"],\"items\":[{\"name\":\"first\",\"amount\":1},{\"name\":\"second\",\"amount\":2}]}";
        var result = await ParsedDataMapping.MapAsync(json, input, cancellationToken: TestContext.Current.CancellationToken, moduleInvoker: TransformInvoker(), context: Context);
        var output = JsonNode.Parse(result)![0]!;
        Assert.Equal("1", output["rows"]![0]!["position"]!.GetValue<string>());
        Assert.Equal("2", output["rows"]![1]!["position"]!.GetValue<string>());
        Assert.Equal("6", output["sum"]!.GetValue<string>());
        Assert.Equal("2", output["count"]!.GetValue<string>());
        Assert.Equal("2", output["average"]!.GetValue<string>());
        Assert.Equal("1", output["minimum"]!.GetValue<string>());
        Assert.Equal("3", output["maximum"]!.GetValue<string>());
        Assert.Equal(string.Empty, output["invalidSum"]!.GetValue<string>());
        Assert.Equal("0", output["missingSum"]!.GetValue<string>());
        Assert.Equal("abc", output["joined"]!.GetValue<string>());
        Assert.Equal("3", output["fold"]!.GetValue<string>());
        Assert.Equal("2", output["conditionalFold"]!.GetValue<string>());
        Assert.Equal("0", output["numericConditionFold"]!.GetValue<string>());
        Assert.Equal("second", output["indexed"]!.GetValue<string>());
    }

    [Fact]
    public async Task FormulaRepeatFunctionsPreserveNestedStructuredXmlScope()
    {
        var rootGroupPath = "xml:/{urn}root/{urn}group";
        var itemPath = "xml:/{urn}item";
        var map = new ParsedDataMap
        {
            Fields =
            [
                new()
                {
                    Kind = "Array", SourcePath = rootGroupPath, TargetPath = "/groups",
                    Fields =
                    [
                        new()
                        {
                            Kind = "Array", SourcePath = itemPath, TargetPath = "/items",
                            Fields =
                            [
                                new() { Kind = "Formula", TargetPath = "/position", Formula = new() { Kind = "Function", Function = "RecordPosition", Arguments = [new() { Kind = "Source", SourcePath = itemPath }] } },
                                new() { Kind = "Formula", TargetPath = "/groupPosition", Formula = new() { Kind = "Function", Function = "RecordPosition", Arguments = [new() { Kind = "Source", SourcePath = rootGroupPath }] } },
                                new() { Kind = "Formula", TargetPath = "/customPosition", Formula = new() { Kind = "Custom", Name = "PositionOf", Arguments = [new() { Kind = "Source", SourcePath = itemPath }] } }
                            ]
                        }
                    ]
                },
                new() { Kind = "Formula", TargetPath = "/sum", Formula = new() { Kind = "Function", Function = "CumulativeSum", Arguments = [new() { Kind = "Source", SourcePath = "xml:/{urn}root/{urn}group/{urn}item" }] } },
                new() { Kind = "Formula", TargetPath = "/joined", Formula = new() { Kind = "Function", Function = "CumulativeConcat", Arguments = [new() { Kind = "Source", SourcePath = "xml:/{urn}root/{urn}group/{urn}item" }] } },
                new() { Kind = "Formula", TargetPath = "/groupValue", Formula = new() { Kind = "Source", SourcePath = rootGroupPath } },
                new() { Kind = "Formula", TargetPath = "/selected", Formula = new() { Kind = "Function", Function = "IndexValue", Arguments =
                    [new() { Kind = "Source", SourcePath = "xml:/{urn}root/{urn}group/{urn}item/text()" }, new() { Kind = "Source", SourcePath = rootGroupPath }, new() { Kind = "Constant", Constant = "2" }, new() { Kind = "Source", SourcePath = "xml:/{urn}root/{urn}group/{urn}item" }, new() { Kind = "Constant", Constant = "1" }] } },
                new() { Kind = "Formula", TargetPath = "/selectedElement", Formula = new() { Kind = "Function", Function = "IndexValue", Arguments =
                    [new() { Kind = "Source", SourcePath = "xml:/{urn}root/{urn}group/{urn}item" }, new() { Kind = "Source", SourcePath = rootGroupPath }, new() { Kind = "Constant", Constant = "2" }, new() { Kind = "Source", SourcePath = "xml:/{urn}root/{urn}group/{urn}item" }, new() { Kind = "Constant", Constant = "1" }] } }
            ],
            CustomFunctions =
            [new() { Name = "PositionOf", Parameters = [new() { Name = "record" }], Body = new() { Kind = "Function", Function = "RecordPosition", Arguments = [new() { Kind = "Parameter", Name = "record" }] } }]
        };
        const string input = """{"kind":"document","version":1,"children":[{"kind":"element","name":"{urn}root","attributes":[],"children":[{"kind":"element","name":"{urn}group","attributes":[],"children":[{"kind":"element","name":"{urn}item","attributes":[],"children":[{"kind":"text","value":"1"}]},{"kind":"element","name":"{urn}item","attributes":[],"children":[{"kind":"text","value":"2"}]}]},{"kind":"element","name":"{urn}group","attributes":[],"children":[{"kind":"element","name":"{urn}item","attributes":[],"children":[{"kind":"text","value":"3"}]}]}]}]}""";
        var result = await ParsedDataMapping.MapAsync(JsonSerializer.Serialize(map, ParsedDataMapping.JsonOptions), input, "Json",
            TestContext.Current.CancellationToken, TransformInvoker(), Context);
        var output = JsonNode.Parse(result)![0]!;
        Assert.Equal("1", output["groups"]![0]!["items"]![0]!["position"]!.GetValue<string>());
        Assert.Equal("2", output["groups"]![0]!["items"]![1]!["position"]!.GetValue<string>());
        Assert.Equal("1", output["groups"]![0]!["items"]![1]!["groupPosition"]!.GetValue<string>());
        Assert.Equal("2", output["groups"]![1]!["items"]![0]!["groupPosition"]!.GetValue<string>());
        Assert.Equal("2", output["groups"]![0]!["items"]![1]!["customPosition"]!.GetValue<string>());
        Assert.Equal("6", output["sum"]!.GetValue<string>());
        Assert.Equal("123", output["joined"]!.GetValue<string>());
        Assert.Equal("12", output["groupValue"]!.GetValue<string>());
        Assert.Equal("3", output["selected"]!.GetValue<string>());
        Assert.Equal("3", output["selectedElement"]!.GetValue<string>());
    }

    [Fact]
    public async Task FormulaExpansionIsBoundedAndCancellationIsObserved()
    {
        var functions = new List<ParsedDataFormulaFunction>
        {
            new() { Name = "F0", Body = new() { Kind = "Constant", Constant = "x" } }
        };
        for (var index = 1; index <= 10; index++)
        {
            var previous = $"F{index - 1}";
            functions.Add(new()
            {
                Name = $"F{index}",
                Body = new() { Kind = "Function", Function = "StringConcat", Arguments = [new() { Kind = "Custom", Name = previous }, new() { Kind = "Custom", Name = previous }] }
            });
        }
        var expansionMap = JsonSerializer.Serialize(new ParsedDataMap
        {
            CustomFunctions = functions,
            Fields = [new() { Kind = "Formula", TargetPath = "/value", Formula = new() { Kind = "Custom", Name = "F10" } }]
        }, ParsedDataMapping.JsonOptions);
        var expansion = await Assert.ThrowsAsync<ArgumentException>(() => ParsedDataMapping.MapAsync(expansionMap, "{}", cancellationToken: TestContext.Current.CancellationToken,
            moduleInvoker: TransformInvoker(), context: Context));
        Assert.Contains("Formula expansion exceeds", expansion.Message);

        var malformed = MapJson(new ParsedDataFieldMap { Kind = "Formula", TargetPath = "/value", Formula = new() { Kind = "Function", Function = "MathAdd", Arguments = [new() { Kind = "Constant", Constant = "1" }] } });
        Assert.Contains("unsupported function", Assert.Throws<ArgumentException>(() => ParsedDataMapping.ReadMap(malformed)).Message);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        linked.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await ParsedDataMapping.MapAsync(expansionMap, "{}", cancellationToken: linked.Token,
            moduleInvoker: TransformInvoker(), context: Context));
    }

    [Fact]
    public async Task FormulaTreesReadStructuredXmlSelectorsThroughTheSharedRuntime()
    {
        var map = new ParsedDataMap
        {
            Fields = [new() { Kind = "Formula", TargetPath = "/text", Formula = new() { Kind = "Source", SourcePath = "xml:/{urn}root/text()" } }]
        };
        var data = "{\"kind\":\"document\",\"version\":1,\"children\":[{\"kind\":\"element\",\"name\":\"{urn}root\",\"attributes\":[],\"children\":[{\"kind\":\"text\",\"value\":\"Ada\"}]}]}";
        var json = JsonSerializer.Serialize(map, ParsedDataMapping.JsonOptions);
        var result = await ParsedDataMapping.MapAsync(json, data, "Json", TestContext.Current.CancellationToken, TransformInvoker(), Context);
        Assert.Equal("[{\"text\":\"Ada\"}]", result);
    }

    [Fact]
    public async Task FormulaSourcesRespectCurrentParentAndRootScopesInsideRepeatedMappings()
    {
        var map = new ParsedDataMap
        {
            Fields =
            [
                new()
                {
                    Kind = "Array", SourcePath = "/groups", TargetPath = "/groups",
                    Fields =
                    [
                        new()
                        {
                            Kind = "Array", SourcePath = "/items", TargetPath = "/items",
                            Fields =
                            [
                                new() { Kind = "Formula", Formula = new() { Kind = "Source", SourcePath = "/name" }, TargetPath = "/name" },
                                new() { Kind = "Formula", SourceScope = "Parent", Formula = new() { Kind = "Source", SourcePath = "/group" }, TargetPath = "/parentGroup" },
                                new() { Kind = "Formula", SourceScope = "Root", Formula = new() { Kind = "Source", SourcePath = "/department" }, TargetPath = "/rootDepartment" }
                            ]
                        }
                    ]
                }
            ]
        };
        var json = JsonSerializer.Serialize(map, ParsedDataMapping.JsonOptions);
        var result = await ParsedDataMapping.MapAsync(json, "[{\"department\":\"D\",\"groups\":[{\"group\":\"G\",\"items\":[{\"name\":\"one\"},{\"name\":\"two\"}]}]}]",
            moduleInvoker: TransformInvoker(), cancellationToken: TestContext.Current.CancellationToken, context: Context);
        Assert.Equal("[{\"groups\":[{\"items\":[{\"name\":\"one\",\"parentGroup\":\"G\",\"rootDepartment\":\"D\"},{\"name\":\"two\",\"parentGroup\":\"G\",\"rootDepartment\":\"D\"}]}]}]", result);
    }

    [Fact]
    public async Task AnyRecordWorksInTheGenericJsonMappingPath()
    {
        var mapping = MapJson(new ParsedDataFieldMap
        {
            Kind = "Formula",
            TargetPath = "/hasExactlyOnePositive",
            Formula = new()
            {
                Kind = "Function",
                Function = "AnyRecord",
                Arguments =
                [
                    new() { Kind = "Source", SourcePath = "/settings" },
                    new()
                    {
                        Kind = "Function", Function = "LogicalGt",
                        Arguments = [new() { Kind = "Source", SourcePath = "/qty" }, new() { Kind = "Constant", Constant = "0" }]
                    }
                ]
            }
        });
        var token = TestContext.Current.CancellationToken;
        var invoker = TransformInvoker();
        Assert.Equal("[{\"hasExactlyOnePositive\":\"false\"}]", await ParsedDataMapping.MapAsync(mapping,
            "{\"settings\":[{\"qty\":\"0\"}]}", cancellationToken: token, moduleInvoker: invoker, context: Context));
        Assert.Equal("[{\"hasExactlyOnePositive\":\"true\"}]", await ParsedDataMapping.MapAsync(mapping,
            "{\"settings\":[{\"qty\":\"0\"},{\"qty\":\"5\"}]}", cancellationToken: token, moduleInvoker: invoker, context: Context));
        var failure = await Assert.ThrowsAsync<ArgumentException>(() => ParsedDataMapping.MapAsync(mapping,
            "{\"settings\":[{\"qty\":\"1\"},{\"qty\":\"2\"}]}", cancellationToken: token, moduleInvoker: invoker, context: Context));
        Assert.Contains("more than one", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FormulaMapsRejectStubsCyclesAndRecordPositionOutsideARepeat()
    {
        var stub = new ParsedDataMap
        {
            Fields = [new() { Kind = "Formula", TargetPath = "/value", Formula = new() { Kind = "Custom", Name = "Pending" } }],
            CustomFunctions = [new() { Name = "Pending" }]
        };
        var stubJson = JsonSerializer.Serialize(stub, ParsedDataMapping.JsonOptions);
        Assert.Contains("unimplemented stub", Assert.Throws<ArgumentException>(() => ParsedDataMapping.MapAsync(stubJson, "{}", moduleInvoker: TransformInvoker(),
            cancellationToken: TestContext.Current.CancellationToken, context: Context).GetAwaiter().GetResult()).Message);

        var cycle = new ParsedDataMap
        {
            Fields = [new() { Kind = "Formula", TargetPath = "/value", Formula = new() { Kind = "Custom", Name = "A" } }],
            CustomFunctions =
            [
                new() { Name = "A", Body = new() { Kind = "Custom", Name = "B" } },
                new() { Name = "B", Body = new() { Kind = "Custom", Name = "A" } }
            ]
        };
        Assert.Contains("recursive cycle", Assert.Throws<ArgumentException>(() => ParsedDataMapping.ReadMap(JsonSerializer.Serialize(cycle, ParsedDataMapping.JsonOptions))).Message);

        var outsideRepeat = MapJson(new ParsedDataFieldMap
        {
            Kind = "Formula", TargetPath = "/value",
            Formula = new() { Kind = "Function", Function = "RecordPosition", Arguments = [new() { Kind = "Source", SourcePath = "/items" }] }
        });
        var error = await Assert.ThrowsAsync<ArgumentException>(() => ParsedDataMapping.MapAsync(outsideRepeat, "{}",
            cancellationToken: TestContext.Current.CancellationToken, moduleInvoker: TransformInvoker(), context: Context));
        Assert.Contains("not an enclosing repeat", error.Message);

        var numericGate = JsonSerializer.Serialize(new ParsedDataMap
        {
            Fields = [new() { Kind = "Formula", TargetPath = "/value", Formula = new() { Kind = "Source", SourcePath = "/name" },
                FormulaCondition = new() { Kind = "Constant", Constant = "1" }, Otherwise = "Null" }]
        }, ParsedDataMapping.JsonOptions);
        Assert.Equal("[{}]", await ParsedDataMapping.MapAsync(numericGate, "{\"name\":\"Ada\"}", cancellationToken: TestContext.Current.CancellationToken,
            moduleInvoker: TransformInvoker(), context: Context));

        var selfCount = JsonSerializer.Serialize(new ParsedDataMap
        {
            Fields = [new() { Kind = "Array", SourcePath = "/items", TargetPath = "/items", Fields =
                [new() { Kind = "Formula", TargetPath = "/count", Formula = new() { Kind = "Function", Function = "RecordCount", Arguments = [new() { Kind = "Source", SourcePath = "/items" }] } }] }]
        }, ParsedDataMapping.JsonOptions);
        var countError = await Assert.ThrowsAsync<ArgumentException>(() => ParsedDataMapping.MapAsync(selfCount, "{\"items\":[{}]}",
            cancellationToken: TestContext.Current.CancellationToken, moduleInvoker: TransformInvoker(), context: Context));
        Assert.Contains("count a different path", countError.Message);
    }

    [Fact]
    public async Task HostContainer_InjectsInvokerIntoParsedMap_AndExecutesCatalogTransforms()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddMulsePlatform(new ConfigurationBuilder().Build(), AppContext.BaseDirectory);
        services.AddSingleton<IHostEnvironment>(new FakeHostEnvironment());
        services.AddSingleton<IRuntimeConfigurationStore>(new FakeRuntimeConfigurationStore(new RuntimeMulseState()));
        await using var provider = services.BuildServiceProvider();
        var catalog = provider.GetRequiredService<IModuleCatalog>();
        await using var lease = await catalog.LeaseOrchestrationAugmentAsync("parsed-data-map-augment", TestContext.Current.CancellationToken);
        var mapping = MapJson(new ParsedDataFieldMap
        {
            Kind = "Transform", TargetPath = "/value", TransformModule = "uppercase-transform", TransformInputs = [new() { SourcePath = "/name" }]
        });
        var output = await lease.Module.AugmentAsync(Context, new([Payload("{\"name\":\"Ada\"}")]), new() { Settings = new() { ["mappingJson"] = mapping } }, TestContext.Current.CancellationToken);
        Assert.Equal("[{\"value\":\"ADA\"}]", Assert.Single(output.Payloads).GetText());
    }

    [Fact]
    public async Task TransformMissingInputs_ApplyMappingPolicy_WithoutInvokingOmittedMappings()
    {
        var field = new ParsedDataFieldMap
        {
            Kind = "Transform", TargetPath = "/value", TransformModule = "observed",
            TransformInputs = [new() { SourcePath = "/absent" }]
        };
        var calls = 0;
        var invoker = new ObservedInvoker((inputs, _) => { calls++; return Task.FromResult(inputs[0]); });
        Assert.Contains("record 1", (await Assert.ThrowsAsync<ArgumentException>(() => ParsedDataMapping.MapAsync(MapJson(field), "{}", moduleInvoker: invoker, cancellationToken: TestContext.Current.CancellationToken, context: Context))).Message);
        field.Missing = "Omit";
        Assert.Equal("[{}]", await ParsedDataMapping.MapAsync(MapJson(field), "{}", moduleInvoker: invoker, cancellationToken: TestContext.Current.CancellationToken, context: Context));
        Assert.Equal(0, calls);
        field.Missing = "Null";
        Assert.Equal("[{\"value\":null}]", await ParsedDataMapping.MapAsync(MapJson(field), "{}", moduleInvoker: invoker, cancellationToken: TestContext.Current.CancellationToken, context: Context));
        field.Missing = "Error";
        Assert.Equal("[{\"value\":null}]", await ParsedDataMapping.MapAsync(MapJson(field), "{\"absent\":null}", moduleInvoker: invoker, cancellationToken: TestContext.Current.CancellationToken, context: Context));
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData("\"transformModule\":\"\"")]
    [InlineData("\"transformInputs\":null")]
    [InlineData("\"transformInputs\":[null]")]
    [InlineData("\"transformInputs\":[{\"kind\":\"Transform\"}]")]
    [InlineData("\"transformInputs\":[{\"sourcePath\":\"bad\"}]")]
    [InlineData("\"transformInputs\":[{\"kind\":\"Constant\",\"constantJson\":null}]")]
    [InlineData("\"transformSettings\":null")]
    [InlineData("\"transformSettings\":{\"separator\":null}")]
    public void InvalidTransforms_AreRejected(string property)
    {
        var json = "{\"fields\":[{\"kind\":\"Transform\",\"targetPath\":\"/v\",\"transformModule\":\"concat-transform\"," + property + "}]}";
        Assert.Throws<ArgumentException>(() => ParsedDataMapping.ReadMap(json));
    }

    [Fact]
    public async Task Transforms_RespectCancellationFailuresSizeLimitsAndInputIsolation()
    {
        var field = new ParsedDataFieldMap
        {
            Kind = "Transform", TargetPath = "/changed", TransformModule = "observed", TransformInputs = [new()]
        };
        var mapping = MapJson(field, new() { SourcePath = "/value", TargetPath = "/original" });
        var invoker = new ObservedInvoker((inputs, _) =>
        {
            inputs[0]!["value"] = 2;
            return Task.FromResult(inputs[0]!["value"]);
        });
        Assert.Equal("[{\"changed\":2,\"original\":1}]", await ParsedDataMapping.MapAsync(mapping, "{\"value\":1}", moduleInvoker: invoker, cancellationToken: TestContext.Current.CancellationToken, context: Context));
        invoker = new ObservedInvoker((_, _) => throw new ArgumentException("transform failed"));
        Assert.Equal("transform failed", (await Assert.ThrowsAsync<ArgumentException>(() => ParsedDataMapping.MapAsync(mapping, "{}", moduleInvoker: invoker, cancellationToken: TestContext.Current.CancellationToken, context: Context))).Message);
        invoker = new ObservedInvoker((_, _) => Task.FromResult<JsonNode?>(JsonValue.Create(new string('x', 4_000_000))));
        Assert.Contains("4000000", (await Assert.ThrowsAsync<ArgumentException>(() => ParsedDataMapping.MapAsync(mapping, "{}", moduleInvoker: invoker, cancellationToken: TestContext.Current.CancellationToken, context: Context))).Message);
        using var cts = new CancellationTokenSource();
        invoker = new ObservedInvoker(async (_, token) => { cts.Cancel(); await Task.Delay(1, token); return null; });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ParsedDataMapping.MapAsync(mapping, "{}", cancellationToken: cts.Token, moduleInvoker: invoker, context: Context));
        field.TransformInputs = Enumerable.Range(0, 257).Select(_ => new ParsedDataTransformInput()).ToList();
        Assert.Throws<ArgumentException>(() => ParsedDataMapping.ReadMap(MapJson(field)));
    }

    private sealed class ObservedInvoker(Func<IReadOnlyList<JsonNode?>, CancellationToken, Task<JsonNode?>> invoke) : IModuleInvoker
    {
        public Task<JsonNode?> InvokeTransformAsync(string id, FlowExecutionContext context, IReadOnlyList<JsonNode?> inputs,
            IReadOnlyDictionary<string, string> settings, CancellationToken ct) => invoke(inputs, ct);
    }

    [Theory]
    [InlineData("primary")]
    [InlineData("")]
    [InlineData("removed")]
    public async Task FlowValidation_RejectsDanglingMapSources(string sourceId)
    {
        var catalog = FakeModuleCatalog.WithModules(("file-system-fetch", Mulse.Modules.Abstractions.ModuleKind.Fetch),
            ("json-parse", Mulse.Modules.Abstractions.ModuleKind.Parse), ("json-render", Mulse.Modules.Abstractions.ModuleKind.Render),
            ("logging-deliver", Mulse.Modules.Abstractions.ModuleKind.Deliver), ("parsed-data-map-augment", Mulse.Modules.Abstractions.ModuleKind.OrchestrationAugment));
        var store = new FakeRuntimeConfigurationStore(new RuntimeMulseState());
        var service = new FlowDefinitionService(store, catalog);
        var flow = new PipelineDefinition
        {
            Id = "mapped", Fetches = [new() { Id = "fetch", Fetch = new() { Module = "file-system-fetch" } }],
            Parses = [new() { Id = "primary", FetchNodeIds = ["fetch"], Parse = new() { Module = "json-parse" } }],
            Augments = [new() { Module = "parsed-data-map-augment", Settings = new() { ["sourceId"] = sourceId } }],
            Deliveries = [new() { Render = new() { Module = "json-render" }, Delivers = [new() { Deliver = new() { Module = "logging-deliver" } }] }]
        };
        if (sourceId == "removed")
        {
            var error = await Assert.ThrowsAsync<ArgumentException>(() => service.CreateAsync(flow, TestContext.Current.CancellationToken));
            Assert.Contains("missing source", error.Message);
            Assert.Empty(store.GetState().Pipelines);
        }
        else Assert.Equal("mapped", (await service.CreateAsync(flow, TestContext.Current.CancellationToken)).Id);
    }

    [Theory]
    [InlineData("xls")]
    [InlineData("xlsx")]
    public async Task Excel_ParseMapRender_RoundTripsRenamedTypedColumns(string format)
    {
        var workbookStep = new ModuleStepDefinition { Settings = new() { ["format"] = format, ["sheetName"] = "Orders" } };
        var input = new IntegrationBatch([Payload("""[{"Order.Id":"00123","Amount":12.5,"Active":true}]""")]);
        var workbook = await new ExcelRenderModule().RenderAsync(Context, input, workbookStep, TestContext.Current.CancellationToken);
        var parsed = await new ExcelParseModule().ParseAsync(Context, workbook, workbookStep, TestContext.Current.CancellationToken);
        var mapping = MapJson(new() { SourcePath = "/Order.Id", TargetPath = "/Id" }, new() { SourcePath = "/Amount", TargetPath = "/Total" }, new() { SourcePath = "/Active", TargetPath = "/Enabled" });
        var module = new ParsedDataMapAugmentModule();
        var step = new ModuleStepDefinition { Module = module.Descriptor.Id, Settings = new() { ["mappingJson"] = mapping, ["sourceId"] = "sheet" } };
        var unrelated = Payload("{\"other\":1}", "lookup");
        var result = await module.AugmentAsync(Context, new(parsed.Payloads.Append(unrelated).ToArray()), step, TestContext.Current.CancellationToken);
        Assert.Same(unrelated, result.Payloads[1]);
        Assert.Equal("kept", result.Payloads[0].Metadata["correlationId"]);
        Assert.Equal("sheet", result.Payloads[0].Metadata["sourceId"]);
        var mappedWorkbook = await new ExcelRenderModule().RenderAsync(Context, new([result.Payloads[0]]), workbookStep, TestContext.Current.CancellationToken);
        var final = await new ExcelParseModule().ParseAsync(Context, mappedWorkbook, workbookStep, TestContext.Current.CancellationToken);
        var row = JsonNode.Parse(final.Payloads[0].GetText())![0]!;
        Assert.Equal("00123", row["Id"]!.GetValue<string>());
        Assert.Equal(12.5, row["Total"]!.GetValue<double>());
        Assert.True(row["Enabled"]!.GetValue<bool>());
        Assert.Null(row["Order.Id"]);
    }
}
