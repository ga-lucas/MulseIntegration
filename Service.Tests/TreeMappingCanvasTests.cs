using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Mulse.Modules.Mapping;
using Mulse.Ui.Components.Shared;
using Mulse.Ui.Models;
using Mulse.Ui.Services;

namespace Service.Tests;

public sealed class TreeMappingCanvasTests
{
    [Fact]
    public async Task CanvasButtons_SelectPathsAndConnectionWithoutMutatingDefinitions()
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var field = new ParsedDataFieldViewModel { SourcePath = "/order/id", TargetPath = "/invoice/id" };
            string? source = null, target = null;
            ParsedDataFieldViewModel? selected = null;
            var original = JsonSerializer.Serialize(field);
            var root = await renderer.MountAsync(new Dictionary<string, object?>
            {
                ["InputPaths"] = new[] { "/order/id" }, ["OutputPaths"] = new[] { "/invoice/id" },
                ["Fields"] = new[] { field },
                ["InputSelected"] = EventCallback.Factory.Create<string>(new object(), value => source = value),
                ["OutputSelected"] = EventCallback.Factory.Create<string>(new object(), value => target = value),
                ["MappingSelected"] = EventCallback.Factory.Create<ParsedDataFieldViewModel>(new object(), value => selected = value)
            });
            await renderer.ClickAsync(root, "Select source /order");
            Assert.Equal("/order", source);
            await renderer.ClickAsync(root, "Select source /order/id");
            await renderer.ClickAsync(root, "Select target /invoice/id");
            await renderer.ClickAsync(root, "Select connection to /invoice/id");
            Assert.Equal("/order/id", source);
            Assert.Equal("/invoice/id", target);
            Assert.Same(field, selected);
            Assert.Equal(original, JsonSerializer.Serialize(field));
        });
    }

    [Fact]
    public async Task Canvas_ShowsScopeAndBoundedTreesWithoutConcealingLimitations()
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var field = new ParsedDataFieldViewModel { Kind = "Array", SourceScope = "Root", SourcePath = "/items", TargetPath = "/lines", Conditions = [new()], TransformChain = [new()] };
            var rendered = await renderer.RenderComponentAsync<TreeMappingCanvas>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["InputPaths"] = Enumerable.Range(0, 1025).Select(i => "/input" + i).ToArray(),
                ["OutputPaths"] = new[] { "/lines" }, ["Fields"] = new[] { field }
            }));
            var html = rendered.ToHtmlString();
            Assert.Contains("at most 1,024 paths per tree", html);
            Assert.Contains("Root: /items; 1 condition(s); 1 chained transform(s)", html);
            Assert.Contains("Select connection to /lines", html);
            Assert.DoesNotContain("Select source /items", html);
        });
    }

    [Fact]
    public async Task Editor_PassesActualSelectionsToCanvasAndPreservesDefinitionUntilConnected()
    {
        using var http = new HttpClient { BaseAddress = new Uri("http://localhost/") };
        var activator = new TrackingActivator();
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IComponentActivator>(activator)
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["mappingJson"] = "{\"inputFields\":[\"/id\"],\"outputFields\":[\"/out\"]}" };
            var original = settings["mappingJson"];
            await renderer.RenderComponentAsync<ParsedDataMappingEditor>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Settings"] = settings }));
            Assert.Null(activator.Canvas!.SelectedInput);
            Assert.Null(activator.Canvas.SelectedOutput);
            await activator.Canvas.InputSelected.InvokeAsync("/id");
            await activator.Canvas.OutputSelected.InvokeAsync("/out");
            Assert.Equal("/id", activator.Canvas.SelectedInput);
            Assert.Equal("/out", activator.Canvas.SelectedOutput);
            Assert.Equal(original, settings["mappingJson"]);
            await activator.Canvas.Connect.InvokeAsync();
            var map = ParsedDataMapping.ReadMap(settings["mappingJson"]);
            Assert.Equal("/id", Assert.Single(map.Fields).SourcePath);
            Assert.Equal("/out", map.Fields[0].TargetPath);
        });
    }

    [Fact]
    public void CanvasConnections_UseExistingRuntimeForJsonAndXmlAndRespectUndoAndOverlap()
    {
        var settings = new Dictionary<string, string> { ["mappingJson"] = "{\"recordPath\":\"/root\"}" };
        var editor = new ParsedDataMappingEditor { Settings = settings };
        Invoke(editor, "OnParametersSet");
        var before = settings["mappingJson"];
        Invoke(editor, "SelectCanvasInput", "/id");
        Invoke(editor, "SelectCanvasOutput", "/invoice/id");
        Assert.Equal(before, settings["mappingJson"]);
        Invoke(editor, "Connect");
        var mapped = settings["mappingJson"];
        var jsonOutput = ParsedDataMapping.Map(mapped, "{\"root\":{\"id\":\"123\"}}", "Json", TestContext.Current.CancellationToken);
        var xmlOutput = ParsedDataMapping.Map(mapped, "<root><id>123</id></root>", "Xml", TestContext.Current.CancellationToken);
        Assert.Equal("[{\"invoice\":{\"id\":\"123\"}}]", jsonOutput);
        Assert.Equal(jsonOutput, xmlOutput);
        Invoke(editor, "SelectCanvasInput", "/other");
        Invoke(editor, "SelectCanvasOutput", "/invoice");
        Invoke(editor, "Connect");
        Assert.Equal(mapped, settings["mappingJson"]);
        Assert.Contains("overlaps", (string)Field(editor, "_error").GetValue(editor)!);
        Invoke(editor, "Undo");
        Assert.Equal(before, settings["mappingJson"]);
        Invoke(editor, "Redo");
        Assert.Equal(mapped, settings["mappingJson"]);
    }

    [Fact]
    public void CanvasTemplates_CreateScopedNodesAndUndoWithoutReplacingExistingMappings()
    {
        var settings = new Dictionary<string, string> { ["mappingJson"] = "{}" };
        var editor = new ParsedDataMappingEditor { Settings = settings };
        Invoke(editor, "OnParametersSet");
        Invoke(editor, "SelectCanvasInput", "/orders");
        Invoke(editor, "SelectCanvasOutput", "/items");
        Invoke(editor, "AddCanvasTemplate", "Array");
        var map = (ParsedDataMapViewModel)Field(editor, "_map").GetValue(editor)!;
        var repeat = Assert.Single(map.Fields);
        Assert.Equal("Array", repeat.Kind);
        Assert.Equal("/orders", repeat.SourcePath);
        Assert.Equal("/items", repeat.TargetPath);
        var before = settings["mappingJson"];
        Invoke(editor, "OpenCanvasChildren");
        Invoke(editor, "SelectCanvasInput", "/id");
        Invoke(editor, "SelectCanvasOutput", "/number");
        Invoke(editor, "Connect");
        Assert.Equal("/number", Assert.Single(repeat.Fields).TargetPath);
        Invoke(editor, "Undo");
        Assert.Equal(before, settings["mappingJson"]);
    }

    [Fact]
    public void CanvasConstant_UsesSelectedTargetAndRejectsOverlaps()
    {
        var settings = new Dictionary<string, string> { ["mappingJson"] = "{}" };
        var editor = new ParsedDataMappingEditor { Settings = settings };
        Invoke(editor, "OnParametersSet");
        Invoke(editor, "SelectCanvasOutput", "/invoice/status");
        Invoke(editor, "AddCanvasConstant");
        var map = (ParsedDataMapViewModel)Field(editor, "_map").GetValue(editor)!;
        Assert.Equal("/invoice/status", Assert.Single(map.Fields).TargetPath);
        Assert.Equal("Constant", map.Fields[0].Kind);
        var before = settings["mappingJson"];
        Invoke(editor, "SelectCanvasOutput", "/invoice");
        Invoke(editor, "AddCanvasConstant");
        Assert.Equal(before, settings["mappingJson"]);
        Assert.Contains("overlaps", (string)Field(editor, "_error").GetValue(editor)!);
    }

    private static FieldInfo Field(object target, string name) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static object? Invoke(object target, string name, params object?[] args) => target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);
    private sealed class TrackingActivator : IComponentActivator
    {
        public TreeMappingCanvas? Canvas { get; private set; }
        public IComponent CreateInstance(Type type)
        {
            var component = (IComponent)Activator.CreateInstance(type)!;
            if (component is TreeMappingCanvas canvas) Canvas = canvas;
            return component;
        }
    }
    private sealed class NoJs : Microsoft.JSInterop.IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => throw new NotSupportedException();
        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args) => throw new NotSupportedException();
    }

#pragma warning disable BL0006
    private sealed class CanvasRenderer(IServiceProvider services) : Renderer(services, services.GetRequiredService<ILoggerFactory>())
    {
        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();
        protected override void HandleException(Exception exception) => throw exception;
        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => Task.CompletedTask;
        public async Task<int> MountAsync(Dictionary<string, object?> parameters)
        {
            var id = AssignRootComponentId(InstantiateComponent(typeof(TreeMappingCanvas)));
            await RenderRootComponentAsync(id, ParameterView.FromDictionary(parameters));
            return id;
        }
        public Task ClickAsync(int root, string label)
        {
            var frames = GetCurrentRenderTreeFrames(root);
            for (var index = 0; index < frames.Count; index++)
            {
                var element = frames.Array[index];
                if (element.FrameType != RenderTreeFrameType.Element) continue;
                var attributes = frames.Array.Skip(index + 1).TakeWhile(frame => frame.FrameType == RenderTreeFrameType.Attribute).ToArray();
                if (attributes.Any(frame => frame.AttributeName == "aria-label" && Equals(frame.AttributeValue, label)))
                    return DispatchEventAsync(attributes.Single(frame => frame.AttributeName == "onclick").AttributeEventHandlerId, null, new MouseEventArgs());
            }
            throw new InvalidOperationException($"Button not found: {label}");
        }
    }
#pragma warning restore BL0006
}
