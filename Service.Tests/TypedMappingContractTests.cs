using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Mulse.Modules.Mapping;
using Mulse.Ui.Models;
using Service.Mapping;

namespace Service.Tests;

public sealed class TypedMappingContractTests
{
    [Fact]
    public void MetadataUsesSerializedNamesRequiredMembersNullabilityAndCollectionItemsWithoutReadingValues()
    {
        var contract = ModuleDataContracts.Describe(typeof(ContractInput), typeof(ContractOutput), new(JsonSerializerDefaults.Web));
        Assert.Equal(1, contract.Version);
        var input = Assert.IsType<ModuleDataShape>(contract.Input);
        Assert.Equal("Object", input.Kind);
        var id = Assert.Single(input.Properties, property => property.Name == "external/id~");
        Assert.True(id.Required); Assert.Equal("String", id.Shape.Kind); Assert.False(id.Shape.Nullable);
        var items = Assert.Single(input.Properties, property => property.Name == "lines");
        Assert.Equal("Array", items.Shape.Kind); Assert.True(items.Shape.Nullable);
        Assert.Equal("Object", items.Shape.Item!.Kind);
        Assert.Equal("Integer", Assert.Single(items.Shape.Item.Properties).Shape.Kind);
        Assert.DoesNotContain(input.Properties, property => property.Name == "ignored");
        var output = Assert.IsType<ModuleDataShape>(contract.Output);
        Assert.Contains(output.Properties, property => property.Name == "dangerous" && property.Shape.Kind == "String");
        var dictionaries = Assert.Single(output.Properties, property => property.Name == "counts");
        Assert.Equal("Dictionary", dictionaries.Shape.Kind); Assert.Equal("Integer", dictionaries.Shape.Item!.Kind);
        Assert.Equal(64, ModuleDataContracts.Fingerprint(contract).Length);
        var serialized = JsonSerializer.Serialize(contract);
        var view = JsonSerializer.Deserialize<ModuleDataContractViewModel>(serialized, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        Assert.Contains("/external~1id~0", ModuleDataContractProjection.RelativePaths(view.Input!));
        Assert.DoesNotContain(ModuleDataContractProjection.RelativePaths(view.Input!), path => path.Contains('*') || path.Contains("/lines/"));
        Assert.Contains(ModuleDataContractProjection.Entries(view.Input!), entry => entry.Shape.Kind == "Integer" && entry.Label.Contains("value", StringComparison.Ordinal));
    }

    [Fact]
    public void OutputNumberHandlingMatchesActualJsonStringsAndFlagsNamedFloatAmbiguity()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals };
        var contract = ModuleDataContracts.Describe(typeof(NumericOutput), typeof(NumericOutput), options);
        Assert.Equal("String", Assert.Single(contract.Output!.Properties, property => property.Name == "total").Shape.Kind);
        Assert.Equal("Number", Assert.Single(contract.Input!.Properties, property => property.Name == "total").Shape.Kind);
        Assert.Equal("String", Assert.Single(contract.Output.Properties, property => property.Name == "values").Shape.Item!.Kind);
        Assert.Equal("Unknown", Assert.Single(contract.Output.Properties, property => property.Name == "floating").Shape.Kind);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(new NumericOutput { Total = 2m, Floating = double.NaN, Values = [3] }, options));
        Assert.Equal(JsonValueKind.String, json.RootElement.GetProperty("total").ValueKind);
        Assert.Equal(JsonValueKind.String, json.RootElement.GetProperty("values")[0].ValueKind);
        Assert.Equal("NaN", json.RootElement.GetProperty("floating").GetString());
        var numbers = ModuleDataContracts.Describe(null, typeof(List<int>), new(JsonSerializerDefaults.Web));
        var strings = ModuleDataContracts.Describe(null, typeof(List<int>), new(JsonSerializerDefaults.Web) { NumberHandling = JsonNumberHandling.WriteAsString });
        Assert.NotEqual(ModuleDataContracts.Fingerprint(numbers), ModuleDataContracts.Fingerprint(strings));
        Assert.Equal("String", strings.Output!.Item!.Kind);
    }

    [Fact]
    public void UnknownCustomRecursiveAndPolymorphicShapesAreExplicitNotInvented()
    {
        var recursive = ModuleDataContracts.Describe(null, typeof(RecursiveOutput), new(JsonSerializerDefaults.Web));
        Assert.Contains(recursive.Output!.Properties, property => property.Name == "next" && property.Shape.Kind == "Unknown" && property.Shape.Reason!.Contains("Recursive"));
        var custom = ModuleDataContracts.Describe(null, typeof(CustomOutput), new(JsonSerializerDefaults.Web));
        Assert.Equal("Unknown", custom.Output!.Kind);
        Assert.Contains("Custom converter", custom.Output.Reason);
        var polymorphic = ModuleDataContracts.Describe(null, typeof(PolymorphicOutput), new(JsonSerializerDefaults.Web));
        Assert.Equal("Unknown", polymorphic.Output!.Kind); Assert.Contains("Polymorphic", polymorphic.Output.Reason);
    }

    [Fact]
    public void ContractFingerprintChangesWithJsonNamesTypesRequirednessAndNullability()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var first = ModuleDataContracts.Describe(null, typeof(ContractInput), options);
        Assert.Equal(ModuleDataContracts.Fingerprint(first), ModuleDataContracts.Fingerprint(ModuleDataContracts.Describe(null, typeof(ContractInput), options)));
        Assert.NotEqual(ModuleDataContracts.Fingerprint(first), ModuleDataContracts.Fingerprint(ModuleDataContracts.Describe(null, typeof(ContractOutput), options)));
        var differentNames = new JsonSerializerOptions(options) { PropertyNamingPolicy = null };
        Assert.NotEqual(ModuleDataContracts.Fingerprint(first), ModuleDataContracts.Fingerprint(ModuleDataContracts.Describe(null, typeof(ContractInput), differentNames)));
    }

    [Fact]
    public async Task TypedTransformMapsRecordsAndNestedValuesWithoutSharingInputAndHonorsCancellationAndBinding()
    {
        var token = TestContext.Current.CancellationToken;
        var module = new TypedTestMap();
        var source = JsonNode.Parse("""{"external/id~":"A","lines":[{"value":2}]}""")!;
        var original = source.ToJsonString();
        var contract = module.DescribeDataContract();
        var step = new ModuleStepDefinition { Module = module.Descriptor.Id, Settings = new() { [ModuleDataContracts.FingerprintSetting] = ModuleDataContracts.Fingerprint(contract) } };
        var result = await module.InvokeAsync(ParsedDataMappingTests.Context, [source], step, token);
        Assert.Equal("A", result!["identifier"]!.GetValue<string>()); Assert.Equal(1, module.Calls);
        Assert.Equal(original, source.ToJsonString());
        step.Settings[ModuleDataContracts.FingerprintSetting] = new string('0', 64);
        var changed = await Assert.ThrowsAsync<InvalidOperationException>(() => module.InvokeAsync(ParsedDataMappingTests.Context, [source], step, token));
        Assert.Contains("contract changed", changed.Message); Assert.Equal(1, module.Calls);
        step.Settings.Clear();
        var invalid = await Assert.ThrowsAsync<InvalidOperationException>(() => module.InvokeAsync(ParsedDataMappingTests.Context, [JsonNode.Parse("{}")], step, token));
        Assert.Contains("typed-test-map", invalid.Message); Assert.Equal(1, module.Calls);
        await Assert.ThrowsAsync<InvalidOperationException>(() => module.InvokeAsync(ParsedDataMappingTests.Context, [], step, token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => module.InvokeAsync(ParsedDataMappingTests.Context, [null], step, token));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => module.InvokeAsync(ParsedDataMappingTests.Context, [source], step, cancellation.Token));
        Assert.Equal(1, module.Calls);
        var catalog = new FakeExecutableModuleCatalog().AddTransform(module);
        using var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection().AddSingleton<IModuleCatalog>(catalog).BuildServiceProvider();
        var invoker = new ModuleInvoker(services);
        var mapping = JsonSerializer.Serialize(new ParsedDataMap
        {
            Fields = [new() { SourcePath = "/orders", TargetPath = "/rows", Kind = "Array", Fields = [new()
            {
                SourcePath = "/order", TargetPath = "/summary", TransformChain = [new() { Module = module.Descriptor.Id }]
            }] }]
        }, ParsedDataMapping.JsonOptions);
        var output = await ParsedDataMapping.MapAsync(mapping, """{"orders":[{"order":{"external/id~":"first"}},{"order":{"external/id~":"second"}}]}""", "Json", token, invoker, ParsedDataMappingTests.Context);
        var rows = JsonNode.Parse(output)![0]!["rows"]!.AsArray();
        Assert.Equal(new[] { "first", "second" }, rows.Select(row => row!["summary"]!["identifier"]!.GetValue<string>()));
    }

    [Fact]
    public async Task DiscoveryLeasesInstalledModuleButNeverRunsItsMappingAndExistingTypedModulesExposeCorrectEnds()
    {
        var token = TestContext.Current.CancellationToken;
        var module = new TypedTestMap();
        var catalog = new FakeExecutableModuleCatalog().AddTransform(module);
        var response = await ModuleDataContractDiscovery.DescribeAsync(catalog, module.Descriptor.Id, token);
        Assert.Equal(module.Descriptor.Id, response.ModuleId); Assert.Equal(0, module.Calls);
        Assert.Equal(ModuleDataContracts.Fingerprint(module.DescribeDataContract()), response.Fingerprint);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => ModuleDataContractDiscovery.DescribeAsync(catalog, "missing", token));
        var fetch = new Mulse.SamplePlugin.SamplePluginTypedFetchModule(TimeProvider.System).DescribeDataContract();
        Assert.Null(fetch.Input); Assert.Equal("Object", fetch.Output!.Kind);
        var augment = new Mulse.SamplePlugin.SamplePluginTypedAugmentModule(TimeProvider.System).DescribeDataContract();
        Assert.Equal("Object", augment.Input!.Kind); Assert.Equal("Object", augment.Output!.Kind);
    }

    [Fact]
    public async Task NullOmissionInputIsolationCharacterBoundariesAndPostMethodCancellationFollowTransformSemantics()
    {
        var token = TestContext.Current.CancellationToken; var step = new ModuleStepDefinition { Module = "node-map" };
        var source = JsonNode.Parse("""{"x":"original"}""")!;
        var mutating = new NodeMap(input => { input["x"] = "changed"; return input; });
        Assert.Equal("changed", (await mutating.InvokeAsync(ParsedDataMappingTests.Context, [source], step, token))!["x"]!.GetValue<string>());
        Assert.Equal("original", source["x"]!.GetValue<string>());
        var omitted = new NodeMap(_ => null);
        Assert.Null(await omitted.InvokeAsync(ParsedDataMappingTests.Context, [source], step, token));
        step.Settings[ModuleDataContracts.FingerprintSetting] = null!;
        var invalid = await Assert.ThrowsAsync<InvalidOperationException>(() => omitted.InvokeAsync(ParsedDataMappingTests.Context, [source], step, token));
        Assert.Contains("fingerprint is invalid", invalid.Message); step.Settings.Clear();
        var boundary = new JsonObject { ["x"] = new string('a', ParsedDataMapping.MaxCharacters - 8) };
        Assert.Equal(ParsedDataMapping.MaxCharacters, boundary.ToJsonString().Length);
        Assert.NotNull(await mutating.InvokeAsync(ParsedDataMappingTests.Context, [boundary], step, token));
        boundary["x"] = new string('a', ParsedDataMapping.MaxCharacters - 7);
        Assert.Contains("input exceeds", (await Assert.ThrowsAsync<InvalidOperationException>(() => mutating.InvokeAsync(ParsedDataMappingTests.Context, [boundary], step, token))).Message);
        var maxOutput = new NodeMap(_ => new JsonObject { ["x"] = new string('a', ParsedDataMapping.MaxOutputCharacters - 8) });
        Assert.Equal(ParsedDataMapping.MaxOutputCharacters, (await maxOutput.InvokeAsync(ParsedDataMappingTests.Context, [source], step, token))!.ToJsonString().Length);
        var oversizedOutput = new NodeMap(_ => new JsonObject { ["x"] = new string('a', ParsedDataMapping.MaxOutputCharacters - 7) });
        Assert.Contains("output exceeds", (await Assert.ThrowsAsync<InvalidOperationException>(() => oversizedOutput.InvokeAsync(ParsedDataMappingTests.Context, [source], step, token))).Message);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var canceling = new NodeMap(input => { cancellation.Cancel(); return input; });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceling.InvokeAsync(ParsedDataMappingTests.Context, [source], step, cancellation.Token));
    }

    public sealed class ContractInput
    {
        [JsonPropertyName("external/id~")] public required string Id { get; init; }
        public List<ContractLine>? Lines { get; init; }
        [JsonIgnore] public string Ignored => throw new InvalidOperationException("Must not read ignored values.");
    }
    public sealed record ContractLine(int Value);
    public sealed class NumericOutput
    {
        [JsonNumberHandling(JsonNumberHandling.WriteAsString)] public decimal Total { get; init; }
        [JsonNumberHandling(JsonNumberHandling.WriteAsString)] public List<int> Values { get; init; } = [];
        public double Floating { get; init; }
    }
    public sealed class ContractOutput
    {
        public string Dangerous => throw new InvalidOperationException("Contract discovery must never read this getter.");
        public Dictionary<string, int>? Counts { get; init; }
    }
    public sealed class RecursiveOutput { public RecursiveOutput? Next { get; init; } }
    [JsonConverter(typeof(CustomOutputConverter))] public sealed class CustomOutput;
    public sealed class CustomOutputConverter : JsonConverter<CustomOutput>
    {
        public override CustomOutput Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => throw new InvalidOperationException();
        public override void Write(Utf8JsonWriter writer, CustomOutput value, JsonSerializerOptions options) => throw new InvalidOperationException();
    }
    [JsonPolymorphic] [JsonDerivedType(typeof(DerivedOutput), "derived")] public class PolymorphicOutput;
    public sealed class DerivedOutput : PolymorphicOutput;
    public sealed class TypedTestMap : TypedTransformModule<ContractInput, Summary>
    {
        public int Calls { get; private set; }
        public override ModuleDescriptor Descriptor { get; } = new("typed-test-map", "Typed test", ModuleKind.Transform, "Tests");
        protected override Task<Summary?> TransformAsync(FlowExecutionContext context, ContractInput input, ModuleStepDefinition step, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested(); Calls++;
            return Task.FromResult<Summary?>(new(input.Id));
        }
    }
    public sealed record Summary(string Identifier);
    private sealed class NodeMap(Func<JsonObject, JsonObject?> map) : TypedTransformModule<JsonObject, JsonObject>
    {
        public override ModuleDescriptor Descriptor { get; } = new("node-map", "Node map", ModuleKind.Transform, "Tests");
        protected override Task<JsonObject?> TransformAsync(FlowExecutionContext context, JsonObject input, ModuleStepDefinition step, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested(); return Task.FromResult(map(input));
        }
    }
}
