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
            && JoinStateCurrent(node, existing) && existing.KeysSource == keys && existing.MappingsSource == mappings)
        {
            existing.WorkspaceScope = RegisterJoinWorkspace(node, existing.Error is null);
            return existing;
        }

        var state = new JoinEditorState { Owner = node.Settings, KeysSource = keys, MappingsSource = mappings, SettingsSnapshot = JsonSerializer.Serialize(node.Settings, JsonOptions) };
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
        state.WorkspaceScope = RegisterJoinWorkspace(node, state.Error is null);
        _joinEditors[node.Id] = state;
        return state;
    }

    private MappingOwnerScope RegisterJoinWorkspace(FlowNode node, bool editable)
    {
        var nodeScope = _mappingWorkspace.GetOwner(_mappingWorkspace.Root, node, "join-node");
        var scope = _mappingWorkspace.GetOwner(nodeScope, node.Settings, "join-map", JsonSerializer.Serialize(node.Settings, JsonOptions));
        _mappingWorkspace.SetCapabilities(scope.Identity,
        [
            new("ConfigureJoin", MappingCapabilityStatus.Editable, ""),
            new("EditMapping", editable ? MappingCapabilityStatus.Editable : MappingCapabilityStatus.SourceOnly,
                editable ? "" : "Repair the authoritative join key/mapping JSON before editing rows."),
            new("Preview", MappingCapabilityStatus.Editable, "")
        ]);
        return scope;
    }

    private bool JoinStateCurrent(FlowNode node, JoinEditorState state)
        => _nodes.Contains(node) && ReferenceEquals(state.Owner, node.Settings) && state.SettingsSnapshot == JsonSerializer.Serialize(node.Settings, JsonOptions)
            && state.WorkspaceScope is { } scope && scope.Identity.DraftId == _mappingWorkspace.DraftId
            && _mappingWorkspace.Get(scope.Identity).Revision == scope.Revision;

    private void RecordJoinMutation(FlowNode node)
    {
        var state = _joinEditors.GetValueOrDefault(node.Id) ?? EnsureJoinEditor(node);
        if (state.WorkspaceScope is null) return;
        state.SettingsSnapshot = JsonSerializer.Serialize(node.Settings, JsonOptions);
        state.WorkspaceScope = _mappingWorkspace.RecordMutation(state.WorkspaceScope.Identity, state.SettingsSnapshot);
        state.WorkspaceScope = RegisterJoinWorkspace(node, state.Error is null);
    }

    private bool TryEditableJoinEditor(FlowNode node, out JoinEditorState state)
    {
        if (!_nodes.Contains(node))
        {
            _errorMessage = "The join was removed; reopen the flow before editing.";
            state = new JoinEditorState { Notice = _errorMessage };
            return false;
        }
        if (_joinEditors.TryGetValue(node.Id, out var previous) && !JoinStateCurrent(node, previous))
        {
            state = EnsureJoinEditor(node);
            state.Notice = "The join definition changed; select the row again before editing.";
            return false;
        }
        state = EnsureJoinEditor(node);
        if (state.Error is not null) return false;
        var capability = _mappingWorkspace.GetCapability(state.WorkspaceScope!.Identity, "EditMapping");
        if (capability.Status != MappingCapabilityStatus.Editable)
        {
            state.Notice = capability.Reason;
            return false;
        }
        state.Notice = null;
        return true;
    }

    private static bool HasJoinRow<T>(JoinEditorState state, ICollection<T> rows, T row) where T : class
    {
        if (rows.Contains(row)) return true;
        state.Notice = "The join definition changed; select the row again before editing.";
        return false;
    }

    private static List<T> ReadJoinRows<T>(string? json, string setting)
    {
        if (json is null) return [];
        if (string.IsNullOrWhiteSpace(json)) throw new JsonException($"{setting} is blank; expected a JSON array.");
        using var document = JsonDocument.Parse(json);
        MappingJsonValidation.RejectDuplicateProperties(document.RootElement, setting);
        return JsonSerializer.Deserialize<List<T>>(json, JoinReadOptions)
            ?? throw new JsonException($"{setting} must be an array, not null.");
    }

    private bool JoinViewCurrent(FlowNode node, JoinEditorState state, MappingOwnerScope? scope, string? snapshot)
    {
        if (_joinEditors.TryGetValue(node.Id, out var current) && ReferenceEquals(current, state)
            && current.WorkspaceScope == scope && current.SettingsSnapshot == snapshot && JoinStateCurrent(node, current)) return true;
        if (_nodes.Contains(node)) EnsureJoinEditor(node).Notice = "The join definition changed; reopen the join before editing.";
        else _errorMessage = "The join was removed; reopen the flow before editing.";
        return false;
    }

    private void ApplyJoinViewAction(FlowNode node, JoinEditorState state, MappingOwnerScope? scope, string? snapshot, Action action)
    {
        if (JoinViewCurrent(node, state, scope, snapshot)) action();
    }

    private void SetJoinSettingFromView(FlowNode node, JoinEditorState state, MappingOwnerScope? scope, string? snapshot, string key, string? value)
    {
        if (JoinViewCurrent(node, state, scope, snapshot)) SetJoinSetting(node, key, value);
    }

    private void AddJoinKeyFromView(FlowNode node, JoinEditorState state, MappingOwnerScope? scope, string? snapshot)
    {
        if (JoinViewCurrent(node, state, scope, snapshot)) AddJoinKey(node);
    }

    private void AddJoinMappingFromView(FlowNode node, JoinEditorState state, MappingOwnerScope? scope, string? snapshot)
    {
        if (JoinViewCurrent(node, state, scope, snapshot)) AddJoinMapping(node);
    }

    private void SetJoinSetting(FlowNode node, string key, string? value)
    {
        if (!_nodes.Contains(node)) { _errorMessage = "The join was removed; reopen the flow before editing."; return; }
        if (_joinEditors.TryGetValue(node.Id, out var state) && !JoinStateCurrent(node, state))
        {
            state = EnsureJoinEditor(node);
            state.Notice = "The join definition changed; reopen the join before editing.";
            return;
        }
        var next = value ?? string.Empty;
        if (node.Settings.GetValueOrDefault(key) == next) return;
        node.Settings[key] = next;
        RecordJoinMutation(node);
    }

    private void AddJoinKey(FlowNode node)
    {
        if (!TryEditableJoinEditor(node, out var state)) return;
        state.Keys.Add(new JoinKeyRow());
        WriteJoinKeys(node, state);
    }

    private void RemoveJoinKey(FlowNode node, JoinKeyRow row)
    {
        if (!TryEditableJoinEditor(node, out var state) || !HasJoinRow(state, state.Keys, row)) return;
        state.Keys.Remove(row);
        WriteJoinKeys(node, state);
    }

    private void SetJoinKeyPath(FlowNode node, JoinKeyRow row, bool isLeft, string? value)
    {
        if (!TryEditableJoinEditor(node, out var state) || !HasJoinRow(state, state.Keys, row)) return;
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
        if (!TryEditableJoinEditor(node, out var state)) return;
        state.Mappings.Add(new FieldMappingRow { SourceKind = "Left", Condition = "Always" });
        WriteJoinMappings(node, state);
    }

    private void RemoveJoinMapping(FlowNode node, FieldMappingRow row)
    {
        if (!TryEditableJoinEditor(node, out var state) || !HasJoinRow(state, state.Mappings, row)) return;
        state.Mappings.Remove(row);
        WriteJoinMappings(node, state);
    }

    private void SetJoinMappingField(FlowNode node, FieldMappingRow row, JoinMappingField field, string? value)
    {
        if (!TryEditableJoinEditor(node, out var state) || !HasJoinRow(state, state.Mappings, row)) return;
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
                row.HasLiteralValue = true;
                break;
        }

        WriteJoinMappings(node, state);
    }

    private void AddTransformInput(FlowNode node, FieldMappingRow row)
    {
        if (!TryEditableJoinEditor(node, out var state) || !HasJoinRow(state, state.Mappings, row)) return;
        row.TransformInputs.Add(new TransformInputRow { SourceKind = "Left" });
        WriteJoinMappings(node, state);
    }

    private void RemoveTransformInput(FlowNode node, FieldMappingRow row, TransformInputRow input)
    {
        if (!TryEditableJoinEditor(node, out var state) || !HasJoinRow(state, state.Mappings, row)
            || !HasJoinRow(state, row.TransformInputs, input)) return;
        row.TransformInputs.Remove(input);
        WriteJoinMappings(node, state);
    }

    private void SetTransformInputField(FlowNode node, FieldMappingRow row, TransformInputRow input, JoinMappingField field, string? value)
    {
        if (!TryEditableJoinEditor(node, out var state) || !HasJoinRow(state, state.Mappings, row)
            || !HasJoinRow(state, row.TransformInputs, input)) return;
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
                input.HasLiteralValue = true;
                break;
        }

        WriteJoinMappings(node, state);
    }

    private void SetTransformSetting(FlowNode node, FieldMappingRow row, string settingKey, string? value)
    {
        if (!TryEditableJoinEditor(node, out var state) || !HasJoinRow(state, state.Mappings, row)) return;
        row.TransformSettings[settingKey] = value ?? string.Empty;
        WriteJoinMappings(node, state);
    }

    private void WriteJoinKeys(FlowNode node, JoinEditorState state)
    {
        var keys = state.Keys
            .Select(static row => new JoinKeyDto { LeftPath = row.LeftPath, RightPath = row.RightPath })
            .ToArray();
        node.Settings[JoinKeysKey] = state.KeysSource = JsonSerializer.Serialize(keys, JsonOptions);
        RecordJoinMutation(node);
    }

    private void WriteJoinMappings(FlowNode node, JoinEditorState state)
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
                    LiteralValue = row.HasLiteralValue ? row.LiteralValue : null,
                    TransformModule = isTransform && !string.IsNullOrWhiteSpace(row.TransformModule) ? row.TransformModule : null,
                    TransformInputs = isTransform
                        ? row.TransformInputs
                            .Select(static input => new TransformInputDto
                            {
                                SourceKind = input.SourceKind,
                                SourcePath = input.SourcePath,
                                LiteralValue = input.HasLiteralValue ? input.LiteralValue : null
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
        RecordJoinMutation(node);
    }

    private static List<JoinKeyRow> DeserializeJoinKeys(string? json)
    {
        var keys = ReadJoinRows<JoinKeyDto>(json, JoinKeysKey);
        if (keys.Any(key => key is null || key.LeftPath is null || key.RightPath is null))
            throw new JsonException("Join keys cannot contain null rows or null paths.");
        return keys.Select(static key => new JoinKeyRow { LeftPath = key.LeftPath!, RightPath = key.RightPath! }).ToList();
    }

    private static List<FieldMappingRow> DeserializeJoinMappings(string? json)
    {
        var mappings = ReadJoinRows<JoinMappingDto>(json, MappingsKey);
        var rows = new List<FieldMappingRow>();
        foreach (var mapping in mappings)
        {
            if (mapping is null) throw new JsonException("Join mappings cannot contain null rows.");
            var kind = SourceKindOptions.FirstOrDefault(value => string.Equals(value, mapping.SourceKind, StringComparison.OrdinalIgnoreCase));
            var condition = ConditionOptions.FirstOrDefault(value => string.Equals(value, mapping.Condition, StringComparison.OrdinalIgnoreCase));
            if (kind is null || condition is null || mapping.SourcePath is null || mapping.TargetField is null)
                throw new JsonException("A join mapping has a null path, unsupported source kind or unsupported condition.");
            if (!kind.Equals("Transform", StringComparison.OrdinalIgnoreCase)
                && (mapping.TransformModule is not null || mapping.TransformInputs is not null || mapping.TransformSettings is not null))
                throw new JsonException("A non-transform mapping contains transform settings that the editor cannot preserve.");
            if (mapping.TransformModule is { Length: > 0 } module && string.IsNullOrWhiteSpace(module))
                throw new JsonException("A transform module contains only whitespace.");
            if (mapping.TransformInputs is not null && mapping.TransformInputs.Any(input => input is null || input.SourcePath is null
                || !ScalarSourceKindOptions.Contains(input.SourceKind, StringComparer.OrdinalIgnoreCase)))
                throw new JsonException("A transform input has a null path or unsupported source kind.");
            if (mapping.TransformSettings is not null && mapping.TransformSettings.Any(setting => setting.Value is null))
                throw new JsonException("Transform settings cannot contain null values.");

            var row = new FieldMappingRow
            {
                SourceKind = kind,
                SourcePath = mapping.SourcePath,
                TargetField = mapping.TargetField,
                Condition = condition,
                LiteralValue = mapping.LiteralValue ?? string.Empty,
                HasLiteralValue = mapping.LiteralValue is not null,
                TransformModule = string.IsNullOrWhiteSpace(mapping.TransformModule) ? null : mapping.TransformModule
            };
            row.TransformInputs.AddRange((mapping.TransformInputs ?? []).Select(static input => new TransformInputRow
            {
                SourceKind = ScalarSourceKindOptions.First(value => string.Equals(value, input.SourceKind, StringComparison.OrdinalIgnoreCase)),
                SourcePath = input.SourcePath!,
                LiteralValue = input.LiteralValue ?? string.Empty,
                HasLiteralValue = input.LiteralValue is not null
            }));
            if (mapping.TransformSettings is not null)
                foreach (var setting in mapping.TransformSettings) row.TransformSettings[setting.Key] = setting.Value;
            rows.Add(row);
        }
        return rows;
    }
}
