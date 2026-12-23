using System.Collections;
using System.Reflection;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Mulse.Modules.BuiltIn.Render;
using Mulse.Modules.Mapping;
using Mulse.Modules.Orchestration;
using Mulse.Ui.Components.Shared;
using Mulse.Ui.Models;

namespace Service.Tests;

public sealed class RenderPipelineUiTests
{
    private static readonly ModuleViewModel[] Modules =
    [
        new("first", "First renderer", "Render", "First stage", [new("option", "Stage option", "Native option", false, "Text", "default", [])], [], [], []),
        new("second", "Second renderer", "Render", "Second stage", [], [], [], []),
        new("delivery", "Delivery", "Deliver", "Destination", [new("path", "Destination path", "Native path", true, "Text", "default-path", [])], [], [], []),
        new("structured-xml-map-render", "Structured XML map", "Render", "XML mapping", [], [], [], []),
        new("render-pipeline", "Pipeline", "Render", "Pipeline", [new("stagesJson", "Stages", "Stages", true, "TextArea", "[]", [])], [], [], [])
    ];
    private static object? Invoke(object instance, string name, params object?[] args) => instance.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(instance, args);
    private static void Set(object instance, string name, object? value) => instance.GetType().GetProperty(name)!.SetValue(instance, value);
    private static FieldInfo Field(object instance, string name) => instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static object[] Items(object instance, string name) => ((IEnumerable)Field(instance, name).GetValue(instance)!).Cast<object>().ToArray();
    private static async Task<string> Render<T>(Dictionary<string, object?> parameters) where T : IComponent
    {
        using var http = new HttpClient { BaseAddress = new Uri("http://localhost/") };
        await using var services = new ServiceCollection().AddLogging().AddSingleton<Microsoft.JSInterop.IJSRuntime, NoJs>()
            .AddSingleton<Mulse.Ui.Services.IMulseApiClient>(new Mulse.Ui.Services.MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () => (await renderer.RenderComponentAsync<T>(ParameterView.FromDictionary(parameters))).ToHtmlString());
    }
    private static string Source()
    {
        XNamespace ns = "http://schemas.microsoft.com/BizTalk/2003/DesignerData";
        XElement P(string key, string value) => new(ns + "Property", new XAttribute("Name", key), new XAttribute("Value", value));
        XElement N(string type, string name, params object[] children) => new(ns + "Element", new XAttribute("Type", type), P("Name", name), children);
        var source = new XElement(ns + "MetaModel", N("ServiceDeclaration", "Scratch", N("ServiceBody", "Body",
            N("Send", "Native outbound", P("PortName", "out"), P("MessageName", "request")),
            N("Send", "Native reply", P("PortName", "input"), P("MessageName", "response"), P("OperationMessageName", "Response")))));
        return JsonSerializer.Serialize(OdxProgramReader.Read("<?xml version='1.0'?>" + source), JsonSerializerOptions.Web);
    }

    [Fact]
    public async Task VisualStagesAddSelectReorderSaveReopenAndExecuteInAScratchFlow()
    {
        var editor = new RenderPipelineEditor(); string saved = "[]";
        Set(editor, "Value", saved); Set(editor, "Modules", Modules);
        Set(editor, "ValueChanged", EventCallback.Factory.Create<string>(new object(), value => saved = value));
        Invoke(editor, "OnParametersSet");
        await (Task)Invoke(editor, "Add")!;
        var first = Items(editor, "_stages")[0];
        await (Task)Invoke(editor, "ChangeModule", first, "first")!;
        await (Task)Invoke(editor, "Add")!;
        var second = Items(editor, "_stages")[1];
        await (Task)Invoke(editor, "ChangeModule", second, "second")!;
        await (Task)Invoke(editor, "Move", second, -1)!;
        var parsed = RenderPipelineDefinition.Read(saved);
        Assert.Equal(new[] { "second", "first" }, parsed.Select(stage => stage.Module)); Assert.Equal("default", parsed[1].Settings["option"]);
        var reopened = new RenderPipelineEditor();
        Set(reopened, "Value", saved); Set(reopened, "Modules", Modules); Invoke(reopened, "OnParametersSet");
        var reopenedStages = RenderPipelineDefinition.Read(reopened.Value);
        Assert.Equal(parsed.Select(stage => stage.Module), reopenedStages.Select(stage => stage.Module));
        Assert.Equal(parsed[1].Settings["option"], reopenedStages[1].Settings["option"]);
        var html = await Render<RenderPipelineEditor>(new() { ["Value"] = saved, ["Modules"] = Modules });
        Assert.Contains("aria-label=\"Renderer pipeline mapping views\"", html);
        Assert.Contains("Protocol", html); Assert.Contains("Design", html); Assert.Contains("Source", html); Assert.Contains("Test", html);
        Assert.Contains("Move stage earlier", html); Assert.Contains("Add renderer stage", html); Assert.Contains("Stage option", html);
        Assert.DoesNotContain("render-pipeline (render-pipeline)", html);

        var visited = new List<string>(); var delivered = new List<IntegrationBatch>();
        var input = new IntegrationBatch([new("input", BinaryData.FromString("value"), "text/plain", new Dictionary<string, string>())]);
        var catalog = new FakeExecutableModuleCatalog().AddFetch(DelegateModuleFactory.Fetch("fetch", input)).AddParse(DelegateModuleFactory.PassthroughParse("parse"))
            .AddRender(new DelegateRenderModule("second", (_, batch, _, _) =>
            {
                visited.Add("second"); return Task.FromResult(new IntegrationBatch([batch.Payloads[0] with { Content = BinaryData.FromString("second-output") }]));
            }))
            .AddRender(new DelegateRenderModule("first", (_, batch, step, _) =>
            {
                Assert.Equal("second-output", batch.Payloads.Single().GetText()); Assert.Equal("default", step.Settings["option"]); visited.Add("first"); return Task.FromResult(batch);
            })).AddDeliver(DelegateModuleFactory.Deliver("deliver", delivered));
        await using var provider = new ServiceCollection().AddSingleton<IModuleCatalog>(catalog).BuildServiceProvider();
        catalog.AddRender(new RenderPipelineModule(new Service.Modules.RenderModuleInvoker(provider)));
        var flow = new PipelineDefinition { Id = "scratch", Enabled = true,
            Fetches = [new() { Id = "f", Fetch = new() { Module = "fetch" } }], Parses = [new() { Id = "p", FetchNodeIds = ["f"], Parse = new() { Module = "parse" } }],
            Deliveries = [new() { Render = new() { Module = "render-pipeline", Settings = new() { ["stagesJson"] = saved } }, Delivers = [new() { Deliver = new() { Module = "deliver" } }] }] };
        var runtime = new FlowRuntime(new FakeFlowDefinitionService(flow), catalog, new InMemoryFlowOrchestrationStateStore(), new InMemoryFlowRetryStateStore(),
            new ConfigValueResolver(new FakeRuntimeConfigurationStore(new())), TimeProvider.System, NullLogger<FlowRuntime>.Instance);
        Assert.Equal(FlowExecutionOutcome.Completed, (await runtime.ExecuteAsync("scratch", TestContext.Current.CancellationToken)).Outcome);
        Assert.Equal(new[] { "second", "first" }, visited); Assert.Equal("second-output", delivered.Single().Payloads.Single().GetText());
        await (Task)Invoke(editor, "Remove", first)!; Assert.Single(RenderPipelineDefinition.Read(saved));
    }

    [Fact]
    public async Task PipelinePreviewRequiresExplicitTrustAcknowledgementForStructuredTransforms()
    {
        var mapping = JsonSerializer.Serialize(new ParsedDataMap
        {
            Fields = [new ParsedDataFieldMap
            {
                Kind = "Transform", TargetPath = "/id", TransformModule = "trusted-transform",
                TransformInputs = [new() { SourcePath = "xml:/Input/@id" }]
            }]
        }, JsonSerializerOptions.Web);
        var stages = JsonSerializer.Serialize(new[]
        {
            new RenderPipelineStage("structured-xml-map-render", new Dictionary<string, string> { ["mappingJson"] = mapping, ["shapeJson"] = "{}" })
        }, JsonSerializerOptions.Web);
        var html = await Render<XmlMapPreview>(new()
        {
            ["Module"] = "render-pipeline",
            ["Settings"] = new Dictionary<string, string> { ["stagesJson"] = stages }
        });
        Assert.Contains("I trust and allow configured transform plugins to execute for this preview", html);
        var cases = JsonSerializer.Serialize(new[]
        {
            new RenderDispatchCase { Value = "selected", Module = "structured-xml-map-render", Settings = new Dictionary<string, string> { ["mappingJson"] = mapping } }
        }, JsonSerializerOptions.Web);
        var dispatchHtml = await Render<XmlMapPreview>(new()
        {
            ["Module"] = "render-dispatch",
            ["Settings"] = new Dictionary<string, string> { ["metadataKey"] = "map", ["casesJson"] = cases }
        });
        Assert.Contains("I trust and allow configured transform plugins to execute for this preview", dispatchHtml);
    }

    [Fact]
    public async Task PipelinePreview_UsesStableOwnerAcrossReconstructedSettings()
    {
        using var http = new HttpClient { BaseAddress = new Uri("http://localhost/") };
        var activator = new PreviewActivator();
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IComponentActivator>(activator)
            .AddSingleton<Microsoft.JSInterop.IJSRuntime, NoJs>()
            .AddSingleton<Mulse.Ui.Services.IMulseApiClient>(new Mulse.Ui.Services.MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var first = new object();
            var second = new object();
            const string stages = "[{\"module\":\"first\",\"settings\":{}}]";
            await renderer.RenderComponentAsync<RenderPipelineEditor>(ParameterView.FromDictionary(new Dictionary<string, object?>
                { ["Owner"] = first, ["Value"] = stages, ["Modules"] = Modules }));
            var preview = Assert.IsType<XmlMapPreview>(activator.Preview);
            var sample = typeof(XmlMapPreview).GetField("_sample", BindingFlags.Instance | BindingFlags.NonPublic)!;
            sample.SetValue(preview, "<First />");
            await activator.Pipeline!.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Owner"] = first }));
            Assert.Same(preview, activator.Preview);
            Assert.Equal("<First />", sample.GetValue(preview));
            await activator.Pipeline.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Owner"] = second }));
            Assert.Equal("", sample.GetValue(preview));
            await activator.Pipeline.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Owner"] = first }));
            Assert.Equal("<First />", sample.GetValue(preview));
        });
    }

    [Fact]
    public async Task DispatchOwnerSwitchWithIdenticalCases_ClearsHistoryAndStaleReviews()
    {
        const string casesJson = "[{\"value\":\"North\",\"module\":\"first\",\"settings\":{\"option\":\"original\"}}]";
        var firstSettings = new Dictionary<string, string> { ["casesJson"] = casesJson };
        var editor = new RenderDispatchEditor();
        Set(editor, "Settings", firstSettings); Set(editor, "Modules", Modules); Invoke(editor, "OnParametersSet");
        var choice = Items(editor, "_choices").Single();
        await (Task)Invoke(editor, "SetSetting", choice, "option", "changed")!;
        var identicalCases = firstSettings["casesJson"];
        Assert.NotEmpty(Items(editor, "_undo"));
        var secondSettings = new Dictionary<string, string> { ["casesJson"] = identicalCases };
        choice = Items(editor, "_choices").Single();
        Invoke(editor, "RequestRemove", choice);
        await (Task)Invoke(editor, "ChangeModule", choice, new ChangeEventArgs { Value = "second" })!;
        Assert.NotNull(Field(editor, "_pendingRemoval").GetValue(editor));
        Assert.NotNull(Field(editor, "_pendingChoice").GetValue(editor));

        Set(editor, "Settings", secondSettings);
        Invoke(editor, "OnParametersSet");
        Assert.Empty(Items(editor, "_undo"));
        Assert.Null(Field(editor, "_pendingRemoval").GetValue(editor));
        Assert.Null(Field(editor, "_pendingChoice").GetValue(editor));
        await (Task)Invoke(editor, "ConfirmRemovalAsync")!;
        await (Task)Invoke(editor, "ConfirmModuleChange")!;
        Assert.Equal(identicalCases, firstSettings["casesJson"]);
        Assert.Equal(identicalCases, secondSettings["casesJson"]);
    }

    [Fact]
    public async Task DispatchRejectsStaleChoicesAndTopSettingsAcrossOwnerAndAncestorChanges()
    {
        const string casesJson = "[{\"value\":\"North\",\"module\":\"first\",\"settings\":{\"option\":\"original\"}}]";
        var first = new Dictionary<string, string> { ["casesJson"] = casesJson, ["metadataKey"] = "route" };
        var second = new Dictionary<string, string>(first);
        var workspace = new MappingWorkspaceSession(); workspace.BeginDraft("dispatch revision");
        var editor = new RenderDispatchEditor();
        Set(editor, "Settings", first); Set(editor, "Modules", Modules); Set(editor, "Workspace", workspace);
        Invoke(editor, "OnParametersSet");
        var old = Items(editor, "_choices").Single();
        first["metadataKey"] = "external";
        await (Task)Invoke(editor, "SetSetting", old, "option", "stale")!;
        await (Task)Invoke(editor, "SetTopSetting", first, "metadataKey", "stale")!;
        Assert.Equal(casesJson, first["casesJson"]);
        Assert.Equal("external", first["metadataKey"]);
        Invoke(editor, "OnParametersSet");
        var current = Items(editor, "_choices").Single();
        Assert.NotSame(old, current);
        workspace.RecordMutation(workspace.Root.Identity);
        workspace.RecordMutation(workspace.Root.Identity);
        await (Task)Invoke(editor, "SetSetting", current, "option", "stale")!;
        Assert.Equal(casesJson, first["casesJson"]);
        Invoke(editor, "OnParametersSet");
        Assert.NotSame(current, Items(editor, "_choices").Single());
        Set(editor, "Settings", second); Invoke(editor, "OnParametersSet");
        await (Task)Invoke(editor, "SetTopSetting", first, "metadataKey", "stale")!;
        Assert.Equal("route", second["metadataKey"]);
        Assert.Equal("external", first["metadataKey"]);
        var replacement = new MappingWorkspaceSession(); replacement.BeginDraft("replacement");
        current = Items(editor, "_choices").Single();
        Set(editor, "Workspace", replacement);
        await (Task)Invoke(editor, "SetSetting", current, "option", "stale")!;
        Assert.Equal(casesJson, second["casesJson"]);
        Invoke(editor, "OnParametersSet");
        Assert.NotSame(current, Items(editor, "_choices").Single());
    }

    [Fact]
    public async Task PipelineOwnerSwitchWithIdenticalStages_ClearsHistoryAndStaleReviews()
    {
        const string stages = "[{\"module\":\"first\",\"settings\":{\"option\":\"original\"}}]";
        var firstOwner = new object();
        var savedFirstOwner = stages;
        var editor = new RenderPipelineEditor();
        Set(editor, "Owner", firstOwner); Set(editor, "Value", stages); Set(editor, "Modules", Modules);
        Set(editor, "ValueChanged", EventCallback.Factory.Create<string>(new object(), value => savedFirstOwner = value));
        Invoke(editor, "OnParametersSet");
        await (Task)Invoke(editor, "Add")!;
        var identicalStages = editor.Value;
        Assert.NotEmpty(Items(editor, "_undo"));
        var stage = Items(editor, "_stages")[0];
        await (Task)Invoke(editor, "ChangeModule", stage, "second")!;
        Invoke(editor, "RequestRemove", stage);
        Assert.NotNull(Field(editor, "_pendingStage").GetValue(editor));
        Assert.NotNull(Field(editor, "_pendingRemoval").GetValue(editor));

        Set(editor, "Owner", new object());
        Set(editor, "Value", identicalStages);
        Invoke(editor, "OnParametersSet");
        Assert.Empty(Items(editor, "_undo"));
        Assert.Null(Field(editor, "_pendingStage").GetValue(editor));
        Assert.Null(Field(editor, "_pendingRemoval").GetValue(editor));
        await (Task)Invoke(editor, "ConfirmModuleChange")!;
        await (Task)Invoke(editor, "ConfirmRemovalAsync")!;
        Assert.Equal(identicalStages, editor.Value);
        Assert.Equal(identicalStages, savedFirstOwner);
    }

    [Fact]
    public async Task PipelineRejectsStaleStageCallbacksAndReviewsWhenAuthoritativeSourceChanges()
    {
        const string original = "[{\"module\":\"first\",\"settings\":{\"option\":\"original\"}}]";
        const string replacement = "[{\"module\":\"second\",\"settings\":{}}]";
        var owner = new Dictionary<string, string> { ["stagesJson"] = original, ["other"] = "keep" };
        var editor = new RenderPipelineEditor();
        Set(editor, "Owner", owner); Set(editor, "Value", original); Set(editor, "Modules", Modules);
        Set(editor, "ValueChanged", EventCallback.Factory.Create<string>(new object(), value => owner["stagesJson"] = value));
        Invoke(editor, "OnParametersSet");
        var stage = Items(editor, "_stages").Single();
        Invoke(editor, "RequestRemove", stage);
        await (Task)Invoke(editor, "ChangeModule", stage, "second")!;
        owner["stagesJson"] = replacement;
        await (Task)Invoke(editor, "PersistChild", stage)!;
        await (Task)Invoke(editor, "ConfirmModuleChange")!;
        await (Task)Invoke(editor, "ConfirmRemovalAsync")!;
        await (Task)Invoke(editor, "Add")!;
        Assert.Equal(replacement, owner["stagesJson"]);
        Assert.Equal("keep", owner["other"]);
        Set(editor, "Value", replacement); Invoke(editor, "OnParametersSet");
        await (Task)Invoke(editor, "PersistChild", stage)!;
        Assert.Equal(replacement, owner["stagesJson"]);
        Assert.Contains("stage changed", Assert.IsType<string>(Field(editor, "_error").GetValue(editor)));
    }

    [Fact]
    public async Task PipelineAncestorRevisionAndWorkspaceReplacementInvalidateOldStages()
    {
        const string stages = "[{\"module\":\"first\",\"settings\":{}}]";
        var owner = new Dictionary<string, string> { ["stagesJson"] = stages };
        var workspace = new MappingWorkspaceSession(); workspace.BeginDraft("pipeline revision");
        var editor = new RenderPipelineEditor();
        Set(editor, "Owner", owner); Set(editor, "Value", stages); Set(editor, "Modules", Modules); Set(editor, "Workspace", workspace);
        Set(editor, "ValueChanged", EventCallback.Factory.Create<string>(new object(), value => owner["stagesJson"] = value));
        Invoke(editor, "OnParametersSet");
        var oldStage = Items(editor, "_stages").Single();
        workspace.RecordMutation(workspace.Root.Identity);
        workspace.RecordMutation(workspace.Root.Identity);
        await (Task)Invoke(editor, "PersistChild", oldStage)!;
        Assert.Equal(stages, owner["stagesJson"]);
        Invoke(editor, "OnParametersSet");
        Assert.NotSame(oldStage, Items(editor, "_stages").Single());
        await (Task)Invoke(editor, "PersistChild", oldStage)!;
        Assert.Equal(stages, owner["stagesJson"]);
        var currentStage = Items(editor, "_stages").Single();
        var replacement = new MappingWorkspaceSession(); replacement.BeginDraft("replacement");
        Set(editor, "Workspace", replacement);
        await (Task)Invoke(editor, "PersistChild", currentStage)!;
        Assert.Equal(stages, owner["stagesJson"]);
        Invoke(editor, "OnParametersSet");
        Assert.NotSame(currentStage, Items(editor, "_stages").Single());
    }

    [Theory]
    [InlineData("[{\"module\":\"first\",\"Module\":\"second\",\"settings\":{}}]")]
    [InlineData("[{\"module\":\"first\",\"settings\":{\"option\":\"a\",\"Option\":\"b\"}}]")]
    public async Task PipelineDuplicatePropertiesRemainSourceOnlyAndUnchanged(string source)
    {
        var owner = new Dictionary<string, string> { ["stagesJson"] = source };
        var workspace = new MappingWorkspaceSession(); workspace.BeginDraft("pipeline ambiguity");
        var editor = new RenderPipelineEditor();
        Set(editor, "Owner", owner); Set(editor, "Value", source); Set(editor, "Modules", Modules); Set(editor, "Workspace", workspace);
        Set(editor, "ValueChanged", EventCallback.Factory.Create<string>(new object(), value => owner["stagesJson"] = value));
        Invoke(editor, "OnParametersSet");
        var scope = Assert.IsType<MappingOwnerScope>(Field(editor, "_workspaceScope").GetValue(editor));
        Assert.Equal(MappingCapabilityStatus.SourceOnly, workspace.GetCapability(scope.Identity, "EditStages").Status);
        Assert.Contains("duplicate", Assert.IsType<string>(Field(editor, "_error").GetValue(editor)), StringComparison.OrdinalIgnoreCase);
        await (Task)Invoke(editor, "Add")!;
        Assert.Equal(source, owner["stagesJson"]);
        await (Task)Invoke(editor, "ReplaceJson", new ChangeEventArgs { Value = "[]" })!;
        Assert.Equal("[]", owner["stagesJson"]);
    }

    [Fact]
    public async Task NestedDispatchPipelineEdit_PreservesParentPolicyAndSiblingSettingsAfterReopen()
    {
        const string stages = "[{\"module\":\"first\",\"settings\":{\"option\":\"original\"}}]";
        const string updatedStages = "[{\"module\":\"second\",\"settings\":{}},{\"module\":\"first\",\"settings\":{\"option\":\"kept\"}}]";
        var settings = new Dictionary<string, string>
        {
            ["metadataKey"] = "MapName",
            ["batchMode"] = "PerSelection",
            ["casesJson"] = JsonSerializer.Serialize(new[]
            {
                new RenderDispatchCase { Value = "North", Module = "render-pipeline", Settings = new() { ["stagesJson"] = stages, ["custom"] = "keep" } },
                new RenderDispatchCase { Value = "South", Module = "xml-mapping-render", Settings = new() { ["mappingJson"] = "{}", ["custom"] = "sibling" } }
            }, JsonSerializerOptions.Web)
        };
        var editor = new RenderDispatchEditor();
        Set(editor, "Settings", settings); Set(editor, "Modules", Modules); Invoke(editor, "OnParametersSet");
        var choice = Items(editor, "_choices")[0];
        await (Task)Invoke(editor, "SetSetting", choice, "stagesJson", updatedStages)!;

        var savedChoices = RenderDispatchDefinition.Read(settings["casesJson"]);
        Assert.Equal(new[] { "North", "South" }, savedChoices.Select(item => item.Value));
        Assert.Equal("PerSelection", settings["batchMode"]);
        Assert.Equal("MapName", settings["metadataKey"]);
        Assert.Equal(updatedStages, savedChoices[0].Settings["stagesJson"]);
        Assert.Equal("keep", savedChoices[0].Settings["custom"]);
        Assert.Equal("{}", savedChoices[1].Settings["mappingJson"]);
        Assert.Equal("sibling", savedChoices[1].Settings["custom"]);

        var reopened = new RenderDispatchEditor();
        var reopenedSettings = new Dictionary<string, string>(settings);
        Set(reopened, "Settings", reopenedSettings); Set(reopened, "Modules", Modules); Invoke(reopened, "OnParametersSet");
        var reopenedChoices = RenderDispatchDefinition.Read(reopenedSettings["casesJson"]);
        Assert.Equal(new[] { "North", "South" }, reopenedChoices.Select(item => item.Value));
        Assert.Equal(updatedStages, reopenedChoices[0].Settings["stagesJson"]);
        Assert.Equal("sibling", reopenedChoices[1].Settings["custom"]);
        Assert.Equal("PerSelection", reopenedSettings["batchMode"]);
    }

    [Fact]
    public async Task VisualSendSelectionUsesSourceNamesExcludesRepliesAndPreservesStagesOnDeliveryChange()
    {
        var settings = new Dictionary<string, string> { ["programJson"] = Source(), ["sendsJson"] = "[]" };
        var editor = new OdxSendEditor(); Set(editor, "Settings", settings); Set(editor, "Modules", Modules); Invoke(editor, "OnParametersSet");
        Assert.Single(Items(editor, "_targets")); await (Task)Invoke(editor, "Add")!;
        var send = Items(editor, "_sends").Single(); await (Task)Invoke(editor, "ChangeModule", send, "delivery")!;
        await (Task)Invoke(editor, "ChangePipeline", send, "[{\"module\":\"first\",\"settings\":{\"option\":\"custom\"}}]")!;
        await (Task)Invoke(editor, "SetResponse", send, "true")!;
        var saved = OdxSendBindings.Read(settings["sendsJson"]).Single(); Assert.Equal("default-path", saved.Settings["path"]); Assert.Single(saved.Pipeline);
        Assert.Equal("true", saved.Settings["expectsResponse"]);
        var html = await Render<OdxSendEditor>(new() { ["Settings"] = settings, ["Modules"] = Modules });
        Assert.Contains("Native outbound", html); Assert.DoesNotContain("Native reply", html); Assert.Contains("Destination path", html); Assert.Contains("Add renderer stage", html);
        Assert.Contains("Capture transport response", html);
        await (Task)Invoke(editor, "ChangeModule", send, "DELIVERY")!;
        Assert.Equal("custom", OdxSendBindings.Read(settings["sendsJson"]).Single().Pipeline[0].Settings["option"]);
        var before = settings["sendsJson"];
        await (Task)Invoke(editor, "ChangePipeline", send, "[null]")!;
        Invoke(editor, "OnParametersSet"); Assert.Equal(before, settings["sendsJson"]);
        Assert.Equal("[null]", send.GetType().GetProperty("PipelineDraft")!.GetValue(send));
        await (Task)Invoke(editor, "ChangePipeline", send, "[]")!; Assert.Empty(OdxSendBindings.Read(settings["sendsJson"]).Single().Pipeline);
        await (Task)Invoke(editor, "Remove", send)!; Assert.Empty(OdxSendBindings.Read(settings["sendsJson"]));
    }

    [Theory]
    [InlineData("[null]")]
    [InlineData("not-json")]
    [InlineData("[{\"module\":\"first\",\"settings\":{},\"ignored\":true}]")]
    public async Task InvalidStagesRemainVisibleAndAreNotReplaced(string value)
    {
        var html = await Render<RenderPipelineEditor>(new() { ["Value"] = value, ["Modules"] = Modules });
        Assert.Contains("Original JSON is preserved", html); Assert.DoesNotContain("Add renderer stage", html);
        Assert.Throws<ArgumentException>(() => RenderPipelineDefinition.Read(value));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(32, false)]
    [InlineData(33, true)]
    public void PipelineLimitsMatchRuntime(int count, bool reject)
    {
        var json = JsonSerializer.Serialize(Enumerable.Range(0, count).Select(_ => new RenderPipelineStage("first", new Dictionary<string, string>())), JsonSerializerOptions.Web);
        if (reject) Assert.Throws<ArgumentException>(() => RenderPipelineDefinition.Read(json)); else Assert.Equal(count, RenderPipelineDefinition.Read(json).Count);
    }

    [Fact]
    public async Task PipelineFailureStopsLaterStagesAndDoesNotDeliver()
    {
        var invoker = new FailingInvoker(); var module = new RenderPipelineModule(invoker);
        var step = new ModuleStepDefinition { Module = "render-pipeline", Settings = new() { ["stagesJson"] = "[{\"module\":\"first\",\"settings\":{}},{\"module\":\"second\",\"settings\":{}}]" } };
        await Assert.ThrowsAsync<IOException>(() => module.RenderAsync(new("scratch", "run", DateTimeOffset.UtcNow), IntegrationBatch.Empty, step, TestContext.Current.CancellationToken));
        Assert.Equal(new[] { "first" }, invoker.Calls);
        step.Settings["stagesJson"] = "[{\"module\":\"render-pipeline\",\"settings\":{}}]";
        await Assert.ThrowsAsync<ArgumentException>(() => module.RenderAsync(new("scratch", "run", DateTimeOffset.UtcNow), IntegrationBatch.Empty, step, TestContext.Current.CancellationToken));
        Assert.Single(invoker.Calls);
    }
    private sealed class PreviewActivator : IComponentActivator
    {
        public RenderPipelineEditor? Pipeline { get; private set; }
        public XmlMapPreview? Preview { get; private set; }
        public IComponent CreateInstance(Type type)
        {
            var component = (IComponent)Activator.CreateInstance(type)!;
            if (component is RenderPipelineEditor pipeline) Pipeline = pipeline;
            if (component is XmlMapPreview preview) Preview = preview;
            return component;
        }
    }
    private sealed class NoJs : Microsoft.JSInterop.IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => throw new NotSupportedException("Static rendering does not execute JavaScript.");
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken token, object?[]? args) => throw new NotSupportedException("Static rendering does not execute JavaScript.");
    }
    private sealed class FailingInvoker : IRenderModuleInvoker
    {
        public List<string> Calls { get; } = [];
        public Task<IntegrationBatch> RenderAsync(string id, FlowExecutionContext context, IntegrationBatch batch, IReadOnlyDictionary<string, string> settings, CancellationToken token)
        { Calls.Add(id); throw new IOException("Synthetic stage failure"); }
    }
}
