using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using Mulse.CompatibilityPack;
using Mulse.Modules.Abstractions;
using Mulse.Modules.BuiltIn.Render;
using Mulse.Modules.Mapping;
using Mulse.Modules.Workflow;

namespace Service.Tests;

public sealed class MappingRuntimeGeneratedTests
{
    private static readonly FlowExecutionContext Context = new("generated", "test", DateTimeOffset.UnixEpoch);
    private static readonly JsonSerializerOptions WebOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task GeneratedJoins_MatchIndependentRelationalModelAndPreserveOrder()
    {
        var random = new Random(34193);
        var module = new MultiSourceJoinMapAugmentModule(new NoTransforms());
        for (var scenario = 0; scenario < 25; scenario++)
        {
            Row[] left = scenario == 24
                ? [new("L0", 1, false), new("L1", 1, false), new("L2", null, false), new("L3", null, true)]
                : Rows(random, scenario % 6, "L");
            Row[] right = scenario == 24
                ? [new("R0", 1, false), new("R1", 1, false), new("R2", null, false), new("R3", null, true)]
                : Rows(random, (scenario / 3) % 6, "R");
            foreach (var cross in new[] { false, true })
            foreach (var kind in new[] { "Inner", "Left", "Right", "Full" })
            foreach (var cardinality in new[] { "FanOut", "Nested" })
            {
                bool Matches(Row l, Row r) => cross || (l.Key is not null && r.Key is not null && l.Key == r.Key);
                var expected = new List<(string? Left, string[] Right)>();
                foreach (var l in left)
                {
                    var matches = right.Where(r => Matches(l, r)).Select(r => r.Label).ToArray();
                    if (matches.Length == 0 && kind is not ("Left" or "Full")) continue;
                    if (cardinality == "Nested") expected.Add((l.Label, matches));
                    else if (matches.Length == 0) expected.Add((l.Label, []));
                    else expected.AddRange(matches.Select(r => ((string?)l.Label, new[] { r })));
                }
                if (kind is "Right" or "Full")
                    expected.AddRange(right.Where(r => !left.Any(l => Matches(l, r))).Select(r => ((string?)null, new[] { r.Label })));

                var settings = new Dictionary<string, string>
                {
                    ["leftSourceId"] = "L", ["rightSourceId"] = "R", ["joinKind"] = kind,
                    ["resultCardinality"] = cardinality, ["nestedTargetPath"] = "items",
                    ["joinKeysJson"] = cross ? "[]" : "[{\"leftPath\":\"key\",\"rightPath\":\"key\"}]",
                    ["mappingJson"] = "[{\"sourceKind\":\"Left\",\"sourcePath\":\"label\",\"targetField\":\"left\"},{\"sourceKind\":\"Right\",\"sourcePath\":\"label\",\"targetField\":\"right\"}]"
                };
                var batch = new IntegrationBatch([JoinPayload("L", left), JoinPayload("R", right)]);
                var (result, diagnostics) = await module.AugmentWithDiagnosticsAsync(Context, batch, new ModuleStepDefinition { Settings = settings }, TestContext.Current.CancellationToken);
                var actual = result.Payloads.Select(p => JsonNode.Parse(p.GetText())!.AsObject()).ToArray();
                Assert.Equal(expected.Count, actual.Length);
                Assert.Equal(left.Sum(l => right.Count(r => Matches(l, r))), diagnostics.MatchedPairCount);
                Assert.Equal(left.Count(l => !right.Any(r => Matches(l, r))), diagnostics.UnmatchedLeftCount);
                Assert.Equal(right.Count(r => !left.Any(l => Matches(l, r))), diagnostics.UnmatchedRightCount);
                for (var i = 0; i < actual.Length; i++)
                {
                    Assert.Equal(expected[i].Left, actual[i]["left"]?.GetValue<string>());
                    string[] actualRight = cardinality == "Nested"
                        ? actual[i]["items"]!.AsArray().Select(item => item!["right"]!.GetValue<string>()).ToArray()
                        : actual[i]["right"] is null ? [] : new[] { actual[i]["right"]!.GetValue<string>() };
                    Assert.Equal(expected[i].Right, actualRight);
                }
            }
        }
    }

    [Fact]
    public void GeneratedPointers_PreserveValuesNullsMissingPoliciesAndRejectOverlaps()
    {
        var names = new[] { "simple", "a/b", "~name", "0", "space name" };
        foreach (var outer in names)
        foreach (var inner in names)
        {
            string Escape(string value) => value.Replace("~", "~0").Replace("/", "~1");
            var sourcePath = $"/{Escape(outer)}/{Escape(inner)}";
            var targetPath = $"/out/{Escape(outer)}/{Escape(inner)}";
            var field = new ParsedDataFieldMap { SourcePath = sourcePath, TargetPath = targetPath };
            var map = ParsedDataMappingTests.MapJson(field);
            foreach (var value in new JsonNode?[] { JsonValue.Create("value<&"), JsonValue.Create(17), null })
            {
                var input = new JsonObject { [outer] = new JsonObject { [inner] = value?.DeepClone() } };
                var output = JsonNode.Parse(ParsedDataMapping.Map(map, input.ToJsonString(), cancellationToken: TestContext.Current.CancellationToken))![0]!["out"]![outer]!.AsObject();
                Assert.True(output.ContainsKey(inner));
                Assert.Equal(value?.ToJsonString(), output[inner]?.ToJsonString());
            }
            field.Missing = "Omit";
            Assert.Equal("[{}]", ParsedDataMapping.Map(ParsedDataMappingTests.MapJson(field), "{}", cancellationToken: TestContext.Current.CancellationToken));
            field.Missing = "Null";
            var missing = JsonNode.Parse(ParsedDataMapping.Map(ParsedDataMappingTests.MapJson(field), "{}", cancellationToken: TestContext.Current.CancellationToken))![0]!["out"]![outer]!.AsObject();
            Assert.True(missing.ContainsKey(inner));
            Assert.Null(missing[inner]);
            foreach (var overlap in new[] { targetPath, targetPath + "/child", "/out/" + Escape(outer) })
            foreach (var reverse in new[] { false, true })
            {
                var a = new ParsedDataFieldMap { TargetPath = targetPath };
                var b = new ParsedDataFieldMap { TargetPath = overlap };
                Assert.Throws<ArgumentException>(() => ParsedDataMapping.ReadMap(ParsedDataMappingTests.MapJson(reverse ? b : a, reverse ? a : b)));
            }
        }
    }

    [Fact]
    public void GeneratedXmlNamespaces_UseExpandedNamesRatherThanPrefixes()
    {
        for (var index = 0; index < 12; index++)
        {
            var sourceUri = "urn:generated:source:" + index;
            var targetUri = "urn:generated:target:" + index;
            var map = new XmlMappingDefinition
            {
                TargetRoot = "t:Result", Namespaces = new() { ["s"] = sourceUri, ["t"] = targetUri, ["alias"] = targetUri },
                Fields = [new() { SourcePath = "/s:Root/s:Value", TargetPath = "t:Container/t:Value" }, new() { SourcePath = "/s:Root/@id", TargetPath = "@id" }]
            };
            var engine = new XmlMappingEngine(XmlMappingTests.Json(map));
            var source = new XElement(XName.Get("Root", sourceUri), new XAttribute("id", "a&" + index), new XElement(XName.Get("Value", sourceUri), "text<" + index));
            foreach (var prefix in new[] { "x", "different" })
            {
                var document = new XElement(source);
                document.Add(new XAttribute(XNamespace.Xmlns + prefix, sourceUri));
                var output = XDocument.Parse(engine.Transform(document.ToString(), TestContext.Current.CancellationToken));
                Assert.Equal(XName.Get("Result", targetUri), output.Root!.Name);
                Assert.Equal("a&" + index, output.Root.Attribute("id")!.Value);
                Assert.Equal("text<" + index, output.Root.Element(XName.Get("Container", targetUri))!.Element(XName.Get("Value", targetUri))!.Value);
            }
            var wrongNamespace = new XElement(XName.Get("Root", sourceUri + ":wrong"), new XAttribute("id", "x"), new XElement(XName.Get("Value", sourceUri + ":wrong"), "value"));
            Assert.Throws<ArgumentException>(() => engine.Transform(wrongNamespace.ToString(), TestContext.Current.CancellationToken));
            foreach (var conflicting in new[] { "alias:Container", "alias:Container/alias:Value", "alias:Container/alias:Value/Child" })
            {
                var invalid = map with { Fields = [new() { TargetPath = "t:Container/t:Value", Constant = "a" }, new() { TargetPath = conflicting, Constant = "b" }] };
                Assert.Throws<ArgumentException>(() => new XmlMappingEngine(XmlMappingTests.Json(invalid)));
            }
        }
    }

    [Fact]
    public async Task GeneratedDispatch_GroupsByFirstSelectionAndPreservesGroupAndPayloadOrder()
    {
        var calls = new List<(string Selection, string[] Names)>();
        var catalog = new FakeExecutableModuleCatalog().AddRender(new DelegateRenderModule("capture", (_, batch, step, _) =>
        {
            calls.Add((step.Settings["selection"], batch.Payloads.Select(p => p.Name).ToArray()));
            return Task.FromResult(batch);
        }));
        using var services = new ServiceCollection().AddSingleton<IModuleCatalog>(catalog)
            .AddSingleton<IRenderModuleInvoker, Service.Modules.RenderModuleInvoker>().BuildServiceProvider();
        var module = new RenderDispatchModule(services.GetRequiredService<IRenderModuleInvoker>());
        var random = new Random(9127);
        for (var count = 0; count <= 20; count++)
        foreach (var mode in new[] { "PerPayload", "PerSelection" })
        {
            calls.Clear();
            var selections = Enumerable.Range(0, count).Select(_ => new[] { "A", "B", "C" }[random.Next(3)]).ToArray();
            var payloads = selections.Select((selection, i) => new IntegrationPayload("p" + i, BinaryData.FromString("{}"), "application/json", new Dictionary<string, string> { ["choice"] = selection })).ToArray();
            var cases = new[] { "A", "B", "C" }.Select(value => new RenderDispatchCase { Value = value, Module = "capture", Settings = new() { ["selection"] = value } }).ToArray();
            var step = new ModuleStepDefinition { Settings = new() { ["metadataKey"] = "choice", ["batchMode"] = mode, ["casesJson"] = JsonSerializer.Serialize(cases, WebOptions) } };
            var expected = mode == "PerPayload"
                ? payloads.Select((p, i) => (Selection: selections[i], Names: new[] { p.Name })).ToArray()
                : selections.Distinct().Select(s => (Selection: s, Names: payloads.Where((_, i) => selections[i] == s).Select(p => p.Name).ToArray())).ToArray();
            var output = await module.RenderAsync(Context, new IntegrationBatch(payloads), step, TestContext.Current.CancellationToken);
            Assert.Equal(expected.Length, calls.Count);
            for (var i = 0; i < expected.Length; i++)
            {
                Assert.Equal(expected[i].Selection, calls[i].Selection);
                Assert.Equal(expected[i].Names, calls[i].Names);
            }
            Assert.Equal(expected.SelectMany(group => group.Names), output.Payloads.Select(p => p.Name));
            Assert.Equal(Enumerable.Range(0, count).Select(i => "p" + i), payloads.Select(p => p.Name));
        }
    }

    private sealed record Row(string Label, int? Key, bool Missing);

    private static Row[] Rows(Random random, int count, string prefix) => Enumerable.Range(0, count)
        .Select(i => { var key = random.Next(4); return new Row(prefix + i, key < 2 ? key : null, key == 3); }).ToArray();

    private static IntegrationPayload JoinPayload(string source, Row[] rows)
    {
        var array = new JsonArray();
        foreach (var row in rows)
        {
            var item = new JsonObject { ["label"] = row.Label };
            if (!row.Missing) item["key"] = row.Key;
            array.Add(item);
        }
        return new IntegrationPayload(source + ".json", BinaryData.FromString(array.ToJsonString()), "application/json", new Dictionary<string, string> { ["sourceId"] = source });
    }

    private sealed class NoTransforms : IModuleInvoker
    {
        public Task<JsonNode?> InvokeTransformAsync(string moduleId, FlowExecutionContext context, IReadOnlyList<JsonNode?> inputs,
            IReadOnlyDictionary<string, string> settings, CancellationToken cancellationToken) => throw new InvalidOperationException("Unexpected transform");
    }
}
