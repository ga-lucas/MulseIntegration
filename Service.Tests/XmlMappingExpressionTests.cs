using System.Xml.Linq;
using Mulse.CompatibilityPack;
using Mulse.Modules.Mapping;

namespace Service.Tests;

public sealed class XmlMappingExpressionTests
{
    private static XmlValueExpression Src(string path) => new() { Kind = XmlValueExpressionKind.Source, SourcePath = path };
    private static XmlValueExpression Const(string text) => new() { Kind = XmlValueExpressionKind.Constant, Constant = text };
    private static XmlValueExpression Fn(XmlMappingFunction function, params XmlValueExpression[] arguments)
        => new() { Kind = XmlValueExpressionKind.Function, Function = function, Arguments = arguments };

    private static XmlMappingDefinition Map(XmlValueExpression expression, IReadOnlyList<XmlStringOperation>? operations = null) => new()
    {
        Version = 2, TargetRoot = "Output",
        Fields = [new() { TargetPath = "Result", Expression = expression, Operations = operations ?? [] }]
    };

    private static string Run(XmlValueExpression expression, string input = "<Input/>", TimeProvider? time = null)
        => XDocument.Parse(new XmlMappingEngine(XmlMappingTests.Json(Map(expression)), time).Transform(input)).Root!.Element("Result")!.Value;

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.CreateCustomTimeZone("test-offset", TimeSpan.FromHours(-8), "test-offset", "test-offset");
    }

    [Theory]
    [InlineData("abcdef", "3", "abc")]
    [InlineData("ab", "5", "ab")]
    [InlineData("abc", "2.9", "ab")]
    [InlineData("abc", "0", "")]
    [InlineData("abc", "-1", "")]
    [InlineData("abc", "x", "")]
    public void StringLeft_MatchesBizTalkHelper(string text, string count, string expected)
        => Assert.Equal(expected, Run(Fn(XmlMappingFunction.StringLeft, Const(text), Const(count))));

    [Theory]
    [InlineData("abcdef", "2", "ef")]
    [InlineData("ab", "5", "ab")]
    [InlineData("abc", "x", "")]
    public void StringRight_MatchesBizTalkHelper(string text, string count, string expected)
        => Assert.Equal(expected, Run(Fn(XmlMappingFunction.StringRight, Const(text), Const(count))));

    [Fact]
    public void StringSizeConcatAndUpperCase_ReadSourcesAndTreatMissingAsEmpty()
    {
        Assert.Equal("5", Run(Fn(XmlMappingFunction.StringSize, Src("/Input/A")), "<Input><A>hello</A></Input>"));
        Assert.Equal("0", Run(Fn(XmlMappingFunction.StringSize, Src("/Input/A"))));
        Assert.Equal("JOESmith", Run(Fn(XmlMappingFunction.StringConcat, Fn(XmlMappingFunction.StringUpperCase, Src("/Input/F")), Src("/Input/L"), Const("")),
            "<Input><F>joe</F><L>Smith</L></Input>"));
        Assert.Equal("AB ÉX", Run(Fn(XmlMappingFunction.StringConcat, Fn(XmlMappingFunction.StringUpperCase, Const("ab é")), Const("X"))));
    }

    [Theory]
    [InlineData("3.7", "3")]
    [InlineData("-3.2", "-4")]
    [InlineData("2.5", "2")]
    [InlineData("3.5", "3")]
    [InlineData("1,000.5", "1000")]
    [InlineData("abc", "")]
    [InlineData("99999999999", "")]
    public void MathInt_RoundsDown_AndYieldsEmptyWhenInvalid(string input, string expected)
        => Assert.Equal(expected, Run(Fn(XmlMappingFunction.MathInt, Const(input))));

    [Theory]
    [InlineData("6", "3", "2")]
    [InlineData("1", "3", "0.333333333333333")]
    [InlineData("1", "0", "")]
    [InlineData("x", "1", "")]
    public void MathDivide_UsesFifteenDigitsAndEmptyForInvalid(string left, string right, string expected)
        => Assert.Equal(expected, Run(Fn(XmlMappingFunction.MathDivide, Const(left), Const(right))));

    [Theory]
    [InlineData(XmlMappingFunction.LogicalEq, "1.0", "1", "true")]
    [InlineData(XmlMappingFunction.LogicalEq, "a", "A", "false")]
    [InlineData(XmlMappingFunction.LogicalEq, "a", "a", "true")]
    [InlineData(XmlMappingFunction.LogicalNe, "NB", "NB", "false")]
    [InlineData(XmlMappingFunction.LogicalNe, "1", "2", "true")]
    [InlineData(XmlMappingFunction.LogicalGt, "10", "9", "true")]
    [InlineData(XmlMappingFunction.LogicalGt, "b", "a", "true")]
    [InlineData(XmlMappingFunction.LogicalGt, "10", "9x", "false")]
    [InlineData(XmlMappingFunction.LogicalGt, "0", "0", "false")]
    public void Comparisons_AreNumericWhenBothNumericOtherwiseOrdinal(XmlMappingFunction function, string left, string right, string expected)
        => Assert.Equal(expected, Run(Fn(function, Const(left), Const(right))));

    [Theory]
    [InlineData("true", "1", "TRUE", "true")]
    [InlineData(" true ", "2", "true", "true")]
    [InlineData("true", "0", "true", "false")]
    [InlineData("true", "abc", "true", "false")]
    [InlineData("false", "true", "true", "false")]
    public void LogicalAnd_FoldsAllArguments(string a, string b, string c, string expected)
        => Assert.Equal(expected, Run(Fn(XmlMappingFunction.LogicalAnd, Const(a), Const(b), Const(c))));

    [Fact]
    public void LogicalExistence_ChecksTheNodeNotItsText()
    {
        var expression = Fn(XmlMappingFunction.LogicalExistence, Src("/Input/@Key"));
        Assert.Equal("true", Run(expression, "<Input Key=''/>"));
        Assert.Equal("false", Run(expression));
    }

    [Fact]
    public void AnyRecord_ReturnsTrueForOneMatchFalseForNoneAndFailsForSeveral()
    {
        var expression = Fn(XmlMappingFunction.AnyRecord, Src("/Input/Setting"),
            Fn(XmlMappingFunction.LogicalGt, Src("/Input/Setting/Qty"), Const("0")));
        Assert.Equal("false", Run(expression, "<Input><Setting><Qty>0</Qty></Setting></Input>"));
        Assert.Equal("true", Run(expression, "<Input><Setting><Qty>0</Qty></Setting><Setting><Qty>5</Qty></Setting></Input>"));
        var failure = Assert.ThrowsAny<Exception>(() => Run(expression,
            "<Input><Setting><Qty>1</Qty></Setting><Setting><Qty>2</Qty></Setting></Input>"));
        Assert.Contains("more than one", failure.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Existence_Size_Gt_And_Ne_ComposeLikeTheBillingGuard()
    {
        var key = Src("/Input/@Key");
        var guard = Fn(XmlMappingFunction.LogicalAnd,
            Fn(XmlMappingFunction.LogicalExistence, key),
            Fn(XmlMappingFunction.LogicalNe, Fn(XmlMappingFunction.StringRight, key, Const("2")), Const("NB")),
            Fn(XmlMappingFunction.LogicalGt, Fn(XmlMappingFunction.StringSize, key), Const("0")));
        Assert.Equal("true", Run(guard, "<Input Key='ABC'/>"));
        Assert.Equal("false", Run(guard, "<Input Key='ABNB'/>"));
        Assert.Equal("false", Run(guard, "<Input Key=''/>"));
        Assert.Equal("false", Run(guard));
    }

    [Fact]
    public void CurrentDateFunctions_UseTheInjectedLocalClock()
    {
        var clock = new FixedClock(new DateTimeOffset(2024, 3, 5, 7, 8, 9, TimeSpan.Zero));
        Assert.Equal("2024-03-04", Run(Fn(XmlMappingFunction.DateCurrentDate), time: clock));
        Assert.Equal("2024-03-04T23:08:09", Run(Fn(XmlMappingFunction.DateCurrentDateTime), time: clock));
        Assert.Equal("2024-03-05", Run(Fn(XmlMappingFunction.UtcDate), time: clock));
        Assert.Equal("07:08:09Z", Run(Fn(XmlMappingFunction.UtcTime), time: clock));
        Assert.Equal("2024-03-05T07:08:09Z", Run(Fn(XmlMappingFunction.UtcDateTime), time: clock));
    }

    [Theory]
    [InlineData(XmlMappingFunction.FlowId, "flow<&")]
    [InlineData(XmlMappingFunction.ExecutionId, "execution-17")]
    [InlineData(XmlMappingFunction.ExecutionStartUtc, "2024-03-05T07:08:09.0000000+00:00")]
    public void ExecutionValues_UseSuppliedContextAndRequireIt(XmlMappingFunction function, string expected)
    {
        var context = new Mulse.Modules.Execution.FlowExecutionContext("flow<&", "execution-17", new DateTimeOffset(2024, 3, 5, 2, 8, 9, TimeSpan.FromHours(-5)));
        var json = XmlMappingTests.Json(Map(Fn(function)));
        var engine = new XmlMappingEngine(json, timeProvider: null, allowStubs: false, executionContext: context);
        Assert.Equal(expected, XDocument.Parse(engine.Transform("<Input/>", TestContext.Current.CancellationToken)).Root!.Element("Result")!.Value);
        var exception = Assert.Throws<ArgumentException>(() => new XmlMappingEngine(json).Transform("<Input/>", TestContext.Current.CancellationToken));
        Assert.Contains("execution context", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ExecutionValues_AreStableAcrossNestedRepeats()
    {
        var map = new XmlMappingDefinition
        {
            Version = 2, TargetRoot = "Output",
            Repeats = [new() { SourcePath = "/Input/Row", TargetPath = "Row" }, new() { SourcePath = "/Input/Row/Item", TargetPath = "Row/Item" }],
            Fields = [new() { TargetPath = "Row/Item/Execution", Expression = Fn(XmlMappingFunction.ExecutionId) }]
        };
        var context = new Mulse.Modules.Execution.FlowExecutionContext("flow", "execution-17", DateTimeOffset.UnixEpoch);
        var output = new XmlMappingEngine(XmlMappingTests.Json(map), timeProvider: null, allowStubs: false, executionContext: context)
            .Transform("<Input><Row><Item/><Item/></Row><Row><Item/></Row></Input>", TestContext.Current.CancellationToken);
        var items = XDocument.Parse(output).Descendants("Item").ToArray();
        Assert.Equal(3, items.Length);
        Assert.All(items, item => Assert.Equal("execution-17", item.Element("Execution")!.Value));
    }

    [Theory]
    [InlineData("it's")]
    [InlineData("say \"hi\"")]
    [InlineData("a'b\"c")]
    [InlineData("<&>")]
    public void Constants_SurviveQuotingAndMarkup(string text)
        => Assert.Equal(text + "!", Run(Fn(XmlMappingFunction.StringConcat, Const(text), Const("!"))));

    [Fact]
    public void ExpressionFields_AlwaysEmitAndAcceptStringOperations()
    {
        var map = Map(Fn(XmlMappingFunction.StringUpperCase, Src("/Input/A")), [new() { Kind = XmlStringOperationKind.Prefix, Argument = ">" }]);
        var engine = new XmlMappingEngine(XmlMappingTests.Json(map));
        Assert.Equal(">", XDocument.Parse(engine.Transform("<Input/>", cancellationToken: TestContext.Current.CancellationToken)).Root!.Element("Result")!.Value);
        Assert.Equal(">X", XDocument.Parse(engine.Transform("<Input><A>x</A></Input>", cancellationToken: TestContext.Current.CancellationToken)).Root!.Element("Result")!.Value);
    }

    [Fact]
    public void ExpressionsInsideRepeats_ReadTheirOwnRecordAndOuterValues()
    {
        var map = new XmlMappingDefinition
        {
            Version = 2, TargetRoot = "Output",
            Repeats = [new() { SourcePath = "/Input/Item", TargetPath = "Row" }],
            Fields =
            [
                new() { TargetPath = "Row/Label", Expression = Fn(XmlMappingFunction.StringConcat, Src("/Input/Prefix"), Fn(XmlMappingFunction.StringUpperCase, Src("/Input/Item/Name"))) },
                new() { SourcePath = "/Input/Item/Id", TargetPath = "Row/Id" }
            ]
        };
        var output = XDocument.Parse(new XmlMappingEngine(XmlMappingTests.Json(map))
            .Transform("<Input><Prefix>#</Prefix><Item><Id>1</Id><Name>a</Name></Item><Item><Id>2</Id><Name>b</Name></Item></Input>", cancellationToken: TestContext.Current.CancellationToken)).Root!;
        Assert.Equal(["#A", "#B"], output.Elements("Row").Select(row => row.Element("Label")!.Value));
    }

    [Fact]
    public void ExpressionReadingARepeatedSourceOutsideItsTarget_IsRejected()
    {
        var map = new XmlMappingDefinition
        {
            Version = 2, TargetRoot = "Output",
            Repeats = [new() { SourcePath = "/Input/Item", TargetPath = "Row" }],
            Fields =
            [
                new() { TargetPath = "Row/Id", SourcePath = "/Input/Item/Id" },
                new() { TargetPath = "Flat", Expression = Fn(XmlMappingFunction.StringUpperCase, Src("/Input/Item/Name")) }
            ]
        };
        Assert.Contains("not below the repeat's target", Assert.Throws<ArgumentException>(() => new XmlMappingEngine(XmlMappingTests.Json(map))).Message);
    }

    private static XmlMappingDefinition PositionMap(params XmlValueExpression[] extra) => new()
    {
        Version = 2, TargetRoot = "Output",
        Repeats = [new() { SourcePath = "/Input/Group", TargetPath = "G" }, new() { SourcePath = "/Input/Group/Item", TargetPath = "G/Row" }],
        Fields =
        [
            new() { TargetPath = "G/Num", Expression = Fn(XmlMappingFunction.RecordPosition, Src("/Input/Group")) },
            new() { TargetPath = "G/Row/Num", Expression = Fn(XmlMappingFunction.StringConcat, Fn(XmlMappingFunction.RecordPosition, Src("/Input/Group")), Const("."), Fn(XmlMappingFunction.RecordPosition, Src("/Input/Group/Item"))) },
            .. extra.Select((expression, index) => new XmlFieldMappingDefinition { TargetPath = $"G/Row/Extra{index}", Expression = expression })
        ]
    };

    [Fact]
    public void RecordPosition_IsOneBasedPerParentAndRestartsInNestedRepeats()
    {
        var output = XDocument.Parse(new XmlMappingEngine(XmlMappingTests.Json(PositionMap(Fn(XmlMappingFunction.MathAdd, Fn(XmlMappingFunction.RecordPosition, Src("/Input/Group/Item")), Const("10")))))
            .Transform("<Input><Group><Item/><Item/></Group><Group><Item/></Group></Input>", cancellationToken: TestContext.Current.CancellationToken)).Root!;
        Assert.Equal(["1", "2"], output.Elements("G").Select(group => group.Element("Num")!.Value));
        Assert.Equal(["1.1", "1.2", "2.1"], output.Descendants("Row").Select(row => row.Element("Num")!.Value));
        Assert.Equal(["11", "12", "11"], output.Descendants("Row").Select(row => row.Element("Extra0")!.Value));
    }

    [Fact]
    public void RecordPosition_NeedsARepeatingSourcePathThatEnclosesItsTarget()
    {
        Assert.Contains("repeating record", Assert.Throws<ArgumentException>(() => new XmlMappingEngine(XmlMappingTests.Json(Map(Fn(XmlMappingFunction.RecordPosition, Src("/Input/Other")))))).Message);
        Assert.Contains("repeating record", Assert.Throws<ArgumentException>(() => new XmlMappingEngine(XmlMappingTests.Json(Map(Fn(XmlMappingFunction.RecordPosition, Const("1")))))).Message);
        var outside = Map(Fn(XmlMappingFunction.RecordPosition, Src("/Input/Item"))) with { Repeats = [new() { SourcePath = "/Input/Item", TargetPath = "Row" }] };
        outside = outside with { Fields = [.. outside.Fields, new XmlFieldMappingDefinition { TargetPath = "Row/Id", Constant = "x" }] };
        Assert.Contains("not below the repeat's target", Assert.Throws<ArgumentException>(() => new XmlMappingEngine(XmlMappingTests.Json(outside))).Message);
    }

    [Fact]
    public void RecordCount_CountsNodesAtTheSourcePath_AndFeedsOtherFunctions()
    {
        const string input = "<Input><Group><Item/><Item/></Group><Group><Item/></Group><Other/></Input>";
        Assert.Equal("3", Run(Fn(XmlMappingFunction.RecordCount, Src("/Input/Group/Item")), input));
        Assert.Equal("2", Run(Fn(XmlMappingFunction.RecordCount, Src("/Input/Group")), input));
        Assert.Equal("0", Run(Fn(XmlMappingFunction.RecordCount, Src("/Input/Missing")), input));
        Assert.Equal("5", Run(Fn(XmlMappingFunction.MathAdd, Fn(XmlMappingFunction.RecordCount, Src("/Input/Group")), Const("3")), input));
    }

    [Fact]
    public void RecordCount_InsideARepeat_CountsWithinTheCurrentRecord()
    {
        var map = new XmlMappingDefinition
        {
            Version = 2, TargetRoot = "Output",
            Repeats = [new() { SourcePath = "/Input/Group", TargetPath = "G" }],
            Fields = [new() { TargetPath = "G/Items", Expression = Fn(XmlMappingFunction.RecordCount, Src("/Input/Group/Item")) },
                new() { TargetPath = "Groups", Expression = Fn(XmlMappingFunction.RecordCount, Src("/Input/Group")) }]
        };
        var output = XDocument.Parse(new XmlMappingEngine(XmlMappingTests.Json(map)).Transform("<Input><Group><Item/><Item/></Group><Group/></Input>", cancellationToken: TestContext.Current.CancellationToken)).Root!;
        Assert.Equal(["2", "0"], output.Elements("G").Select(group => group.Element("Items")!.Value));
        Assert.Equal("2", output.Element("Groups")!.Value);
    }

    [Fact]
    public void RecordCount_NeedsASourcePathThatIsNotTheEnclosingRepeat()
    {
        Assert.Contains("source path", Assert.Throws<ArgumentException>(() => new XmlMappingEngine(XmlMappingTests.Json(Map(Fn(XmlMappingFunction.RecordCount, Const("1")))))).Message);
        var self = new XmlMappingDefinition
        {
            Version = 2, TargetRoot = "Output",
            Repeats = [new() { SourcePath = "/Input/Group", TargetPath = "G" }],
            Fields = [new() { TargetPath = "G/Items", Expression = Fn(XmlMappingFunction.RecordCount, Src("/Input/Group")) }]
        };
        Assert.Contains("count a different path", Assert.Throws<ArgumentException>(() => new XmlMappingEngine(XmlMappingTests.Json(self))).Message);
    }

    private const string Lines = "<Input><Line><Qty>2</Qty><Price>1.5</Price><Kind>a</Kind></Line><Line><Qty>3</Qty><Price>2</Price><Kind>b</Kind></Line><Line><Qty>1</Qty><Price>4</Price><Kind>a</Kind></Line></Input>";

    [Theory]
    [InlineData(XmlMappingFunction.CumulativeSum, "6")]
    [InlineData(XmlMappingFunction.CumulativeAverage, "2")]
    [InlineData(XmlMappingFunction.CumulativeMin, "1")]
    [InlineData(XmlMappingFunction.CumulativeMax, "3")]
    [InlineData(XmlMappingFunction.CumulativeConcat, "231")]
    public void CumulativeFunctions_FoldEveryNodeOfASource(XmlMappingFunction function, string expected)
        => Assert.Equal(expected, Run(Fn(function, Src("/Input/Line/Qty")), Lines));

    [Fact]
    public void CumulativeFunctions_HandleEmptyAndNonNumericInput()
    {
        Assert.Equal("0", Run(Fn(XmlMappingFunction.CumulativeSum, Src("/Input/Missing")), Lines));
        Assert.Equal(string.Empty, Run(Fn(XmlMappingFunction.CumulativeMax, Src("/Input/Missing")), Lines));
        Assert.Equal(string.Empty, Run(Fn(XmlMappingFunction.CumulativeAverage, Src("/Input/Missing")), Lines));
        Assert.Equal(string.Empty, Run(Fn(XmlMappingFunction.CumulativeSum, Src("/Input/Line/Kind")), Lines));
        Assert.Equal("aba", Run(Fn(XmlMappingFunction.CumulativeConcat, Src("/Input/Line/Kind")), Lines));
    }

    [Fact]
    public void CumulativeFold_OverAComputedValue_SumsPerRecord()
    {
        var product = Fn(XmlMappingFunction.MathMultiply, Src("/Input/Line/Qty"), Src("/Input/Line/Price"));
        var expression = Fn(XmlMappingFunction.CumulativeSum, Src("/Input/Line"), product);
        Assert.Equal("13", Run(expression, Lines));
        var xslt = new XmlMappingEngine(XmlMappingTests.Json(Map(expression))).Xslt;
        Assert.Contains("urn:schemas-microsoft-com:xslt", xslt);
        Assert.DoesNotContain("urn:schemas-microsoft-com:xslt", new XmlMappingEngine(XmlMappingTests.Json(Map(Fn(XmlMappingFunction.CumulativeSum, Src("/Input/Line/Qty"))))).Xslt);
    }

    [Fact]
    public void CumulativeFold_WithACondition_OnlyFoldsMatchingRecords()
    {
        var equals = Fn(XmlMappingFunction.LogicalEq, Src("/Input/Line/Kind"), Const("a"));
        Assert.Equal("3", Run(Fn(XmlMappingFunction.CumulativeSum, Src("/Input/Line"), equals, Src("/Input/Line/Qty")), Lines));
        Assert.Equal("aa", Run(Fn(XmlMappingFunction.CumulativeConcat, Src("/Input/Line"), equals, Src("/Input/Line/Kind")), Lines));
        var none = Fn(XmlMappingFunction.LogicalEq, Src("/Input/Line/Kind"), Const("z"));
        Assert.Equal("0", Run(Fn(XmlMappingFunction.CumulativeSum, Src("/Input/Line"), none, Src("/Input/Line/Qty")), Lines));
    }

    [Fact]
    public void CumulativeFunctions_InsideARepeat_AreRelativeToTheCurrentRecord()
    {
        const string input = "<Input><Group><Item><V>1</V></Item><Item><V>2</V></Item></Group><Group><Item><V>5</V></Item></Group></Input>";
        var map = new XmlMappingDefinition
        {
            Version = 2, TargetRoot = "Output",
            Repeats = [new() { SourcePath = "/Input/Group", TargetPath = "G" }],
            Fields = [new() { TargetPath = "G/Sum", Expression = Fn(XmlMappingFunction.CumulativeSum, Src("/Input/Group/Item/V")) },
                new() { TargetPath = "G/Scaled", Expression = Fn(XmlMappingFunction.CumulativeSum, Src("/Input/Group/Item"), Fn(XmlMappingFunction.MathMultiply, Src("/Input/Group/Item/V"), Const("10"))) },
                new() { TargetPath = "Total", Expression = Fn(XmlMappingFunction.CumulativeSum, Src("/Input/Group/Item/V")) }]
        };
        var output = XDocument.Parse(new XmlMappingEngine(XmlMappingTests.Json(map)).Transform(input, cancellationToken: TestContext.Current.CancellationToken)).Root!;
        Assert.Equal(["3", "5"], output.Elements("G").Select(group => group.Element("Sum")!.Value));
        Assert.Equal(["30", "50"], output.Elements("G").Select(group => group.Element("Scaled")!.Value));
        Assert.Equal("8", output.Element("Total")!.Value);
    }

    [Fact]
    public void CumulativeFunctions_AreRefusedWhenMisused()
    {
        var self = new XmlMappingDefinition
        {
            Version = 2, TargetRoot = "Output",
            Repeats = [new() { SourcePath = "/Input/Line", TargetPath = "L" }],
            Fields = [new() { TargetPath = "L/Sum", Expression = Fn(XmlMappingFunction.CumulativeSum, Src("/Input/Line")) }]
        };
        Assert.Contains("fold a different path", Assert.Throws<ArgumentException>(() => new XmlMappingEngine(XmlMappingTests.Json(self))).Message);
        Assert.Contains("start with a source path", Assert.Throws<ArgumentException>(() => new XmlMappingEngine(XmlMappingTests.Json(Map(Fn(XmlMappingFunction.CumulativeSum, Const("1")))))).Message);
        var inCondition = new XmlMappingDefinition
        {
            Version = 2, TargetRoot = "Output",
            Fields = [new() { TargetPath = "A", Expression = Const("x"), Condition = Fn(XmlMappingFunction.LogicalGt, Fn(XmlMappingFunction.CumulativeSum, Src("/Input/Line"), Src("/Input/Line/Qty")), Const("1")) }]
        };
        Assert.Contains("cannot be used in a condition", Assert.Throws<ArgumentException>(() => new XmlMappingEngine(XmlMappingTests.Json(inCondition))).Message);
    }

    private const string Cases = "<Input><Idx>2</Idx><Case><Item><Id>a1</Id></Item><Item><Id>a2</Id></Item></Case><Case><Item><Id>b1</Id></Item><Item><Id>b2</Id></Item><Item><Id>b3</Id></Item></Case></Input>";

    [Theory]
    [InlineData("1", "2", "a2")]
    [InlineData("2", "3", "b3")]
    [InlineData("2", "4", "")]
    [InlineData("3", "1", "")]
    [InlineData("x", "1", "")]
    [InlineData("1", "0", "")]
    public void IndexValue_SelectsTheIndexedOccurrenceOfEachLevel(string outer, string inner, string expected)
    {
        var expression = Fn(XmlMappingFunction.IndexValue, Src("/Input/Case/Item/Id"), Src("/Input/Case"), Const(outer), Src("/Input/Case/Item"), Const(inner));
        Assert.Equal(expected, Run(expression, Cases));
    }

    [Fact]
    public void IndexValue_TakesIndexesFromSourcesAndFormulas()
    {
        var fromSource = Fn(XmlMappingFunction.IndexValue, Src("/Input/Case/Item/Id"), Src("/Input/Case"), Const("2"), Src("/Input/Case/Item"), Src("/Input/Idx"));
        Assert.Equal("b2", Run(fromSource, Cases));
        var computed = Fn(XmlMappingFunction.IndexValue, Src("/Input/Case/Item/Id"), Src("/Input/Case"), Const("1"), Src("/Input/Case/Item"), Fn(XmlMappingFunction.MathAdd, Src("/Input/Idx"), Const("-1")));
        Assert.Equal("a1", Run(computed, Cases));
        var xslt = new XmlMappingEngine(XmlMappingTests.Json(Map(computed))).Xslt;
        Assert.Contains("[position() = $ix1]", xslt, StringComparison.Ordinal);
        Assert.Equal("a1", Run(Fn(XmlMappingFunction.IndexValue, Src("/Input/Case/Item/Id"), Src("/Input/Case/Item"), Const("1")), Cases));
    }

    [Fact]
    public void IndexValue_InsideARepeat_IndexesBelowTheCurrentRecord()
    {
        var map = new XmlMappingDefinition
        {
            Version = 2, TargetRoot = "Output",
            Repeats = [new() { SourcePath = "/Input/Case", TargetPath = "C" }],
            Fields = [new() { TargetPath = "C/Second", Expression = Fn(XmlMappingFunction.IndexValue, Src("/Input/Case/Item/Id"), Src("/Input/Case/Item"), Const("2")) },
                new() { TargetPath = "C/Pick", Expression = Fn(XmlMappingFunction.IndexValue, Src("/Input/Case/Item/Id"), Src("/Input/Case/Item"), Src("/Input/Idx")) }]
        };
        var output = XDocument.Parse(new XmlMappingEngine(XmlMappingTests.Json(map)).Transform(Cases, cancellationToken: TestContext.Current.CancellationToken)).Root!;
        Assert.Equal(["a2", "b2"], output.Elements("C").Select(item => item.Element("Second")!.Value));
        Assert.Equal(["a2", "b2"], output.Elements("C").Select(item => item.Element("Pick")!.Value));
    }

    [Fact]
    public void IndexValue_IsRefusedWhenMisused()
    {
        string Message(XmlValueExpression expression) => Assert.Throws<ArgumentException>(() => new XmlMappingEngine(XmlMappingTests.Json(Map(expression)))).Message;
        Assert.Contains("pairs of a source path", Message(Fn(XmlMappingFunction.IndexValue, Src("/Input/Case/Item/Id"), Src("/Input/Case"), Const("1"), Src("/Input/Case/Item"))), StringComparison.Ordinal);
        Assert.Contains("pairs of a source path", Message(Fn(XmlMappingFunction.IndexValue, Const("x"), Src("/Input/Case"), Const("1"))), StringComparison.Ordinal);
        Assert.Contains("must be an ancestor", Message(Fn(XmlMappingFunction.IndexValue, Src("/Input/Case/Item/Id"), Src("/Input/Other"), Const("1"))), StringComparison.Ordinal);
        Assert.Contains("outermost first", Message(Fn(XmlMappingFunction.IndexValue, Src("/Input/Case/Item/Id"), Src("/Input/Case/Item"), Const("1"), Src("/Input/Case"), Const("1"))), StringComparison.Ordinal);
        var inCondition = new XmlMappingDefinition
        {
            Version = 2, TargetRoot = "Output",
            Fields = [new() { TargetPath = "A", Expression = Const("x"), Condition = Fn(XmlMappingFunction.LogicalEq, Fn(XmlMappingFunction.IndexValue, Src("/Input/Case/Item/Id"), Src("/Input/Case/Item"), Src("/Input/Idx")), Const("a1")) }]
        };
        Assert.Contains("cannot be used in a condition", Assert.Throws<ArgumentException>(() => new XmlMappingEngine(XmlMappingTests.Json(inCondition))).Message);
        var self = new XmlMappingDefinition
        {
            Version = 2, TargetRoot = "Output",
            Repeats = [new() { SourcePath = "/Input/Case", TargetPath = "C" }],
            Fields = [new() { TargetPath = "C/X", Expression = Fn(XmlMappingFunction.IndexValue, Src("/Input/Case/Item/Id"), Src("/Input/Case"), Const("1")) }]
        };
        Assert.Contains("must be an ancestor", Assert.Throws<ArgumentException>(() => new XmlMappingEngine(XmlMappingTests.Json(self))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void GeneratedStylesheet_DeclaresTheFunctionNamespaceOnlyWhenUsed()
    {
        var used = new XmlMappingEngine(XmlMappingTests.Json(Map(Fn(XmlMappingFunction.StringSize, Const("a"))))).Xslt;
        Assert.Contains(XmlMappingFunctions.Namespace, used);
        var plain = new XmlMappingEngine(XmlMappingTests.Json(new XmlMappingDefinition { TargetRoot = "O", Fields = [new() { Constant = "x", TargetPath = "A" }] })).Xslt;
        Assert.DoesNotContain(XmlMappingFunctions.Namespace, plain);
    }

    [Fact]
    public void ContextSupport_PreservesExistingPublicConstructorSignatures()
    {
        Assert.NotNull(typeof(XmlMappingEngine).GetConstructor([typeof(string), typeof(TimeProvider), typeof(bool)]));
        Assert.NotNull(typeof(XmlMappingFunctions).GetConstructor([typeof(TimeProvider)]));
    }

    [Fact]
    public void GeneratedStylesheet_UsesExplicitContextExtensionObject()
    {
        var json = XmlMappingTests.Json(Map(Fn(XmlMappingFunction.ExecutionId)));
        var context = new Mulse.Modules.Execution.FlowExecutionContext("flow", "run<&", DateTimeOffset.UnixEpoch);
        var engine = new XmlMappingEngine(json, timeProvider: null, allowStubs: false, executionContext: context);
        var transform = new System.Xml.Xsl.XslCompiledTransform();
        using var stylesheet = System.Xml.XmlReader.Create(new StringReader(engine.Xslt));
        transform.Load(stylesheet);
        var arguments = new System.Xml.Xsl.XsltArgumentList();
        arguments.AddExtensionObject(XmlMappingFunctions.Namespace, new XmlMappingFunctions(TimeProvider.System, context));
        using var input = System.Xml.XmlReader.Create(new StringReader("<Input/>"));
        using var output = new StringWriter();
        transform.Transform(input, arguments, output);
        Assert.True(XNode.DeepEquals(XDocument.Parse(engine.Transform("<Input/>", TestContext.Current.CancellationToken)), XDocument.Parse(output.ToString())));
        Assert.Equal("run<&", XDocument.Parse(output.ToString()).Root!.Element("Result")!.Value);
    }

    [Fact]
    public void Definitions_RoundTripThroughJsonWithNamedFunctions()
    {
        var json = XmlMappingTests.Json(Map(Fn(XmlMappingFunction.StringLeft, Src("/Input/A"), Const("2"))));
        Assert.Contains("\"StringLeft\"", json);
        Assert.Equal("ab", XDocument.Parse(new XmlMappingEngine(json).Transform("<Input><A>abc</A></Input>", cancellationToken: TestContext.Current.CancellationToken)).Root!.Element("Result")!.Value);
    }

    public static IEnumerable<object[]> InvalidDefinitions()
    {
        yield return [Map(Fn(XmlMappingFunction.StringLeft, Const("a"))), "takes 2"];
        yield return [Map(Fn(XmlMappingFunction.StringConcat, Const("a"))), "takes 2 to 32"];
        yield return [Map(Fn(XmlMappingFunction.DateCurrentDate, Const("a"))), "takes 0"];
        yield return [Map(Fn((XmlMappingFunction)999)), "supported function"];
        yield return [Map(new() { Kind = XmlValueExpressionKind.Function }), "supported function"];
        yield return [Map(Src("Input/A")), "Source paths must be absolute"];
        yield return [Map(new() { Kind = XmlValueExpressionKind.Source }), "source node"];
        yield return [Map(new() { Kind = XmlValueExpressionKind.Constant }), "invalid constant"];
        yield return [Map(Const(new string('x', 4097))), "invalid constant"];
        yield return [Map(new() { Kind = XmlValueExpressionKind.Constant, Constant = "a", SourcePath = "/Input/A" }), "invalid constant"];
        yield return [Map(Fn(XmlMappingFunction.StringSize, Src("/Input/A")) with { Constant = "x" }), "supported function"];
        var deep = Const("x");
        for (var index = 0; index < 16; index++) deep = Fn(XmlMappingFunction.StringUpperCase, deep);
        yield return [Map(deep), "exceeds"];
        yield return [Map(Fn(XmlMappingFunction.StringConcat, [.. Enumerable.Range(0, 32).Select(_ => Fn(XmlMappingFunction.StringUpperCase, Fn(XmlMappingFunction.StringUpperCase, Fn(XmlMappingFunction.StringUpperCase, Const("x")))))])), "exceeds"];
        yield return [Map(Const("x")) with { Version = 1 }, "requires version 2"];
        yield return [Map(Const("x")) with { Fields = [new() { TargetPath = "R", Expression = Const("x"), SourcePath = "/Input/A" }] }, "expression"];
        yield return [Map(Const("x")) with { Fields = [new() { TargetPath = "R", Expression = Const("x"), Constant = "y" }] }, "either a source path or a constant|expression"];
        yield return [Map(Const("x")) with { Fields = [new() { TargetPath = "R", Expression = Const("x"), MissingValueBehavior = MissingXmlValueBehavior.Omit }] }, "expression"];
        yield return [Map(Const("x")) with { Namespaces = new() { ["mulse-fn"] = "urn:other" } }, "reserved"];
        yield return [Map(Const("x")) with { Namespaces = new() { ["f"] = XmlMappingFunctions.Namespace } }, "reserved"];
    }

    [Theory]
    [MemberData(nameof(InvalidDefinitions))]
    public void InvalidExpressions_FailExplicitly(XmlMappingDefinition map, string expectedMessage)
    {
        var exception = Assert.ThrowsAny<Exception>(() => new XmlMappingEngine(XmlMappingTests.Json(map)));
        Assert.Matches(expectedMessage, exception.Message);
    }

    [Fact]
    public void Catalog_HasAnArityForEveryFunction()
    {
        foreach (var function in Enum.GetValues<XmlMappingFunction>())
        {
            var (min, max) = XmlMappingFunctionCatalog.Arity(function);
            Assert.InRange(min, 0, max);
        }
    }
}
