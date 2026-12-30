using System.Collections;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Mulse.CompatibilityPack;
using Mulse.Modules.Mapping;
using Mulse.Ui.Components.Pages;
using Mulse.Ui.Components.Shared;
using Mulse.Ui.Models;
using Mulse.Ui.Services;
using Service.Models;

namespace Service.Tests;

public sealed class UnifiedMappingUiTests
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    [Fact]
    public void PendingDrafts_UseOpaqueEntryIdentityAndAdvanceRevisionForChangeAndRevert()
    {
        var inputs = new PendingMappingInputs();
        var first = new EqualInputKey("same");
        var second = new EqualInputKey("same");

        inputs.Set(first, "first draft", "one");
        inputs.Set(second, "second draft", "two");
        Assert.Equal(2, inputs.Revision);
        Assert.Equal(2, inputs.Entries.Count);
        Assert.Equal("one", inputs.Get(first));
        Assert.Equal("two", inputs.Get(second));

        inputs.Set(first, "first draft", "changed");
        inputs.Set(first, "first draft", "one");
        Assert.Equal(4, inputs.Revision);
        Assert.Equal("one", inputs.Get(first));
        Assert.Equal("two", inputs.Get(second));
    }

    private sealed record EqualInputKey(string Value);

    [Theory]
    [InlineData("xslt-render", false, "source-authoritative XSLT")]
    [InlineData("xslt-render", true, "source-authoritative XSLT")]
    [InlineData("render-dispatch", false, "renderer choices and nested maps")]
    [InlineData("map-dispatch-augment", false, "renderer choices and nested maps")]
    [InlineData("render-pipeline", false, "ordered renderer stages and nested maps")]
    [InlineData("native-control-flow-augment", false, "native statement and shared-choice owners")]
    [InlineData("odx-program-augment", false, "read-only ODX source inventory")]
    public async Task WorkspaceDiscoveryAndNavigation_PreserveExistingMapsAcrossSaveAndReload(string module, bool usePath, string inventoryDescription)
    {
        var baseline = XmlMappingTests.Pipeline();
        var xslt = usePath ? new Dictionary<string, string> { ["xsltPath"] = @"C:\maps\original.xslt", ["parametersJson"] = "{}" }
            : XmlMapWorkspaceTests.XsltSettings();
        xslt["custom-setting"] = "keep me";
        Dictionary<string, string> settings = module switch
        {
            "xslt-render" => xslt,
            "render-pipeline" => new() { ["stagesJson"] = JsonSerializer.Serialize(new[] { new { module = "xslt-render", settings = xslt } }, Options) },
            "native-control-flow-augment" => new() { ["flowJson"] = JsonSerializer.Serialize(new NativeFlowEditorModel { Nodes = [new() { Id = "embedded-map", Kind = "Render", Module = "xslt-render", Settings = xslt }] }, Options) },
            "odx-program-augment" => new() { ["programJson"] = UnifiedEmbeddedMappingUiTests.Source(), ["casesJson"] = "[]", ["sendsJson"] = "[]" },
            _ => new() { ["metadataKey"] = "MapName", ["batchMode"] = "PerSelection", ["casesJson"] = JsonSerializer.Serialize(new[]
            {
                new RenderDispatchCase { Value = "North", Module = "xslt-render", Settings = xslt },
                new RenderDispatchCase { Value = "South", Module = "xml-mapping-render", Settings = new() { ["mappingJson"] = XmlMappingTests.Json() } }
            }, Options) }
        };
        var step = new ModuleStepDefinition { Module = module, Settings = settings, Name = "Original map" };
        var augment = module.EndsWith("-augment", StringComparison.Ordinal);
        var pipeline = new PipelineDefinition
        {
            Id = baseline.Id, Enabled = false, Fetches = baseline.Fetches, Parses = baseline.Parses,
            Augments = augment ? [step] : [],
            Deliveries = augment ? baseline.Deliveries : [new() { Render = step, Delivers = baseline.Deliveries[0].Delivers }]
        };
        var original = JsonSerializer.Serialize(settings, Options);
        var handler = new WorkspaceHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var designer = new Designer();
        Property(designer, "ApiClient").SetValue(designer, new MulseApiClient(http));
        Property(designer, "Navigation").SetValue(designer, new TestNavigation());
        Invoke(designer, "BuildFromFlow", View(pipeline));
        var node = Items(Property(designer, "MappingNodes").GetValue(designer)).Single(node => (string)Property(node, "ModuleId").GetValue(node)! == module);
        var describe = typeof(Designer).GetMethod("MappingInventoryDescription", BindingFlags.Static | BindingFlags.NonPublic)!;
        Assert.Contains(inventoryDescription, Assert.IsType<string>(describe.Invoke(null, [node])));
        Invoke(designer, "OpenMappingDesigner", node);
        Assert.Equal(Property(node, "Id").GetValue(node), Property(designer, "ActiveMappingNodeId").GetValue(designer));
        Invoke(designer, "SetMappingWorkspace", false);
        Invoke(designer, "OpenMappingDesigner", node);
        var editedSettings = (Dictionary<string, string>)Property(node, "Settings").GetValue(node)!;
        Assert.Equal(original, JsonSerializer.Serialize(editedSettings, Options));
        await (Task)Invoke(designer, "SaveAsync")!;
        Assert.Null(Field(designer, "_errorMessage").GetValue(designer));
        var saved = handler.Saved;
        Assert.NotNull(saved);
        var savedStep = augment ? Assert.Single(saved.Augments) : Assert.Single(saved.Deliveries).Render;
        Assert.Equal(module, savedStep.Module);
        Assert.Equal(original, JsonSerializer.Serialize(savedStep.Settings, Options));
        Invoke(designer, "BuildFromFlow", View(saved));
        var reopened = Items(Property(designer, "MappingNodes").GetValue(designer)).Single(node => (string)Property(node, "ModuleId").GetValue(node)! == module);
        Assert.Equal(original, JsonSerializer.Serialize(Property(reopened, "Settings").GetValue(reopened), Options));
    }

    [Fact]
    public async Task GeneratedXsltView_IsReadOnlyInvalidatesOnEditAndPreservesCanonicalJson()
    {
        using var http = new HttpClient(new WorkspaceHandler()) { BaseAddress = new Uri("http://localhost/") };
        using var editor = new XmlMapEditor();
        var settings = new Dictionary<string, string> { ["mappingJson"] = XmlMappingTests.Json() };
        var changed = 0;
        Property(editor, "Module").SetValue(editor, "xml-mapping-render");
        Property(editor, "Settings").SetValue(editor, settings);
        Property(editor, "ApiClient").SetValue(editor, new MulseApiClient(http));
        Property(editor, "Changed").SetValue(editor, EventCallback.Factory.Create(new object(), () => changed++));
        Invoke(editor, "OnParametersSet");
        await (Task)Invoke(editor, "ShowXsltAsync")!;
        Assert.Equal(new XmlMappingEngine(XmlMappingTests.Json()).Xslt, Field(editor, "_xslt").GetValue(editor));
        Assert.Equal(XmlMappingTests.Json(), settings["mappingJson"]);
        Assert.Equal(0, changed);
        var modified = XmlMappingTests.Json().Replace("Header", "Changed", StringComparison.Ordinal);
        await (Task)Invoke(editor, "Set", "mappingJson", modified)!;
        Invoke(editor, "OnParametersSet");
        Assert.Null(Field(editor, "_xslt").GetValue(editor));
        await (Task)Invoke(editor, "ShowXsltAsync")!;
        Assert.Equal(new XmlMappingEngine(modified).Xslt, Field(editor, "_xslt").GetValue(editor));
        Assert.Equal(1, changed);
        await (Task)Invoke(editor, "Set", "mappingJson", "{\"version\":99}")!;
        Invoke(editor, "OnParametersSet");
        await (Task)Invoke(editor, "ShowXsltAsync")!;
        Assert.Null(Field(editor, "_xslt").GetValue(editor));
        Assert.Contains("original map is unchanged", Assert.IsType<string>(Field(editor, "_error").GetValue(editor)));
        Assert.Equal("{\"version\":99}", settings["mappingJson"]);
    }

    [Fact]
    public async Task ChoiceMapEdits_StayWithTheirIdentityAndReplacementRequiresConfirmation()
    {
        var settings = new Dictionary<string, string> { ["casesJson"] = JsonSerializer.Serialize(new[]
        {
            new RenderDispatchCase { Value = "North", Module = "xslt-render", Settings = XmlMapWorkspaceTests.XsltSettings() },
            new RenderDispatchCase { Value = "South", Module = "xml-mapping-render", Settings = new() { ["mappingJson"] = XmlMappingTests.Json() } }
        }, Options) };
        var editor = new RenderDispatchEditor();
        Property(editor, "Settings").SetValue(editor, settings);
        Invoke(editor, "OnParametersSet");
        var choices = Items(Field(editor, "_choices").GetValue(editor)).ToArray();
        var original = settings["casesJson"];
        await (Task)Invoke(editor, "ChangeModule", choices[0], new ChangeEventArgs { Value = "xml-mapping-render" })!;
        Assert.Equal(original, settings["casesJson"]);
        Invoke(editor, "CancelModuleChange");
        Assert.Equal(original, settings["casesJson"]);
        await (Task)Invoke(editor, "SetSetting", choices[1], "mappingJson", XmlMappingTests.Json().Replace("Header", "Edited", StringComparison.Ordinal))!;
        var saved = RenderDispatchDefinition.Read(settings["casesJson"]);
        Assert.Equal(new[] { "North", "South" }, saved.Select(choice => choice.Value));
        Assert.Equal(XmlMapWorkspaceTests.Stylesheet, saved[0].Settings["xsltText"]);
        Assert.Contains("Edited", saved[1].Settings["mappingJson"]);
        await (Task)Invoke(editor, "ChangeModule", choices[0], new ChangeEventArgs { Value = "xml-mapping-render" })!;
        await (Task)Invoke(editor, "ConfirmModuleChange")!;
        saved = RenderDispatchDefinition.Read(settings["casesJson"]);
        Assert.Equal("xml-mapping-render", saved[0].Module);
        Assert.Empty(saved[0].Settings);
        Assert.Contains("Edited", saved[1].Settings["mappingJson"]);
    }

    [Fact]
    public async Task PipelineRendererReplacement_PreservesOriginalUntilConfirmed()
    {
        var original = JsonSerializer.Serialize(new[] { new { module = "xslt-render", settings = XmlMapWorkspaceTests.XsltSettings() } });
        var editor = new RenderPipelineEditor();
        Property(editor, "Value").SetValue(editor, original);
        Invoke(editor, "OnParametersSet");
        var stage = Assert.Single(Items(Field(editor, "_stages").GetValue(editor)));
        await (Task)Invoke(editor, "ChangeModule", stage, "xml-mapping-render")!;
        Assert.Equal(original, editor.Value);
        Invoke(editor, "CancelModuleChange");
        Assert.Equal(original, editor.Value);
        await (Task)Invoke(editor, "ChangeModule", stage, "xml-mapping-render")!;
        await (Task)Invoke(editor, "ConfirmModuleChange")!;
        Assert.Contains("xml-mapping-render", editor.Value);
        Assert.DoesNotContain("xsltText", editor.Value);
    }

    [Fact]
    public async Task PathBackedMapCanTestSeparateInlineCopy_WithoutMutatingSavedSettings()
    {
        using var http = new HttpClient(new WorkspaceHandler()) { BaseAddress = new Uri("http://localhost/") };
        using var preview = new XmlMapPreview();
        var settings = new Dictionary<string, string> { ["xsltPath"] = @"C:\not-read.xslt", ["parametersJson"] = "{\"prefix\":\"id:\"}" };
        Property(preview, "ApiClient").SetValue(preview, new MulseApiClient(http));
        Property(preview, "Module").SetValue(preview, "xslt-render");
        Property(preview, "Settings").SetValue(preview, settings);
        Field(preview, "_sample").SetValue(preview, "<Input><Value>42</Value></Input>");
        Field(preview, "_expected").SetValue(preview, "<Result><Value>id:42</Value></Result>");
        Invoke(preview, "OnParametersSet");
        await (Task)Invoke(preview, "PreviewAsync")!;
        Assert.Contains("does not read", Assert.IsType<string>(Field(preview, "_error").GetValue(preview)));
        Field(preview, "_useCopy").SetValue(preview, true);
        Field(preview, "_copy").SetValue(preview, XmlMapWorkspaceTests.Stylesheet);
        await (Task)Invoke(preview, "PreviewAsync")!;
        Assert.True(Assert.IsType<XmlMapWorkspaceResponseViewModel>(Field(preview, "_preview").GetValue(preview)).MatchesExpected);
        Assert.Equal(@"C:\not-read.xslt", settings["xsltPath"]);
        Assert.False(settings.ContainsKey("xsltText"));
        settings["xsltPath"] = "changed";
        Invoke(preview, "OnParametersSet");
        Assert.Null(Field(preview, "_preview").GetValue(preview));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task PendingPreviewOrCompilation_CannotPublishResultsForAnEditedMap(bool compile, bool pipeline)
    {
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new WorkspaceHandler { Pause = gate };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        using var editor = new XmlMapEditor();
        using var preview = new XmlMapPreview();
        var target = compile ? (object)editor : preview;
        var settings = pipeline ? XmlMapPipelinePreviewTests.Settings() : new Dictionary<string, string> { ["mappingJson"] = XmlMappingTests.Json() };
        Property(target, "ApiClient").SetValue(target, new MulseApiClient(http));
        Property(target, "Module").SetValue(target, pipeline ? "render-pipeline" : "xml-mapping-render");
        Property(target, "Settings").SetValue(target, settings);
        if (!compile) Field(target, "_sample").SetValue(target, pipeline ? XmlMapPipelinePreviewTests.Input : XmlMappingTests.Sample);
        Invoke(target, "OnParametersSet");
        var pending = (Task)Invoke(target, compile ? "ShowXsltAsync" : "PreviewAsync")!;
        await handler.Entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        if (pipeline) settings["stagesJson"] = settings["stagesJson"].Replace("Final", "Changed", StringComparison.Ordinal);
        else settings["mappingJson"] = XmlMappingTests.Json().Replace("Header", "Changed", StringComparison.Ordinal);
        Invoke(target, "OnParametersSet");
        gate.SetResult(true);
        await pending.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Null(Field(target, compile ? "_xslt" : "_preview").GetValue(target));
        Assert.Null(Field(target, "_error").GetValue(target));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Compilation_RejectsLateResultAfterMapRevertOrIdenticalOwnerSwitch(bool switchOwner)
    {
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new WorkspaceHandler { Pause = gate };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        using var editor = new XmlMapEditor();
        var settings = new Dictionary<string, string> { ["mappingJson"] = XmlMappingTests.Json() };
        Property(editor, "ApiClient").SetValue(editor, new MulseApiClient(http));
        Property(editor, "Module").SetValue(editor, "xml-mapping-render");
        Property(editor, "Settings").SetValue(editor, settings);
        Invoke(editor, "OnParametersSet");
        var pending = (Task)Invoke(editor, "ShowXsltAsync")!;
        await handler.Entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        if (switchOwner) Property(editor, "Settings").SetValue(editor, new Dictionary<string, string>(settings));
        else settings["mappingJson"] = XmlMappingTests.Json().Replace("Header", "Changed", StringComparison.Ordinal);
        Invoke(editor, "OnParametersSet");
        if (!switchOwner) { settings["mappingJson"] = XmlMappingTests.Json(); Invoke(editor, "OnParametersSet"); }
        gate.SetResult(true);
        await pending.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Null(Field(editor, "_xslt").GetValue(editor));
        Assert.Null(Field(editor, "_error").GetValue(editor));
    }

    [Fact]
    public async Task Compilation_OldOwnerCompletionCannotUnlockNewOwnerCompilation()
    {
        var firstGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new WorkspaceHandler { Pause = firstGate };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        using var editor = new XmlMapEditor();
        var first = new Dictionary<string, string> { ["mappingJson"] = XmlMappingTests.Json() };
        Property(editor, "ApiClient").SetValue(editor, new MulseApiClient(http));
        Property(editor, "Module").SetValue(editor, "xml-mapping-render");
        Property(editor, "Settings").SetValue(editor, first);
        Invoke(editor, "OnParametersSet");
        var pendingFirst = (Task)Invoke(editor, "ShowXsltAsync")!;
        await handler.Entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        Property(editor, "Settings").SetValue(editor, new Dictionary<string, string>(first));
        Invoke(editor, "OnParametersSet");
        Assert.False((bool)Field(editor, "_busy").GetValue(editor)!);
        handler.Pause = new(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pendingSecond = (Task)Invoke(editor, "ShowXsltAsync")!;
        await handler.Entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        firstGate.TrySetResult(true);
        await pendingFirst.WaitAsync(TestContext.Current.CancellationToken);
        Assert.True((bool)Field(editor, "_busy").GetValue(editor)!);
        Assert.Null(Field(editor, "_xslt").GetValue(editor));
        handler.Pause.TrySetResult(true);
        await pendingSecond.WaitAsync(TestContext.Current.CancellationToken);
        Assert.False((bool)Field(editor, "_busy").GetValue(editor)!);
        Assert.NotNull(Field(editor, "_xslt").GetValue(editor));
        Assert.Null(Field(editor, "_error").GetValue(editor));
    }

    [Theory]
    [InlineData("_sample")]
    [InlineData("_expected")]
    [InlineData("_selection")]
    [InlineData("_copy")]
    public async Task EditingPreviewInputs_InvalidatesEvidenceImmediately(string name)
    {
        using var http = new HttpClient(new WorkspaceHandler()) { BaseAddress = new Uri("http://localhost/") };
        using var preview = new XmlMapPreview();
        Property(preview, "ApiClient").SetValue(preview, new MulseApiClient(http));
        Property(preview, "Module").SetValue(preview, "xslt-render");
        Property(preview, "Settings").SetValue(preview, XmlMapWorkspaceTests.XsltSettings());
        Field(preview, "_sample").SetValue(preview, "<Input><Value>42</Value></Input>");
        Invoke(preview, "OnParametersSet");
        await (Task)Invoke(preview, "PreviewAsync")!;
        Assert.NotNull(Field(preview, "_preview").GetValue(preview));
        Invoke(preview, "SetInput", Field(preview, name).GetValue(preview), new ChangeEventArgs { Value = "new draft" });
        Assert.Null(Field(preview, "_preview").GetValue(preview));
    }

    [Fact]
    public async Task PipelineTrace_IsRenderedInExecutionOrderAndClearedAfterStageEdits()
    {
        using var http = new HttpClient(new WorkspaceHandler()) { BaseAddress = new Uri("http://localhost/") };
        var activator = new PreviewActivator();
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IComponentActivator>(activator)
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = XmlMapPipelinePreviewTests.Settings();
            var rendered = await renderer.RenderComponentAsync<XmlMapPreview>(ParameterView.FromDictionary(new Dictionary<string, object?>
                { ["Module"] = "render-pipeline", ["Settings"] = settings }));
            var component = Assert.IsType<XmlMapPreview>(activator.Preview);
            Field(component, "_sample").SetValue(component, XmlMapPipelinePreviewTests.Input);
            Field(component, "_expected").SetValue(component, "<Final><Text>id:42</Text></Final>");
            await (Task)Invoke(component, "PreviewAsync")!;
            await component.SetParametersAsync(ParameterView.Empty);
            var html = rendered.ToHtmlString();
            Assert.Contains("Expected XML matches.", html);
            Assert.Contains("Ordered pipeline trace", html);
            Assert.True(html.IndexOf("Stage 1: xslt-render", StringComparison.Ordinal) < html.IndexOf("Stage 2: xml-mapping-render", StringComparison.Ordinal));
            Assert.Contains("Generated stage XSLT (read-only)", html);
            Assert.Contains("Tested stage XSLT (read-only)", html);
            settings["stagesJson"] = settings["stagesJson"].Replace("Final", "Changed", StringComparison.Ordinal);
            await component.SetParametersAsync(ParameterView.Empty);
            Assert.DoesNotContain("Ordered pipeline trace", rendered.ToHtmlString());
            Assert.DoesNotContain("Expected XML matches.", rendered.ToHtmlString());
        });
    }

    private sealed class PreviewActivator : IComponentActivator
    {
        public XmlMapPreview? Preview { get; private set; }
        public IComponent CreateInstance(Type type)
        {
            var component = (IComponent)Activator.CreateInstance(type)!;
            if (component is XmlMapPreview preview) Preview = preview;
            return component;
        }
    }

    [Fact]
    public async Task UnifiedEditorAndChoices_ExposeAccessibleNavigationAndHonestConversionBoundary()
    {
        using var http = new HttpClient(new WorkspaceHandler()) { BaseAddress = new Uri("http://localhost/") };
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http))
            .AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var rendered = await renderer.RenderComponentAsync<XsltMapEditor>(ParameterView.FromDictionary(new Dictionary<string, object?>
            { ["Settings"] = XmlMapWorkspaceTests.XsltSettings() }));
            var html = rendered.ToHtmlString();
            Assert.Contains("Unified XML map editor", html);
            Assert.Contains("Inline XSLT remains authoritative and is not converted to native mapping JSON", html);
            Assert.Contains("XML map expected output", html);
            Assert.Contains("Load XML map synthetic input file", html);
            Assert.Contains("Load XML map expected output file", html);
            Assert.Contains("Prime XSLT mapping with source and target XSDs", html);
            Assert.Contains("Preview-only XSLT copy", html);
            Assert.Contains("named/recursive templates", html);
            Assert.Contains("64 nested template calls", html);
            Assert.Contains("not a process sandbox or a hard timeout", html);
            Assert.Contains("aria-label=\"Mapping views\"", html);
            Assert.Matches("aria-pressed=\"true\"[^>]*>Design</button>", html);
            Assert.Contains("aria-label=\"XSLT source view\"", html);
            Assert.Contains("aria-label=\"Test mapping view\"", html);
            var visual = await renderer.RenderComponentAsync<XmlMapEditor>(ParameterView.FromDictionary(new Dictionary<string, object?>
            { ["Module"] = "xml-mapping-render", ["Settings"] = new Dictionary<string, string> { ["mappingJson"] = XmlMappingTests.Json() } }));
            Assert.Contains("aria-label=\"Map representation\"", visual.ToHtmlString());
            Assert.Matches("aria-pressed=\"true\"[^>]*>Design</button>", visual.ToHtmlString());
            Assert.Contains("Generated XSLT is read-only", visual.ToHtmlString());
            Assert.Contains("XML mapping editor", visual.ToHtmlString());
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task XsltModuleSettings_UseIndependentEditorUnlessAnOwnedSettingIsExcluded(bool excludeSource)
    {
        using var http = new HttpClient(new WorkspaceHandler()) { BaseAddress = new Uri("http://localhost/") };
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http))
            .AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var descriptor = new ModuleViewModel("XSLT-RENDER", "XSLT", "Render", "Stylesheet", [
            new("xsltText", "XSLT text", "Source", false, "TextArea", "", []),
            new("parametersJson", "Parameters JSON", "Parameters", false, "TextArea", "{}", []),
            new("outputExtension", "Output extension", "Extension", false, "Text", ".xml", [])], [], [], []);
        var settings = XmlMapWorkspaceTests.XsltSettings();
        var original = JsonSerializer.Serialize(settings);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var rendered = await renderer.RenderComponentAsync<ModuleSettingsFields>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Descriptor"] = descriptor, ["Settings"] = settings,
                ["ExcludedKeys"] = excludeSource ? new[] { "xsltText" } : Array.Empty<string>()
            }));
            var html = rendered.ToHtmlString();
            if (excludeSource)
            {
                Assert.DoesNotContain("Unified XML map editor", html);
                Assert.DoesNotContain("XSLT text", html);
                Assert.Contains("Parameters JSON", html);
                Assert.Contains("Output extension", html);
            }
            else
            {
                Assert.Contains("Unified XML map editor", html);
                Assert.Contains("Inline XSLT remains authoritative", html);
            }
            Assert.Equal(original, JsonSerializer.Serialize(settings));
        });
    }

    private static FlowViewModel View(PipelineDefinition pipeline) => JsonSerializer.Deserialize<FlowViewModel>(JsonSerializer.Serialize(FlowMappings.MapFlow(pipeline), Options), Options)!;
    private static IEnumerable<object> Items(object? value) => ((IEnumerable)value!).Cast<object>();
    private static FieldInfo Field(object target, string name) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static PropertyInfo Property(object target, string name) => target.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
    private static object? Invoke(object target, string name, params object?[] args) => target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);
    private sealed class TestNavigation : NavigationManager
    {
        public TestNavigation() => Initialize("http://localhost/", "http://localhost/designer");
        protected override void NavigateToCore(string uri, bool forceLoad) => Uri = ToAbsoluteUri(uri).ToString();
    }
    private sealed class NoJs : Microsoft.JSInterop.IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => throw new NotSupportedException();
        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args) => throw new NotSupportedException();
    }
    private sealed class WorkspaceHandler : HttpMessageHandler
    {
        public PipelineDefinition? Saved { get; private set; }
        public TaskCompletionSource<bool>? Pause { get; set; }
        public TaskCompletionSource<bool> Entered { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Pause is not null)
            {
                await request.Content!.LoadIntoBufferAsync(cancellationToken);
                Entered.TrySetResult(true);
                await Pause.Task.WaitAsync(cancellationToken);
            }
            try
            {
                object result;
                if (request.RequestUri!.AbsolutePath.EndsWith("/maps/preview", StringComparison.Ordinal))
                    result = Service.Mapping.XmlMapWorkspacePreview.Evaluate((await request.Content!.ReadFromJsonAsync<XmlMapWorkspaceRequest>(cancellationToken))!, cancellationToken);
                else if (request.RequestUri.AbsolutePath.EndsWith("/xml-mapping/compile", StringComparison.Ordinal))
                    result = new XmlMappingCompiledResponse(new XmlMappingEngine((await request.Content!.ReadFromJsonAsync<XmlMappingCompileRequest>(cancellationToken))!.MappingJson).Xslt);
                else if (request.Method == HttpMethod.Post || request.Method == HttpMethod.Put)
                {
                    var text = await request.Content!.ReadAsStringAsync(cancellationToken);
                    Saved = request.Method == HttpMethod.Post ? FlowMappings.MapPipeline(JsonSerializer.Deserialize<CreateFlowRequest>(text, Options)!)
                        : FlowMappings.MapPipeline(JsonSerializer.Deserialize<UpdateFlowRequest>(text, Options)!);
                    result = FlowMappings.MapFlow(Saved);
                }
                else if (request.RequestUri.AbsolutePath is "/api/config-values/usages" or "/api/config-values/references") result = Array.Empty<string>();
                else throw new InvalidOperationException("Unexpected request: " + request.RequestUri);
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(result, result.GetType(), options: Options) };
            }
            catch (ArgumentException exception)
            {
                return new(HttpStatusCode.BadRequest) { Content = JsonContent.Create(new Microsoft.AspNetCore.Mvc.ProblemDetails { Detail = exception.Message }) };
            }
        }
    }
}
