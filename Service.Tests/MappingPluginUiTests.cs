using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Mulse.Ui.Components.Shared;
using Mulse.Ui.Models;
using Mulse.Ui.Services;
using Service.Mapping;

namespace Service.Tests;

public sealed class MappingPluginUiTests
{
    private static readonly ModuleViewModel Plugin = new("custom-map", "Custom mapping", "Transform", "Custom mapping", [], [], [], [], SupportsDataContract: true);
    private static ModuleDataShapeViewModel Scalar => new("String", false, []);
    private static ModuleDataShapeViewModel Item => new("Object", true, [new("sku", false, Scalar)]);
    private static ModuleDataShapeViewModel Output => new("Object", false, [new("rows", false, new("Array", true, [], Item))]);
    private static ModuleDataContractResponseViewModel Contract => new(Plugin.Id, "custom-package", new string('a', 64), new(1, Item, Output));

    [Theory]
    [InlineData("owner")]
    [InlineData("module")]
    [InlineData("snapshot")]
    [InlineData("view")]
    [InlineData("parent")]
    public async Task DelayedContractCannotBeReviewedAfterItsOwnerModuleSnapshotOrViewChanges(string change)
    {
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = Client((_, token) => response.Task.WaitAsync(token));
        using var panel = Component<ModuleDataContractPanel>(http);
        panel.Owner = new object(); panel.Module = Plugin.Id; panel.Snapshot = "before";
        var reviews = 0; panel.Reviewed = EventCallback.Factory.Create<ModuleDataContractResponseViewModel>(this, _ => reviews++);
        Invoke(panel, "OnParametersSet");
        var refresh = Task(panel, "RefreshAsync");
        switch (change)
        {
            case "owner": panel.Owner = new object(); break;
            case "module": panel.Module = "another-map"; break;
            case "snapshot": panel.Snapshot = "changed"; break;
            case "view": panel.Active = false; break;
            case "parent": panel.MappingEditorActive = false; break;
        }
        response.SetResult(Json(Contract));
        await refresh.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Null(Get(panel, "_response")); Assert.Null(Get(panel, "_error"));
        await Task(panel, "ReviewAsync"); Assert.Equal(0, reviews);
        Invoke(panel, "OnParametersSet"); Assert.False((bool)Get(panel, "_busy")!);
    }

    [Fact]
    public async Task RepeatedDisposalCancelsPendingContractGenerationAndCatalogRequestsWithoutLateMutations()
    {
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = Client((_, token) => response.Task.WaitAsync(token));
        using var panel = Component<ModuleDataContractPanel>(http); panel.Module = Plugin.Id; Invoke(panel, "OnParametersSet");
        var metadata = Task(panel, "RefreshAsync"); panel.Dispose(); panel.Dispose();
        await metadata.WaitAsync(TestContext.Current.CancellationToken); Assert.Null(Get(panel, "_response")); Assert.False((bool)Get(panel, "_busy")!);
        await Task(panel, "RefreshAsync");
        using var scaffold = Component<MappingPluginScaffoldEditor>(http); scaffold.Sample = "{}"; Invoke(scaffold, "OnParametersSet");
        var generated = Task(scaffold, "GenerateAsync"); scaffold.Dispose(); scaffold.Dispose();
        await generated.WaitAsync(TestContext.Current.CancellationToken); Assert.Null(Get(scaffold, "_result")); Assert.False((bool)Get(scaffold, "_busy")!);
        await Task(scaffold, "GenerateAsync");
        using var editor = Component<ParsedDataMappingEditor>(http); editor.Settings = new() { ["mappingJson"] = "{}" }; Invoke(editor, "OnParametersSet");
        var catalog = Task(editor, "RefreshContractModulesAsync"); editor.Dispose(); editor.Dispose();
        await catalog.WaitAsync(TestContext.Current.CancellationToken); Assert.Null(Get(editor, "_refreshedTransforms")); Assert.False((bool)Get(editor, "_busy")!);
        await Task(editor, "RefreshContractModulesAsync");
    }

    [Fact]
    public async Task ContractReviewIsExplicitAndSelectingArrayItemMetadataProvidesRelativeHintsOnly()
    {
        using var http = Client((_, _) => System.Threading.Tasks.Task.FromResult(Json(Contract)));
        using var panel = Component<ModuleDataContractPanel>(http);
        panel.Owner = new object(); panel.Module = Plugin.Id; panel.BoundFingerprint = new string('b', 64);
        ModuleDataContractResponseViewModel? reviewed = null; ModuleDataShapeViewModel? selected = null;
        panel.Reviewed = EventCallback.Factory.Create<ModuleDataContractResponseViewModel>(this, value => reviewed = value);
        panel.ShapeSelected = EventCallback.Factory.Create<ModuleDataShapeViewModel>(this, value => selected = value);
        Invoke(panel, "OnParametersSet"); await Task(panel, "RefreshAsync");
        Assert.Null(reviewed); Assert.Null(selected); Assert.Null(Get(panel, "_error"));
        await Task(panel, "ReviewAsync"); Assert.Equal(Contract.Fingerprint, reviewed!.Fingerprint); Assert.Equal(Plugin.Id, reviewed.ModuleId);
        Set(panel, "_outputIndex", 2); await Task(panel, "SelectShapeAsync");
        Assert.Equal(new[] { "", "/sku" }, ModuleDataContractProjection.RelativePaths(selected!));
        Assert.DoesNotContain(ModuleDataContractProjection.RelativePaths(Output), path => path.Contains("/rows/", StringComparison.Ordinal));
        panel.Snapshot = "new owner snapshot"; await Task(panel, "SelectShapeAsync");
        Assert.Equal(new[] { "", "/sku" }, ModuleDataContractProjection.RelativePaths(selected!));
    }

    [Fact]
    public async Task IncompleteOrInvalidFingerprintsAreExplicitErrorsNotReviewableBindings()
    {
        using var http = Client((_, _) => System.Threading.Tasks.Task.FromResult(Json(Contract with { Fingerprint = new string('z', 64) })));
        using var panel = Component<ModuleDataContractPanel>(http); panel.Module = Plugin.Id;
        Invoke(panel, "OnParametersSet"); await Task(panel, "RefreshAsync");
        Assert.Null(Get(panel, "_response")); Assert.Contains("incompatible", (string)Get(panel, "_error")!);
    }

    [Fact]
    public async Task RootAndNestedExamplesGenerateEditableSourceAndDownloadWithoutPersistingSampleValues()
    {
        var requests = new List<MappingPluginScaffoldRequestViewModel>();
        using var http = Client(async (message, token) =>
        {
            var request = await message.Content!.ReadFromJsonAsync<MappingPluginScaffoldRequestViewModel>(token); requests.Add(request!);
            return Json(MappingPluginScaffold.Generate(new(request!.SampleJson, request.Namespace, request.ClassName, request.ModuleId), token));
        });
        using var editor = Component<MappingPluginScaffoldEditor>(http);
        editor.Owner = new object(); editor.Sample = """{"order":{"id":"PRIVATE-SAMPLE-VALUE","items":[null,{"sku":"A"}]}}""";
        var js = new DownloadJs(); typeof(MappingPluginScaffoldEditor).GetProperty("JS", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(editor, js);
        Invoke(editor, "OnParametersSet");
        var choices = (List<(string Path, JsonObject Value)>)Get(editor, "_choices")!;
        Assert.Contains(choices, choice => choice.Path == "/order/items/1");
        await Task(editor, "GenerateAsync");
        Assert.Equal(editor.Sample, requests.Single().SampleJson);
        var generated = Assert.IsType<MappingPluginScaffoldResponseViewModel>(Get(editor, "_result"));
        Assert.DoesNotContain("PRIVATE-SAMPLE-VALUE", generated.Source); Assert.Empty(js.Downloads);
        await Task(editor, "DownloadAsync");
        var download = Assert.Single(js.Downloads); Assert.Equal("custom-map.zip", download[0]); Assert.Equal("application/zip", download[1]);
        Assert.NotEmpty(Convert.FromBase64String((string)download[2]!));
        var itemIndex = choices.FindIndex(choice => choice.Path == "/order/items/1");
        Invoke(editor, "ScopeChanged", new ChangeEventArgs { Value = itemIndex.ToString(System.Globalization.CultureInfo.InvariantCulture) });
        Assert.Null(Get(editor, "_result")); await Task(editor, "GenerateAsync");
        Assert.Equal("""{"sku":"A"}""", requests.Last().SampleJson);
        var nested = Assert.IsType<MappingPluginScaffoldResponseViewModel>(Get(editor, "_result"));
        Assert.Contains("JsonPropertyName(\"sku\")", nested.Source); Assert.DoesNotContain("JsonPropertyName(\"order\")", nested.Source);
    }

    [Theory]
    [InlineData("{\"x\":1,\"x\":2}")]
    [InlineData("{\"nested\":{\"x\":1,\"x\":2}}")]
    public void DuplicateExamplePropertiesNeverCrashOrOfferPartialGeneration(string sample)
    {
        using var http = Client((_, _) => throw new InvalidOperationException("Invalid examples must never reach generation."));
        using var editor = Component<MappingPluginScaffoldEditor>(http); editor.Sample = sample;
        Invoke(editor, "OnParametersSet");
        Assert.Empty((List<(string, JsonObject)>)Get(editor, "_choices")!);
        Assert.Contains("duplicate", (string)Get(editor, "_error")!);
    }

    [Fact]
    public async Task ChangingGeneratedNamesWhileRequestIsPendingRejectsOldSourceAndAllowsRegeneration()
    {
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously); var calls = 0;
        using var http = Client((_, token) => ++calls == 1 ? response.Task.WaitAsync(token) : System.Threading.Tasks.Task.FromResult(Json(new MappingPluginScaffoldResponseViewModel("new source", "project", "YQ==", "new.zip", []))));
        using var editor = Component<MappingPluginScaffoldEditor>(http); editor.Sample = "{}"; Invoke(editor, "OnParametersSet");
        var pending = Task(editor, "GenerateAsync"); Set(editor, "_className", "NewMap"); Invoke(editor, "Invalidate");
        Assert.False((bool)Get(editor, "_busy")!);
        response.SetResult(Json(new MappingPluginScaffoldResponseViewModel("old source", "project", "YQ==", "old.zip", [])));
        await pending.WaitAsync(TestContext.Current.CancellationToken); Assert.Null(Get(editor, "_result"));
        await Task(editor, "GenerateAsync"); Assert.Equal("new source", Assert.IsType<MappingPluginScaffoldResponseViewModel>(Get(editor, "_result")).Source);
    }

    [Fact]
    public void RepeatedInputOffersOneExplicitNonNullRecordRatherThanGeneratingAnArrayWrapper()
    {
        using var http = Client((_, _) => throw new InvalidOperationException());
        using var editor = Component<MappingPluginScaffoldEditor>(http); editor.Sample = """[null,{"id":"A"},{"id":"B"}]""";
        Invoke(editor, "OnParametersSet");
        var choice = Assert.Single((List<(string Path, JsonObject Value)>)Get(editor, "_choices")!);
        Assert.Equal("/1", choice.Path); Assert.Equal("A", choice.Value["id"]!.GetValue<string>());
    }

    [Fact]
    public async Task RefreshedTypedPluginAppendsNormalChainPreservesConditionsAndSupportsUndoRedo()
    {
        using var http = Client((_, _) => System.Threading.Tasks.Task.FromResult(Json(new[] { Plugin })));
        var settings = new Dictionary<string, string> { ["mappingJson"] = """{"fields":[{"sourcePath":"/order","targetPath":"/summary","conditions":[{"sourcePath":"/enabled","operator":"Equals","valueJson":"true"}],"transformChain":[{"module":"trim-transform"}]}]}""", ["custom"] = "preserved" };
        using var editor = Component<ParsedDataMappingEditor>(http); editor.Settings = settings; Invoke(editor, "OnParametersSet");
        var field = Assert.Single(((ParsedDataMapViewModel)Get(editor, "_map")!).Fields);
        var original = settings["mappingJson"]; Invoke(editor, "SelectMapping", field);
        await Task(editor, "RefreshContractModulesAsync"); Set(editor, "_typedModule", Plugin.Id);
        Invoke(editor, "AddTypedTransform", field, Property(editor, "CurrentScopeOwner"), Contract);
        Assert.Null(Get(editor, "_error")); Assert.Equal("preserved", settings["custom"]);
        Assert.Equal(new[] { "trim-transform", Plugin.Id }, field.TransformChain.Select(step => step.Module));
        Assert.Equal(Contract.Fingerprint, field.TransformChain[1].Settings[ModuleDataContractProjection.FingerprintSetting]);
        Assert.Equal("Previous", Assert.Single(field.TransformChain[1].Inputs).Kind); Assert.Equal("/order", field.SourcePath); Assert.Single(field.Conditions);
        editor.TransformModules = editor.TransformModules.ToArray(); Invoke(editor, "OnParametersSet");
        Assert.Contains((IReadOnlyList<ModuleViewModel>)Property(editor, "AvailableTransforms"), module => module.Id == Plugin.Id);
        Assert.Single((IReadOnlyList<ModuleViewModel>)Get(editor, "_contractModules")!);
        var applied = settings["mappingJson"]; Invoke(editor, "Undo"); Assert.Equal(original, settings["mappingJson"]);
        Invoke(editor, "Redo"); Assert.Equal(applied, settings["mappingJson"]);
        field = Assert.Single(((ParsedDataMapViewModel)Get(editor, "_map")!).Fields); Invoke(editor, "SelectMapping", field); Set(editor, "_typedModule", Plugin.Id);
        editor.SharedInputs = new(); editor.SharedInputs.Set(new object(), "Pending source", "unapplied");
        Invoke(editor, "AddTypedTransform", field, Property(editor, "CurrentScopeOwner"), Contract);
        Assert.Equal(applied, settings["mappingJson"]); Assert.Single(editor.SharedInputs.Entries); Assert.Contains("pending", (string)Get(editor, "_error")!);
    }

    [Fact]
    public async Task ChangedParentCatalogInvalidatesRefreshedContractsAndSelectionsWithoutChangingTheMap()
    {
        using var http = Client((_, _) => System.Threading.Tasks.Task.FromResult(Json(new[] { Plugin })));
        using var editor = Component<ParsedDataMappingEditor>(http); editor.Settings = new() { ["mappingJson"] = "{}" };
        Invoke(editor, "OnParametersSet"); await Task(editor, "RefreshContractModulesAsync");
        Set(editor, "_typedModule", Plugin.Id); Set(editor, "_contractModule", Plugin.Id);
        editor.TransformModules = [Plugin with { DisplayName = "Updated mapping" }]; Invoke(editor, "OnParametersSet");
        Assert.Null(Get(editor, "_refreshedTransforms")); Assert.Empty((IReadOnlyList<ModuleViewModel>)Get(editor, "_contractModules")!);
        Assert.Equal("", Get(editor, "_typedModule")); Assert.Equal("", Get(editor, "_contractModule"));
        Assert.Equal("Updated mapping", Assert.Single((IReadOnlyList<ModuleViewModel>)Property(editor, "AvailableTransforms")).DisplayName);
        Assert.Equal("{}", editor.Settings["mappingJson"]);
    }

    [Fact]
    public void ScopedOutputContractHintsStayTransientAndProjectThroughObjectsButNeverInventRepeats()
    {
        using var http = Client((_, _) => throw new InvalidOperationException());
        var settings = new Dictionary<string, string> { ["mappingJson"] = """{"fields":[{"kind":"Object","sourcePath":"/order","targetPath":"/outer","fields":[{"kind":"Object","sourcePath":"/details","targetPath":"/detailsOut"},{"kind":"Array","sourcePath":"/lines","targetPath":"/linesOut"}]}]}""" };
        using var editor = Component<ParsedDataMappingEditor>(http); editor.Settings = settings; Invoke(editor, "OnParametersSet"); SetView(editor, "Protocol");
        var before = settings["mappingJson"]; var outer = Assert.Single(((ParsedDataMapViewModel)Get(editor, "_map")!).Fields);
        var root = new ModuleDataShapeViewModel("Object", false, [new("order", false, new("Object", false, [new("id", false, Scalar)]))]);
        Invoke(editor, "UseContractInputHints", root, Property(editor, "CurrentScopeOwner"), Invoke(editor, "Snapshot")!);
        Assert.Contains("/order/id", (IReadOnlyList<string>)Property(editor, "VisibleInputFields"));
        Invoke(editor, "OpenChildren", outer);
        Assert.Contains("/id", (IReadOnlyList<string>)Property(editor, "VisibleInputFields"));
        var scoped = new ModuleDataShapeViewModel("Object", false, [new("details", false, new("Object", false, [new("label", false, Scalar)])), new("lines", false, new("Array", true, [], Item))]);
        Invoke(editor, "UseContractInputHints", scoped, Property(editor, "CurrentScopeOwner"), Invoke(editor, "Snapshot")!);
        Invoke(editor, "OpenChildren", outer.Fields[0]); Assert.Contains("/label", (IReadOnlyList<string>)Property(editor, "VisibleInputFields"));
        Invoke(editor, "LeaveScope"); Invoke(editor, "OpenChildren", outer.Fields[1]);
        Assert.DoesNotContain("/sku", (IReadOnlyList<string>)Property(editor, "VisibleInputFields"));
        Invoke(editor, "UseContractInputHints", Item, Property(editor, "CurrentScopeOwner"), Invoke(editor, "Snapshot")!);
        Assert.Contains("/sku", (IReadOnlyList<string>)Property(editor, "VisibleInputFields")); Assert.Equal(before, settings["mappingJson"]);
        settings["mappingJson"] = "{}"; Invoke(editor, "OnParametersSet");
        Assert.Empty((Dictionary<string, IReadOnlyList<string>>)Get(editor, "_contractInputHintsByScope")!);
    }

    [Fact]
    public async Task DeveloperCapabilitiesAreCollapsedAndDoNotGenerateOrInspectDuringInitialRendering()
    {
        using var http = Client((_, _) => throw new InvalidOperationException("Initial rendering must never inspect or generate plugins."));
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).AddSingleton<IJSRuntime>(new DownloadJs()).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var rendered = await renderer.RenderComponentAsync<ParsedDataMappingEditor>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Settings"] = new Dictionary<string, string> { ["mappingJson"] = "{}" }, ["TransformModules"] = new[] { Plugin } }));
            var html = rendered.ToHtmlString();
            Assert.Matches("<details(?![^>]*\\bopen\\b)[^>]*>\\s*<summary>Build a custom mapping plugin \\(developer\\)</summary>", html);
            Assert.Matches("<details(?![^>]*\\bopen\\b)[^>]*>\\s*<summary[^>]*>Use an installed module(?:'|&#x27;|&#39;)s output structure</summary>", html);
            Assert.Contains("No code is compiled, installed or executed here", html);
        });
    }

    private static T Component<T>(HttpClient http) where T : ComponentBase, new()
    {
        var component = new T(); typeof(T).GetProperty("ApiClient", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(component, new MulseApiClient(http)); return component;
    }
    private static HttpClient Client(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) => new(new Handler(respond)) { BaseAddress = new Uri("http://localhost/") };
    private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    private static object? Invoke(object component, string method, params object?[] args) => component.GetType().GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(component, args);
    private static Task Task(object component, string method) => (Task)Invoke(component, method)!;
    private static FieldInfo Field(object component, string name) => component.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!;
    private static object? Get(object component, string name) => Field(component, name).GetValue(component);
    private static void Set(object component, string name, object? value) => Field(component, name).SetValue(component, value);
    private static object Property(object component, string name) => component.GetType().GetProperty(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(component)!;
    private static void SetView(ParsedDataMappingEditor editor, string view) => Set(editor, "_view", Enum.Parse(Field(editor, "_view").FieldType, view));
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, TestContext.Current.CancellationToken);
            return await respond(request, linked.Token);
        }
    }
#pragma warning disable BL0016 // These test doubles do not invoke JavaScript.
    private sealed class DownloadJs : IJSRuntime
    {
        public List<object?[]> Downloads { get; } = [];
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => InvokeAsync<TValue>(identifier, TestContext.Current.CancellationToken, args);
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            cancellationToken.ThrowIfCancellationRequested(); Assert.Equal("import", identifier); return ValueTask.FromResult((TValue)(object)new DownloadModule(Downloads));
        }
        private sealed class DownloadModule(List<object?[]> downloads) : IJSObjectReference
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => InvokeAsync<TValue>(identifier, TestContext.Current.CancellationToken, args);
            public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
            {
                cancellationToken.ThrowIfCancellationRequested(); Assert.Equal("downloadFile", identifier); downloads.Add(args!); return ValueTask.FromResult(default(TValue)!);
            }
        }
    }
#pragma warning restore BL0016
}
