using System.Reflection;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Mulse.CompatibilityPack;
using Mulse.Modules.Orchestration;
using Mulse.Ui.Components.Shared;
using Mulse.Ui.Models;
using Mulse.Ui.Services;

namespace Service.Tests;

public sealed class UnifiedEmbeddedMappingUiTests
{
    private static readonly ModuleViewModel[] Modules = [new("xslt-render", "XSLT", "Render", "Custom map", [], [], [], []), new("sink", "Synthetic sink", "Deliver", "Not executed", [], [], [], [])];
    internal static string Source()
    {
        const string xml = """
            <?xml version='1.0'?>
            <MetaModel xmlns='http://schemas.microsoft.com/BizTalk/2003/DesignerData'>
              <Element Type='ServiceDeclaration'><Property Name='Name' Value='Scratch'/><Element Type='ServiceBody'>
                <Element Type='Transform'><Property Name='Name' Value='Billing transform'/><Property Name='ClassName' Value='Demo.BillingMap'/>
                  <Element Type='MessagePartRef' ParentLink='Transform_InputMessagePartRef'><Property Name='MessageRef' Value='second-message'/></Element>
                  <Element Type='MessagePartRef' ParentLink='Transform_InputMessagePartRef'><Property Name='MessageRef' Value='first-message'/></Element>
                  <Element Type='MessagePartRef' ParentLink='Transform_OutputMessagePartRef'><Property Name='MessageRef' Value='result'/></Element>
                </Element>
                <Element Type='Send'><Property Name='Name' Value='Output'/><Property Name='PortName' Value='out'/><Property Name='MessageName' Value='result'/></Element>
              </Element></Element>
            </MetaModel>
            """;
        return JsonSerializer.Serialize(OdxProgramReader.Read(xml), JsonSerializerOptions.Web);
    }

    [Fact]
    public async Task NativeMapView_UsesExistingPersistenceAndLeavesControlFlowAndSharedChoicesUntouched()
    {
        var model = new NativeFlowEditorModel { Durable = true, RenderChoicesJson = "[]", Nodes = [new() { Id = "sequence", Kind = "Sequence", Children = [
            new() { Id = "map-statement", Name = "Billing map", Kind = "Render", Module = "xslt-render", InputMessages = ["second", "first"], MessageName = "result", Settings = new() { ["xsltText"] = XsltVisualProposalTests.Billing, ["custom"] = "keep" } },
            new() { Id = "source-blocker", Kind = "Blocked", BlockReason = "Source semantics require review" }
        ] }] };
        var original = JsonSerializer.Serialize(model, JsonSerializerOptions.Web);
        var saved = original;
        using var http = new HttpClient { BaseAddress = new("http://localhost/") };
        var activator = new Capture();
        await using var services = Services(http, activator);
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var rendered = await renderer.RenderComponentAsync<NativeFlowEditor>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Value"] = original, ["Modules"] = Modules, ["MappingOnly"] = true,
                ["OpenStepRequested"] = EventCallback.Factory.Create<string>(new object(), _ => { }), ["ValueChanged"] = EventCallback.Factory.Create<string>(new object(), value => saved = value) }));
            var html = rendered.ToHtmlString();
            Assert.Contains("Embedded native maps", html);
            Assert.Contains("Billing map (map-statement)", html);
            Assert.Contains("second, first", html);
            Assert.Contains("Edit this native statement in Augment", html);
            Assert.DoesNotContain("Native augment graph", html);
            Assert.DoesNotContain("Run native", html);
            Assert.Equal(original, saved);
            var map = Assert.Single(activator.XsltEditors);
            Assert.Empty(activator.Maps);
            var modified = XsltVisualProposalTests.Billing.Replace("A &amp; B", "Reviewed", StringComparison.Ordinal);
            await (Task)Invoke(map, "SetSettingAsync", "xsltText", modified)!;
            var reopened = JsonSerializer.Deserialize<NativeFlowEditorModel>(saved, JsonSerializerOptions.Web)!;
            Assert.True(reopened.Durable);
            Assert.Equal("[]", reopened.RenderChoicesJson);
            var statement = reopened.Nodes[0].Children[0];
            Assert.Equal("map-statement", statement.Id);
            Assert.Equal(new[] { "second", "first" }, statement.InputMessages);
            Assert.Equal("result", statement.MessageName);
            Assert.Equal("keep", statement.Settings["custom"]);
            Assert.Equal(modified, statement.Settings["xsltText"]);
            Assert.Equal("Source semantics require review", reopened.Nodes[0].Children[1].BlockReason);
            model.Nodes[0].Children[0].Settings["xsltText"] = modified;
            Assert.Equal(JsonSerializer.Serialize(model, JsonSerializerOptions.Web), JsonSerializer.Serialize(reopened, JsonSerializerOptions.Web));
        });
    }

    [Fact]
    public async Task NativeXmlStatement_EditSaveReopenPreservesBindingsAndSiblingSource()
    {
        var definition = new NativeFlowEditorModel
        {
            Durable = true,
            RenderChoicesJson = "[]",
            Nodes = [new() { Id = "sequence", Kind = "Sequence", Children =
            [
                new() { Id = "xml-map", Name = "Invoice map", Kind = "Render", Module = "xml-mapping-render", InputMessages = ["second", "first"], MessageName = "result", Settings = new() { ["mappingJson"] = XmlMappingTests.Json(), ["custom"] = "retain" } },
                new() { Id = "unavailable", Kind = "Render", Module = "missing-renderer", InputMessages = ["source"], MessageName = "untouched", Settings = new() { ["opaque"] = "preserve" } }
            ] }]
        };
        var original = JsonSerializer.Serialize(definition, JsonSerializerOptions.Web);
        var saved = original;
        var activator = new Capture();
        using var http = new HttpClient { BaseAddress = new("http://localhost/") };
        await using var services = Services(http, activator);
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var modules = Modules.Append(new ModuleViewModel("xml-mapping-render", "XML mapping", "Render", "Maps XML", [], [], [], [])).ToArray();

        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var parameters = new Dictionary<string, object?>
            {
                ["Value"] = original,
                ["Modules"] = modules,
                ["MappingOnly"] = true,
                ["ValueChanged"] = EventCallback.Factory.Create<string>(new object(), value => saved = value)
            };
            var rendered = await renderer.RenderComponentAsync<NativeFlowEditor>(ParameterView.FromDictionary(parameters));
            Assert.Contains("Module: xml-mapping-render. Ordered named inputs: second, first. Output message: result.", rendered.ToHtmlString());
            Assert.Contains("This renderer is not loaded. Its settings are preserved", rendered.ToHtmlString());
            Assert.Equal(original, saved);

            var mapEditor = Assert.Single(activator.Maps);
            var editedJson = XmlMappingTests.Json().Replace("t:Header/t:Number", "t:Header/t:Invoice", StringComparison.Ordinal);
            await (Task)Invoke(mapEditor, "Set", "mappingJson", editedJson)!;
            using var savedDocument = JsonDocument.Parse(saved);
            var savedDefinition = JsonSerializer.Deserialize<NativeFlowEditorModel>(saved, JsonSerializerOptions.Web)!;
            var sequence = Assert.Single(savedDefinition.Nodes);
            var statement = sequence.Children[0];
            Assert.Equal("xml-map", statement.Id);
            Assert.Equal(new[] { "second", "first" }, statement.InputMessages);
            Assert.Equal("result", statement.MessageName);
            Assert.Equal(editedJson, statement.Settings["mappingJson"]);
            Assert.Equal("retain", statement.Settings["custom"]);
            Assert.Equal("[]", savedDefinition.RenderChoicesJson);
            Assert.Equal("missing-renderer", sequence.Children[1].Module);
            Assert.Equal("preserve", sequence.Children[1].Settings["opaque"]);
            Assert.Equal("unavailable", sequence.Children[1].Id);
            Assert.Equal(JsonValueKind.Array, savedDocument.RootElement.GetProperty("nodes").ValueKind);

            parameters["Value"] = saved;
            var reopened = await renderer.RenderComponentAsync<NativeFlowEditor>(ParameterView.FromDictionary(parameters));
            Assert.Contains("Module: xml-mapping-render. Ordered named inputs: second, first. Output message: result.", reopened.ToHtmlString());
            Assert.Equal(editedJson, JsonSerializer.Deserialize<NativeFlowEditorModel>(saved, JsonSerializerOptions.Web)!.Nodes[0].Children[0].Settings["mappingJson"]);
            var output = System.Xml.Linq.XDocument.Parse(new XmlMappingEngine(editedJson).Transform(XmlMappingTests.Sample, TestContext.Current.CancellationToken));
            XNamespace target = "urn:target";
            Assert.Equal("42", output.Root!.Element(target + "Header")!.Element(target + "Invoice")!.Value);
        });
    }

    [Fact]
    public async Task NativeMapOwner_IdenticalOwnersAndStaleStatementCallbacksRemainIsolated()
    {
        var model = new NativeFlowEditorModel { Nodes = [new() { Id = "first", Kind = "Render", Module = "render-pipeline", Settings = new() { ["stagesJson"] = "[]" } }, new() { Id = "second", Kind = "Render", Module = "xslt-render", Settings = new() { ["xsltText"] = XsltVisualProposalTests.Billing } }] };
        var source = JsonSerializer.Serialize(model, JsonSerializerOptions.Web);
        var first = new Dictionary<string, string> { ["flowJson"] = source, ["other"] = "first" };
        var second = new Dictionary<string, string> { ["flowJson"] = source, ["other"] = "second" };
        var workspace = new MappingWorkspaceSession(); workspace.BeginDraft("native owner");
        var editor = new NativeFlowEditor();
        Set(editor, "Owner", first); Set(editor, "Value", source); Set(editor, "Workspace", workspace);
        Set(editor, "ValueChanged", EventCallback.Factory.Create<string>(new object(), value => first["flowJson"] = value));
        Invoke(editor, "OnParametersSet");
        var firstScope = Assert.IsType<MappingOwnerScope>(Field(editor, "_workspaceScope").GetValue(editor));
        var firstModel = Assert.IsType<NativeFlowEditorModel>(Field(editor, "_model").GetValue(editor));
        var old = firstModel.Nodes[0];
        var statementScope = Assert.IsType<MappingOwnerScope>(Invoke(editor, "GetStatementScope", old));
        workspace.SetCapabilities(statementScope.Identity, [new("Preview", MappingCapabilityStatus.Editable, "")]);
        var ticket = workspace.BeginOperation(statementScope.Identity, "Preview", "snapshot");
        await (Task)Invoke(editor, "SetMapSetting", old, "stagesJson", "[{\"module\":\"xslt-render\",\"settings\":{}}]")!;
        Assert.False(workspace.IsCurrent(ticket, "snapshot"));
        var saved = JsonSerializer.Deserialize<NativeFlowEditorModel>(first["flowJson"], JsonSerializerOptions.Web)!;
        Assert.Equal(XsltVisualProposalTests.Billing, saved.Nodes[1].Settings["xsltText"]);
        Assert.Equal("first", first["other"]);
        Set(editor, "Owner", second); Set(editor, "Value", source);
        Set(editor, "ValueChanged", EventCallback.Factory.Create<string>(new object(), value => second["flowJson"] = value));
        Invoke(editor, "OnParametersSet");
        var secondScope = Assert.IsType<MappingOwnerScope>(Field(editor, "_workspaceScope").GetValue(editor));
        Assert.NotEqual(firstScope.Identity, secondScope.Identity);
        await (Task)Invoke(editor, "SetMapSetting", old, "stagesJson", "corrupt")!;
        Assert.Equal(source, second["flowJson"]);
        Assert.Contains("owner or source changed", Assert.IsType<string>(Field(editor, "_error").GetValue(editor)));
    }

    [Fact]
    public async Task NativeMapOwner_AncestorRevisionInvalidatesOldStatementsAndChoicesAfterRefresh()
    {
        var model = new NativeFlowEditorModel { RenderChoicesJson = "[]", Nodes = [new() { Id = "first", Kind = "Render", Module = "render-pipeline", Settings = new() { ["stagesJson"] = "[]" } }] };
        var source = JsonSerializer.Serialize(model, JsonSerializerOptions.Web);
        var owner = new Dictionary<string, string> { ["flowJson"] = source };
        var workspace = new MappingWorkspaceSession(); workspace.BeginDraft("native revision");
        var editor = new NativeFlowEditor();
        Set(editor, "Owner", owner); Set(editor, "Value", source); Set(editor, "Workspace", workspace);
        Set(editor, "ValueChanged", EventCallback.Factory.Create<string>(new object(), value => owner["flowJson"] = value));
        Invoke(editor, "OnParametersSet");
        var statement = Assert.IsType<NativeFlowEditorModel>(Field(editor, "_model").GetValue(editor)).Nodes[0];
        var choices = Assert.IsType<Dictionary<string, string>>(Field(editor, "_sharedChoices").GetValue(editor));
        workspace.RecordMutation(workspace.Root.Identity);
        workspace.RecordMutation(workspace.Root.Identity);
        await (Task)Invoke(editor, "SetMapSetting", statement, "stagesJson", "stale")!;
        Assert.Equal(source, owner["flowJson"]);
        Invoke(editor, "OnParametersSet");
        Assert.NotSame(statement, Assert.IsType<NativeFlowEditorModel>(Field(editor, "_model").GetValue(editor)).Nodes[0]);
        await (Task)Invoke(editor, "SetMapSetting", statement, "stagesJson", "stale")!;
        choices["casesJson"] = "stale";
        await (Task)Invoke(editor, "SharedChoicesChanged", choices)!;
        Assert.Equal(source, owner["flowJson"]);
        Assert.Contains("owner or source changed", Assert.IsType<string>(Field(editor, "_error").GetValue(editor)));
    }

    [Theory]
    [InlineData("{\"version\":1,\"Version\":1,\"nodes\":[]}")]
    [InlineData("{\"version\":1,\"nodes\":[{\"id\":\"a\",\"Id\":\"b\"}]}")]
    public void NativeMapOwner_AmbiguousSourceIsReadOnlyAndPreserved(string source)
    {
        var owner = new Dictionary<string, string> { ["flowJson"] = source };
        var workspace = new MappingWorkspaceSession(); workspace.BeginDraft("native ambiguity");
        var editor = new NativeFlowEditor();
        Set(editor, "Owner", owner); Set(editor, "Value", source); Set(editor, "Workspace", workspace);
        Invoke(editor, "OnParametersSet");
        var scope = Assert.IsType<MappingOwnerScope>(Field(editor, "_workspaceScope").GetValue(editor));
        Assert.Equal(MappingCapabilityStatus.SourceOnly, workspace.GetCapability(scope.Identity, "EditMaps").Status);
        Assert.Contains("duplicate", Assert.IsType<string>(Field(editor, "_error").GetValue(editor)), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(source, owner["flowJson"]);
    }

    [Fact]
    public void NativeStatementNavigation_FocusesRequestedGraphNodeWithoutRewritingJson()
    {
        var model = new NativeFlowEditorModel { Nodes = [new() { Id = "a" }, new() { Id = "b" }] };
        var original = JsonSerializer.Serialize(model, JsonSerializerOptions.Web);
        var editor = new NativeFlowEditor();
        Set(editor, "Value", original);
        Set(editor, "FocusedNodeId", "b");
        Invoke(editor, "OnParametersSet");
        Assert.Equal("b", Field(editor, "_selectedNodeId").GetValue(editor));
        Invoke(editor, "SelectGraphNode", "a");
        Set(editor, "FocusedNodeId", null);
        Invoke(editor, "OnParametersSet");
        Set(editor, "FocusedNodeId", "b");
        Invoke(editor, "OnParametersSet");
        Assert.Equal("b", Field(editor, "_selectedNodeId").GetValue(editor));
        Assert.Equal(original, editor.Value);
    }

    [Fact]
    public async Task OdxInventory_PreservesSourceInputOrderAndShowsExactIdentityWithoutRewritingSource()
    {
        var source = Source();
        using var http = new HttpClient();
        await using var services = Services(http, new Capture());
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var rendered = await renderer.RenderComponentAsync<OdxMappingInventory>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["ProgramJson"] = source }));
            var html = rendered.ToHtmlString();
            Assert.Contains("ODX source transforms", html);
            Assert.Contains("Demo.BillingMap", html);
            Assert.Contains("second-message, first-message", html);
            Assert.Contains("Outputs: result", html);
            Assert.Contains("does not translate expression-based transforms", html);
            Assert.DoesNotContain("Unable to list", html);
        });
    }

    [Theory]
    [InlineData("<not-json>")]
    [InlineData("{\"version\":2,\"roots\":[]}")]
    [InlineData("{\"version\":1,\"version\":1,\"roots\":[]}")]
    [InlineData("{\"version\":1,\"roots\":[{\"id\":1,\"shapeType\":\"Transform\"}]}")]
    public async Task InvalidOdxInventory_FailsExplicitlyWithoutPartialInventory(string source)
    {
        using var http = new HttpClient();
        await using var services = Services(http, new Capture());
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var rendered = await renderer.RenderComponentAsync<OdxMappingInventory>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["ProgramJson"] = source }));
            var html = rendered.ToHtmlString();
            Assert.Contains("Unable to list source transforms", html);
            Assert.Contains("Original source and choices are unchanged", html);
            Assert.DoesNotContain("aria-label=\"ODX source transforms\"", html);
        });
    }

    [Theory]
    [InlineData("[{\"value\":\"Demo.BillingMap\",\"module\":\"xslt-render\",\"settings\":{}}]", true)]
    [InlineData("[{\"value\":\"demo.BillingMap\",\"module\":\"xslt-render\",\"settings\":{}}]", false)]
    [InlineData("[{\"value\":\"Demo.BillingMap\",\"module\":\"xslt-render\",\"settings\":{}},{\"value\":\"Demo.BillingMap\",\"module\":\"xslt-render\",\"settings\":{}}]", false)]
    [InlineData("[{\"value\":\"Other.Map\",\"Value\":\"Demo.BillingMap\",\"module\":\"xslt-render\",\"settings\":{}}]", false)]
    [InlineData("{invalid}", false)]
    public async Task OdxTransformChoiceNavigation_UsesUniqueExactIdentityWithoutChangingSettings(string choices, bool found)
    {
        var settings = new Dictionary<string, string> { ["programJson"] = Source(), ["casesJson"] = choices, ["sendsJson"] = "[]" };
        var original = JsonSerializer.Serialize(settings);
        using var http = new HttpClient { BaseAddress = new("http://localhost/") };
        var activator = new Capture();
        await using var services = Services(http, activator);
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var rendered = await renderer.RenderComponentAsync<OdxMappingWorkspace>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Settings"] = settings, ["Modules"] = Modules }));
            Assert.Contains("Find configured choice for Demo.BillingMap", rendered.ToHtmlString());
            var workspace = Assert.IsType<OdxMappingWorkspace>(activator.Workspace);
            Invoke(workspace, "OpenChoice", "Demo.BillingMap");
            await workspace.SetParametersAsync(ParameterView.Empty);
            var html = rendered.ToHtmlString();
            if (found)
            {
                Assert.Contains("Editing map for choice: Demo.BillingMap", html);
                Assert.Contains("does not validate or enable the source transform", html);
                Invoke(workspace, "OpenChoice", "Missing.Map");
                await workspace.SetParametersAsync(ParameterView.Empty);
                html = rendered.ToHtmlString();
                Assert.Contains("No unique exact choice", html);
                Assert.DoesNotContain("Editing map for choice:", html);
            }
            else
            {
                Assert.Contains("No unique exact choice", html);
                Assert.DoesNotContain("Editing map for choice:", html);
            }
            Assert.Equal(original, JsonSerializer.Serialize(settings));
        });
    }

    [Fact]
    public async Task OdxChoiceNavigation_RejectsReplacedSourceBeforeRerender()
    {
        const string choices = "[{\"value\":\"Demo.BillingMap\",\"module\":\"xslt-render\",\"settings\":{}}]";
        var settings = new Dictionary<string, string> { ["programJson"] = Source(), ["casesJson"] = choices, ["sendsJson"] = "[]" };
        using var http = new HttpClient { BaseAddress = new("http://localhost/") };
        var activator = new Capture();
        await using var services = Services(http, activator);
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            await renderer.RenderComponentAsync<OdxMappingWorkspace>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Settings"] = settings, ["Modules"] = Modules }));
            var workspace = Assert.IsType<OdxMappingWorkspace>(activator.Workspace);
            var editor = Assert.IsType<RenderDispatchEditor>(Field(workspace, "_choices").GetValue(workspace));
            var old = ((System.Collections.IList)Field(editor, "_choices").GetValue(editor)!)[0]!;
            settings["casesJson"] = "[]";
            Assert.False(editor.TryOpenChoice("Demo.BillingMap"));
            Invoke(editor, "SelectChoice", old);
            Assert.Null(Field(editor, "_selectedChoice").GetValue(editor));
            Assert.Equal("[]", settings["casesJson"]);
        });
    }

    [Theory]
    [InlineData("[{\"value\":\"A\",\"Value\":\"B\",\"module\":\"xslt-render\",\"settings\":{}}]")]
    [InlineData("[{\"value\":\"A\",\"module\":\"xslt-render\",\"settings\":{\"x\":\"1\",\"X\":\"2\"}}]")]
    public async Task OdxChoices_DuplicatePropertiesAreSourceOnlyAndNeverRewritten(string choices)
    {
        var settings = new Dictionary<string, string> { ["casesJson"] = choices };
        var session = new MappingWorkspaceSession();
        session.BeginDraft("odx");
        var editor = new RenderDispatchEditor();
        Set(editor, "Settings", settings);
        Set(editor, "Workspace", session);
        Set(editor, "OdxMode", true);
        Invoke(editor, "OnParametersSet");
        var scope = Assert.IsType<MappingOwnerScope>(Field(editor, "_workspaceScope").GetValue(editor));
        Assert.Equal(MappingCapabilityStatus.SourceOnly, session.GetCapability(scope.Identity, "EditChoices").Status);
        Assert.Contains("duplicate", Assert.IsType<string>(Field(editor, "_error").GetValue(editor)), StringComparison.OrdinalIgnoreCase);
        await (Task)Invoke(editor, "Add")!;
        Assert.Equal(choices, settings["casesJson"]);
    }

    [Fact]
    public async Task OdxChoices_StaleRowsAndExternalChangesNeverOverwriteAnotherOwner()
    {
        const string choices = "[{\"value\":\"Demo.BillingMap\",\"module\":\"xslt-render\",\"settings\":{\"marker\":\"original\"}}]";
        var first = new Dictionary<string, string> { ["casesJson"] = choices };
        var second = new Dictionary<string, string>(first);
        var editor = new RenderDispatchEditor();
        Set(editor, "Settings", first);
        Set(editor, "OdxMode", true);
        Invoke(editor, "OnParametersSet");
        var old = ((System.Collections.IList)Field(editor, "_choices").GetValue(editor)!)[0]!;
        Set(editor, "Settings", second);
        Invoke(editor, "OnParametersSet");
        await (Task)Invoke(editor, "SetSetting", old, "marker", "stale")!;
        await (Task)Invoke(editor, "PersistChoice", old)!;
        Assert.Equal(choices, second["casesJson"]);
        var current = ((System.Collections.IList)Field(editor, "_choices").GetValue(editor)!)[0]!;
        second["casesJson"] = "[]";
        await (Task)Invoke(editor, "SetSetting", current, "marker", "stale")!;
        Assert.Equal("[]", second["casesJson"]);
        Assert.Equal(choices, first["casesJson"]);
        Assert.Contains("owner or source changed", Assert.IsType<string>(Field(editor, "_error").GetValue(editor)));
    }

    [Fact]
    public async Task OdxChoices_SourceRepairUndoRedoPreservesInvalidOriginal()
    {
        const string invalid = "[{\"value\":\"A\",\"Value\":\"B\",\"module\":\"xslt-render\",\"settings\":{}}]";
        var settings = new Dictionary<string, string> { ["casesJson"] = invalid };
        var editor = new RenderDispatchEditor();
        Set(editor, "Settings", settings);
        Set(editor, "OdxMode", true);
        Invoke(editor, "OnParametersSet");
        await (Task)Invoke(editor, "ReplaceJson", new ChangeEventArgs { Value = "[]" })!;
        Assert.Equal("[]", settings["casesJson"]);
        await (Task)Invoke(editor, "UndoAsync")!;
        Assert.Equal(invalid, settings["casesJson"]);
        await (Task)Invoke(editor, "RedoAsync")!;
        Assert.Equal("[]", settings["casesJson"]);
    }

    [Fact]
    public async Task OdxMapOnlySendEditor_PreservesAdapterAndDestinationWhileSavingStageEdits()
    {
        var source = Source();
        using var parsedSource = JsonDocument.Parse(source);
        var sendId = parsedSource.RootElement.GetProperty("roots")[0].GetProperty("children")[0].GetProperty("children")[1].GetProperty("id").GetInt32();
        var settings = new Dictionary<string, string> { ["programJson"] = source, ["sendsJson"] = JsonSerializer.Serialize(new[] { new { nodeId = sendId, module = "sink", settings = new Dictionary<string, string> { ["path"] = "never-deliver", ["expectsResponse"] = "false" }, pipeline = new[] { new { module = "xslt-render", settings = new Dictionary<string, string> { ["xsltText"] = XsltVisualProposalTests.Billing } } } } }) };
        using var http = new HttpClient { BaseAddress = new("http://localhost/") };
        var activator = new Capture();
        await using var services = Services(http, activator);
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var rendered = await renderer.RenderComponentAsync<OdxSendEditor>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Settings"] = settings, ["Modules"] = Modules, ["MappingOnly"] = true }));
            var html = rendered.ToHtmlString();
            Assert.Contains("ODX send-adapter map stages", html);
            Assert.DoesNotContain("Outbound delivery module", html);
            Assert.DoesNotContain("Add send adapter", html);
            Assert.DoesNotContain("Remove send adapter", html);
            Assert.DoesNotContain("never-deliver", html);
            Assert.Empty(activator.Maps);
            await (Task)Invoke(Assert.Single(activator.XsltEditors), "SetSettingAsync", "xsltText", XsltVisualProposalTests.Billing.Replace("A &amp; B", "Reviewed", StringComparison.Ordinal))!;
            using var saved = JsonDocument.Parse(settings["sendsJson"]);
            var adapter = saved.RootElement[0];
            Assert.Equal(sendId, adapter.GetProperty("nodeId").GetInt32());
            Assert.Equal("sink", adapter.GetProperty("module").GetString());
            Assert.Equal("never-deliver", adapter.GetProperty("settings").GetProperty("path").GetString());
            Assert.Equal("false", adapter.GetProperty("settings").GetProperty("expectsResponse").GetString());
            Assert.Contains("Reviewed", adapter.GetProperty("pipeline")[0].GetProperty("settings").GetProperty("xsltText").GetString()!);
            Assert.Equal(source, settings["programJson"]);
        });
    }

    [Fact]
    public async Task OdxSendPipeline_DuplicateSourcePropertiesKeepBindingsReadOnly()
    {
        var validSource = Source();
        var ambiguousSource = validSource.Replace("\"version\":1", "\"version\":1,\"version\":1", StringComparison.Ordinal);
        using var parsedSource = JsonDocument.Parse(validSource);
        var sendId = parsedSource.RootElement.GetProperty("roots")[0].GetProperty("children")[0].GetProperty("children")[1].GetProperty("id").GetInt32();
        var sends = JsonSerializer.Serialize(new[] { new { nodeId = sendId, module = "sink", settings = new Dictionary<string, string>(), pipeline = new[] { new { module = "xslt-render", settings = new Dictionary<string, string> { ["xsltText"] = XsltVisualProposalTests.Billing } } } } });
        var settings = new Dictionary<string, string> { ["programJson"] = ambiguousSource, ["sendsJson"] = sends };
        var originalSends = settings["sendsJson"];
        var workspace = new MappingWorkspaceSession();
        workspace.BeginDraft("odx ambiguous source");
        var editor = new OdxSendEditor();
        Set(editor, "Settings", settings);
        Set(editor, "Modules", Modules);
        Set(editor, "Workspace", workspace);
        Set(editor, "MappingOnly", true);
        Invoke(editor, "OnParametersSet");
        var scope = Assert.IsType<MappingOwnerScope>(Field(editor, "_workspaceScope").GetValue(editor));
        Assert.Equal(MappingCapabilityStatus.SourceOnly, workspace.GetCapability(scope.Identity, "EditPipelines").Status);
        Assert.Contains("duplicate", Assert.IsType<string>(Field(editor, "_sourceError").GetValue(editor)), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(originalSends, settings["sendsJson"]);

        var activator = new Capture();
        using var http = new HttpClient { BaseAddress = new("http://localhost/") };
        await using var services = Services(http, activator);
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var rendered = await renderer.RenderComponentAsync<OdxSendEditor>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Settings"] = settings, ["Modules"] = Modules, ["MappingOnly"] = true }));
            var html = rendered.ToHtmlString();
            Assert.Contains("Unable to list program sends", html);
            Assert.Contains("Renderer-stage editing is read-only", html);
            Assert.DoesNotContain("Pipeline stage renderer", html);
            Assert.Empty(activator.Pipelines);
            Assert.Equal(originalSends, settings["sendsJson"]);
        });
    }

    [Fact]
    public async Task OdxMappingWorkspace_CascadesExactSendOwnerAndInvalidatesNestedPreviewTicket()
    {
        var source = Source();
        using var parsedSource = JsonDocument.Parse(source);
        var sendId = parsedSource.RootElement.GetProperty("roots")[0].GetProperty("children")[0].GetProperty("children")[1].GetProperty("id").GetInt32();
        var settings = new Dictionary<string, string>
        {
            ["programJson"] = source,
            ["casesJson"] = "[]",
            ["sendsJson"] = JsonSerializer.Serialize(new[] { new { nodeId = sendId, module = "sink", settings = new Dictionary<string, string> { ["destination"] = "keep" }, pipeline = new[] { new { module = "xslt-render", settings = new Dictionary<string, string> { ["xsltText"] = XsltVisualProposalTests.Billing } } } } })
        };
        var original = settings["sendsJson"];
        var session = new MappingWorkspaceSession();
        session.BeginDraft("odx");
        using var http = new HttpClient { BaseAddress = new("http://localhost/") };
        var activator = new Capture();
        await using var services = Services(http, activator);
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            RenderFragment child = builder =>
            {
                builder.OpenComponent<OdxMappingWorkspace>(0);
                builder.AddAttribute(1, "Settings", settings);
                builder.AddAttribute(2, "Modules", Modules);
                builder.CloseComponent();
            };
            await renderer.RenderComponentAsync<CascadingValue<MappingWorkspaceSession>>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Value"] = session, ["ChildContent"] = child
            }));
            Assert.Equal(original, settings["sendsJson"]);
            var pipeline = Assert.Single(activator.Pipelines);
            var scope = Assert.IsType<MappingOwnerScope>(Field(pipeline, "_workspaceScope").GetValue(pipeline));
            var sendEditor = Assert.Single(activator.SendEditors);
            var send = ((System.Collections.IList)Field(sendEditor, "_sends").GetValue(sendEditor)!)[0]!;
            var sendScope = Assert.IsType<MappingOwnerScope>(Invoke(sendEditor, "GetSendScope", send));
            Assert.StartsWith(sendScope.Identity.Path + "/", scope.Identity.Path, StringComparison.Ordinal);
            var ticket = session.BeginOperation(scope.Identity, "Preview", pipeline.Value);
            Assert.Empty(activator.Maps);
            await (Task)Invoke(Assert.Single(activator.XsltEditors), "SetSettingAsync", "xsltText", XsltVisualProposalTests.Billing.Replace("A &amp; B", "Reviewed", StringComparison.Ordinal))!;
            Assert.False(session.IsCurrent(ticket, ticket.SourceSnapshot));
            Assert.Equal(source, settings["programJson"]);
            Assert.Contains("keep", settings["sendsJson"]);
        });
    }

    [Fact]
    public async Task OdxSendPipeline_AncestorRevisionAndWorkspaceSwitchRejectOldCallbacks()
    {
        var source = Source();
        const string sends = "[{\"nodeId\":1,\"module\":\"sink\",\"settings\":{\"destination\":\"keep\"},\"pipeline\":[]}]";
        var settings = new Dictionary<string, string> { ["programJson"] = source, ["sendsJson"] = sends };
        var workspace = new MappingWorkspaceSession(); workspace.BeginDraft("odx ancestor");
        var editor = new OdxSendEditor();
        Set(editor, "Workspace", workspace); Set(editor, "Settings", settings); Set(editor, "Modules", Modules);
        Invoke(editor, "OnParametersSet");
        var old = ((System.Collections.IList)Field(editor, "_sends").GetValue(editor)!)[0]!;
        workspace.RecordMutation(workspace.Root.Identity);
        workspace.RecordMutation(workspace.Root.Identity);
        await (Task)Invoke(editor, "ChangePipeline", old, "[{\"module\":\"xslt-render\",\"settings\":{}}]")!;
        Assert.Equal(sends, settings["sendsJson"]);
        Invoke(editor, "OnParametersSet");
        var current = ((System.Collections.IList)Field(editor, "_sends").GetValue(editor)!)[0]!;
        Assert.NotSame(old, current);
        await (Task)Invoke(editor, "ChangePipeline", old, "[]")!;
        var replacement = new MappingWorkspaceSession(); replacement.BeginDraft("odx replacement");
        Set(editor, "Workspace", replacement);
        await (Task)Invoke(editor, "ChangePipeline", current, "[{\"module\":\"xslt-render\",\"settings\":{}}]")!;
        Assert.Equal(sends, settings["sendsJson"]);
        Invoke(editor, "OnParametersSet");
        Assert.NotSame(current, ((System.Collections.IList)Field(editor, "_sends").GetValue(editor)!)[0]);
        Assert.Equal(source, settings["programJson"]);
    }

    [Fact]
    public async Task OdxSendPipeline_IdenticalOwnersAndStaleCallbacksCannotCrossDrafts()
    {
        var source = Source();
        const string sends = "[{\"nodeId\":1,\"module\":\"sink\",\"settings\":{\"destination\":\"keep\"},\"pipeline\":[]}]";
        var first = new Dictionary<string, string> { ["programJson"] = source, ["sendsJson"] = sends };
        var second = new Dictionary<string, string>(first);
        var workspace = new MappingWorkspaceSession();
        workspace.BeginDraft("odx");
        var editor = new OdxSendEditor();
        Set(editor, "Workspace", workspace);
        Set(editor, "Settings", first);
        Set(editor, "Modules", Modules);
        Invoke(editor, "OnParametersSet");
        var firstSend = ((System.Collections.IList)Field(editor, "_sends").GetValue(editor)!)[0]!;
        var firstScope = Assert.IsType<MappingOwnerScope>(Invoke(editor, "GetSendScope", firstSend));
        var child = workspace.GetOwner(firstScope, firstSend, "renderer-pipeline", "[]");
        workspace.SetCapabilities(child.Identity, [new("Preview", MappingCapabilityStatus.Editable, "")]);
        var ticket = workspace.BeginOperation(child.Identity, "Preview", "[]");

        Set(editor, "Settings", second);
        Invoke(editor, "OnParametersSet");
        var secondSend = ((System.Collections.IList)Field(editor, "_sends").GetValue(editor)!)[0]!;
        var secondScope = Assert.IsType<MappingOwnerScope>(Invoke(editor, "GetSendScope", secondSend));
        Assert.NotSame(firstSend, secondSend);
        Assert.NotEqual(firstScope.Identity, secondScope.Identity);
        await (Task)Invoke(editor, "ChangePipeline", firstSend, "[{\"module\":\"xslt-render\",\"settings\":{}}]")!;
        Assert.Equal(sends, second["sendsJson"]);
        Assert.Contains("owner or source changed", Assert.IsType<string>(Field(editor, "_error").GetValue(editor)));

        Set(editor, "Settings", first);
        Invoke(editor, "OnParametersSet");
        var current = ((System.Collections.IList)Field(editor, "_sends").GetValue(editor)!)[0]!;
        first["sendsJson"] = "[]";
        await (Task)Invoke(editor, "ChangePipeline", current, "[{\"module\":\"xslt-render\",\"settings\":{}}]")!;
        Assert.Equal("[]", first["sendsJson"]);
        first["sendsJson"] = sends;
        Invoke(editor, "OnParametersSet");
        current = ((System.Collections.IList)Field(editor, "_sends").GetValue(editor)!)[0]!;
        await (Task)Invoke(editor, "ChangePipeline", current, "[{\"module\":\"xslt-render\",\"settings\":{}}]")!;
        Assert.Contains("xslt-render", first["sendsJson"]);
        Assert.Equal(sends, second["sendsJson"]);
        Assert.False(workspace.IsCurrent(ticket, "[]"));
        Assert.Equal(source, first["programJson"]);
    }

    [Fact]
    public async Task OdxSendPipeline_SourceReplacementRejectsOldCallbackAndEditPreservesSibling()
    {
        var source = Source();
        const string sends = "[{\"nodeId\":1,\"module\":\"sink\",\"settings\":{\"path\":\"first\"},\"pipeline\":[]},{\"nodeId\":2,\"module\":\"sink\",\"settings\":{\"path\":\"second\"},\"pipeline\":[{\"module\":\"xslt-render\",\"settings\":{\"marker\":\"keep\"}}]}]";
        var settings = new Dictionary<string, string> { ["programJson"] = source, ["sendsJson"] = sends, ["unrelated"] = "keep" };
        var editor = new OdxSendEditor();
        Set(editor, "Settings", settings);
        Invoke(editor, "OnParametersSet");
        var old = ((System.Collections.IList)Field(editor, "_sends").GetValue(editor)!)[0]!;
        settings["programJson"] = source + " ";
        await (Task)Invoke(editor, "ChangePipeline", old, "[{\"module\":\"xslt-render\",\"settings\":{}}]")!;
        Assert.Equal(sends, settings["sendsJson"]);
        Invoke(editor, "OnParametersSet");
        var current = ((System.Collections.IList)Field(editor, "_sends").GetValue(editor)!)[0]!;
        Assert.NotSame(old, current);
        await (Task)Invoke(editor, "ChangePipeline", old, "[]")!;
        Assert.Equal(sends, settings["sendsJson"]);
        await (Task)Invoke(editor, "ChangePipeline", current, "[{\"module\":\"xslt-render\",\"settings\":{\"marker\":\"new\"}}]")!;
        using var result = JsonDocument.Parse(settings["sendsJson"]);
        Assert.Equal("new", result.RootElement[0].GetProperty("pipeline")[0].GetProperty("settings").GetProperty("marker").GetString());
        Assert.Equal("second", result.RootElement[1].GetProperty("settings").GetProperty("path").GetString());
        Assert.Equal("keep", result.RootElement[1].GetProperty("pipeline")[0].GetProperty("settings").GetProperty("marker").GetString());
        Assert.Equal(source + " ", settings["programJson"]);
        Assert.Equal("keep", settings["unrelated"]);
    }

    [Fact]
    public async Task OdxSendPipeline_DuplicateStagePropertiesDoNotReplaceSavedPipeline()
    {
        var settings = new Dictionary<string, string>
        {
            ["programJson"] = Source(), ["sendsJson"] = "[{\"nodeId\":1,\"module\":\"sink\",\"settings\":{},\"pipeline\":[]}]"
        };
        var original = settings["sendsJson"];
        var editor = new OdxSendEditor();
        Set(editor, "Settings", settings);
        Invoke(editor, "OnParametersSet");
        var send = ((System.Collections.IList)Field(editor, "_sends").GetValue(editor)!)[0]!;
        await (Task)Invoke(editor, "ChangePipeline", send, "[{\"module\":\"xslt-render\",\"Module\":\"other\",\"settings\":{}}]")!;
        Assert.Equal(original, settings["sendsJson"]);
        Assert.Contains("duplicate", Assert.IsType<string>(Field(editor, "_error").GetValue(editor)), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("[{\"nodeId\":1,\"NodeId\":2,\"module\":\"sink\",\"settings\":{},\"pipeline\":[]}]")]
    [InlineData("[{\"nodeId\":1,\"module\":\"sink\",\"settings\":{\"x\":\"1\",\"X\":\"2\"},\"pipeline\":[]}]")]
    public void OdxSendPipeline_DuplicatePropertiesAreReadOnlyAndPreserved(string sends)
    {
        var settings = new Dictionary<string, string> { ["programJson"] = Source(), ["sendsJson"] = sends };
        var workspace = new MappingWorkspaceSession();
        workspace.BeginDraft("odx");
        var editor = new OdxSendEditor();
        Set(editor, "Settings", settings);
        Set(editor, "Workspace", workspace);
        Invoke(editor, "OnParametersSet");
        var scope = Assert.IsType<MappingOwnerScope>(Field(editor, "_workspaceScope").GetValue(editor));
        Assert.Equal(MappingCapabilityStatus.SourceOnly, workspace.GetCapability(scope.Identity, "EditPipelines").Status);
        Assert.Contains("duplicate", Assert.IsType<string>(Field(editor, "_error").GetValue(editor)), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(sends, settings["sendsJson"]);
    }

    private static ServiceProvider Services(HttpClient http, Capture activator) => new ServiceCollection().AddLogging().AddSingleton<IComponentActivator>(activator)
        .AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
    private static FieldInfo Field(object target, string name) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static void Set(object target, string name, object? value) => target.GetType().GetProperty(name)!.SetValue(target, value);
    private static object? Invoke(object target, string name, params object?[] args) => target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);
    private sealed class Capture : IComponentActivator
    {
        public List<XmlMapEditor> Maps { get; } = [];
        public List<XsltVisualProposalEditor> XsltEditors { get; } = [];
        public List<OdxSendEditor> SendEditors { get; } = [];
        public List<RenderPipelineEditor> Pipelines { get; } = [];
        public OdxMappingWorkspace? Workspace { get; private set; }
        public IComponent CreateInstance(Type type)
        {
            var component = (IComponent)Activator.CreateInstance(type)!;
            if (component is XmlMapEditor map) Maps.Add(map);
            if (component is XsltVisualProposalEditor xslt) XsltEditors.Add(xslt);
            if (component is OdxSendEditor send) SendEditors.Add(send);
            if (component is RenderPipelineEditor pipeline) Pipelines.Add(pipeline);
            if (component is OdxMappingWorkspace workspace) Workspace = workspace;
            return component;
        }
    }
    private sealed class NoJs : Microsoft.JSInterop.IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => throw new NotSupportedException();
        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args) => throw new NotSupportedException();
    }
}
