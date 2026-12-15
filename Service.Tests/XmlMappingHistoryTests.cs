using System.Collections;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Mulse.Ui.Components.Shared;
using Mulse.Ui.Models;

namespace Service.Tests;

public sealed class XmlMappingHistoryTests
{
    private const string Original = "{\"version\":1,\"targetRoot\":\"Result\",\"fields\":[]}";

    [Fact]
    public async Task EditsAndReplacement_UndoRedoExactDraftAndDiscardRedoOnNewEdit()
    {
        var settings = new Dictionary<string, string> { ["mappingJson"] = Original, ["other"] = "preserved" };
        var editor = Create(settings);
        await CallAsync(editor, "AddFieldAsync");
        var map = Map(editor);
        var field = Assert.Single(map.Fields);
        field.SourcePath = "/Order/Id";
        field.TargetPath = "Id";
        await CallAsync(editor, "WriteAsync");
        var mapped = settings["mappingJson"];
        var output = new Mulse.CompatibilityPack.XmlMappingEngine(mapped).Transform("<Order><Id>42</Id></Order>", TestContext.Current.CancellationToken);
        Assert.Contains("<Id>42</Id>", output);

        const string replacement = "{\"version\":9,\"future\":true}";
        await CallAsync(editor, "SetRawAsync", replacement);
        Assert.Equal(replacement, settings["mappingJson"]);
        Assert.Null(GetField(editor, "_map"));
        await CallAsync(editor, "UndoAsync");
        Assert.Equal(mapped, settings["mappingJson"]);
        Assert.Equal("Id", Assert.Single(Map(editor).Fields).TargetPath);
        await CallAsync(editor, "RedoAsync");
        Assert.Equal(replacement, settings["mappingJson"]);
        await CallAsync(editor, "UndoAsync");
        await CallAsync(editor, "AddRepeatAsync");
        Assert.Empty((IEnumerable)GetField(editor, "_redo")!);
        Assert.Equal("preserved", settings["other"]);
    }

    [Fact]
    public async Task OwnerOrExternalChange_ClearsHistoryEvenWhenOwnersHaveIdenticalValues()
    {
        var first = new Dictionary<string, string> { ["mappingJson"] = Original };
        var editor = Create(first);
        await CallAsync(editor, "AddFieldAsync");
        var changed = first["mappingJson"];
        var second = new Dictionary<string, string> { ["mappingJson"] = changed };
        editor.Owner = second;
        editor.Value = changed;
        Call(editor, "OnParametersSet");
        await CallAsync(editor, "UndoAsync");
        Assert.Equal(changed, editor.Value);
        Assert.Empty((IEnumerable)GetField(editor, "_undo")!);

        await CallAsync(editor, "AddRepeatAsync");
        editor.Value = Original;
        Call(editor, "OnParametersSet");
        await CallAsync(editor, "UndoAsync");
        Assert.Equal(Original, editor.Value);
    }

    [Fact]
    public async Task ChoiceHistory_PersistsUndoOnlyToItsOwningChoice()
    {
        var cases = new[]
        {
            new { value = "North", module = "xml-mapping-render", settings = new Dictionary<string, string> { ["mappingJson"] = Original, ["other"] = "north" } },
            new { value = "South", module = "xml-mapping-render", settings = new Dictionary<string, string> { ["mappingJson"] = Original, ["other"] = "south" } }
        };
        var dispatchSettings = new Dictionary<string, string> { ["casesJson"] = JsonSerializer.Serialize(cases) };
        var dispatch = new RenderDispatchEditor();
        typeof(RenderDispatchEditor).GetProperty(nameof(RenderDispatchEditor.Settings))!.SetValue(dispatch, dispatchSettings);
        Call(dispatch, "OnParametersSet");
        var choices = ((IEnumerable)GetField(dispatch, "_choices")!).Cast<object>().ToArray();
        var north = (Dictionary<string, string>)choices[0].GetType().GetProperty("Settings")!.GetValue(choices[0])!;
        var south = (Dictionary<string, string>)choices[1].GetType().GetProperty("Settings")!.GetValue(choices[1])!;
        var editor = Create(north);
        editor.ValueChanged = EventCallback.Factory.Create<string>(new object(), async value => { north["mappingJson"] = value; await CallAsync(dispatch, "Persist"); });
        await CallAsync(editor, "AddFieldAsync");
        Assert.NotEqual(Original, north["mappingJson"]);
        Assert.Equal(Original, south["mappingJson"]);
        await CallAsync(editor, "UndoAsync");
        Assert.Equal(Original, north["mappingJson"]);
        using var persisted = JsonDocument.Parse(dispatchSettings["casesJson"]);
        var entries = persisted.RootElement.EnumerateArray().ToArray();
        Assert.Equal("North", entries[0].GetProperty("value").GetString());
        Assert.Equal(Original, entries[0].GetProperty("settings").GetProperty("mappingJson").GetString());
        Assert.Equal("south", entries[1].GetProperty("settings").GetProperty("other").GetString());
        Assert.Equal(Original, entries[1].GetProperty("settings").GetProperty("mappingJson").GetString());
    }

    [Fact]
    public async Task PipelineStageHistory_PreservesOtherStageSettings()
    {
        var stages = new[]
        {
            new { module = "xml-mapping-render", settings = new Dictionary<string, string> { ["mappingJson"] = Original, ["other"] = "first" } },
            new { module = "xml-mapping-render", settings = new Dictionary<string, string> { ["mappingJson"] = Original, ["other"] = "second" } }
        };
        var pipeline = new RenderPipelineEditor();
        typeof(RenderPipelineEditor).GetProperty(nameof(RenderPipelineEditor.Value))!.SetValue(pipeline, JsonSerializer.Serialize(stages));
        Call(pipeline, "OnParametersSet");
        var loaded = ((IEnumerable)GetField(pipeline, "_stages")!).Cast<object>().ToArray();
        var first = (Dictionary<string, string>)loaded[0].GetType().GetProperty("Settings")!.GetValue(loaded[0])!;
        var editor = Create(first);
        editor.ValueChanged = EventCallback.Factory.Create<string>(new object(), async value => { first["mappingJson"] = value; await CallAsync(pipeline, "Persist"); });
        await CallAsync(editor, "AddFieldAsync");
        await CallAsync(editor, "UndoAsync");
        using var persisted = JsonDocument.Parse(pipeline.Value);
        var entries = persisted.RootElement.EnumerateArray().ToArray();
        Assert.Equal(Original, entries[0].GetProperty("settings").GetProperty("mappingJson").GetString());
        Assert.Equal("first", entries[0].GetProperty("settings").GetProperty("other").GetString());
        Assert.Equal(Original, entries[1].GetProperty("settings").GetProperty("mappingJson").GetString());
        Assert.Equal("second", entries[1].GetProperty("settings").GetProperty("other").GetString());
    }

    [Fact]
    public async Task ChoiceRemoval_ConfirmUndoRedoAndOwnerSwitchPreserveExactSource()
    {
        var original = JsonSerializer.Serialize(new[] { new { value = "North", module = "xml-mapping-render", settings = new { mappingJson = Original } } });
        var settings = new Dictionary<string, string> { ["casesJson"] = original, ["other"] = "keep" };
        var dispatch = new RenderDispatchEditor();
        typeof(RenderDispatchEditor).GetProperty(nameof(RenderDispatchEditor.Settings))!.SetValue(dispatch, settings);
        Call(dispatch, "OnParametersSet");
        var choice = ((IEnumerable)GetField(dispatch, "_choices")!).Cast<object>().Single();
        Call(dispatch, "RequestRemove", choice);
        Assert.Equal(original, settings["casesJson"]);
        await CallAsync(dispatch, "ConfirmRemovalAsync");
        Assert.Equal("[]", settings["casesJson"]);
        await CallAsync(dispatch, "UndoAsync");
        Assert.Equal(original, settings["casesJson"]);
        await CallAsync(dispatch, "RedoAsync");
        Assert.Equal("[]", settings["casesJson"]);
        var other = new Dictionary<string, string> { ["casesJson"] = "[]" };
        typeof(RenderDispatchEditor).GetProperty(nameof(RenderDispatchEditor.Settings))!.SetValue(dispatch, other);
        Call(dispatch, "OnParametersSet");
        await CallAsync(dispatch, "UndoAsync");
        Assert.Equal("[]", other["casesJson"]);
        Assert.Equal("keep", settings["other"]);
    }

    [Fact]
    public async Task ChoiceHistory_PreservesAbsentAndUnsupportedDefinitions()
    {
        var settings = new Dictionary<string, string> { ["other"] = "keep" };
        var dispatch = new RenderDispatchEditor();
        typeof(RenderDispatchEditor).GetProperty(nameof(RenderDispatchEditor.Settings))!.SetValue(dispatch, settings);
        Call(dispatch, "OnParametersSet");
        await CallAsync(dispatch, "Add");
        Assert.True(settings.ContainsKey("casesJson"));
        await CallAsync(dispatch, "UndoAsync");
        Assert.False(settings.ContainsKey("casesJson"));
        await CallAsync(dispatch, "ReplaceJson", new ChangeEventArgs { Value = "{invalid" });
        Assert.Equal("{invalid", settings["casesJson"]);
        Assert.True((bool)GetField(dispatch, "_loadFailed")!);
        await CallAsync(dispatch, "UndoAsync");
        Assert.False(settings.ContainsKey("casesJson"));
        await CallAsync(dispatch, "RedoAsync");
        Assert.Equal("{invalid", settings["casesJson"]);
        Assert.Equal("keep", settings["other"]);
    }

    [Fact]
    public async Task StageRemoval_ConfirmUndoRedoAndOwnerSwitchPreserveExactSource()
    {
        var original = JsonSerializer.Serialize(new[] { new { module = "xml-mapping-render", settings = new { mappingJson = Original } } });
        var pipeline = new RenderPipelineEditor { Value = original, Owner = new object() };
        Call(pipeline, "OnParametersSet");
        var stage = ((IEnumerable)GetField(pipeline, "_stages")!).Cast<object>().Single();
        Call(pipeline, "RequestRemove", stage);
        Assert.Equal(original, pipeline.Value);
        await CallAsync(pipeline, "ConfirmRemovalAsync");
        Assert.Equal("[]", pipeline.Value);
        await CallAsync(pipeline, "UndoAsync");
        Assert.Equal(original, pipeline.Value);
        await CallAsync(pipeline, "RedoAsync");
        Assert.Equal("[]", pipeline.Value);
        pipeline.Owner = new object();
        Call(pipeline, "OnParametersSet");
        await CallAsync(pipeline, "UndoAsync");
        Assert.Equal("[]", pipeline.Value);
    }

    [Fact]
    public async Task RendererReplacement_RejectsEditsMadeAfterConfirmationWasRequested()
    {
        var stages = JsonSerializer.Serialize(new[] { new { module = "xml-mapping-render", settings = new { mappingJson = Original } } });
        var pipeline = new RenderPipelineEditor { Value = stages, Owner = new object() };
        Call(pipeline, "OnParametersSet");
        var stage = ((IEnumerable)GetField(pipeline, "_stages")!).Cast<object>().Single();
        var stageSettings = (Dictionary<string, string>)stage.GetType().GetProperty("Settings")!.GetValue(stage)!;
        await CallAsync(pipeline, "ChangeModule", stage, "xslt-render");
        stageSettings["mappingJson"] = "edited";
        await CallAsync(pipeline, "ConfirmModuleChange");
        Assert.Equal("edited", stageSettings["mappingJson"]);
        Assert.Contains("changed", (string)GetField(pipeline, "_error")!);

        var choices = JsonSerializer.Serialize(new[] { new { value = "North", module = "xml-mapping-render", settings = new { mappingJson = Original } } });
        var settings = new Dictionary<string, string> { ["casesJson"] = choices };
        var dispatch = new RenderDispatchEditor();
        typeof(RenderDispatchEditor).GetProperty(nameof(RenderDispatchEditor.Settings))!.SetValue(dispatch, settings);
        Call(dispatch, "OnParametersSet");
        var choice = ((IEnumerable)GetField(dispatch, "_choices")!).Cast<object>().Single();
        var choiceSettings = (Dictionary<string, string>)choice.GetType().GetProperty("Settings")!.GetValue(choice)!;
        await CallAsync(dispatch, "ChangeModule", choice, new ChangeEventArgs { Value = "xslt-render" });
        choiceSettings["mappingJson"] = "edited";
        await CallAsync(dispatch, "ConfirmModuleChange");
        Assert.Equal("edited", choiceSettings["mappingJson"]);
        Assert.Contains("changed", (string)GetField(dispatch, "_error")!);
    }

    [Fact]
    public async Task RemovalRequiresConfirmationAndCanBeUndone()
    {
        var settings = new Dictionary<string, string> { ["mappingJson"] = Original };
        var editor = Create(settings);
        await CallAsync(editor, "AddFieldAsync");
        var field = Assert.Single(Map(editor).Fields);
        field.TargetPath = "Id";
        await CallAsync(editor, "WriteAsync");
        var before = settings["mappingJson"];
        Call(editor, "RequestRemoveField", field);
        Assert.Single(Map(editor).Fields);
        Call(editor, "CancelChange");
        await CallAsync(editor, "ConfirmChangeAsync");
        Assert.Single(Map(editor).Fields);
        Call(editor, "RequestRemoveField", field);
        await CallAsync(editor, "ConfirmChangeAsync");
        Assert.Empty(Map(editor).Fields);
        await CallAsync(editor, "UndoAsync");
        Assert.Equal(before, settings["mappingJson"]);
    }

    [Fact]
    public async Task PendingRemoval_IsCancelledWhenTheOwnerChanges()
    {
        var first = new Dictionary<string, string> { ["mappingJson"] = Original };
        var editor = Create(first);
        await CallAsync(editor, "AddFieldAsync");
        var originalDraft = first["mappingJson"];
        Call(editor, "RequestRemoveField", Assert.Single(Map(editor).Fields));
        var second = new Dictionary<string, string> { ["mappingJson"] = originalDraft };
        editor.Owner = second;
        editor.Value = originalDraft;
        Call(editor, "OnParametersSet");
        await CallAsync(editor, "ConfirmChangeAsync");
        Assert.Single(Map(editor).Fields);
        Assert.Equal(originalDraft, first["mappingJson"]);
        Assert.Equal(originalDraft, editor.Value);
    }

    [Fact]
    public async Task ConfirmedFunctionRemoval_IsUndoableWithOriginalSource()
    {
        var settings = new Dictionary<string, string> { ["mappingJson"] = Original };
        var editor = Create(settings);
        var function = new XmlCustomFunctionViewModel { Name = "Original", OriginalSource = "source evidence" };
        Map(editor).CustomFunctions.Add(function);
        Map(editor).Version = 2;
        await CallAsync(editor, "WriteAsync");
        var before = settings["mappingJson"];
        var functions = new XmlCustomFunctionsEditor();
        typeof(XmlCustomFunctionsEditor).GetProperty(nameof(XmlCustomFunctionsEditor.Map))!.SetValue(functions, Map(editor));
        typeof(XmlCustomFunctionsEditor).GetProperty(nameof(XmlCustomFunctionsEditor.Changed))!.SetValue(functions,
            EventCallback.Factory.Create(new object(), () => CallAsync(editor, "WriteAsync")));
        Call(functions, "RequestChange", function, "Remove?", (Func<Task>)(() => CallAsync(functions, "RemoveAsync", function)));
        Assert.Single(Map(editor).CustomFunctions);
        await CallAsync(functions, "ConfirmChangeAsync");
        Assert.Empty(Map(editor).CustomFunctions);
        await CallAsync(editor, "UndoAsync");
        Assert.Equal(before, settings["mappingJson"]);
        Assert.Equal("source evidence", Assert.Single(Map(editor).CustomFunctions).OriginalSource);
    }

    [Fact]
    public async Task HistoryIsBounded()
    {
        var settings = new Dictionary<string, string> { ["mappingJson"] = Original };
        var editor = Create(settings);
        for (var index = 0; index < 40; index++)
            await CallAsync(editor, "SetRawAsync", $"{{\"version\":1,\"targetRoot\":\"Root{index}\",\"fields\":[]}}");
        Assert.Equal(32, ((ICollection)GetField(editor, "_undo")!).Count);
    }

    [Fact]
    public async Task InvalidExpressions_AreRecoverableAcrossUndoAndOwnerChange()
    {
        var original = JsonSerializer.Serialize(new XmlMappingViewModel
        {
            Version = 2, TargetRoot = "Out",
            Fields = [new XmlFieldMappingViewModel { TargetPath = "Value", Expression = XmlFormula.Starter() }],
            RecordConditions = [new XmlRecordConditionViewModel { TargetPath = "Row", Condition = new() { Kind = "Constant", Constant = "true" } }]
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var first = new Dictionary<string, string> { ["mappingJson"] = original };
        var editor = Create(first);
        var inputs = new PendingMappingInputs();
        editor.SharedInputs = inputs;
        var field = Assert.Single(Map(editor).Fields);
        var record = Assert.Single(Map(editor).RecordConditions);
        Call(editor, "UpdateInput", field, "formula", "Formula for Value", "StringConcat(");
        Assert.Equal("StringConcat(", Assert.Single(inputs.Entries).Text);
        await CallAsync(editor, "SetFormulaAsync", field, "StringConcat(");
        await CallAsync(editor, "SetRecordConditionAsync", record, "LogicalEq(");
        Assert.Equal(original, first["mappingJson"]);
        Assert.Equal(2, inputs.Entries.Count);
        Assert.Equal("StringConcat(", Call(editor, "InputText", field, "formula", "fallback"));

        await CallAsync(editor, "AddRepeatAsync");
        await CallAsync(editor, "UndoAsync");
        Assert.Equal(original, first["mappingJson"]);
        Assert.Contains(inputs.Entries, entry => entry.Text == "StringConcat(");
        var second = new Dictionary<string, string> { ["mappingJson"] = original };
        editor.Owner = second;
        editor.Value = original;
        Call(editor, "OnParametersSet");
        var secondField = Assert.Single(Map(editor).Fields);
        Assert.NotEqual("StringConcat(", Call(editor, "InputText", secondField, "formula", "fallback"));
        Assert.Equal(2, inputs.Entries.Count);
        inputs.Clear();
        Assert.False(inputs.HasEntries);
    }

    [Fact]
    public async Task InvalidExpression_CorrectionClearsOnlyItsOwnPendingInput()
    {
        var settings = new Dictionary<string, string> { ["mappingJson"] = Original };
        var editor = Create(settings);
        var inputs = new PendingMappingInputs();
        editor.SharedInputs = inputs;
        await CallAsync(editor, "AddFieldAsync");
        var field = Assert.Single(Map(editor).Fields);
        await CallAsync(editor, "SetKindAsync", field, "Formula");
        await CallAsync(editor, "ConfirmChangeAsync");
        await CallAsync(editor, "SetFormulaAsync", field, "StringConcat(");
        await CallAsync(editor, "SetConditionAsync", field, "LogicalEq(");
        Assert.Equal(2, inputs.Entries.Count);
        await CallAsync(editor, "SetFormulaAsync", field, "StringUpperCase(/In/A)");
        Assert.Single(inputs.Entries);
        Assert.Contains("LogicalEq(", Assert.Single(inputs.Entries).Text);
        await CallAsync(editor, "SetConditionAsync", field, "LogicalEq(/In/A, 'X')");
        Assert.False(inputs.HasEntries);
        Assert.Contains("StringUpperCase", settings["mappingJson"]);
    }

    [Fact]
    public async Task RawDraft_RequiresConfirmationAndSurvivesOwnerChangeWithoutApplying()
    {
        var first = new Dictionary<string, string> { ["mappingJson"] = Original };
        var editor = Create(first);
        var inputs = new PendingMappingInputs();
        editor.SharedInputs = inputs;
        const string replacement = "{\"version\":1,\"targetRoot\":\"Other\",\"fields\":[]}";
        var rawOwner = GetField(editor, "_rawInputOwner")!;
        Call(editor, "UpdateInput", rawOwner, "json", "XML mapping definition JSON", replacement);
        Call(editor, "RequestRawChange", replacement);
        Assert.Equal(Original, first["mappingJson"]);
        Assert.Equal(replacement, Assert.Single(inputs.Entries).Text);
        inputs.Clear();
        await CallAsync(editor, "ConfirmChangeAsync");
        Assert.Equal(Original, first["mappingJson"]);
        Assert.Contains("changed since", (string)GetField(editor, "_error")!);
        Call(editor, "RequestRawChange", replacement);
        Call(editor, "CancelChange");
        Assert.Equal(replacement, Assert.Single(inputs.Entries).Text);
        Call(editor, "RequestRawChange", replacement);
        await CallAsync(editor, "ConfirmChangeAsync");
        Assert.Equal(replacement, first["mappingJson"]);
        Assert.False(inputs.HasEntries);
        await CallAsync(editor, "UndoAsync");
        Assert.Equal(Original, first["mappingJson"]);

        rawOwner = GetField(editor, "_rawInputOwner")!;
        Call(editor, "UpdateInput", rawOwner, "json", "XML mapping definition JSON", replacement);
        Call(editor, "RequestRawChange", replacement);
        var second = new Dictionary<string, string> { ["mappingJson"] = Original };
        editor.Owner = second;
        editor.Value = Original;
        Call(editor, "OnParametersSet");
        await CallAsync(editor, "ConfirmChangeAsync");
        Assert.Equal(Original, second["mappingJson"]);
        Assert.Equal(replacement, Assert.Single(inputs.Entries).Text);
        Assert.Equal(Original, Call(editor, "InputText", GetField(editor, "_rawInputOwner"), "json", Original));
    }

    [Fact]
    public async Task PendingPath_IsRecoverableAndCommitClearsOnlyItsOwnDraft()
    {
        var settings = new Dictionary<string, string> { ["mappingJson"] = Original };
        var editor = Create(settings);
        var inputs = new PendingMappingInputs();
        editor.SharedInputs = inputs;
        await CallAsync(editor, "AddFieldAsync");
        var field = Assert.Single(Map(editor).Fields);
        Call(editor, "UpdateInput", field, "source", "Source path", "/Order/Id");
        Call(editor, "UpdateInput", field, "target", "Target path", "Id");
        Assert.Equal(string.Empty, field.SourcePath);
        await CallAsync(editor, "CommitTextAsync", field, "source", "/Order/Id", (Action<string>)(text => field.SourcePath = text));
        Assert.Equal("/Order/Id", field.SourcePath);
        Assert.Equal("Id", Assert.Single(inputs.Entries).Text);
        Assert.Contains("/Order/Id", settings["mappingJson"]);
        await CallAsync(editor, "UndoAsync");
        Assert.Equal("Id", Assert.Single(inputs.Entries).Text);
    }

    [Fact]
    public async Task NamespaceDraft_IsRecoverableAndOnlyClearedWhenAdded()
    {
        var settings = new Dictionary<string, string> { ["mappingJson"] = Original };
        var editor = Create(settings);
        var inputs = new PendingMappingInputs();
        editor.SharedInputs = inputs;
        var map = Map(editor);
        Call(editor, "UpdateInput", map, "new-prefix", "New namespace prefix", "s");
        await CallAsync(editor, "AddNamespaceAsync");
        Assert.Single(inputs.Entries);
        Assert.Empty(map.Namespaces);
        Call(editor, "UpdateInput", map, "new-uri", "New namespace URI", "urn:source");
        await CallAsync(editor, "AddNamespaceAsync");
        Assert.False(inputs.HasEntries);
        Assert.Equal("urn:source", map.Namespaces["s"]);
        await CallAsync(editor, "UndoAsync");
        Assert.Equal(Original, settings["mappingJson"]);
    }

    [Fact]
    public async Task DestructiveDefaultAndLiteralChanges_RequireConfirmationAndUndo()
    {
        var json = JsonSerializer.Serialize(new XmlMappingViewModel
        {
            Version = 2, TargetRoot = "Out",
            Fields = [new() { SourcePath = "/In/A", TargetPath = "A", MissingValueBehavior = "Default", DefaultValue = "fallback", Operations = [new() { Kind = "Prefix", Argument = "prefix" }] }]
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var settings = new Dictionary<string, string> { ["mappingJson"] = json };
        var editor = Create(settings);
        var field = Assert.Single(Map(editor).Fields);
        await CallAsync(editor, "SetMissingBehaviorAsync", field, "Omit");
        Assert.Equal("fallback", field.DefaultValue);
        Call(editor, "CancelChange");
        Assert.Equal("Default", field.MissingValueBehavior);
        await CallAsync(editor, "SetMissingBehaviorAsync", field, "Omit");
        await CallAsync(editor, "ConfirmChangeAsync");
        Assert.Null(field.DefaultValue);
        var operation = Assert.Single(field.Operations);
        await CallAsync(editor, "SetOperationKindAsync", operation, "UppercaseAscii");
        Assert.Equal("prefix", operation.Argument);
        await CallAsync(editor, "ConfirmChangeAsync");
        Assert.Null(operation.Argument);
        await CallAsync(editor, "UndoAsync");
        Assert.Equal("prefix", Assert.Single(Assert.Single(Map(editor).Fields).Operations).Argument);
        await CallAsync(editor, "UndoAsync");
        Assert.Equal(json, settings["mappingJson"]);
    }

    [Fact]
    public async Task VisualOperations_MoveAndConfirmedRemoveAreUndoable()
    {
        var json = JsonSerializer.Serialize(new XmlMappingViewModel
        {
            Version = 2, TargetRoot = "Out",
            Fields = [new() { SourcePath = "/In/A", TargetPath = "Value", Operations = [new() { Kind = "Prefix", Argument = "a" }, new() { Kind = "UppercaseAscii" }] }]
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var settings = new Dictionary<string, string> { ["mappingJson"] = json };
        var editor = Create(settings);
        var field = Assert.Single(Map(editor).Fields);
        var prefix = field.Operations[0];
        await CallAsync(editor, "MoveVisualOperationAsync", (field, prefix, 1));
        Assert.Equal(new[] { "UppercaseAscii", "Prefix" }, field.Operations.Select(operation => operation.Kind));
        var reordered = settings["mappingJson"];
        Call(editor, "RequestVisualOperationRemoval", (field, prefix));
        Assert.Equal(2, field.Operations.Count);
        await CallAsync(editor, "ConfirmChangeAsync");
        Assert.Single(field.Operations);
        await CallAsync(editor, "UndoAsync");
        Assert.Equal(reordered, settings["mappingJson"]);
        await CallAsync(editor, "UndoAsync");
        Assert.Equal(json, settings["mappingJson"]);
    }

    [Fact]
    public async Task ParentCondition_RequiresReviewPreservesOutputAndCanBeUndone()
    {
        var json = JsonSerializer.Serialize(new XmlMappingViewModel
        {
            Version = 2, TargetRoot = "Out",
            Fields = [new() { SourcePath = "/In/A", TargetPath = "Row/Value" }]
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var settings = new Dictionary<string, string> { ["mappingJson"] = json };
        var editor = Create(settings);
        var field = Assert.Single(Map(editor).Fields);
        Call(editor, "RequestParentCondition", field);
        Assert.Empty(Map(editor).RecordConditions);
        Assert.Contains("initially evaluates to true", (string)GetField(editor, "_pendingDescription")!);
        await CallAsync(editor, "ConfirmChangeAsync");
        var record = Assert.Single(Map(editor).RecordConditions);
        Assert.Equal("Row", record.TargetPath);
        Assert.Equal("true", record.Condition!.Constant);
        var output = new Mulse.CompatibilityPack.XmlMappingEngine(settings["mappingJson"]).Transform("<In><A>abc</A></In>", TestContext.Current.CancellationToken);
        Assert.Equal("abc", System.Xml.Linq.XDocument.Parse(output).Root!.Element("Row")!.Element("Value")!.Value);
        Call(editor, "RequestParentCondition", field);
        Assert.Null(GetField(editor, "_pendingChange"));
        Assert.Contains("already has a condition", (string)GetField(editor, "_error")!);
        await CallAsync(editor, "UndoAsync");
        Assert.Equal(json, settings["mappingJson"]);
    }

    [Fact]
    public async Task FormulaWrapping_RequiresReviewAndPreservesConditionOperationsAndUndo()
    {
        var json = JsonSerializer.Serialize(new XmlMappingViewModel
        {
            Version = 2, TargetRoot = "Out",
            Fields = [new() { TargetPath = "Value", Expression = new() { Kind = "Source", SourcePath = "/In/A" }, Condition = new() { Kind = "Constant", Constant = "true" }, Operations = [new() { Kind = "Prefix", Argument = "!" }] }]
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var settings = new Dictionary<string, string> { ["mappingJson"] = json };
        var editor = Create(settings);
        var inputs = new PendingMappingInputs();
        editor.SharedInputs = inputs;
        var field = Assert.Single(Map(editor).Fields);
        Call(editor, "UpdateInput", field, "formula", "Formula", "unfinished(");
        Call(editor, "RequestWrapFormula", field);
        Assert.Null(GetField(editor, "_pendingChange"));
        Assert.Contains("unapplied", (string)GetField(editor, "_error")!);
        inputs.Clear();
        Call(editor, "RequestWrapFormula", field);
        Assert.Equal(json, settings["mappingJson"]);
        Assert.Contains("StringUpperCase", (string)GetField(editor, "_pendingDescription")!);
        await CallAsync(editor, "ConfirmChangeAsync");
        Assert.Equal("StringUpperCase(/In/A)", XmlFormula.Format(field.Expression!));
        Assert.NotNull(field.Condition);
        Assert.Single(field.Operations);
        var output = new Mulse.CompatibilityPack.XmlMappingEngine(settings["mappingJson"]).Transform("<In><A>abc</A></In>", TestContext.Current.CancellationToken);
        Assert.Equal("!ABC", System.Xml.Linq.XDocument.Parse(output).Root!.Element("Value")!.Value);
        await CallAsync(editor, "UndoAsync");
        Assert.Equal(json, settings["mappingJson"]);
    }

    [Fact]
    public async Task FormulaLiteralAppend_ReviewCancelConfirmAndUndoPreserveOtherSettings()
    {
        var json = JsonSerializer.Serialize(new XmlMappingViewModel
        {
            Version = 2, TargetRoot = "Out",
            Fields = [new() { TargetPath = "Value", Expression = XmlFormula.Starter(), Condition = new() { Kind = "Constant", Constant = "true" }, Operations = [new() { Kind = "UppercaseAscii" }] }]
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var settings = new Dictionary<string, string> { ["mappingJson"] = json };
        var editor = Create(settings);
        var inputs = new PendingMappingInputs();
        editor.SharedInputs = inputs;
        var field = Assert.Single(Map(editor).Fields);
        Call(editor, "UpdateInput", field, "append-literal", "Literal", "a'b");
        Call(editor, "RequestAppendLiteral", field);
        Assert.Equal(2, field.Expression!.Arguments.Count);
        Assert.Contains("a''b", (string)GetField(editor, "_pendingDescription")!);
        Call(editor, "CancelChange");
        Assert.True(inputs.HasEntries);
        Call(editor, "RequestAppendLiteral", field);
        await CallAsync(editor, "ConfirmChangeAsync");
        Assert.Equal("a'b", field.Expression!.Arguments[2].Constant);
        Assert.NotNull(field.Condition);
        Assert.Single(field.Operations);
        Assert.False(inputs.HasEntries);
        await CallAsync(editor, "UndoAsync");
        Assert.Equal(json, settings["mappingJson"]);
    }

    [Fact]
    public void Proposal_IsInvalidatedByMapChangeAndDisposalInvalidatesPendingWork()
    {
        var tools = new XmlMappingSourceTools();
        typeof(XmlMappingSourceTools).GetProperty(nameof(XmlMappingSourceTools.CurrentMapping))!.SetValue(tools, Original);
        Call(tools, "OnParametersSet");
        typeof(XmlMappingSourceTools).GetField("_proposal", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(tools, new NativeMapConversionViewModel("{}", "", []));
        typeof(XmlMappingSourceTools).GetField("_confirmProposal", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(tools, true);
        typeof(XmlMappingSourceTools).GetProperty(nameof(XmlMappingSourceTools.CurrentMapping))!.SetValue(tools, "different");
        Call(tools, "OnParametersSet");
        Assert.Null(GetField(tools, "_proposal"));
        Assert.Equal(false, GetField(tools, "_confirmProposal"));
        var revision = (int)GetField(tools, "_revision")!;
        tools.Dispose();
        Assert.Equal(revision + 1, GetField(tools, "_revision"));
    }

    private static XmlMappingEditor Create(Dictionary<string, string> settings)
    {
        var editor = new XmlMappingEditor { Owner = settings, Value = settings["mappingJson"] };
        editor.ValueChanged = EventCallback.Factory.Create<string>(new object(), value => settings["mappingJson"] = value);
        Call(editor, "OnParametersSet");
        return editor;
    }

    private static object? GetField(object instance, string name) => instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance);
    private static XmlMappingViewModel Map(XmlMappingEditor editor) => Assert.IsType<XmlMappingViewModel>(GetField(editor, "_map"));
    private static object? Call(object instance, string name, params object?[] args) => instance.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(instance, args);
    private static Task CallAsync(object instance, string name, params object?[] args) => (Task)Call(instance, name, args)!;
}
