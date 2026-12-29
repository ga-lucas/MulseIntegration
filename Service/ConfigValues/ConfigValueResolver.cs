using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Text.Unicode;
using Mulse.Modules;
using Mulse.Modules.BuiltIn.Transform;
using Mulse.Modules.Mapping;

namespace Service.ConfigValues;

/// <summary>
/// Resolves <c>{{config:reference}}</c> and <c>{{secret:reference}}</c> placeholder tokens - generated
/// by the BizTalk importer (see <c>BizTalkImportService</c> and <c>BizTalkDraftFlowResponse.ConfigurationRequirements</c>)
/// and usable by any hand-authored or designer-created flow - against the values stored in
/// <see cref="IRuntimeConfigurationStore"/>.
/// </summary>
public interface IConfigValueResolver
{
    /// <summary>
    /// Returns a copy of <paramref name="pipeline"/> with each whole-value or embedded
    /// <c>{{config:reference}}</c> / <c>{{secret:reference}}</c> token replaced by its stored
    /// value in a single pass, without recursively expanding stored values. Throws
    /// or more tokens have no matching stored value, so a flow can never silently run with a literal
    /// placeholder string as a module setting.
    /// </summary>
    PipelineDefinition Resolve(PipelineDefinition pipeline);

    /// <summary>
    /// Scans every flow for <c>{{config:reference}}</c> / <c>{{secret:reference}}</c> tokens (regardless
    /// of whether they came from a BizTalk import or a hand-authored/designer-created flow) and reports
    /// where each reference is used and whether it currently has a stored value. Used to drive a
    /// "configuration follow-up" UI without requiring separate, easily-stale metadata about what a flow
    /// still needs - the placeholder syntax itself is the source of truth.
    /// </summary>
    IReadOnlyList<ConfigReferenceUsage> FindReferenceUsages(IEnumerable<PipelineDefinition> pipelines);
}

/// <summary>One place a <c>{{config:reference}}</c>/<c>{{secret:reference}}</c> token is used in a flow's settings.</summary>
public sealed record ConfigReferenceUsage(string Reference, string FlowId, string SettingPath, bool IsResolved);


public sealed partial class ConfigValueResolver(IRuntimeConfigurationStore runtimeConfigurationStore, MappingEnvironmentPolicy? mappingEnvironment = null) : IConfigValueResolver
{
    private static readonly JsonSerializerOptions ResolvedMapOptions = CreateResolvedMapOptions();

    private static JsonSerializerOptions CreateResolvedMapOptions()
    {
        var characters = new TextEncoderSettings(UnicodeRanges.BasicLatin);
        characters.ForbidCharacters('{', '}');
        return new JsonSerializerOptions(ParsedDataMapping.JsonOptions) { Encoder = JavaScriptEncoder.Create(characters) };
    }

    [GeneratedRegex(@"\{\{(?:config|secret):(?<reference>[^{}\r\n]+)\}\}")]
    internal static partial Regex TokenPattern();

    public PipelineDefinition Resolve(PipelineDefinition pipeline)
    {
        var configValues = runtimeConfigurationStore.GetState().ConfigValues;
        var missingReferences = new List<string>();

        var resolved = new PipelineDefinition
        {
            Id = pipeline.Id,
            Name = pipeline.Name,
            Category = pipeline.Category,
            Migration = pipeline.Migration,
            Routing = pipeline.Routing,
            Enabled = pipeline.Enabled,
            Trigger = pipeline.Trigger,
            Fetches = pipeline.Fetches.Select(fetch => ResolveFetchNode(fetch, configValues, missingReferences)).ToList(),
            Parses = pipeline.Parses.Select(parse => ResolveParseNode(parse, configValues, missingReferences)).ToList(),
            Augments = pipeline.Augments.Select(step => ResolveStep(step, configValues, missingReferences)).ToList(),
            Deliveries = pipeline.Deliveries.Select(route => ResolveDelivery(route, configValues, missingReferences)).ToList(),
            Retry = pipeline.Retry
        };

        if (missingReferences.Count > 0)
        {
            var distinctReferences = missingReferences.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            throw new InvalidOperationException(
                $"Flow '{pipeline.Id}' has {distinctReferences.Length} unresolved configuration reference(s): " +
                $"{string.Join(", ", distinctReferences)}. Set these via PUT /api/config-values/{{reference}} " +
                "before enabling or running this flow.");
        }

        return resolved;
    }

    private FetchNodeDefinition ResolveFetchNode(FetchNodeDefinition fetch, IReadOnlyDictionary<string, string> configValues, List<string> missingReferences)
    {
        return new FetchNodeDefinition
        {
            Id = fetch.Id,
            Fetch = ResolveStep(fetch.Fetch, configValues, missingReferences),
            InputParseIds = fetch.InputParseIds.ToList()
        };
    }

    private ParseNodeDefinition ResolveParseNode(ParseNodeDefinition parse, IReadOnlyDictionary<string, string> configValues, List<string> missingReferences)
    {
        return new ParseNodeDefinition
        {
            Id = parse.Id,
            Parse = ResolveStep(parse.Parse, configValues, missingReferences),
            FetchNodeIds = parse.FetchNodeIds.ToList()
        };
    }

    private ModuleStepDefinition ResolveStep(ModuleStepDefinition step, IReadOnlyDictionary<string, string> configValues, List<string> missingReferences)
    {
        return new ModuleStepDefinition
        {
            Module = step.Module,
            Settings = ResolveSettings(step.Module, step.Settings, configValues, missingReferences),
            Retry = step.Retry
        };
    }

    private DeliveryRouteDefinition ResolveDelivery(DeliveryRouteDefinition route, IReadOnlyDictionary<string, string> configValues, List<string> missingReferences)
    {
        return new DeliveryRouteDefinition
        {
            Render = ResolveStep(route.Render, configValues, missingReferences),
            Delivers = route.Delivers.Select(action => new DeliveryActionDefinition
            {
                RequireConfirmation = action.RequireConfirmation,
                Deliver = ResolveStep(action.Deliver, configValues, missingReferences),
                Compensation = action.Compensation is null ? null : ResolveStep(action.Compensation, configValues, missingReferences)
            }).ToList(),
            AtomicScope = route.AtomicScope
        };
    }

    private Dictionary<string, string> ResolveSettings(string module, Dictionary<string, string> settings, IReadOnlyDictionary<string, string> configValues, List<string> missingReferences)
    {
        var resolved = new Dictionary<string, string>(settings, StringComparer.OrdinalIgnoreCase);
        var structured = module.Equals("render-pipeline", StringComparison.OrdinalIgnoreCase)
            || module.Equals("render-dispatch", StringComparison.OrdinalIgnoreCase) || module.Equals("map-dispatch-augment", StringComparison.OrdinalIgnoreCase)
            || module.Equals("odx-program-augment", StringComparison.OrdinalIgnoreCase);
        foreach (var (key, value) in settings)
        {
            resolved[key] = module.Equals("native-control-flow-augment", StringComparison.OrdinalIgnoreCase) && key.Equals("flowJson", StringComparison.OrdinalIgnoreCase)
                ? SubstituteJson(value, configValues, missingReferences.Add, sizeLimit: 1_000_000)
                : module.Equals("parsed-data-map-augment", StringComparison.OrdinalIgnoreCase) && key.Equals("mappingJson", StringComparison.OrdinalIgnoreCase)
                    ? ResolveParsedMapValues(value, configValues, missingReferences.Add, mappingEnvironment)
                : structured && key is "stagesJson" or "casesJson" or "sendsJson"
                    ? SubstituteJson(value, configValues, missingReferences.Add, deferStored: key.Equals("casesJson", StringComparison.OrdinalIgnoreCase))
                    : Substitute(value, configValues, missingReferences.Add);
        }
        return resolved;
    }

    private static IEnumerable<Dictionary<string, string>> StoredValueSettings(IEnumerable<ParsedDataFieldMap> fields)
    {
        foreach (var field in fields)
        {
            if (field.Kind == "Transform" && field.TransformModule.Equals(StoredValueTransformModule.ModuleId, StringComparison.OrdinalIgnoreCase))
                yield return field.TransformSettings;
            foreach (var step in field.TransformChain)
                if (step.Module.Equals(StoredValueTransformModule.ModuleId, StringComparison.OrdinalIgnoreCase)) yield return step.Settings;
            if (field.Kind is "Object" or "Array")
                foreach (var settings in StoredValueSettings(field.Fields)) yield return settings;
        }
    }

    private static string StoredReference(Dictionary<string, string> settings)
    {
        if (!settings.TryGetValue(StoredValueTransformModule.ReferenceSetting, out var reference) || string.IsNullOrWhiteSpace(reference)
            || reference.Length > 512 || reference.Contains("{{", StringComparison.Ordinal))
            throw new ArgumentException("A stored-value mapping requires a valid stored reference name of at most 512 characters.");
        return reference;
    }

    private static string ResolveParsedMapValues(string value, IReadOnlyDictionary<string, string> values, Action<string> onMissing, MappingEnvironmentPolicy? environment)
    {
        var substituted = Substitute(value, values, onMissing);
        var hasLiteralName = substituted.Contains(StoredValueTransformModule.ModuleId, StringComparison.OrdinalIgnoreCase);
        if (!hasLiteralName && !substituted.Contains("\\u", StringComparison.Ordinal)) return substituted;
        ParsedDataMap map;
        try { map = ParsedDataMapping.ReadMap(substituted); }
        catch (ArgumentException) when (!hasLiteralName) { return substituted; }
        var storedSettings = StoredValueSettings(map.Fields).ToArray();
        if (storedSettings.Length == 0) return substituted;
        foreach (var settings in storedSettings)
        {
            var reference = StoredReference(settings);
            var source = settings.GetValueOrDefault("source", "stored");
            if (source == "environment")
                settings[StoredValueTransformModule.ResolvedValueSetting] = (environment ?? throw new InvalidOperationException("Environment values are not configured for mapping by the host.")).Resolve(reference);
            else if (source == "stored")
            {
                if (!values.TryGetValue(reference, out var stored)) { onMissing(reference); continue; }
                settings[StoredValueTransformModule.ResolvedValueSetting] = stored;
            }
            else throw new ArgumentException("Stored-value mapping source must be stored or environment.");
        }
        // Dependency discovery scans the resolved JSON for tokens; braces in values must remain literal.
        var result = JsonSerializer.Serialize(map, ResolvedMapOptions);
        if (result.Length > 262_144) throw new ArgumentException("Resolved parsed-data mapping exceeds 262144 characters.");
        return result;
    }

    /// <summary>Choice settings that may hold one large definition (a map, output shape, stylesheet or schema) stored as a config value.</summary>
    internal static bool IsStoredDefinitionKey(string? key)
        => key is not null && (key.Equals("mappingJson", StringComparison.OrdinalIgnoreCase) || key.Equals("shapeJson", StringComparison.OrdinalIgnoreCase)
            || key.Equals("xsltText", StringComparison.OrdinalIgnoreCase) || key.Equals("schemaText", StringComparison.OrdinalIgnoreCase));

    [GeneratedRegex(@"\A\{\{config:(?<reference>[^{}\r\n]+)\}\}\z")]
    private static partial Regex WholeConfigTokenPattern();

    /// <summary>True when any stored-definition setting is exactly one <c>{{config:reference}}</c> token that must be resolved when the choice is rendered.</summary>
    internal static bool HasStoredDefinitionReference(IReadOnlyDictionary<string, string> settings)
        => settings.Any(pair => IsStoredDefinitionKey(pair.Key) && WholeConfigTokenPattern().IsMatch(pair.Value));

    /// <summary>
    /// Resolves the stored-definition references of one render dispatch choice. Only the selected choice is expanded, so a dispatch can name many large maps
    /// without loading them all. A missing value fails closed.
    /// </summary>
    internal static IReadOnlyDictionary<string, string> ResolveStoredDefinitions(IReadOnlyDictionary<string, string> settings, Func<string, string?> lookup)
    {
        Dictionary<string, string>? resolved = null;
        foreach (var (key, value) in settings)
        {
            if (!IsStoredDefinitionKey(key) || WholeConfigTokenPattern().Match(value) is not { Success: true } token) continue;
            var reference = token.Groups["reference"].Value;
            var stored = lookup(reference) ?? throw new InvalidOperationException($"Configuration reference '{reference}' used by a render choice has no stored value. Set it before running the flow.");
            if (stored.Length > 1_000_000) throw new ArgumentException($"Configuration reference '{reference}' exceeds 1,000,000 characters.");
            resolved ??= new Dictionary<string, string>(settings, StringComparer.OrdinalIgnoreCase);
            resolved[key] = stored;
        }
        return resolved ?? settings;
    }

    /// <param name="value">Structured configuration to substitute.</param>
    /// <param name="configValues">Available configuration values.</param>
    /// <param name="onMissing">Called for missing references.</param>
    /// <param name="depth">Current nested substitution depth.</param>
    /// <param name="dependenciesOnly">Collect dependencies without resolving values.</param>
    /// <param name="sizeLimit">Maximum structured configuration size.</param>
    /// <param name="deferStored">Inside render dispatch choices, a whole-value reference in a stored-definition setting is only checked for existence and stays a token.</param>
    internal static string SubstituteJson(string value, IReadOnlyDictionary<string, string>? configValues, Action<string> onMissing, int depth = 0, bool dependenciesOnly = false, int sizeLimit = 262144, bool deferStored = false)
    {
        if (depth > 8 || value.Length > sizeLimit) throw new ArgumentException("Structured configuration exceeds its JSON depth or size limit.");
        var token = TokenPattern().Match(value);
        // A whole-value reference contains the definition, not an escaped JSON string. Stored values are never expanded recursively.
        if (token.Success && token.Index == 0 && token.Length == value.Length) return Substitute(value, configValues, onMissing);
        var maxDepth = sizeLimit == 1_000_000 ? 128 : 64;
        JsonNode root;
        try { root = JsonNode.Parse(value, documentOptions: new JsonDocumentOptions { MaxDepth = maxDepth }) ?? throw new ArgumentException("Structured configuration JSON cannot be null."); }
        catch (JsonException exception) { throw new ArgumentException("Invalid structured configuration JSON.", exception); }
        JsonNode? Visit(JsonNode? node, string? key, int level)
        {
            if (level > maxDepth) throw new ArgumentException($"Structured configuration JSON exceeds {maxDepth} levels.");
            if (node is JsonValue scalar && scalar.TryGetValue<string>(out var text))
            {
                if (dependenciesOnly && key == "mappingJson" && string.IsNullOrWhiteSpace(text))
                    return JsonValue.Create(text);
                if (deferStored && IsStoredDefinitionKey(key) && WholeConfigTokenPattern().Match(text) is { Success: true } stored)
                {
                    var reference = stored.Groups["reference"].Value;
                    if (!dependenciesOnly && (configValues is null || !configValues.ContainsKey(reference))) onMissing(reference);
                    return JsonValue.Create(text);
                }
                return JsonValue.Create(key is "stagesJson" or "casesJson" or "renderChoicesJson" or "sendsJson" or "policyJson" or "mappingJson" or "decisionJson" or "promotionsJson"
                    ? SubstituteJson(text, configValues, onMissing, depth + 1, dependenciesOnly, deferStored: key is "casesJson" or "renderChoicesJson")
                    : dependenciesOnly && key != "module" ? text : Substitute(text, configValues, onMissing));
            }
            if (node is JsonObject record)
                return new JsonObject(record.Select(pair => new KeyValuePair<string, JsonNode?>(pair.Key, Visit(pair.Value, pair.Key, level + 1))));
            if (node is JsonArray array)
                return new JsonArray(array.Select(item => Visit(item, null, level + 1)).ToArray());
            return node?.DeepClone();
        }
        return Visit(root, null, 0)!.ToJsonString();
    }

    internal static string Substitute(string value, IReadOnlyDictionary<string, string>? configValues, Action<string> onMissing)
        => TokenPattern().Replace(value, match =>
        {
            var reference = match.Groups["reference"].Value;
            if (configValues is not null && configValues.TryGetValue(reference, out var storedValue))
            {
                return storedValue;
            }

            onMissing(reference);
            return match.Value;
        });

    public IReadOnlyList<ConfigReferenceUsage> FindReferenceUsages(IEnumerable<PipelineDefinition> pipelines)
    {
        var configValues = runtimeConfigurationStore.GetState().ConfigValues;
        var usages = new List<ConfigReferenceUsage>();

        foreach (var pipeline in pipelines)
        {
            for (var i = 0; i < pipeline.Fetches.Count; i++)
            {
                ScanStep(pipeline.Fetches[i].Fetch, pipeline.Id, $"fetches[{i}].fetch.settings", configValues, usages);
            }

            for (var i = 0; i < pipeline.Parses.Count; i++)
            {
                ScanStep(pipeline.Parses[i].Parse, pipeline.Id, $"parses[{i}].parse.settings", configValues, usages);
            }

            for (var i = 0; i < pipeline.Augments.Count; i++)
            {
                ScanStep(pipeline.Augments[i], pipeline.Id, $"augments[{i}].settings", configValues, usages);
            }

            for (var i = 0; i < pipeline.Deliveries.Count; i++)
            {
                var route = pipeline.Deliveries[i];
                ScanStep(route.Render, pipeline.Id, $"deliveries[{i}].render.settings", configValues, usages);
                for (var j = 0; j < route.Delivers.Count; j++)
                {
                    var action = route.Delivers[j];
                    ScanStep(action.Deliver, pipeline.Id, $"deliveries[{i}].delivers[{j}].deliver.settings", configValues, usages);
                    if (action.Compensation is not null)
                    {
                        ScanStep(action.Compensation, pipeline.Id, $"deliveries[{i}].delivers[{j}].compensation.settings", configValues, usages);
                    }
                }
            }
        }

        return usages;
    }

    private static void ScanStep(ModuleStepDefinition step, string flowId, string settingPathPrefix, IReadOnlyDictionary<string, string> configValues, List<ConfigReferenceUsage> usages)
    {
        foreach (var (key, value) in step.Settings)
        {
            var references = TokenPattern().Matches(value).Select(match => match.Groups["reference"].Value)
                .Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (var reference in references)
            {
                usages.Add(new ConfigReferenceUsage(reference, flowId, $"{settingPathPrefix}.{key}", configValues.ContainsKey(reference)));
            }
            if (step.Module.Equals("parsed-data-map-augment", StringComparison.OrdinalIgnoreCase)
                && key.Equals("mappingJson", StringComparison.OrdinalIgnoreCase)
                && (value.Contains(StoredValueTransformModule.ModuleId, StringComparison.OrdinalIgnoreCase) || value.Contains("\\u", StringComparison.Ordinal)))
            {
                ParsedDataMap map;
                try { map = ParsedDataMapping.ReadMap(value); }
                catch (ArgumentException) { continue; }
                foreach (var reference in StoredValueSettings(map.Fields).Where(settings => settings.GetValueOrDefault("source", "stored") == "stored")
                    .Select(settings => settings.GetValueOrDefault(StoredValueTransformModule.ReferenceSetting))
                    .Where(reference => !string.IsNullOrWhiteSpace(reference)).Distinct(StringComparer.OrdinalIgnoreCase))
                    usages.Add(new ConfigReferenceUsage(reference!, flowId, $"{settingPathPrefix}.{key}", configValues.ContainsKey(reference!)));
            }
        }
    }
}
