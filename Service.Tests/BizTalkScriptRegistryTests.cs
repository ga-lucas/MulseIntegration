using Mulse.CompatibilityPack.Mapping;
using Mulse.Modules.Mapping;
using Service.Mapping;

namespace Service.Tests;

public sealed class BizTalkScriptRegistryTests
{
    [Fact]
    public void IdenticalScriptsShareAStubButKeepIndependentUsageNotes()
    {
        var registry = new BizTalkScriptRegistry();
        var script = new BizTalkScriptChoice("CSharp", "public string Join(string a, string b) { return a + b; }", []);
        string[] firstInputs = ["source A", "source B"];

        Assert.Equal("Join", registry.Register(10, script, firstInputs, false));
        Assert.Equal("Join", registry.Register(11, script, ["source C", "constant D"], false));
        firstInputs[0] = "changed";

        var stub = Assert.Single(registry.Stubs);
        Assert.Equal(1, registry.Count);
        Assert.True(registry.ContainsFunctoid(10));
        Assert.True(registry.ContainsFunctoid(11));
        Assert.False(registry.ContainsFunctoid(12));
        Assert.Equal(new[] { "a", "b" }, stub.ParameterNames);
        Assert.Equal(2, stub.Uses.Count);
        Assert.Equal((10, "source A"), (stub.Uses[0].FunctoidId, stub.Uses[0].Inputs[0]));
        Assert.Equal((11, "source C"), (stub.Uses[1].FunctoidId, stub.Uses[1].Inputs[0]));
    }

    [Fact]
    public void DifferentBodiesAndRecordUsesGetDistinctNamesAndArityFallback()
    {
        var registry = new BizTalkScriptRegistry();
        var original = new BizTalkScriptChoice("CSharp", "public string Join(string a) { return a; }", []);
        var different = new BizTalkScriptChoice("CSharp", "public string Join(string a) { return a.Trim(); }", []);

        Assert.Equal("Join", registry.Register(1, original, ["first", "second"], false));
        Assert.Equal("Join_2", registry.Register(2, different, ["one"], false));
        Assert.Equal("Join_3", registry.Register(3, original, ["first", "second"], true));

        var stubs = registry.Stubs.ToArray();
        Assert.Equal(3, stubs.Length);
        Assert.Equal(new[] { "param1", "param2" }, stubs[0].ParameterNames);
        Assert.Equal(new[] { "a" }, stubs[1].ParameterNames);
        Assert.True(stubs[2].IsRecord);
    }

    [Fact]
    public void LegacyBuiltInNamesRemainReservedForScriptStubs()
    {
        var registry = new BizTalkScriptRegistry();
        var id = 0;
        foreach (var name in Enum.GetNames<XmlMappingFunction>())
        {
            Assert.True(ParsedDataMapping.IsBuiltInFormulaFunction(name), name);
            var script = new BizTalkScriptChoice("CSharp", $"public string {name}(string a) {{ return a; }}", []);
            Assert.Equal($"Script_{++id}", registry.Register(id, script, ["input"], false));
        }
    }

    [Theory]
    [InlineData("valid_9", true)]
    [InlineData("_9", true)]
    [InlineData("9invalid", false)]
    [InlineData("space name", false)]
    [InlineData("", false)]
    public void SharedAndLegacyIdentifierRulesAgree(string value, bool expected)
    {
        Assert.Equal(expected, ParsedDataFormulaCatalog.IsIdentifier(value));
        Assert.Equal(expected, XmlMappingFunctionCatalog.IsIdentifier(value));
        Assert.True(ParsedDataFormulaCatalog.IsIdentifier(new string('a', 64)));
        Assert.False(ParsedDataFormulaCatalog.IsIdentifier(new string('a', 65)));
    }

    [Fact]
    public void MissingCodeFailsWithoutRegisteringAStub()
    {
        var registry = new BizTalkScriptRegistry();
        var error = Assert.Throws<ArgumentException>(() => registry.Register(42, new BizTalkScriptChoice("CSharp", " ", []), [], false));

        Assert.Contains("Functoid 42", error.Message, StringComparison.Ordinal);
        Assert.Empty(registry.Stubs);
        Assert.False(registry.ContainsFunctoid(42));
    }
}
