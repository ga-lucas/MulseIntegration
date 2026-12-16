using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Mulse.Ui.Components.Shared;
using Mulse.Ui.Models;
using Mulse.Ui.Services;
using Service.Models;

namespace Service.Tests;

public sealed class XsltVisualProposalUiTests
{
    [Fact]
    public async Task Proposal_IsExplicitComparedConfirmedAndUndoRestoresOnlyXslt()
    {
        using var http = Client(new ProposalHandler());
        using var editor = Editor(http);
        var settings = Settings(editor);
        var original = JsonSerializer.Serialize(settings);
        var inputs = new PendingMappingInputs();
        editor.SharedInputs = inputs;
        var notifications = 0;
        Property(editor, "Changed").SetValue(editor, EventCallback.Factory.Create(new object(), () => notifications++));
        await Call(editor, "AnalyzeAsync");
        var field = Analysis(editor).Fields.Single(field => field.Value == "A & B");
        Invoke(editor, "Edit", field.Id, "Reviewed");
        Assert.Equal("Reviewed", Assert.Single(inputs.Entries).Text);
        await Call(editor, "BuildProposalAsync");
        Assert.Equal(original, JsonSerializer.Serialize(settings));
        Assert.Equal(0, notifications);
        Field(editor, "_approved").SetValue(editor, true);
        await Call(editor, "ApplyAsync");
        Assert.Equal(original, JsonSerializer.Serialize(settings));
        Field(editor, "_sample").SetValue(editor, "<b:Billing xmlns:b='urn:billing'/>");
        await Call(editor, "CompareAsync");
        Assert.Contains("<Note>A &amp; B</Note>", (string)Field(editor, "_before").GetValue(editor)!);
        Assert.Contains("<Note>Reviewed</Note>", (string)Field(editor, "_after").GetValue(editor)!);
        await Call(editor, "ApplyAsync");
        Assert.Equal(original, JsonSerializer.Serialize(settings));
        Field(editor, "_approved").SetValue(editor, true);
        await Call(editor, "ApplyAsync");
        Assert.Contains("Reviewed", settings["xsltText"]);
        Assert.False(inputs.HasEntries);
        Assert.Equal("{\"unused\":\"retained\"}", settings["parametersJson"]);
        Assert.Equal("keep", settings["unknown-setting"]);
        Assert.Equal(".custom", settings["outputExtension"]);
        Assert.Equal(1, notifications);
        Invoke(editor, "OnParametersSet");
        await Call(editor, "UndoAsync");
        Assert.Equal(original, JsonSerializer.Serialize(settings));
        Assert.Equal(2, notifications);
    }

    [Fact]
    public async Task ClearedConstant_CanBeReopenedSelectedAndEditedThroughTheUi()
    {
        using var http = Client(new ProposalHandler());
        using var editor = Editor(http);
        await Call(editor, "AnalyzeAsync");
        var originalField = Analysis(editor).Fields.Single(field => field.Value == "A & B");
        Invoke(editor, "Edit", originalField.Id, "");
        await Call(editor, "BuildProposalAsync");
        Field(editor, "_sample").SetValue(editor, "<b:Billing xmlns:b='urn:billing'/>");
        await Call(editor, "CompareAsync");
        Field(editor, "_approved").SetValue(editor, true);
        await Call(editor, "ApplyAsync");
        var serializedSettings = JsonSerializer.Serialize(Settings(editor));
        var reopenedSettings = JsonSerializer.Deserialize<Dictionary<string, string>>(serializedSettings)!;
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.MountAsync(reopenedSettings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            var field = Assert.Single(Analysis(renderer.Editor).Fields, item => item.Label == "Text in Note" && item.Value == "");
            var connection = $"Select XSLT connection {field.Id}: {field.Label}";
            await renderer.EventAsync(root, "aria-label", connection, "onclick", new MouseEventArgs());
            var input = $"Canvas XSLT field {field.Id}: {field.Label}";
            Assert.Equal("", renderer.Value(root, input));
            await renderer.EventAsync(root, "aria-label", input, "oninput", new ChangeEventArgs { Value = "Restored" });
            await renderer.ButtonAsync(root, "Build proposed XSLT");
            await renderer.EventAsync(root, "aria-label", "XSLT proposal comparison input", "oninput", new ChangeEventArgs { Value = "<b:Billing xmlns:b='urn:billing'/>" });
            await renderer.ButtonAsync(root, "Compare original and proposed output");
            Assert.Contains("<Note>Restored</Note>", (string)Field(renderer.Editor, "_after").GetValue(renderer.Editor)!);
            await renderer.EventAsync(root, "type", "checkbox", "onchange", new ChangeEventArgs { Value = true });
            await renderer.ButtonAsync(root, "Apply proposed XSLT to this map");
            Assert.Contains("Restored", reopenedSettings["xsltText"]);
            Assert.Equal("keep", reopenedSettings["unknown-setting"]);
        });
    }

    [Fact]
    public async Task SchemaHints_FollowTheRenderedEditorOwner()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var first = new Dictionary<string, string> { ["xsltText"] = XsltVisualProposalTests.Billing };
            var second = new Dictionary<string, string>(first);
            var root = await renderer.MountAsync(first);
            await renderer.EventAsync(root, "aria-label", "XSLT source XSD", "oninput", new ChangeEventArgs { Value = "source hint" });
            await renderer.EventAsync(root, "aria-label", "XSLT target XSD", "oninput", new ChangeEventArgs { Value = "target hint" });
            await renderer.ReplaceAsync(root, first);
            Assert.Equal("source hint", renderer.Value(root, "XSLT source XSD"));
            Assert.Equal("target hint", renderer.Value(root, "XSLT target XSD"));
            await renderer.ReplaceAsync(root, second);
            Assert.Equal("", renderer.Value(root, "XSLT source XSD"));
            Assert.Equal("", renderer.Value(root, "XSLT target XSD"));
            Assert.Equal(first, second);
        });
    }

    [Fact]
    public async Task NoOpProposal_ExplainsDisabledApplyAndDoesNotMutateSettings()
    {
        using var http = Client(new ProposalHandler());
        var activator = new ProposalActivator();
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IComponentActivator>(activator)
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = XsltVisualProposalTests.Billing };
            var rendered = await renderer.RenderComponentAsync<XsltVisualProposalEditor>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Settings"] = settings }));
            var editor = activator.Editor!;
            await Call(editor, "AnalyzeAsync");
            await Call(editor, "BuildProposalAsync");
            Field(editor, "_sample").SetValue(editor, "<b:Billing xmlns:b='urn:billing'/>");
            await Call(editor, "CompareAsync");
            Field(editor, "_approved").SetValue(editor, true);
            await editor.SetParametersAsync(ParameterView.Empty);
            var html = rendered.ToHtmlString();
            Assert.Contains("Outputs match exactly for this sample", html);
            Assert.Contains("Apply is disabled because the proposed XSLT is identical", html);
            Assert.Matches("<button[^>]*disabled[^>]*>Apply proposed XSLT to this map</button>", html);
            await Call(editor, "ApplyAsync");
            Assert.Equal(XsltVisualProposalTests.Billing, settings["xsltText"]);
            Assert.Null(Field(editor, "_undo").GetValue(editor));
            Assert.Contains("identical to the original", (string)Field(editor, "_error").GetValue(editor)!);
        });
    }

    [Fact]
    public async Task ChangedProposal_WithMatchingSampleOutputCanBeAppliedAndUndone()
    {
        using var http = Client(new ProposalHandler());
        var activator = new ProposalActivator();
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IComponentActivator>(activator)
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = XsltVisualProposalTests.Billing };
            var rendered = await renderer.RenderComponentAsync<XsltVisualProposalEditor>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Settings"] = settings }));
            var editor = activator.Editor!;
            await Call(editor, "AnalyzeAsync");
            var field = Analysis(editor).Fields.Single(item => item.Value == "b:Details/b:CaseId");
            Invoke(editor, "Edit", field.Id, "b:Details/b:Other");
            await Call(editor, "BuildProposalAsync");
            Field(editor, "_sample").SetValue(editor, "<b:Billing xmlns:b='urn:billing'/>");
            await Call(editor, "CompareAsync");
            Assert.Equal(Field(editor, "_before").GetValue(editor), Field(editor, "_after").GetValue(editor));
            Field(editor, "_approved").SetValue(editor, true);
            await editor.SetParametersAsync(ParameterView.Empty);
            var html = rendered.ToHtmlString();
            Assert.Contains("Matching outputs do not prevent applying a changed stylesheet", html);
            Assert.Matches("<button(?![^>]*disabled)[^>]*>Apply proposed XSLT to this map</button>", html);
            await Call(editor, "ApplyAsync");
            Assert.Contains("b:Details/b:Other", settings["xsltText"]);
            await Call(editor, "UndoAsync");
            Assert.Equal(XsltVisualProposalTests.Billing, settings["xsltText"]);
        });
    }

    [Theory]
    [InlineData("xsltPath", @"C:\maps\original.xslt")]
    [InlineData("xsltText", "{{secret:map}}")]
    [InlineData("xsltText", "<broken>")]
    public async Task FailedAnalysis_PreservesAllSettingsAndReportsWhy(string key, string value)
    {
        using var http = Client(new ProposalHandler());
        using var editor = Editor(http);
        Settings(editor)[key] = value;
        Invoke(editor, "OnParametersSet");
        var original = JsonSerializer.Serialize(Settings(editor));
        await Call(editor, "AnalyzeAsync");
        Assert.NotEmpty((string)Field(editor, "_error").GetValue(editor)!);
        Assert.Null(Field(editor, "_analysis").GetValue(editor));
        Assert.Equal(original, JsonSerializer.Serialize(Settings(editor)));
    }

    [Theory]
    [InlineData("analyze")]
    [InlineData("proposal")]
    [InlineData("comparison")]
    public async Task StaleResponse_CannotRestoreReviewAfterSettingsChange(string operation)
    {
        var handler = new ProposalHandler();
        using var http = Client(handler);
        using var editor = Editor(http);
        if (operation != "analyze") await Prepare(editor);
        handler.Pause = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = Call(editor, operation == "analyze" ? "AnalyzeAsync" : operation == "proposal" ? "BuildProposalAsync" : "CompareAsync");
        await handler.Entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        Settings(editor)["parametersJson"] = "{\"newer\":\"value\"}";
        Invoke(editor, "OnParametersSet");
        handler.Pause.SetResult(true);
        await pending.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Null(Field(editor, "_analysis").GetValue(editor));
        Assert.Null(Field(editor, "_proposed").GetValue(editor));
        Assert.Null(Field(editor, "_before").GetValue(editor));
        Assert.Null(Field(editor, "_after").GetValue(editor));
        Assert.Null(Field(editor, "_error").GetValue(editor));
        Assert.Equal(XsltVisualProposalTests.Billing, Settings(editor)["xsltText"]);
    }

    [Theory]
    [InlineData("analyze")]
    [InlineData("proposal")]
    [InlineData("comparison")]
    public async Task StaleOperation_CannotUnlockNewOwnerAnalysis(string operation)
    {
        var handler = new ProposalHandler();
        using var http = Client(handler);
        using var editor = Editor(http);
        if (operation != "analyze") await Prepare(editor);
        var oldPause = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.Pause = oldPause;
        var oldOperation = Call(editor, operation == "analyze" ? "AnalyzeAsync" : operation == "proposal" ? "BuildProposalAsync" : "CompareAsync");
        await handler.Entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        var second = new Dictionary<string, string>(Settings(editor));
        Property(editor, "Settings").SetValue(editor, second);
        Invoke(editor, "OnParametersSet");
        Assert.False((bool)Field(editor, "_busy").GetValue(editor)!);
        handler.Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var newPause = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.Pause = newPause;
        var newOperation = Call(editor, "AnalyzeAsync");
        await handler.Entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        oldPause.SetResult(true);
        await oldOperation.WaitAsync(TestContext.Current.CancellationToken);
        Assert.True((bool)Field(editor, "_busy").GetValue(editor)!);
        Assert.Null(Field(editor, "_analysis").GetValue(editor));
        newPause.SetResult(true);
        await newOperation.WaitAsync(TestContext.Current.CancellationToken);
        Assert.False((bool)Field(editor, "_busy").GetValue(editor)!);
        Assert.NotNull(Field(editor, "_analysis").GetValue(editor));
        Assert.Null(Field(editor, "_error").GetValue(editor));
        Assert.Equal(XsltVisualProposalTests.Billing, second["xsltText"]);
    }

    [Fact]
    public async Task VisualAndSampleChanges_InvalidateComparisonAndFailedPreviewCannotApply()
    {
        using var http = Client(new ProposalHandler());
        using var editor = Editor(http);
        await Prepare(editor);
        await Call(editor, "CompareAsync");
        Field(editor, "_approved").SetValue(editor, true);
        Invoke(editor, "ClearComparison");
        await Call(editor, "ApplyAsync");
        Assert.Equal(XsltVisualProposalTests.Billing, Settings(editor)["xsltText"]);
        var field = Analysis(editor).Fields.Single(field => field.Value == "A & B");
        Invoke(editor, "Edit", field.Id, "Later");
        Assert.Null(Field(editor, "_proposed").GetValue(editor));
        await Call(editor, "BuildProposalAsync");
        Field(editor, "_sample").SetValue(editor, "not XML");
        await Call(editor, "CompareAsync");
        Assert.Contains("cannot be applied", (string)Field(editor, "_error").GetValue(editor)!);
        Assert.Null(Field(editor, "_before").GetValue(editor));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MidComparisonEdits_StopSecondPreviewAndInvalidateApproval(bool editField)
    {
        var handler = new ProposalHandler();
        using var http = Client(handler);
        using var editor = Editor(http);
        await Prepare(editor);
        handler.Pause = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = Call(editor, "CompareAsync");
        await handler.Entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        if (editField)
        {
            var field = Analysis(editor).Fields.Single(field => field.Value == "A & B");
            Invoke(editor, "Edit", field.Id, "Newer edit");
        }
        else
        {
            Field(editor, "_sample").SetValue(editor, "<Different/>");
            Invoke(editor, "ClearComparison");
        }
        Assert.False((bool)Field(editor, "_busy").GetValue(editor)!);
        handler.Pause.SetResult(true);
        await pending.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, handler.PreviewRequests);
        Assert.Null(Field(editor, "_before").GetValue(editor));
        Assert.Null(Field(editor, "_after").GetValue(editor));
        Assert.False((bool)Field(editor, "_approved").GetValue(editor)!);
        Assert.Equal(XsltVisualProposalTests.Billing, Settings(editor)["xsltText"]);
    }

    [Fact]
    public async Task NavigationDisposal_CancelsPendingAnalysisWithoutPublishingAnError()
    {
        var handler = new ProposalHandler { Pause = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var http = Client(handler);
        var editor = Editor(http);
        var pending = Call(editor, "AnalyzeAsync");
        await handler.Entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        editor.Dispose();
        await pending.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Null(Field(editor, "_analysis").GetValue(editor));
        Assert.Null(Field(editor, "_error").GetValue(editor));
        Assert.False((bool)Field(editor, "_busy").GetValue(editor)!);
    }

    [Fact]
    public async Task Undo_DoesNotOverwriteInterveningSourceEdit()
    {
        using var http = Client(new ProposalHandler());
        using var editor = Editor(http);
        await Prepare(editor);
        await Call(editor, "CompareAsync");
        Field(editor, "_approved").SetValue(editor, true);
        await Call(editor, "ApplyAsync");
        Settings(editor)["xsltText"] = "manual later edit";
        await Call(editor, "UndoAsync");
        Assert.Equal("manual later edit", Settings(editor)["xsltText"]);
        Assert.Contains("protect newer edits", (string)Field(editor, "_error").GetValue(editor)!);
    }

    [Fact]
    public async Task RenderedEditor_LabelsFieldsAndKeepsUnsupportedOutlineReadOnly()
    {
        using var http = Client(new ProposalHandler());
        var activator = new ProposalActivator();
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IComponentActivator>(activator)
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = XsltVisualProposalTests.Billing };
            var rendered = await renderer.RenderComponentAsync<XsltVisualProposalEditor>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Settings"] = settings }));
            var editor = activator.Editor!;
            await Call(editor, "AnalyzeAsync");
            await editor.SetParametersAsync(ParameterView.Empty);
            var html = rendered.ToHtmlString();
            Assert.Contains("aria-label=\"XSLT visual outline\"", html);
            Assert.Contains("aria-label=\"XSLT visual field", html);
            Assert.Contains("FullySupported", html);
            Assert.Contains("aria-label=\"Graphical XSLT mapping designer\"", html);
            Assert.Contains("class=\"value-link", html);
            Assert.Contains("class=\"structure-link", html);
            Assert.Contains("rows=\"2\"", html);
            var category = Analysis(editor).Fields.Single(field => field.Value == "demo");
            var value = Analysis(editor).Fields.Single(field => field.Value == "b:Details/b:CaseId");
            var outline = html[html.IndexOf("<ul class=\"xslt-outline\"", StringComparison.Ordinal)..];
            var summary = outline.IndexOf("Output Summary", StringComparison.Ordinal);
            var categoryInput = outline.IndexOf($"XSLT visual field {category.Id}:", StringComparison.Ordinal);
            var caseNode = outline.IndexOf("Output Case", StringComparison.Ordinal);
            var valueInput = outline.IndexOf($"XSLT visual field {value.Id}:", StringComparison.Ordinal);
            var noteNode = outline.IndexOf("Output Note", StringComparison.Ordinal);
            Assert.True(summary < categoryInput && categoryInput < caseNode && caseNode < valueInput && valueInput < noteNode);
            Assert.DoesNotContain("Apply proposed XSLT to this map", html);
            await Prepare(editor);
            await Call(editor, "CompareAsync");
            await editor.SetParametersAsync(ParameterView.Empty);
            html = rendered.ToHtmlString();
            Assert.Contains("aria-label=\"Changed XSLT fields\"", html);
            Assert.Contains("Before:", html);
            Assert.Contains("After:", html);
            Assert.Contains("aria-label=\"Original XSLT source\"", html);
            Assert.Contains("aria-label=\"Proposed XSLT source\"", html);
            Assert.Contains("tabindex=\"0\" role=\"region\"", html);
            Assert.Contains("Outputs differ for this sample", html);
            Assert.Contains("including any behavior differences", html);
            Assert.Equal(XsltVisualProposalTests.Billing, settings["xsltText"]);
            settings["xsltText"] = XsltVisualProposalTests.Billing.Replace("\n", "\r\n", StringComparison.Ordinal)
                .Replace("<xsl:output", "<xsl:param name='p'/><xsl:output", StringComparison.Ordinal);
            var unsupportedSource = settings["xsltText"];
            var unsupportedSettings = JsonSerializer.Serialize(settings);
            await editor.SetParametersAsync(ParameterView.Empty);
            await Call(editor, "AnalyzeAsync");
            await editor.SetParametersAsync(ParameterView.Empty);
            html = rendered.ToHtmlString();
            Assert.Contains("PartiallySupported", html);
            Assert.Contains("xsl:param", html);
            Assert.DoesNotContain("Build proposed XSLT", html);
            Assert.DoesNotContain("aria-label=\"XSLT visual field", html);
            Assert.Contains("Read-only canvas", html);
            Assert.DoesNotContain("aria-label=\"Canvas XSLT field", html);
            await Call(editor, "BuildProposalAsync");
            Assert.Equal(unsupportedSource, settings["xsltText"]);
            Assert.Equal(unsupportedSettings, JsonSerializer.Serialize(settings));
            Assert.Null(Field(editor, "_proposed").GetValue(editor));
        });
    }

    [Fact]
    public async Task UnifiedMap_RefreshesSourceFieldAfterVisualApplyAndUndoWithoutParentCallback()
    {
        using var http = Client(new ProposalHandler());
        var activator = new ProposalActivator();
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IComponentActivator>(activator)
            .AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = XsltVisualProposalTests.Billing };
            var rendered = await renderer.RenderComponentAsync<XmlMapEditor>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Module"] = "xslt-render", ["Settings"] = settings }));
            var editor = activator.Editor!;
            await Prepare(editor);
            await Call(editor, "CompareAsync");
            Field(editor, "_approved").SetValue(editor, true);
            await Call(editor, "ApplyAsync");
            Assert.Contains("<Note>Reviewed</Note>", WebUtility.HtmlDecode(rendered.ToHtmlString()));
            await Call(editor, "UndoAsync");
            Assert.Contains("<Note>A &amp; B</Note>", WebUtility.HtmlDecode(rendered.ToHtmlString()));
            Assert.Equal(XsltVisualProposalTests.Billing, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task UnappliedVisualText_SurvivesOwnerSwitchWithoutChangingEitherStylesheet()
    {
        using var http = Client(new ProposalHandler());
        using var editor = Editor(http);
        var inputs = new PendingMappingInputs();
        editor.SharedInputs = inputs;
        await Prepare(editor);
        var first = Settings(editor);
        var other = new Dictionary<string, string>(first);
        Property(editor, "Settings").SetValue(editor, other);
        Invoke(editor, "OnParametersSet");
        Assert.Equal("Reviewed", Assert.Single(inputs.Entries).Text);
        Assert.Equal(XsltVisualProposalTests.Billing, first["xsltText"]);
        Assert.Equal(first["xsltText"], other["xsltText"]);
        Assert.Null(Field(editor, "_analysis").GetValue(editor));
        inputs.Clear();
        Assert.False(inputs.HasEntries);
    }

    [Fact]
    public async Task DiscardingVisualText_InvalidatesReviewAndRestoresField()
    {
        using var http = Client(new ProposalHandler());
        var activator = new ProposalActivator();
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IComponentActivator>(activator)
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = XsltVisualProposalTests.Billing };
            await renderer.RenderComponentAsync<XsltVisualProposalEditor>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Settings"] = settings }));
            var editor = activator.Editor!;
            await Prepare(editor);
            var inputs = (PendingMappingInputs)Field(editor, "_localInputs").GetValue(editor)!;
            inputs.Remove(Assert.Single(inputs.Entries).Key);
            Assert.Null(Field(editor, "_proposed").GetValue(editor));
            var field = Analysis(editor).Fields.Single(field => field.Value == "A & B");
            Assert.Equal(field.Value, ((Dictionary<string, string>)Field(editor, "_values").GetValue(editor)!)[field.Id]);
            Assert.Equal(XsltVisualProposalTests.Billing, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task SwitchingToIdenticalMap_ClearsReviewAndCannotUndoAnotherMap()
    {
        using var http = Client(new ProposalHandler());
        using var editor = Editor(http);
        await Prepare(editor);
        await Call(editor, "CompareAsync");
        Field(editor, "_approved").SetValue(editor, true);
        await Call(editor, "ApplyAsync");
        var otherMap = new Dictionary<string, string>(Settings(editor));
        Property(editor, "Settings").SetValue(editor, otherMap);
        await Call(editor, "UndoAsync");
        Assert.Contains("Reviewed", otherMap["xsltText"]);
        Invoke(editor, "OnParametersSet");
        Assert.Null(Field(editor, "_undo").GetValue(editor));
        Assert.Null(Field(editor, "_analysis").GetValue(editor));
        Assert.Null(Field(editor, "_proposed").GetValue(editor));
    }

    [Fact]
    public async Task ComparisonFixtures_AreScopedToOwnerAndRestoredOnReturn()
    {
        using var http = Client(new ProposalHandler());
        using var editor = Editor(http);
        var first = Settings(editor);
        var second = new Dictionary<string, string>(first);
        Field(editor, "_sample").SetValue(editor, "<First />");
        Invoke(editor, "OnParametersSet");
        Assert.Equal("<First />", Field(editor, "_sample").GetValue(editor));
        Property(editor, "Settings").SetValue(editor, second);
        Invoke(editor, "OnParametersSet");
        Assert.Equal("", Field(editor, "_sample").GetValue(editor));
        await Prepare(editor);
        Assert.Null(Field(editor, "_before").GetValue(editor));
        Field(editor, "_sample").SetValue(editor, "<Second />");
        Property(editor, "Settings").SetValue(editor, first);
        Invoke(editor, "OnParametersSet");
        Assert.Equal("<First />", Field(editor, "_sample").GetValue(editor));
        Property(editor, "Settings").SetValue(editor, second);
        Invoke(editor, "OnParametersSet");
        Assert.Equal("<Second />", Field(editor, "_sample").GetValue(editor));
        Assert.Equal(first, second);
    }

    [Theory]
    [InlineData("render-dispatch", false)]
    [InlineData("render-dispatch", true)]
    [InlineData("map-dispatch-augment", true)]
    [InlineData("native", true)]
    [InlineData("odx", true)]
    public async Task NestedProposal_PropagatesThroughChoicesAndStagesAndReopensWithoutIdentityLoss(string owner, bool pipeline)
    {
        using var http = Client(new ProposalHandler());
        var activator = new ProposalActivator();
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IComponentActivator>(activator)
            .AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var map = new Dictionary<string, string> { ["xsltText"] = XsltVisualProposalTests.Billing, ["parametersJson"] = "{\"unused\":\"retained\"}", ["outputExtension"] = ".custom", ["unknown-setting"] = "keep" };
            var stages = JsonSerializer.Serialize(new[] { new { module = "xslt-render", settings = map }, new { module = "xslt-render", settings = map } });
            var top = new Dictionary<string, string> { ["metadataKey"] = "Map", ["batchMode"] = "PerSelection", ["casesJson"] = JsonSerializer.Serialize(new[]
            {
                new { value = "North", module = pipeline ? "render-pipeline" : "xslt-render", settings = pipeline ? new Dictionary<string, string> { ["stagesJson"] = stages } : map },
                new { value = "South", module = "xslt-render", settings = map }
            }) };
            ModuleViewModel[] modules = [new("xslt-render", "XSLT", "Render", "Custom stylesheet", [], [], [], []), new("render-pipeline", "Pipeline", "Render", "Ordered maps", [], [], [], [])];
            var notifications = 0;
            var parameters = new Dictionary<string, object?> { ["Settings"] = top, ["Modules"] = modules, ["NativeSelectionMode"] = owner == "native", ["OdxMode"] = owner == "odx", ["SettingsModule"] = owner,
                ["Changed"] = EventCallback.Factory.Create(new object(), () => notifications++) };
            await renderer.RenderComponentAsync<RenderDispatchEditor>(ParameterView.FromDictionary(parameters));
            Assert.All(activator.Editors, item => Assert.False(item.Active));
            Assert.True(activator.Dispatch.TryOpenChoice("North"));
            var editor = activator.Target(pipeline);
            Assert.True(editor.Active);
            Assert.False(activator.TargetChoice("South").Active);
            var original = top["casesJson"];
            await Prepare(editor);
            await Call(editor, "CompareAsync");
            Assert.Equal(original, top["casesJson"]);
            Field(editor, "_approved").SetValue(editor, true);
            await Call(editor, "ApplyAsync");
            Assert.Equal(1, notifications);
            var choices = Mulse.Modules.Mapping.RenderDispatchDefinition.Read(top["casesJson"]);
            Assert.Equal(new[] { "North", "South" }, choices.Select(choice => choice.Value));
            Assert.Equal(pipeline ? "render-pipeline" : "xslt-render", choices[0].Module);
            Assert.Equal(JsonSerializer.Serialize(map), JsonSerializer.Serialize(choices[1].Settings));
            IReadOnlyDictionary<string, string> changed = choices[0].Settings;
            if (pipeline)
            {
                var parsed = Mulse.Modules.Mapping.RenderPipelineDefinition.Read(changed["stagesJson"]);
                Assert.Equal(new[] { "xslt-render", "xslt-render" }, parsed.Select(stage => stage.Module));
                Assert.Equal(JsonSerializer.Serialize(map), JsonSerializer.Serialize(parsed[1].Settings));
                changed = parsed[0].Settings;
            }
            Assert.Contains("Reviewed", changed["xsltText"]);
            Assert.Equal(map["parametersJson"], changed["parametersJson"]);
            Assert.Equal(map["outputExtension"], changed["outputExtension"]);
            Assert.Equal("keep", changed["unknown-setting"]);
            Assert.Equal("Map", top["metadataKey"]);
            Assert.Equal("PerSelection", top["batchMode"]);
            parameters["Settings"] = JsonSerializer.Deserialize<Dictionary<string, string>>(JsonSerializer.Serialize(top))!;
            await renderer.RenderComponentAsync<RenderDispatchEditor>(ParameterView.FromDictionary(parameters));
            var reopened = activator.Target(pipeline);
            Assert.Equal(changed["xsltText"], Settings(reopened)["xsltText"]);
            Assert.Null(Field(reopened, "_undo").GetValue(reopened));
        });
    }

    [Fact]
    public async Task CanvasEvents_EditCompareInvalidateApplyAndUndoWithoutChangingOtherSettings()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = XsltVisualProposalTests.Billing, ["outputExtension"] = ".custom", ["unknown-setting"] = "keep", ["parametersJson"] = "{\"unused\":\"retained\"}" };
            var original = JsonSerializer.Serialize(settings);
            var root = await renderer.MountAsync(settings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            var field = Analysis(renderer.Editor).Fields.Single(field => field.Value == "A & B");
            Assert.Contains("Tree navigation", renderer.AriaLabels(root));
            await renderer.EventAsync(root, "aria-label", "Find target paths", "oninput", new ChangeEventArgs { Value = "no-match" });
            Assert.Equal(original, JsonSerializer.Serialize(settings));
            await renderer.EventAsync(root, "aria-label", $"Select XSLT connection {field.Id}: {field.Label}", "onclick", new MouseEventArgs());
            Assert.Equal("", renderer.Value(root, "Find target paths") ?? "");
            var input = $"Canvas XSLT field {field.Id}: {field.Label}";
            await renderer.EventAsync(root, "aria-label", input, "oninput", new ChangeEventArgs { Value = "Graphical review" });
            Assert.Equal("Graphical review", renderer.Value(root, input));
            Assert.Equal(original, JsonSerializer.Serialize(settings));
            var pending = (PendingMappingInputs)Field(renderer.Editor, "_localInputs").GetValue(renderer.Editor)!;
            Assert.Equal("Graphical review", Assert.Single(pending.Entries).Text);
            await renderer.ButtonAsync(root, "Build proposed XSLT");
            await renderer.EventAsync(root, "aria-label", "XSLT proposal comparison input", "oninput", new ChangeEventArgs { Value = "<b:Billing xmlns:b='urn:billing'/>" });
            await renderer.ButtonAsync(root, "Compare original and proposed output");
            await renderer.EventAsync(root, "type", "checkbox", "onchange", new ChangeEventArgs { Value = true });
            Assert.True((bool)Field(renderer.Editor, "_approved").GetValue(renderer.Editor)!);
            await renderer.EventAsync(root, "aria-label", input, "oninput", new ChangeEventArgs { Value = "New graphical review" });
            Assert.Null(Field(renderer.Editor, "_proposed").GetValue(renderer.Editor));
            Assert.Null(Field(renderer.Editor, "_after").GetValue(renderer.Editor));
            Assert.False((bool)Field(renderer.Editor, "_approved").GetValue(renderer.Editor)!);
            await renderer.ButtonAsync(root, "Build proposed XSLT");
            await renderer.ButtonAsync(root, "Compare original and proposed output");
            Assert.Contains("<Note>New graphical review</Note>", (string)Field(renderer.Editor, "_after").GetValue(renderer.Editor)!);
            await renderer.EventAsync(root, "type", "checkbox", "onchange", new ChangeEventArgs { Value = true });
            await renderer.ButtonAsync(root, "Apply proposed XSLT to this map");
            Assert.Contains("New graphical review", settings["xsltText"]);
            Assert.False(pending.HasEntries);
            Assert.Equal(".custom", settings["outputExtension"]);
            Assert.Equal("keep", settings["unknown-setting"]);
            Assert.Equal("{\"unused\":\"retained\"}", settings["parametersJson"]);
            await renderer.ButtonAsync(root, "Undo last visual XSLT apply");
            Assert.Equal(original, JsonSerializer.Serialize(settings));
        });
    }

    [Fact]
    public async Task SharedTree_DuplicateOutputsEditExactFieldAndRepeatDraftUpdatesSourcePaths()
    {
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform' xmlns:s='urn:source'><xsl:template match='/s:In'><Out><xsl:for-each select='s:Item'><xsl:choose><xsl:when test='s:Enabled'><Value><xsl:value-of select='s:A'/></Value></xsl:when><xsl:otherwise><Value><xsl:value-of select='s:B'/></Value></xsl:otherwise></xsl:choose></xsl:for-each></Out></xsl:template></xsl:stylesheet>";
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = source };
            var root = await renderer.MountAsync(settings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            var analysis = Analysis(renderer.Editor);
            var first = analysis.Fields.Single(item => item.Value == "s:A");
            var second = analysis.Fields.Single(item => item.Value == "s:B");
            var repeat = analysis.Fields.Single(item => item.Label == "Repeat source path");
            string Connection(XsltVisualFieldViewModel item) => $"Select XSLT connection {item.Id}: {item.Label}";
            string Input(XsltVisualFieldViewModel item) => $"Canvas XSLT field {item.Id}: {item.Label}";
            await renderer.EventAsync(root, "aria-label", Connection(second), "onclick", new MouseEventArgs());
            Assert.Equal("s:B", renderer.Value(root, Input(second)));
            Assert.DoesNotContain(Input(first), renderer.AriaLabels(root));
            await renderer.EventAsync(root, "aria-label", Input(second), "oninput", new ChangeEventArgs { Value = "s:Other" });
            Assert.Contains("Select source /{urn:source}In/{urn:source}Item/{urn:source}Other", renderer.AriaLabels(root));
            await renderer.EventAsync(root, "aria-label", Connection(first), "onclick", new MouseEventArgs());
            Assert.Equal("s:A", renderer.Value(root, Input(first)));
            await renderer.EventAsync(root, "aria-label", Connection(repeat), "onclick", new MouseEventArgs());
            await renderer.EventAsync(root, "aria-label", Input(repeat), "oninput", new ChangeEventArgs { Value = "s:Replacement" });
            Assert.Contains("Select source /{urn:source}In/{urn:source}Replacement/{urn:source}A", renderer.AriaLabels(root));
            Assert.DoesNotContain("Select source /{urn:source}In/{urn:source}Item/{urn:source}A", renderer.AriaLabels(root));
            await renderer.ButtonAsync(root, "Undo field edit");
            Assert.Contains("Select source /{urn:source}In/{urn:source}Item/{urn:source}A", renderer.AriaLabels(root));
            await renderer.ButtonAsync(root, "Build proposed XSLT");
            var proposed = (string)Field(renderer.Editor, "_proposed").GetValue(renderer.Editor)!;
            Assert.Contains("select=\"s:A\"", proposed);
            Assert.Contains("select=\"s:Other\"", proposed);
            Assert.Equal(source, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task SharedTree_LargeXsltOutputSearchOpensExactSourceBackedField()
    {
        var outputs = string.Concat(Enumerable.Range(0, 1100).Select(index => $"<F{index:D4}/>"));
        var source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'><Out>"
            + outputs + "<ZValue><xsl:value-of select='/In/Id'/></ZValue></Out></xsl:template></xsl:stylesheet>";
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = source };
            var root = await renderer.MountAsync(settings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            var field = Analysis(renderer.Editor).Fields.Single(item => item.Value == "/In/Id");
            Assert.DoesNotContain("Select target /Out/ZValue", renderer.AriaLabels(root));
            await renderer.EventAsync(root, "aria-label", "Find target paths", "oninput", new ChangeEventArgs { Value = "ZValue" });
            Assert.Contains("Select target /Out/ZValue", renderer.AriaLabels(root));
            await renderer.EventAsync(root, "aria-label", $"Select XSLT connection {field.Id}: {field.Label}", "onclick", new MouseEventArgs());
            Assert.Contains("Select target /Out/ZValue", renderer.AriaLabels(root));
            await renderer.EventAsync(root, "aria-label", $"Canvas XSLT field {field.Id}: {field.Label}", "oninput", new ChangeEventArgs { Value = "/In/Other" });
            Assert.Equal(source, settings["xsltText"]);
            await renderer.ButtonAsync(root, "Build proposed XSLT");
            Assert.Contains("select=\"/In/Other\"", (string)Field(renderer.Editor, "_proposed").GetValue(renderer.Editor)!);
            Assert.Equal(source, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task CanvasSelection_RevertZoomAndOwnerSwitchPreserveDraftIsolation()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = XsltVisualProposalTests.Billing };
            var root = await renderer.MountAsync(settings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            var field = Analysis(renderer.Editor).Fields.Single(field => field.Value == "A & B");
            await renderer.EventAsync(root, "aria-label", "Find XSLT canvas node", "onchange", new ChangeEventArgs { Value = field.NodeIndex.ToString() });
            var input = $"Canvas XSLT field {field.Id}: {field.Label}";
            Assert.Equal("A & B", renderer.Value(root, input));
            await renderer.EventAsync(root, "aria-label", "Zoom out XSLT canvas", "onclick", new MouseEventArgs());
            await renderer.ButtonAsync(root, "Reset canvas zoom");
            await renderer.EventAsync(root, "aria-label", input, "oninput", new ChangeEventArgs { Value = "Draft" });
            await renderer.EventAsync(root, "aria-label", $"Revert XSLT canvas field {field.Id}", "onclick", new MouseEventArgs());
            Assert.Equal("A & B", renderer.Value(root, input));
            var pending = (PendingMappingInputs)Field(renderer.Editor, "_localInputs").GetValue(renderer.Editor)!;
            Assert.False(pending.HasEntries);
            await renderer.EventAsync(root, "aria-label", input, "oninput", new ChangeEventArgs { Value = "Recover this canvas draft" });
            var other = new Dictionary<string, string>(settings);
            await renderer.ReplaceAsync(root, other);
            Assert.Equal("Recover this canvas draft", Assert.Single(pending.Entries).Text);
            Assert.Null(Field(renderer.Editor, "_analysis").GetValue(renderer.Editor));
            Assert.Equal(XsltVisualProposalTests.Billing, settings["xsltText"]);
            Assert.Equal(settings["xsltText"], other["xsltText"]);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            await renderer.EventAsync(root, "aria-label", "Find XSLT canvas node", "onchange", new ChangeEventArgs { Value = field.NodeIndex.ToString() });
            Assert.Equal("A & B", renderer.Value(root, input));
        });
    }

    [Fact]
    public async Task CanvasNestedControlProperties_ValidatePathsAndCompareChangedConditionalBehavior()
    {
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform' xmlns:s='urn:source' exclude-result-prefixes='s'><xsl:output omit-xml-declaration='yes'/><xsl:template match='/s:In'><Out><xsl:for-each select='s:Item'><xsl:choose><xsl:when test=\"s:Flag = 'yes'\"><Row><xsl:value-of select='s:Value'/></Row></xsl:when><xsl:otherwise><Skipped/></xsl:otherwise></xsl:choose></xsl:for-each></Out></xsl:template></xsl:stylesheet>";
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = source };
            var root = await renderer.MountAsync(settings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            var field = Analysis(renderer.Editor).Fields.Single(field => field.Value == "s:Value");
            await renderer.EventAsync(root, "aria-label", $"Select XSLT value {field.Id}: {field.Label}", "onclick", new MouseEventArgs());
            await renderer.ButtonAsync(root, "Select enclosing node");
            await renderer.ButtonAsync(root, "Select enclosing node");
            var condition = Analysis(renderer.Editor).Fields.Single(field => field.Label == "Condition XPath");
            var input = $"Canvas XSLT field {condition.Id}: {condition.Label}";
            Assert.Equal("s:Flag = 'yes'", renderer.Value(root, input));
            await renderer.EventAsync(root, "aria-label", input, "oninput", new ChangeEventArgs { Value = "//s:Flag" });
            await renderer.ButtonAsync(root, "Build proposed XSLT");
            Assert.Null(Field(renderer.Editor, "_proposed").GetValue(renderer.Editor));
            Assert.Contains("Unable to build proposal", (string)Field(renderer.Editor, "_error").GetValue(renderer.Editor)!);
            Assert.Equal(source, settings["xsltText"]);
            await renderer.EventAsync(root, "aria-label", input, "oninput", new ChangeEventArgs { Value = "s:Flag = 'no'" });
            await renderer.ButtonAsync(root, "Build proposed XSLT");
            await renderer.EventAsync(root, "aria-label", "XSLT proposal comparison input", "oninput", new ChangeEventArgs { Value = "<In xmlns='urn:source'><Item><Flag>yes</Flag><Value>First</Value></Item><Item><Flag>no</Flag><Value>Second</Value></Item></In>" });
            await renderer.ButtonAsync(root, "Compare original and proposed output");
            Assert.Equal("<Out><Row>First</Row><Skipped /></Out>", (string)Field(renderer.Editor, "_before").GetValue(renderer.Editor)!);
            Assert.Equal("<Out><Skipped /><Row>Second</Row></Out>", (string)Field(renderer.Editor, "_after").GetValue(renderer.Editor)!);
            Assert.Equal(source, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task CanvasMultiValueNodes_SelectExactAttributeAndConnectionWithoutEditingSiblings()
    {
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'><Out first='one' second='two'>text</Out></xsl:template></xsl:stylesheet>";
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = source };
            var root = await renderer.MountAsync(settings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            var fields = Analysis(renderer.Editor).Fields;
            var first = fields.Single(field => field.Value == "one");
            var second = fields.Single(field => field.Value == "two");
            Assert.Equal(first.NodeIndex, second.NodeIndex);
            string Label(XsltVisualFieldViewModel field) => $"Canvas XSLT field {field.Id}: {field.Label}";
            string ValueLabel(XsltVisualFieldViewModel field) => $"Select XSLT value {field.Id}: {field.Label}";
            await renderer.EventAsync(root, "aria-label", ValueLabel(second), "onclick", new MouseEventArgs());
            Assert.Equal("two", renderer.Value(root, Label(second)));
            Assert.DoesNotContain(Label(first), renderer.AriaLabels(root));
            Assert.Equal("true", renderer.AttributeValue(root, ValueLabel(second), "aria-pressed"));
            Assert.Equal("false", renderer.AttributeValue(root, ValueLabel(first), "aria-pressed"));
            await renderer.EventAsync(root, "aria-label", Label(second), "oninput", new ChangeEventArgs { Value = "changed" });
            await renderer.ButtonAsync(root, "Show all node properties");
            Assert.Equal("one", renderer.Value(root, Label(first)));
            Assert.Equal("changed", renderer.Value(root, Label(second)));
            await renderer.EventAsync(root, "data-field-id", first.Id, "onclick", new MouseEventArgs());
            Assert.Equal("one", renderer.Value(root, Label(first)));
            Assert.DoesNotContain(Label(second), renderer.AriaLabels(root));
            Assert.Equal("false", renderer.AttributeValue(root, ValueLabel(second), "aria-pressed"));
            await renderer.ButtonAsync(root, "Build proposed XSLT");
            Assert.Contains("first=\"one\" second=\"changed\"", (string)Field(renderer.Editor, "_proposed").GetValue(renderer.Editor)!);
            Assert.Equal(source, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task CanvasFinder_SearchesOriginalAndEditedValuesWithoutLosingSelectionOrReview()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = XsltVisualProposalTests.Billing };
            var root = await renderer.MountAsync(settings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            var field = Analysis(renderer.Editor).Fields.Single(field => field.Value == "A & B");
            var input = $"Canvas XSLT field {field.Id}: {field.Label}";
            var nodeIndex = field.NodeIndex.ToString();
            await renderer.EventAsync(root, "aria-label", "Search XSLT canvas nodes", "oninput", new ChangeEventArgs { Value = "  TEXT IN NOTE  " });
            Assert.Equal(new[] { "", nodeIndex }, renderer.OptionValues(root));
            await renderer.EventAsync(root, "aria-label", "Find XSLT canvas node", "onchange", new ChangeEventArgs { Value = nodeIndex });
            await renderer.EventAsync(root, "aria-label", input, "oninput", new ChangeEventArgs { Value = "Find this draft" });
            await renderer.ButtonAsync(root, "Build proposed XSLT");
            await renderer.EventAsync(root, "aria-label", "XSLT proposal comparison input", "oninput", new ChangeEventArgs { Value = "<b:Billing xmlns:b='urn:billing'/>" });
            await renderer.ButtonAsync(root, "Compare original and proposed output");
            await renderer.EventAsync(root, "type", "checkbox", "onchange", new ChangeEventArgs { Value = true });
            foreach (var query in new[] { "find THIS draft", "a & b" })
            {
                await renderer.EventAsync(root, "aria-label", "Search XSLT canvas nodes", "oninput", new ChangeEventArgs { Value = query });
                Assert.Equal(new[] { "", nodeIndex }, renderer.OptionValues(root));
                Assert.Equal("Find this draft", renderer.Value(root, input));
            }
            await renderer.EventAsync(root, "aria-label", "Show only edited XSLT nodes", "onclick", new MouseEventArgs());
            Assert.Equal(new[] { "", nodeIndex }, renderer.OptionValues(root));
            await renderer.EventAsync(root, "aria-label", "Search XSLT canvas nodes", "oninput", new ChangeEventArgs { Value = "no matches" });
            Assert.Equal(new[] { "", nodeIndex }, renderer.OptionValues(root)); // Selected node stays available outside the filter.
            Assert.True((bool)Field(renderer.Editor, "_approved").GetValue(renderer.Editor)!);
            Assert.NotNull(Field(renderer.Editor, "_after").GetValue(renderer.Editor));
            await renderer.EventAsync(root, "aria-label", "Find XSLT canvas node", "onchange", new ChangeEventArgs { Value = "" });
            Assert.Equal(new[] { "" }, renderer.OptionValues(root));
            await renderer.ButtonAsync(root, "Clear node search");
            Assert.Equal(Analysis(renderer.Editor).Outline.Count + 1, renderer.OptionValues(root).Count);
            Assert.Equal("false", renderer.AttributeValue(root, "Show only edited XSLT nodes", "aria-pressed"));
            Assert.Equal(XsltVisualProposalTests.Billing, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task CanvasChildNavigation_DisambiguatesRepeatedValuePathsByTheirOutputParent()
    {
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:output omit-xml-declaration='yes'/><xsl:template match='/'><Out><First><xsl:value-of select='/In/Value'/></First><Second><xsl:value-of select='/In/Value'/></Second></Out></xsl:template></xsl:stylesheet>";
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = source };
            var root = await renderer.MountAsync(settings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            var analysis = Analysis(renderer.Editor);
            var secondOutput = analysis.Outline.Select((node, index) => (node, index)).Single(item => item.node.Label == "Output Second");
            var fields = analysis.Fields.Where(field => field.Value == "/In/Value").ToArray();
            await renderer.EventAsync(root, "aria-label", "Find XSLT canvas node", "onchange", new ChangeEventArgs { Value = secondOutput.index.ToString() });
            await renderer.EventAsync(root, "aria-label", $"Select XSLT child node {fields[1].NodeIndex}: xsl:value-of", "onclick", new MouseEventArgs());
            var input = $"Canvas XSLT field {fields[1].Id}: {fields[1].Label}";
            Assert.Equal("/In/Value", renderer.Value(root, input));
            await renderer.EventAsync(root, "aria-label", input, "oninput", new ChangeEventArgs { Value = "/In/Other" });
            await renderer.ButtonAsync(root, "Build proposed XSLT");
            var proposed = (string)Field(renderer.Editor, "_proposed").GetValue(renderer.Editor)!;
            Assert.Equal("<Out><First>A</First><Second>B</Second></Out>", XsltVisualProposalTests.Preview(proposed, "<In><Value>A</Value><Other>B</Other></In>"));
            Assert.Equal(source, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task Reanalysis_ProtectsActiveFieldRecoveryAndReviewUntilExplicitRevert()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = XsltVisualProposalTests.Billing };
            var root = await renderer.MountAsync(settings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            var analysis = Analysis(renderer.Editor);
            var field = analysis.Fields.Single(field => field.Value == "A & B");
            await renderer.EventAsync(root, "aria-label", $"Select XSLT value {field.Id}: {field.Label}", "onclick", new MouseEventArgs());
            var input = $"Canvas XSLT field {field.Id}: {field.Label}";
            await renderer.EventAsync(root, "aria-label", input, "oninput", new ChangeEventArgs { Value = "Keep draft" });
            var pending = (PendingMappingInputs)Field(renderer.Editor, "_localInputs").GetValue(renderer.Editor)!;
            var key = Assert.Single(pending.Entries).Key;
            await renderer.ButtonAsync(root, "Build proposed XSLT");
            var proposed = Field(renderer.Editor, "_proposed").GetValue(renderer.Editor);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            Assert.Same(analysis, Analysis(renderer.Editor));
            Assert.Equal(proposed, Field(renderer.Editor, "_proposed").GetValue(renderer.Editor));
            Assert.Equal("Keep draft", renderer.Value(root, input));
            Assert.Same(key, Assert.Single(pending.Entries).Key);
            Assert.Contains("protect unapplied visual edits", (string)Field(renderer.Editor, "_error").GetValue(renderer.Editor)!);
            await renderer.EventAsync(root, "aria-label", $"Revert XSLT canvas field {field.Id}", "onclick", new MouseEventArgs());
            Assert.False(pending.HasEntries);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            Assert.NotSame(analysis, Analysis(renderer.Editor));
            Assert.Null(Field(renderer.Editor, "_error").GetValue(renderer.Editor));
            Assert.Equal(XsltVisualProposalTests.Billing, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task FieldDraftHistory_CoalescesTypingRestoresRecoveryAndClearsRedoAfterNewEdit()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = XsltVisualProposalTests.Billing };
            var root = await renderer.MountAsync(settings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            var note = Analysis(renderer.Editor).Fields.Single(item => item.Value == "A & B");
            var category = Analysis(renderer.Editor).Fields.Single(item => item.Value == "demo");
            async Task EditField(XsltVisualFieldViewModel field, string text)
            {
                await renderer.EventAsync(root, "aria-label", $"Select XSLT value {field.Id}: {field.Label}", "onclick", new MouseEventArgs());
                await renderer.EventAsync(root, "aria-label", $"Canvas XSLT field {field.Id}: {field.Label}", "oninput", new ChangeEventArgs { Value = text });
            }
            var pending = (PendingMappingInputs)Field(renderer.Editor, "_localInputs").GetValue(renderer.Editor)!;
            await EditField(note, "First");
            await EditField(note, "First complete");
            await EditField(category, "changed");
            Assert.Equal(2, pending.Entries.Count);
            await renderer.ButtonAsync(root, "Undo field edit");
            Assert.Equal("demo", renderer.Value(root, $"Canvas XSLT field {category.Id}: {category.Label}"));
            Assert.Equal("First complete", Assert.Single(pending.Entries).Text);
            await renderer.ButtonAsync(root, "Undo field edit");
            Assert.False(pending.HasEntries);
            Assert.NotNull(renderer.AttributeValue(root, "Undo XSLT field edit", "disabled"));
            await renderer.ButtonAsync(root, "Redo field edit");
            Assert.Equal("First complete", Assert.Single(pending.Entries).Text);
            await renderer.ButtonAsync(root, "Redo field edit");
            Assert.Equal(2, pending.Entries.Count);
            await renderer.ButtonAsync(root, "Undo field edit");
            await EditField(note, "Replacement");
            Assert.NotNull(renderer.AttributeValue(root, "Redo XSLT field edit", "disabled"));
            await renderer.ButtonAsync(root, "Redo field edit");
            Assert.Equal("Replacement", Assert.Single(pending.Entries).Text);
            Assert.Equal(XsltVisualProposalTests.Billing, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task FieldDraftHistory_InvalidatesReviewButUnchangedInputDoesNot()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = XsltVisualProposalTests.Billing };
            var root = await renderer.MountAsync(settings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            var note = Analysis(renderer.Editor).Fields.Single(item => item.Value == "A & B");
            await renderer.EventAsync(root, "aria-label", $"Select XSLT value {note.Id}: {note.Label}", "onclick", new MouseEventArgs());
            var input = $"Canvas XSLT field {note.Id}: {note.Label}";
            await renderer.EventAsync(root, "aria-label", input, "oninput", new ChangeEventArgs { Value = "Reviewed" });
            await renderer.ButtonAsync(root, "Build proposed XSLT");
            await renderer.EventAsync(root, "aria-label", "XSLT proposal comparison input", "oninput", new ChangeEventArgs { Value = "<b:Billing xmlns:b='urn:billing'/>" });
            await renderer.ButtonAsync(root, "Compare original and proposed output");
            await renderer.EventAsync(root, "type", "checkbox", "onchange", new ChangeEventArgs { Value = true });
            await renderer.EventAsync(root, "aria-label", input, "oninput", new ChangeEventArgs { Value = "Reviewed" });
            Assert.True((bool)Field(renderer.Editor, "_approved").GetValue(renderer.Editor)!);
            Assert.NotNull(Field(renderer.Editor, "_after").GetValue(renderer.Editor));
            await renderer.ButtonAsync(root, "Undo field edit");
            Assert.Equal("A & B", renderer.Value(root, input));
            Assert.Null(Field(renderer.Editor, "_proposed").GetValue(renderer.Editor));
            Assert.Null(Field(renderer.Editor, "_after").GetValue(renderer.Editor));
            Assert.False((bool)Field(renderer.Editor, "_approved").GetValue(renderer.Editor)!);
            await renderer.ButtonAsync(root, "Redo field edit");
            Assert.Equal("Reviewed", renderer.Value(root, input));
            await Call(renderer.Editor, "ApplyAsync");
            Assert.Equal(XsltVisualProposalTests.Billing, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task FieldDraftHistory_DiscardAndOwnerChangeCannotResurrectOldInput()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = XsltVisualProposalTests.Billing };
            var root = await renderer.MountAsync(settings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            var note = Analysis(renderer.Editor).Fields.Single(item => item.Value == "A & B");
            await renderer.EventAsync(root, "aria-label", $"Select XSLT value {note.Id}: {note.Label}", "onclick", new MouseEventArgs());
            var input = $"Canvas XSLT field {note.Id}: {note.Label}";
            await renderer.EventAsync(root, "aria-label", input, "oninput", new ChangeEventArgs { Value = "Discard me" });
            await renderer.ButtonAsync(root, "Discard this unapplied text");
            Assert.Equal("A & B", renderer.Value(root, input));
            Assert.NotNull(renderer.AttributeValue(root, "Undo XSLT field edit", "disabled"));
            Assert.NotNull(renderer.AttributeValue(root, "Redo XSLT field edit", "disabled"));
            await renderer.ButtonAsync(root, "Undo field edit");
            Assert.Equal("A & B", renderer.Value(root, input));
            await renderer.EventAsync(root, "aria-label", input, "oninput", new ChangeEventArgs { Value = "Other owner recovery" });
            await renderer.ReplaceAsync(root, new Dictionary<string, string>(settings));
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            Assert.NotNull(renderer.AttributeValue(root, "Undo XSLT field edit", "disabled"));
            Assert.NotNull(renderer.AttributeValue(root, "Redo XSLT field edit", "disabled"));
            var pending = (PendingMappingInputs)Field(renderer.Editor, "_localInputs").GetValue(renderer.Editor)!;
            Assert.Equal("Other owner recovery", Assert.Single(pending.Entries).Text);
            Assert.Equal(XsltVisualProposalTests.Billing, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task UndoAppliedStylesheet_ProtectsNewerGraphicalDraftUntilFieldUndo()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = XsltVisualProposalTests.Billing };
            var root = await renderer.MountAsync(settings);
            await Prepare(renderer.Editor);
            await Call(renderer.Editor, "CompareAsync");
            Field(renderer.Editor, "_approved").SetValue(renderer.Editor, true);
            await Call(renderer.Editor, "ApplyAsync");
            var applied = settings["xsltText"];
            await renderer.ReplaceAsync(root, settings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            var note = Analysis(renderer.Editor).Fields.Single(item => item.Value == "Reviewed");
            await renderer.EventAsync(root, "aria-label", $"Select XSLT value {note.Id}: {note.Label}", "onclick", new MouseEventArgs());
            var input = $"Canvas XSLT field {note.Id}: {note.Label}";
            await renderer.EventAsync(root, "aria-label", input, "oninput", new ChangeEventArgs { Value = "New work" });
            await renderer.ButtonAsync(root, "Undo last visual XSLT apply");
            Assert.Equal(applied, settings["xsltText"]);
            Assert.Equal("New work", renderer.Value(root, input));
            Assert.Contains("protect unapplied visual edits", (string)Field(renderer.Editor, "_error").GetValue(renderer.Editor)!);
            var pending = (PendingMappingInputs)Field(renderer.Editor, "_localInputs").GetValue(renderer.Editor)!;
            Assert.Equal("New work", Assert.Single(pending.Entries).Text);
            await renderer.ButtonAsync(root, "Undo field edit");
            Assert.False(pending.HasEntries);
            await renderer.ButtonAsync(root, "Undo last visual XSLT apply");
            Assert.Equal(XsltVisualProposalTests.Billing, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task CanvasBranchFocus_CompactsGraphAndPreservesHiddenEditsInFullProposal()
    {
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:output omit-xml-declaration='yes'/><xsl:template match='/'><Out><First>one</First><Second><Value>two</Value></Second></Out></xsl:template></xsl:stylesheet>";
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = source };
            var root = await renderer.MountAsync(settings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            var analysis = Analysis(renderer.Editor);
            var first = analysis.Fields.Single(item => item.Value == "one");
            var value = analysis.Fields.Single(item => item.Value == "two");
            await renderer.EventAsync(root, "aria-label", $"Select XSLT value {first.Id}: {first.Label}", "onclick", new MouseEventArgs());
            await renderer.EventAsync(root, "aria-label", $"Canvas XSLT field {first.Id}: {first.Label}", "oninput", new ChangeEventArgs { Value = "hidden draft" });
            var second = analysis.Outline.Select((node, index) => (node, index)).Single(item => item.node.Label == "Output Second");
            await renderer.EventAsync(root, "aria-label", "Find XSLT canvas node", "onchange", new ChangeEventArgs { Value = second.index.ToString() });
            await renderer.ButtonAsync(root, "Focus selected branch");
            Assert.DoesNotContain($"Select XSLT node {first.NodeIndex}: Output First", renderer.AriaLabels(root));
            Assert.Contains($"Select XSLT node {value.NodeIndex}: Output Value", renderer.AriaLabels(root));
            await renderer.EventAsync(root, "aria-label", $"Select XSLT child node {value.NodeIndex}: Output Value", "onclick", new MouseEventArgs());
            var input = $"Canvas XSLT field {value.Id}: {value.Label}";
            await renderer.EventAsync(root, "aria-label", input, "oninput", new ChangeEventArgs { Value = "visible draft" });
            await renderer.ButtonAsync(root, "Build proposed XSLT");
            var proposed = (string)Field(renderer.Editor, "_proposed").GetValue(renderer.Editor)!;
            Assert.Equal("<Out><First>hidden draft</First><Second><Value>visible draft</Value></Second></Out>", XsltVisualProposalTests.Preview(proposed, "<In/>"));
            await renderer.ButtonAsync(root, "Show entire map");
            Assert.Equal("visible draft", renderer.Value(root, input));
            Assert.Contains($"Select XSLT node {first.NodeIndex}: Output First", renderer.AriaLabels(root));
            Assert.NotNull(Field(renderer.Editor, "_proposed").GetValue(renderer.Editor));
            await renderer.ButtonAsync(root, "Focus selected branch");
            await renderer.EventAsync(root, "aria-label", "Find XSLT canvas node", "onchange", new ChangeEventArgs { Value = first.NodeIndex.ToString() });
            Assert.NotNull(renderer.AttributeValue(root, "Show entire map", "disabled"));
            Assert.Contains($"Select XSLT node {value.NodeIndex}: Output Value", renderer.AriaLabels(root));
            await renderer.ReplaceAsync(root, new Dictionary<string, string>(settings));
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            Assert.Contains($"Select XSLT node {first.NodeIndex}: Output First", renderer.AriaLabels(root));
            Assert.Equal(source, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task TabbedEditor_AutomaticallyAnalyzesOnlyWhenActiveAndPreservesReviewAcrossViews()
    {
        var handler = new ProposalHandler();
        using var http = Client(handler);
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http))
            .AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = XsltVisualProposalTests.Billing };
            var root = await renderer.MountAsync(settings, tabbed: true, autoAnalyze: true, active: false);
            Assert.Equal(0, handler.AnalysisRequests);
            await renderer.SetActiveAsync(root, true);
            Assert.Equal(1, handler.AnalysisRequests);
            var field = Analysis(renderer.Editor).Fields.Single(item => item.Value == "A & B");
            await renderer.EventAsync(root, "aria-label", $"Select XSLT value {field.Id}: {field.Label}", "onclick", new MouseEventArgs());
            var input = $"Canvas XSLT field {field.Id}: {field.Label}";
            await renderer.EventAsync(root, "aria-label", input, "oninput", new ChangeEventArgs { Value = "Reviewed" });
            await renderer.ButtonAsync(root, "XSLT");
            await renderer.ButtonAsync(root, "Test");
            await renderer.ButtonAsync(root, "Graphical");
            Assert.Equal("Reviewed", renderer.Value(root, input));
            Assert.Equal(XsltVisualProposalTests.Billing, settings["xsltText"]);
            Assert.Equal(1, handler.AnalysisRequests);
            await renderer.ButtonAsync(root, "Build proposed XSLT");
            Assert.Equal("Test", Field(renderer.Editor, "_view").GetValue(renderer.Editor)!.ToString());
            await renderer.EventAsync(root, "aria-label", "XSLT proposal comparison input", "oninput", new ChangeEventArgs { Value = "<b:Billing xmlns:b='urn:billing'/>" });
            await renderer.ButtonAsync(root, "Compare original and proposed output");
            await renderer.EventAsync(root, "type", "checkbox", "onchange", new ChangeEventArgs { Value = true });
            await renderer.ButtonAsync(root, "Graphical");
            await renderer.ButtonAsync(root, "Test");
            Assert.True((bool)Field(renderer.Editor, "_approved").GetValue(renderer.Editor)!);
            await renderer.ButtonAsync(root, "Apply proposed XSLT to this map");
            Assert.Contains("Reviewed", settings["xsltText"]);
            await renderer.ButtonAsync(root, "Graphical");
            Assert.Contains(Analysis(renderer.Editor).Fields, item => item.Value == "Reviewed");
            await renderer.ButtonAsync(root, "Undo last visual XSLT apply");
            Assert.Equal(XsltVisualProposalTests.Billing, settings["xsltText"]);
            Assert.Contains(Analysis(renderer.Editor).Fields, item => item.Value == "A & B");
        });
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("<xsl:stylesheet />", "C:\\maps\\billing.xslt")]
    public async Task TabbedEditor_EmptyAndPathBackedMapsDoNotAutoAnalyze(string text, string path)
    {
        var handler = new ProposalHandler();
        using var http = Client(handler);
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http))
            .AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = text, ["xsltPath"] = path };
            var root = await renderer.MountAsync(settings, tabbed: true, autoAnalyze: true);
            Assert.Equal(0, handler.AnalysisRequests);
            Assert.Null(Field(renderer.Editor, "_analysis").GetValue(renderer.Editor));
            await renderer.ButtonAsync(root, "XSLT");
            await renderer.ButtonAsync(root, "Test");
            Assert.Equal(text, settings["xsltText"]);
            Assert.Equal(path, settings["xsltPath"]);
        });
    }

#pragma warning disable BL0006 // Dispatch real canvas events, including nested components.
    private sealed class CanvasRenderer(IServiceProvider services) : Renderer(services, services.GetRequiredService<ILoggerFactory>())
    {
        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();
        public XsltVisualProposalEditor Editor { get; private set; } = null!;
        protected override void HandleException(Exception exception) => throw new InvalidOperationException("XSLT canvas rendering failed.", exception);
        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => Task.CompletedTask;
        public async Task<int> MountAsync(Dictionary<string, string> settings, bool tabbed = false, bool autoAnalyze = false, bool active = true)
        {
            Editor = (XsltVisualProposalEditor)InstantiateComponent(typeof(XsltVisualProposalEditor));
            var root = AssignRootComponentId(Editor);
            await RenderRootComponentAsync(root, ParameterView.FromDictionary(new Dictionary<string, object?>
                { ["Settings"] = settings, ["Tabbed"] = tabbed, ["AutoAnalyze"] = autoAnalyze, ["Active"] = active }));
            return root;
        }
        public Task ReplaceAsync(int root, Dictionary<string, string> settings)
            => RenderRootComponentAsync(root, ParameterView.FromDictionary(new Dictionary<string, object?> { ["Settings"] = settings }));
        public Task SetActiveAsync(int root, bool active)
            => RenderRootComponentAsync(root, ParameterView.FromDictionary(new Dictionary<string, object?> { ["Active"] = active }));
        public string? Value(int root, string label) => AttributeValue(root, label, "value");
        public string? AttributeValue(int root, string label, string attribute) => Element(root, frames => Attribute(frames, "aria-label", label))
            .FirstOrDefault(frame => frame.FrameType == RenderTreeFrameType.Attribute && frame.AttributeName == attribute).AttributeValue?.ToString();
        public IReadOnlyList<string> AriaLabels(int root) => Attributes(root, null, "aria-label");
        public IReadOnlyList<string> OptionValues(int root) => Attributes(root, "option", "value");
        private IReadOnlyList<string> Attributes(int root, string? elementName, string attribute)
        {
            var values = new List<string>();
            foreach (var id in Components(root))
            {
                var frames = GetCurrentRenderTreeFrames(id);
                for (var index = 0; index < frames.Count; index++)
                {
                    var frame = frames.Array[index];
                    if (frame.FrameType != RenderTreeFrameType.Element || elementName is not null && frame.ElementName != elementName) continue;
                    values.AddRange(frames.Array.Skip(index + 1).TakeWhile(child => child.FrameType == RenderTreeFrameType.Attribute)
                        .Where(child => child.AttributeName == attribute).Select(child => child.AttributeValue is true ? "" : child.AttributeValue?.ToString() ?? ""));
                }
            }
            return values;
        }
        public Task EventAsync(int root, string attribute, string value, string eventName, EventArgs args)
            => DispatchEventAsync(Element(root, frames => Attribute(frames, attribute, value)).Single(frame => frame.FrameType == RenderTreeFrameType.Attribute && frame.AttributeName == eventName).AttributeEventHandlerId, null, args);
        public Task ButtonAsync(int root, string text)
            => DispatchEventAsync(Element(root, frames => frames.Any(frame => frame.FrameType == RenderTreeFrameType.Text && frame.TextContent.Trim() == text))
                .Single(frame => frame.FrameType == RenderTreeFrameType.Attribute && frame.AttributeName == "onclick").AttributeEventHandlerId, null, new MouseEventArgs());
        private static bool Attribute(RenderTreeFrame[] frames, string name, string value)
            => frames.TakeWhile(frame => frame.FrameType == RenderTreeFrameType.Attribute).Any(frame => frame.AttributeName == name && frame.AttributeValue?.ToString() == value);
        private RenderTreeFrame[] Element(int root, Func<RenderTreeFrame[], bool> matches)
        {
            foreach (var id in Components(root))
            {
                var frames = GetCurrentRenderTreeFrames(id);
                for (var index = 0; index < frames.Count; index++)
                {
                    var frame = frames.Array[index];
                    if (frame.FrameType != RenderTreeFrameType.Element) continue;
                    var children = frames.Array.Skip(index + 1).Take(frame.ElementSubtreeLength - 1).ToArray();
                    if (matches(children) && children.TakeWhile(child => child.FrameType == RenderTreeFrameType.Attribute).Any(child => child.AttributeName.StartsWith("on", StringComparison.Ordinal) || child.AttributeName == "value")) return children.TakeWhile(child => child.FrameType == RenderTreeFrameType.Attribute).ToArray();
                }
            }
            throw new InvalidOperationException("Requested XSLT canvas element not found.");
        }
        private IEnumerable<int> Components(int root)
        {
            yield return root;
            var frames = GetCurrentRenderTreeFrames(root);
            for (var index = 0; index < frames.Count; index++)
                if (frames.Array[index].FrameType == RenderTreeFrameType.Component)
                    foreach (var id in Components(frames.Array[index].ComponentId)) yield return id;
        }
    }
#pragma warning restore BL0006

    private static async Task Prepare(XsltVisualProposalEditor editor)
    {
        await Call(editor, "AnalyzeAsync");
        var field = Analysis(editor).Fields.Single(field => field.Value == "A & B");
        Invoke(editor, "Edit", field.Id, "Reviewed");
        await Call(editor, "BuildProposalAsync");
        Field(editor, "_sample").SetValue(editor, "<b:Billing xmlns:b='urn:billing'/>");
    }
    private static XsltVisualProposalEditor Editor(HttpClient http)
    {
        var editor = new XsltVisualProposalEditor();
        Property(editor, "ApiClient").SetValue(editor, new MulseApiClient(http));
        Property(editor, "Settings").SetValue(editor, new Dictionary<string, string> { ["xsltText"] = XsltVisualProposalTests.Billing,
            ["parametersJson"] = "{\"unused\":\"retained\"}", ["outputExtension"] = ".custom", ["unknown-setting"] = "keep" });
        Invoke(editor, "OnParametersSet");
        return editor;
    }
    private static HttpClient Client(ProposalHandler handler) => new(handler) { BaseAddress = new("http://localhost/") };
    private static Dictionary<string, string> Settings(object editor) => (Dictionary<string, string>)Property(editor, "Settings").GetValue(editor)!;
    private static XsltVisualProposalResponseViewModel Analysis(object editor) => (XsltVisualProposalResponseViewModel)Field(editor, "_analysis").GetValue(editor)!;
    private static FieldInfo Field(object target, string name) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static PropertyInfo Property(object target, string name) => target.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
    private static object? Invoke(object target, string name, params object?[] args) => target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);
    private static Task Call(object target, string name) => (Task)Invoke(target, name)!;
    private sealed class ProposalActivator : IComponentActivator
    {
        public XsltVisualProposalEditor? Editor { get; private set; }
        public List<XsltVisualProposalEditor> Editors { get; } = [];
        private RenderPipelineEditor? _pipeline;
        private RenderDispatchEditor? _dispatch;
        public RenderDispatchEditor Dispatch => _dispatch!;
        public XsltVisualProposalEditor TargetChoice(string value)
        {
            var choice = ((System.Collections.IEnumerable)Field(_dispatch!, "_choices").GetValue(_dispatch!)!).Cast<object>()
                .Single(item => (string)Property(item, "Value").GetValue(item)! == value);
            return Editors.Single(editor => ReferenceEquals(Settings(editor), Settings(choice)));
        }
        public XsltVisualProposalEditor Target(bool pipeline)
        {
            object owner = pipeline ? _pipeline! : _dispatch!;
            var first = ((System.Collections.IEnumerable)Field(owner, pipeline ? "_stages" : "_choices").GetValue(owner)!).Cast<object>().First();
            return Editors.Single(editor => ReferenceEquals(Settings(editor), Settings(first)));
        }
        public IComponent CreateInstance(Type type)
        {
            var component = (IComponent)Activator.CreateInstance(type)!;
            if (component is XsltVisualProposalEditor editor) { Editor = editor; Editors.Add(editor); }
            if (component is RenderPipelineEditor stages) _pipeline = stages;
            if (component is RenderDispatchEditor choices) _dispatch = choices;
            return component;
        }
    }
    private sealed class NoJs : Microsoft.JSInterop.IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => Result<T>();
        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Result<T>();
        }

        private static ValueTask<T> Result<T>() => typeof(T) == typeof(Microsoft.JSInterop.IJSObjectReference)
            ? ValueTask.FromResult((T)(object)new NoJsReference())
            : ValueTask.FromResult(default(T)!);

        private sealed class NoJsReference : Microsoft.JSInterop.IJSObjectReference
        {
            public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => Result<T>();
            public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Result<T>();
            }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
    private sealed class ProposalHandler : HttpMessageHandler
    {
        public TaskCompletionSource<bool>? Pause { get; set; }
        public TaskCompletionSource<bool> Entered { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int PreviewRequests { get; private set; }
        public int AnalysisRequests { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/maps/preview", StringComparison.Ordinal)) PreviewRequests++;
            if (request.RequestUri.AbsolutePath.EndsWith("/visual-proposal", StringComparison.Ordinal)) AnalysisRequests++;
            await request.Content!.LoadIntoBufferAsync(cancellationToken);
            if (Pause is not null) { Entered.TrySetResult(true); await Pause.Task.WaitAsync(cancellationToken); }
            try
            {
                object result = request.RequestUri!.AbsolutePath.EndsWith("/visual-proposal", StringComparison.Ordinal)
                    ? Service.Mapping.XsltVisualProposal.Analyze((await request.Content.ReadFromJsonAsync<XsltVisualProposalRequest>(cancellationToken))!, cancellationToken)
                    : Service.Mapping.XmlMapWorkspacePreview.Evaluate((await request.Content.ReadFromJsonAsync<XmlMapWorkspaceRequest>(cancellationToken))!, cancellationToken);
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(result, result.GetType()) };
            }
            catch (ArgumentException exception)
            {
                return new(HttpStatusCode.BadRequest) { Content = JsonContent.Create(new Microsoft.AspNetCore.Mvc.ProblemDetails { Detail = exception.Message }) };
            }
        }
    }
}
