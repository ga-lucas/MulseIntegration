using System.Collections;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Mulse.Modules.Mapping;
using Mulse.Ui.Components.Pages;
using Mulse.Ui.Components.Shared;
using Mulse.Ui.Models;
using Mulse.Ui.Services;
using Service.Models;

namespace Service.Tests;

public sealed class ParsedDataMappingUiTests
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };

    [Fact]
    public async Task ManualAndDiscoveredFields_ConnectPreviewAndReopenWithoutSavingSamples()
    {
        using var http = new HttpClient(new MappingHandler()) { BaseAddress = new Uri("http://localhost/") };
        var settings = new Dictionary<string, string> { ["mappingJson"] = "{}" };
        var editor = Editor(settings, new MulseApiClient(http));
        var scope = Property(editor, "CurrentScopeOwner").GetValue(editor)!;
        Invoke(editor, "UpdateInput", scope, "new-input", "New input", "Order.Id"); Invoke(editor, "AddInput");
        Invoke(editor, "UpdateInput", scope, "new-output", "New output", "InvoiceNumber"); Invoke(editor, "AddOutput");
        var beforeInspection = settings["mappingJson"];
        Field(editor, "_sample").SetValue(editor, "[{\"Order.Id\":\"sensitive-sample-only\",\"Amount\":12.5}]");
        await (Task)Invoke(editor, "InspectAsync")!;
        var map = (ParsedDataMapViewModel)Field(editor, "_map").GetValue(editor)!;
        Assert.Equal(beforeInspection, settings["mappingJson"]);
        Assert.DoesNotContain("/Amount", map.InputFields);
        Assert.Contains("/Amount", (IReadOnlyList<string>)Property(editor, "VisibleInputFields").GetValue(editor)!);
        Assert.Contains("/Order.Id", map.InputFields);
        Invoke(editor, "AddInputMapping", "/Order.Id"); Invoke(editor, "AssignOutput", "/InvoiceNumber");
        Invoke(editor, "Connect");
        Assert.Single(map.Fields);
        await (Task)Invoke(editor, "PreviewAsync")!;
        Assert.Contains("sensitive-sample-only", (string)Field(editor, "_preview").GetValue(editor)!);
        Assert.DoesNotContain("sensitive-sample-only", settings["mappingJson"]);
        Assert.Equal(ParsedDataMapping.Map(settings["mappingJson"], "[{\"Order.Id\":\"sensitive-sample-only\",\"Amount\":12.5}]", cancellationToken: TestContext.Current.CancellationToken), Field(editor, "_preview").GetValue(editor));
        var reopened = Editor(new(settings), new MulseApiClient(http));
        var restored = (ParsedDataMapViewModel)Field(reopened, "_map").GetValue(reopened)!;
        Assert.Equal("/Order.Id", Assert.Single(restored.Fields).SourcePath);
        Assert.Null(Field(reopened, "_parsed").GetValue(reopened));
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http))
            .AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var rendered = await renderer.RenderComponentAsync<ParsedDataMappingEditor>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Settings"] = settings }));
            var html = rendered.ToHtmlString();
            Assert.Contains("aria-label=\"Input fields\"", html);
            Assert.Contains("aria-label=\"Output fields\"", html);
            Assert.Contains("Connect fields", html);
            Assert.Contains("Discover input fields", html);
            Assert.Contains("Raw sample through source parser", html);
            Assert.Contains("aria-label=\"Parsed-data expected output\"", html);
            Assert.Contains("not a sandbox", html);
            Assert.Contains("not in a sandbox or contained worker", html);
            Assert.Contains("I trust and explicitly allow parser and transform plugins", html);
            Assert.Contains("does not prove production equivalence", html);
            Assert.Contains("aria-label=\"Map representation\"", html);
            Assert.Matches("aria-pressed=\"false\"[^>]*>Source</button>", html);
            Assert.Contains("aria-label=\"Get started with mapping\"", html);
            Assert.Contains("Set up inputs and examples", html);
            Assert.Contains("Discover from target sample", html);
            Assert.Contains("aria-label=\"Add tree paths\"", html);
            Assert.Contains("Add source path", html);
            Assert.Contains("Add target path", html);
            Assert.Contains("aria-label=\"Mapping JSON source view\"", html);
            Assert.Contains("aria-label=\"Test mapping view\"", html);
            Assert.Contains("aria-label=\"Load mapping JSON file\"", html);
        });
    }

    [Fact]
    public async Task SourceAndTargetSamples_AreTransientUntilAnExplicitConnection()
    {
        using var http = new HttpClient(new MappingHandler()) { BaseAddress = new Uri("http://localhost/") };
        var settings = new Dictionary<string, string> { ["mappingJson"] = "{ \"version\": 1 }", ["other"] = "retained" };
        using var editor = Editor(settings, new MulseApiClient(http));
        var original = settings["mappingJson"];
        Field(editor, "_sample").SetValue(editor, "{\"id\":42}");
        await (Task)Invoke(editor, "InspectAsync")!;
        Field(editor, "_targetSample").SetValue(editor, "{\"number\":0}");
        await (Task)Invoke(editor, "InspectTargetAsync")!;
        Assert.Equal(original, settings["mappingJson"]);
        Assert.Empty((IEnumerable)Field(editor, "_undo").GetValue(editor)!);
        Assert.Contains("/id", (IReadOnlyList<string>)Property(editor, "VisibleInputFields").GetValue(editor)!);
        Assert.Contains("/number", (IReadOnlyList<string>)Property(editor, "VisibleOutputFields").GetValue(editor)!);
        var map = (ParsedDataMapViewModel)Field(editor, "_map").GetValue(editor)!;
        Assert.Empty(map.InputFields);
        Assert.Empty(map.OutputFields);
        Invoke(editor, "SelectCanvasInput", "/id");
        Invoke(editor, "SelectCanvasOutput", "/number");
        Invoke(editor, "Connect");
        Assert.Equal("retained", settings["other"]);
        Assert.Empty(map.InputFields);
        Assert.Empty(map.OutputFields);
        Assert.Equal("[{\"number\":42}]", ParsedDataMapping.Map(settings["mappingJson"], "{\"id\":42}", cancellationToken: TestContext.Current.CancellationToken));
        using var reopened = Editor(new(settings), new MulseApiClient(http));
        Assert.DoesNotContain("/id", (IReadOnlyList<string>)Property(reopened, "VisibleInputFields").GetValue(reopened)!);
        Assert.DoesNotContain("/number", (IReadOnlyList<string>)Property(reopened, "VisibleOutputFields").GetValue(reopened)!);
        var restored = (ParsedDataMapViewModel)Field(reopened, "_map").GetValue(reopened)!;
        Assert.Equal("/id", Assert.Single(restored.Fields).SourcePath);
        Assert.Equal("/number", restored.Fields[0].TargetPath);
        Invoke(editor, "SetRecordPath", "/other");
        Assert.DoesNotContain("/id", (IReadOnlyList<string>)Property(editor, "VisibleInputFields").GetValue(editor)!);
        Assert.Null(Field(editor, "_parsed").GetValue(editor));
    }

    [Fact]
    public async Task DiscoveredPaths_CanBeAddedExplicitlyAndReopenedInTheirScope()
    {
        using var http = new HttpClient(new MappingHandler()) { BaseAddress = new Uri("http://localhost/") };
        var settings = new Dictionary<string, string> { ["mappingJson"] = "{}", ["other"] = "retained" };
        using var editor = Editor(settings, new MulseApiClient(http));
        Field(editor, "_sample").SetValue(editor, "{\"order\":{\"id\":42}}");
        await (Task)Invoke(editor, "InspectAsync")!;
        Assert.Equal("{}", settings["mappingJson"]);
        AddDiscovered(editor, true);
        var sourceDraft = settings["mappingJson"];
        Assert.Contains("/order/id", ((ParsedDataMapViewModel)Field(editor, "_map").GetValue(editor)!).InputFields);
        Assert.DoesNotContain("42", sourceDraft);
        Invoke(editor, "Undo");
        Assert.Equal("{}", settings["mappingJson"]);
        Invoke(editor, "Redo");
        Assert.Equal(sourceDraft, settings["mappingJson"]);
        Invoke(editor, "AddInputMapping", "/order");
        var map = (ParsedDataMapViewModel)Field(editor, "_map").GetValue(editor)!;
        var template = Assert.Single(map.Fields);
        template.Kind = "Object";
        template.TargetPath = "/result";
        Invoke(editor, "KindChanged", template);
        Invoke(editor, "OpenChildren", template);
        Field(editor, "_targetSample").SetValue(editor, "{\"number\":0}");
        await (Task)Invoke(editor, "InspectTargetAsync")!;
        Assert.Empty(template.OutputFields);
        AddDiscovered(editor, false);
        Assert.Contains("/number", template.OutputFields);
        var targetDraft = settings["mappingJson"];
        Invoke(editor, "Undo");
        Assert.Empty(Assert.Single(((ParsedDataMapViewModel)Field(editor, "_map").GetValue(editor)!).Fields).OutputFields);
        Invoke(editor, "Redo");
        Assert.Equal(targetDraft, settings["mappingJson"]);
        template = Assert.Single(((ParsedDataMapViewModel)Field(editor, "_map").GetValue(editor)!).Fields);
        Invoke(editor, "OpenChildren", template);
        Invoke(editor, "SelectCanvasInput", "/id");
        Invoke(editor, "SelectCanvasOutput", "/number");
        Invoke(editor, "Connect");
        Assert.Equal("[{\"result\":{\"number\":42}}]", ParsedDataMapping.Map(settings["mappingJson"], "{\"order\":{\"id\":42}}", cancellationToken: TestContext.Current.CancellationToken));
        using var reopened = Editor(new(settings), new MulseApiClient(http));
        var restored = (ParsedDataMapViewModel)Field(reopened, "_map").GetValue(reopened)!;
        Assert.Contains("/order/id", restored.InputFields);
        Assert.Contains("/number", Assert.Single(restored.Fields).OutputFields);
        Assert.Equal("retained", settings["other"]);
    }

    [Fact]
    public async Task DiscoveredPaths_RejectStaleScopeAndOverLimitWithoutPartialEdits()
    {
        using var http = new HttpClient(new MappingHandler()) { BaseAddress = new Uri("http://localhost/") };
        var settings = new Dictionary<string, string> { ["mappingJson"] = "{}" };
        using var editor = Editor(settings, new MulseApiClient(http));
        Field(editor, "_targetSample").SetValue(editor, "{\"number\":0}");
        await (Task)Invoke(editor, "InspectTargetAsync")!;
        var owner = editor.Settings;
        var snapshot = Field(editor, "_currentSnapshot").GetValue(editor)!;
        var scope = Property(editor, "CurrentScopeOwner").GetValue(editor)!;
        Invoke(editor, "AddInputMapping", "/order");
        var before = settings["mappingJson"];
        Invoke(editor, "AddDiscoveredPaths", false, owner, snapshot, scope, Property(editor, "TargetHints").GetValue(editor)!);
        Assert.Equal(before, settings["mappingJson"]);
        Assert.Contains("changed", Assert.IsType<string>(Field(editor, "_error").GetValue(editor)));
        var oldHints = new[] { "/old" };
        Field(editor, "_sourceHints").SetValue(editor, oldHints);
        snapshot = Field(editor, "_currentSnapshot").GetValue(editor)!;
        scope = Property(editor, "CurrentScopeOwner").GetValue(editor)!;
        Field(editor, "_sourceHints").SetValue(editor, new[] { "/new" });
        Invoke(editor, "AddDiscoveredPaths", true, owner, snapshot, scope, oldHints);
        Assert.Equal(before, settings["mappingJson"]);
        Assert.Contains("discovery results changed", Assert.IsType<string>(Field(editor, "_error").GetValue(editor)));
        var otherOwner = new Dictionary<string, string>(settings);
        editor.Settings = otherOwner;
        Invoke(editor, "OnParametersSet");
        Invoke(editor, "AddDiscoveredPaths", true, owner, snapshot, scope, oldHints);
        Assert.Equal(before, otherOwner["mappingJson"]);
        editor.Settings = settings;
        Invoke(editor, "OnParametersSet");
        Field(editor, "_sourceHints").SetValue(editor, Enumerable.Range(0, 257).Select(i => $"/f{i}").ToArray());
        AddDiscovered(editor, true);
        Assert.Equal(before, settings["mappingJson"]);
        Assert.Contains("256", Assert.IsType<string>(Field(editor, "_error").GetValue(editor)));
        Assert.Empty(((ParsedDataMapViewModel)Field(editor, "_map").GetValue(editor)!).InputFields);
        Field(editor, "_sourceHints").SetValue(editor, new[] { "/" + new string('x', 262_144) });
        AddDiscovered(editor, true);
        Assert.Equal(before, settings["mappingJson"]);
        Assert.Contains("262144", Assert.IsType<string>(Field(editor, "_error").GetValue(editor)));
        Assert.Empty(((ParsedDataMapViewModel)Field(editor, "_map").GetValue(editor)!).InputFields);
        var template = Assert.Single(((ParsedDataMapViewModel)Field(editor, "_map").GetValue(editor)!).Fields);
        template.Kind = "Object";
        Invoke(editor, "KindChanged", template);
        snapshot = Field(editor, "_currentSnapshot").GetValue(editor)!;
        scope = Property(editor, "CurrentScopeOwner").GetValue(editor)!;
        var hints = Property(editor, "TargetHints").GetValue(editor)!;
        before = settings["mappingJson"];
        Invoke(editor, "OpenChildren", template);
        Invoke(editor, "AddDiscoveredPaths", false, owner, snapshot, scope, hints);
        Assert.Equal(before, settings["mappingJson"]);
        Assert.Contains("scope or discovery results changed", Assert.IsType<string>(Field(editor, "_error").GetValue(editor)));
    }

    private static void AddDiscovered(ParsedDataMappingEditor editor, bool source)
        => Invoke(editor, "AddDiscoveredPaths", source, editor.Settings, Field(editor, "_currentSnapshot").GetValue(editor)!, Property(editor, "CurrentScopeOwner").GetValue(editor)!, source ? Field(editor, "_sourceHints").GetValue(editor)! : Property(editor, "TargetHints").GetValue(editor)!);

    [Fact]
    public async Task DiscoveredSampleHints_AppearOnRenderedCanvasWithoutEditingSource()
    {
        using var http = new HttpClient(new MappingHandler()) { BaseAddress = new Uri("http://localhost/") };
        var activator = new ParsedCanvasActivator();
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IComponentActivator>(activator)
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["mappingJson"] = "{}" };
            var rendered = await renderer.RenderComponentAsync<ParsedDataMappingEditor>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Settings"] = settings }));
            var editor = Assert.IsType<ParsedDataMappingEditor>(activator.Editor);
            Field(editor, "_sample").SetValue(editor, "{\"id\":42}");
            await (Task)Invoke(editor, "InspectAsync")!;
            Field(editor, "_targetSample").SetValue(editor, "{\"number\":0}");
            await (Task)Invoke(editor, "InspectTargetAsync")!;
            await editor.SetParametersAsync(ParameterView.Empty);
            var canvas = Assert.IsType<TreeMappingCanvas>(activator.Canvas);
            Assert.Contains("/id", canvas.InputPaths);
            Assert.Contains("/number", canvas.OutputPaths);
            var html = rendered.ToHtmlString();
            Assert.Contains(">Add discovered source paths to root</button>", html);
            Assert.Contains(">Add discovered target paths to this scope</button>", html);
            Assert.Equal("{}", settings["mappingJson"]);
            await canvas.InputSelected.InvokeAsync("/id");
            await canvas.OutputSelected.InvokeAsync("/number");
            await canvas.Connect.InvokeAsync();
            Assert.Equal("[{\"number\":42}]", ParsedDataMapping.Map(settings["mappingJson"], "{\"id\":42}", cancellationToken: TestContext.Current.CancellationToken));
        });
    }

    [Fact]
    public async Task SourceReplacement_ClearsHintsWhenRecordScopeChangesOrSourceIsInvalid()
    {
        using var http = new HttpClient(new MappingHandler()) { BaseAddress = new Uri("http://localhost/") };
        var settings = new Dictionary<string, string> { ["mappingJson"] = "{}" };
        using var editor = Editor(settings, new MulseApiClient(http));
        Field(editor, "_sample").SetValue(editor, "{\"old\":1}");
        await (Task)Invoke(editor, "InspectAsync")!;
        Assert.Contains("/old", (IReadOnlyList<string>)Property(editor, "VisibleInputFields").GetValue(editor)!);
        settings["mappingJson"] = "{\"recordPath\":\"/rows\"}";
        Invoke(editor, "OnParametersSet");
        Assert.DoesNotContain("/old", (IReadOnlyList<string>)Property(editor, "VisibleInputFields").GetValue(editor)!);
        Assert.Null(Field(editor, "_parsed").GetValue(editor));
        Field(editor, "_sample").SetValue(editor, "{\"rows\":{\"fresh\":1}}");
        await (Task)Invoke(editor, "InspectAsync")!;
        Assert.Contains("/fresh", (IReadOnlyList<string>)Property(editor, "VisibleInputFields").GetValue(editor)!);
        settings["mappingJson"] = "invalid";
        Invoke(editor, "OnParametersSet");
        Assert.DoesNotContain("/fresh", (IReadOnlyList<string>)Property(editor, "VisibleInputFields").GetValue(editor)!);
        Assert.Contains("Unable to load mapping", Assert.IsType<string>(Field(editor, "_error").GetValue(editor)));
        Assert.Equal("invalid", settings["mappingJson"]);
    }

    [Fact]
    public async Task TargetSampleHints_AreScopedAndClearedOnReplacement()
    {
        using var http = new HttpClient(new MappingHandler()) { BaseAddress = new Uri("http://localhost/") };
        var settings = new Dictionary<string, string> { ["mappingJson"] = "{}" };
        using var editor = Editor(settings, new MulseApiClient(http));
        Invoke(editor, "AddInputMapping", "/order");
        var map = (ParsedDataMapViewModel)Field(editor, "_map").GetValue(editor)!;
        var template = Assert.Single(map.Fields);
        template.Kind = "Object";
        Invoke(editor, "KindChanged", template);
        var original = settings["mappingJson"];
        Field(editor, "_targetSample").SetValue(editor, "{\"root\":1}");
        await (Task)Invoke(editor, "InspectTargetAsync")!;
        Invoke(editor, "OpenChildren", template);
        Assert.DoesNotContain("/root", (IReadOnlyList<string>)Property(editor, "VisibleOutputFields").GetValue(editor)!);
        Field(editor, "_targetSample").SetValue(editor, "{\"child\":1}");
        await (Task)Invoke(editor, "InspectTargetAsync")!;
        Assert.Contains("/child", (IReadOnlyList<string>)Property(editor, "VisibleOutputFields").GetValue(editor)!);
        Assert.Empty(template.OutputFields);
        Invoke(editor, "InvalidateTargetSample");
        Assert.DoesNotContain("/child", (IReadOnlyList<string>)Property(editor, "VisibleOutputFields").GetValue(editor)!);
        Invoke(editor, "LeaveScope");
        Assert.Contains("/root", (IReadOnlyList<string>)Property(editor, "VisibleOutputFields").GetValue(editor)!);
        Assert.Equal(original, settings["mappingJson"]);
        Property(editor, "Settings").SetValue(editor, new Dictionary<string, string>(settings));
        Invoke(editor, "OnParametersSet");
        Assert.DoesNotContain("/root", (IReadOnlyList<string>)Property(editor, "VisibleOutputFields").GetValue(editor)!);
    }

    [Fact]
    public async Task TrustedPluginAcknowledgment_IsTransientAndSentForBothOperations()
    {
        var handler = new MappingHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var settings = new Dictionary<string, string> { ["mappingJson"] = ParsedDataMappingTests.MapJson(new ParsedDataFieldMap { SourcePath = "/id", TargetPath = "/id" }) };
        var editor = Editor(settings, new MulseApiClient(http));
        Property(editor, "Sources").SetValue(editor, new[] { new ParsedMappingSourceViewModel("source", "json-parse", []) });
        Field(editor, "_sampleMode").SetValue(editor, "Source");
        Field(editor, "_sampleSource").SetValue(editor, "source");
        Field(editor, "_sample").SetValue(editor, "{\"id\":1}");
        await (Task)Invoke(editor, "InspectAsync")!;
        Assert.False(handler.LastInspect!.AllowTrustedPlugins);
        Assert.Equal("json-parse", handler.LastInspect.ParserModule);
        await (Task)Invoke(editor, "PreviewAsync")!;
        Assert.False(handler.LastPreview!.AllowTrustedPlugins);
        Field(editor, "_allowTrustedPlugins").SetValue(editor, true);
        Invoke(editor, "TrustedPluginsChanged");
        Assert.Null(Field(editor, "_preview").GetValue(editor));
        await (Task)Invoke(editor, "InspectAsync")!;
        Assert.True(handler.LastInspect!.AllowTrustedPlugins);
        await (Task)Invoke(editor, "PreviewAsync")!;
        Assert.True(handler.LastPreview!.AllowTrustedPlugins);
        Assert.DoesNotContain("allowTrustedPlugins", settings["mappingJson"], StringComparison.OrdinalIgnoreCase);
        var reopened = Editor(new(settings), new MulseApiClient(http));
        Assert.False((bool)Field(reopened, "_allowTrustedPlugins").GetValue(reopened)!);
        Property(editor, "Settings").SetValue(editor, new Dictionary<string, string>(settings));
        Invoke(editor, "OnParametersSet");
        Assert.False((bool)Field(editor, "_allowTrustedPlugins").GetValue(editor)!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpstreamInspection_SendsOrderedStagesAndRejectsLateChanges(bool fail)
    {
        var handler = new MappingHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        using var editor = Editor(new() { ["mappingJson"] = "{}", ["sourceId"] = "source" }, new MulseApiClient(http));
        Property(editor, "Sources").SetValue(editor, new[] { new ParsedMappingSourceViewModel("source", "json-parse", []) });
        var settings = new Dictionary<string, string> { ["mappingJson"] = "{}" };
        Property(editor, "UpstreamSteps").SetValue(editor, new[] { new ParsedDataUpstreamStepViewModel("parsed-data-map-augment", settings, "first") });
        Field(editor, "_sampleMode").SetValue(editor, "Upstream");
        Field(editor, "_sampleSource").SetValue(editor, "source");
        Field(editor, "_sample").SetValue(editor, "{\"id\":1}");
        Field(editor, "_allowTrustedPlugins").SetValue(editor, true);
        await (Task)Invoke(editor, "InspectAsync")!;
        Assert.Equal("source", handler.LastInspect!.Upstream!.SourceId);
        Assert.Equal("first", Assert.Single(handler.LastInspect.Upstream.Steps).Id);
        Assert.True(handler.LastInspect.AllowTrustedPlugins);

        using var delayed = new DelayedHandler();
        using var delayedHttp = new HttpClient(delayed) { BaseAddress = new Uri("http://localhost/") };
        Property(editor, "ApiClient").SetValue(editor, new MulseApiClient(delayedHttp));
        var pending = (Task)Invoke(editor, "InspectAsync")!;
        settings["mappingJson"] = "{ }";
        delayed.Completion.SetResult(fail
            ? new(HttpStatusCode.BadRequest) { Content = new StringContent("old stage failure") }
            : new(HttpStatusCode.OK) { Content = JsonContent.Create(ParsedDataMapping.Inspect("{\"stale\":1}", "Json", "", TestContext.Current.CancellationToken)) });
        await pending.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Null(Field(editor, "_parsed").GetValue(editor));
        Assert.Null(Field(editor, "_error").GetValue(editor));
        Assert.Contains("changed", (string)Field(editor, "_notice").GetValue(editor)!);
    }

    [Fact]
    public async Task MappingJsonFile_RequiresReviewPreservesDraftAndSupportsUndo()
    {
        using var http = new HttpClient(new MappingHandler()) { BaseAddress = new Uri("http://localhost/") };
        var settings = new Dictionary<string, string> { ["mappingJson"] = "{}" };
        var editor = Editor(settings, new MulseApiClient(http));
        const string json = "{\"fields\":[{\"sourcePath\":\"/id\",\"targetPath\":\"/number\"}]}";
        await (Task)Invoke(editor, "ReadMappingFileAsync", FileArgs(System.Text.Encoding.UTF8.GetBytes(json)))!;
        Assert.Equal("{}", settings["mappingJson"]);
        var inputs = (PendingMappingInputs)Field(editor, "_localInputs").GetValue(editor)!;
        Assert.Equal(json, Assert.Single(inputs.Entries).Text);
        await (Task)Invoke(editor, "ReadMappingFileAsync", FileArgs(System.Text.Encoding.UTF8.GetBytes("{}")))!;
        Assert.Equal(json, Assert.Single(inputs.Entries).Text);
        Assert.Contains("Apply or discard", (string)Field(editor, "_error").GetValue(editor)!);
        Invoke(editor, "ReviewRawJson");
        Invoke(editor, "ConfirmChange");
        Assert.Equal(json, settings["mappingJson"]);
        Assert.False(inputs.HasEntries);
        Assert.Equal("/number", Assert.Single(ParsedDataMapping.ReadMap(settings["mappingJson"]).Fields).TargetPath);
        Invoke(editor, "Undo");
        Assert.Equal("{}", settings["mappingJson"]);
        Invoke(editor, "Redo");
        Assert.Equal(json, settings["mappingJson"]);
    }

    [Fact]
    public async Task MappingJsonFile_RejectsInvalidEncodingAndOversizedInputWithoutChangingMap()
    {
        using var http = new HttpClient(new MappingHandler()) { BaseAddress = new Uri("http://localhost/") };
        var settings = new Dictionary<string, string> { ["mappingJson"] = "{}" };
        var editor = Editor(settings, new MulseApiClient(http));
        await (Task)Invoke(editor, "ReadMappingFileAsync", FileArgs([0xff]))!;
        Assert.Contains("Unable to load mapping JSON", (string)Field(editor, "_error").GetValue(editor)!);
        await (Task)Invoke(editor, "ReadMappingFileAsync", FileArgs(new byte[1_048_577]))!;
        Assert.Contains("Unable to load mapping JSON", (string)Field(editor, "_error").GetValue(editor)!);
        await (Task)Invoke(editor, "ReadMappingFileAsync", FileArgs(System.Text.Encoding.UTF8.GetBytes(new string(' ', 262_145))))!;
        Assert.Contains("262144", (string)Field(editor, "_error").GetValue(editor)!);
        Assert.Equal("{}", settings["mappingJson"]);
        Assert.False(((PendingMappingInputs)Field(editor, "_localInputs").GetValue(editor)!).HasEntries);
    }

    [Theory]
    [InlineData("{\"version\":1,\"Version\":1}")]
    [InlineData("{\"fields\":[{\"sourcePath\":\"/a\",\"SourcePath\":\"/b\"}]}")]
    [InlineData("{\"fields\":[{\"conditions\":[{\"operator\":\"Exists\",\"Operator\":\"Missing\"}]}]}")]
    [InlineData("{\"fields\":[{\"transformChain\":[{\"inputs\":[{\"kind\":\"Field\",\"Kind\":\"Constant\"}]}]}]}")]
    [InlineData("{\"fields\":[{\"transformSettings\":{\"Key\":\"a\",\"key\":\"b\"}}]}")]
    public async Task DuplicateProperties_AreReadOnlyAndCanBeRepairedAfterReview(string json)
    {
        using var http = new HttpClient(new MappingHandler()) { BaseAddress = new Uri("http://localhost/") };
        var settings = new Dictionary<string, string> { ["mappingJson"] = json };
        using var editor = Editor(settings, new MulseApiClient(http));
        Assert.True((bool)Field(editor, "_loadFailed").GetValue(editor)!);
        Assert.Contains("duplicate property", Assert.IsType<string>(Field(editor, "_error").GetValue(editor)));
        Assert.Equal(json, settings["mappingJson"]);
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http))
            .AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var rendered = await renderer.RenderComponentAsync<ParsedDataMappingEditor>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Settings"] = settings }));
            var html = rendered.ToHtmlString();
            Assert.Contains("<fieldset disabled", html);
            Assert.Contains("graphical editor is unavailable", html);
            Assert.Contains("aria-label=\"Parsed-data mapping JSON\"", html);
        });
        const string repaired = "{\"fields\":[{\"sourcePath\":\"/id\",\"targetPath\":\"/number\"}]}";
        Invoke(editor, "RequestJsonChange", new ChangeEventArgs { Value = repaired });
        Assert.Equal(json, settings["mappingJson"]);
        Invoke(editor, "ConfirmChange");
        Assert.Equal(repaired, settings["mappingJson"]);
        Assert.False((bool)Field(editor, "_loadFailed").GetValue(editor)!);
        Assert.Equal("[{\"number\":42}]", ParsedDataMapping.Map(settings["mappingJson"], "{\"id\":42}", cancellationToken: TestContext.Current.CancellationToken));
        using var reopened = Editor(new(settings), new MulseApiClient(http));
        Assert.False((bool)Field(reopened, "_loadFailed").GetValue(reopened)!);
    }

    [Fact]
    public void DuplicateNamesInsideConstantJsonString_AreNotTreatedAsMappingProperties()
    {
        using var http = new HttpClient(new MappingHandler()) { BaseAddress = new Uri("http://localhost/") };
        const string constant = "{\"key\":1,\"key\":2}";
        var json = JsonSerializer.Serialize(new { fields = new[] { new { kind = "Constant", targetPath = "/value", constantJson = constant } } });
        var settings = new Dictionary<string, string> { ["mappingJson"] = json };
        using var editor = Editor(settings, new MulseApiClient(http));
        Assert.False((bool)Field(editor, "_loadFailed").GetValue(editor)!);
        Invoke(editor, "AddInputMapping", "/id");
        using var reopened = Editor(new(settings), new MulseApiClient(http));
        Assert.Equal(constant, ((ParsedDataMapViewModel)Field(reopened, "_map").GetValue(reopened)!).Fields[0].ConstantJson);
    }

    [Fact]
    public void MappingHistory_RestoresAbsentAndMalformedDefinitionsWithoutChangingOtherSettings()
    {
        using var http = new HttpClient(new MappingHandler()) { BaseAddress = new Uri("http://localhost/") };
        var settings = new Dictionary<string, string> { ["sourceId"] = "original" };
        var editor = Editor(settings, new MulseApiClient(http));
        Invoke(editor, "AddInputMapping", "/id");
        var edited = settings["mappingJson"];
        Field(editor, "_preview").SetValue(editor, "old result");
        Invoke(editor, "Undo");
        Assert.False(settings.ContainsKey("mappingJson"));
        Assert.Null(Field(editor, "_preview").GetValue(editor));
        Assert.Equal("original", settings["sourceId"]);
        Invoke(editor, "Redo");
        Assert.Equal(edited, settings["mappingJson"]);
        Invoke(editor, "ReplaceJson", new ChangeEventArgs { Value = "{invalid" });
        Assert.True((bool)Field(editor, "_loadFailed").GetValue(editor)!);
        Invoke(editor, "Undo");
        Assert.Equal(edited, settings["mappingJson"]);
        Assert.False((bool)Field(editor, "_loadFailed").GetValue(editor)!);
        Invoke(editor, "Redo");
        Assert.Equal("{invalid", settings["mappingJson"]);
        Invoke(editor, "Undo");
        Invoke(editor, "AddInputMapping", "/second");
        Assert.Empty((IEnumerable)Field(editor, "_redo").GetValue(editor)!);
    }

    [Fact]
    public void ParsedDrafts_AreOwnerScopedAndRawReplacementRequiresReview()
    {
        using var http = new HttpClient(new MappingHandler()) { BaseAddress = new Uri("http://localhost/") };
        var first = new Dictionary<string, string> { ["mappingJson"] = "{}" };
        var editor = Editor(first, new MulseApiClient(http));
        var inputs = new PendingMappingInputs();
        editor.SharedInputs = inputs;
        Invoke(editor, "AddInputMapping", "/id");
        var map = (ParsedDataMapViewModel)Field(editor, "_map").GetValue(editor)!;
        var field = Assert.Single(map.Fields);
        var before = first["mappingJson"];
        Invoke(editor, "UpdateInput", field, "source", "Input path", "/unfinished");
        Assert.Equal(before, first["mappingJson"]);
        var owner = Field(editor, "_rawOwner").GetValue(editor)!;
        Invoke(editor, "UpdateInput", owner, "json", "Parsed JSON", "{invalid");
        Invoke(editor, "RequestJsonChange", new ChangeEventArgs { Value = "{invalid" });
        Assert.Equal(before, first["mappingJson"]);
        Invoke(editor, "CancelChange");
        Assert.Equal(2, inputs.Entries.Count);
        Invoke(editor, "RequestJsonChange", new ChangeEventArgs { Value = "{invalid" });
        Invoke(editor, "ConfirmChange");
        Assert.Equal("{invalid", first["mappingJson"]);
        Assert.Single(inputs.Entries);
        Invoke(editor, "Undo");
        Assert.Equal(before, first["mappingJson"]);
        var second = new Dictionary<string, string> { ["mappingJson"] = before };
        editor.Settings = second;
        Invoke(editor, "OnParametersSet");
        var secondField = Assert.Single(((ParsedDataMapViewModel)Field(editor, "_map").GetValue(editor)!).Fields);
        Assert.Equal("/id", Invoke(editor, "InputText", secondField, "source", secondField.SourcePath));
        Assert.Equal("/unfinished", Assert.Single(inputs.Entries).Text);
    }

    [Fact]
    public async Task ParsedWorkspace_AncestorRevisionAndWorkspaceReplacementClearOwnerHistory()
    {
        using var http = new HttpClient(new MappingHandler()) { BaseAddress = new Uri("http://localhost/") };
        using var editor = Editor(new Dictionary<string, string> { ["mappingJson"] = "{}" }, new MulseApiClient(http));
        var workspace = new MappingWorkspaceSession();
        workspace.BeginDraft("orders");
        editor.MappingWorkspace = workspace;
        editor.ParentOwnerScope = workspace.Root;
        Invoke(editor, "OnParametersSet");
        Invoke(editor, "AddInputMapping", "/id");
        var edited = editor.Settings["mappingJson"];
        var oldMap = Field(editor, "_map").GetValue(editor);
        Assert.Single((IList)Field(editor, "_undo").GetValue(editor)!);
        Field(editor, "_sample").SetValue(editor, "{\"id\":1}");
        await (Task)Invoke(editor, "InspectAsync")!;
        await (Task)Invoke(editor, "PreviewAsync")!;
        Assert.NotNull(Field(editor, "_preview").GetValue(editor));
        var field = Assert.Single(((ParsedDataMapViewModel)oldMap!).Fields);
        Invoke(editor, "RequestRemove", field);
        workspace.RecordMutation(workspace.Root.Identity);
        Invoke(editor, "ConfirmChange");
        Assert.Equal(edited, editor.Settings["mappingJson"]);
        Assert.Contains("owner or source changed", Assert.IsType<string>(Field(editor, "_error").GetValue(editor)));
        Invoke(editor, "Undo");
        Assert.Equal(edited, editor.Settings["mappingJson"]);
        Invoke(editor, "AddInputMapping", "/stale");
        Assert.Equal(edited, editor.Settings["mappingJson"]);
        Assert.Contains("owner or source changed", Assert.IsType<string>(Field(editor, "_error").GetValue(editor)));
        Invoke(editor, "OnParametersSet");
        Assert.Equal(edited, editor.Settings["mappingJson"]);
        Assert.NotSame(oldMap, Field(editor, "_map").GetValue(editor));
        Assert.Single(((ParsedDataMapViewModel)Field(editor, "_map").GetValue(editor)!).Fields);
        Assert.Empty((IList)Field(editor, "_undo").GetValue(editor)!);
        Assert.Null(Field(editor, "_parsed").GetValue(editor));
        Assert.Null(Field(editor, "_preview").GetValue(editor));

        Invoke(editor, "AddInputMapping", "/other");
        Assert.Single((IList)Field(editor, "_undo").GetValue(editor)!);
        var replacement = new MappingWorkspaceSession();
        replacement.BeginDraft("orders");
        editor.MappingWorkspace = replacement;
        editor.ParentOwnerScope = replacement.Root;
        Invoke(editor, "OnParametersSet");
        Assert.Empty((IList)Field(editor, "_undo").GetValue(editor)!);
        var scope = Assert.IsType<MappingOwnerScope>(Field(editor, "_workspaceScope").GetValue(editor));
        Assert.Equal(replacement.DraftId, scope.Identity.DraftId);
    }

    [Fact]
    public async Task ParsedWorkspace_RestoresScopedArtifactsAndInvalidatesSourceChanges()
    {
        using var http = new HttpClient(new MappingHandler()) { BaseAddress = new Uri("http://localhost/") };
        var first = new Dictionary<string, string> { ["mappingJson"] = "{}" };
        var second = new Dictionary<string, string> { ["mappingJson"] = "{}" };
        using var editor = Editor(first, new MulseApiClient(http));
        var workspace = new MappingWorkspaceSession();
        workspace.BeginDraft("orders");
        Property(editor, "MappingWorkspace").SetValue(editor, workspace);
        Property(editor, "ParentOwnerScope").SetValue(editor, workspace.Root);
        Invoke(editor, "OnParametersSet");
        Invoke(editor, "AddInputMapping", "/id");

        Field(editor, "_sample").SetValue(editor, "{\"id\":1}");
        await (Task)Invoke(editor, "InspectAsync")!;
        Field(editor, "_targetSample").SetValue(editor, "{\"result\":1}");
        await (Task)Invoke(editor, "InspectTargetAsync")!;
        await (Task)Invoke(editor, "PreviewAsync")!;

        var firstScope = Assert.IsType<MappingOwnerScope>(Field(editor, "_workspaceScope").GetValue(editor));
        Assert.Contains(workspace.GetCapabilities(firstScope.Identity), capability => capability.Operation == "Preview" && capability.Status == MappingCapabilityStatus.Editable);
        Assert.Contains(workspace.GetArtifacts(firstScope.Identity), artifact => artifact.Id == "parsed-source-structure" && artifact.Provenance == MappingArtifactProvenance.RuntimeStructure);
        Assert.Contains(workspace.GetArtifacts(firstScope.Identity), artifact => artifact.Id.StartsWith("parsed-target-structure-", StringComparison.Ordinal) && artifact.End == MappingArtifactEnd.Target);
        var preview = Field(editor, "_preview").GetValue(editor);
        Assert.True(preview is not null, $"Preview was not retained: {Field(editor, "_error").GetValue(editor)}");

        Property(editor, "Settings").SetValue(editor, second);
        Invoke(editor, "OnParametersSet");
        Assert.Null(Field(editor, "_parsed").GetValue(editor));
        Assert.DoesNotContain("/id", (IReadOnlyList<string>)Property(editor, "VisibleInputFields").GetValue(editor)!);
        Assert.DoesNotContain("/result", (IReadOnlyList<string>)Property(editor, "VisibleOutputFields").GetValue(editor)!);

        Property(editor, "Settings").SetValue(editor, first);
        Invoke(editor, "OnParametersSet");
        Assert.Equal("{\"id\":1}", Field(editor, "_sample").GetValue(editor));
        Assert.Contains("/id", (IReadOnlyList<string>)Property(editor, "VisibleInputFields").GetValue(editor)!);
        Assert.Contains("/result", (IReadOnlyList<string>)Property(editor, "VisibleOutputFields").GetValue(editor)!);
        Assert.Equal(preview, Field(editor, "_preview").GetValue(editor));
        Invoke(editor, "AddConstant");
        Assert.Null(Field(editor, "_preview").GetValue(editor));

        first["sourceId"] = "changed";
        Invoke(editor, "OnParametersSet");
        Assert.Null(Field(editor, "_parsed").GetValue(editor));
        Assert.DoesNotContain("/id", (IReadOnlyList<string>)Property(editor, "VisibleInputFields").GetValue(editor)!);
        Assert.Contains("changed", Assert.IsType<string>(Field(editor, "_notice").GetValue(editor)));

        first["mappingJson"] = "invalid";
        Invoke(editor, "OnParametersSet");
        Assert.True((bool)Field(editor, "_loadFailed").GetValue(editor)!);
        Assert.Contains("Unable to load mapping", Assert.IsType<string>(Field(editor, "_error").GetValue(editor)));
    }

    [Fact]
    public async Task ParsedTransformPathDraft_IsPreservedOnRemovalReviewAndCommit()
    {
        var inputs = new PendingMappingInputs();
        var input = new ParsedDataTransformInputViewModel { SourcePath = "/old" };
        var transform = new ParsedMappingTransformEditor { Inputs = [input], SharedInputs = inputs };
        Invoke(transform, "RequestRemoveInput", input);
        Invoke(transform, "UpdateInput", input, "/new");
        await (Task)Invoke(transform, "ConfirmRemoveInputAsync")!;
        Assert.Single(transform.Inputs);
        Assert.Contains("changed", (string)Field(transform, "_error").GetValue(transform)!);
        Assert.Equal("/old", input.SourcePath);
        await (Task)Invoke(transform, "SetInputAsync", input, "/new")!;
        Assert.Equal("/new", input.SourcePath);
        Assert.False(inputs.HasEntries);
    }

    [Fact]
    public void NestedScopeNavigation_ProjectsHintsWithoutEditingOrAddingHistory()
    {
        using var http = new HttpClient(new MappingHandler()) { BaseAddress = new Uri("http://localhost/") };
        var original = """{"inputFields":["/orders/0/id","/orders/0/lines/0/sku"],"fields":[{"kind":"Array","sourcePath":"/orders","targetPath":"/items","fields":[{"kind":"Array","sourcePath":"/lines","targetPath":"/lines","fields":[]}]}]}""";
        var settings = new Dictionary<string, string> { ["mappingJson"] = original };
        var editor = Editor(settings, new MulseApiClient(http));
        var map = (ParsedDataMapViewModel)Field(editor, "_map").GetValue(editor)!;
        var orders = Assert.Single(map.Fields);
        var lines = Assert.Single(orders.Fields);
        Invoke(editor, "OpenChildren", orders);
        var hints = (IReadOnlyList<string>)Property(editor, "VisibleInputFields").GetValue(editor)!;
        Assert.Contains("/id", hints);
        Assert.Contains("/lines/0/sku", hints);
        Assert.Empty(orders.InputFields);
        Invoke(editor, "OpenChildren", lines);
        Assert.Contains("/sku", (IReadOnlyList<string>)Property(editor, "VisibleInputFields").GetValue(editor)!);
        Assert.Empty(lines.InputFields);
        Assert.Equal(original, settings["mappingJson"]);
        Assert.Empty((IEnumerable)Field(editor, "_undo").GetValue(editor)!);
        Invoke(editor, "LeaveScope");
        Invoke(editor, "LeaveScope");
        Assert.Equal(original, settings["mappingJson"]);
        Invoke(editor, "Undo");
        Assert.Equal(original, settings["mappingJson"]);
        Invoke(editor, "OpenChildren", orders);
        Invoke(editor, "AddInputMapping", "/id");
        Assert.NotEqual(original, settings["mappingJson"]);
        Invoke(editor, "Undo");
        Assert.Equal(original, settings["mappingJson"]);
    }

    [Theory]
    [InlineData("Current", "/lines")]
    [InlineData("Parent", "/rootlines")]
    [InlineData("Root", "/rootlines")]
    public void NestedScopeNavigation_ProjectsCurrentParentAndRootInputs(string scope, string path)
    {
        using var http = new HttpClient(new MappingHandler()) { BaseAddress = new Uri("http://localhost/") };
        var child = new ParsedDataFieldViewModel { Kind = "Array", SourceScope = scope, SourcePath = path, TargetPath = "/lines", InputFields = ["/manual"] };
        var map = new ParsedDataMapViewModel
        {
            InputFields = ["/orders/0/lines/0/sku", "/orders/0/a~1b", "/rootlines/0/sku"],
            Fields = [new ParsedDataFieldViewModel { Kind = "Array", SourcePath = "/orders", TargetPath = "/orders", Fields = [child] }]
        };
        var original = JsonSerializer.Serialize(map, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var settings = new Dictionary<string, string> { ["mappingJson"] = original };
        var editor = Editor(settings, new MulseApiClient(http));
        var loaded = (ParsedDataMapViewModel)Field(editor, "_map").GetValue(editor)!;
        Invoke(editor, "OpenChildren", loaded.Fields[0]);
        Assert.Contains("/a~1b", (IReadOnlyList<string>)Property(editor, "VisibleInputFields").GetValue(editor)!);
        Invoke(editor, "OpenChildren", loaded.Fields[0].Fields[0]);
        var visible = (IReadOnlyList<string>)Property(editor, "VisibleInputFields").GetValue(editor)!;
        Assert.Contains("/sku", visible);
        Assert.Contains("/manual", visible);
        Assert.Equal(original, settings["mappingJson"]);
    }

    [Fact]
    public void NestedScopeNavigation_DoesNotTruncateCombinedSavedAndProjectedHints()
    {
        using var http = new HttpClient(new MappingHandler()) { BaseAddress = new Uri("http://localhost/") };
        var map = new ParsedDataMapViewModel
        {
            InputFields = Enumerable.Range(0, 256).Select(index => $"/orders/0/id{index}").ToList(),
            Fields = [new ParsedDataFieldViewModel
            {
                Kind = "Array", SourcePath = "/orders", TargetPath = "/orders",
                InputFields = Enumerable.Range(0, 256).Select(index => $"/manual{index}").ToList()
            }]
        };
        var original = JsonSerializer.Serialize(map, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var settings = new Dictionary<string, string> { ["mappingJson"] = original };
        var editor = Editor(settings, new MulseApiClient(http));
        var loaded = (ParsedDataMapViewModel)Field(editor, "_map").GetValue(editor)!;
        Invoke(editor, "OpenChildren", loaded.Fields[0]);
        var visible = (IReadOnlyList<string>)Property(editor, "VisibleInputFields").GetValue(editor)!;
        Assert.Equal(512, visible.Count);
        Assert.Contains("/id255", visible);
        Assert.Contains("/manual255", visible);
        Assert.Equal(original, settings["mappingJson"]);
    }

    [Theory]
    [InlineData("SelectMapping")]
    [InlineData("SelectCanvasInput")]
    [InlineData("SelectCanvasOutput")]
    public void ChangingSelection_CancelsReviewedRemoval(string selectionMethod)
    {
        using var http = new HttpClient(new MappingHandler()) { BaseAddress = new Uri("http://localhost/") };
        var editor = Editor(new Dictionary<string, string> { ["mappingJson"] = "{}" }, new MulseApiClient(http));
        Invoke(editor, "AddInputMapping", "/first");
        Invoke(editor, "AddInputMapping", "/second");
        var map = (ParsedDataMapViewModel)Field(editor, "_map").GetValue(editor)!;
        Invoke(editor, "SelectMapping", map.Fields[0]);
        Invoke(editor, "RequestRemoveSelected");
        Assert.NotNull(Field(editor, "_pendingChange").GetValue(editor));
        Invoke(editor, selectionMethod, selectionMethod == "SelectMapping" ? map.Fields[1] : "/other");
        Invoke(editor, "ConfirmChange");
        Assert.Equal(2, map.Fields.Count);
    }

    [Fact]
    public void MappingRemoval_RequiresConfirmationAndCanBeUndone()
    {
        using var http = new HttpClient(new MappingHandler()) { BaseAddress = new Uri("http://localhost/") };
        var settings = new Dictionary<string, string> { ["mappingJson"] = "{}" };
        var editor = Editor(settings, new MulseApiClient(http));
        Invoke(editor, "AddInputMapping", "/id");
        var map = (ParsedDataMapViewModel)Field(editor, "_map").GetValue(editor)!;
        var field = Assert.Single(map.Fields);
        var before = settings["mappingJson"];
        Action remove = () => Invoke(editor, "Remove", field);
        Invoke(editor, "RequestChange", "Remove?", remove);
        Assert.Single(map.Fields);
        Invoke(editor, "CancelChange");
        Invoke(editor, "ConfirmChange");
        Assert.Single(map.Fields);
        Invoke(editor, "RequestChange", "Remove?", remove);
        Invoke(editor, "ConfirmChange");
        Assert.Empty(map.Fields);
        Invoke(editor, "Undo");
        Assert.Equal(before, settings["mappingJson"]);
    }

    [Fact]
    public void MappingHistory_ResetsForDifferentOwnerWithIdenticalDefinition()
    {
        using var http = new HttpClient(new MappingHandler()) { BaseAddress = new Uri("http://localhost/") };
        var first = new Dictionary<string, string> { ["mappingJson"] = "{}" };
        var editor = Editor(first, new MulseApiClient(http));
        Invoke(editor, "AddInputMapping", "/id");
        var edited = first["mappingJson"];
        var second = new Dictionary<string, string> { ["mappingJson"] = edited };
        Field(editor, "_parsed").SetValue(editor, "old owner sample");
        Field(editor, "_sample").SetValue(editor, "old sample text");
        Field(editor, "_targetSample").SetValue(editor, "old target sample");
        Field(editor, "_expected").SetValue(editor, "old expected output");
        Field(editor, "_binary").SetValue(editor, "old binary sample");
        Property(editor, "Settings").SetValue(editor, second);
        Invoke(editor, "OnParametersSet");
        Invoke(editor, "Undo");
        Assert.Equal(edited, second["mappingJson"]);
        Assert.Null(Field(editor, "_parsed").GetValue(editor));
        Assert.Equal("", Field(editor, "_sample").GetValue(editor));
        Assert.Equal("", Field(editor, "_targetSample").GetValue(editor));
        Assert.Equal("", Field(editor, "_expected").GetValue(editor));
        Assert.Null(Field(editor, "_binary").GetValue(editor));
        Assert.Empty((IEnumerable)Field(editor, "_undo").GetValue(editor)!);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TargetDiscovery_DiscardsLateResultAfterOwnerSwitchOrDisposal(bool switchOwner)
    {
        using var handler = new DelayedHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var first = new Dictionary<string, string> { ["mappingJson"] = "{}" };
        var editor = Editor(first, new MulseApiClient(http));
        Field(editor, "_targetSample").SetValue(editor, "{\"invoice\":1}");
        var pending = (Task)Invoke(editor, "InspectTargetAsync")!;
        var second = new Dictionary<string, string> { ["mappingJson"] = "{}" };
        if (switchOwner)
        {
            Property(editor, "Settings").SetValue(editor, second);
            Invoke(editor, "OnParametersSet");
        }
        else editor.Dispose();
        handler.Completion.SetResult(new(HttpStatusCode.OK) { Content = JsonContent.Create(ParsedDataMapping.Inspect("{\"invoice\":1}", "Json", "", TestContext.Current.CancellationToken)) });
        await pending.WaitAsync(TestContext.Current.CancellationToken);
        var map = (ParsedDataMapViewModel)Field(editor, "_map").GetValue(editor)!;
        Assert.Empty(map.OutputFields);
        Assert.Equal("{}", first["mappingJson"]);
        Assert.Equal("{}", second["mappingJson"]);
        Assert.Null(Field(editor, "_error").GetValue(editor));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SupersededTargetDiscovery_CannotUnlockOrModifyNewerWork(bool switchOwner)
    {
        using var handler = new TwoInspectionHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var firstOwner = new Dictionary<string, string> { ["mappingJson"] = "{}" };
        using var editor = Editor(firstOwner, new MulseApiClient(http));
        Field(editor, "_targetSample").SetValue(editor, "{\"old\":1}");
        var first = (Task)Invoke(editor, "InspectTargetAsync")!;
        await handler.Entered[0].Task.WaitAsync(TestContext.Current.CancellationToken);
        var currentOwner = firstOwner;
        if (switchOwner)
        {
            currentOwner = new Dictionary<string, string>(firstOwner);
            Property(editor, "Settings").SetValue(editor, currentOwner);
            Invoke(editor, "OnParametersSet");
            Assert.False((bool)Field(editor, "_busy").GetValue(editor)!);
        }
        if (switchOwner) Field(editor, "_targetSample").SetValue(editor, "{\"new\":1}");
        var second = (Task)Invoke(editor, "InspectTargetAsync")!;
        await handler.Entered[1].Task.WaitAsync(TestContext.Current.CancellationToken);
        handler.Completion[0].SetResult(new(HttpStatusCode.OK) { Content = JsonContent.Create(ParsedDataMapping.Inspect("{\"old\":1}", "Json", "", TestContext.Current.CancellationToken)) });
        await first.WaitAsync(TestContext.Current.CancellationToken);
        Assert.True((bool)Field(editor, "_busy").GetValue(editor)!);
        Assert.Empty(((ParsedDataMapViewModel)Field(editor, "_map").GetValue(editor)!).OutputFields);
        handler.Completion[1].SetResult(new(HttpStatusCode.OK) { Content = JsonContent.Create(ParsedDataMapping.Inspect("{\"new\":1}", "Json", "", TestContext.Current.CancellationToken)) });
        await second.WaitAsync(TestContext.Current.CancellationToken);
        Assert.False((bool)Field(editor, "_busy").GetValue(editor)!);
        Assert.Contains("/new", (IReadOnlyList<string>)Property(editor, "VisibleOutputFields").GetValue(editor)!);
        Assert.Empty(((ParsedDataMapViewModel)Field(editor, "_map").GetValue(editor)!).OutputFields);
        Assert.Equal("{}", currentOwner["mappingJson"]);
        Assert.Null(Field(editor, "_error").GetValue(editor));
        if (switchOwner) Assert.Equal("{}", firstOwner["mappingJson"]);
    }

    [Theory]
    [InlineData("InspectAsync")]
    [InlineData("PreviewAsync")]
    public async Task EarlierOperation_CannotPublishOrUnlockNewOwnersDiscovery(string method)
    {
        using var handler = new TwoInspectionHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var firstOwner = new Dictionary<string, string> { ["mappingJson"] = "{}" };
        using var editor = Editor(firstOwner, new MulseApiClient(http));
        Field(editor, "_sample").SetValue(editor, "{\"old\":1}");
        Field(editor, "_parsed").SetValue(editor, "{\"old\":1}");
        var first = (Task)Invoke(editor, method)!;
        await handler.Entered[0].Task.WaitAsync(TestContext.Current.CancellationToken);
        var secondOwner = new Dictionary<string, string>(firstOwner);
        Property(editor, "Settings").SetValue(editor, secondOwner);
        Invoke(editor, "OnParametersSet");
        Field(editor, "_targetSample").SetValue(editor, "{\"new\":1}");
        var second = (Task)Invoke(editor, "InspectTargetAsync")!;
        await handler.Entered[1].Task.WaitAsync(TestContext.Current.CancellationToken);
        object oldResult = method == "InspectAsync"
            ? ParsedDataMapping.Inspect("{\"old\":1}", "Json", "", TestContext.Current.CancellationToken)
            : new ParsedDataPreviewViewModel("old output", true);
        handler.Completion[0].SetResult(new(HttpStatusCode.OK) { Content = JsonContent.Create(oldResult, oldResult.GetType()) });
        await first.WaitAsync(TestContext.Current.CancellationToken);
        Assert.True((bool)Field(editor, "_busy").GetValue(editor)!);
        Assert.Null(Field(editor, "_preview").GetValue(editor));
        Assert.Null(Field(editor, "_parsed").GetValue(editor));
        Assert.Equal("{}", secondOwner["mappingJson"]);
        handler.Completion[1].SetResult(new(HttpStatusCode.OK) { Content = JsonContent.Create(ParsedDataMapping.Inspect("{\"new\":1}", "Json", "", TestContext.Current.CancellationToken)) });
        await second.WaitAsync(TestContext.Current.CancellationToken);
        Assert.False((bool)Field(editor, "_busy").GetValue(editor)!);
        Assert.Contains("/new", (IReadOnlyList<string>)Property(editor, "VisibleOutputFields").GetValue(editor)!);
        Assert.Equal("{}", secondOwner["mappingJson"]);
        Assert.Equal("{}", firstOwner["mappingJson"]);
        Assert.Null(Field(editor, "_error").GetValue(editor));
    }

    [Theory]
    [InlineData("ReadMappingFileAsync")]
    [InlineData("ReadFileAsync")]
    public async Task EarlierFileLoad_CannotUnlockOrModifyNewOwner(string method)
    {
        using var handler = new TwoInspectionHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var firstOwner = new Dictionary<string, string> { ["mappingJson"] = "{}" };
        using var editor = Editor(firstOwner, new MulseApiClient(http));
        var file = new DelayedMappingFile();
        var first = (Task)Invoke(editor, method, new InputFileChangeEventArgs([file]))!;
        await file.Entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        var secondOwner = new Dictionary<string, string>(firstOwner);
        Property(editor, "Settings").SetValue(editor, secondOwner);
        Invoke(editor, "OnParametersSet");
        Field(editor, "_targetSample").SetValue(editor, "{\"new\":1}");
        var second = (Task)Invoke(editor, "InspectTargetAsync")!;
        await handler.Entered[0].Task.WaitAsync(TestContext.Current.CancellationToken);
        file.Release.TrySetResult();
        await first.WaitAsync(TestContext.Current.CancellationToken);
        Assert.True((bool)Field(editor, "_busy").GetValue(editor)!);
        Assert.Equal("", Field(editor, "_sample").GetValue(editor));
        Assert.Null(Field(editor, "_notice").GetValue(editor));
        Assert.Equal("{}", secondOwner["mappingJson"]);
        handler.Completion[0].SetResult(new(HttpStatusCode.OK) { Content = JsonContent.Create(ParsedDataMapping.Inspect("{\"new\":1}", "Json", "", TestContext.Current.CancellationToken)) });
        await second.WaitAsync(TestContext.Current.CancellationToken);
        Assert.False((bool)Field(editor, "_busy").GetValue(editor)!);
        Assert.Contains("/new", (IReadOnlyList<string>)Property(editor, "VisibleOutputFields").GetValue(editor)!);
        Assert.Equal("{}", secondOwner["mappingJson"]);
        Assert.Equal("{}", firstOwner["mappingJson"]);
        Assert.Null(Field(editor, "_error").GetValue(editor));
    }

    [Fact]
    public void ClickAndDragMappings_AssignOutputsWithoutDuplicatesOrOverlaps()
    {
        using var http = new HttpClient(new MappingHandler()) { BaseAddress = new Uri("http://localhost/") };
        var settings = new Dictionary<string, string> { ["mappingJson"] = "{}" };
        var editor = Editor(settings, new MulseApiClient(http));
        Invoke(editor, "AddInputMapping", "/id");
        var map = (ParsedDataMapViewModel)Field(editor, "_map").GetValue(editor)!;
        var first = Assert.Single(map.Fields);
        Assert.Equal("/id", first.SourcePath);
        Invoke(editor, "AssignOutput", "/invoice/id");
        Assert.Equal("/invoice/id", first.TargetPath);
        Invoke(editor, "BeginInputDrag", "/amount"); Invoke(editor, "DropOnConnections");
        var second = map.Fields[1];
        Assert.Equal("/amount", second.SourcePath);
        Invoke(editor, "BeginMappingDrag", second); Invoke(editor, "DropOnOutput", "/total");
        Assert.Equal("/total", second.TargetPath);
        Invoke(editor, "BeginOutputDrag", "/renamed"); Invoke(editor, "DropOnMapping", first);
        Assert.Equal("/renamed", first.TargetPath);
        Invoke(editor, "AssignOutput", "/total/nested");
        Assert.Equal("/renamed", first.TargetPath);
        Assert.Contains("overlaps", (string)Field(editor, "_error").GetValue(editor)!);
        Invoke(editor, "BeginInputDrag", "/third"); Invoke(editor, "DropOnOutput", "/thirdOutput");
        Assert.Equal("/third", map.Fields[2].SourcePath);
        Invoke(editor, "AddInputMapping", "/thirdOutput/child");
        Assert.Equal("/output1", map.Fields[3].TargetPath);
        Invoke(editor, "AddInputMapping", "");
        Assert.Equal("", map.Fields[4].SourcePath);
        var count = map.Fields.Count;
        Invoke(editor, "BeginInputDrag", "/ignored"); Invoke(editor, "ClearDrag"); Invoke(editor, "DropOnConnections");
        Assert.Equal(count, map.Fields.Count);
        Invoke(editor, "BeginInputDrag", "/blocked"); Field(editor, "_busy").SetValue(editor, true); Invoke(editor, "DropOnConnections");
        Assert.Equal(count, map.Fields.Count);
        Field(editor, "_busy").SetValue(editor, false);
        Invoke(editor, "Remove", map.Fields[^1]);
        Assert.Null(Field(editor, "_selectedMapping").GetValue(editor));
        Invoke(editor, "AssignOutput", "/none");
        Assert.Contains("Select a mapping", (string)Field(editor, "_error").GetValue(editor)!);
        first.TargetPath = "";
        Invoke(editor, "AddInputMapping", "/new");
        Assert.Equal("/new", map.Fields[^1].TargetPath);
        first.TargetPath = "/renamed"; Invoke(editor, "Persist");
        map.Fields[^1].SourcePath = "/changedInput"; map.Fields[^1].TargetPath = "/changedOutput";
        Invoke(editor, "Persist"); Invoke(editor, "Connect");
        Assert.Equal("/changedOutput", map.Fields[^1].TargetPath);
        Assert.Equal("/changedInput", Field(editor, "_selectedInput").GetValue(editor));
        Assert.Equal(map.Fields.Count, ParsedDataMapping.ReadMap(settings["mappingJson"]).Fields.Count);
    }

    [Fact]
    public async Task TransformInputRemoval_RequiresConfirmationAndCanBeUndone()
    {
        using var http = new HttpClient(new MappingHandler()) { BaseAddress = new Uri("http://localhost/") };
        var settings = new Dictionary<string, string> { ["mappingJson"] = "{}" };
        var editor = Editor(settings, new MulseApiClient(http));
        Invoke(editor, "AddInputMapping", "/first");
        var field = Assert.Single(((ParsedDataMapViewModel)Field(editor, "_map").GetValue(editor)!).Fields);
        field.Kind = "Transform";
        Invoke(editor, "KindChanged", field);
        var input = Assert.Single(field.TransformInputs);
        var before = settings["mappingJson"];
        var transform = new ParsedMappingTransformEditor();
        Property(transform, "Inputs").SetValue(transform, field.TransformInputs);
        Property(transform, "Changed").SetValue(transform, EventCallback.Factory.Create(new object(), () => Invoke(editor, "Persist")));
        Invoke(transform, "RequestRemoveInput", input);
        Assert.Single(field.TransformInputs);
        Invoke(transform, "CancelRemoveInput");
        Assert.Single(field.TransformInputs);
        Invoke(transform, "RequestRemoveInput", input);
        await (Task)Invoke(transform, "ConfirmRemoveInputAsync")!;
        Assert.Empty(field.TransformInputs);
        Invoke(editor, "Undo");
        Assert.Equal(before, settings["mappingJson"]);
        Assert.Single(Assert.Single(((ParsedDataMapViewModel)Field(editor, "_map").GetValue(editor)!).Fields).TransformInputs);
    }

    [Fact]
    public async Task TransformInputRemoval_RejectsChangesSinceConfirmationRequested()
    {
        var inputs = new List<ParsedDataTransformInputViewModel> { new() { SourcePath = "/one" } };
        var transform = new ParsedMappingTransformEditor();
        Property(transform, "Inputs").SetValue(transform, inputs);
        Invoke(transform, "RequestRemoveInput", inputs[0]);
        inputs[0].SourcePath = "/changed";
        await (Task)Invoke(transform, "ConfirmRemoveInputAsync")!;
        Assert.Single(inputs);
        Assert.Contains("changed", (string)Field(transform, "_error").GetValue(transform)!);
    }

    [Fact]
    public async Task TransformEditor_PreservesArgumentsSettingsAndPreviewAfterReopen()
    {
        using var http = new HttpClient(new MappingHandler()) { BaseAddress = new Uri("http://localhost/") };
        var settings = new Dictionary<string, string> { ["mappingJson"] = "{}" };
        var client = new MulseApiClient(http);
        var editor = Editor(settings, client);
        Invoke(editor, "AddInputMapping", "/first");
        var field = Assert.Single(((ParsedDataMapViewModel)Field(editor, "_map").GetValue(editor)!).Fields);
        field.Kind = "Transform"; Invoke(editor, "KindChanged", field);
        Assert.Equal("/first", Assert.Single(field.TransformInputs).SourcePath);
        field.TransformModule = "concat-transform";
        Invoke(editor, "BeginInputDrag", "/last"); Invoke(editor, "DropOnMapping", field);
        Assert.Equal("/last", field.TransformInputs[1].SourcePath);
        var transformEditor = new ParsedMappingTransformEditor();
        Property(transformEditor, "Inputs").SetValue(transformEditor, field.TransformInputs);
        Property(transformEditor, "Settings").SetValue(transformEditor, field.TransformSettings);
        await (Task)Invoke(transformEditor, "MoveInputAsync", field.TransformInputs[1], -1)!;
        await (Task)Invoke(transformEditor, "AddInputAsync")!;
        field.TransformInputs[2].Kind = "Constant"; field.TransformInputs[2].ConstantJson = "\"fixed\"";
        await (Task)Invoke(transformEditor, "SetSettingAsync", "separator", "-")!;
        Invoke(editor, "AssignOutput", "/combined");
        Field(editor, "_sample").SetValue(editor, "{\"first\":\"A\",\"last\":\"B\"}");
        await (Task)Invoke(editor, "InspectAsync")!;
        Field(editor, "_allowTrustedPlugins").SetValue(editor, true);
        await (Task)Invoke(editor, "PreviewAsync")!;
        Assert.Null(Field(editor, "_error").GetValue(editor));
        Assert.Equal("[{\"combined\":\"B-A-fixed\"}]", Field(editor, "_preview").GetValue(editor));
        var reopened = Editor(new(settings), client);
        var restored = Assert.Single(((ParsedDataMapViewModel)Field(reopened, "_map").GetValue(reopened)!).Fields);
        Assert.Equal("Transform", restored.Kind);
        Assert.Equal("concat-transform", restored.TransformModule);
        Assert.Equal("-", restored.TransformSettings["separator"]);
        Assert.Equal(new[] { "/last", "/first", "" }, restored.TransformInputs.Select(input => input.Kind == "Constant" ? "" : input.SourcePath));
        Assert.Equal("\"fixed\"", restored.TransformInputs[2].ConstantJson);
        Assert.Null(Field(reopened, "_parsed").GetValue(reopened));
        var module = new ModuleViewModel("concat-transform", "Concatenate", "Transform", "Combines input values", [new("separator", "Separator", "Between values", false, "Text", "", [])], [], [], []);
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(client)
            .AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var rendered = await renderer.RenderComponentAsync<ParsedDataMappingEditor>(ParameterView.FromDictionary(new Dictionary<string, object?>
            { ["Settings"] = settings, ["TransformModules"] = new[] { module } }));
            var html = rendered.ToHtmlString();
            Assert.Contains("Concatenate (concat-transform)", html);
            Assert.Contains("Transform inputs (in order)", html);
            Assert.Contains("Separator", html);
            Assert.Contains("draggable=\"true\"", html);
            Assert.Contains("Select mapping:", html);
        });
    }

    [Fact]
    public async Task NestedTemplatesConditionsAndChains_AreUiEditableAndSurvivePreviewAndReopen()
    {
        using var http = new HttpClient(new MappingHandler()) { BaseAddress = new Uri("http://localhost/") };
        var settings = new Dictionary<string, string> { ["mappingJson"] = "{}" };
        var client = new MulseApiClient(http);
        var editor = Editor(settings, client);
        Field(editor, "_sample").SetValue(editor, """{"enabled":true,"name":"sample-private","orders":[{"id":"A","active":true,"lines":[{"sku":"x"}]},{"id":"B","active":false,"lines":[]}]}""");
        await (Task)Invoke(editor, "InspectAsync")!;
        Invoke(editor, "AddInputMapping", "/orders");
        var map = (ParsedDataMapViewModel)Field(editor, "_map").GetValue(editor)!;
        var orders = Assert.Single(map.Fields); orders.Kind = "Array"; Invoke(editor, "KindChanged", orders);
        Invoke(editor, "AssignOutput", "/invoices"); Invoke(editor, "OpenChildren", orders);
        Assert.Null(Field(editor, "_selectedMapping").GetValue(editor));
        var orderInputs = (IReadOnlyList<string>)Property(editor, "VisibleInputFields").GetValue(editor)!;
        Assert.Contains("/id", orderInputs); Assert.Contains("/lines/0/sku", orderInputs);
        Assert.Empty(orders.InputFields);
        Invoke(editor, "AddInputMapping", "/id");
        var id = Assert.Single(orders.Fields); Invoke(editor, "AssignOutput", "/number"); Invoke(editor, "AddCondition", id);
        id.Conditions[0].SourcePath = "/active"; id.Conditions[0].Operator = "Equals"; id.Conditions[0].ValueJson = "true";
        id.Otherwise = "Constant"; id.OtherwiseJson = "\"draft\"";
        Invoke(editor, "AddInputMapping", "/lines");
        var lines = orders.Fields[1]; lines.Kind = "Array"; Invoke(editor, "KindChanged", lines); Invoke(editor, "AssignOutput", "/items");
        Invoke(editor, "OpenChildren", lines); Assert.Contains("/sku", (IReadOnlyList<string>)Property(editor, "VisibleInputFields").GetValue(editor)!);
        Assert.Empty(lines.InputFields);
        Invoke(editor, "AddInputMapping", "/sku"); var sku = Assert.Single(lines.Fields);
        Invoke(editor, "AddChainStep", sku); sku.TransformChain[0].Module = "uppercase-transform";
        Invoke(editor, "AddChainStep", sku); sku.TransformChain[1].Module = "concat-transform";
        sku.TransformChain[1].Settings["separator"] = "-";
        sku.TransformChain[1].Inputs.Add(new() { Kind = "Constant", ConstantJson = "\"mapped\"" });
        Invoke(editor, "MoveChainStep", sku, sku.TransformChain[1], -1);
        Invoke(editor, "BeginInputDrag", "/extra"); Invoke(editor, "DropOnTransform", sku, sku.TransformChain[0].Inputs);
        Assert.Equal("/extra", sku.TransformChain[0].Inputs[^1].SourcePath); Assert.Equal("/sku", sku.SourcePath);
        sku.TransformChain[0].Inputs.RemoveAt(sku.TransformChain[0].Inputs.Count - 1);
        Invoke(editor, "AddCondition", sku); sku.Conditions[0].SourcePath = "/enabled"; sku.Conditions[0].SourceScope = "Root";
        sku.Conditions[0].Operator = "Equals"; sku.Conditions[0].ValueJson = "true";
        Invoke(editor, "AddInputMapping", "/id"); lines.Fields[1].SourceScope = "Parent"; Invoke(editor, "AssignOutput", "/invoice");
        Invoke(editor, "UpdateInput", Property(editor, "CurrentScopeOwner").GetValue(editor)!, "new-input", "New input", "manual"); Invoke(editor, "AddInput");
        Assert.Contains("/manual", lines.InputFields); Assert.DoesNotContain("/manual", map.InputFields);
        Invoke(editor, "LeaveScope"); Invoke(editor, "LeaveScope");
        Invoke(editor, "AddInputMapping", "/name"); var title = map.Fields[1]; Invoke(editor, "AssignOutput", "/title");
        Invoke(editor, "AddChainStep", title); title.TransformChain[0].Module = "uppercase-transform"; Invoke(editor, "Persist");
        Field(editor, "_allowTrustedPlugins").SetValue(editor, true);
        await (Task)Invoke(editor, "PreviewAsync")!;
        Assert.Null(Field(editor, "_error").GetValue(editor));
        Assert.Equal("""[{"invoices":[{"number":"A","items":[{"sku":"X-MAPPED","invoice":"A"}]},{"number":"draft","items":[]}],"title":"SAMPLE-PRIVATE"}]""", Field(editor, "_preview").GetValue(editor));
        Assert.DoesNotContain("sample-private", settings["mappingJson"]);
        var saved = settings["mappingJson"];
        var reopened = Editor(new(settings), client);
        Assert.Null(Field(reopened, "_parsed").GetValue(reopened));
        var restored = (ParsedDataMapViewModel)Field(reopened, "_map").GetValue(reopened)!;
        Invoke(reopened, "OpenChildren", restored.Fields[0]); Invoke(reopened, "OpenChildren", restored.Fields[0].Fields[1]);
        Assert.Contains("/manual", restored.Fields[0].Fields[1].InputFields);
        Assert.Equal("concat-transform", restored.Fields[0].Fields[1].Fields[0].TransformChain[0].Module);
        Assert.Equal(saved, settings["mappingJson"]);
        Assert.Equal("Parent", ParsedDataMapping.ReadMap(saved).Fields[0].Fields[1].Fields[1].SourceScope);
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(client)
            .AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var rendered = await renderer.RenderComponentAsync<ParsedDataMappingEditor>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Settings"] = settings }));
            var html = rendered.ToHtmlString();
            Assert.Contains("Mapping scope", html); Assert.Contains("Repeating array", html); Assert.Contains("Object template", html);
            Assert.Contains("Edit child mappings (2)", html); Assert.Contains("Add condition", html); Assert.Contains("Otherwise", html);
            Assert.Contains("Add chain step", html); Assert.Contains("Previous result", html); Assert.Contains("Move step up", html);
        });
    }

    [Fact]
    public async Task TypedConstantTypeChange_CancelAndStaleReviewPreserveValue()
    {
        var inputs = new PendingMappingInputs();
        var editor = new ParsedMappingValueInput { Value = "\"original\"", SharedInputs = inputs };
        string? saved = null;
        editor.ValueChanged = EventCallback.Factory.Create<string>(new object(), value => saved = value);
        Invoke(editor, "OnParametersSet");
        await (Task)Invoke(editor, "TypeChangedAsync", new ChangeEventArgs { Value = "Number" })!;
        Invoke(editor, "CancelTypeChange");
        await (Task)Invoke(editor, "ConfirmTypeChangeAsync")!;
        Assert.Null(saved);
        await (Task)Invoke(editor, "TypeChangedAsync", new ChangeEventArgs { Value = "Number" })!;
        inputs.Set(new object(), "Other pending draft", "text");
        await (Task)Invoke(editor, "ConfirmTypeChangeAsync")!;
        Assert.Null(saved);
        Assert.Contains("review", (string)Field(editor, "_error").GetValue(editor)!);
    }

    [Fact]
    public async Task TypedConstants_AcceptTextNumbersBooleansAndNullWithoutJsonAuthoring()
    {
        var valueEditor = new ParsedMappingValueInput();
        string? saved = null;
        Property(valueEditor, "ValueChanged").SetValue(valueEditor, EventCallback.Factory.Create<string>(new object(), (string value) => saved = value));
        Invoke(valueEditor, "OnParametersSet");
        await (Task)Invoke(valueEditor, "TypeChangedAsync", new ChangeEventArgs { Value = "Text" })!;
        await (Task)Invoke(valueEditor, "ValueChangedAsync", new ChangeEventArgs { Value = "quoted \"text\"" })!;
        Assert.Equal("quoted \"text\"", JsonSerializer.Deserialize<string>(saved!));
        await (Task)Invoke(valueEditor, "TypeChangedAsync", new ChangeEventArgs { Value = "Number" })!;
        Assert.Equal("quoted \"text\"", JsonSerializer.Deserialize<string>(saved!));
        await (Task)Invoke(valueEditor, "ConfirmTypeChangeAsync")!;
        await (Task)Invoke(valueEditor, "ValueChangedAsync", new ChangeEventArgs { Value = "12.5" })!;
        Assert.Equal(12.5m, JsonSerializer.Deserialize<decimal>(saved!));
        await (Task)Invoke(valueEditor, "ValueChangedAsync", new ChangeEventArgs { Value = "not a number" })!;
        Assert.NotNull(Field(valueEditor, "_error").GetValue(valueEditor));
        Assert.Equal("12.5", saved);
        await (Task)Invoke(valueEditor, "ValueChangedAsync", new ChangeEventArgs { Value = "true" })!;
        Assert.NotNull(Field(valueEditor, "_error").GetValue(valueEditor));
        Assert.Equal("12.5", saved);
        await (Task)Invoke(valueEditor, "TypeChangedAsync", new ChangeEventArgs { Value = "Boolean" })!;
        Assert.Contains("discard", (string)Field(valueEditor, "_error").GetValue(valueEditor)!);
        var inputs = (PendingMappingInputs)Field(valueEditor, "_localInputs").GetValue(valueEditor)!;
        Assert.Equal("true", Assert.Single(inputs.Entries).Text);
        inputs.Clear();
        await (Task)Invoke(valueEditor, "TypeChangedAsync", new ChangeEventArgs { Value = "Boolean" })!;
        Assert.Equal("12.5", saved);
        await (Task)Invoke(valueEditor, "ConfirmTypeChangeAsync")!;
        Assert.Equal("true", saved);
        await (Task)Invoke(valueEditor, "ValueChangedAsync", new ChangeEventArgs { Value = "false" })!;
        Assert.Equal("false", saved);
        await (Task)Invoke(valueEditor, "TypeChangedAsync", new ChangeEventArgs { Value = "Null" })!;
        Assert.Equal("false", saved);
        await (Task)Invoke(valueEditor, "ConfirmTypeChangeAsync")!;
        Assert.Equal("null", saved);
        Assert.Null(Field(valueEditor, "_error").GetValue(valueEditor));
    }

    [Fact]
    public void NestedEditor_PreservesMalformedDocumentsAndEnforcesItsLimits()
    {
        using var http = new HttpClient(new MappingHandler()) { BaseAddress = new Uri("http://localhost/") };
        var settings = new Dictionary<string, string> { ["mappingJson"] = "{}" };
        var editor = Editor(settings, new MulseApiClient(http));
        Invoke(editor, "AddInputMapping", "/object");
        var field = Assert.Single(((ParsedDataMapViewModel)Field(editor, "_map").GetValue(editor)!).Fields);
        field.SourceScope = "Root"; field.Kind = "Transform"; Invoke(editor, "KindChanged", field);
        Assert.Equal("Root", Assert.Single(field.TransformInputs).SourceScope);
        field.Kind = "Field";
        for (var index = 0; index < 33; index++) Invoke(editor, "AddCondition", field);
        Assert.All(field.Conditions, condition => Assert.Equal("Root", condition.SourceScope));
        Assert.Equal(32, field.Conditions.Count); Assert.Contains("32 conditions", (string)Field(editor, "_error").GetValue(editor)!);
        for (var index = 0; index < 17; index++) Invoke(editor, "AddChainStep", field);
        Assert.Equal(16, field.TransformChain.Count); Assert.Contains("16 chain steps", (string)Field(editor, "_error").GetValue(editor)!);
        field.TransformChain.Clear(); field.Conditions.Clear(); field.Kind = "Object";
        Invoke(editor, "OpenChildren", field);
        for (var index = 0; index < 256; index++) Invoke(editor, "AddInputMapping", "/f" + index);
        Assert.Equal(255, field.Fields.Count);
        Assert.Contains("256 fields", (string)Field(editor, "_error").GetValue(editor)!);
        const string invalid = "{\"fields\":[{\"kind\":\"Object\",\"targetPath\":\"/x\",\"fields\":[null]}]}";
        Invoke(editor, "ReplaceJson", new ChangeEventArgs { Value = invalid });
        Assert.True((bool)Field(editor, "_loadFailed").GetValue(editor)!);
        Assert.Equal(invalid, settings["mappingJson"]);
        Invoke(editor, "ReplaceJson", new ChangeEventArgs { Value = "{}" });
        Assert.False((bool)Field(editor, "_loadFailed").GetValue(editor)!);
        Assert.Empty(((IEnumerable)Field(editor, "_scopes").GetValue(editor)!).Cast<object>());
    }

    [Fact]
    public void InvalidOrFutureJson_IsNotSilentlyReplacedByGraphicalEditing()
    {
        var settings = new Dictionary<string, string> { ["mappingJson"] = "{\"version\":2,\"future\":true}" };
        using var http = new HttpClient(new MappingHandler()) { BaseAddress = new Uri("http://localhost/") };
        var editor = Editor(settings, new MulseApiClient(http));
        Assert.True((bool)Field(editor, "_loadFailed").GetValue(editor)!);
        Assert.Contains("Unable to load", (string)Field(editor, "_error").GetValue(editor)!);
        Assert.Contains("future", settings["mappingJson"]);
        Invoke(editor, "ReplaceJson", new ChangeEventArgs { Value = "{}" });
        Assert.False((bool)Field(editor, "_loadFailed").GetValue(editor)!);
    }

    [Fact]
    public async Task Designer_AddSaveRenameReopen_PreservesAugmentMappingAndRejectsRemovedSources()
    {
        var handler = new MappingHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var designer = new Designer();
        Property(designer, "ApiClient").SetValue(designer, new MulseApiClient(http));
        Property(designer, "Navigation").SetValue(designer, new TestNavigation());
        Field(designer, "_modules").SetValue(designer, new ModuleViewModel[]
        {
            new("parsed-data-map-augment", "Map parsed data", "OrchestrationAugment", "Maps fields", [], [], [], []),
            new("file-system-fetch", "Files", "Fetch", "Fetch files", [], [], [], []),
            new("json-parse", "JSON", "Parse", "Parse JSON", [], [], [], [])
        });
        var pipeline = new PipelineDefinition
        {
            Id = "sheet-map", Fetches = [new() { Id = "fetch", Fetch = new() { Module = "file-system-fetch" } }],
            Parses = [new() { Id = "sheet", FetchNodeIds = ["fetch"], Parse = new() { Module = "excel-parse" } }],
            Deliveries = [new() { Render = new() { Module = "json-render" }, Delivers = [new() { Deliver = new() { Module = "logging-deliver" } }] }]
        };
        Invoke(designer, "BuildFromFlow", View(pipeline));
        Invoke(designer, "AddParsedDataMapping");
        Assert.True((bool)Field(designer, "_showMappingDesigner").GetValue(designer)!);
        var node = Nodes(designer).Single(node => (string)Property(node, "ModuleId").GetValue(node)! == "parsed-data-map-augment");
        var settings = (Dictionary<string, string>)Property(node, "Settings").GetValue(node)!;
        settings["inputFormat"] = "Json";
        settings["mappingJson"] = ParsedDataMappingTests.MapJson(
            new ParsedDataFieldMap { SourcePath = "/OrderId", TargetPath = "/Id" },
            new ParsedDataFieldMap { SourcePath = "/Optional", TargetPath = "/Omitted", Missing = "Omit" },
            new ParsedDataFieldMap { SourcePath = "/Optional", TargetPath = "/Nullable", Missing = "Null" });
        Assert.Equal("sheet", settings["sourceId"]);
        var parse = Nodes(designer).Single(node => Property(node, "Stage").GetValue(node)!.ToString() == "Parse");
        Invoke(designer, "RenameGraphNode", parse, "orders");
        Assert.Equal("orders", settings["sourceId"]);
        await (Task)Invoke(designer, "SaveAsync")!;
        Assert.Null(Field(designer, "_errorMessage").GetValue(designer));
        var savedSettings = Assert.Single(handler.Saved!.Augments).Settings;
        Assert.Equal(settings["mappingJson"], savedSettings["mappingJson"]);
        Assert.Equal("Json", savedSettings["inputFormat"]);
        Assert.Equal("orders", savedSettings["sourceId"]);
        Invoke(designer, "BuildFromFlow", View(handler.Saved));
        var reopened = Nodes(designer).Single(node => (string)Property(node, "ModuleId").GetValue(node)! == "parsed-data-map-augment");
        Assert.Equal(settings["mappingJson"], ((Dictionary<string, string>)Property(reopened, "Settings").GetValue(reopened)!)["mappingJson"]);
        var reopenedParse = Nodes(designer).Single(node => Property(node, "Stage").GetValue(node)!.ToString() == "Parse");
        Invoke(designer, "RemoveParseNode", reopenedParse, true);
        Invoke(designer, "AddSourceLane");
        await (Task)Invoke(designer, "SaveAsync")!;
        Assert.Contains("missing source 'orders'", (string)Field(designer, "_errorMessage").GetValue(designer)!);
        var reopenedSettings = (Dictionary<string, string>)Property(reopened, "Settings").GetValue(reopened)!;
        Assert.Equal("Json", reopenedSettings["inputFormat"]);
        Assert.Equal("orders", reopenedSettings["sourceId"]);
        var reopenedMap = ParsedDataMapping.ReadMap(reopenedSettings["mappingJson"]);
        Assert.Equal(new[] { "Error", "Omit", "Null" }, reopenedMap.Fields.Select(field => field.Missing));
        Assert.Equal("[{\"Id\":\"id-1\",\"Nullable\":null}]", ParsedDataMapping.Map(reopenedSettings["mappingJson"], "{\"OrderId\":\"id-1\"}", "Json", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task JoinOwner_SaveReopenPreservesSourcesKeyAndMappingOrderAndRunsFullJoin()
    {
        var handler = new MappingHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var designer = new Designer();
        Property(designer, "ApiClient").SetValue(designer, new MulseApiClient(http));
        Property(designer, "Navigation").SetValue(designer, new TestNavigation());
        var settings = new Dictionary<string, string>
        {
            ["leftSourceId"] = "left", ["rightSourceId"] = "right", ["joinKind"] = "Full",
            ["resultCardinality"] = "FanOut", ["nestedTargetPath"] = "matches",
            ["joinKeysJson"] = "[{\"leftPath\":\"id\",\"rightPath\":\"id\"},{\"leftPath\":\"sku\",\"rightPath\":\"sku\"}]",
            ["mappingJson"] = "[{\"sourceKind\":\"Left\",\"sourcePath\":\"label\",\"targetField\":\"oldLeft\"},{\"sourceKind\":\"Right\",\"sourcePath\":\"label\",\"targetField\":\"rightLabel\"}]",
            ["unrelated"] = "keep"
        };
        var pipeline = new PipelineDefinition
        {
            Id = "join-owner",
            Fetches =
            [
                new() { Id = "left-fetch", Fetch = new() { Module = "file-system-fetch" } },
                new() { Id = "right-fetch", Fetch = new() { Module = "file-system-fetch" } }
            ],
            Parses =
            [
                new() { Id = "left", FetchNodeIds = ["left-fetch"], Parse = new() { Module = "json-parse" } },
                new() { Id = "right", FetchNodeIds = ["right-fetch"], Parse = new() { Module = "json-parse" } }
            ],
            Augments = [new() { Module = "multi-source-join-map-augment", Settings = settings }],
            Deliveries = [new() { Render = new() { Module = "json-render" }, Delivers = [new() { Deliver = new() { Module = "logging-deliver" } }] }]
        };
        Invoke(designer, "BuildFromFlow", View(pipeline));
        var node = Nodes(designer).Single(candidate => (string)Property(candidate, "ModuleId").GetValue(candidate)! == "multi-source-join-map-augment");
        settings = (Dictionary<string, string>)Property(node, "Settings").GetValue(node)!;
        Invoke(designer, "SelectNode", node);
        var state = Invoke(designer, "EnsureJoinEditor", node)!;
        var rows = ((IEnumerable)Property(state, "Mappings").GetValue(state)!).Cast<object>().ToArray();
        var targetField = Enum.Parse(typeof(Designer).GetNestedType("JoinMappingField", BindingFlags.NonPublic)!, "TargetField");
        Invoke(designer, "SetJoinMappingField", node, rows[0], targetField, "leftLabel");
        Assert.Contains("leftLabel", settings["mappingJson"]);
        await (Task)Invoke(designer, "SaveAsync")!;
        Assert.Null(Field(designer, "_errorMessage").GetValue(designer));
        var savedSettings = Assert.Single(handler.Saved!.Augments).Settings;
        Assert.Equal("left", savedSettings["leftSourceId"]);
        Assert.Equal("right", savedSettings["rightSourceId"]);
        Assert.Equal("Full", savedSettings["joinKind"]);
        Assert.Equal("FanOut", savedSettings["resultCardinality"]);
        Assert.Equal("keep", savedSettings["unrelated"]);
        Assert.Equal(settings["joinKeysJson"], savedSettings["joinKeysJson"]);
        Assert.Equal(settings["mappingJson"], savedSettings["mappingJson"]);

        Invoke(designer, "BuildFromFlow", View(handler.Saved));
        var reopenedNode = Nodes(designer).Single(candidate => (string)Property(candidate, "ModuleId").GetValue(candidate)! == "multi-source-join-map-augment");
        var reopenedSettings = (Dictionary<string, string>)Property(reopenedNode, "Settings").GetValue(reopenedNode)!;
        var reopenedState = Invoke(designer, "EnsureJoinEditor", reopenedNode)!;
        Assert.Equal(new[] { "id", "sku" }, ((IEnumerable)Property(reopenedState, "Keys").GetValue(reopenedState)!).Cast<object>()
            .Select(key => (string)Property(key, "LeftPath").GetValue(key)!));
        Assert.Equal(new[] { "leftLabel", "rightLabel" }, ((IEnumerable)Property(reopenedState, "Mappings").GetValue(reopenedState)!).Cast<object>()
            .Select(mapping => (string)Property(mapping, "TargetField").GetValue(mapping)!));
        Assert.Equal("keep", reopenedSettings["unrelated"]);

        var input = new IntegrationBatch(
        [
            new("left.json", BinaryData.FromString("[{\"id\":1,\"sku\":\"A\",\"label\":\"L1\"},{\"id\":1,\"sku\":\"A\",\"label\":\"L2\"},{\"id\":null,\"sku\":\"A\",\"label\":\"LN\"},{\"sku\":\"A\",\"label\":\"LM\"}]"), "application/json", new Dictionary<string, string> { ["sourceId"] = "left" }),
            new("right.json", BinaryData.FromString("[{\"id\":1,\"sku\":\"A\",\"label\":\"R1\"},{\"id\":1,\"sku\":\"A\",\"label\":\"R2\"},{\"id\":null,\"sku\":\"A\",\"label\":\"RN\"},{\"sku\":\"A\",\"label\":\"RM\"}]"), "application/json", new Dictionary<string, string> { ["sourceId"] = "right" })
        ]);
        var joinModule = new Mulse.Modules.Workflow.MultiSourceJoinMapAugmentModule(ParsedDataMappingTests.TransformInvoker());
        var output = await joinModule.AugmentAsync(ParsedDataMappingTests.Context, input,
            new() { Module = "multi-source-join-map-augment", Settings = reopenedSettings }, TestContext.Current.CancellationToken);
        using var first = JsonDocument.Parse(output.Payloads[0].GetText());
        Assert.Equal(new[] { "L1", "R1" }, new[] { first.RootElement.GetProperty("leftLabel").GetString(), first.RootElement.GetProperty("rightLabel").GetString() });
        using var lastMatched = JsonDocument.Parse(output.Payloads[3].GetText());
        Assert.Equal(new[] { "L2", "R2" }, new[] { lastMatched.RootElement.GetProperty("leftLabel").GetString(), lastMatched.RootElement.GetProperty("rightLabel").GetString() });
        Assert.Equal(8, output.Payloads.Count);
        using var unmatchedLeftNull = JsonDocument.Parse(output.Payloads[4].GetText());
        Assert.Equal("LN", unmatchedLeftNull.RootElement.GetProperty("leftLabel").GetString());
        Assert.False(unmatchedLeftNull.RootElement.TryGetProperty("rightLabel", out _));
        using var unmatchedLeftMissing = JsonDocument.Parse(output.Payloads[5].GetText());
        Assert.Equal("LM", unmatchedLeftMissing.RootElement.GetProperty("leftLabel").GetString());
        using var unmatchedRightNull = JsonDocument.Parse(output.Payloads[6].GetText());
        Assert.Equal("RN", unmatchedRightNull.RootElement.GetProperty("rightLabel").GetString());
        using var unmatchedRightMissing = JsonDocument.Parse(output.Payloads[7].GetText());
        Assert.Equal("RM", unmatchedRightMissing.RootElement.GetProperty("rightLabel").GetString());
    }

    [Fact]
    public async Task OdxMappingOwner_EditSaveAndReopenPreservesSourceBindingsAndSiblingOwner()
    {
        var handler = new MappingHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var designer = new Designer();
        Property(designer, "ApiClient").SetValue(designer, new MulseApiClient(http));
        Property(designer, "Navigation").SetValue(designer, new TestNavigation());
        var source = UnifiedEmbeddedMappingUiTests.Source();
        using var program = JsonDocument.Parse(source);
        var sendId = program.RootElement.GetProperty("roots")[0].GetProperty("children")[0].GetProperty("children")[1].GetProperty("id").GetInt32();
        const string choices = "[{\"value\":\"Demo.BillingMap\",\"module\":\"xslt-render\",\"settings\":{\"xsltText\":\"old\",\"custom\":\"keep\"}},{\"value\":\"Other.Map\",\"module\":\"xslt-render\",\"settings\":{\"xsltText\":\"sibling\"}}]";
        var sends = JsonSerializer.Serialize(new[] { new { nodeId = sendId, module = "sink", settings = new Dictionary<string, string> { ["path"] = "local-only" }, pipeline = new[] { new { module = "xslt-render", settings = new Dictionary<string, string> { ["xsltText"] = "original" } } } } });
        var original = new Dictionary<string, string> { ["programJson"] = source, ["casesJson"] = choices, ["sendsJson"] = sends, ["unrelated"] = "keep" };
        var flow = new PipelineDefinition
        {
            Id = "odx-owner",
            Fetches = [new() { Id = "fetch", Fetch = new() { Module = "file-system-fetch" } }],
            Parses = [new() { Id = "source", FetchNodeIds = ["fetch"], Parse = new() { Module = "json-parse" } }],
            Augments = [new() { Module = "odx-program-augment", Settings = new(original) }, new() { Module = "odx-program-augment", Settings = new(original) }],
            Deliveries = [new() { Render = new() { Module = "json-render" }, Delivers = [new() { Deliver = new() { Module = "logging-deliver" } }] }]
        };
        Invoke(designer, "BuildFromFlow", View(flow));
        var nodes = Nodes(designer).Where(node => (string)Property(node, "ModuleId").GetValue(node)! == "odx-program-augment").ToArray();
        Assert.Equal(2, nodes.Length);
        var selected = (Dictionary<string, string>)Property(nodes[0], "Settings").GetValue(nodes[0])!;
        var sibling = (Dictionary<string, string>)Property(nodes[1], "Settings").GetValue(nodes[1])!;
        var dispatch = new RenderDispatchEditor();
        Property(dispatch, "Settings").SetValue(dispatch, selected);
        Property(dispatch, "OdxMode").SetValue(dispatch, true);
        Invoke(dispatch, "OnParametersSet");
        var selectedChoice = ((IList)Field(dispatch, "_choices").GetValue(dispatch)!)[0]!;
        await (Task)Invoke(dispatch, "SetSetting", selectedChoice, "xsltText", "edited-choice")!;
        var sendEditor = new OdxSendEditor();
        Property(sendEditor, "Settings").SetValue(sendEditor, selected);
        Invoke(sendEditor, "OnParametersSet");
        var send = ((IList)Field(sendEditor, "_sends").GetValue(sendEditor)!)[0]!;
        await (Task)Invoke(sendEditor, "ChangePipeline", send, "[{\"module\":\"xslt-render\",\"settings\":{\"xsltText\":\"edited-send\"}}]")!;
        await (Task)Invoke(designer, "SaveAsync")!;
        Assert.Null(Field(designer, "_errorMessage").GetValue(designer));
        Assert.NotNull(handler.Saved);
        Invoke(designer, "BuildFromFlow", View(handler.Saved));
        var reopened = Nodes(designer).Where(node => (string)Property(node, "ModuleId").GetValue(node)! == "odx-program-augment")
            .Select(node => (Dictionary<string, string>)Property(node, "Settings").GetValue(node)!).ToArray();
        Assert.Equal(2, reopened.Length);
        Assert.Equal(source, reopened[0]["programJson"]);
        Assert.Equal("keep", reopened[0]["unrelated"]);
        using var savedChoices = JsonDocument.Parse(reopened[0]["casesJson"]);
        Assert.Equal("Demo.BillingMap", savedChoices.RootElement[0].GetProperty("value").GetString());
        Assert.Equal("edited-choice", savedChoices.RootElement[0].GetProperty("settings").GetProperty("xsltText").GetString());
        Assert.Equal("keep", savedChoices.RootElement[0].GetProperty("settings").GetProperty("custom").GetString());
        Assert.Equal("sibling", savedChoices.RootElement[1].GetProperty("settings").GetProperty("xsltText").GetString());
        using var savedSends = JsonDocument.Parse(reopened[0]["sendsJson"]);
        Assert.Equal(sendId, savedSends.RootElement[0].GetProperty("nodeId").GetInt32());
        Assert.Equal("local-only", savedSends.RootElement[0].GetProperty("settings").GetProperty("path").GetString());
        Assert.Equal("edited-send", savedSends.RootElement[0].GetProperty("pipeline")[0].GetProperty("settings").GetProperty("xsltText").GetString());
        Assert.Equal(original, sibling);
        Assert.Equal(original, reopened[1]);
        using var reopenedProgram = JsonDocument.Parse(reopened[0]["programJson"]);
        var transform = reopenedProgram.RootElement.GetProperty("roots")[0].GetProperty("children")[0].GetProperty("children")[0];
        Assert.Equal("Demo.BillingMap", transform.GetProperty("properties").GetProperty("ClassName").GetString());
        Assert.Equal(new[] { "second-message", "first-message", "result" }, transform.GetProperty("children").EnumerateArray()
            .Select(part => part.GetProperty("properties").GetProperty("MessageRef").GetString()));
    }

    [Fact]
    public async Task RefreshModules_ExposesPluginTransformsWithoutReplacingCanvasOrMappingEdits()
    {
        var handler = new MappingHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var designer = new Designer();
        Property(designer, "ApiClient").SetValue(designer, new MulseApiClient(http));
        Invoke(designer, "BuildFromFlow", View(new PipelineDefinition
        {
            Id = "edited", Augments = [new() { Module = "parsed-data-map-augment", Settings = new() { ["mappingJson"] = "{}" } }]
        }));
        var node = Nodes(designer).Single();
        var settings = (Dictionary<string, string>)Property(node, "Settings").GetValue(node)!;
        settings["mappingJson"] = ParsedDataMappingTests.MapJson(new ParsedDataFieldMap { SourcePath = "/draft", TargetPath = "/kept" });
        var saved = settings["mappingJson"];
        await (Task)Invoke(designer, "RefreshCatalogAsync")!;
        Assert.Empty((IReadOnlyList<ModuleViewModel>)Property(designer, "TransformModules").GetValue(designer)!);
        handler.IncludePlugin = true;
        await (Task)Invoke(designer, "RefreshCatalogAsync")!;
        Assert.Null(Field(designer, "_errorMessage").GetValue(designer));
        Assert.Equal("regex-replace-transform", Assert.Single((IReadOnlyList<ModuleViewModel>)Property(designer, "TransformModules").GetValue(designer)!).Id);
        Assert.Same(node, Nodes(designer).Single());
        Assert.Equal(saved, settings["mappingJson"]);
    }

    private static ParsedDataMappingEditor Editor(Dictionary<string, string> settings, IMulseApiClient client)
    {
        var editor = new ParsedDataMappingEditor();
        Property(editor, "Settings").SetValue(editor, settings); Property(editor, "ApiClient").SetValue(editor, client);
        Invoke(editor, "OnParametersSet"); return editor;
    }
    private static FlowViewModel View(PipelineDefinition pipeline) => JsonSerializer.Deserialize<FlowViewModel>(JsonSerializer.Serialize(FlowMappings.MapFlow(pipeline), Options), Options)!;
    private static IEnumerable<object> Nodes(Designer designer) => ((IEnumerable)Field(designer, "_nodes").GetValue(designer)!).Cast<object>();
    private static FieldInfo Field(object target, string name) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static PropertyInfo Property(object target, string name) => target.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
    private static object? Invoke(object target, string name, params object?[] args) => target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);
    private static InputFileChangeEventArgs FileArgs(byte[] bytes) => new([new MappingFile(bytes)]);
    private sealed class MappingFile(byte[] bytes) : IBrowserFile
    {
        public string Name => "map.json";
        public DateTimeOffset LastModified => DateTimeOffset.UnixEpoch;
        public long Size => bytes.Length;
        public string ContentType => "application/json";
        public Stream OpenReadStream(long maxAllowedSize = 512000, CancellationToken cancellationToken = default)
        {
            if (Size > maxAllowedSize) throw new IOException("File exceeds the allowed size.");
            return new MemoryStream(bytes, writable: false);
        }
    }
    private sealed class DelayedMappingFile : IBrowserFile
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Name => "old.json";
        public DateTimeOffset LastModified => DateTimeOffset.UnixEpoch;
        public long Size => 9;
        public string ContentType => "application/json";
        public Stream OpenReadStream(long maxAllowedSize = 512000, CancellationToken cancellationToken = default) => new DelayedFileStream(Entered, Release);
    }
    private sealed class DelayedFileStream(TaskCompletionSource entered, TaskCompletionSource release) : Stream
    {
        private readonly MemoryStream _inner = new(System.Text.Encoding.UTF8.GetBytes("{\"old\":1}"), writable: false);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
            return await _inner.ReadAsync(buffer, cancellationToken);
        }
        protected override void Dispose(bool disposing) { if (disposing) _inner.Dispose(); base.Dispose(disposing); }
    }
    private sealed class ParsedCanvasActivator : IComponentActivator
    {
        public ParsedDataMappingEditor? Editor { get; private set; }
        public TreeMappingCanvas? Canvas { get; private set; }
        public IComponent CreateInstance(Type type)
        {
            var component = (IComponent)Activator.CreateInstance(type)!;
            if (component is ParsedDataMappingEditor editor) Editor = editor;
            if (component is TreeMappingCanvas canvas) Canvas = canvas;
            return component;
        }
    }
    private sealed class TestNavigation : NavigationManager
    {
        public TestNavigation() => Initialize("http://localhost/", "http://localhost/designer");
        protected override void NavigateToCore(string uri, bool forceLoad) => Uri = ToAbsoluteUri(uri).ToString();
    }
    private sealed class NoJs : Microsoft.JSInterop.IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => throw new NotSupportedException("Static rendering must not invoke JS.");
        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken token, object?[]? args) => throw new NotSupportedException("Static rendering must not invoke JS.");
    }
    private sealed class DelayedHandler : HttpMessageHandler
    {
        public TaskCompletionSource<HttpResponseMessage> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Completion.Task.WaitAsync(cancellationToken);
    }
    private sealed class TwoInspectionHandler : HttpMessageHandler
    {
        public TaskCompletionSource[] Entered { get; } = [new(TaskCreationOptions.RunContinuationsAsynchronously), new(TaskCreationOptions.RunContinuationsAsynchronously)];
        public TaskCompletionSource<HttpResponseMessage>[] Completion { get; } = [new(TaskCreationOptions.RunContinuationsAsynchronously), new(TaskCreationOptions.RunContinuationsAsynchronously)];
        private int _count;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var index = Interlocked.Increment(ref _count) - 1;
            Entered[index].TrySetResult();
            return Completion[index].Task.WaitAsync(cancellationToken);
        }
    }
    private sealed class MappingHandler : HttpMessageHandler
    {
        public PipelineDefinition? Saved;
        public bool IncludePlugin;
        public ParsedDataSampleRequestViewModel? LastInspect;
        public ParsedDataPreviewRequestViewModel? LastPreview;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            object result;
            if (request.RequestUri!.AbsolutePath == "/api/modules")
                result = IncludePlugin ? new ModuleViewModel[] { new("regex-replace-transform", "Replace text by pattern", "Transform", "Plugin value transform", [], [], [], []) } : [];
            else if (request.RequestUri.AbsolutePath.EndsWith("/inspect", StringComparison.Ordinal))
            {
                var body = await request.Content!.ReadFromJsonAsync<ParsedDataSampleRequestViewModel>(ct);
                LastInspect = body;
                result = ParsedDataMapping.Inspect(body!.Text, body.Format, body.RecordPath, ct);
            }
            else if (request.RequestUri.AbsolutePath.EndsWith("/preview", StringComparison.Ordinal))
            {
                var body = await request.Content!.ReadFromJsonAsync<ParsedDataPreviewRequestViewModel>(ct);
                LastPreview = body;
                result = new ParsedDataPreviewViewModel(await ParsedDataMapping.MapAsync(body!.MappingJson, body.ParsedData, body.Format, ct,
                    ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context));
            }
            else if (request.Method == HttpMethod.Post)
            {
                Saved = FlowMappings.MapPipeline((await request.Content!.ReadFromJsonAsync<CreateFlowRequest>(Options, ct))!);
                result = FlowMappings.MapFlow(Saved);
            }
            else if (request.RequestUri.AbsolutePath.Contains("config-values", StringComparison.Ordinal)) result = Array.Empty<string>();
            else throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(result, result.GetType(), options: Options) };
        }
    }
}
