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
            var map = Assert.Single(activator.Maps);
            var modified = XsltVisualProposalTests.Billing.Replace("A &amp; B", "Reviewed", StringComparison.Ordinal);
            await (Task)Invoke(map, "Set", "xsltText", modified)!;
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
            Assert.NotNull(savedDocument.RootElement.GetProperty("nodes"));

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
            await (Task)Invoke(Assert.Single(activator.Maps), "Set", "xsltText", XsltVisualProposalTests.Billing.Replace("A &amp; B", "Reviewed", StringComparison.Ordinal))!;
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

    private static ServiceProvider Services(HttpClient http, Capture activator) => new ServiceCollection().AddLogging().AddSingleton<IComponentActivator>(activator)
        .AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
    private static FieldInfo Field(object target, string name) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static void Set(object target, string name, object? value) => target.GetType().GetProperty(name)!.SetValue(target, value);
    private static object? Invoke(object target, string name, params object?[] args) => target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);
    private sealed class Capture : IComponentActivator
    {
        public List<XmlMapEditor> Maps { get; } = [];
        public OdxMappingWorkspace? Workspace { get; private set; }
        public IComponent CreateInstance(Type type)
        {
            var component = (IComponent)Activator.CreateInstance(type)!;
            if (component is XmlMapEditor map) Maps.Add(map);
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
