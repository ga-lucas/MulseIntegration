using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Xml;
using System.Xml.Linq;

namespace Mulse.Modules.Mapping;

public sealed class ParsedDataMap
{
    public int Version { get; set; } = 1;
    public string RecordPath { get; set; } = string.Empty;
    public List<string> InputFields { get; set; } = [];
    public List<string> OutputFields { get; set; } = [];
    public List<ParsedDataFieldMap> Fields { get; set; } = [];
    public List<ParsedDataFormulaFunction> CustomFunctions { get; set; } = [];
}

public sealed class ParsedDataFieldMap
{
    public string SourcePath { get; set; } = string.Empty;
    public string TargetPath { get; set; } = string.Empty;
    public string Kind { get; set; } = "Field";
    public string ConstantJson { get; set; } = "null";
    public string Missing { get; set; } = "Error";
    public string DefaultJson { get; set; } = "null";
    public bool FirstOccurrence { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool FirstElementStringValue { get; set; }
    public string TransformModule { get; set; } = string.Empty;
    public Dictionary<string, string> TransformSettings { get; set; } = [];
    public List<ParsedDataTransformInput> TransformInputs { get; set; } = [];
    public ParsedDataFormulaExpression? Formula { get; set; }
    public ParsedDataFormulaExpression? FormulaCondition { get; set; }
    public ParsedDataFormulaExpression? ItemCondition { get; set; }
    public string SourceScope { get; set; } = "Current";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool EmitObjectOnNull { get; set; }
    public List<ParsedDataFieldMap> Fields { get; set; } = [];
    public List<string> InputFields { get; set; } = [];
    public List<string> OutputFields { get; set; } = [];
    public List<ParsedDataCondition> Conditions { get; set; } = [];
    public string ConditionMatch { get; set; } = "All";
    public string Otherwise { get; set; } = "Omit";
    public string OtherwiseJson { get; set; } = "null";
    public List<ParsedDataTransformStep> TransformChain { get; set; } = [];
}

public sealed class ParsedDataTransformInput
{
    public string Kind { get; set; } = "Field";
    public string SourcePath { get; set; } = string.Empty;
    public string ConstantJson { get; set; } = "null";
    public string SourceScope { get; set; } = "Current";
}

public sealed class ParsedDataTransformStep
{
    public string Module { get; set; } = string.Empty;
    public Dictionary<string, string> Settings { get; set; } = [];
    public List<ParsedDataTransformInput> Inputs { get; set; } = [new() { Kind = "Previous" }];
}

public sealed class ParsedDataCondition
{
    public string SourcePath { get; set; } = string.Empty;
    public string SourceScope { get; set; } = "Current";
    public string Operator { get; set; } = "Exists";
    public string ValueJson { get; set; } = "null";
}

public sealed record ParsedDataInspection(string ParsedData, IReadOnlyList<string> Fields, int RecordCount, IReadOnlyList<string>? Samples = null);

public static class ParsedDataMapping
{
    public const int MaxCharacters = 1_000_000;
    public const int MaxFields = 256;
    public const int MaxMappingDepth = 8;
    public const int MaxChainSteps = 16;
    public const int MaxConditions = 32;
    public const int MaxOperations = 100_000;
    public const int MaxOutputCharacters = 4_000_000;
    public static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static bool IsBuiltInFormulaFunction(string name) => ParsedDataFormulaRuntime.IsBuiltIn(name);

    public static ParsedDataMap ReadMap(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 262_144)
            throw new ArgumentException("Supply a mapping document of at most 262144 characters.");
        ParsedDataMap map;
        try { map = JsonSerializer.Deserialize<ParsedDataMap>(json, JsonOptions) ?? throw new ArgumentException("Mapping must be an object."); }
        catch (JsonException ex) { throw new ArgumentException($"Invalid parsed-data mapping: {ex.Message}", ex); }
        if (map.Version != 1) throw new ArgumentException("Unsupported parsed-data mapping version.");
        if (map.Fields is null || map.InputFields is null || map.OutputFields is null
            || map.Fields.Count > MaxFields || map.InputFields.Count > MaxFields || map.OutputFields.Count > MaxFields)
            throw new ArgumentException($"Mapping lists must contain at most {MaxFields} fields.");
        SourceSegments(map.RecordPath);
        foreach (var path in map.InputFields) SourceSegments(path);
        foreach (var path in map.OutputFields) Segments(path);
        var count = 0;
        ValidateFields(map.Fields, 1, 0, ref count);
        ParsedDataFormulaRuntime.Validate(map.CustomFunctions, map.Fields);
        return map;
    }

    private static void ValidateFields(List<ParsedDataFieldMap> fields, int depth, int outputDepth, ref int count)
    {
        if (depth > MaxMappingDepth) throw new ArgumentException($"Mapping nesting exceeds {MaxMappingDepth} levels.");
        var targets = new List<string[]>();
        foreach (var field in fields)
        {
            if (field is null) throw new ArgumentException("Mapping fields cannot be null.");
            if (++count > MaxFields) throw new ArgumentException($"Mapping supports at most {MaxFields} fields across all nesting levels.");
            SourceSegments(field.SourcePath);
            ValidateScope(field.SourceScope);
            var target = Segments(field.TargetPath);
            if (target.Length == 0) throw new ArgumentException("Every mapping needs a non-root target path.");
            if (outputDepth + target.Length > 32) throw new ArgumentException("Nested output paths exceed 32 levels.");
            if (field.Kind is not ("Field" or "Constant" or "Transform" or "Formula" or "Object" or "Array")) throw new ArgumentException($"Unknown mapping kind '{field.Kind}'.");
            if (field.Missing is not ("Error" or "Omit" or "Null" or "Default")) throw new ArgumentException($"Unknown missing-field policy '{field.Missing}'.");
            if (field.Missing == "Default")
            {
                if (field.Kind != "Field") throw new ArgumentException($"Missing-value defaults at '{field.TargetPath}' require a direct scalar field mapping.");
                ParseJson(field.DefaultJson);
            }
            else if (field.DefaultJson != "null") throw new ArgumentException($"DefaultJson at '{field.TargetPath}' is only valid with the Default missing-value policy.");
            if (field.FirstOccurrence && (field.Kind != "Field" || !StructuredXml.IsStructuredPath(field.SourcePath) || field.SourcePath == "xml:/"))
                throw new ArgumentException($"First-occurrence selection at '{field.TargetPath}' requires a structured XML scalar field path.");
            if (field.FirstElementStringValue && (!field.FirstOccurrence || field.SourcePath.EndsWith("/text()", StringComparison.Ordinal)
                || field.SourcePath[(field.SourcePath.LastIndexOf('/') + 1)..].StartsWith('@')))
                throw new ArgumentException($"First-element string value at '{field.TargetPath}' requires first-occurrence selection of an XML element path.");
            if (field.Kind == "Constant") ParseJson(field.ConstantJson);
            if (field.Fields is null || field.Conditions is null || field.Conditions.Count > MaxConditions
                || field.TransformChain is null || field.TransformChain.Count > MaxChainSteps)
                throw new ArgumentException($"Child fields, conditions and transform chains must be non-null; at most {MaxConditions} conditions and {MaxChainSteps} chain steps are supported.");
            if (field.InputFields is null || field.OutputFields is null || field.InputFields.Count > MaxFields || field.OutputFields.Count > MaxFields)
                throw new ArgumentException($"Nested field lists must contain at most {MaxFields} paths.");
            foreach (var path in field.InputFields) SourceSegments(path);
            foreach (var path in field.OutputFields) Segments(path);
            if (field.ConditionMatch is not ("All" or "Any")) throw new ArgumentException("Condition match must be All or Any.");
            if (field.Otherwise is not ("Omit" or "Null" or "Constant")) throw new ArgumentException("Otherwise must be Omit, Null or Constant.");
            if (field.Otherwise == "Constant") ParseJson(field.OtherwiseJson);
            foreach (var condition in field.Conditions)
            {
                if (condition is null) throw new ArgumentException("Conditions cannot be null.");
                SourceSegments(condition.SourcePath);
                ValidateScope(condition.SourceScope);
                if (condition.Operator is not ("Exists" or "Missing" or "IsNull" or "IsNotNull" or "Equals" or "NotEquals"
                    or "GreaterThan" or "GreaterOrEqual" or "LessThan" or "LessOrEqual" or "Contains" or "StartsWith" or "EndsWith"))
                    throw new ArgumentException($"Unknown condition operator '{condition.Operator}'.");
                if (condition.Operator is not ("Exists" or "Missing" or "IsNull" or "IsNotNull")) ParseJson(condition.ValueJson);
            }
            if (field.Kind != "Formula" && field.Formula is not null) throw new ArgumentException($"Formula data at '{field.TargetPath}' requires Kind Formula.");
            if (field.ItemCondition is not null && field.Kind != "Array")
                throw new ArgumentException($"Array item conditions at '{field.TargetPath}' require Kind Array.");
            if (field.Kind == "Formula" && (field.Formula is null || field.TransformModule.Length > 0 || field.TransformInputs.Count > 0))
                throw new ArgumentException($"Formula mapping '{field.TargetPath}' requires an expression and cannot also configure a transform module or transform inputs.");
            ValidateTransform(field.TransformModule, field.TransformSettings, field.TransformInputs, false, field.Kind == "Transform");
            foreach (var step in field.TransformChain)
            {
                if (step is null) throw new ArgumentException("Transform chain steps cannot be null.");
                ValidateTransform(step.Module, step.Settings, step.Inputs, true, true);
            }
            if (targets.Any(other => other.Take(Math.Min(other.Length, target.Length)).SequenceEqual(target.Take(Math.Min(other.Length, target.Length)))))
                throw new ArgumentException($"Duplicate or overlapping target path '{field.TargetPath}'.");
            targets.Add(target);
            if (field.Fields.Count > 0) ValidateFields(field.Fields, depth + 1, outputDepth + target.Length + (field.Kind == "Array" ? 1 : 0), ref count);
        }
    }

    private static void ValidateScope(string scope)
    {
        if (scope is not ("Current" or "Parent" or "Root")) throw new ArgumentException($"Unknown source scope '{scope}'.");
    }

    private static void ValidateTransform(string module, Dictionary<string, string> settings, List<ParsedDataTransformInput> inputs, bool allowPrevious, bool active)
    {
        if (inputs is null || inputs.Count > MaxFields || settings is null || settings.Any(setting => setting.Value is null))
            throw new ArgumentException($"Transform inputs must contain at most {MaxFields} values and settings must be non-null.");
        if (!active) return;
        if (string.IsNullOrWhiteSpace(module)) throw new ArgumentException("Choose a transform module for every transform mapping or chain step.");
        foreach (var input in inputs)
        {
            if (input is null || (input.Kind is not ("Field" or "Constant") && !(allowPrevious && input.Kind == "Previous")))
                throw new ArgumentException("Transform inputs must be fields or JSON constants (or Previous for chain steps); nested transforms are not supported.");
            SourceSegments(input.SourcePath);
            ValidateScope(input.SourceScope);
            if (input.Kind == "Constant") ParseJson(input.ConstantJson);
        }
    }

    public static IEnumerable<string> TransformModules(ParsedDataMap map)
        => TransformModules(map.Fields).Concat(ParsedDataFormulaRuntime.Modules(map.Fields, map.CustomFunctions));

    private static bool ContainsFormula(IEnumerable<ParsedDataFieldMap> fields)
        => fields.Any(field => field.Kind == "Formula" || field.FormulaCondition is not null || field.ItemCondition is not null || ContainsFormula(field.Fields));

    private static IEnumerable<string> TransformModules(IEnumerable<ParsedDataFieldMap> fields)
    {
        foreach (var field in fields)
        {
            if (field.Kind == "Transform") yield return field.TransformModule;
            foreach (var step in field.TransformChain) yield return step.Module;
            if (field.Kind is "Object" or "Array")
                foreach (var module in TransformModules(field.Fields)) yield return module;
        }
    }

    public static JsonNode? Normalize(string text, string format = "Auto")
    {
        if (text is null || text.Length > MaxCharacters) throw new ArgumentException($"Parsed data must be at most {MaxCharacters} characters.");
        if (format == "Auto") format = text.TrimStart().StartsWith('<') ? "Xml" : "Json";
        if (format == "Text") return CheckNormalizedSize(JsonValue.Create(text));
        if (format == "Json") return CheckNormalizedSize(ParseJson(text));
        if (format != "Xml") throw new ArgumentException($"Unknown parsed-data format '{format}'.");
        try
        {
            using var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxCharacters
            });
            var root = XDocument.Load(reader, LoadOptions.PreserveWhitespace).Root ?? throw new ArgumentException("XML needs a root element.");
            return CheckNormalizedSize(new JsonObject { [root.Name.ToString()] = XmlValue(root, 0) });
        }
        catch (XmlException ex) { throw new ArgumentException($"Invalid parsed XML: {ex.Message}", ex); }
    }

    private static JsonNode? CheckNormalizedSize(JsonNode? node)
    {
        if ((node?.ToJsonString().Length ?? 4) > MaxCharacters)
            throw new ArgumentException($"Normalized parsed data exceeds {MaxCharacters} characters. Use a smaller input.");
        return node;
    }

    public static ParsedDataInspection Inspect(string text, string format, string recordPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var data = Normalize(text, format);
        var rows = Rows(data, recordPath, cancellationToken);
        var fields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (row is not null && (StructuredXml.IsStructuredDocument(row) || StructuredXml.IsStructuredElement(row)))
                foreach (var path in StructuredXml.DiscoverPaths(row, cancellationToken)) fields.Add(path);
            else Discover(row, string.Empty, fields, 0, cancellationToken);
        }
        return new(data?.ToJsonString() ?? "null", fields.Order(StringComparer.Ordinal).ToArray(), rows.Count);
    }

    public static string Map(string mappingJson, string text, string format = "Auto", CancellationToken cancellationToken = default)
        => MapAsync(mappingJson, text, format, cancellationToken).GetAwaiter().GetResult();

    public static async Task<string> MapAsync(string mappingJson, string text, string format = "Auto", CancellationToken cancellationToken = default,
        IModuleInvoker? moduleInvoker = null, FlowExecutionContext? context = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var map = PrepareMap(mappingJson, moduleInvoker, context);
        var result = await MapNormalizedAsync(map, Normalize(text, format), cancellationToken, moduleInvoker, context).ConfigureAwait(false);
        return result.ToJsonString();
    }

    /// <summary>
    /// Maps an in-memory JSON-like value without requiring the caller to serialize it. The input is not modified;
    /// the returned array and its descendants are independent of it. XML must first be projected explicitly,
    /// and the existing XML projection is not a lossless XML representation. Size checks serialize values internally.
    /// </summary>
    public static Task<JsonArray> MapDataAsync(string mappingJson, JsonNode? data, CancellationToken cancellationToken = default,
        IModuleInvoker? moduleInvoker = null, FlowExecutionContext? context = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var map = PrepareMap(mappingJson, moduleInvoker, context);
        return MapNormalizedAsync(map, CheckNormalizedSize(data), cancellationToken, moduleInvoker, context);
    }

    /// <summary>
    /// Maps exactly one selected input record to an independent, unattached object. Empty or multi-record
    /// selections are rejected before transforms run. This uses the same limits as the array-returning API.
    /// </summary>
    public static async Task<JsonObject> MapSingleDataAsync(string mappingJson, JsonNode? data, CancellationToken cancellationToken = default,
        IModuleInvoker? moduleInvoker = null, FlowExecutionContext? context = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var map = PrepareMap(mappingJson, moduleInvoker, context);
        var normalized = CheckNormalizedSize(data);
        var rows = Rows(normalized, map.RecordPath, cancellationToken);
        if (rows.Count != 1) throw new ArgumentException("Single-record mapping requires exactly one selected input record.");
        var result = await MapRowsAsync(map, rows, normalized, cancellationToken, moduleInvoker, context).ConfigureAwait(false);
        var output = result[0]!.AsObject();
        result.RemoveAt(0);
        return output;
    }

    private static ParsedDataMap PrepareMap(string mappingJson, IModuleInvoker? moduleInvoker, FlowExecutionContext? context)
    {
        var map = ReadMap(mappingJson);
        if (map.CustomFunctions.Any(function => function.Body is null))
            throw new ArgumentException($"Custom formula function '{map.CustomFunctions.First(function => function.Body is null).Name}' is an unimplemented stub. Supply its formula before running this map.");
        if ((TransformModules(map).Any() || ContainsFormula(map.Fields)) && (moduleInvoker is null || context is null))
            throw new InvalidOperationException("Transform and formula mappings require a module invoker and execution context. Use MapAsync with the host's module invoker.");
        return map;
    }

    private static Task<JsonArray> MapNormalizedAsync(ParsedDataMap map, JsonNode? data, CancellationToken cancellationToken,
        IModuleInvoker? moduleInvoker, FlowExecutionContext? context)
        => MapRowsAsync(map, Rows(data, map.RecordPath, cancellationToken), data, cancellationToken, moduleInvoker, context);

    private static async Task<JsonArray> MapRowsAsync(ParsedDataMap map, IReadOnlyList<JsonNode?> rows, JsonNode? originalData, CancellationToken cancellationToken,
        IModuleInvoker? moduleInvoker, FlowExecutionContext? context)
    {
        var state = new MappingState(moduleInvoker, context, cancellationToken);
        var rootRecords = map.RecordPath.Length > 0 && TryRead(originalData, map.RecordPath, out var selected, asCollection: StructuredXml.IsStructuredPath(map.RecordPath), cancellationToken)
            ? selected as JsonArray : null;
        var result = new JsonArray();
        var length = 1;
        for (var rowIndex = 0; rowIndex < rows.Count; rowIndex++)
        {
            var row = rows[rowIndex];
            IReadOnlyList<ParsedDataFormulaRepeatScope> repeats = rootRecords is null ? [] : [new(map.RecordPath, originalData, rootRecords, rowIndex)];
            var output = await MapObjectAsync(map.Fields, map.CustomFunctions, new(row, row, row, repeats), state, $"record {result.Count + 1}").ConfigureAwait(false);
            length += output.ToJsonString().Length + 1;
            CheckOutputSize(length);
            result.Add(output);
        }
        return result;
    }

    private sealed record MappingScope(JsonNode? Current, JsonNode? Parent, JsonNode? Root, IReadOnlyList<ParsedDataFormulaRepeatScope> Repeats)
    {
        public JsonNode? Select(string scope) => scope switch { "Parent" => Parent, "Root" => Root, _ => Current };
        public MappingScope Child(JsonNode? node) => new(node, Current, Root, Repeats);
        public MappingScope RepeatChild(JsonNode? node, ParsedDataFormulaRepeatScope repeat)
            => new(node, Current, Root, Repeats.Append(repeat).ToArray());
    }

    private sealed class MappingState(IModuleInvoker? invoker, FlowExecutionContext? context, CancellationToken cancellationToken)
    {
        private int _operations, _valueCharacters;
        public CancellationToken CancellationToken => cancellationToken;
        public void Tick()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++_operations > MaxOperations) throw new ArgumentException($"Mapping execution exceeds {MaxOperations} operations. Use a smaller input or a simpler mapping.");
        }
        public void ChargeValue(JsonNode? value)
        {
            _valueCharacters += value?.ToJsonString().Length ?? 4;
            CheckOutputSize(_valueCharacters);
        }
        public async Task<JsonNode?> InvokeAsync(string module, List<JsonNode?> inputs, Dictionary<string, string> settings)
        {
            Tick();
            var value = await invoker!.InvokeTransformAsync(module, context!, inputs, settings, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            CheckOutputSize(value?.ToJsonString().Length ?? 4);
            return value;
        }
    }

    private static void CheckOutputSize(int length)
    {
        if (length > MaxOutputCharacters) throw new ArgumentException($"Mapped output exceeds {MaxOutputCharacters} characters.");
    }

    private static async Task<JsonObject> MapObjectAsync(List<ParsedDataFieldMap> fields, IReadOnlyList<ParsedDataFormulaFunction> functions, MappingScope scope, MappingState state, string location)
    {
        var output = new JsonObject();
        state.Tick();
        foreach (var field in fields)
        {
            state.Tick();
            var matches = field.Conditions.Count == 0 || (field.ConditionMatch == "All"
                ? field.Conditions.All(condition => Matches(condition, scope, state))
                : field.Conditions.Any(condition => Matches(condition, scope, state)));
            if (matches && field.FormulaCondition is not null)
            {
                var condition = await ParsedDataFormulaRuntime.EvaluateAsync(field.FormulaCondition, functions, scope.Select(field.SourceScope), scope.Parent, scope.Root,
                    scope.Repeats, state.InvokeAsync, state.Tick, state.CancellationToken).ConfigureAwait(false);
                if (!ParsedDataFormulaRuntime.IsExactTrue(condition, state.CancellationToken)) continue;
            }
            JsonNode? value;
            if (!matches)
            {
                if (field.Otherwise == "Omit") continue;
                value = field.Otherwise == "Constant" ? ParseJson(field.OtherwiseJson) : null;
                state.ChargeValue(value);
            }
            else
            {
                var resolved = await ResolveFieldAsync(field, functions, scope, state, location + " target " + field.TargetPath).ConfigureAwait(false);
                if (!resolved.Include) continue;
                value = resolved.Value;
                if (field.Kind is not ("Object" or "Array") || field.TransformChain.Count > 0) state.ChargeValue(value);
            }
            Write(output, Segments(field.TargetPath), value);
        }
        CheckOutputSize(output.ToJsonString().Length);
        return output;
    }

    private static async Task<(bool Include, JsonNode? Value)> ResolveFieldAsync(ParsedDataFieldMap field, IReadOnlyList<ParsedDataFormulaFunction> functions, MappingScope scope, MappingState state, string location)
    {
        JsonNode? value;
        if (field.Kind == "Transform")
        {
            var inputs = ResolveInputs(field.TransformInputs, scope, null, field.Missing, state, location);
            if (inputs is null) return (false, null);
            value = await state.InvokeAsync(field.TransformModule, inputs, field.TransformSettings).ConfigureAwait(false);
        }
        else if (field.Kind == "Formula")
        {
            value = await ParsedDataFormulaRuntime.EvaluateAsync(field.Formula!, functions, scope.Select(field.SourceScope), scope.Parent, scope.Root, scope.Repeats,
                state.InvokeAsync, state.Tick, state.CancellationToken).ConfigureAwait(false);
        }
        else
        {
            var foundSource = false;
            if (field.Kind == "Field" && (field.Missing == "Default" || field.FirstOccurrence))
            {
                var found = TryRead(scope.Select(field.SourceScope), field.SourcePath, out value, cancellationToken: state.CancellationToken);
                foundSource = found;
                if (!found)
                {
                    if (field.Missing == "Default") value = ParseJson(field.DefaultJson);
                    else if (field.Missing == "Error") throw new ArgumentException($"Source field '{field.SourcePath}' is missing in {location}.");
                    else if (field.Missing == "Omit") return (false, null);
                    else value = null;
                }
            }
            else if (!ReadValue(scope, field.Kind, field.SourceScope, field.SourcePath, field.ConstantJson, null, field.Missing, location, state.CancellationToken, out value)) return (false, null);
            if (field.FirstOccurrence && value is JsonArray matches)
            {
                if (matches.Count == 0)
                {
                    if (field.Missing == "Error") throw new ArgumentException($"Source field '{field.SourcePath}' has no occurrence in {location}.");
                    if (field.Missing == "Omit") return (false, null);
                    value = null;
                }
                else value = matches[0]?.DeepClone();
            }
            if (field.FirstElementStringValue && foundSource)
            {
                if (!StructuredXml.IsStructuredElement(value)) throw new ArgumentException($"Source field '{field.SourcePath}' must select an XML element in {location}.");
                var element = (JsonObject)value!;
                var nil = element["attributes"]!.AsArray().OfType<JsonObject>().Any(attribute =>
                    attribute["name"] is JsonValue name && name.TryGetValue<string>(out var attributeName)
                    && attributeName == "{http://www.w3.org/2001/XMLSchema-instance}nil"
                    && attribute["value"] is JsonValue content && content.TryGetValue<string>(out var text) && text is "true" or "1");
                if (nil || element["children"]!.AsArray().Any(StructuredXml.IsStructuredElement))
                    throw new ArgumentException($"Source field '{field.SourcePath}' must select a scalar XML element that is not xsi:nil in {location}.");
                value = JsonValue.Create(StructuredXml.ElementStringValue(element, state.CancellationToken));
            }
            if (field.Kind == "Object" && (value is not null || field.EmitObjectOnNull))
                value = await MapObjectAsync(field.Fields, functions, scope.Child(value), state, location).ConfigureAwait(false);
            else if (field.Kind == "Array" && value is not null)
            {
                if (value is not JsonArray source) throw new ArgumentException($"Source field '{field.SourcePath}' must be an array at {location}.");
                var array = new JsonArray();
                var length = 1;
                for (var itemIndex = 0; itemIndex < source.Count; itemIndex++)
                {
                    var item = source[itemIndex];
                    var repeat = new ParsedDataFormulaRepeatScope(field.SourcePath, scope.Select(field.SourceScope), source, itemIndex);
                    var itemScope = scope.RepeatChild(item, repeat);
                    if (field.ItemCondition is not null)
                    {
                        var condition = await ParsedDataFormulaRuntime.EvaluateAsync(field.ItemCondition, functions, itemScope.Select(field.SourceScope),
                            itemScope.Parent, itemScope.Root, itemScope.Repeats, state.InvokeAsync, state.Tick, state.CancellationToken).ConfigureAwait(false);
                        if (!ParsedDataFormulaRuntime.IsExactTrue(condition, state.CancellationToken)) continue;
                    }
                    var mapped = await MapObjectAsync(field.Fields, functions, itemScope, state, location + $" item {array.Count + 1}").ConfigureAwait(false);
                    length += mapped.ToJsonString().Length + 1;
                    CheckOutputSize(length);
                    array.Add(mapped);
                }
                value = array;
            }
        }
        foreach (var step in field.TransformChain)
        {
            var inputs = ResolveInputs(step.Inputs, scope, value, field.Missing, state, location);
            if (inputs is null) return (false, null);
            value = await state.InvokeAsync(step.Module, inputs, step.Settings).ConfigureAwait(false);
        }
        return (true, value);
    }

    private static List<JsonNode?>? ResolveInputs(List<ParsedDataTransformInput> definitions, MappingScope scope, JsonNode? previous, string missing, MappingState state, string location)
    {
        var inputs = new List<JsonNode?>(definitions.Count);
        foreach (var input in definitions)
        {
            state.Tick();
            if (!ReadValue(scope, input.Kind, input.SourceScope, input.SourcePath, input.ConstantJson, previous, missing, location, state.CancellationToken, out var value)) return null;
            inputs.Add(value?.DeepClone());
        }
        return inputs;
    }

    private static bool Matches(ParsedDataCondition condition, MappingScope scope, MappingState state)
    {
        state.Tick();
        var exists = TryRead(scope.Select(condition.SourceScope), condition.SourcePath, out var value, cancellationToken: state.CancellationToken);
        if (condition.Operator == "Exists") return exists;
        if (condition.Operator == "Missing") return !exists;
        if (!exists) return false;
        if (condition.Operator == "IsNull") return value is null;
        if (condition.Operator == "IsNotNull") return value is not null;
        var expected = ParseJson(condition.ValueJson);
        if (condition.Operator == "Equals") return JsonNode.DeepEquals(value, expected);
        if (condition.Operator == "NotEquals") return !JsonNode.DeepEquals(value, expected);
        if (condition.Operator is "Contains" or "StartsWith" or "EndsWith")
        {
            if (value is not JsonValue actual || !actual.TryGetValue<string>(out var text)
                || expected is not JsonValue literal || !literal.TryGetValue<string>(out var search))
                throw new ArgumentException($"Condition '{condition.Operator}' requires string values at '{condition.SourcePath}'.");
            return condition.Operator switch
            {
                "Contains" => text.Contains(search, StringComparison.Ordinal),
                "StartsWith" => text.StartsWith(search, StringComparison.Ordinal),
                _ => text.EndsWith(search, StringComparison.Ordinal)
            };
        }
        var left = TransformValues.ToNumber(value) ?? throw new ArgumentException($"Numeric condition requires a number at '{condition.SourcePath}'.");
        var right = TransformValues.ToNumber(expected) ?? throw new ArgumentException("Numeric condition requires a numeric comparison value.");
        return condition.Operator switch
        {
            "GreaterThan" => left > right, "GreaterOrEqual" => left >= right, "LessThan" => left < right, _ => left <= right
        };
    }

    public static string Escape(string segment) => segment.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    internal static string[] ValidateSourcePath(string path) => SourceSegments(path);

    private static string[] SourceSegments(string path)
    {
        if (!StructuredXml.IsStructuredPath(path)) return Segments(path);
        StructuredXml.ValidateStructuredPath(path);
        return path.Length == 5 ? [] : path[5..].Split('/');
    }

    private static string[] Segments(string path)
    {
        if (path is null || path.Length > 4096) throw new ArgumentException("Field paths must be non-null and at most 4096 characters.");
        if (path.Length == 0) return [];
        if (!path.StartsWith('/')) throw new ArgumentException($"Path '{path}' must be a JSON Pointer starting with '/' (or empty for the whole record).");
        var parts = path[1..].Split('/');
        if (parts.Length > 32) throw new ArgumentException("Field paths may contain at most 32 segments.");
        foreach (var part in parts)
            for (var i = 0; i < part.Length; i++)
                if (part[i] == '~' && (++i >= part.Length || part[i] is not ('0' or '1')))
                    throw new ArgumentException($"Invalid JSON Pointer escape in '{path}'.");
        return parts.Select(part => part.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal)).ToArray();
    }

    internal static bool TryRead(JsonNode? node, string path, out JsonNode? value, bool asCollection = false,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (StructuredXml.IsStructuredPath(path))
            return StructuredXml.TryReadStructuredPath(node, path, out value, asCollection, cancellationToken);
        foreach (var part in Segments(path))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (node is JsonObject obj && obj.TryGetPropertyValue(part, out var child)) node = child;
            else if (node is JsonArray array && (part.Length == 1 || !part.StartsWith('0'))
                && int.TryParse(part, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var index)
                && index >= 0 && index < array.Count) node = array[index];
            else { value = null; return false; }
        }
        value = node;
        return true;
    }

    private static IReadOnlyList<JsonNode?> Rows(JsonNode? data, string recordPath, CancellationToken cancellationToken)
    {
        var structuredRecordPath = StructuredXml.IsStructuredPath(recordPath) && recordPath != "xml:/";
        if (!TryRead(data, recordPath, out var selected, asCollection: structuredRecordPath, cancellationToken: cancellationToken))
            throw new ArgumentException($"Record path '{recordPath}' was not found.");
        return selected is JsonArray array ? array.ToArray() : [selected];
    }

    private static void Write(JsonObject output, string[] parts, JsonNode? value)
    {
        var current = output;
        foreach (var part in parts[..^1])
        {
            if (current[part] is not JsonObject child) current[part] = child = new JsonObject();
            current = child;
        }
        current[parts[^1]] = value?.DeepClone();
    }

    private static bool ReadValue(MappingScope scope, string kind, string sourceScope, string path, string constantJson, JsonNode? previous, string missing, string location, CancellationToken cancellationToken, out JsonNode? value)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (kind == "Constant") { value = ParseJson(constantJson); return true; }
        if (kind == "Previous") { value = previous; return true; }
        if (TryRead(scope.Select(sourceScope), path, out value, asCollection: kind == "Array", cancellationToken: cancellationToken)) return true;
        if (missing == "Error") throw new ArgumentException($"Source field '{path}' is missing in {location}.");
        value = null;
        return missing != "Omit";
    }

    private static JsonNode? ParseJson(string text)
    {
        if (text is null) throw new ArgumentException("JSON constants must be non-null strings; use 'null' for JSON null.");
        try { return JsonNode.Parse(text); }
        catch (JsonException ex) { throw new ArgumentException($"Invalid JSON: {ex.Message}", ex); }
    }

    private static JsonNode XmlValue(XElement element, int depth)
    {
        if (depth > 32) throw new ArgumentException("XML nesting exceeds 32 levels.");
        if (!element.HasElements && !element.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration)) return JsonValue.Create(element.Value)!;
        var result = new JsonObject();
        foreach (var attribute in element.Attributes().Where(attribute => !attribute.IsNamespaceDeclaration))
            result["@" + attribute.Name] = attribute.Value;
        foreach (var group in element.Elements().GroupBy(child => child.Name))
        {
            var values = group.Select(child => XmlValue(child, depth + 1)).ToArray();
            result[group.Key.ToString()] = values.Length == 1 ? values[0] : new JsonArray(values.Cast<JsonNode?>().ToArray());
        }
        var text = string.Concat(element.Nodes().OfType<XText>().Select(node => node.Value));
        if (text.Length > 0 && (!element.HasElements || !string.IsNullOrWhiteSpace(text))) result["#text"] = text;
        return result;
    }

    private static void Discover(JsonNode? node, string path, HashSet<string> fields, int depth, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (depth > 32) throw new ArgumentException("Field discovery exceeds 32 levels.");
        fields.Add(path);
        if (fields.Count > MaxFields) throw new ArgumentException($"Sample has more than {MaxFields} discoverable paths. Supply a smaller sample or enter fields manually.");
        if (node is JsonObject obj)
            foreach (var property in obj) Discover(property.Value, path + "/" + Escape(property.Key), fields, depth + 1, cancellationToken);
        else if (node is JsonArray array)
            for (var index = 0; index < array.Count; index++)
                Discover(array[index], path + "/" + index.ToString(System.Globalization.CultureInfo.InvariantCulture), fields, depth + 1, cancellationToken);
    }
}
