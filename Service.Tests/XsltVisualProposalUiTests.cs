using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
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
            Assert.Contains("rows=\"2\"", html);
            var category = Analysis(editor).Fields.Single(field => field.Value == "demo");
            var value = Analysis(editor).Fields.Single(field => field.Value == "b:Details/b:CaseId");
            var summary = html.IndexOf("Output Summary", StringComparison.Ordinal);
            var categoryInput = html.IndexOf($"XSLT visual field {category.Id}:", StringComparison.Ordinal);
            var caseNode = html.IndexOf("Output Case", StringComparison.Ordinal);
            var valueInput = html.IndexOf($"XSLT visual field {value.Id}:", StringComparison.Ordinal);
            var noteNode = html.IndexOf("Output Note", StringComparison.Ordinal);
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
            settings["xsltText"] = XsltVisualProposalTests.Billing.Replace("<xsl:output", "<xsl:param name='p'/><xsl:output", StringComparison.Ordinal);
            await editor.SetParametersAsync(ParameterView.Empty);
            await Call(editor, "AnalyzeAsync");
            await editor.SetParametersAsync(ParameterView.Empty);
            html = rendered.ToHtmlString();
            Assert.Contains("PartiallySupported", html);
            Assert.Contains("xsl:param", html);
            Assert.DoesNotContain("Build proposed XSLT", html);
            Assert.DoesNotContain("aria-label=\"XSLT visual field", html);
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
            var editor = activator.Target(pipeline);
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
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => throw new NotSupportedException();
        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args) => throw new NotSupportedException();
    }
    private sealed class ProposalHandler : HttpMessageHandler
    {
        public TaskCompletionSource<bool>? Pause { get; set; }
        public TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int PreviewRequests { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/maps/preview", StringComparison.Ordinal)) PreviewRequests++;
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
