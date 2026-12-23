using System.Text.Json.Nodes;

namespace Service.Tests;

public sealed class TransformModulesTests
{
    private static readonly FlowExecutionContext Context = new("flow-transform-tests", "exec-1", DateTimeOffset.UtcNow);

    private static Task<JsonNode?> InvokeAsync(ITransformModule module, params JsonNode?[] inputs)
        => InvokeWithSettingsAsync(module, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), inputs);

    private static Task<JsonNode?> InvokeWithSettingsAsync(ITransformModule module, Dictionary<string, string> settings, params JsonNode?[] inputs)
        => module.InvokeAsync(
            Context,
            inputs,
            new ModuleStepDefinition { Module = module.Descriptor.Id, Settings = new Dictionary<string, string>(settings, StringComparer.OrdinalIgnoreCase) },
            TestContext.Current.CancellationToken);

    private static Dictionary<string, string> Settings(params (string Key, string Value)[] values)
        => values.ToDictionary(static value => value.Key, static value => value.Value, StringComparer.OrdinalIgnoreCase);

    private static JsonNode? Json(string json) => JsonNode.Parse(json);

    private static decimal Number(JsonNode? node) => Assert.IsAssignableFrom<JsonValue>(node).GetValue<decimal>();

    private static string Text(JsonNode? node) => Assert.IsAssignableFrom<JsonValue>(node).GetValue<string>();

    [Fact]
    public void BuiltInModuleInstaller_RegistersEveryTransformWithMatchingDescriptorKind()
    {
        var builder = new ModuleRegistryBuilder();
        new BuiltInModuleInstaller().Install(builder);

        var transformTypes = builder.Registrations
            .Where(static registration => registration.Kind == ModuleKind.Transform)
            .Select(static registration => registration.ImplementationType)
            .ToArray();

        var descriptors = transformTypes
            .Select(static type => ((ITransformModule)Activator.CreateInstance(type)!).Descriptor)
            .ToArray();

        Assert.All(descriptors, static descriptor => Assert.Equal(ModuleKind.Transform, descriptor.Kind));
        Assert.Equal(
            new[]
            {
                "add-transform", "coalesce-transform", "concat-transform", "date-reformat-transform", "date-valid-transform", "divide-transform", "format-date-transform",
                "logical-transform", "lowercase-transform", "multiply-transform", "round-transform", "runtime-value-transform", "scalar-string-math-transform", "stored-value-transform", "string-replace-transform", "substring-transform",
                "subtract-transform", "trim-transform", "uppercase-transform"
            },
            descriptors.Select(static descriptor => descriptor.Id).Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task RuntimeValue_UsesExplicitContextAndUtcClockAndRejectsOtherInputs()
    {
        var instant = new DateTimeOffset(2024, 3, 5, 7, 8, 9, TimeSpan.Zero);
        var module = new RuntimeValueTransformModule(new FixedRuntimeClock(instant));
        var context = new FlowExecutionContext("flow-a", "run-b", instant.ToOffset(TimeSpan.FromHours(-5)));
        var token = TestContext.Current.CancellationToken;
        async Task<string> Value(string name) => Text(await module.InvokeAsync(context, [], new() { Module = module.Descriptor.Id, Settings = Settings(("value", name)) }, token));
        Assert.Equal("2024-03-05", await Value("utc-date"));
        Assert.Equal("07:08:09Z", await Value("utc-time"));
        Assert.Equal("2024-03-05T07:08:09Z", await Value("utc-date-time"));
        Assert.Equal("flow-a", await Value("flow-id"));
        Assert.Equal("run-b", await Value("execution-id"));
        Assert.Equal("2024-03-05T07:08:09.0000000+00:00", await Value("execution-start-utc"));
        Assert.True(Guid.TryParseExact(await Value("new-guid"), "D", out _));
        await Assert.ThrowsAsync<ArgumentException>(() => Value("environment"));
        await Assert.ThrowsAsync<ArgumentException>(async () => await module.InvokeAsync(context, [], new() { Module = module.Descriptor.Id }, token));
        await Assert.ThrowsAsync<ArgumentException>(async () => await module.InvokeAsync(context, [Json("1")], new() { Module = module.Descriptor.Id, Settings = Settings(("value", "flow-id")) }, token));
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(token);
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await module.InvokeAsync(context, [], new() { Module = module.Descriptor.Id, Settings = Settings(("value", "flow-id")) }, cancelled.Token));
    }

    private sealed class FixedRuntimeClock(DateTimeOffset instant) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => instant;
    }

    [Fact]
    public async Task StoredValue_RequiresResolutionAndPreservesEmptyText()
    {
        var module = new StoredValueTransformModule();
        var token = TestContext.Current.CancellationToken;
        var step = new ModuleStepDefinition { Settings = Settings(("reference", "example")) };
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await module.InvokeAsync(Context, [], step, token));
        step.Settings["resolvedValue"] = "";
        Assert.Equal("", Text(await module.InvokeAsync(Context, [], step, token)));
        await Assert.ThrowsAsync<ArgumentException>(async () => await module.InvokeAsync(Context, [Json("1")], step, token));
    }

    [Fact]
    public async Task Concat_SkipsNullsByDefault_AndUsesSeparator()
    {
        var result = await InvokeWithSettingsAsync(new ConcatTransformModule(), Settings(("separator", "-")), Json("\"a\""), null, Json("1"), Json("true"));

        Assert.Equal("a-1-True", Text(result));
    }

    [Fact]
    public async Task Concat_TreatsNullsAsEmpty_WhenSkipNullsIsFalse()
    {
        var result = await InvokeWithSettingsAsync(new ConcatTransformModule(), Settings(("separator", "-"), ("skipNulls", "false")), Json("\"a\""), null, Json("\"b\""));

        Assert.Equal("a--b", Text(result));
    }

    [Fact]
    public async Task Concat_HonorsWhitespaceSeparator_AndAcceptsZeroInputs()
    {
        var module = new ConcatTransformModule();

        Assert.Equal("Ada Lovelace", Text(await InvokeWithSettingsAsync(module, Settings(("separator", " ")), Json("\"Ada\""), Json("\"Lovelace\""))));
        Assert.Equal(string.Empty, Text(await InvokeAsync(module)));
    }

    [Fact]
    public async Task Add_SumsNumbersAndNumericText_TreatingOtherInputsAsZero()
    {
        var module = new AddTransformModule();

        Assert.Equal(3.5m, Number(await InvokeAsync(module, Json("1"), Json("\"2.5\""), null, Json("\"abc\""))));
        Assert.Equal(0.3m, Number(await InvokeAsync(module, Json("0.1"), Json("0.2"))));
        Assert.Equal(0m, Number(await InvokeAsync(module)));
    }

    [Fact]
    public async Task Subtract_SubtractsRemainingInputsFromFirst()
    {
        var module = new SubtractTransformModule();

        Assert.Equal(5m, Number(await InvokeAsync(module, Json("10"), Json("3"), Json("\"2\""))));
        Assert.Equal(7m, Number(await InvokeAsync(module, Json("7"))));
        Assert.Null(await InvokeAsync(module, Json("\"not a number\""), Json("1")));
    }

    [Fact]
    public async Task Subtract_RequiresAtLeastOneInput()
    {
        var exception = await Assert.ThrowsAsync<ArgumentException>(() => InvokeAsync(new SubtractTransformModule()));

        Assert.Contains("subtract-transform", exception.Message);
    }

    [Fact]
    public async Task Multiply_SkipsNonNumericInputs_AndReturnsNullWhenNothingIsNumeric()
    {
        var module = new MultiplyTransformModule();

        Assert.Equal(6m, Number(await InvokeAsync(module, Json("2"), Json("\"3\""), null, Json("\"x\""))));
        Assert.Null(await InvokeAsync(module));
        Assert.Null(await InvokeAsync(module, Json("\"x\""), null));
    }

    [Fact]
    public async Task Divide_DividesSequentially_AndReturnsNullOnDivisionByZeroOrNonNumericInput()
    {
        var module = new DivideTransformModule();

        Assert.Equal(2.5m, Number(await InvokeAsync(module, Json("10"), Json("4"))));
        Assert.Equal(1m, Number(await InvokeAsync(module, Json("20"), Json("4"), Json("5"))));
        Assert.Equal(10m, Number(await InvokeAsync(module, Json("10"))));
        Assert.Null(await InvokeAsync(module, Json("10"), Json("0")));
        Assert.Null(await InvokeAsync(module, Json("10"), null));
        await Assert.ThrowsAsync<ArgumentException>(() => InvokeAsync(module));
    }

    [Fact]
    public async Task Coalesce_ReturnsFirstNonNullNonBlankInput()
    {
        var module = new CoalesceTransformModule();

        Assert.Equal("x", Text(await InvokeAsync(module, null, Json("\"  \""), Json("\"\""), Json("\"x\""), Json("\"y\""))));
        Assert.Equal(0m, Number(await InvokeAsync(module, null, Json("0"))));
        Assert.Null(await InvokeAsync(module, null, Json("\"\"")));
        Assert.Null(await InvokeAsync(module));
    }

    [Fact]
    public async Task Coalesce_ReturnsDetachedCopy()
    {
        var parent = new JsonObject { ["value"] = "kept" };

        var result = await InvokeAsync(new CoalesceTransformModule(), parent["value"]);

        Assert.Null(result!.Parent);
        Assert.Equal("kept", Text(result));
    }

    [Fact]
    public async Task Substring_ExtractsByStartAndOptionalLength_ClampingOutOfRangeValues()
    {
        var module = new SubstringTransformModule();
        var input = Json("\"Hello World\"");

        Assert.Equal("World", Text(await InvokeWithSettingsAsync(module, Settings(("start", "6")), input)));
        Assert.Equal("Hello", Text(await InvokeWithSettingsAsync(module, Settings(("start", "0"), ("length", "5")), input)));
        Assert.Equal("Hello World", Text(await InvokeWithSettingsAsync(module, Settings(("start", "-3"), ("length", "100")), input)));
        Assert.Equal(string.Empty, Text(await InvokeWithSettingsAsync(module, Settings(("start", "50")), input)));
        Assert.Equal(string.Empty, Text(await InvokeWithSettingsAsync(module, Settings(("start", "2"), ("length", "-1")), input)));
        Assert.Null(await InvokeWithSettingsAsync(module, Settings(("start", "0")), [null]));
    }

    [Fact]
    public async Task Substring_ValidatesArityAndRequiredStart()
    {
        var module = new SubstringTransformModule();

        var arity = await Assert.ThrowsAsync<ArgumentException>(() => InvokeWithSettingsAsync(module, Settings(("start", "0")), Json("\"a\""), Json("\"b\"")));
        Assert.Contains("substring-transform", arity.Message);
        Assert.Contains("exactly 1 input", arity.Message);

        var missingStart = await Assert.ThrowsAsync<ArgumentException>(() => InvokeAsync(module, Json("\"a\"")));
        Assert.Equal("Module 'substring-transform' requires the 'start' setting. (Parameter 'start')", missingStart.Message);
    }

    [Fact]
    public async Task CaseAndTrimTransforms_ConvertSingleTextInput()
    {
        Assert.Equal("ÄBC-1", Text(await InvokeAsync(new UpperCaseTransformModule(), Json("\"äbc-1\""))));
        Assert.Equal("abc", Text(await InvokeAsync(new LowerCaseTransformModule(), Json("\"AbC\""))));
        Assert.Equal("padded", Text(await InvokeAsync(new TrimTransformModule(), Json("\"  padded \\t\""))));
        Assert.Null(await InvokeAsync(new TrimTransformModule(), [null]));
    }

    [Fact]
    public async Task SingleInputTransforms_RejectWrongArity()
    {
        ITransformModule[] modules = [new UpperCaseTransformModule(), new LowerCaseTransformModule(), new TrimTransformModule(), new RoundTransformModule()];

        foreach (var module in modules)
        {
            var exception = await Assert.ThrowsAsync<ArgumentException>(() => InvokeAsync(module));
            Assert.Contains($"Module '{module.Descriptor.Id}' requires exactly 1 input but received 0.", exception.Message);
        }
    }

    [Fact]
    public async Task Round_RoundsMidpointsAwayFromZero()
    {
        var module = new RoundTransformModule();

        Assert.Equal(2.35m, Number(await InvokeWithSettingsAsync(module, Settings(("decimals", "2")), Json("2.345"))));
        Assert.Equal(3m, Number(await InvokeAsync(module, Json("2.5"))));
        Assert.Equal(-3m, Number(await InvokeAsync(module, Json("\"-2.5\""))));
        Assert.Null(await InvokeAsync(module, Json("\"abc\"")));
        await Assert.ThrowsAsync<ArgumentException>(() => InvokeWithSettingsAsync(module, Settings(("decimals", "29")), Json("1")));
    }

    [Fact]
    public async Task FormatDate_FormatsParsedDates_AndReturnsNullForNonDates()
    {
        var module = new FormatDateTransformModule();

        Assert.Equal("2024-03-05", Text(await InvokeWithSettingsAsync(module, Settings(("outputFormat", "yyyy-MM-dd")), Json("\"2024-03-05T13:45:00Z\""))));
        Assert.Equal("31/12/2024 00:00", Text(await InvokeWithSettingsAsync(module, Settings(("outputFormat", "dd/MM/yyyy HH:mm")), Json("\"2024-12-31\""))));
        Assert.Null(await InvokeWithSettingsAsync(module, Settings(("outputFormat", "yyyy-MM-dd")), Json("\"not a date\"")));
        Assert.Null(await InvokeWithSettingsAsync(module, Settings(("outputFormat", "yyyy-MM-dd")), [null]));
    }

    [Fact]
    public async Task FormatDate_ValidatesArityAndRequiredFormat()
    {
        var module = new FormatDateTransformModule();

        await Assert.ThrowsAsync<ArgumentException>(() => InvokeWithSettingsAsync(module, Settings(("outputFormat", "yyyy")), Json("\"2024-01-01\""), Json("\"2024-01-02\"")));
        var missingFormat = await Assert.ThrowsAsync<ArgumentException>(() => InvokeAsync(module, Json("\"2024-01-01\"")));
        Assert.Contains("'outputFormat'", missingFormat.Message);
    }

    [Fact]
    public async Task StringReplace_UsesOrdinalReplacementAndTreatsEmptySearchAsNoOp()
    {
        var module = new StringReplaceTransformModule();

        Assert.Equal("X a X", Text(await InvokeAsync(module, Json("\"A a A\""), Json("\"A\""), Json("\"X\""))));
        Assert.Equal("abc", Text(await InvokeAsync(module, Json("\"abc\""), Json("\"\""), Json("\"X\""))));
        Assert.Equal("ab", Text(await InvokeAsync(module, Json("\"a-b\""), Json("\"-\""), Json("\"\""))));
        Assert.Equal(string.Empty, Text(await InvokeAsync(module, null, Json("\"a\""), Json("\"x\""))));
        await Assert.ThrowsAsync<ArgumentException>(() => InvokeAsync(module, Json("\"a\""), Json("\"a\"")));
    }

    [Fact]
    public async Task DateReformat_UsesExplicitCultureAndOptionalExactFormats()
    {
        var module = new DateReformatTransformModule();

        Assert.Equal("2024-12-31", Text(await InvokeAsync(module, Json("\"12/31/2024\""), Json("\"yyyy-MM-dd\""), Json("\"MM/dd/yyyy\""))));
        Assert.Equal("2024-12-31", Text(await InvokeAsync(module, Json("\"12/31/2024\""), Json("\"yyyy-MM-dd\""), Json("\"MM/dd/yyyy|M/d/yyyy\""))));
        Assert.Equal("2024-12-31", Text(await InvokeAsync(module, Json("\"12/31/2024\""), Json("\"yyyy-MM-dd\""), Json("\"\""))));
        Assert.Equal(string.Empty, Text(await InvokeAsync(module, Json("\"31/12/2024\""), Json("\"yyyy-MM-dd\""), Json("\"MM/dd/yyyy\""))));
        Assert.Equal(string.Empty, Text(await InvokeAsync(module, Json("\"not a date\""), Json("\"yyyy-MM-dd\""), Json("\"\""))));
        await Assert.ThrowsAsync<ArgumentException>(() => InvokeAsync(module, Json("\"12/31/2024\""), Json("\"yyyy\"")));
        await Assert.ThrowsAsync<ArgumentException>(() => InvokeAsync(module, Json("\"12/31/2024\""), Json("\"\""), Json("\"MM/dd/yyyy\"")));
    }

    [Fact]
    public async Task DateValid_MatchesTheDateReformatParserRules()
    {
        var module = new DateValidTransformModule();

        Assert.True(Assert.IsAssignableFrom<JsonValue>(await InvokeAsync(module, Json("\"12/31/2024\""), Json("\"MM/dd/yyyy\""))).GetValue<bool>());
        Assert.False(Assert.IsAssignableFrom<JsonValue>(await InvokeAsync(module, Json("\"31/12/2024\""), Json("\"MM/dd/yyyy\""))).GetValue<bool>());
        Assert.False(Assert.IsAssignableFrom<JsonValue>(await InvokeAsync(module, null, Json("\"MM/dd/yyyy\""))).GetValue<bool>());
        await Assert.ThrowsAsync<ArgumentException>(() => InvokeAsync(module, Json("\"12/31/2024\"")));
    }

    [Fact]
    public async Task LogicalTransform_MatchesLegacyComparisonAndTruthRules()
    {
        var module = new LogicalTransformModule();
        Assert.True(Assert.IsAssignableFrom<JsonValue>(await InvokeAsync(module, Json("\"1\""), Json("\"1.0\""))).GetValue<bool>());
        async Task<bool> Evaluate(string operation, params JsonNode?[] inputs)
            => Assert.IsAssignableFrom<JsonValue>(await InvokeWithSettingsAsync(module, Settings(("operation", operation)), inputs)).GetValue<bool>();

        Assert.True(await Evaluate("eq", Json("\"01\""), Json("\"1.0\"")));
        Assert.True(await Evaluate("gt", Json("\"10\""), Json("\"2\"")));
        Assert.True(await Evaluate("gte", Json("\"2\""), Json("\"2\"")));
        Assert.True(await Evaluate("lt", Json("\"1\""), Json("\"2\"")));
        Assert.True(await Evaluate("lte", Json("\"2\""), Json("\"2\"")));
        Assert.True(await Evaluate("ne", Json("\"1\""), Json("\"2\"")));
        Assert.False(await Evaluate("gt", Json("\"NaN\""), Json("\"1\"")));
        Assert.False(await Evaluate("eq", Json("\"NaN\""), Json("\"NaN\"")));
        Assert.True(await Evaluate("ne", Json("\"NaN\""), Json("\"NaN\"")));
        Assert.True(await Evaluate("gt", Json("\"b\""), Json("\"a\"")));
        Assert.True(await Evaluate("contains", Json("\"A-b\""), Json("\"-\"")));
        Assert.False(await Evaluate("contains", Json("\"A-b\""), Json("\"a\"")));
        Assert.True(await Evaluate("and", Json("\"true\""), Json("2"), Json("\"1\"")));
        Assert.False(await Evaluate("or", Json("\"false\""), Json("0")));
        Assert.True(await Evaluate("not", Json("\"false\"")));
        await Assert.ThrowsAsync<ArgumentException>(() => InvokeWithSettingsAsync(module, Settings(("operation", "and")), Json("true")));
        await Assert.ThrowsAsync<ArgumentException>(() => InvokeWithSettingsAsync(module, Settings(("operation", "or")), Enumerable.Repeat(Json("true"), 17).ToArray()));
        await Assert.ThrowsAsync<ArgumentException>(() => InvokeWithSettingsAsync(module, Settings(("operation", "eq")), Json("1")));
        await Assert.ThrowsAsync<ArgumentException>(() => InvokeWithSettingsAsync(module, Settings(("operation", "unknown")), Json("1")));
    }

    [Fact]
    public async Task XmlFormulaScalarTransform_EnforcesOperationArityAndLegacyNumericRules()
    {
        var module = new ScalarStringMathTransformModule();
        async Task<string> TextResult(string operation, params JsonNode?[] inputs)
            => Text(await InvokeWithSettingsAsync(module, Settings(("operation", operation)), inputs));
        async Task<bool> BooleanResult(string operation, params JsonNode?[] inputs)
            => Assert.IsAssignableFrom<JsonValue>(await InvokeWithSettingsAsync(module, Settings(("operation", operation)), inputs)).GetValue<bool>();

        Assert.Equal("abc", await TextResult("string-left", Json("\"abcdef\""), Json("\"3\"")));
        Assert.Equal("ef", await TextResult("string-right", Json("\"abcdef\""), Json("\"2\"")));
        Assert.Equal("6", await TextResult("string-size", Json("\"abcdef\"")));
        Assert.Equal("ab", await TextResult("string-concat", Json("\"a\""), Json("\"b\"")));
        Assert.Equal("ABC", await TextResult("string-upper", Json("\"abc\"")));
        Assert.Equal("abc", await TextResult("string-lower", Json("\"ABC\"")));
        Assert.Equal("x", await TextResult("string-trim", Json("\"  x  \"")));
        Assert.Equal("x  ", await TextResult("string-trim-left", Json("\"  x  \"")));
        Assert.Equal("  x", await TextResult("string-trim-right", Json("\"  x  \"")));
        Assert.Equal("bc", await TextResult("string-substring", Json("\"abcd\""), Json("\"1\""), Json("\"2\"")));
        Assert.True(await BooleanResult("string-contains", Json("\"abc\""), Json("\"b\"")));
        Assert.Equal("xbx", await TextResult("string-replace", Json("\"aba\""), Json("\"a\""), Json("\"x\"")));
        Assert.Equal("-2", await TextResult("math-int", Json("\"-1.2\"")));
        Assert.Equal("2.5", await TextResult("math-abs", Json("\"-2.5\"")));
        Assert.Equal("2.5", await TextResult("math-divide", Json("\"5\""), Json("\"2\"")));
        Assert.Equal("0.3", await TextResult("math-add", Json("\"0.1\""), Json("\"0.2\"")));
        Assert.Equal("5", await TextResult("math-subtract", Json("\"10\""), Json("\"3\""), Json("\"2\"")));
        Assert.Equal("24", await TextResult("math-multiply", Json("\"2\""), Json("\"3\""), Json("\"4\"")));
        Assert.Equal(string.Empty, await TextResult("math-divide", Json("\"1\""), Json("\"0\"")));
        Assert.Equal(string.Empty, await TextResult("math-add", Json("\"1\""), Json("\"bad\"")));

        await Assert.ThrowsAsync<ArgumentException>(() => TextResult("string-left", Json("\"a\"")));
        await Assert.ThrowsAsync<ArgumentException>(() => TextResult("string-concat", Json("\"only-one\"")));
        await Assert.ThrowsAsync<ArgumentException>(() => TextResult("math-add", Enumerable.Repeat<JsonNode?>(Json("\"1\""), 17).ToArray()));
        await Assert.ThrowsAsync<ArgumentException>(() => TextResult("unsupported", Json("\"x\"")));
    }
}
