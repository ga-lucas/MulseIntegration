using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Mulse.CompatibilityPack;
using Mulse.CompatibilityPack.Mapping;
using Mulse.Modules.BuiltIn.Transform;
using Mulse.Modules.Mapping;

namespace Service.Tests;

public sealed class StructuredFormulaParityTests
{
    private static readonly FlowExecutionContext Context = new("formula-parity", "execution", DateTimeOffset.UnixEpoch);

    [Fact]
    public async Task RecordScopeFormulasMatchLegacyXmlEngineResults()
    {
        var token = TestContext.Current.CancellationToken;
        const string xml = "<Input><v>1</v><v>2</v><v>3</v></Input>";
        foreach (var function in new[] { XmlMappingFunction.CumulativeSum, XmlMappingFunction.CumulativeAverage, XmlMappingFunction.CumulativeMin, XmlMappingFunction.CumulativeMax, XmlMappingFunction.CumulativeConcat })
        {
            var legacyMap = JsonSerializer.Serialize(new XmlMappingDefinition
            {
                Version = 2,
                Fields = [new() { TargetPath = "Value", Expression = new() { Kind = XmlValueExpressionKind.Function, Function = function,
                    Arguments = [new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/Input/v" }] } }]
            });
            var legacyOutput = System.Xml.Linq.XElement.Parse(new XmlMappingEngine(legacyMap).Transform(xml, cancellationToken: token)).Element("Value")!.Value;
            var sharedMap = JsonSerializer.Serialize(new ParsedDataMap
            {
                Fields = [new() { Kind = "Formula", TargetPath = "/value", Formula = new() { Kind = "Function", Function = function.ToString(),
                    Arguments = [new() { Kind = "Source", SourcePath = "xml:/Input/v" }] } }]
            }, ParsedDataMapping.JsonOptions);
            var sharedOutput = JsonNode.Parse(await ParsedDataMapping.MapAsync(sharedMap, StructuredXml.Parse(xml, token).ToJsonString(), "Json", token,
                ParsedDataMappingTests.TransformInvoker(), Context))![0]!["value"]!.GetValue<string>();
            Assert.Equal(legacyOutput, sharedOutput);
        }

        var numericCondition = new XmlValueExpression { Kind = XmlValueExpressionKind.Function, Function = XmlMappingFunction.CumulativeSum, Arguments =
            [new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/Input/v" }, new() { Kind = XmlValueExpressionKind.Constant, Constant = "1" },
                new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/Input/v" }] };
        var legacyConditional = System.Xml.Linq.XElement.Parse(new XmlMappingEngine(JsonSerializer.Serialize(new XmlMappingDefinition { Version = 2,
            Fields = [new() { TargetPath = "Value", Expression = numericCondition }] })).Transform(xml, cancellationToken: token)).Element("Value")!.Value;
        var sharedConditionalMap = JsonSerializer.Serialize(new ParsedDataMap { Fields = [new() { Kind = "Formula", TargetPath = "/value", Formula = new()
        {
            Kind = "Function", Function = "CumulativeSum", Arguments =
            [new() { Kind = "Source", SourcePath = "xml:/Input/v" }, new() { Kind = "Constant", Constant = "1" }, new() { Kind = "Source", SourcePath = "xml:/Input/v" }]
        } }] }, ParsedDataMapping.JsonOptions);
        var sharedConditional = JsonNode.Parse(await ParsedDataMapping.MapAsync(sharedConditionalMap, StructuredXml.Parse(xml, token).ToJsonString(), "Json", token,
            ParsedDataMappingTests.TransformInvoker(), Context))![0]!["value"]!.GetValue<string>();
        Assert.Equal("0", legacyConditional);
        Assert.Equal(legacyConditional, sharedConditional);

        var positionDefinition = new XmlMappingDefinition
        {
            Version = 2,
            Repeats = [new() { SourcePath = "/Input/Group", TargetPath = "Group" }],
            Fields = [new() { TargetPath = "Group/Position", Expression = new() { Kind = XmlValueExpressionKind.Function, Function = XmlMappingFunction.RecordPosition,
                Arguments = [new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/Input/Group" }] } }]
        };
        const string repeatedXml = "<Input><Group/><Group/></Input>";
        var legacyPositions = System.Xml.Linq.XElement.Parse(new XmlMappingEngine(JsonSerializer.Serialize(positionDefinition)).Transform(repeatedXml, cancellationToken: token))
            .Elements("Group").Select(group => group.Element("Position")!.Value).ToArray();
        var sharedPositionMap = JsonSerializer.Serialize(new ParsedDataMap
        {
            Fields = [new() { Kind = "Array", SourcePath = "xml:/Input/Group", TargetPath = "/groups", Fields =
                [new() { Kind = "Formula", TargetPath = "/position", Formula = new() { Kind = "Function", Function = "RecordPosition",
                    Arguments = [new() { Kind = "Source", SourcePath = "xml:/Input/Group" }] } }] }]
        }, ParsedDataMapping.JsonOptions);
        var sharedPositionJson = await ParsedDataMapping.MapAsync(sharedPositionMap, StructuredXml.Parse(repeatedXml, token).ToJsonString(), "Json", token,
            ParsedDataMappingTests.TransformInvoker(), Context);
        var sharedPositions = JsonNode.Parse(sharedPositionJson)![0]!["groups"]!.AsArray().Select(group => group!["position"]!.GetValue<string>()).ToArray();
        Assert.Equal(legacyPositions, sharedPositions);

        const string indexedXml = "<Input><Case><Item><Id>a1</Id></Item><Item><Id>a2</Id></Item></Case><Case><Item><Id>b1</Id></Item><Item><Id>b2</Id></Item></Case></Input>";
        var indexExpression = new XmlValueExpression { Kind = XmlValueExpressionKind.Function, Function = XmlMappingFunction.IndexValue, Arguments =
            [new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/Input/Case/Item/Id" }, new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/Input/Case" },
                new() { Kind = XmlValueExpressionKind.Constant, Constant = "2" }, new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/Input/Case/Item" },
                new() { Kind = XmlValueExpressionKind.Constant, Constant = "1" }] };
        var legacyIndex = System.Xml.Linq.XElement.Parse(new XmlMappingEngine(JsonSerializer.Serialize(new XmlMappingDefinition { Version = 2,
            Fields = [new() { TargetPath = "Value", Expression = indexExpression }] })).Transform(indexedXml, cancellationToken: token)).Element("Value")!.Value;
        var sharedIndexMap = JsonSerializer.Serialize(new ParsedDataMap { Fields = [new() { Kind = "Formula", TargetPath = "/value", Formula = new()
        {
            Kind = "Function", Function = "IndexValue", Arguments =
            [new() { Kind = "Source", SourcePath = "xml:/Input/Case/Item/Id" }, new() { Kind = "Source", SourcePath = "xml:/Input/Case" }, new() { Kind = "Constant", Constant = "2" },
                new() { Kind = "Source", SourcePath = "xml:/Input/Case/Item" }, new() { Kind = "Constant", Constant = "1" }]
        } }] }, ParsedDataMapping.JsonOptions);
        var sharedIndex = JsonNode.Parse(await ParsedDataMapping.MapAsync(sharedIndexMap, StructuredXml.Parse(indexedXml, token).ToJsonString(), "Json", token,
            ParsedDataMappingTests.TransformInvoker(), Context))![0]!["value"]!.GetValue<string>();
        Assert.Equal(legacyIndex, sharedIndex);
    }

    [Fact]
    public async Task RecordCountMatchesLegacyXmlEngineResults()
    {
        var token = TestContext.Current.CancellationToken;
        const string xml = "<Input><Group><Item/><Item/></Group><Group><Item/></Group></Input>";
        var legacyMap = JsonSerializer.Serialize(new XmlMappingDefinition
        {
            Version = 2,
            Repeats = [new() { SourcePath = "/Input/Group", TargetPath = "Group" }],
            Fields =
            [
                new() { TargetPath = "GroupCount", Expression = new() { Kind = XmlValueExpressionKind.Function, Function = XmlMappingFunction.RecordCount,
                    Arguments = [new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/Input/Group" }] } },
                new() { TargetPath = "Group/ItemCount", Expression = new() { Kind = XmlValueExpressionKind.Function, Function = XmlMappingFunction.RecordCount,
                    Arguments = [new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/Input/Group/Item" }] } },
                new() { TargetPath = "MissingCount", Expression = new() { Kind = XmlValueExpressionKind.Function, Function = XmlMappingFunction.RecordCount,
                    Arguments = [new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/Input/Missing" }] } }
            ]
        });
        var legacyOutput = System.Xml.Linq.XElement.Parse(new XmlMappingEngine(legacyMap).Transform(xml, cancellationToken: token));
        var sharedMap = JsonSerializer.Serialize(new ParsedDataMap
        {
            Fields =
            [
                new() { Kind = "Formula", TargetPath = "/groupCount", Formula = new() { Kind = "Function", Function = "RecordCount",
                    Arguments = [new() { Kind = "Source", SourcePath = "xml:/Input/Group" }] } },
                new() { Kind = "Array", SourcePath = "xml:/Input/Group", TargetPath = "/groups", Fields =
                    [new() { Kind = "Formula", TargetPath = "/itemCount", Formula = new() { Kind = "Function", Function = "RecordCount",
                        Arguments = [new() { Kind = "Source", SourcePath = "xml:/Item" }] } }] },
                new() { Kind = "Formula", TargetPath = "/missingCount", Formula = new() { Kind = "Function", Function = "RecordCount",
                    Arguments = [new() { Kind = "Source", SourcePath = "xml:/Input/Missing" }] } }
            ]
        }, ParsedDataMapping.JsonOptions);
        var sharedOutput = JsonNode.Parse(await ParsedDataMapping.MapAsync(sharedMap, StructuredXml.Parse(xml, token).ToJsonString(), "Json", token,
            ParsedDataMappingTests.TransformInvoker(), Context))![0]!;

        Assert.Equal("2", legacyOutput.Element("GroupCount")!.Value);
        Assert.Equal("2", sharedOutput["groupCount"]!.GetValue<string>());
        Assert.Equal("0", legacyOutput.Element("MissingCount")!.Value);
        Assert.Equal("0", sharedOutput["missingCount"]!.GetValue<string>());
        Assert.Equal(legacyOutput.Elements("Group").Select(group => group.Element("ItemCount")!.Value),
            sharedOutput["groups"]!.AsArray().Select(group => group!["itemCount"]!.GetValue<string>()));
    }

    [Fact]
    public async Task FormulaOutputConditionsMatchLegacyExactTrueGate()
    {
        var token = TestContext.Current.CancellationToken;
        var legacyMap = JsonSerializer.Serialize(new XmlMappingDefinition
        {
            Version = 2,
            Fields =
            [
                new() { TargetPath = "included", Expression = new() { Kind = XmlValueExpressionKind.Constant, Constant = "yes" },
                    Condition = new() { Kind = XmlValueExpressionKind.Function, Function = XmlMappingFunction.LogicalEq,
                        Arguments = [new() { Kind = XmlValueExpressionKind.Constant, Constant = "same" }, new() { Kind = XmlValueExpressionKind.Constant, Constant = "same" }] } },
                new() { TargetPath = "numeric", Expression = new() { Kind = XmlValueExpressionKind.Constant, Constant = "no" },
                    Condition = new() { Kind = XmlValueExpressionKind.Constant, Constant = "1" } }
            ]
        });
        var legacyOutput = System.Xml.Linq.XElement.Parse(new XmlMappingEngine(legacyMap).Transform("<Input/>", cancellationToken: token));
        var sharedMap = JsonSerializer.Serialize(new ParsedDataMap
        {
            Fields =
            [
                new() { Kind = "Formula", TargetPath = "/included", Formula = new() { Kind = "Constant", Constant = "yes" },
                    FormulaCondition = new() { Kind = "Function", Function = "LogicalEq",
                        Arguments = [new() { Kind = "Constant", Constant = "same" }, new() { Kind = "Constant", Constant = "same" }] } },
                new() { Kind = "Formula", TargetPath = "/numeric", Formula = new() { Kind = "Constant", Constant = "no" },
                    FormulaCondition = new() { Kind = "Constant", Constant = "1" } }
            ]
        }, ParsedDataMapping.JsonOptions);
        var sharedOutput = JsonNode.Parse(await ParsedDataMapping.MapAsync(sharedMap, StructuredXml.Parse("<Input/>", token).ToJsonString(), "Json", token,
            ParsedDataMappingTests.TransformInvoker(), Context))![0]!;

        Assert.Equal("yes", legacyOutput.Element("included")!.Value);
        Assert.Equal("yes", sharedOutput["included"]!.GetValue<string>());
        Assert.Null(legacyOutput.Element("numeric"));
        Assert.Null(sharedOutput["numeric"]);
    }

    [Fact]
    public async Task ParameterizedCustomFunctionsMatchLegacyAndSharedFormulaRuntimes()
    {
        var token = TestContext.Current.CancellationToken;
        var legacy = new XmlMappingDefinition
        {
            Version = 2,
            CustomFunctions =
            [
                new() { Name = "Format", Parameters = [new() { Name = "prefix" }, new() { Name = "value" }], Body = new() { Kind = XmlValueExpressionKind.Function,
                    Function = XmlMappingFunction.StringConcat, Arguments = [new() { Kind = XmlValueExpressionKind.Parameter, Name = "prefix" },
                        new() { Kind = XmlValueExpressionKind.Constant, Constant = ":" }, new() { Kind = XmlValueExpressionKind.Parameter, Name = "value" }] } },
                new() { Name = "Label", Parameters = [new() { Name = "value" }], Body = new() { Kind = XmlValueExpressionKind.Custom, Name = "Format",
                    Arguments = [new() { Kind = XmlValueExpressionKind.Constant, Constant = "id" }, new() { Kind = XmlValueExpressionKind.Parameter, Name = "value" }] } }
            ],
            Fields = [new() { TargetPath = "Value", Expression = new() { Kind = XmlValueExpressionKind.Custom, Name = "Label",
                Arguments = [new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/Input/Id" }] } }]
        };
        const string xml = "<Input><Id>42</Id></Input>";
        var legacyResult = System.Xml.Linq.XElement.Parse(new XmlMappingEngine(JsonSerializer.Serialize(legacy)).Transform(xml, cancellationToken: token)).Element("Value")!.Value;
        var shared = new ParsedDataMap
        {
            CustomFunctions =
            [
                new() { Name = "Format", Parameters = [new() { Name = "prefix" }, new() { Name = "value" }], Body = new() { Kind = "Function", Function = "StringConcat",
                    Arguments = [new() { Kind = "Parameter", Name = "prefix" }, new() { Kind = "Constant", Constant = ":" }, new() { Kind = "Parameter", Name = "value" }] } },
                new() { Name = "Label", Parameters = [new() { Name = "value" }], Body = new() { Kind = "Custom", Name = "Format",
                    Arguments = [new() { Kind = "Constant", Constant = "id" }, new() { Kind = "Parameter", Name = "value" }] } }
            ],
            Fields = [new() { Kind = "Formula", TargetPath = "/value", Formula = new() { Kind = "Custom", Name = "Label",
                Arguments = [new() { Kind = "Source", SourcePath = "xml:/Input/Id" }] } }]
        };
        var sharedResult = JsonNode.Parse(await ParsedDataMapping.MapAsync(JsonSerializer.Serialize(shared, ParsedDataMapping.JsonOptions),
            StructuredXml.Parse(xml, token).ToJsonString(), "Json", token, ParsedDataMappingTests.TransformInvoker(), Context))![0]!["value"]!.GetValue<string>();
        Assert.Equal(legacyResult, sharedResult);
    }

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
    public async Task ScalarStringAndMathOperationsMatchLegacyFormulaHelpers()
    {
        var token = TestContext.Current.CancellationToken;
        var legacy = new XmlMappingFunctions(TimeProvider.System);
        var module = new ScalarStringMathTransformModule();

        async Task<string> Invoke(string operation, params string?[] values)
        {
            var inputs = values.Select(value => value is null ? null : (JsonNode?)JsonValue.Create(value)).ToArray();
            var step = new ModuleStepDefinition { Module = module.Descriptor.Id, Settings = new() { ["operation"] = operation } };
            var result = await module.InvokeAsync(Context, inputs, step, token);
            return Assert.IsAssignableFrom<JsonValue>(result).GetValue<string>();
        }

        async Task<bool> InvokeBoolean(string operation, params string[] values)
        {
            var inputs = values.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray();
            var step = new ModuleStepDefinition { Module = module.Descriptor.Id, Settings = new() { ["operation"] = operation } };
            var result = await module.InvokeAsync(Context, inputs, step, token);
            return Assert.IsAssignableFrom<JsonValue>(result).GetValue<bool>();
        }

        Assert.Equal(legacy.StringLeft("abcdef", "3"), await Invoke("string-left", "abcdef", "3"));
        Assert.Equal(legacy.StringRight("abcdef", "2"), await Invoke("string-right", "abcdef", "2"));
        Assert.Equal(legacy.StringSize("abcdef").ToString("G15", System.Globalization.CultureInfo.InvariantCulture), await Invoke("string-size", "abcdef"));
        Assert.Equal("abc", await Invoke("string-concat", "a", "b", "c"));
        Assert.Equal(legacy.StringUpperCase("straße"), await Invoke("string-upper", "straße"));
        Assert.Equal(legacy.StringLowerCase("ABC"), await Invoke("string-lower", "ABC"));
        Assert.Equal(legacy.StringTrim("  x  "), await Invoke("string-trim", "  x  "));
        Assert.Equal(legacy.StringTrimLeft("  x  "), await Invoke("string-trim-left", "  x  "));
        Assert.Equal(legacy.StringTrimRight("  x  "), await Invoke("string-trim-right", "  x  "));
        Assert.Equal(legacy.StringSubstring("abcdef", "2", "20"), await Invoke("string-substring", "abcdef", "2", "20"));
        Assert.Equal(legacy.StringReplace("A-B-A", "A", "x"), await Invoke("string-replace", "A-B-A", "A", "x"));
        Assert.Equal(legacy.StringContains("A-b", "-"), await InvokeBoolean("string-contains", "A-b", "-"));
        Assert.Equal(legacy.MathInt("-1.2"), await Invoke("math-int", "-1.2"));
        Assert.Equal(legacy.MathAbs("-2.5"), await Invoke("math-abs", "-2.5"));
        Assert.Equal(legacy.MathDivide("7", "3"), await Invoke("math-divide", "7", "3"));
        Assert.Equal(legacy.MathAdd("0.1", "0.2"), await Invoke("math-add", "0.1", "0.2"));
        Assert.Equal(legacy.MathSubtract("10", "3"), await Invoke("math-subtract", "10", "3"));
        Assert.Equal(legacy.MathMultiply("1.25", "8"), await Invoke("math-multiply", "1.25", "8"));
        Assert.Equal(legacy.StringLeft("abc", "0"), await Invoke("string-left", "abc", "0"));
        Assert.Equal(legacy.MathDivide("1", "0"), await Invoke("math-divide", "1", "0"));
        Assert.Equal(legacy.MathInt("not numeric"), await Invoke("math-int", "not numeric"));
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

    [Fact]
    public async Task RuntimeValueFormulaTreesMatchLegacyXmlEngineResults()
    {
        var token = TestContext.Current.CancellationToken;
        var timeProvider = new ParityTimeProvider();
        var context = new FlowExecutionContext("formula-parity-flow", "formula-parity-execution", new DateTimeOffset(2024, 3, 4, 5, 6, 7, TimeSpan.Zero));
        var invoker = new ModuleInvoker(new Microsoft.Extensions.DependencyInjection.ServiceCollection()
            .AddSingleton<IModuleCatalog>(new FakeExecutableModuleCatalog().AddTransform(new RuntimeValueTransformModule(timeProvider)))
            .BuildServiceProvider());
        var samples = new (XmlMappingFunction Function, string[] Arguments)[]
        {
            (XmlMappingFunction.DateCurrentDate, []), (XmlMappingFunction.DateCurrentDateTime, []), (XmlMappingFunction.UtcDate, []),
            (XmlMappingFunction.UtcTime, []), (XmlMappingFunction.UtcDateTime, []), (XmlMappingFunction.DateNow, ["yyyyMMddHHmm"]),
            (XmlMappingFunction.FlowId, []), (XmlMappingFunction.ExecutionId, []), (XmlMappingFunction.ExecutionStartUtc, [])
        };

        foreach (var (function, arguments) in samples)
        {
            var legacyExpression = new XmlValueExpression { Kind = XmlValueExpressionKind.Function, Function = function,
                Arguments = arguments.Select(value => new XmlValueExpression { Kind = XmlValueExpressionKind.Constant, Constant = value }).ToArray() };
            var legacyMap = JsonSerializer.Serialize(new XmlMappingDefinition { Version = 2,
                Fields = [new() { TargetPath = "Value", Expression = legacyExpression }] });
            var expected = System.Xml.Linq.XElement.Parse(new XmlMappingEngine(legacyMap, timeProvider, allowStubs: false, executionContext: context)
                .Transform("<Input/>", cancellationToken: token)).Element("Value")!.Value;
            var formula = new ParsedDataFormulaExpression { Kind = "Function", Function = function.ToString(),
                Arguments = arguments.Select(value => new ParsedDataFormulaExpression { Kind = "Constant", Constant = value }).ToList() };
            var sharedMap = JsonSerializer.Serialize(new ParsedDataMap { Fields = [new() { Kind = "Formula", TargetPath = "/value", Formula = formula }] }, ParsedDataMapping.JsonOptions);
            var actual = JsonNode.Parse(await ParsedDataMapping.MapAsync(sharedMap, StructuredXml.Parse("<Input/>", token).ToJsonString(), "Json", token,
                invoker, context))![0]!["value"]!.GetValue<string>();

            Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public async Task ScalarFormulaTreesMatchLegacyXmlEngineResults()
    {
        var token = TestContext.Current.CancellationToken;
        var samples = new (XmlMappingFunction Function, string[] Arguments)[]
        {
            (XmlMappingFunction.StringLeft, new[] { "abcdef", "3" }), (XmlMappingFunction.StringRight, new[] { "abcdef", "2" }),
            (XmlMappingFunction.StringSize, new[] { "abcdef" }), (XmlMappingFunction.StringConcat, new[] { "a", "b", "c" }),
            (XmlMappingFunction.StringUpperCase, new[] { "straße" }), (XmlMappingFunction.StringLowerCase, new[] { "ABC" }),
            (XmlMappingFunction.StringTrim, new[] { "  x  " }), (XmlMappingFunction.StringTrimLeft, new[] { "  x  " }),
            (XmlMappingFunction.StringTrimRight, new[] { "x  " }), (XmlMappingFunction.StringReplace, new[] { "A-B-A", "A", "x" }),
            (XmlMappingFunction.StringSubstring, new[] { "abcdef", "2", "20" }), (XmlMappingFunction.StringContains, new[] { "A-b", "-" }),
            (XmlMappingFunction.MathInt, new[] { "-1.2" }), (XmlMappingFunction.MathAbs, new[] { "-2.5" }),
            (XmlMappingFunction.MathDivide, new[] { "7", "3" }), (XmlMappingFunction.MathAdd, new[] { "0.1", "0.2" }),
            (XmlMappingFunction.MathSubtract, new[] { "10", "3", "2" }), (XmlMappingFunction.MathMultiply, new[] { "1.25", "8" }),
            (XmlMappingFunction.LogicalGt, new[] { "10", "2" }), (XmlMappingFunction.LogicalGte, new[] { "2", "2" }),
            (XmlMappingFunction.LogicalLt, new[] { "1", "2" }), (XmlMappingFunction.LogicalLte, new[] { "2", "2" }),
            (XmlMappingFunction.LogicalEq, new[] { "01", "1.0" }), (XmlMappingFunction.LogicalNe, new[] { "NaN", "NaN" }),
            (XmlMappingFunction.LogicalAnd, new[] { "true", "2", "1" }), (XmlMappingFunction.LogicalOr, new[] { "false", "0", "true" }),
            (XmlMappingFunction.LogicalNot, new[] { "false" }),
            (XmlMappingFunction.DateReformat, new[] { "12/31/2024", "yyyy-MM-dd", "MM/dd/yyyy" }),
            (XmlMappingFunction.DateValid, new[] { "31/12/2024", "MM/dd/yyyy" }),
            (XmlMappingFunction.Conditional, new[] { "1", "yes", "no" })
        };

        foreach (var (function, arguments) in samples)
        {
            var legacyExpression = new XmlValueExpression { Kind = XmlValueExpressionKind.Function, Function = function,
                Arguments = arguments.Select(value => new XmlValueExpression { Kind = XmlValueExpressionKind.Constant, Constant = value }).ToArray() };
            var legacyMap = JsonSerializer.Serialize(new XmlMappingDefinition { Version = 2,
                Fields = [new() { TargetPath = "Value", Expression = legacyExpression }] });
            var expected = System.Xml.Linq.XElement.Parse(new XmlMappingEngine(legacyMap).Transform("<Input/>", cancellationToken: token)).Element("Value")!.Value;
            var formula = new ParsedDataFormulaExpression { Kind = "Function", Function = function.ToString(),
                Arguments = arguments.Select(value => new ParsedDataFormulaExpression { Kind = "Constant", Constant = value }).ToList() };
            var sharedMap = JsonSerializer.Serialize(new ParsedDataMap { Fields = [new() { Kind = "Formula", TargetPath = "/value", Formula = formula }] }, ParsedDataMapping.JsonOptions);
            var actual = JsonNode.Parse(await ParsedDataMapping.MapAsync(sharedMap, StructuredXml.Parse("<Input/>", token).ToJsonString(), "Json", token,
                ParsedDataMappingTests.TransformInvoker(), Context))![0]! ["value"]!.GetValue<string>();

            Assert.Equal(expected, actual);
        }
    }

    private sealed class ParityTimeProvider : TimeProvider
    {
        private static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("FormulaParity", TimeSpan.FromHours(-5), "Formula parity", "Formula parity");
        public override TimeZoneInfo LocalTimeZone => Zone;
        public override DateTimeOffset GetUtcNow() => new(2024, 3, 4, 10, 6, 7, TimeSpan.Zero);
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
