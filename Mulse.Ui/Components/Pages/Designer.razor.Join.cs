using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Mulse.Ui.Components.Shared;
using Mulse.Ui.Models;

namespace Mulse.Ui.Components.Pages;

// The generic module-settings editor (rendered via RenderTreeBuilder) and the multi-source
// join/map augment editor (join keys + field mappings, persisted as JSON node settings).
public partial class Designer
{
    // onSettingChanged, when supplied, replaces the default "write straight into the dictionary" behavior, so a
    // caller whose settings dictionary is persisted elsewhere (e.g. a join mapping row's transform settings, which
    // are serialized into the node's mappingJson setting) can persist each change itself.
    private RenderFragment RenderSettingsEditor(
        IReadOnlyList<ModuleSettingViewModel>? settingDescriptors,
        Dictionary<string, string> settings,
        Action<string, string?>? onSettingChanged = null) => builder =>
    {
        if (settingDescriptors is null || settingDescriptors.Count == 0)
        {
            return;
        }

        // RenderTreeBuilder sequence numbers identify source locations and stay fixed across loop iterations.
        builder.OpenElement(0, "div");
        builder.AddAttribute(1, "class", "settings-grid");

        foreach (var setting in settingDescriptors)
        {
            builder.OpenElement(2, "div");
            builder.AddAttribute(3, "class", "setting-row");

            builder.OpenElement(4, "label");
            builder.AddAttribute(5, "class", "field-label");
            builder.AddContent(6, setting.Label);
            if (setting.IsRequired)
            {
                builder.AddContent(7, " *");
            }
            builder.CloseElement();

            builder.OpenComponent<ReferenceInput>(8);
            builder.SetKey((settings, setting.Key));
            builder.AddAttribute(9, "Label", setting.Label);
            builder.AddAttribute(10, "InputKind", setting.InputKind);
            builder.AddAttribute(11, "Value", GetSettingValue(settings, setting));
            builder.AddAttribute(12, "ValueChanged", EventCallback.Factory.Create<string>(this, value => SetSettingValue(settings, setting.Key, value, onSettingChanged)));
            builder.AddAttribute(13, "Options", setting.Options);
            builder.AddAttribute(14, "References", _configReferences);
            builder.AddAttribute(15, "DefaultValue", setting.DefaultValue);
            builder.CloseComponent();

            if (!string.IsNullOrEmpty(setting.Description))
            {
                builder.OpenElement(20, "div");
                builder.AddAttribute(21, "class", "module-description");
                builder.AddContent(22, setting.Description);
                builder.CloseElement();
            }

            builder.CloseElement();
        }

        builder.CloseElement();
    };

    private static string GetSettingValue(Dictionary<string, string> settings, ModuleSettingViewModel setting)
        => settings.TryGetValue(setting.Key, out var value) ? value : setting.DefaultValue ?? string.Empty;

    private void SetSettingValue(Dictionary<string, string> settings, string key, string? value, Action<string, string?>? onSettingChanged = null)
    {
        if (onSettingChanged is not null)
        {
            onSettingChanged(key, value);
            return;
        }

        settings[key] = value ?? string.Empty;
    }

    private bool IsJoinNode(FlowNode node)
        => node.Stage == NodeStage.Augment && string.Equals(node.ModuleId, JoinModuleId, StringComparison.OrdinalIgnoreCase);

    private static string NormalizeLeftSourceValue(string? value)
        => string.IsNullOrWhiteSpace(value) ? WorkingDocumentSelector : value;

    private static string JoinSourceJson(FlowNode node)
    {
        var source = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in new[] { LeftSourceKey, RightSourceKey, JoinKindKey, CardinalityKey, NestedPathKey, JoinKeysKey, MappingsKey })
        {
            if (node.Settings.TryGetValue(key, out var value)) source[key] = value;
        }
        return JsonSerializer.Serialize(source, JsonOptions);
    }

    private static string CardinalityLabel(string cardinality) => cardinality switch
    {
        "Nested" => "Nested (one record per left row)",
        _ => "Fan out (one record per matched pair)"
    };

    private string JoinSideName(FlowNode node, string side)
    {
        if (string.Equals(side, "Right", StringComparison.OrdinalIgnoreCase))
        {
            var rightSourceId = node.Settings.GetValueOrDefault(RightSourceKey);
            return string.IsNullOrWhiteSpace(rightSourceId) ? "right source" : rightSourceId;
        }

        var leftSourceId = NormalizeLeftSourceValue(node.Settings.GetValueOrDefault(LeftSourceKey));
        return string.Equals(leftSourceId, WorkingDocumentSelector, StringComparison.Ordinal) ? "working document" : leftSourceId;
    }

    private string JoinSideLabel(FlowNode node, string sourceKind)
        => sourceKind switch
        {
            _ when string.Equals(sourceKind, "Literal", StringComparison.OrdinalIgnoreCase) => "Literal",
            _ when string.Equals(sourceKind, "Transform", StringComparison.OrdinalIgnoreCase) => "Transform",
            _ => $"{sourceKind} ({JoinSideName(node, sourceKind)})"
        };

    // Row-aware variant for the mapping table's "Reads from" dropdown, so a Transform row shows which module it uses.
    private string JoinSideLabel(FlowNode node, FieldMappingRow row, string sourceKind)
    {
        if (!string.Equals(sourceKind, "Transform", StringComparison.OrdinalIgnoreCase))
        {
            return JoinSideLabel(node, sourceKind);
        }

        var moduleName = string.IsNullOrWhiteSpace(row.TransformModule)
            ? "choose module"
            : FindCatalogModule(row.TransformModule)?.DisplayName ?? row.TransformModule;
        return $"Transform ({moduleName})";
    }

    private static readonly JsonSerializerOptions JoinReadOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
    };

    private JoinEditorState EnsureJoinEditor(FlowNode node)
    {
        var keys = node.Settings.GetValueOrDefault(JoinKeysKey);
        var mappings = node.Settings.GetValueOrDefault(MappingsKey);
        if (_joinEditors.TryGetValue(node.Id, out var existing)
            && ReferenceEquals(existing.Owner, node.Settings) && existing.KeysSource == keys && existing.MappingsSource == mappings)
            return existing;

        var state = new JoinEditorState { Owner = node.Settings, KeysSource = keys, MappingsSource = mappings };
        try
        {
            state.Keys.AddRange(DeserializeJoinKeys(keys));
            state.Mappings.AddRange(DeserializeJoinMappings(mappings));
        }
        catch (JsonException exception)
        {
            state.Keys.Clear();
            state.Mappings.Clear();
            state.Error = "Join keys and field mappings are read-only: " + exception.Message
                + " The original settings are unchanged. Inspect Source and repair the definition before editing rows.";
        }
        _joinEditors[node.Id] = state;
        return state;
    }

    private JoinEditorState EditableJoinEditor(FlowNode node)
    {
        var state = EnsureJoinEditor(node);
        if (state.Error is not null) throw new InvalidOperationException(state.Error);
        return state;
    }

    private static void RequireJoinRow<T>(ICollection<T> rows, T row) where T : class
    {
        if (!rows.Contains(row)) throw new InvalidOperationException("The join definition changed; select the row again before editing.");
    }

    private static List<T> ReadJoinRows<T>(string? json, string setting)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        using var document = JsonDocument.Parse(json);
        void ValidateProperties(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var property in element.EnumerateObject())
                {
                    if (!names.Add(property.Name)) throw new JsonException($"{setting} contains duplicate property '{property.Name}'.");
                    ValidateProperties(property.Value);
                }
            }
            else if (element.ValueKind == JsonValueKind.Array)
                foreach (var item in element.EnumerateArray()) ValidateProperties(item);
        }
        ValidateProperties(document.RootElement);
        return JsonSerializer.Deserialize<List<T>>(json, JoinReadOptions)
            ?? throw new JsonException($"{setting} must be an array, not null.");
    }

    private void SetJoinSetting(FlowNode node, string key, string? value)
    {
        node.Settings[key] = value ?? string.Empty;
    }

    private void AddJoinKey(FlowNode node)
    {
        var state = EditableJoinEditor(node);
        state.Keys.Add(new JoinKeyRow());
        WriteJoinKeys(node, state);
    }

    private void RemoveJoinKey(FlowNode node, JoinKeyRow row)
    {
        var state = EditableJoinEditor(node);
        RequireJoinRow(state.Keys, row);
        state.Keys.Remove(row);
        WriteJoinKeys(node, state);
    }

    private void SetJoinKeyPath(FlowNode node, JoinKeyRow row, bool isLeft, string? value)
    {
        var state = EditableJoinEditor(node);
        RequireJoinRow(state.Keys, row);
        if (isLeft)
        {
            row.LeftPath = value ?? string.Empty;
        }
        else
        {
            row.RightPath = value ?? string.Empty;
        }

        WriteJoinKeys(node, state);
    }

    private void AddJoinMapping(FlowNode node)
    {
        var state = EditableJoinEditor(node);
        state.Mappings.Add(new FieldMappingRow { SourceKind = "Left", Condition = "Always" });
        WriteJoinMappings(node, state);
    }

    private void RemoveJoinMapping(FlowNode node, FieldMappingRow row)
    {
        var state = EditableJoinEditor(node);
        RequireJoinRow(state.Mappings, row);
        state.Mappings.Remove(row);
        WriteJoinMappings(node, state);
    }

    private void SetJoinMappingField(FlowNode node, FieldMappingRow row, JoinMappingField field, string? value)
    {
        var state = EditableJoinEditor(node);
        RequireJoinRow(state.Mappings, row);
        var text = value ?? string.Empty;
        switch (field)
        {
            case JoinMappingField.SourceKind:
                row.SourceKind = string.IsNullOrWhiteSpace(text) ? "Left" : text;
                if (string.Equals(row.SourceKind, "Transform", StringComparison.OrdinalIgnoreCase) && row.TransformInputs.Count == 0)
                {
                    row.TransformInputs.Add(new TransformInputRow { SourceKind = "Left" });
                }
                break;
            case JoinMappingField.SourcePath:
                row.SourcePath = text;
                break;
            case JoinMappingField.TargetField:
                row.TargetField = text;
                break;
            case JoinMappingField.Condition:
                row.Condition = string.IsNullOrWhiteSpace(text) ? "Always" : text;
                break;
            case JoinMappingField.TransformModule:
                var transformModule = string.IsNullOrWhiteSpace(text) ? null : text;
                if (!string.Equals(row.TransformModule, transformModule, StringComparison.OrdinalIgnoreCase))
                {
                    // Settings are module-specific: start from the newly chosen module's defaults.
                    row.TransformModule = transformModule;
                    row.TransformSettings.Clear();
                    foreach (var setting in FindCatalogModule(transformModule)?.Settings ?? [])
                    {
                        if (setting.DefaultValue is not null)
                        {
                            row.TransformSettings[setting.Key] = setting.DefaultValue;
                        }
                    }
                }
                break;
            default:
                row.LiteralValue = text;
                break;
        }

        WriteJoinMappings(node, state);
    }

    private void AddTransformInput(FlowNode node, FieldMappingRow row)
    {
        var state = EditableJoinEditor(node);
        RequireJoinRow(state.Mappings, row);
        row.TransformInputs.Add(new TransformInputRow { SourceKind = "Left" });
        WriteJoinMappings(node, state);
    }

    private void RemoveTransformInput(FlowNode node, FieldMappingRow row, TransformInputRow input)
    {
        var state = EditableJoinEditor(node);
        RequireJoinRow(state.Mappings, row);
        RequireJoinRow(row.TransformInputs, input);
        row.TransformInputs.Remove(input);
        WriteJoinMappings(node, state);
    }

    private void SetTransformInputField(FlowNode node, FieldMappingRow row, TransformInputRow input, JoinMappingField field, string? value)
    {
        var state = EditableJoinEditor(node);
        RequireJoinRow(state.Mappings, row);
        RequireJoinRow(row.TransformInputs, input);
        var text = value ?? string.Empty;
        switch (field)
        {
            case JoinMappingField.SourceKind:
                input.SourceKind = string.IsNullOrWhiteSpace(text) ? "Left" : text;
                break;
            case JoinMappingField.SourcePath:
                input.SourcePath = text;
                break;
            case JoinMappingField.LiteralValue:
                input.LiteralValue = text;
                break;
        }

        WriteJoinMappings(node, state);
    }

    private void SetTransformSetting(FlowNode node, FieldMappingRow row, string settingKey, string? value)
    {
        var state = EditableJoinEditor(node);
        RequireJoinRow(state.Mappings, row);
        row.TransformSettings[settingKey] = value ?? string.Empty;
        WriteJoinMappings(node, state);
    }

    private static void WriteJoinKeys(FlowNode node, JoinEditorState state)
    {
        var keys = state.Keys
            .Select(static row => new JoinKeyDto { LeftPath = row.LeftPath, RightPath = row.RightPath })
            .ToArray();
        node.Settings[JoinKeysKey] = state.KeysSource = JsonSerializer.Serialize(keys, JsonOptions);
    }

    private static void WriteJoinMappings(FlowNode node, JoinEditorState state)
    {
        var mappings = state.Mappings
            .Select(static row =>
            {
                // Transform details are kept on the row while editing (so toggling the kind back restores them) but
                // are only persisted for Transform rows.
                var isTransform = string.Equals(row.SourceKind, "Transform", StringComparison.OrdinalIgnoreCase);
                return new JoinMappingDto
                {
                    SourceKind = row.SourceKind,
                    SourcePath = row.SourcePath,
                    TargetField = row.TargetField,
                    Condition = row.Condition,
                    LiteralValue = string.IsNullOrEmpty(row.LiteralValue) ? null : row.LiteralValue,
                    TransformModule = isTransform && !string.IsNullOrWhiteSpace(row.TransformModule) ? row.TransformModule : null,
                    TransformInputs = isTransform
                        ? row.TransformInputs
                            .Select(static input => new TransformInputDto
                            {
                                SourceKind = input.SourceKind,
                                SourcePath = input.SourcePath,
                                LiteralValue = string.IsNullOrEmpty(input.LiteralValue) ? null : input.LiteralValue
                            })
                            .ToArray()
                        : null,
                    TransformSettings = isTransform && row.TransformSettings.Count > 0
                        ? new Dictionary<string, string>(row.TransformSettings, StringComparer.OrdinalIgnoreCase)
                        : null
                };
            })
            .ToArray();
        node.Settings[MappingsKey] = state.MappingsSource = JsonSerializer.Serialize(mappings, JsonOptions);
    }

    private static List<JoinKeyRow> DeserializeJoinKeys(string? json)
    {
        var keys = ReadJoinRows<JoinKeyDto>(json, JoinKeysKey);
        if (keys.Any(key => key is null)) throw new JsonException("Join keys cannot contain null rows.");
        return keys.Select(static key => new JoinKeyRow { LeftPath = key.LeftPath ?? string.Empty, RightPath = key.RightPath ?? string.Empty }).ToList();
    }

    private static List<FieldMappingRow> DeserializeJoinMappings(string? json)
    {
        var mappings = ReadJoinRows<JoinMappingDto>(json, MappingsKey);
        var rows = new List<FieldMappingRow>();
        foreach (var mapping in mappings)
        {
            if (mapping is null) throw new JsonException("Join mappings cannot contain null rows.");
            var kind = string.IsNullOrWhiteSpace(mapping.SourceKind) ? "Left" : mapping.SourceKind;
            var condition = string.IsNullOrWhiteSpace(mapping.Condition) ? "Always" : mapping.Condition;
            if (!SourceKindOptions.Contains(kind, StringComparer.OrdinalIgnoreCase)
                || !ConditionOptions.Contains(condition, StringComparer.OrdinalIgnoreCase))
                throw new JsonException("A join mapping has a source kind or condition that the editor does not support.");
            if (!kind.Equals("Transform", StringComparison.OrdinalIgnoreCase)
                && (mapping.TransformModule is not null || mapping.TransformInputs is not null || mapping.TransformSettings is not null))
                throw new JsonException("A non-transform mapping contains transform settings that the editor cannot preserve.");
            if (mapping.TransformModule is { Length: > 0 } module && string.IsNullOrWhiteSpace(module))
                throw new JsonException("A transform module contains only whitespace.");
            if (mapping.TransformInputs is not null && mapping.TransformInputs.Any(input => input is null
                || (!string.IsNullOrWhiteSpace(input.SourceKind) && !ScalarSourceKindOptions.Contains(input.SourceKind, StringComparer.OrdinalIgnoreCase))))
                throw new JsonException("A transform input is null or has an unsupported source kind.");
            if (mapping.TransformSettings is not null && mapping.TransformSettings.Any(setting => setting.Value is null))
                throw new JsonException("Transform settings cannot contain null values.");

            var row = new FieldMappingRow
            {
                SourceKind = kind,
                SourcePath = mapping.SourcePath ?? string.Empty,
                TargetField = mapping.TargetField ?? string.Empty,
                Condition = condition,
                LiteralValue = mapping.LiteralValue ?? string.Empty,
                TransformModule = string.IsNullOrWhiteSpace(mapping.TransformModule) ? null : mapping.TransformModule
            };
            row.TransformInputs.AddRange((mapping.TransformInputs ?? []).Select(static input => new TransformInputRow
            {
                SourceKind = string.IsNullOrWhiteSpace(input.SourceKind) ? "Left" : input.SourceKind,
                SourcePath = input.SourcePath ?? string.Empty,
                LiteralValue = input.LiteralValue ?? string.Empty
            }));
            if (mapping.TransformSettings is not null)
                foreach (var setting in mapping.TransformSettings) row.TransformSettings[setting.Key] = setting.Value;
            rows.Add(row);
        }
        return rows;
    }
}
