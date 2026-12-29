using System.Collections;
using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Mulse.Ui.Components.Pages;
using Mulse.Ui.Components.Shared;
using Mulse.Ui.Models;
using Mulse.Ui.Services;
using Service.Models;

namespace Service.Tests;

public sealed class XmlMappingUiTests
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    [Theory]
    [InlineData("{\"targetRoot\":\"A\",\"TargetRoot\":\"B\"}")]
    [InlineData("{\"fields\":[{\"sourcePath\":\"/a\",\"SourcePath\":\"/b\",\"targetPath\":\"value\"}]}")]
    public void AmbiguousXmlMapping_RemainsSourceOnlyUntilRepaired(string source)
    {
        var workspace = new MappingWorkspaceSession();
        workspace.BeginDraft("xml");
        var editor = new XmlMappingEditor { Value = source, MappingWorkspace = workspace, ParentOwnerScope = workspace.Root };
        Invoke(editor, "OnParametersSet");

        Assert.Equal(source, editor.Value);
        Assert.Null(Field(editor, "_map").GetValue(editor));
        Assert.Contains("duplicate property", Assert.IsType<string>(Field(editor, "_error").GetValue(editor)));
        var scope = Assert.IsType<MappingOwnerScope>(Field(editor, "_workspaceScope").GetValue(editor));
        Assert.Contains(workspace.GetCapabilities(scope.Identity), capability => capability.Operation == "EditMapping" && capability.Status == MappingCapabilityStatus.SourceOnly);

        editor.Value = "{}";
        Invoke(editor, "OnParametersSet");
        Assert.NotNull(Field(editor, "_map").GetValue(editor));
        Assert.Contains(workspace.GetCapabilities(scope.Identity), capability => capability.Operation == "EditMapping" && capability.Status == MappingCapabilityStatus.Editable);
    }

    [Theory]
    [InlineData("{{config:biztalk-map.Order-0123456789}}", true)]
    [InlineData("{{config:BIZTALK-MAP.Order-0123456789}}", true)]
    [InlineData("{{secret:biztalk-map.Order-0123456789}}", false)]
    [InlineData("{{config:biztalk-map.}}", false)]
    [InlineData("{{config:biztalk-map.Order}} trailing", false)]
    [InlineData("{{config:biztalk-map.Order{nested}}}", false)]
    public void ImportedReference_IsRecognizedOnlyAsACompleteConfigToken(string value, bool expected)
        => Assert.Equal(expected, StoredMapReference.IsImportedMap(value));

    [Theory]
    [InlineData("{{config:arbitrary-map}}", true)]
    [InlineData("{{secret:shape}}", true)]
    [InlineData("{{config:}}", false)]
    [InlineData("{{config:a{b}}}", false)]
    [InlineData("{{config:a}} trailing", false)]
    [InlineData("{{CONFIG:a}}", false)]
    [InlineData("{\"x\":\"{{config:a}}\"}", false)]
    public void StoredDefinitionReference_RecognizesOnlyCompleteConfigOrSecretTokens(string value, bool expected)
        => Assert.Equal(expected, StoredMapReference.IsStoredDefinition(value));

    [Fact]
    public void ImportedReference_RemainsUnchangedAndSourceOnly()
    {
        const string reference = "{{config:biztalk-map.Order-0123456789}}";
        var workspace = new MappingWorkspaceSession();
        workspace.BeginDraft("imported");
        var editor = new XmlMappingEditor { Value = reference, MappingWorkspace = workspace, ParentOwnerScope = workspace.Root };
        Invoke(editor, "OnParametersSet");
        Assert.Null(Field(editor, "_map").GetValue(editor));
        Assert.Equal(reference, editor.Value);
        Assert.Contains("shared imported-map reference", Assert.IsType<string>(Field(editor, "_error").GetValue(editor)));
        var scope = Assert.IsType<MappingOwnerScope>(Field(editor, "_workspaceScope").GetValue(editor));
        Assert.Equal(MappingCapabilityStatus.SourceOnly, workspace.GetCapability(scope.Identity, "EditMapping").Status);
    }

    [Fact]
    public void StandaloneXmlProtocolSample_IsBoundedAndClearedOnOwnerChange()
    {
        var first = new Dictionary<string, string> { ["mappingJson"] = "{}" };
        var second = new Dictionary<string, string> { ["mappingJson"] = "{}" };
        var editor = new XmlMappingEditor { Owner = first, Value = "{}" };
        Invoke(editor, "OnParametersSet");
        Invoke(editor, "SetSampleInput", new ChangeEventArgs { Value = "<Input/>" });
        Assert.Equal("<Input/>", Field(editor, "_sample").GetValue(editor));
        Invoke(editor, "SetSampleInput", new ChangeEventArgs { Value = new string('x', MappingWorkspaceSession.MaxArtifactCharacters + 1) });
        Assert.Equal("<Input/>", Field(editor, "_sample").GetValue(editor));
        Assert.Contains("cannot exceed", Assert.IsType<string>(Field(editor, "_error").GetValue(editor)));
        Field(editor, "_busy").SetValue(editor, true);
        editor.Owner = second;
        Invoke(editor, "OnParametersSet");
        Assert.Equal("", Field(editor, "_sample").GetValue(editor));
        Assert.False((bool)Field(editor, "_busy").GetValue(editor)!);
        Assert.Equal("{}", first["mappingJson"]);
        Assert.Equal("{}", second["mappingJson"]);
    }

    [Fact]
    public async Task EmptyXmlProtocolHints_DoNotCreateMapAndRejectInvalidOrStaleWork()
    {
        var owner = new Dictionary<string, string> { ["mappingJson"] = "" };
        var editor = new XmlMappingEditor { Owner = owner, Value = "" };
        editor.ValueChanged = EventCallback.Factory.Create<string>(editor, value => owner["mappingJson"] = value);
        Invoke(editor, "OnParametersSet");
        Invoke(editor, "SetSampleInput", new ChangeEventArgs { Value = "<In><Id>1</Id></In>" });
        Invoke(editor, "SetExpectedInput", new ChangeEventArgs { Value = "<Out><Number>1</Number></Out>" });
        Invoke(editor, "DiscoverFixtureHints", true);
        Invoke(editor, "DiscoverFixtureHints", false);
        var source = Field(editor, "_restoredSourceHints").GetValue(editor);
        var target = Field(editor, "_restoredTargetHints").GetValue(editor);
        Assert.NotNull(source);
        Assert.NotNull(target);
        Assert.Null(Field(editor, "_map").GetValue(editor));
        Assert.Equal("", owner["mappingJson"]);
        Invoke(editor, "SetSampleInput", new ChangeEventArgs { Value = "<broken" });
        Invoke(editor, "DiscoverFixtureHints", true);
        Assert.Same(source, Field(editor, "_restoredSourceHints").GetValue(editor));
        Assert.NotNull(Field(editor, "_error").GetValue(editor));
        var xsdTree = XmlMappingGraph.InferTree("<XsdRoot/>", new Dictionary<string, string>(), out _);
        Field(editor, "_sourceTree").SetValue(editor, xsdTree);
        Invoke(editor, "SetSampleInput", new ChangeEventArgs { Value = "<Other/>" });
        Invoke(editor, "DiscoverFixtureHints", true);
        Assert.Same(source, Field(editor, "_restoredSourceHints").GetValue(editor));
        Assert.Contains("takes precedence", Assert.IsType<string>(Field(editor, "_error").GetValue(editor)));
        var rawOwner = Field(editor, "_rawInputOwner").GetValue(editor)!;
        Invoke(editor, "UpdateInput", rawOwner, "json", "XML mapping definition JSON", "unfinished");
        await (Task)Invoke(editor, "StartNewMapAsync")!;
        Assert.Equal("", owner["mappingJson"]);
        Assert.Null(Field(editor, "_map").GetValue(editor));
        Assert.Contains("pending mapping change", Assert.IsType<string>(Field(editor, "_error").GetValue(editor)));
        Invoke(editor, "ClearInput", rawOwner, "json");
        owner["mappingJson"] = "{\"targetRoot\":\"Other\"}";
        await (Task)Invoke(editor, "StartNewMapAsync")!;
        Assert.Equal("{\"targetRoot\":\"Other\"}", owner["mappingJson"]);
        Assert.Null(Field(editor, "_map").GetValue(editor));
        editor.Owner = new Dictionary<string, string> { ["mappingJson"] = "" };
        Invoke(editor, "OnParametersSet");
        Assert.Null(Field(editor, "_restoredSourceHints").GetValue(editor));
        Assert.Null(Field(editor, "_restoredTargetHints").GetValue(editor));
    }

    [Fact]
    public async Task StandaloneXmlProtocolHints_AreTransientAndDoNotCrossOwners()
    {
        using var http = new HttpClient(new SavingHandler()) { BaseAddress = new Uri("http://localhost/") };
        var components = new TrackingActivator();
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IComponentActivator>(components)
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var first = new Dictionary<string, string> { ["mappingJson"] = "{}" };
        var second = new Dictionary<string, string> { ["mappingJson"] = "{}" };
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            await renderer.RenderComponentAsync<XmlMappingEditor>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(XmlMappingEditor.Value)] = "{}", [nameof(XmlMappingEditor.Owner)] = first
            }));
            var editor = Assert.Single(components.Created.OfType<XmlMappingEditor>());
            var visual = Assert.Single(components.Created.OfType<XmlMappingVisualDesigner>());
            Invoke(editor, "SetSampleInput", new ChangeEventArgs { Value = "<In><Id>1</Id></In>" });
            Invoke(editor, "SetExpectedInput", new ChangeEventArgs { Value = "<Out><Number>1</Number></Out>" });
            Invoke(editor, "DiscoverFixtureHints", true);
            Invoke(editor, "DiscoverFixtureHints", false);
            Assert.NotNull(Field(visual, "_inferredSource").GetValue(visual));
            Assert.NotNull(Field(visual, "_inferredTarget").GetValue(visual));
            Assert.Equal("{}", editor.Value);
            await editor.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(XmlMappingEditor.Value)] = "{}", [nameof(XmlMappingEditor.Owner)] = second
            }));
            var nextVisual = components.Created.OfType<XmlMappingVisualDesigner>().Last();
            Assert.NotSame(visual, nextVisual);
            Assert.Null(Field(nextVisual, "_inferredSource").GetValue(nextVisual));
            Assert.Null(Field(nextVisual, "_inferredTarget").GetValue(nextVisual));
            Assert.Equal("", Field(editor, "_sample").GetValue(editor));
            Assert.Equal("", Field(editor, "_expected").GetValue(editor));
            Assert.Equal("{}", first["mappingJson"]);
            Assert.Equal("{}", second["mappingJson"]);
        });
    }

    [Fact]
    public async Task StandaloneXmlProtocolFixtures_UseBackendComparisonAndClearOnEdit()
    {
        using var http = new HttpClient(new SavingHandler()) { BaseAddress = new Uri("http://localhost/") };
        var json = XmlMappingTests.Json();
        var owner = new Dictionary<string, string> { ["mappingJson"] = json };
        var editor = new XmlMappingEditor { Owner = owner, Value = json };
        Property(editor, "ApiClient").SetValue(editor, new MulseApiClient(http));
        Invoke(editor, "OnParametersSet");
        Invoke(editor, "SetSampleInput", new ChangeEventArgs { Value = XmlMappingTests.Sample });
        var output = new Mulse.CompatibilityPack.XmlMappingEngine(json).Transform(XmlMappingTests.Sample, TestContext.Current.CancellationToken);
        Invoke(editor, "SetExpectedInput", new ChangeEventArgs { Value = output });
        await (Task)Invoke(editor, "PreviewAsync")!;
        Assert.True((bool?)Field(editor, "_previewMatches").GetValue(editor));
        Assert.Equal(output, Assert.IsType<XmlMappingPreviewViewModel>(Field(editor, "_preview").GetValue(editor)).OutputXml);
        Invoke(editor, "SetExpectedInput", new ChangeEventArgs { Value = "<Different/>" });
        Assert.Null(Field(editor, "_preview").GetValue(editor));
        await (Task)Invoke(editor, "PreviewAsync")!;
        Assert.False((bool?)Field(editor, "_previewMatches").GetValue(editor));
        editor.Owner = new Dictionary<string, string>(owner);
        Invoke(editor, "OnParametersSet");
        Assert.Equal("", Field(editor, "_expected").GetValue(editor));
        Assert.Equal("", Field(editor, "_sample").GetValue(editor));
        Assert.Equal(json, owner["mappingJson"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StandaloneXmlComparison_DiscardsStaleOrDisposedResults(bool dispose)
    {
        using var handler = new DelayedPreviewHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var json = XmlMappingTests.Json();
        var editor = new XmlMappingEditor { Owner = new Dictionary<string, string> { ["mappingJson"] = json }, Value = json };
        Property(editor, "ApiClient").SetValue(editor, new MulseApiClient(http));
        Invoke(editor, "OnParametersSet");
        Invoke(editor, "SetSampleInput", new ChangeEventArgs { Value = XmlMappingTests.Sample });
        Invoke(editor, "SetExpectedInput", new ChangeEventArgs { Value = "<Expected/>" });
        var pending = (Task)Invoke(editor, "PreviewAsync")!;
        await handler.Entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        if (dispose) editor.Dispose();
        else
        {
            Invoke(editor, "SetExpectedInput", new ChangeEventArgs { Value = "<New/>" });
            handler.Completion.SetResult(new(HttpStatusCode.OK) { Content = System.Net.Http.Json.JsonContent.Create(new XmlMapWorkspaceResponseViewModel("<Expected/>", "", true, "xml-mapping-render", null)) });
        }
        await pending.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Null(Field(editor, "_preview").GetValue(editor));
        Assert.Null(Field(editor, "_previewMatches").GetValue(editor));
        Assert.Null(Field(editor, "_error").GetValue(editor));
        if (!dispose) editor.Dispose();
    }

    [Fact]
    public async Task XmlEditor_RejectsEditsAfterUnobservedAuthoritativeSourceReplacement()
    {
        var settings = new Dictionary<string, string> { ["mappingJson"] = "{}", ["other"] = "preserve" };
        var editor = new XmlMappingEditor { Owner = settings, Value = settings["mappingJson"] };
        editor.ValueChanged = EventCallback.Factory.Create<string>(new object(), value => settings["mappingJson"] = value);
        Invoke(editor, "OnParametersSet");
        await (Task)Invoke(editor, "AddFieldAsync")!;
        var loaded = editor.Value;
        settings["mappingJson"] = "{\"targetRoot\":\"Replacement\"}";
        await (Task)Invoke(editor, "UndoAsync")!;
        await (Task)Invoke(editor, "AddFieldAsync")!;
        Assert.Equal(loaded, editor.Value);
        Assert.Equal("{\"targetRoot\":\"Replacement\"}", settings["mappingJson"]);
        Assert.Equal("preserve", settings["other"]);
        Assert.Contains("owner or source changed", Assert.IsType<string>(Field(editor, "_error").GetValue(editor)));
        editor.Value = settings["mappingJson"];
        Invoke(editor, "OnParametersSet");
        await (Task)Invoke(editor, "AddFieldAsync")!;
        Assert.Equal(editor.Value, settings["mappingJson"]);
        Assert.Equal("Replacement", JsonSerializer.Deserialize<XmlMappingViewModel>(editor.Value, Options)!.TargetRoot);
    }

    [Fact]
    public async Task NestedXmlEditAndUndo_PreserveOriginAndInvalidateSiblingOperations()
    {
        var workspace = new MappingWorkspaceSession();
        workspace.BeginDraft("xml");
        var pipeline = workspace.GetOwner(workspace.Root, new object(), "pipeline", "before");
        var settings = new Dictionary<string, string> { ["mappingJson"] = "{}" };
        var sibling = workspace.GetOwner(pipeline, new object(), "sibling", "unchanged");
        workspace.SetCapabilities(sibling.Identity, [new("Review", MappingCapabilityStatus.Editable, "")]);
        var siblingTicket = workspace.BeginOperation(sibling.Identity, "Review", "unchanged");
        var editor = new XmlMappingEditor { Owner = settings, Value = "{}", MappingWorkspace = workspace, ParentOwnerScope = pipeline };
        editor.ValueChanged = EventCallback.Factory.Create<string>(new object(), value =>
        {
            settings["mappingJson"] = value;
            workspace.RecordChildMutation(pipeline.Identity, settings, value);
        });
        Invoke(editor, "OnParametersSet");
        await (Task)Invoke(editor, "AddFieldAsync")!;
        Assert.False(workspace.IsCurrent(siblingTicket, "unchanged"));
        var scope = Assert.IsType<MappingOwnerScope>(Field(editor, "_workspaceScope").GetValue(editor));
        Assert.Equal(scope.Revision, workspace.Get(scope.Identity).Revision);
        Assert.Single((IList)Field(editor, "_undo").GetValue(editor)!);
        await (Task)Invoke(editor, "UndoAsync")!;
        Assert.Equal("{}", settings["mappingJson"]);
        Assert.Equal(scope.Identity, Assert.IsType<MappingOwnerScope>(Field(editor, "_workspaceScope").GetValue(editor)).Identity);
        Assert.Single((IList)Field(editor, "_redo").GetValue(editor)!);
        await (Task)Invoke(editor, "RedoAsync")!;
        Assert.Single(JsonSerializer.Deserialize<XmlMappingViewModel>(settings["mappingJson"], Options)!.Fields);
    }

    [Fact]
    public async Task XmlWorkspace_AncestorRevisionAndWorkspaceReplacementClearOwnerHistory()
    {
        var workspace = new MappingWorkspaceSession();
        workspace.BeginDraft("xml");
        var owner = new object();
        var editor = new XmlMappingEditor { Value = "{}", Owner = owner, MappingWorkspace = workspace, ParentOwnerScope = workspace.Root };
        Invoke(editor, "OnParametersSet");
        await (Task)Invoke(editor, "AddFieldAsync")!;
        var edited = editor.Value;
        var oldMap = Field(editor, "_map").GetValue(editor);
        Assert.Single((IList)Field(editor, "_undo").GetValue(editor)!);
        var field = Assert.Single(((XmlMappingViewModel)oldMap!).Fields);
        Invoke(editor, "RequestRemoveField", field);
        workspace.RecordMutation(workspace.Root.Identity);
        await (Task)Invoke(editor, "ConfirmChangeAsync")!;
        Assert.Equal(edited, editor.Value);
        Assert.Contains("owner or source changed", Assert.IsType<string>(Field(editor, "_error").GetValue(editor)));
        await (Task)Invoke(editor, "UndoAsync")!;
        Assert.Equal(edited, editor.Value);
        await (Task)Invoke(editor, "AddFieldAsync")!;
        Assert.Equal(edited, editor.Value);
        Assert.Contains("owner or source changed", Assert.IsType<string>(Field(editor, "_error").GetValue(editor)));
        Invoke(editor, "OnParametersSet");
        Assert.Equal(edited, editor.Value);
        Assert.NotSame(oldMap, Field(editor, "_map").GetValue(editor));
        Assert.Single(((XmlMappingViewModel)Field(editor, "_map").GetValue(editor)!).Fields);
        Assert.Empty((IList)Field(editor, "_undo").GetValue(editor)!);

        await (Task)Invoke(editor, "AddFieldAsync")!;
        Assert.Single((IList)Field(editor, "_undo").GetValue(editor)!);
        var replacement = new MappingWorkspaceSession();
        replacement.BeginDraft("xml");
        editor.MappingWorkspace = replacement;
        editor.ParentOwnerScope = replacement.Root;
        Invoke(editor, "OnParametersSet");
        Assert.Empty((IList)Field(editor, "_undo").GetValue(editor)!);
        var scope = Assert.IsType<MappingOwnerScope>(Field(editor, "_workspaceScope").GetValue(editor));
        Assert.Equal(replacement.DraftId, scope.Identity.DraftId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EditorChanges_SurviveDesignerCreateUpdateAndReopenForManualAndImportedDrafts(bool imported)
    {
        var pipeline = XmlMappingTests.Pipeline();
        if (imported)
            pipeline = FlowMappings.CopyPipeline(pipeline, pipeline.Id, false, null, new("BizTalk", "test.btproj", null, [], [], []));
        var handler = new SavingHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var designer = new Designer();
        Property(designer, "ApiClient").SetValue(designer, new MulseApiClient(http));
        Property(designer, "Navigation").SetValue(designer, new TestNavigation());
        Invoke(designer, "BuildFromFlow", View(pipeline));
        var settings = RenderSettings(designer);
        var editor = new XmlMappingEditor();
        Property(editor, "Value").SetValue(editor, settings["mappingJson"]);
        Property(editor, "ValueChanged").SetValue(editor, EventCallback.Factory.Create<string>(new object(), value => settings["mappingJson"] = value));
        Invoke(editor, "OnParametersSet");
        await (Task)Invoke(editor, "AddFieldAsync")!;
        var model = (XmlMappingViewModel)Field(editor, "_map").GetValue(editor)!;
        var added = model.Fields.Last();
        await (Task)Invoke(editor, "SetKindAsync", added, "Constant")!;
        await (Task)Invoke(editor, "ConfirmChangeAsync")!;
        added.Constant = "from UI";
        added.TargetPath = "t:EditorAdded";
        await (Task)Invoke(editor, "WriteAsync")!;
        await (Task)Invoke(editor, "AddFieldAsync")!;
        var optional = model.Fields.Last();
        optional.SourcePath = "/s:Order/s:Absent";
        optional.TargetPath = "t:Defaulted";
        await (Task)Invoke(editor, "SetMissingBehaviorAsync", optional, "Default")!;
        optional.DefaultValue = "default from UI";
        await (Task)Invoke(editor, "WriteAsync")!;
        await (Task)Invoke(editor, "AddOperationAsync", added)!;
        var operation = added.Operations.Single();
        await (Task)Invoke(editor, "SetOperationKindAsync", operation, "Prefix")!;
        operation.Argument = "id:";
        await (Task)Invoke(editor, "AddOperationAsync", added)!;
        var uppercase = added.Operations.Last();
        await (Task)Invoke(editor, "SetOperationKindAsync", uppercase, "UppercaseAscii")!;
        await (Task)Invoke(editor, "MoveOperationAsync", added, uppercase, -1)!;
        Assert.Equal(new[] { "UppercaseAscii", "Prefix" }, added.Operations.Select(entry => entry.Kind));
        var visual = new XmlMappingVisualDesigner();
        Property(visual, "Connected").SetValue(visual, EventCallback.Factory.Create<XmlSchemaFieldPairViewModel>(new object(), pair => (Task)Invoke(editor, "AddSchemaFieldAsync", pair)!));
        var sourceTree = XmlMappingVisualDesignerTests.Tree(NativeMapImportTests.SourceXsd);
        var targetTree = XmlMappingVisualDesignerTests.Tree(NativeMapImportTests.TargetXsd);
        Field(visual, "_source").SetValue(visual, XmlMappingVisualDesignerTests.Select(sourceTree, "/Order/Id"));
        Field(visual, "_target").SetValue(visual, XmlMappingVisualDesignerTests.Select(targetTree, "/Result/Text"));
        await (Task)Invoke(visual, "ConnectAsync")!;
        Assert.Equal("Text", model.Fields.Last().TargetPath);
        Assert.Equal("/s:Order/s:Id", model.Fields.Last().SourcePath);
        Assert.Equal(2, model.Version);
        await (Task)Invoke(designer, "SaveAsync")!;
        Assert.Null(Field(designer, "_errorMessage").GetValue(designer));
        Assert.Equal(1, handler.Saves);
        Assert.Equal(settings["mappingJson"], handler.Saved!.Deliveries[0].Render.Settings["mappingJson"]);
        Invoke(designer, "BuildFromFlow", View(handler.Saved));
        Assert.Equal(editor.Value, RenderSettings(designer)["mappingJson"]);
        var output = new Mulse.CompatibilityPack.XmlMappingEngine(RenderSettings(designer)["mappingJson"]).Transform(XmlMappingTests.Sample, TestContext.Current.CancellationToken);
        Assert.Equal("id:FROM UI", System.Xml.Linq.XDocument.Parse(output).Root!.Element(System.Xml.Linq.XName.Get("EditorAdded", "urn:target"))!.Value);
        Assert.Equal("42", System.Xml.Linq.XDocument.Parse(output).Root!.Element("Text")!.Value);
        await (Task)Invoke(designer, "SaveAsync")!;
        Assert.Null(Field(designer, "_errorMessage").GetValue(designer));
        Assert.Equal(2, handler.Saves);
        Assert.Equal(editor.Value, handler.Saved!.Deliveries[0].Render.Settings["mappingJson"]);
        Assert.Equal(imported, handler.Saved.Migration is not null);
        if (imported) Assert.False(handler.Saved.Enabled);
    }

    [Fact]
    public async Task MappingPanel_ExposesEditorAndNativeRenderCreationWithoutUnsavedGlobalTable()
    {
        using var http = new HttpClient(new SavingHandler()) { BaseAddress = new Uri("http://localhost/") };
        var components = new TrackingActivator();
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IComponentActivator>(components)
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).AddSingleton<NavigationManager>(new TestNavigation())
            .AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            Designer? designer = null;
            var rendered = await renderer.RenderComponentAsync<DesignerHost>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(DesignerHost.Capture)] = (Action<Designer>)(value => designer = value)
            }));
            Assert.NotNull(designer);
            Assert.Contains("aria-label=\"Designer workspace\"", rendered.ToHtmlString());
            Assert.DoesNotContain("XML mapping editor", rendered.ToHtmlString());
            Invoke(designer, "SetMappingWorkspace", true);
            await designer.SetParametersAsync(ParameterView.Empty);
            var html = rendered.ToHtmlString();
            Assert.Contains("Add XML map", html);
            Assert.Contains("Advanced formats", html);
            Assert.DoesNotContain("Add legacy XML map", html);
            Assert.Contains("XML mapping editor", html);
            Assert.Contains("XML source path", html);
            Assert.Contains("XML target path", html);
            Assert.Contains("Text constant", html);
            Assert.Contains("Add namespace", html);
            Assert.Contains("Preview XML mapping", html);
            Assert.Contains("not saved", html);
            Assert.Contains("XSD schema trees and BizTalk map import", html);
            Assert.Contains("Inspect source schema tree", html);
            Assert.Contains("Create native map proposal", html);
            Assert.Contains("Create shared-engine migration candidate", html);
            Assert.DoesNotContain("Compare candidate with legacy output", html);
            Assert.Contains("Add string operation", html);
            Assert.Contains("ASCII case conversion", html);
            Assert.Contains("id=\"flow-workspace\" class=\"flow-workspace\" role=\"tabpanel\" aria-labelledby=\"flow-workspace-tab\" hidden", html);
            Assert.DoesNotContain("floating-panel-title\">Mapping Designer", html);
            Assert.Contains("role=\"tooltip\"", html);
            Assert.DoesNotContain("Mapping literal JSON", html);
            var editor = Assert.Single(components.Created.OfType<XmlMappingEditor>());
            var tools = Assert.Single(components.Created.OfType<XmlMappingSourceTools>());
            designer.OnDockSplitChanged(63);
            await (Task)Invoke(tools, "SetText", NativeMapImportTests.SourceXsd, true)!;
            Field(editor, "_sample").SetValue(editor, XmlMappingTests.Sample);
            await (Task)Invoke(editor, "PreviewAsync")!;
            var preview = Assert.IsType<XmlMappingPreviewViewModel>(Field(editor, "_preview").GetValue(editor));
            var before = RenderSettings(designer)["mappingJson"];
            Invoke(designer, "SetMappingWorkspace", false);
            await designer.SetParametersAsync(ParameterView.Empty);
            var flowHtml = rendered.ToHtmlString();
            Assert.Contains("id=\"mapping-workspace\" class=\"mapping-workspace\" role=\"tabpanel\" aria-labelledby=\"mapping-workspace-tab\" hidden", flowHtml);
            Assert.Contains("XML mapping editor", flowHtml);
            Invoke(designer, "SetMappingWorkspace", true);
            await designer.SetParametersAsync(ParameterView.Empty);
            Assert.Equal(before, RenderSettings(designer)["mappingJson"]);
            Assert.Same(editor, Assert.Single(components.Created.OfType<XmlMappingEditor>()));
            Assert.Same(tools, Assert.Single(components.Created.OfType<XmlMappingSourceTools>()));
            Assert.Equal(NativeMapImportTests.SourceXsd, Field(tools, "_sourceXsd").GetValue(tools));
            Assert.Equal(XmlMappingTests.Sample, Field(editor, "_sample").GetValue(editor));
            Assert.Same(preview, Field(editor, "_preview").GetValue(editor));
            Assert.Equal(63d, Field(designer, "_toolboxShare").GetValue(designer));
            Assert.Contains("aria-valuenow=\"63\"", rendered.ToHtmlString());
            Invoke(designer, "AddStructuredXmlMappingRender");
            await designer.SetParametersAsync(ParameterView.Empty);
            var structuredNodes = ((IEnumerable)Field(designer, "_nodes").GetValue(designer)!).Cast<object>()
                .Where(node => (string)Property(node, "ModuleId").GetValue(node)! == "structured-xml-map-render").ToArray();
            var structured = Assert.Single(structuredNodes);
            var structuredSettings = (Dictionary<string, string>)Property(structured, "Settings").GetValue(structured)!;
            Assert.Contains("\"version\":1", structuredSettings["mappingJson"]);
            Assert.Equal(string.Empty, structuredSettings["shapeJson"]);
            var nodes = ((IEnumerable)Field(designer, "_nodes").GetValue(designer)!).Cast<object>();
            var maps = nodes.Where(node => (string)Property(node, "ModuleId").GetValue(node)! == "xml-mapping-render").ToArray();
            Assert.Single(maps);
            Assert.Contains("add a deliver node before saving", rendered.ToHtmlString());
            Invoke(designer, "OpenMappingDesigner", structured);

            await designer.SetParametersAsync(ParameterView.Empty);
            Assert.Equal(Property(structured, "Id").GetValue(structured), Property(designer, "ActiveMappingNodeId").GetValue(designer));
            Assert.Equal(1, components.Created.OfType<XmlMappingEditor>().Count());
            Assert.Same(preview, Field(editor, "_preview").GetValue(editor));
        });
    }

    [Theory]
    [InlineData("mappingJson", "{{config:biztalk-map.test}}")]
    [InlineData("shapeJson", "{{config:biztalk-map.test}}")]
    [InlineData("mappingJson", "{{config:custom-map}}")]
    [InlineData("shapeJson", "{{secret:custom-shape}}")]
    public async Task StoredSharedMap_IsNotPresentedAsInlineEditableSource(string storedKey, string reference)
    {
        using var http = new HttpClient(new SavingHandler()) { BaseAddress = new Uri("http://localhost/") };
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http))
            .AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var settings = new Dictionary<string, string> { ["mappingJson"] = "{}", ["shapeJson"] = "{}", [storedKey] = reference };
        var html = await renderer.Dispatcher.InvokeAsync(async () => (await renderer.RenderComponentAsync<StructuredXmlMapEditor>(
            ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(StructuredXmlMapEditor.Settings)] = settings }))).ToHtmlString());
        Assert.Contains("shared stored configuration value", html);
        Assert.Contains("/config-values", html);
        Assert.Contains("Structured XML schema contracts", html);
        Assert.Contains("Import a BizTalk grid map for review", html);
        Assert.DoesNotContain("Map XML source fields to a record", html);
        Assert.DoesNotContain("Preview complete XML map", html);
        Assert.Equal(reference, settings[storedKey]);
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("owner")]
    [InlineData("dispose")]
    public async Task SharedBizTalkImport_DiscardsDelayedProposalAfterEditOwnerSwitchOrDisposal(string change)
    {
        var first = new Dictionary<string, string> { ["mappingJson"] = "original", ["shapeJson"] = "shape", ["unrelated"] = "keep" };
        var second = new Dictionary<string, string> { ["mappingJson"] = "other", ["shapeJson"] = "other-shape" };
        var handler = new DelayedPreviewHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var importer = NewSharedImporter(first, new MulseApiClient(http));
        Invoke(importer, "OnParametersSet");
        Invoke(importer, "SetText", new ChangeEventArgs { Value = "map" }, 0);
        var pending = (Task)Invoke(importer, "ProposeAsync")!;
        await handler.Entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        if (change == "owner")
        {
            importer.Owner = second;
            Invoke(importer, "OnParametersSet");
        }
        else if (change == "dispose") importer.Dispose();
        else
        {
            Invoke(importer, "SetText", new ChangeEventArgs { Value = "changed" }, 0);
            Invoke(importer, "SetText", new ChangeEventArgs { Value = "map" }, 0);
        }
        var shared = new SharedXmlMappingConversionViewModel("map", "shape", "[]", "[]", null, false, false, []);
        handler.Completion.SetResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = System.Net.Http.Json.JsonContent.Create(new BizTalkSharedMapConversionViewModel(shared, [], []))
        });
        await pending.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Null(Field(importer, "_proposal").GetValue(importer));
        Assert.Equal("original", first["mappingJson"]);
        Assert.Equal("shape", first["shapeJson"]);
        Assert.Equal("keep", first["unrelated"]);
        Assert.Equal("other", second["mappingJson"]);
    }

    [Fact]
    public async Task SharedBizTalkImport_ProducesReviewWithoutChangingOwner()
    {
        var owner = new Dictionary<string, string> { ["mappingJson"] = "original", ["shapeJson"] = "shape", ["unrelated"] = "keep" };
        using var http = new HttpClient(new SavingHandler()) { BaseAddress = new Uri("http://localhost/") };
        using var importer = NewSharedImporter(owner, new MulseApiClient(http));
        Invoke(importer, "OnParametersSet");
        Invoke(importer, "SetText", new ChangeEventArgs { Value = NativeMapImportTests.Map() }, 0);
        Invoke(importer, "SetText", new ChangeEventArgs { Value = NativeMapImportTests.SourceXsd }, 1);
        Invoke(importer, "SetText", new ChangeEventArgs { Value = NativeMapImportTests.TargetXsd }, 2);
        await ((Task)Invoke(importer, "ProposeAsync")!).WaitAsync(TestContext.Current.CancellationToken);
        var proposal = Assert.IsType<BizTalkSharedMapConversionViewModel>(Field(importer, "_proposal").GetValue(importer));
        Assert.Contains("Fields", proposal.Shared.MappingJson);
        Assert.Contains("Result", proposal.Shared.ShapeJson);
        Assert.NotEmpty(proposal.Warnings);
        Assert.Equal("original", owner["mappingJson"]);
        Assert.Equal("shape", owner["shapeJson"]);
        Assert.Equal("keep", owner["unrelated"]);
        Invoke(importer, "SetText", new ChangeEventArgs { Value = "changed" }, 2);
        Assert.Null(Field(importer, "_proposal").GetValue(importer));
    }

    [Fact]
    public async Task SharedImport_ApplyAndUndoRestoreExactSettingsAndNotifyOwner()
    {
        var owner = new Dictionary<string, string> { ["mappingJson"] = "old", ["unrelated"] = "keep", ["validateTarget"] = "true" };
        using var editor = new StructuredXmlMapEditor { Settings = owner };
        var notifications = 0;
        editor.Changed = EventCallback.Factory.Create(new object(), () => notifications++);
        Invoke(editor, "OnParametersSet");
        var review = SharedReview(editor, owner);
        Invoke(editor, "ReviewImport", review);
        Assert.Equal("old", owner["mappingJson"]);
        await (Task)Invoke(editor, "ApplyImportAsync")!;
        Assert.Equal("new-map", owner["mappingJson"]);
        Assert.Equal("new-shape", owner["shapeJson"]);
        Assert.Equal("{urn:test}Input", owner["sourceRoot"]);
        Assert.Equal("keep", owner["unrelated"]);
        Assert.Equal("true", owner["validateTarget"]);
        Assert.Equal(1, notifications);
        await (Task)Invoke(editor, "UndoImportAsync")!;
        Assert.Equal("old", owner["mappingJson"]);
        Assert.False(owner.ContainsKey("shapeJson"));
        Assert.False(owner.ContainsKey("sourceRoot"));
        Assert.Equal("keep", owner["unrelated"]);
        Assert.Equal(2, notifications);
    }

    [Theory]
    [InlineData("inputs")]
    [InlineData("revision")]
    [InlineData("source")]
    [InlineData("proposal")]
    [InlineData("inactive")]
    public async Task SharedImport_RejectsStaleConfirmation(string change)
    {
        var owner = new Dictionary<string, string> { ["mappingJson"] = "old", ["shapeJson"] = "old-shape", ["unrelated"] = "keep" };
        using var editor = new StructuredXmlMapEditor { Settings = owner };
        Invoke(editor, "OnParametersSet");
        var valid = true;
        var review = SharedReview(editor, owner, () => valid);
        Invoke(editor, "ReviewImport", review);
        if (change == "inputs") { var key = new object(); review.Inputs.Set(key, "draft", "x"); review.Inputs.Remove(key); }
        if (change == "revision") review.Workspace.RecordMutation(review.Ticket.Owner, review.Ticket.SourceSnapshot);
        if (change == "source") owner["unrelated"] = "external";
        if (change == "proposal") valid = false;
        if (change == "inactive") editor.MappingEditorActive = false;
        await (Task)Invoke(editor, "ApplyImportAsync")!;
        Assert.Equal("old", owner["mappingJson"]);
        Assert.Equal("old-shape", owner["shapeJson"]);
        Assert.Contains("changed", Assert.IsType<string>(Field(editor, "_ownerError").GetValue(editor)));
    }

    [Theory]
    [InlineData("inputs")]
    [InlineData("revision")]
    [InlineData("source")]
    public async Task SharedImport_UndoRejectsInterveningChanges(string change)
    {
        var owner = new Dictionary<string, string> { ["mappingJson"] = "old", ["shapeJson"] = "shape", ["unrelated"] = "keep" };
        using var editor = new StructuredXmlMapEditor { Settings = owner };
        Invoke(editor, "OnParametersSet");
        var review = SharedReview(editor, owner);
        Invoke(editor, "ReviewImport", review);
        await (Task)Invoke(editor, "ApplyImportAsync")!;
        if (change == "inputs") { var key = new object(); review.Inputs.Set(key, "draft", "x"); review.Inputs.Remove(key); }
        if (change == "revision") review.Workspace.RecordMutation(review.Ticket.Owner, JsonSerializer.Serialize(owner));
        if (change == "source") owner["unrelated"] = "external";
        await (Task)Invoke(editor, "UndoImportAsync")!;
        Assert.Equal("new-map", owner["mappingJson"]);
        Assert.Equal("new-shape", owner["shapeJson"]);
        Assert.Contains("cannot be undone", Assert.IsType<string>(Field(editor, "_ownerError").GetValue(editor)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SharedImport_NestedOwnerPersistsAndUndoPreservesSiblings(bool pipeline)
    {
        var workspace = new MappingWorkspaceSession();
        workspace.BeginDraft("nested-import");
        var modules = new[] { new ModuleViewModel("structured-xml-map-render", "Shared XML", "Render", "XML", [], [], [], []) };
        var node = pipeline
            ? "[{\"module\":\"structured-xml-map-render\",\"settings\":{\"mappingJson\":\"old\",\"shapeJson\":\"shape\",\"custom\":\"keep\"}},{\"module\":\"structured-xml-map-render\",\"settings\":{\"mappingJson\":\"sibling\"}}]"
            : "[{\"value\":\"A\",\"module\":\"structured-xml-map-render\",\"settings\":{\"mappingJson\":\"old\",\"shapeJson\":\"shape\",\"custom\":\"keep\"}},{\"value\":\"B\",\"module\":\"structured-xml-map-render\",\"settings\":{\"mappingJson\":\"sibling\"}}]";
        var owner = new Dictionary<string, string> { [pipeline ? "stagesJson" : "casesJson"] = node, ["other"] = "untouched" };
        object container;
        object item;
        if (pipeline)
        {
            var parent = new RenderPipelineEditor { Owner = owner, Value = node, Workspace = workspace, Modules = modules };
            parent.ValueChanged = EventCallback.Factory.Create<string>(new object(), value => owner["stagesJson"] = value);
            Invoke(parent, "OnParametersSet");
            container = parent;
            item = ((IList)Field(parent, "_stages").GetValue(parent)!)[0]!;
        }
        else
        {
            var parent = new RenderDispatchEditor { Settings = owner, Workspace = workspace, Modules = modules };
            Invoke(parent, "OnParametersSet");
            container = parent;
            item = ((IList)Field(parent, "_choices").GetValue(parent)!)[0]!;
        }
        var nested = Assert.IsType<Dictionary<string, string>>(Property(item, "Settings").GetValue(item));
        var scope = Assert.IsType<MappingOwnerScope>(Field(container, "_workspaceScope").GetValue(container));
        using var editor = new StructuredXmlMapEditor { Settings = nested, MappingWorkspace = workspace, ParentOwnerScope = scope };
        editor.Changed = EventCallback.Factory.Create(new object(), () => (Task)Invoke(container, pipeline ? "PersistChild" : "PersistChildChoice", item)!);
        Invoke(editor, "OnParametersSet");
        Invoke(editor, "ReviewImport", SharedReview(editor, nested));
        await (Task)Invoke(editor, "ApplyImportAsync")!;
        using (var json = JsonDocument.Parse(owner[pipeline ? "stagesJson" : "casesJson"]))
        {
            Assert.Equal("new-map", json.RootElement[0].GetProperty("settings").GetProperty("mappingJson").GetString());
            Assert.Equal("new-shape", json.RootElement[0].GetProperty("settings").GetProperty("shapeJson").GetString());
            Assert.Equal("keep", json.RootElement[0].GetProperty("settings").GetProperty("custom").GetString());
            Assert.Equal("sibling", json.RootElement[1].GetProperty("settings").GetProperty("mappingJson").GetString());
        }
        await (Task)Invoke(editor, "UndoImportAsync")!;
        using var restored = JsonDocument.Parse(owner[pipeline ? "stagesJson" : "casesJson"]);
        Assert.Equal("old", restored.RootElement[0].GetProperty("settings").GetProperty("mappingJson").GetString());
        Assert.Equal("shape", restored.RootElement[0].GetProperty("settings").GetProperty("shapeJson").GetString());
        Assert.Equal("sibling", restored.RootElement[1].GetProperty("settings").GetProperty("mappingJson").GetString());
        Assert.Equal("untouched", owner["other"]);
    }

    private static SharedBizTalkMapImport NewSharedImporter(Dictionary<string, string> owner, IMulseApiClient api)
    {
        var workspace = new MappingWorkspaceSession();
        workspace.BeginDraft("import-test");
        var scope = workspace.GetOwner(workspace.Root, owner, "structured-xml-map", JsonSerializer.Serialize(owner));
        workspace.SetCapabilities(scope.Identity, [new("ImportSharedMap", MappingCapabilityStatus.Editable, "")]);
        var importer = new SharedBizTalkMapImport { Owner = owner, Workspace = workspace, Scope = scope, Inputs = new() };
        Property(importer, "ApiClient").SetValue(importer, api);
        return importer;
    }

    private static SharedMapImportReview SharedReview(StructuredXmlMapEditor editor, Dictionary<string, string> owner, Func<bool>? current = null)
    {
        var workspace = Assert.IsType<MappingWorkspaceSession>(Field(editor, "_workspace").GetValue(editor));
        var scope = Assert.IsType<MappingOwnerScope>(Field(editor, "_workspaceScope").GetValue(editor));
        var inputs = Assert.IsType<PendingMappingInputs>(Field(editor, "_localInputs").GetValue(editor));
        var ticket = workspace.BeginOperation(scope.Identity, "ImportSharedMap", JsonSerializer.Serialize(owner));
        var conversion = new SharedXmlMappingConversionViewModel("new-map", "new-shape", "[]", "[]", "{urn:test}Input", false, false, []);
        return new(new(conversion, [], []), owner, workspace, ticket, inputs, inputs.Revision, current ?? (() => true));
    }

    [Theory]
    [InlineData("mappingJson", "mapping")]
    [InlineData("shapeJson", "mapping")]
    [InlineData("mappingJson", "shape")]
    [InlineData("shapeJson", "shape")]
    public async Task SharedEditor_RejectsPendingUpdatesAfterEitherAuthoritativeSourceChanges(string replacedKey, string pending)
    {
        var settings = new Dictionary<string, string> { ["mappingJson"] = "original-map", ["shapeJson"] = "original-shape" };
        using var editor = new StructuredXmlMapEditor { Settings = settings };
        Invoke(editor, "OnParametersSet");
        var mapping = Assert.IsType<Dictionary<string, string>>(Field(editor, "_mappingSettings").GetValue(editor));
        mapping["mappingJson"] = "pending-map";
        settings[replacedKey] = "external-value";
        var expected = new Dictionary<string, string>(settings);

        await (Task)Invoke(editor, pending == "mapping" ? "OnMappingJsonChanged" : "SetShapeAsync", pending == "mapping" ? "pending-map" : "pending-shape")!;

        Assert.Equal(expected, settings);
        Assert.Contains("changed while this edit was pending", Assert.IsType<string>(Field(editor, "_ownerError").GetValue(editor)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SharedEditor_RejectsOutOfOrderMappingCallbacksButAcceptsCurrentEdits()
    {
        var settings = new Dictionary<string, string> { ["mappingJson"] = "original-map", ["shapeJson"] = "original-shape" };
        using var editor = new StructuredXmlMapEditor { Settings = settings };
        Invoke(editor, "OnParametersSet");
        var mapping = Assert.IsType<Dictionary<string, string>>(Field(editor, "_mappingSettings").GetValue(editor));
        mapping["mappingJson"] = "newest-map";

        await (Task)Invoke(editor, "OnMappingJsonChanged", "older-map")!;
        Assert.Equal("original-map", settings["mappingJson"]);
        await (Task)Invoke(editor, "OnMappingJsonChanged", "newest-map")!;
        Assert.Equal("newest-map", settings["mappingJson"]);
        await (Task)Invoke(editor, "SetShapeAsync", "new-shape")!;
        Assert.Equal("new-shape", settings["shapeJson"]);
        Assert.Null(Field(editor, "_ownerError").GetValue(editor));
    }

    [Fact]
    public void SharedEditor_ChangingOwnerClearsSyntheticFixturesAndPluginTrust()
    {
        var first = new Dictionary<string, string> { ["mappingJson"] = "{}", ["shapeJson"] = "{}" };
        using var editor = new StructuredXmlMapEditor { Settings = first };
        Invoke(editor, "OnParametersSet");
        Invoke(editor, "SampleChanged", new ChangeEventArgs { Value = "<input/>" });
        Invoke(editor, "ExpectedChanged", new ChangeEventArgs { Value = "<output/>" });
        Invoke(editor, "TrustChanged", new ChangeEventArgs { Value = true });
        first["mappingJson"] = "{ }";
        Invoke(editor, "OnParametersSet");
        Assert.Equal("<input/>", Field(editor, "_sample").GetValue(editor));
        editor.Settings = new Dictionary<string, string>(first);
        Invoke(editor, "OnParametersSet");

        Assert.Equal("", Field(editor, "_sample").GetValue(editor));
        Assert.Equal("", Field(editor, "_expected").GetValue(editor));
        Assert.False((bool)Field(editor, "_allowTrustedPlugins").GetValue(editor)!);
    }

    [Fact]
    public async Task SharedEditor_SourceSchemaInspectionSuppliesTransientPathsAndClearsOnReplacement()
    {
        using var http = new HttpClient(new SavingHandler()) { BaseAddress = new Uri("http://localhost/") };
        var components = new TrackingActivator();
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IComponentActivator>(components)
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http))
            .AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var settings = new Dictionary<string, string> { ["mappingJson"] = "{}", ["shapeJson"] = "{\"root\":{\"name\":\"Result\"}}", ["sourceSchemasJson"] = JsonSerializer.Serialize(new[] { NativeMapImportTests.SourceXsd }) };
        var original = new Dictionary<string, string>(settings);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            await renderer.RenderComponentAsync<StructuredXmlMapEditor>(ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(StructuredXmlMapEditor.Settings)] = settings }));
            var editor = Assert.Single(components.Created.OfType<StructuredXmlMapEditor>());
            await new EventCallback(editor, (Func<Task>)(() => (Task)Invoke(editor, "InspectSourceSchemasAsync")!)).InvokeAsync();
            var child = Assert.Single(components.Created.OfType<ParsedDataMappingEditor>());
            Assert.Contains("xml:/{urn:source}Order/{urn:source}Id", child.AdditionalSourceHints);
            Assert.Contains("xml:/{urn:source}Order/{urn:source}Id", (IReadOnlyList<string>)Property(child, "VisibleInputFields").GetValue(child)!);
            Assert.Equal(original, settings);
            settings["sourceSchemasJson"] = "[]";
            await new EventCallback(editor, (Func<Task>)(() => (Task)Invoke(editor, "OnContractsChanged")!)).InvokeAsync();
            Assert.Empty(child.AdditionalSourceHints);
            Assert.Equal("{}", settings["mappingJson"]);
        });
    }

    [Theory]
    [InlineData("owner", true)]
    [InlineData("schema", true)]
    [InlineData("revision", true)]
    [InlineData("workspace", true)]
    [InlineData("owner", false)]
    [InlineData("schema", false)]
    [InlineData("revision", false)]
    [InlineData("workspace", false)]
    public async Task SharedEditor_SchemaInspectionRejectsStaleResponses(string change, bool source)
    {
        var handler = new DelayedPreviewHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var key = source ? "sourceSchemasJson" : "targetSchemasJson";
        var owner = new Dictionary<string, string> { ["mappingJson"] = "{}", ["shapeJson"] = "{}", [key] = JsonSerializer.Serialize(new[] { NativeMapImportTests.SourceXsd }) };
        using var editor = new StructuredXmlMapEditor { Settings = owner };
        Property(editor, "ApiClient").SetValue(editor, new MulseApiClient(http));
        Invoke(editor, "OnParametersSet");
        var pending = (Task)Invoke(editor, source ? "InspectSourceSchemasAsync" : "InspectTargetSchemasAsync")!;
        await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        if (change == "owner") { editor.Settings = new Dictionary<string, string>(owner); Invoke(editor, "OnParametersSet"); }
        if (change == "schema") { owner[key] = "[]"; Invoke(editor, "OnParametersSet"); }
        if (change == "workspace")
        {
            var replacement = new MappingWorkspaceSession();
            replacement.BeginDraft("replacement");
            editor.MappingWorkspace = replacement;
            Invoke(editor, "OnParametersSet");
        }
        if (change == "revision")
        {
            var workspace = Assert.IsType<MappingWorkspaceSession>(Field(editor, "_workspace").GetValue(editor));
            var scope = Assert.IsType<MappingOwnerScope>(Field(editor, "_workspaceScope").GetValue(editor));
            workspace.RecordMutation(scope.Identity, JsonSerializer.Serialize(owner));
        }
        var tree = Service.Mapping.XmlSchemaInspector.Analyze([NativeMapImportTests.SourceXsd], TestContext.Current.CancellationToken);
        handler.Completion.SetResult(new(HttpStatusCode.OK) { Content = System.Net.Http.Json.JsonContent.Create(tree) });
        await pending.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<string>>(Field(editor, "_schemaHints").GetValue(editor)));
        Assert.Null(Field(editor, "_targetSchemaTree").GetValue(editor));
        Assert.Null(Field(editor, source ? "_schemaNotice" : "_targetSchemaNotice").GetValue(editor));
    }

    [Fact]
    public async Task SharedEditor_ChildMappingChangesReachTheAuthoritativeSettings()
    {
        using var http = new HttpClient(new SavingHandler()) { BaseAddress = new Uri("http://localhost/") };
        var components = new TrackingActivator();
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IComponentActivator>(components)
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http))
            .AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var settings = new Dictionary<string, string> { ["mappingJson"] = "{}", ["shapeJson"] = "{\"root\":{\"name\":\"Result\"}}" };
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            await renderer.RenderComponentAsync<StructuredXmlMapEditor>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(StructuredXmlMapEditor.Settings)] = settings
            }));
            var child = Assert.Single(components.Created.OfType<ParsedDataMappingEditor>());
            Field(child, "_newFormulaFunctionName").SetValue(child, "Imported");
            await new EventCallback(child, (Action)(() => Invoke(child, "AddFormulaFunction"))).InvokeAsync();
            await (Task)Invoke(child, "OnAfterRenderAsync", false)!;
            var saved = JsonSerializer.Deserialize<ParsedDataMapViewModel>(settings["mappingJson"], Options)!;
            Assert.Equal("Imported", Assert.Single(saved.CustomFunctions).Name);
            Assert.Equal("{\"root\":{\"name\":\"Result\"}}", settings["shapeJson"]);

            await new EventCallback(child, (Action)(() => Invoke(child, "Undo"))).InvokeAsync();
            await (Task)Invoke(child, "OnAfterRenderAsync", false)!;
            Assert.Equal("{}", settings["mappingJson"]);
            await new EventCallback(child, (Action)(() => Invoke(child, "Redo"))).InvokeAsync();
            await (Task)Invoke(child, "OnAfterRenderAsync", false)!;
            saved = JsonSerializer.Deserialize<ParsedDataMapViewModel>(settings["mappingJson"], Options)!;
            Assert.Equal("Imported", Assert.Single(saved.CustomFunctions).Name);
            await new EventCallback(child, (Action)(() => Invoke(child, "Undo"))).InvokeAsync();
            await (Task)Invoke(child, "OnAfterRenderAsync", false)!;
            Assert.Equal("{}", settings["mappingJson"]);
            Assert.Equal("{\"root\":{\"name\":\"Result\"}}", settings["shapeJson"]);
        });
    }

    [Theory]
    [InlineData("{\"version\":9,\"fields\":[]}")]
    [InlineData("{\"version\":1,\"futureProperty\":42}")]
    [InlineData("{\"version\":1,\"fields\":[null]}")]
    [InlineData("{\"version\":2,\"fields\":[{\"operations\":null}]}")]
    [InlineData("{\"version\":2,\"fields\":[{\"operations\":[null]}]}")]
    [InlineData("{\"version\":2,\"fields\":[{\"operations\":[{\"kind\":\"Unknown\"}]}]}")]
    [InlineData("{")]
    public async Task UnsupportedOrMalformedJson_IsPreservedAndShowsAnError(string json)
    {
        using var http = new HttpClient(new SavingHandler()) { BaseAddress = new Uri("http://localhost/") };
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http))
            .AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var editor = new XmlMappingEditor();
        Property(editor, "Value").SetValue(editor, json);
        Invoke(editor, "OnParametersSet");
        Assert.Equal(json, editor.Value);
        var html = await renderer.Dispatcher.InvokeAsync(async () => (await renderer.RenderComponentAsync<XmlMappingEditor>(
            ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(XmlMappingEditor.Value)] = json }))).ToHtmlString());
        Assert.Contains("original definition is preserved", html);
        Assert.Contains("role=\"alert\"", html);
        Assert.DoesNotContain("Add XML field mapping", html);
    }

    [Fact]
    public async Task VisualDesigner_ShowsControlFlowAndSelectedFieldSemantics()
    {
        using var http = new HttpClient(new SavingHandler()) { BaseAddress = new Uri("http://localhost/") };
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http))
            .AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var field = new XmlFieldMappingViewModel
        {
            SourcePath = "/In/Item/V", TargetPath = "Row/V", MissingValueBehavior = "Default", DefaultValue = "fallback", FirstOccurrence = true,
            Operations = [new() { Kind = "Prefix", Argument = "first" }, new() { Kind = "UppercaseAscii" }]
        };
        var map = new XmlMappingViewModel
        {
            Version = 2, TargetRoot = "Out", Fields = [field],
            Repeats = [new() { SourcePath = "/In/Item", TargetPath = "Row" }],
            RecordConditions = [new() { TargetPath = "Row", AnySourcePath = "/In/List", Condition = new() { Kind = "Constant", Constant = "true" } }]
        };
        var html = await renderer.Dispatcher.InvokeAsync(async () => (await renderer.RenderComponentAsync<XmlMappingVisualDesigner>(
            ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(XmlMappingVisualDesigner.Map)] = map, [nameof(XmlMappingVisualDesigner.SelectedField)] = field }))).ToHtmlString());
        Assert.Contains("Mapping control flow", html);
        Assert.Contains("Edit repeating records (1)", html);
        Assert.Contains("Edit conditional records (1)", html);
        Assert.Contains("/In/List", html);
        Assert.Contains("Inside repeat", html);
        Assert.Contains("is written when", html);
        Assert.Contains("Missing source: Default", html);
        Assert.Contains("fallback", html);
        Assert.Contains("Use first occurrence", html);
        Assert.True(html.IndexOf("Prefix", StringComparison.Ordinal) < html.IndexOf("UppercaseAscii", StringComparison.Ordinal));
        Assert.Contains("Edit selected field settings", html);
        Assert.Contains("Add parent record condition", html);
        Assert.Contains("Move Prefix down for Row/V", html);
        Assert.Contains("Remove UppercaseAscii from Row/V", html);
    }

    [Fact]
    public async Task EditorRepeats_AreRenderedAndEditableAndStayVersionTwo()
    {
        using var http = new HttpClient(new SavingHandler()) { BaseAddress = new Uri("http://localhost/") };
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http))
            .AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var json = System.Text.Json.JsonSerializer.Serialize(new Mulse.CompatibilityPack.Mapping.XmlMappingDefinition
        {
            Version = 2, TargetRoot = "Out",
            Fields = [new() { SourcePath = "/In/Item/V", TargetPath = "Line/V" }],
            Repeats = [new() { SourcePath = "/In/Item", TargetPath = "Line" }]
        }, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        var html = await renderer.Dispatcher.InvokeAsync(async () => (await renderer.RenderComponentAsync<XmlMappingEditor>(
            ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(XmlMappingEditor.Value)] = json }))).ToHtmlString());
        Assert.Contains("Repeating records (1)", html);
        Assert.Contains("XML repeat source path", html);
        Assert.Contains("Add repeating record", html);

        var editor = new XmlMappingEditor();
        Property(editor, "ApiClient").SetValue(editor, new MulseApiClient(http));
        Property(editor, "Value").SetValue(editor, json);
        Invoke(editor, "OnParametersSet");
        await (Task)Invoke(editor, "AddRepeatAsync")!;
        var map = Assert.IsType<XmlMappingViewModel>(Field(editor, "_map").GetValue(editor));
        Assert.Equal(2, map.Repeats.Count);
        Assert.Contains("\"repeats\":[", editor.Value);
        Assert.Contains("\"version\":2", editor.Value);
    }

    [Fact]
    public async Task EditorRecordConditions_AreRenderedEditableAndRejectInvalidFormulas()
    {
        using var http = new HttpClient(new SavingHandler()) { BaseAddress = new Uri("http://localhost/") };
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http))
            .AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var json = System.Text.Json.JsonSerializer.Serialize(new Mulse.CompatibilityPack.Mapping.XmlMappingDefinition
        {
            Version = 2, TargetRoot = "Out",
            Fields = [new() { SourcePath = "/In/A", TargetPath = "Meta/A" }],
            RecordConditions = [new() { TargetPath = "Meta", AnySourcePath = "/In/List", Condition = new() { Kind = Mulse.CompatibilityPack.Mapping.XmlValueExpressionKind.Constant, Constant = "true" } }]
        }, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        var html = await renderer.Dispatcher.InvokeAsync(async () => (await renderer.RenderComponentAsync<XmlMappingEditor>(
            ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(XmlMappingEditor.Value)] = json }))).ToHtmlString());
        Assert.Contains("Conditional records (1)", html);
        Assert.Contains("XML conditional record target path", html);
        Assert.Contains("XML conditional record any-of source path", html);
        Assert.Contains("/In/List", html);
        Assert.Contains("Add conditional record", html);

        var editor = new XmlMappingEditor();
        Property(editor, "ApiClient").SetValue(editor, new MulseApiClient(http));
        Property(editor, "Value").SetValue(editor, json);
        Invoke(editor, "OnParametersSet");
        Assert.Null(Field(editor, "_error").GetValue(editor));
        await (Task)Invoke(editor, "AddRecordConditionAsync")!;
        var map = Assert.IsType<XmlMappingViewModel>(Field(editor, "_map").GetValue(editor));
        Assert.Equal(2, map.RecordConditions.Count);
        Assert.Contains("\"recordConditions\":[", editor.Value);
        Assert.Equal("/In/List", map.RecordConditions[0].AnySourcePath);

        await (Task)Invoke(editor, "SetRecordConditionAsync", map.RecordConditions[1], "NoSuchFunction(1)")!;
        Assert.NotNull(Field(editor, "_error").GetValue(editor));
        Assert.Equal("true", map.RecordConditions[1].Condition!.Constant);
    }

    [Fact]
    public async Task EditorPreview_DisplaysOutputClearsItAfterEditsAndSurfacesFailure()
    {
        var handler = new SavingHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var editor = new XmlMappingEditor();
        Property(editor, "ApiClient").SetValue(editor, new MulseApiClient(http));
        Property(editor, "Value").SetValue(editor, XmlMappingTests.Json());
        Invoke(editor, "OnParametersSet");
        Field(editor, "_sample").SetValue(editor, XmlMappingTests.Sample);
        await (Task)Invoke(editor, "PreviewAsync")!;
        Assert.Null(Field(editor, "_error").GetValue(editor));
        Assert.Equal(new Mulse.CompatibilityPack.XmlMappingEngine(XmlMappingTests.Json()).Transform(XmlMappingTests.Sample, cancellationToken: TestContext.Current.CancellationToken),
            Assert.IsType<XmlMappingPreviewViewModel>(Field(editor, "_preview").GetValue(editor)).OutputXml);
        await (Task)Invoke(editor, "WriteAsync")!;
        Assert.Null(Field(editor, "_preview").GetValue(editor));
        Field(editor, "_sample").SetValue(editor, "<wrong />");
        await (Task)Invoke(editor, "PreviewAsync")!;
        Assert.Contains("exactly one scalar", Assert.IsType<string>(Field(editor, "_error").GetValue(editor)));
        Assert.Null(Field(editor, "_preview").GetValue(editor));
        Assert.Equal(0, handler.Saves);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeProposal_IsAppliedExplicitlyAndSurvivesSaveReopenWithoutChangingProvenance(bool imported)
    {
        var pipeline = XmlMappingTests.Pipeline();
        if (imported) pipeline = FlowMappings.CopyPipeline(pipeline, pipeline.Id, false, null, new("BizTalk", "test.btproj", null, [], [], []));
        var handler = new SavingHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new MulseApiClient(http);
        var designer = new Designer();
        Property(designer, "ApiClient").SetValue(designer, client);
        Property(designer, "Navigation").SetValue(designer, new TestNavigation());
        Invoke(designer, "BuildFromFlow", View(pipeline));
        var settings = RenderSettings(designer);
        var original = settings["mappingJson"];
        var tools = new XmlMappingSourceTools();
        var inputs = new PendingMappingInputs();
        Property(tools, "Inputs").SetValue(tools, inputs);
        Property(tools, "ApiClient").SetValue(tools, client);
        Field(tools, "_sourceXsd").SetValue(tools, NativeMapImportTests.SourceXsd);
        Field(tools, "_targetXsd").SetValue(tools, NativeMapImportTests.TargetXsd);
        Field(tools, "_mapXml").SetValue(tools, NativeMapImportTests.Map());
        var editor = new XmlMappingEditor();
        Property(editor, "Value").SetValue(editor, original);
        Property(editor, "ValueChanged").SetValue(editor, EventCallback.Factory.Create<string>(new object(), value => settings["mappingJson"] = value));
        Invoke(editor, "OnParametersSet");
        Property(tools, "Applied").SetValue(tools, EventCallback.Factory.Create<string>(new object(), value => (Task)Invoke(editor, "SetRawAsync", value)!));
        await (Task)Invoke(tools, "ConvertAsync")!;
        var proposal = Assert.IsType<NativeMapConversionViewModel>(Field(tools, "_proposal").GetValue(tools));
        Assert.Equal(original, settings["mappingJson"]);
        Invoke(tools, "ReviewProposal");
        var draftKey = new object();
        inputs.Set(draftKey, "Formula draft", "unfinished(");
        await (Task)Invoke(tools, "ApplyProposalAsync", proposal.MappingJson)!;
        Assert.Equal(original, settings["mappingJson"]);
        Assert.Contains("changed since review", Assert.IsType<string>(Field(tools, "_error").GetValue(tools)));
        inputs.Remove(draftKey);
        Invoke(tools, "ReviewProposal");
        await (Task)Invoke(tools, "ApplyProposalAsync", proposal.MappingJson)!;
        await (Task)Invoke(designer, "SaveAsync")!;
        Assert.Null(Field(designer, "_errorMessage").GetValue(designer));
        Assert.Equal(imported, handler.Saved!.Migration is not null);
        if (imported) Assert.False(handler.Saved.Enabled);
        Invoke(designer, "BuildFromFlow", View(handler.Saved));
        Assert.Equal(proposal.MappingJson, RenderSettings(designer)["mappingJson"]);
        var reopened = JsonSerializer.Deserialize<XmlMappingViewModel>(RenderSettings(designer)["mappingJson"], Options)!;
        Assert.Equal("sn1:Order", reopened.SourceRoot);
        Assert.Equal(NativeMapImportTests.SourceXsd, Assert.Single(reopened.SourceSchemas));
        Assert.Equal(NativeMapImportTests.TargetXsd, Assert.Single(reopened.TargetSchemas));
        Field(tools, "_mapXml").SetValue(tools, NativeMapImportTests.Map("Order/Item"));
        await (Task)Invoke(tools, "ConvertAsync")!;
        Assert.Null(Field(tools, "_proposal").GetValue(tools));
        Assert.Contains("existing mapping preserved", Assert.IsType<string>(Field(tools, "_error").GetValue(tools)));
        Assert.Equal(proposal.MappingJson, RenderSettings(designer)["mappingJson"]);
    }

    [Fact]
    public async Task NamespacedRepeatingMap_PreservesSchemasPoliciesAndRuntimeAcrossFlowSaveReopen()
    {
        const string sourceSchema = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:source" elementFormDefault="qualified">
              <xs:element name="Order"><xs:complexType><xs:sequence>
                <xs:element name="Item" minOccurs="1" maxOccurs="unbounded"><xs:complexType><xs:sequence>
                  <xs:element name="Id" type="xs:string" />
                  <xs:element name="Amount" type="xs:int" />
                  <xs:element name="Optional" type="xs:string" minOccurs="0" />
                </xs:sequence></xs:complexType></xs:element>
              </xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        const string targetSchema = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:target" elementFormDefault="qualified">
              <xs:element name="Result"><xs:complexType><xs:sequence>
                <xs:element name="Row" minOccurs="1" maxOccurs="unbounded"><xs:complexType><xs:sequence>
                  <xs:element name="Number" type="xs:string" />
                  <xs:element name="Amount" type="xs:int" />
                  <xs:element name="Detail" type="xs:string" minOccurs="0" />
                  <xs:element name="Summary" type="xs:string" minOccurs="0" />
                </xs:sequence></xs:complexType></xs:element>
              </xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        const string sample = "<Order xmlns='urn:source'><Item><Id>a-1</Id><Amount>12</Amount></Item><Item><Id>b-2</Id><Amount>9</Amount><Optional>note</Optional></Item></Order>";
        var definition = new XmlMappingViewModel
        {
            Version = 2,
            SourceRoot = "s:Order",
            TargetRoot = "t:Result",
            Namespaces = new() { ["s"] = "urn:source", ["t"] = "urn:target" },
            SourceSchemas = [sourceSchema],
            TargetSchemas = [targetSchema],
            ValidateSource = true,
            ValidateTarget = true,
            Repeats = [new() { SourcePath = "/s:Order/s:Item", TargetPath = "t:Row" }],
            RecordConditions =
            [
                new() { TargetPath = "t:Row", Condition = new() { Kind = "Function", Function = "LogicalGt", Arguments = [new() { Kind = "Source", SourcePath = "/s:Order/s:Item/s:Amount" }, new() { Kind = "Constant", Constant = "0" }] } }
            ],
            Fields =
            [
                new() { SourcePath = "/s:Order/s:Item/s:Id", TargetPath = "t:Row/t:Number", Operations = [new() { Kind = "UppercaseAscii" }, new() { Kind = "Prefix", Argument = "id:" }] },
                new() { SourcePath = "/s:Order/s:Item/s:Amount", TargetPath = "t:Row/t:Amount" },
                new() { SourcePath = "/s:Order/s:Item/s:Optional", TargetPath = "t:Row/t:Detail", MissingValueBehavior = "Default", DefaultValue = "fallback" },
                new() { TargetPath = "t:Row/t:Summary", Expression = new() { Kind = "Function", Function = "StringConcat", Arguments = [new() { Kind = "Source", SourcePath = "/s:Order/s:Item/s:Id" }, new() { Kind = "Constant", Constant = "-ok" }] }, Condition = new() { Kind = "Function", Function = "LogicalEq", Arguments = [new() { Kind = "Source", SourcePath = "/s:Order/s:Item/s:Id" }, new() { Kind = "Constant", Constant = "a-1" }] } }
            ]
        };
        var pipeline = XmlMappingTests.Pipeline();
        pipeline.Deliveries[0].Render.Settings["mappingJson"] = JsonSerializer.Serialize(definition, Options);
        var handler = new SavingHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var designer = new Designer();
        Property(designer, "ApiClient").SetValue(designer, new MulseApiClient(http));
        Property(designer, "Navigation").SetValue(designer, new TestNavigation());
        Invoke(designer, "BuildFromFlow", View(pipeline));
        var settings = RenderSettings(designer);
        var editor = new XmlMappingEditor();
        Property(editor, "Value").SetValue(editor, settings["mappingJson"]);
        Property(editor, "ValueChanged").SetValue(editor, EventCallback.Factory.Create<string>(new object(), value => settings["mappingJson"] = value));
        Invoke(editor, "OnParametersSet");
        var map = (XmlMappingViewModel)Field(editor, "_map").GetValue(editor)!;
        map.Fields[0].Operations[1].Argument = "sku:";
        await (Task)Invoke(editor, "WriteAsync")!;

        await (Task)Invoke(designer, "SaveAsync")!;
        Assert.Null(Field(designer, "_errorMessage").GetValue(designer));
        var savedJson = Assert.Single(handler.Saved!.Deliveries).Render.Settings["mappingJson"];
        Assert.Equal(settings["mappingJson"], savedJson);
        Invoke(designer, "BuildFromFlow", View(handler.Saved));
        var reopenedJson = RenderSettings(designer)["mappingJson"];
        var reopenedMap = JsonSerializer.Deserialize<XmlMappingViewModel>(reopenedJson, Options)!;
        Assert.Equal(new[] { "t:Number", "t:Amount", "t:Detail", "t:Summary" }, reopenedMap.Fields.Select(field => field.TargetPath.Split('/')[^1]));
        Assert.Equal("sku:", reopenedMap.Fields[0].Operations[1].Argument);
        Assert.Equal("LogicalGt", reopenedMap.RecordConditions.Single().Condition!.Function);
        Assert.Equal("StringConcat", reopenedMap.Fields[3].Expression!.Function);
        Assert.Equal("LogicalEq", reopenedMap.Fields[3].Condition!.Function);
        Assert.Equal("Default", reopenedMap.Fields[2].MissingValueBehavior);
        Assert.Equal("fallback", reopenedMap.Fields[2].DefaultValue);
        Assert.Equal(sourceSchema, Assert.Single(reopenedMap.SourceSchemas));
        Assert.Equal(targetSchema, Assert.Single(reopenedMap.TargetSchemas));
        Assert.True(reopenedMap.ValidateSource);
        Assert.True(reopenedMap.ValidateTarget);

        var engine = new Mulse.CompatibilityPack.XmlMappingEngine(reopenedJson);
        var output = System.Xml.Linq.XDocument.Parse(engine.Transform(sample, TestContext.Current.CancellationToken));
        XNamespace target = "urn:target";
        Assert.Equal(new[] { "sku:A-1", "sku:B-2" }, output.Root!.Elements(target + "Row").Select(row => row.Element(target + "Number")!.Value));
        Assert.Equal(new[] { "12", "9" }, output.Root.Elements(target + "Row").Select(row => row.Element(target + "Amount")!.Value));
        Assert.Equal(new[] { "fallback", "note" }, output.Root.Elements(target + "Row").Select(row => row.Element(target + "Detail")!.Value));
        var rows = output.Root.Elements(target + "Row").ToArray();
        Assert.Equal("a-1-ok", rows[0].Element(target + "Summary")!.Value);
        Assert.Null(rows[1].Element(target + "Summary"));
        Assert.Contains("Source XSD validation failed", Assert.Throws<ArgumentException>(() => engine.Transform(
            "<Order xmlns='urn:source'><Item><Id>missing amount</Id></Item></Order>", TestContext.Current.CancellationToken)).Message);

        var invalidTarget = JsonSerializer.Deserialize<XmlMappingViewModel>(reopenedJson, Options)!;
        invalidTarget.Fields[1].SourcePath = "/s:Order/s:Item/s:Id";
        var invalidTargetEngine = new Mulse.CompatibilityPack.XmlMappingEngine(JsonSerializer.Serialize(invalidTarget, Options));
        Assert.Contains("Target XSD validation failed", Assert.Throws<ArgumentException>(() => invalidTargetEngine.Transform(sample, TestContext.Current.CancellationToken)).Message);
    }

    [Fact]
    public async Task SchemaSelections_CreateNamedPathsAndRefuseNamespaceConflicts()
    {
        using var http = new HttpClient(new SavingHandler()) { BaseAddress = new Uri("http://localhost/") };
        var tools = new XmlMappingSourceTools();
        Property(tools, "ApiClient").SetValue(tools, new MulseApiClient(http));
        Field(tools, "_sourceXsd").SetValue(tools, NativeMapImportTests.SourceXsd);
        Field(tools, "_targetXsd").SetValue(tools, NativeMapImportTests.TargetXsd);
        await (Task)Invoke(tools, "AnalyzeAsync", true)!;
        await (Task)Invoke(tools, "AnalyzeAsync", false)!;
        var source = Assert.IsType<XmlSchemaTreeViewModel>(Field(tools, "_sourceTree").GetValue(tools));
        var target = Assert.IsType<XmlSchemaTreeViewModel>(Field(tools, "_targetTree").GetValue(tools));
        var sourceSelection = new XmlSchemaSelectionViewModel(source.Roots.Single(), source.Roots.Single().Fields.Single(field => field.LocalPath == "/Order/Id"), source.Namespaces);
        var targetSelection = new XmlSchemaSelectionViewModel(target.Roots.Single(), target.Roots.Single().Fields.Single(field => field.LocalPath == "/Result/Number"), target.Namespaces);
        var editor = new XmlMappingEditor();
        Invoke(editor, "OnParametersSet");
        await (Task)Invoke(editor, "AddSchemaFieldAsync", new XmlSchemaFieldPairViewModel(sourceSelection, targetSelection))!;
        var map = JsonSerializer.Deserialize<XmlMappingViewModel>(editor.Value, Options)!;
        Assert.Equal("tn1:Result", map.TargetRoot);
        Assert.Equal("/sn1:Order/sn1:Id", Assert.Single(map.Fields).SourcePath);
        Assert.Equal("Number", Assert.Single(map.Fields).TargetPath);
        var original = editor.Value;
        sourceSelection = sourceSelection with { Namespaces = new Dictionary<string, string> { ["n1"] = "urn:different" } };
        await (Task)Invoke(editor, "AddSchemaFieldAsync", new XmlSchemaFieldPairViewModel(sourceSelection, targetSelection))!;
        Assert.Equal(original, editor.Value);
        Assert.Contains("conflict", Assert.IsType<string>(Field(editor, "_error").GetValue(editor)));
        Invoke(tools, "SetText", "changed", true);
        Assert.Null(Field(tools, "_sourceTree").GetValue(tools));
    }

    [Fact]
    public async Task PipelineScaffolds_AppearInTheImportPanelWithDownloadControlsAndWarnings()
    {
        var directory = Path.Combine(Path.GetTempPath(), "mulse-pipeline-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "Send.btp"), "<Document><Stages><Stage CategoryId='9d0e4107-4cce-4536-83fa-4a5040674ad6'><Components/></Stage></Stages></Document>");
            var project = Path.Combine(directory, "Pipelines.btproj");
            File.WriteAllText(project, "<Project><ItemGroup><Pipeline Include='Send.btp'/></ItemGroup></Project>");
            var analysis = await new BizTalkImportService().AnalyzeAsync(new AnalyzeBizTalkSolutionRequest { SourcePath = project }, TestContext.Current.CancellationToken);
            var view = JsonSerializer.Deserialize<BizTalkSolutionAnalysisViewModel>(JsonSerializer.Serialize(analysis, Options), Options)!;
            using var http = new HttpClient(new SavingHandler()) { BaseAddress = new Uri("http://localhost/") };
            await using var services = new ServiceCollection().AddLogging()
                .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).AddSingleton<NavigationManager>(new TestNavigation())
                .AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).BuildServiceProvider();
            await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
            await renderer.Dispatcher.InvokeAsync(async () =>
            {
                Designer? designer = null;
                var rendered = await renderer.RenderComponentAsync<DesignerHost>(ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    [nameof(DesignerHost.Capture)] = (Action<Designer>)(value => designer = value)
                }));
                Assert.NotNull(designer);
                Field(designer, "_bizTalkAnalysis").SetValue(designer, view);
                var request = Invoke(designer, "CurrentBizTalkAnalysisRequest")!;
                Field(designer, "_bizTalkAnalysisFingerprint").SetValue(designer, JsonSerializer.Serialize(request, request.GetType()));
                Field(designer, "_showBizTalkPanel").SetValue(designer, true);
                await designer.SetParametersAsync(ParameterView.Empty);
                var html = rendered.ToHtmlString();
                Assert.Contains(Assert.Single(view.FlowCandidates).ScaffoldedModules.Single().FileName, html);
                Assert.Contains("Download all (.zip)", html);
                Assert.Contains(">Download</button>", html);
                Assert.Contains("C# stubs fail until implemented", html);
                Assert.Contains("does not approve execution", html);
                Assert.True((bool)Property(designer, "BizTalkAnalysisIsCurrent").GetValue(designer)!);
                foreach (var name in new[] { "_additionalBindingPaths", "_additionalSourcePaths", "_additionalRulePaths", "_nativeHostConfigurationPath", "_nativeConfigurationHelperPaths" })
                {
                    var field = Field(designer, name); var original = field.GetValue(designer);
                    field.SetValue(designer, "changed");
                    Assert.False((bool)Property(designer, "BizTalkAnalysisIsCurrent").GetValue(designer)!);
                    field.SetValue(designer, original);
                }
                var mapSettings = (Dictionary<string, string>)Field(designer, "_nativeMapSettings").GetValue(designer)!;
                mapSettings["casesJson"] = "[{}]";
                Assert.False((bool)Property(designer, "BizTalkAnalysisIsCurrent").GetValue(designer)!);
                mapSettings["casesJson"] = "[]";
                var policies = (Dictionary<string, string>)Field(designer, "_nativePolicyVersions").GetValue(designer)!;
                policies["policy"] = "1.0";
                Assert.False((bool)Property(designer, "BizTalkAnalysisIsCurrent").GetValue(designer)!);
                policies.Clear();
                Field(designer, "_generateNativeBizTalkFlow").SetValue(designer, false);
                Assert.False((bool)Property(designer, "BizTalkAnalysisIsCurrent").GetValue(designer)!);
                Field(designer, "_generateNativeBizTalkFlow").SetValue(designer, true);
                Assert.True((bool)Property(designer, "BizTalkAnalysisIsCurrent").GetValue(designer)!);

                Field(designer, "_sourcePath").SetValue(designer, "different.btproj");
                await designer.SetParametersAsync(ParameterView.Empty);
                html = rendered.ToHtmlString();
                Assert.Contains("Import settings changed since analysis", html);
                Assert.Contains("disabled", html);
                Invoke(designer, "ApplyBizTalkCandidate", view.FlowCandidates.Single());
                Assert.Contains("Analyze the source again", Assert.IsType<string>(Field(designer, "_errorMessage").GetValue(designer)));
                await (Task)Invoke(designer, "DownloadBizTalkScaffoldedModulesAsync", view.FlowCandidates.Single())!;
                Assert.Contains("Analyze the source again", Assert.IsType<string>(Field(designer, "_errorMessage").GetValue(designer)));
                await (Task)Invoke(designer, "AnalyzeBizTalkAsync")!;
                Assert.Null(Field(designer, "_bizTalkAnalysis").GetValue(designer));
                Assert.False((bool)Property(designer, "BizTalkAnalysisIsCurrent").GetValue(designer)!);
            });
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task OperationControls_UpgradeVersionAndRejectInvalidMovesKindsAndExcessOperations()
    {
        var editor = new XmlMappingEditor();
        Property(editor, "Value").SetValue(editor, XmlMappingTests.Json());
        Invoke(editor, "OnParametersSet");
        var map = (XmlMappingViewModel)Field(editor, "_map").GetValue(editor)!;
        var field = map.Fields[0];
        await (Task)Invoke(editor, "AddOperationAsync", field)!;
        Assert.Equal(2, map.Version);
        var operation = Assert.Single(field.Operations);
        await (Task)Invoke(editor, "SetOperationKindAsync", operation, "Prefix")!;
        Assert.Equal("", operation.Argument);
        operation.Argument = "literal";
        await (Task)Invoke(editor, "SetOperationKindAsync", operation, "UppercaseAscii")!;
        Assert.Equal("literal", operation.Argument);
        await (Task)Invoke(editor, "ConfirmChangeAsync")!;
        Assert.Null(operation.Argument);
        var original = editor.Value;
        await (Task)Invoke(editor, "MoveOperationAsync", field, operation, -1)!;
        Assert.Equal(original, editor.Value);
        Assert.Contains("cannot be moved", Assert.IsType<string>(Field(editor, "_error").GetValue(editor)));
        await (Task)Invoke(editor, "SetOperationKindAsync", operation, "Unknown")!;
        Assert.Equal(original, editor.Value);
        Assert.Contains("supported string operation", Assert.IsType<string>(Field(editor, "_error").GetValue(editor)));
        for (var index = 1; index < 16; index++) await (Task)Invoke(editor, "AddOperationAsync", field)!;
        original = editor.Value;
        await (Task)Invoke(editor, "AddOperationAsync", field)!;
        Assert.Equal(16, field.Operations.Count);
        Assert.Equal(original, editor.Value);
        Assert.Contains("at most 16", Assert.IsType<string>(Field(editor, "_error").GetValue(editor)));
    }

    [Fact]
    public async Task RuntimeSchemas_AreAttachedOnlyByExplicitActionAndCanBeRemovedWithoutLosingFields()
    {
        using var http = new HttpClient(new SavingHandler()) { BaseAddress = new Uri("http://localhost/") };
        var tools = new XmlMappingSourceTools();
        Property(tools, "ApiClient").SetValue(tools, new MulseApiClient(http));
        Field(tools, "_sourceXsd").SetValue(tools, NativeMapImportTests.SourceXsd);
        Field(tools, "_targetXsd").SetValue(tools, NativeMapImportTests.TargetXsd);
        var editor = new XmlMappingEditor();
        Property(editor, "Value").SetValue(editor, XmlMappingTests.Json());
        Invoke(editor, "OnParametersSet");
        var field = ((XmlMappingViewModel)Field(editor, "_map").GetValue(editor)!).Fields[0];
        await (Task)Invoke(editor, "AddOperationAsync", field)!;
        Property(tools, "SchemasApplied").SetValue(tools, EventCallback.Factory.Create<XmlMappingSchemasViewModel>(new object(), schemas => (Task)Invoke(editor, "SetSchemasAsync", schemas)!));
        Property(tools, "SchemaInputsChanged").SetValue(tools, EventCallback.Factory.Create(new object(), () => Invoke(editor, "CancelChange")));
        await (Task)Invoke(tools, "AnalyzeAsync", true)!;
        Assert.Empty(JsonSerializer.Deserialize<XmlMappingViewModel>(editor.Value, Options)!.SourceSchemas);
        await (Task)Invoke(tools, "AttachSchemasAsync")!;
        var attached = JsonSerializer.Deserialize<XmlMappingViewModel>(editor.Value, Options)!;
        Assert.Equal(2, attached.Version);
        Assert.Equal(NativeMapImportTests.SourceXsd, Assert.Single(attached.SourceSchemas));
        Assert.Equal(NativeMapImportTests.TargetXsd, Assert.Single(attached.TargetSchemas));
        var valid = editor.Value;
        Field(tools, "_targetXsd").SetValue(tools, "<invalid>");
        await (Task)Invoke(tools, "AttachSchemasAsync")!;
        Assert.Equal(valid, editor.Value);
        Assert.Contains("existing mapping preserved", Assert.IsType<string>(Field(tools, "_error").GetValue(tools)));
        await (Task)Invoke(editor, "SetSchemasAsync", new XmlMappingSchemasViewModel([], []))!;
        Assert.Equal(valid, editor.Value);
        Assert.Contains("Replace runtime validation schemas", Assert.IsType<string>(Field(editor, "_pendingDescription").GetValue(editor)));
        await (Task)Invoke(tools, "SetText", "changed schema", true)!;
        Assert.Null(Field(editor, "_pendingChange").GetValue(editor));
        await (Task)Invoke(editor, "ConfirmChangeAsync")!;
        Assert.Equal(valid, editor.Value);
        await (Task)Invoke(editor, "SetSchemasAsync", new XmlMappingSchemasViewModel([], []))!;
        await (Task)Invoke(editor, "ConfirmChangeAsync")!;
        var removed = JsonSerializer.Deserialize<XmlMappingViewModel>(editor.Value, Options)!;
        Assert.Empty(removed.SourceSchemas);
        Assert.Empty(removed.TargetSchemas);
        Assert.Equal(JsonSerializer.Serialize(attached.Fields, Options), JsonSerializer.Serialize(removed.Fields, Options));
        Assert.Equal(attached.TargetRoot, removed.TargetRoot);
        await (Task)Invoke(editor, "UndoAsync")!;
        Assert.Equal(valid, editor.Value);
    }

    private static FlowViewModel View(PipelineDefinition pipeline)
        => JsonSerializer.Deserialize<FlowViewModel>(JsonSerializer.Serialize(FlowMappings.MapFlow(pipeline), Options), Options)!;
    private static FieldInfo Field(object target, string name) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static PropertyInfo Property(object target, string name) => target.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
    private static object? Invoke(object target, string name, params object?[] args) => target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);
    private static Dictionary<string, string> RenderSettings(Designer designer)
    {
        var render = ((IEnumerable)Field(designer, "_nodes").GetValue(designer)!).Cast<object>().Single(node => Property(node, "Stage").GetValue(node)!.ToString() == "Render");
        return (Dictionary<string, string>)Property(render, "Settings").GetValue(render)!;
    }

    private sealed class TrackingActivator : IComponentActivator
    {
        public List<IComponent> Created { get; } = [];
        public IComponent CreateInstance(Type componentType)
        {
            var component = (IComponent)Activator.CreateInstance(componentType)!;
            Created.Add(component);
            return component;
        }
    }

    private sealed class DesignerHost : ComponentBase
    {
        [Parameter] public Action<Designer>? Capture { get; set; }
        protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder)
        {
            builder.OpenComponent<Designer>(0);
            builder.AddAttribute(1, nameof(Designer.FlowId), "xml-map");
            builder.AddComponentReferenceCapture(2, value => Capture?.Invoke((Designer)value));
            builder.CloseComponent();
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
    private sealed class DelayedPreviewHandler : HttpMessageHandler
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<HttpResponseMessage> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            return Completion.Task.WaitAsync(cancellationToken);
        }
    }
    private sealed class SavingHandler : HttpMessageHandler
    {
        public PipelineDefinition? Saved { get; private set; }
        public int Saves { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            object payload;
            if (request.RequestUri!.AbsolutePath == "/api/flow-designer/xml-mapping/schemas")
            {
                var body = JsonSerializer.Deserialize<XmlSchemaAnalysisRequestViewModel>(await request.Content!.ReadAsStringAsync(cancellationToken), Options)!;
                payload = Service.Mapping.XmlSchemaInspector.Analyze(body.Schemas);
            }
            else if (request.RequestUri.AbsolutePath == "/api/flow-designer/xml-mapping/import-shared")
            {
                var body = JsonSerializer.Deserialize<XmlMappingImportRequestViewModel>(await request.Content!.ReadAsStringAsync(cancellationToken), Options)!;
                payload = Service.Mapping.BizTalkSharedMapConverter.Convert(body.MapXml, body.SourceSchemas, body.TargetSchemas, cancellationToken);
            }
            else if (request.RequestUri.AbsolutePath == "/api/flow-designer/xml-mapping/import")
            {
                var body = JsonSerializer.Deserialize<XmlMappingImportRequestViewModel>(await request.Content!.ReadAsStringAsync(cancellationToken), Options)!;
                try { payload = Service.Mapping.BizTalkNativeMapConverter.Convert(body.MapXml, body.SourceSchemas, body.TargetSchemas); }
                catch (ArgumentException exception)
                {
                    return new(HttpStatusCode.BadRequest) { Content = System.Net.Http.Json.JsonContent.Create(new Microsoft.AspNetCore.Mvc.ProblemDetails { Detail = exception.Message }) };
                }
            }
            else if (request.RequestUri.AbsolutePath == "/api/flow-designer/maps/preview")
            {
                var preview = JsonSerializer.Deserialize<XmlMapWorkspaceRequest>(await request.Content!.ReadAsStringAsync(cancellationToken), Options)!;
                payload = Service.Mapping.XmlMapWorkspacePreview.Evaluate(preview, cancellationToken);
            }
            else if (request.RequestUri.AbsolutePath == "/api/flow-designer/xml-mapping/preview")
            {
                var preview = JsonSerializer.Deserialize<XmlMappingPreviewRequestViewModel>(await request.Content!.ReadAsStringAsync(cancellationToken), Options)!;
                try
                {
                    var engine = new Mulse.CompatibilityPack.XmlMappingEngine(preview.MappingJson);
                    payload = new XmlMappingPreviewViewModel(engine.Transform(preview.SampleXml), engine.Xslt);
                }
                catch (ArgumentException exception)
                {
                    return new(HttpStatusCode.BadRequest) { Content = System.Net.Http.Json.JsonContent.Create(new Microsoft.AspNetCore.Mvc.ProblemDetails { Detail = exception.Message }) };
                }
            }
            else if (request.RequestUri.AbsolutePath is "/api/config-values/usages" or "/api/config-values/references") payload = Array.Empty<string>();
            else if (request.RequestUri.AbsolutePath == "/api/modules") payload = new ModuleViewModel[]
            {
                new("xml-mapping-render", "XML mapping render", "Render", "XML maps", [], [], [], []),
                new("structured-xml-map-render", "Structured XML map render", "Render", "XML maps", [], [], [], [])
            };
            else if (request.Method == HttpMethod.Post || request.Method == HttpMethod.Put)
            {
                var json = await request.Content!.ReadAsStringAsync(cancellationToken);
                Saved = request.Method == HttpMethod.Post
                    ? FlowMappings.MapPipeline(JsonSerializer.Deserialize<CreateFlowRequest>(json, Options)!)
                    : FlowMappings.MapPipeline(JsonSerializer.Deserialize<UpdateFlowRequest>(json, Options)!);
                Saves++;
                payload = FlowMappings.MapFlow(Saved);
            }
            else if (request.RequestUri.AbsolutePath.StartsWith("/api/flows/", StringComparison.Ordinal)) payload = FlowMappings.MapFlow(Saved ?? XmlMappingTests.Pipeline());
            else throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(payload, payload.GetType(), Options), System.Text.Encoding.UTF8, "application/json") };
        }
    }
}
