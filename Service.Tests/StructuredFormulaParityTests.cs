using System.Text.Json.Nodes;
using Mulse.CompatibilityPack;
using Mulse.Modules.BuiltIn.Transform;

namespace Service.Tests;

public sealed class StructuredFormulaParityTests
{
    private static readonly FlowExecutionContext Context = new("formula-parity", "execution", DateTimeOffset.UnixEpoch);

    [Fact]
    public async Task ScalarStringAndDateTransformsMatchLegacyFunctionResults()
    {
        var token = TestContext.Current.CancellationToken;
        var legacy = new XmlMappingFunctions(TimeProvider.System);
        var replace = await InvokeText(new StringReplaceTransformModule(), ["A-B-A", "A", "x"], token);
        var reformatted = await InvokeText(new DateReformatTransformModule(), ["12/31/2024", "yyyy-MM-dd", "MM/dd/yyyy"], token);
        var invalidDate = await InvokeText(new DateReformatTransformModule(), ["31/12/2024", "yyyy-MM-dd", "MM/dd/yyyy"], token);
        var valid = await InvokeBoolean(new DateValidTransformModule(), ["12/31/2024", "MM/dd/yyyy"], token);
        var invalid = await InvokeBoolean(new DateValidTransformModule(), ["31/12/2024", "MM/dd/yyyy"], token);

        Assert.Equal(legacy.StringReplace("A-B-A", "A", "x"), replace);
        Assert.Equal(legacy.DateReformat("12/31/2024", "yyyy-MM-dd", "MM/dd/yyyy"), reformatted);
        Assert.Equal(legacy.DateReformat("31/12/2024", "yyyy-MM-dd", "MM/dd/yyyy"), invalidDate);
        Assert.Equal(legacy.DateValid("12/31/2024", "MM/dd/yyyy"), valid);
        Assert.Equal(legacy.DateValid("31/12/2024", "MM/dd/yyyy"), invalid);
    }

    [Fact]
    public async Task LogicalTransformMatchesLegacyCatalogFunctions()
    {
        var token = TestContext.Current.CancellationToken;
        var legacy = new XmlMappingFunctions(TimeProvider.System);
        var module = new LogicalTransformModule();
        async Task<bool> Invoke(string operation, params string[] inputs)
        {
            var nodes = inputs.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray();
            var step = new ModuleStepDefinition { Module = module.Descriptor.Id, Settings = new() { ["operation"] = operation } };
            var result = await module.InvokeAsync(Context, nodes, step, token);
            return Assert.IsAssignableFrom<JsonValue>(result).GetValue<bool>();
        }

        Assert.Equal(legacy.LogicalAnd("true", "2"), await Invoke("and", "true", "2"));
        Assert.Equal(legacy.LogicalOr("false", "1"), await Invoke("or", "false", "1"));
        Assert.Equal(legacy.LogicalNot("false"), await Invoke("not", "false"));
        Assert.Equal(legacy.LogicalGt("10", "2"), await Invoke("gt", "10", "2"));
        Assert.Equal(legacy.LogicalGte("2", "2"), await Invoke("gte", "2", "2"));
        Assert.Equal(legacy.LogicalLt("1", "2"), await Invoke("lt", "1", "2"));
        Assert.Equal(legacy.LogicalLte("2", "2"), await Invoke("lte", "2", "2"));
        Assert.Equal(legacy.LogicalEq("01", "1.0"), await Invoke("eq", "01", "1.0"));
        Assert.Equal(legacy.LogicalNe("NaN", "NaN"), await Invoke("ne", "NaN", "NaN"));
        Assert.Equal(legacy.StringContains("A-b", "-"), await Invoke("contains", "A-b", "-"));
    }

    private static async Task<string> InvokeText(ITransformModule module, string[] inputs, CancellationToken cancellationToken)
    {
        var nodes = inputs.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray();
        var result = await module.InvokeAsync(Context, nodes, new() { Module = module.Descriptor.Id }, cancellationToken);
        return Assert.IsAssignableFrom<JsonValue>(result).GetValue<string>();
    }

    private static async Task<bool> InvokeBoolean(ITransformModule module, string[] inputs, CancellationToken cancellationToken)
    {
        var nodes = inputs.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray();
        var result = await module.InvokeAsync(Context, nodes, new() { Module = module.Descriptor.Id }, cancellationToken);
        return Assert.IsAssignableFrom<JsonValue>(result).GetValue<bool>();
    }
}
