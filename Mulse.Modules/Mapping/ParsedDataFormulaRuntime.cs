using System.Globalization;
using System.Text.Json.Nodes;

namespace Mulse.Modules.Mapping;

internal static class ParsedDataFormulaRuntime
{
    public const int MaxDepth = ParsedDataFormulaCatalog.MaxDepth;
    public const int MaxNodes = ParsedDataFormulaCatalog.MaxNodes;
    public const int MaxCustomFunctions = ParsedDataFormulaCatalog.MaxCustomFunctions;
    public const int MaxCustomParameters = ParsedDataFormulaCatalog.MaxCustomParameters;
    private const int MaxExpandedNodes = 512;
    private const int MaxExpandedDepth = 64;

    private static readonly IReadOnlyDictionary<string, (int Min, int Max)> Arity = new Dictionary<string, (int, int)>(StringComparer.Ordinal)
    {
        ["StringLeft"] = (2, 2), ["StringRight"] = (2, 2), ["StringSize"] = (1, 1), ["StringConcat"] = (2, 32), ["StringUpperCase"] = (1, 1),
        ["MathInt"] = (1, 1), ["MathDivide"] = (2, 2), ["DateCurrentDate"] = (0, 0), ["DateCurrentDateTime"] = (0, 0),
        ["UtcDate"] = (0, 0), ["UtcTime"] = (0, 0), ["UtcDateTime"] = (0, 0), ["FlowId"] = (0, 0), ["ExecutionId"] = (0, 0),
        ["ExecutionStartUtc"] = (0, 0), ["LogicalGt"] = (2, 2), ["LogicalEq"] = (2, 2), ["LogicalNe"] = (2, 2), ["LogicalAnd"] = (2, 16),
        ["LogicalExistence"] = (1, 1), ["NewGuid"] = (0, 0), ["DateNow"] = (1, 1), ["DateReformat"] = (3, 3), ["DateValid"] = (2, 2),
        ["Conditional"] = (3, 3), ["LogicalOr"] = (2, 16), ["LogicalNot"] = (1, 1), ["StringLowerCase"] = (1, 1), ["StringTrim"] = (1, 1),
        ["StringReplace"] = (3, 3), ["StringSubstring"] = (3, 3), ["StringContains"] = (2, 2), ["MathAbs"] = (1, 1), ["MathAdd"] = (2, 16),
        ["MathSubtract"] = (2, 16), ["MathMultiply"] = (2, 16), ["LogicalGte"] = (2, 2), ["LogicalLt"] = (2, 2), ["LogicalLte"] = (2, 2),
        ["StringTrimLeft"] = (1, 1), ["StringTrimRight"] = (1, 1), ["RecordCount"] = (1, 1), ["RecordPosition"] = (1, 1),
        ["IndexValue"] = (3, 17), ["CumulativeSum"] = (1, 3), ["CumulativeAverage"] = (1, 3), ["CumulativeMin"] = (1, 3),
        ["CumulativeMax"] = (1, 3), ["CumulativeConcat"] = (1, 3), ["AnyRecord"] = (2, 2), ["RootScope"] = (1, 1), ["ParentScope"] = (1, 1)
    };

    private static readonly IReadOnlyDictionary<string, (string Module, string Operation)> ScalarOperations = new Dictionary<string, (string, string)>(StringComparer.Ordinal)
    {
        ["StringLeft"] = ("scalar-string-math-transform", "string-left"), ["StringRight"] = ("scalar-string-math-transform", "string-right"),
        ["StringSize"] = ("scalar-string-math-transform", "string-size"), ["StringConcat"] = ("scalar-string-math-transform", "string-concat"),
        ["StringUpperCase"] = ("scalar-string-math-transform", "string-upper"), ["StringLowerCase"] = ("scalar-string-math-transform", "string-lower"),
        ["StringTrim"] = ("scalar-string-math-transform", "string-trim"), ["StringTrimLeft"] = ("scalar-string-math-transform", "string-trim-left"),
        ["StringTrimRight"] = ("scalar-string-math-transform", "string-trim-right"), ["StringSubstring"] = ("scalar-string-math-transform", "string-substring"),
        ["StringContains"] = ("scalar-string-math-transform", "string-contains"), ["StringReplace"] = ("scalar-string-math-transform", "string-replace"),
        ["MathInt"] = ("scalar-string-math-transform", "math-int"), ["MathAbs"] = ("scalar-string-math-transform", "math-abs"),
        ["MathDivide"] = ("scalar-string-math-transform", "math-divide"), ["MathAdd"] = ("scalar-string-math-transform", "math-add"),
        ["MathSubtract"] = ("scalar-string-math-transform", "math-subtract"), ["MathMultiply"] = ("scalar-string-math-transform", "math-multiply")
    };

    private static readonly IReadOnlyDictionary<string, string> LogicalOperations = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["LogicalAnd"] = "and", ["LogicalOr"] = "or", ["LogicalNot"] = "not", ["LogicalGt"] = "gt", ["LogicalGte"] = "gte",
        ["LogicalLt"] = "lt", ["LogicalLte"] = "lte", ["LogicalEq"] = "eq", ["LogicalNe"] = "ne", ["StringContains"] = "contains"
    };

    public static string? ModuleFor(string function)
    {
        if (ScalarOperations.TryGetValue(function, out var scalar)) return scalar.Module;
        if (LogicalOperations.ContainsKey(function)) return "logical-transform";
        return function switch
        {
            "DateReformat" => "date-reformat-transform",
            "DateValid" => "date-valid-transform",
            "DateCurrentDate" or "DateCurrentDateTime" or "UtcDate" or "UtcTime" or "UtcDateTime" or "FlowId" or "ExecutionId"
                or "ExecutionStartUtc" or "DateNow" or "NewGuid" => "runtime-value-transform",
            _ => null
        };
    }

    public static bool IsBuiltIn(string name) => Arity.ContainsKey(name);

    public static void Validate(IReadOnlyList<ParsedDataFormulaFunction> functions, IReadOnlyList<ParsedDataFieldMap> fields)
    {
        if (functions is null || functions.Count > MaxCustomFunctions) throw new ArgumentException($"A mapping supports at most {MaxCustomFunctions} formula functions.");
        var definitions = new Dictionary<string, ParsedDataFormulaFunction>(StringComparer.Ordinal);
        foreach (var function in functions)
        {
            if (function is null || !IsIdentifier(function.Name) || IsBuiltIn(function.Name) || !definitions.TryAdd(function.Name, function))
                throw new ArgumentException($"Formula function '{function?.Name}' needs a unique non-built-in identifier.");
            if (function.Parameters is null || function.Parameters.Count > MaxCustomParameters || (function.Description?.Length ?? 0) > ParsedDataFormulaCatalog.MaxDescriptionLength
                || (function.OriginalSource?.Length ?? 0) > ParsedDataFormulaCatalog.MaxOriginalSourceLength || (function.OriginalSourceLanguage?.Length ?? 0) > 32
                || function.Usages is null || function.Usages.Count > ParsedDataFormulaCatalog.MaxUsages || function.Usages.Any(usage => usage is null || usage.Length > ParsedDataFormulaCatalog.MaxUsageLength)
                || function.Parameters.Any(parameter => parameter is null || !IsIdentifier(parameter.Name) || (parameter.Description?.Length ?? 0) > ParsedDataFormulaCatalog.MaxDescriptionLength)
                || function.Parameters.Select(parameter => parameter.Name).Distinct(StringComparer.Ordinal).Count() != function.Parameters.Count)
                throw new ArgumentException($"Formula function '{function.Name}' exceeds limits or has invalid parameters/documentation.");
        }
        foreach (var function in functions.Where(function => function.Body is not null))
        {
            var seen = 0;
            ValidateExpression(function.Body!, definitions, function.Parameters.Select(parameter => parameter.Name).ToHashSet(StringComparer.Ordinal), ref seen, 1, function.Name);
        }
        foreach (var field in fields) ValidateFields(field, definitions);
        var active = new HashSet<string>(StringComparer.Ordinal);
        var complete = new HashSet<string>(StringComparer.Ordinal);
        foreach (var function in functions) Visit(function);

        void Visit(ParsedDataFormulaFunction function)
        {
            if (complete.Contains(function.Name) || function.Body is null) return;
            if (!active.Add(function.Name)) throw new ArgumentException($"Formula function '{function.Name}' participates in a recursive cycle.");
            foreach (var name in CalledFunctions(function.Body)) Visit(definitions[name]);
            active.Remove(function.Name);
            complete.Add(function.Name);
        }
    }

    public static IEnumerable<string> Modules(IEnumerable<ParsedDataFieldMap> fields, IReadOnlyList<ParsedDataFormulaFunction> functions)
    {
        var definitions = functions.ToDictionary(function => function.Name, StringComparer.Ordinal);
        foreach (var field in fields.SelectMany(FlattenFields))
        foreach (var expression in new[] { field.Formula, field.FormulaCondition, field.ItemCondition }.Where(expression => expression is not null))
        {
            foreach (var name in CalledBuiltIns(expression!))
                if (ModuleFor(name) is { } module) yield return module;
            foreach (var functionName in CalledFunctions(expression!))
                foreach (var module in FunctionModules(functionName, definitions, new HashSet<string>(StringComparer.Ordinal))) yield return module;
        }
    }

    public static async Task<JsonNode?> EvaluateAsync(ParsedDataFormulaExpression expression, IReadOnlyList<ParsedDataFormulaFunction> functions,
        JsonNode? current, JsonNode? parent, JsonNode? root, IReadOnlyList<ParsedDataFormulaRepeatScope> repeatScopes,
        Func<string, List<JsonNode?>, Dictionary<string, string>, Task<JsonNode?>> invoke, Action tick, CancellationToken cancellationToken)
    {
        var definitions = functions.ToDictionary(function => function.Name, StringComparer.Ordinal);
        var counter = new ExpansionCounter();
        var value = await Evaluate(expression, definitions, new Dictionary<string, BoundArgument>(StringComparer.Ordinal), current, parent, root, repeatScopes,
            invoke, tick, cancellationToken, new HashSet<string>(StringComparer.Ordinal), 1, counter).ConfigureAwait(false);
        if ((value?.ToJsonString().Length ?? 4) > ParsedDataMapping.MaxOutputCharacters)
            throw new ArgumentException($"Formula output exceeds {ParsedDataMapping.MaxOutputCharacters} characters.");
        return value;
    }

    private sealed record BoundArgument(ParsedDataFormulaExpression Expression, JsonNode? Current, JsonNode? Parent, JsonNode? Root,
        IReadOnlyList<ParsedDataFormulaRepeatScope> RepeatScopes, IReadOnlyDictionary<string, BoundArgument> Environment);
    private sealed class ExpansionCounter { public int Nodes { get; set; } }

    private static async Task<JsonNode?> Evaluate(ParsedDataFormulaExpression expression, IReadOnlyDictionary<string, ParsedDataFormulaFunction> functions,
        IReadOnlyDictionary<string, BoundArgument> environment, JsonNode? current, JsonNode? parent, JsonNode? root, IReadOnlyList<ParsedDataFormulaRepeatScope> repeatScopes,
        Func<string, List<JsonNode?>, Dictionary<string, string>, Task<JsonNode?>> invoke, Action tick, CancellationToken token, HashSet<string> active,
        int depth, ExpansionCounter counter)
    {
        token.ThrowIfCancellationRequested();
        if (depth > MaxExpandedDepth || ++counter.Nodes > MaxExpandedNodes)
            throw new ArgumentException($"Formula expansion exceeds {MaxExpandedNodes} nodes or {MaxExpandedDepth} levels.");
        switch (expression.Kind)
        {
            case "Source":
                if (ParsedDataMapping.TryRead(current, expression.SourcePath!, out var source, cancellationToken: token)) return ToFormulaText(source, token);
                return JsonValue.Create(string.Empty);
            case "Constant": return JsonValue.Create(expression.Constant);
            case "Parameter":
                if (!environment.TryGetValue(expression.Name!, out var bound)) throw new ArgumentException($"Unknown formula parameter '${expression.Name}'.");
                return await Evaluate(bound.Expression, functions, bound.Environment, bound.Current, bound.Parent, bound.Root, bound.RepeatScopes,
                    invoke, tick, token, active, depth + 1, counter).ConfigureAwait(false);
            case "Custom":
            {
                var function = functions[expression.Name!];
                if (function.Body is null) throw new ArgumentException($"Custom formula function '{function.Name}' is an unimplemented stub. Supply a formula before running this map.");
                if (!active.Add(function.Name)) throw new ArgumentException($"Custom formula function '{function.Name}' participates in a recursive cycle.");
                try
                {
                    var bindings = function.Parameters.Zip(expression.Arguments).ToDictionary(pair => pair.First.Name,
                        pair => new BoundArgument(pair.Second, current, parent, root, repeatScopes, environment), StringComparer.Ordinal);
                    return await Evaluate(function.Body, functions, bindings, current, parent, root, repeatScopes, invoke, tick, token, active, depth + 1, counter).ConfigureAwait(false);
                }
                finally { active.Remove(function.Name); }
            }
            case "Function": return await EvaluateFunction(expression, functions, environment, current, parent, root, repeatScopes, invoke, tick, token, active, depth, counter).ConfigureAwait(false);
            default: throw new ArgumentException($"Unknown formula expression kind '{expression.Kind}'.");
        }
    }

    private static async Task<JsonNode?> EvaluateFunction(ParsedDataFormulaExpression expression, IReadOnlyDictionary<string, ParsedDataFormulaFunction> functions,
        IReadOnlyDictionary<string, BoundArgument> environment, JsonNode? current, JsonNode? parent, JsonNode? root, IReadOnlyList<ParsedDataFormulaRepeatScope> repeatScopes,
        Func<string, List<JsonNode?>, Dictionary<string, string>, Task<JsonNode?>> invoke, Action tick, CancellationToken token, HashSet<string> active,
        int depth, ExpansionCounter counter)
    {
        var name = expression.Function!;
        if (name is "RootScope" or "ParentScope")
            return await Evaluate(expression.Arguments[0], functions, environment, name == "RootScope" ? root : parent, parent, root, repeatScopes,
                invoke, tick, token, active, depth + 1, counter).ConfigureAwait(false);
        if (name == "LogicalExistence")
        {
            var source = ResolveSource(expression.Arguments[0], environment, current, parent, root, repeatScopes);
            return BoolText(ParsedDataMapping.TryRead(source.Current, source.Path, out _, cancellationToken: token));
        }
        if (name == "RecordCount")
        {
            var source = ResolveSource(expression.Arguments[0], environment, current, parent, root, repeatScopes);
            if (source.RepeatScopes.Any(scope => scope.SourcePath == source.Path))
                throw new ArgumentException($"RecordCount source '{source.Path}' is the repeating record the target sits in; count a different path.");
            var found = ParsedDataMapping.TryRead(source.Current, source.Path, out var selected, cancellationToken: token);
            var count = !found ? 0 : selected is JsonArray array ? array.Count : 1;
            return JsonValue.Create(count.ToString(CultureInfo.InvariantCulture));
        }
        if (name == "RecordPosition")
        {
            var source = ResolveSource(expression.Arguments[0], environment, current, parent, root, repeatScopes);
            var repeat = source.RepeatScopes.LastOrDefault(scope => scope.SourcePath == source.Path)
                ?? throw new ArgumentException($"RecordPosition source '{source.Path}' is not an enclosing repeat of its target.");
            return JsonValue.Create((repeat.Index + 1).ToString(CultureInfo.InvariantCulture));
        }
        if (name == "AnyRecord")
            return await EvaluateAnyRecord(expression.Arguments, functions, environment, current, parent, root, repeatScopes,
                invoke, tick, token, active, depth, counter).ConfigureAwait(false);
        if (name.StartsWith("Cumulative", StringComparison.Ordinal))
            return await EvaluateCumulative(name, expression.Arguments, functions, environment, current, parent, root, repeatScopes, invoke, tick, token, active, depth, counter).ConfigureAwait(false);
        if (name == "IndexValue")
            return await EvaluateIndexValue(expression.Arguments, functions, environment, current, parent, root, repeatScopes, invoke, tick, token, active, depth, counter).ConfigureAwait(false);
        var arguments = new List<JsonNode?>(expression.Arguments.Count);
        foreach (var argument in expression.Arguments)
            arguments.Add(await Evaluate(argument, functions, environment, current, parent, root, repeatScopes, invoke, tick, token, active, depth + 1, counter).ConfigureAwait(false));
        if (name == "Conditional") return IsTrue(arguments[0], token) ? arguments[1]?.DeepClone() : arguments[2]?.DeepClone();
        if (ScalarOperations.TryGetValue(name, out var scalar))
        {
            var result = await invoke(scalar.Module, arguments, new() { ["operation"] = scalar.Operation }).ConfigureAwait(false);
            return name == "StringContains" ? BoolText(result is JsonValue value && value.TryGetValue<bool>(out var contains) && contains) : result;
        }
        if (LogicalOperations.TryGetValue(name, out var logical))
        {
            var result = await invoke("logical-transform", arguments, new() { ["operation"] = logical }).ConfigureAwait(false);
            return BoolText(result is JsonValue value && value.TryGetValue<bool>(out var boolean) && boolean);
        }
        if (name is "DateReformat" or "DateValid")
        {
            var result = await invoke(name == "DateReformat" ? "date-reformat-transform" : "date-valid-transform", arguments, []).ConfigureAwait(false);
            return name == "DateValid" ? BoolText(result is JsonValue value && value.TryGetValue<bool>(out var valid) && valid) : result;
        }
        if (name is "DateCurrentDate" or "DateCurrentDateTime" or "UtcDate" or "UtcTime" or "UtcDateTime" or "FlowId" or "ExecutionId" or "ExecutionStartUtc" or "NewGuid" or "DateNow")
        {
            var valueName = name switch
            {
                "DateCurrentDate" => "local-date", "DateCurrentDateTime" => "local-date-time", "UtcDate" => "utc-date", "UtcTime" => "utc-time",
                "UtcDateTime" => "utc-date-time", "FlowId" => "flow-id", "ExecutionId" => "execution-id", "ExecutionStartUtc" => "execution-start-utc",
                "NewGuid" => "new-guid", _ => "date-now"
            };
            var settings = new Dictionary<string, string>(StringComparer.Ordinal) { ["value"] = valueName };
            if (name == "DateNow") settings["format"] = ParsedDataFormulaValues.ToText(arguments[0], token) ?? string.Empty;
            return await invoke("runtime-value-transform", [], settings).ConfigureAwait(false);
        }
        throw new ArgumentException($"Formula function '{name}' is not supported by the shared mapping engine.");
    }

    private static async Task<JsonNode?> EvaluateAnyRecord(IReadOnlyList<ParsedDataFormulaExpression> arguments,
        IReadOnlyDictionary<string, ParsedDataFormulaFunction> functions, IReadOnlyDictionary<string, BoundArgument> environment,
        JsonNode? current, JsonNode? parent, JsonNode? root, IReadOnlyList<ParsedDataFormulaRepeatScope> repeatScopes,
        Func<string, List<JsonNode?>, Dictionary<string, string>, Task<JsonNode?>> invoke, Action tick, CancellationToken token,
        HashSet<string> active, int depth, ExpansionCounter counter)
    {
        var source = ResolveSource(arguments[0], environment, current, parent, root, repeatScopes);
        if (!ParsedDataMapping.TryRead(source.Current, source.Path, out var selected,
                asCollection: StructuredXml.IsStructuredPath(source.Path), cancellationToken: token))
            return BoolText(false);
        var records = selected as JsonArray ?? new JsonArray(selected?.DeepClone());
        var matches = 0;
        for (var index = 0; index < records.Count; index++)
        {
            tick();
            var record = records[index];
            var recordScope = new ParsedDataFormulaRepeatScope(source.Path, source.Current, records, index);
            var condition = await Evaluate(arguments[1], functions, environment, record, source.Current, root,
                source.RepeatScopes.Append(recordScope).ToArray(), invoke, tick, token, active, depth + 1, counter).ConfigureAwait(false);
            if (!IsExactTrue(condition, token)) continue;
            if (++matches > 1) throw new ArgumentException($"AnyRecord source '{source.Path}' matched more than one record.");
        }
        return BoolText(matches == 1);
    }

    private sealed record ResolvedSource(string Path, JsonNode? Current, IReadOnlyList<ParsedDataFormulaRepeatScope> RepeatScopes);

    private static ResolvedSource ResolveSource(ParsedDataFormulaExpression expression, IReadOnlyDictionary<string, BoundArgument> environment,
        JsonNode? current, JsonNode? parent, JsonNode? root, IReadOnlyList<ParsedDataFormulaRepeatScope> repeatScopes)
    {
        while (expression.Kind == "Parameter")
        {
            if (expression.Name is null || !environment.TryGetValue(expression.Name, out var bound))
                throw new ArgumentException($"Unknown formula parameter '${expression.Name}'.");
            expression = bound.Expression;
            environment = bound.Environment;
            current = bound.Current; parent = bound.Parent; root = bound.Root; repeatScopes = bound.RepeatScopes;
        }
        if (expression.Kind != "Source" || string.IsNullOrWhiteSpace(expression.SourcePath))
            throw new ArgumentException("This formula function requires a source path.");
        return new(expression.SourcePath, current, repeatScopes);
    }

    private static async Task<JsonNode?> EvaluateCumulative(string name, IReadOnlyList<ParsedDataFormulaExpression> arguments,
        IReadOnlyDictionary<string, ParsedDataFormulaFunction> functions, IReadOnlyDictionary<string, BoundArgument> environment,
        JsonNode? current, JsonNode? parent, JsonNode? root, IReadOnlyList<ParsedDataFormulaRepeatScope> repeatScopes,
        Func<string, List<JsonNode?>, Dictionary<string, string>, Task<JsonNode?>> invoke, Action tick, CancellationToken token,
        HashSet<string> active, int depth, ExpansionCounter counter)
    {
        var source = ResolveSource(arguments[0], environment, current, parent, root, repeatScopes);
        var values = new List<JsonNode?>();
        if (arguments.Count == 1)
        {
            if (ParsedDataMapping.TryRead(source.Current, source.Path, out var selected, cancellationToken: token))
            {
                if (selected is JsonArray array)
                {
                    foreach (var item in array) { tick(); token.ThrowIfCancellationRequested(); values.Add(item); }
                }
                else values.Add(selected);
            }
        }
        else
        {
            if (!ParsedDataMapping.TryRead(source.Current, source.Path, out var selected, cancellationToken: token))
                return Aggregate(name, values, token);
            var records = selected as JsonArray ?? new JsonArray(selected?.DeepClone());
            if (repeatScopes.Any(scope => scope.SourcePath == source.Path))
                throw new ArgumentException($"{name} source '{source.Path}' is the repeating record the target sits in; fold a different path.");
            for (var index = 0; index < records.Count; index++)
            {
                tick();
                token.ThrowIfCancellationRequested();
                var item = records[index];
                var frame = new ParsedDataFormulaRepeatScope(source.Path, source.Current, records, index);
                var scopedRepeats = repeatScopes.Append(frame).ToArray();
                var scopedEnvironment = RebindEnvironment(environment, item, source.Current, root, scopedRepeats);
                if (arguments.Count == 3)
                {
                    var condition = await Evaluate(arguments[1], functions, scopedEnvironment, item, source.Current, root, scopedRepeats,
                        invoke, tick, token, active, depth + 1, counter).ConfigureAwait(false);
                    if (!IsExactTrue(condition, token)) continue;
                }
                values.Add(await Evaluate(arguments[^1], functions, scopedEnvironment, item, source.Current, root, scopedRepeats,
                    invoke, tick, token, active, depth + 1, counter).ConfigureAwait(false));
            }
        }
        return Aggregate(name, values, token);
    }

    private static IReadOnlyDictionary<string, BoundArgument> RebindEnvironment(IReadOnlyDictionary<string, BoundArgument> environment,
        JsonNode? current, JsonNode? parent, JsonNode? root, IReadOnlyList<ParsedDataFormulaRepeatScope> repeatScopes)
        => environment.ToDictionary(pair => pair.Key, pair => Rebind(pair.Value, current, parent, root, repeatScopes), StringComparer.Ordinal);

    private static BoundArgument Rebind(BoundArgument argument, JsonNode? current, JsonNode? parent, JsonNode? root,
        IReadOnlyList<ParsedDataFormulaRepeatScope> repeatScopes)
        => argument with { Current = current, Parent = parent, Root = root, RepeatScopes = repeatScopes,
            Environment = RebindEnvironment(argument.Environment, current, parent, root, repeatScopes) };

    private static JsonNode Aggregate(string name, IReadOnlyList<JsonNode?> values, CancellationToken token)
    {
        if (name == "CumulativeConcat") return JsonValue.Create(string.Concat(values.Select(value => ParsedDataFormulaValues.ToText(value, token) ?? string.Empty)))!;
        var numbers = new List<double>(values.Count);
        foreach (var value in values)
        {
            if (!double.TryParse(ParsedDataFormulaValues.ToText(value, token), NumberStyles.AllowThousands | NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                return JsonValue.Create(string.Empty);
            numbers.Add(number);
        }
        if (name == "CumulativeSum") return JsonValue.Create((numbers.Count == 0 ? 0d : numbers.Sum()).ToString("G15", CultureInfo.InvariantCulture));
        if (numbers.Count == 0) return JsonValue.Create(string.Empty);
        var result = name switch
        {
            "CumulativeAverage" => numbers.Average(), "CumulativeMin" => numbers.Min(), "CumulativeMax" => numbers.Max(),
            _ => throw new ArgumentException($"Unknown cumulative function '{name}'.")
        };
        return JsonValue.Create(result.ToString("G15", CultureInfo.InvariantCulture));
    }

    private static async Task<JsonNode?> EvaluateIndexValue(IReadOnlyList<ParsedDataFormulaExpression> arguments,
        IReadOnlyDictionary<string, ParsedDataFormulaFunction> functions, IReadOnlyDictionary<string, BoundArgument> environment,
        JsonNode? current, JsonNode? parent, JsonNode? root, IReadOnlyList<ParsedDataFormulaRepeatScope> repeatScopes,
        Func<string, List<JsonNode?>, Dictionary<string, string>, Task<JsonNode?>> invoke, Action tick, CancellationToken token,
        HashSet<string> active, int depth, ExpansionCounter counter)
    {
        var valueSource = ResolveSource(arguments[0], environment, current, parent, root, repeatScopes);
        var selectedContext = valueSource.Current;
        var remainingValuePath = valueSource.Path;
        var previousLevel = string.Empty;
        for (var position = 1; position < arguments.Count; position += 2)
        {
            tick();
            token.ThrowIfCancellationRequested();
            var level = ResolveSource(arguments[position], environment, current, parent, root, repeatScopes);
            var relativeLevel = RelativePath(level.Path, previousLevel);
            var indexValue = await Evaluate(arguments[position + 1], functions, environment, current, parent, root, repeatScopes,
                invoke, tick, token, active, depth + 1, counter).ConfigureAwait(false);
            var text = ParsedDataFormulaValues.ToText(indexValue, token);
            if (!double.TryParse(text, NumberStyles.AllowThousands | NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                || number < 1 || number != Math.Truncate(number) || number > int.MaxValue) return JsonValue.Create(string.Empty);
            if (!ParsedDataMapping.TryRead(selectedContext, relativeLevel, out var selected, asCollection: StructuredXml.IsStructuredPath(relativeLevel), cancellationToken: token))
                return JsonValue.Create(string.Empty);
            var records = selected as JsonArray ?? level.RepeatScopes.LastOrDefault(scope => scope.SourcePath == level.Path)?.Records;
            if (records is null || (int)number > records.Count) return JsonValue.Create(string.Empty);
            selectedContext = records[(int)number - 1];
            remainingValuePath = RelativePath(remainingValuePath, relativeLevel);
            previousLevel = level.Path;
        }
        if (remainingValuePath.Length == 0) return ToFormulaText(selectedContext, token);
        return ParsedDataMapping.TryRead(selectedContext, remainingValuePath, out var value, cancellationToken: token) ? ToFormulaText(value, token) : JsonValue.Create(string.Empty);
    }

    private static string RelativePath(string path, string parent)
    {
        if (parent.Length == 0) return path;
        if (path == parent) return StructuredXml.IsStructuredPath(path) ? "xml:/" : string.Empty;
        if (!path.StartsWith(parent + "/", StringComparison.Ordinal))
            throw new ArgumentException($"IndexValue path '{path}' is not nested below '{parent}'.");
        var remainder = path[(parent.Length + 1)..];
        return StructuredXml.IsStructuredPath(path) ? "xml:/" + remainder : "/" + remainder;
    }

    private static JsonNode ToFormulaText(JsonNode? value, CancellationToken token)
    {
        if (value is JsonArray array) value = array.FirstOrDefault();
        return JsonValue.Create(ParsedDataFormulaValues.ToText(value, token) ?? string.Empty);
    }

    private static JsonNode BoolText(bool value) => JsonValue.Create(value ? "true" : "false");

    internal static bool IsTrue(JsonNode? value, CancellationToken token)
    {
        var text = ParsedDataFormulaValues.ToText(value, token)?.Trim();
        if (string.Equals(text, "true", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(text, "false", StringComparison.OrdinalIgnoreCase)) return false;
        return double.TryParse(text, NumberStyles.AllowThousands | NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && number > 0;
    }

    internal static bool IsExactTrue(JsonNode? value, CancellationToken token)
        => string.Equals(ParsedDataFormulaValues.ToText(value, token), "true", StringComparison.Ordinal);

    private static void ValidateFields(ParsedDataFieldMap field, IReadOnlyDictionary<string, ParsedDataFormulaFunction> functions)
    {
        if (field.Kind == "Formula")
        {
            if (field.Formula is null) throw new ArgumentException($"Formula mapping '{field.TargetPath}' needs an expression.");
            var count = 0;
            ValidateExpression(field.Formula, functions, null, ref count, 1, field.TargetPath);
        }
        if (field.FormulaCondition is not null)
        {
            var count = 0;
            ValidateExpression(field.FormulaCondition, functions, null, ref count, 1, field.TargetPath + " condition");
        }
        if (field.ItemCondition is not null)
        {
            var count = 0;
            ValidateExpression(field.ItemCondition, functions, null, ref count, 1, field.TargetPath + " item condition");
        }
        foreach (var child in field.Fields) ValidateFields(child, functions);
    }

    private static void ValidateExpression(ParsedDataFormulaExpression expression, IReadOnlyDictionary<string, ParsedDataFormulaFunction> functions,
        IReadOnlySet<string>? parameters, ref int nodes, int depth, string target)
    {
        if (expression is null || depth > MaxDepth || ++nodes > MaxNodes || expression.Arguments is null)
            throw new ArgumentException($"Formula for '{target}' exceeds {MaxNodes} nodes or depth {MaxDepth}, or has an invalid node.");
        switch (expression.Kind)
        {
            case "Source":
                if (parameters is not null || string.IsNullOrWhiteSpace(expression.SourcePath) || expression.Constant is not null || expression.Function is not null || expression.Name is not null || expression.Arguments.Count != 0)
                    throw new ArgumentException($"Formula source in '{target}' is invalid; custom function bodies may only use parameters.");
                _ = ParsedDataMapping.ValidateSourcePath(expression.SourcePath);
                return;
            case "Constant":
                if (expression.Constant is null || expression.Constant.Length > ParsedDataFormulaCatalog.MaxConstantLength || expression.SourcePath is not null || expression.Function is not null || expression.Name is not null || expression.Arguments.Count != 0)
                    throw new ArgumentException($"Formula constant in '{target}' must be text of at most {ParsedDataFormulaCatalog.MaxConstantLength} characters.");
                return;
            case "Parameter":
                if (parameters is null || expression.Name is null || !parameters.Contains(expression.Name) || expression.SourcePath is not null || expression.Constant is not null || expression.Function is not null || expression.Arguments.Count != 0)
                    throw new ArgumentException($"Formula '{target}' reads an undeclared parameter.");
                return;
            case "Custom":
                if (expression.Name is null || !functions.TryGetValue(expression.Name, out var function) || expression.SourcePath is not null || expression.Constant is not null || expression.Function is not null
                    || expression.Arguments.Count != function.Parameters.Count)
                    throw new ArgumentException($"Formula '{target}' calls an unknown custom function or supplies the wrong number of arguments.");
                foreach (var argument in expression.Arguments) ValidateExpression(argument, functions, parameters, ref nodes, depth + 1, target);
                return;
            case "Function":
                if (expression.Function is null || !Arity.TryGetValue(expression.Function, out var arity) || expression.SourcePath is not null || expression.Constant is not null || expression.Name is not null
                    || expression.Arguments.Count < arity.Min || expression.Arguments.Count > arity.Max)
                    throw new ArgumentException($"Formula '{target}' calls an unsupported function or supplies the wrong number of arguments.");
                if (expression.Function is "RootScope" or "ParentScope" && parameters is not null)
                    throw new ArgumentException($"{expression.Function} cannot be used in a custom function body; pass a scoped expression as an argument instead.");
                if (expression.Function is "LogicalExistence" or "RecordPosition" or "RecordCount" or "AnyRecord" && !IsSourceArgument(expression.Arguments[0], parameters))
                    throw new ArgumentException($"{expression.Function} requires a direct source path.");
                if (expression.Function is "CumulativeSum" or "CumulativeAverage" or "CumulativeMin" or "CumulativeMax" or "CumulativeConcat"
                    && (expression.Arguments.Count > 1 && !IsSourceArgument(expression.Arguments[0], parameters)))
                    throw new ArgumentException($"{expression.Function} requires a direct source path as its record selector.");
                if (expression.Function == "IndexValue")
                {
                    if (expression.Arguments.Count % 2 == 0 || !IsSourceArgument(expression.Arguments[0], parameters))
                        throw new ArgumentException("IndexValue requires a source value followed by source-path/index pairs.");
                    var valuePath = expression.Arguments[0].SourcePath;
                    var previousLevel = string.Empty;
                    for (var position = 1; position < expression.Arguments.Count; position += 2)
                    {
                        var level = expression.Arguments[position];
                        if (!IsSourceArgument(level, parameters)) throw new ArgumentException("IndexValue levels must be direct source paths.");
                        if (valuePath is not null && level.SourcePath is not null
                            && (valuePath != level.SourcePath && !valuePath.StartsWith(level.SourcePath + "/", StringComparison.Ordinal)
                                || previousLevel.Length > 0 && !level.SourcePath.StartsWith(previousLevel + "/", StringComparison.Ordinal)))
                            throw new ArgumentException($"IndexValue level '{level.SourcePath}' must be an ancestor of its value and listed outermost first.");
                        if (level.SourcePath is not null) previousLevel = level.SourcePath;
                    }
                }
                foreach (var argument in expression.Arguments) ValidateExpression(argument, functions, parameters, ref nodes, depth + 1, target);
                return;
            default: throw new ArgumentException($"Formula '{target}' has an unknown expression kind '{expression.Kind}'.");
        }
    }

    private static bool IsSourceArgument(ParsedDataFormulaExpression expression, IReadOnlySet<string>? parameters)
        => expression.Kind == "Source" || parameters is not null && expression.Kind == "Parameter" && expression.Name is not null && parameters.Contains(expression.Name);

    private static IEnumerable<string> CalledFunctions(ParsedDataFormulaExpression expression)
    {
        if (expression.Kind == "Custom" && expression.Name is not null) yield return expression.Name;
        foreach (var argument in expression.Arguments)
            foreach (var called in CalledFunctions(argument)) yield return called;
    }

    private static IEnumerable<ParsedDataFieldMap> FlattenFields(ParsedDataFieldMap field)
    {
        yield return field;
        foreach (var child in field.Fields)
            foreach (var nested in FlattenFields(child)) yield return nested;
    }

    private static IEnumerable<string> FunctionModules(string functionName, IReadOnlyDictionary<string, ParsedDataFormulaFunction> functions, HashSet<string> visited)
    {
        if (!visited.Add(functionName)) yield break;
        var function = functions[functionName];
        if (function.Body is null) yield break;
        foreach (var name in CalledFunctions(function.Body))
        {
            foreach (var module in FunctionModules(name, functions, visited)) yield return module;
        }
        foreach (var name in CalledBuiltIns(function.Body))
            if (ModuleFor(name) is { } module) yield return module;
    }

    private static IEnumerable<string> CalledBuiltIns(ParsedDataFormulaExpression expression)
    {
        if (expression.Kind == "Function" && expression.Function is not null) yield return expression.Function;
        foreach (var argument in expression.Arguments)
            foreach (var name in CalledBuiltIns(argument)) yield return name;
    }

    private static bool IsIdentifier(string? name) => ParsedDataFormulaCatalog.IsIdentifier(name);
}
