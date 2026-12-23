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
    public async Task CanvasNavigation_CollapsesSearchesAndRevealsConnectionsWithoutEditingMap()
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var field = new ParsedDataFieldViewModel { SourcePath = "/orders/item/id", TargetPath = "/invoice/line/id" };
            var original = JsonSerializer.Serialize(field);
            ParsedDataFieldViewModel? selected = null;
            var root = await renderer.MountAsync(new Dictionary<string, object?>
            {
                ["InputPaths"] = new[] { "/orders/item/id", "/orders/item/name", "/orders2/id" },
                ["OutputPaths"] = new[] { "/invoice/line/id", "/invoice/line/name" },
                ["Fields"] = new[] { field },
                ["MappingSelected"] = EventCallback.Factory.Create<ParsedDataFieldViewModel>(new object(), value => selected = value)
            });
            Assert.Equal(2, renderer.ConnectionLineCount(root));
            await renderer.ClickAsync(root, "Collapse source /orders");
            Assert.False(renderer.HasElement(root, "Select source /orders/item/id"));
            Assert.True(renderer.HasElement(root, "Select source /orders2/id"));
            Assert.Equal("false", renderer.Attribute(root, "Expand source /orders", "aria-expanded"));
            Assert.Equal(1, renderer.ConnectionLineCount(root));
            await renderer.ClickAsync(root, "Collapse target /invoice");
            Assert.False(renderer.HasElement(root, "Select target /invoice/line/id"));
            Assert.Equal(0, renderer.ConnectionLineCount(root));
            Assert.Contains("Some connection endpoints are hidden", renderer.Text(root));
            Assert.True(renderer.HasElement(root, "Select connection to /invoice/line/id"));
            await renderer.InputAsync(root, "Find source paths", "  ITEM/ID  ");
            Assert.True(renderer.HasElement(root, "Select source /orders"));
            Assert.True(renderer.HasElement(root, "Select source /orders/item"));
            Assert.True(renderer.HasElement(root, "Select source /orders/item/id"));
            Assert.False(renderer.HasElement(root, "Select source /orders/item/name"));
            Assert.False(renderer.HasElement(root, "Select source /orders2/id"));
            Assert.Equal(true, renderer.Attribute(root, "Collapse source /orders", "disabled"));
            await renderer.InputAsync(root, "Find target paths", "not-found");
            Assert.Contains("No target paths to show", renderer.Text(root));
            Assert.Null(selected);
            Assert.Equal(original, JsonSerializer.Serialize(field));
            await renderer.ClickAsync(root, "Select connection to /invoice/line/id");
            Assert.Same(field, selected);
            Assert.Equal("", renderer.Attribute(root, "Find source paths", "value") ?? "");
            Assert.Equal("", renderer.Attribute(root, "Find target paths", "value") ?? "");
            Assert.True(renderer.HasElement(root, "Select source /orders/item/id"));
            Assert.True(renderer.HasElement(root, "Select target /invoice/line/id"));
            Assert.Equal(2, renderer.ConnectionLineCount(root));
            Assert.DoesNotContain("Some connection endpoints are hidden", renderer.Text(root));
            Assert.Equal(original, JsonSerializer.Serialize(field));
        });
    }

    [Fact]
    public async Task CanvasNavigation_ResetRestoresAllPathsAndKeepsWholeRecordSeparate()
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var field = new ParsedDataFieldViewModel { SourcePath = "", TargetPath = "/record" };
            var original = JsonSerializer.Serialize(field);
            var root = await renderer.MountAsync(new Dictionary<string, object?>
            {
                ["InputPaths"] = new[] { "/root/item/id" }, ["OutputPaths"] = new[] { "/record/id" },
                ["Fields"] = new[] { field }, ["Disabled"] = true
            });
            await renderer.ClickAsync(root, "Collapse source /root");
            await renderer.ClickAsync(root, "Collapse target /record");
            Assert.True(renderer.HasElement(root, "Select source (whole record)"));
            Assert.Equal(2, renderer.ConnectionLineCount(root));
            await renderer.InputAsync(root, "Find source paths", "not-found");
            Assert.False(renderer.HasElement(root, "Select source (whole record)"));
            await renderer.ClickButtonAsync(root, "Show all paths");
            Assert.True(renderer.HasElement(root, "Select source /root/item/id"));
            Assert.True(renderer.HasElement(root, "Select target /record/id"));
            Assert.Equal(true, renderer.Attribute(root, "Select source /root/item/id", "disabled"));
            Assert.Equal(original, JsonSerializer.Serialize(field));
        });
    }

    [Fact]
    public async Task Canvas_SearchIsOptionalAndActiveFiltersRemainVisibleAndResettable()
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var field = new ParsedDataFieldViewModel { SourcePath = "/source/id", TargetPath = "/target/id" };
            var original = JsonSerializer.Serialize(field);
            var root = await renderer.MountAsync(new Dictionary<string, object?>
            {
                ["InputPaths"] = new[] { "/source/id", "/source/name" },
                ["OutputPaths"] = new[] { "/target/id" }, ["Fields"] = new[] { field }
            });
            Assert.DoesNotContain("Clear search and show all paths", renderer.Text(root));
            Assert.DoesNotContain("matching connections", renderer.Text(root));
            await renderer.InputAsync(root, "Find source paths", "name");
            await renderer.InputAsync(root, "Find connections", "not-found");
            Assert.Contains("Search filters are active", renderer.Text(root));
            Assert.True(renderer.HasElement(root, "Select source /source/name"));
            Assert.False(renderer.HasElement(root, "Select source /source/id"));
            Assert.False(renderer.HasElement(root, "Select connection to /target/id"));
            await renderer.ClickButtonAsync(root, "Clear search and show all paths");
            Assert.DoesNotContain("Clear search and show all paths", renderer.Text(root));
            Assert.True(renderer.HasElement(root, "Select source /source/id"));
            Assert.True(renderer.HasElement(root, "Select connection to /target/id"));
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
    public async Task LargeTrees_SearchAllPathsPageIndependentlyAndRevealLateConnection()
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var inputs = Enumerable.Range(0, 2050).Select(index => $"/src/item{index:D4}").ToArray();
            var outputs = Enumerable.Range(0, 2050).Select(index => $"/tgt/item{index:D4}").ToArray();
            var connections = new[]
            {
                new TreeMappingConnection("Field", "/tgt/item2049", ["/src/item2049"], "late"),
                new TreeMappingConnection("Transform", "/tgt/item0000", ["/src/item0000", "/src/item2049"], "multiple sources")
            };
            var original = JsonSerializer.Serialize(connections);
            int? selected = null;
            var root = await renderer.MountSurfaceAsync(new Dictionary<string, object?>
            {
                ["InputPaths"] = inputs, ["OutputPaths"] = outputs, ["Connections"] = connections,
                ["InputSelected"] = EventCallback.Factory.Create<string>(new object(), _ => { }),
                ["OutputSelected"] = EventCallback.Factory.Create<string>(new object(), _ => { }),
                ["ConnectionSelected"] = EventCallback.Factory.Create<int>(new object(), value => selected = value)
            });
            Assert.Equal(1024, renderer.CountLabels(root, "Select source "));
            Assert.Equal(1024, renderer.CountLabels(root, "Select target "));
            Assert.Contains("Source page 1 of 3", renderer.Text(root));
            Assert.Contains("Target page 1 of 3", renderer.Text(root));
            Assert.True(renderer.HasElement(root, "Select source /src/item1022"));
            Assert.False(renderer.HasElement(root, "Select source /src/item1023"));
            Assert.False(renderer.HasElement(root, "Select target /tgt/item2049"));
            await renderer.ClickAsync(root, "Next source page");
            Assert.True(renderer.HasElement(root, "Select source /src/item1023"));
            Assert.False(renderer.HasElement(root, "Select source /src/item1022"));
            Assert.Contains("Target page 1 of 3", renderer.Text(root));
            await renderer.InputAsync(root, "Find source paths", "item");
            Assert.Contains("Source page 1 of 3", renderer.Text(root));
            await renderer.ClickAsync(root, "Next source page");
            await renderer.ClickAsync(root, "Next source page");
            Assert.True(renderer.HasElement(root, "Select source /src/item2049"));
            await renderer.InputAsync(root, "Find source paths", "ITEM2049");
            Assert.False(renderer.HasElement(root, "Source tree pages"));
            Assert.True(renderer.HasElement(root, "Select source /src"));
            Assert.True(renderer.HasElement(root, "Select source /src/item2049"));
            await renderer.InputAsync(root, "Find target paths", "item2049");
            Assert.True(renderer.HasElement(root, "Select target /tgt"));
            Assert.True(renderer.HasElement(root, "Select target /tgt/item2049"));
            await renderer.ClickButtonAsync(root, "Show all paths");
            Assert.Contains("Source page 1 of 3", renderer.Text(root));
            Assert.Contains("Target page 1 of 3", renderer.Text(root));
            await renderer.ClickAsync(root, "Select connection to /tgt/item2049");
            Assert.Equal(0, selected);
            Assert.Contains("Source page 3 of 3", renderer.Text(root));
            Assert.Contains("Target page 3 of 3", renderer.Text(root));
            Assert.True(renderer.HasElement(root, "Select source /src/item2049"));
            Assert.True(renderer.HasElement(root, "Select target /tgt/item2049"));
            Assert.Contains("other sources may be on different pages", renderer.Text(root));
            await renderer.ClickAsync(root, "Select connection to /tgt/item0000");
            Assert.Equal(1, selected);
            Assert.Contains("Source page 1 of 3", renderer.Text(root));
            Assert.Contains("Target page 1 of 3", renderer.Text(root));
            Assert.True(renderer.HasElement(root, "Select source /src/item0000"));
            Assert.False(renderer.HasElement(root, "Select source /src/item2049"));
            Assert.Equal(original, JsonSerializer.Serialize(connections));
        });
    }

    [Fact]
    public async Task RevealNamedOutput_ExpandsFiltersAndPagesOnlyItsTargetOnce()
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var parameters = new Dictionary<string, object?>
            {
                ["InputPaths"] = new[] { "/src/id" },
                ["OutputPaths"] = Enumerable.Range(0, 2050).Select(index => $"/tgt/item{index:D4}").ToArray(),
                ["InputSelected"] = EventCallback.Factory.Create<string>(new object(), _ => { }),
                ["OutputSelected"] = EventCallback.Factory.Create<string>(new object(), _ => { })
            };
            var root = await renderer.MountSurfaceAsync(parameters);
            await renderer.ClickAsync(root, "Collapse target /tgt");
            await renderer.InputAsync(root, "Find target paths", "missing");
            await renderer.InputAsync(root, "Find source paths", "src");
            await renderer.InputAsync(root, "Find connections", "constant");
            parameters["RevealOutput"] = ("/tgt/item2049", 1);
            await renderer.ReplaceSurfaceAsync(root, parameters);
            Assert.True(renderer.HasElement(root, "Select target /tgt/item2049"));
            Assert.Contains("Target page 3 of 3", renderer.Text(root));
            Assert.Equal("", renderer.Attribute(root, "Find target paths", "value") ?? "");
            Assert.Equal("src", renderer.Attribute(root, "Find source paths", "value"));
            Assert.Equal("constant", renderer.Attribute(root, "Find connections", "value"));
            await renderer.InputAsync(root, "Find target paths", "other");
            await renderer.ReplaceSurfaceAsync(root, parameters);
            Assert.Equal("other", renderer.Attribute(root, "Find target paths", "value"));
            parameters["RevealOutput"] = ("/tgt/not-present", 2);
            await renderer.ReplaceSurfaceAsync(root, parameters);
            Assert.Equal("other", renderer.Attribute(root, "Find target paths", "value"));
            Assert.False(renderer.HasElement(root, "Select target /tgt/not-present"));
        });
    }

    [Fact]
    public async Task LargeMaps_PageSearchAndNavigateEveryEndpointWithoutChangingConnections()
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var inputs = Enumerable.Range(0, 16383).Select(index => $"/src/item{index:D5}").ToArray();
            var connections = Enumerable.Range(0, 512).Select(index => new TreeMappingConnection(
                "Transform", $"/target/item{index:D4}", [inputs[0], inputs[16382]], $"description {index:D4}")).ToArray();
            var original = JsonSerializer.Serialize(connections);
            int? selected = null;
            var root = await renderer.MountSurfaceAsync(new Dictionary<string, object?>
            {
                ["InputPaths"] = inputs, ["Connections"] = connections,
                ["InputSelected"] = EventCallback.Factory.Create<string>(new object(), _ => { }),
                ["ConnectionSelected"] = EventCallback.Factory.Create<int>(new object(), value => selected = value)
            });
            Assert.Equal(128, renderer.CountLabels(root, "Select connection to "));
            Assert.Contains("Connection page 1 of 4", renderer.Text(root));
            Assert.Contains("Source page 1 of 16", renderer.Text(root));
            Assert.False(renderer.HasElement(root, "Select connection to /target/item0511"));
            await renderer.InputAsync(root, "Find connections", "DESCRIPTION 0511");
            Assert.Equal(1, renderer.CountLabels(root, "Select connection to "));
            await renderer.ClickAsync(root, "Select connection to /target/item0511");
            Assert.Equal(511, selected);
            Assert.True(renderer.HasElement(root, "Show source 1 /src/item00000"));
            Assert.True(renderer.HasElement(root, "Show source 2 /src/item16382"));
            await renderer.ClickAsync(root, "Show source 2 /src/item16382");
            Assert.Contains("Source page 16 of 16", renderer.Text(root));
            Assert.True(renderer.HasElement(root, "Select source /src/item16382"));
            await renderer.ClickAsync(root, "Show source 1 /src/item00000");
            Assert.Contains("Source page 1 of 16", renderer.Text(root));
            await renderer.ClickAsync(root, "Show target /target/item0511");
            Assert.True(renderer.HasElement(root, "Select target /target/item0511"));
            await renderer.ClickButtonAsync(root, "Show selected connection");
            Assert.Contains("Connection page 4 of 4", renderer.Text(root));
            Assert.Equal(128, renderer.CountLabels(root, "Select connection to "));
            Assert.True(renderer.HasElement(root, "Select connection to /target/item0511"));
            await renderer.ClickAsync(root, "Previous connection page");
            Assert.False(renderer.HasElement(root, "Select connection to /target/item0511"));
            await renderer.ClickButtonAsync(root, "Show selected connection");
            Assert.True(renderer.HasElement(root, "Select connection to /target/item0511"));
            Assert.Equal(original, JsonSerializer.Serialize(connections));
        });
    }

    [Fact]
    public async Task ConnectionNavigation_PreservesDuplicateTargetIdentitiesAndExternalSelection()
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var connections = Enumerable.Range(0, 300).Select(index => new TreeMappingConnection(
                "Field", "/same", [$"/source{index}"], $"branch {index}", $"Select XSLT connection field-{index}")).ToArray();
            int? selected = null;
            var parameters = new Dictionary<string, object?>
            {
                ["Connections"] = connections,
                ["ConnectionSelected"] = EventCallback.Factory.Create<int>(new object(), value => selected = value)
            };
            var root = await renderer.MountSurfaceAsync(parameters);
            await renderer.InputAsync(root, "Find connections", "field-299");
            Assert.Equal(1, renderer.CountLabels(root, "Select XSLT connection "));
            await renderer.ClickAsync(root, "Select XSLT connection field-299");
            Assert.Equal(299, selected);
            parameters["SelectedConnection"] = 200;
            await renderer.ReplaceSurfaceAsync(root, parameters);
            Assert.True(renderer.HasElement(root, "Show source 1 /source200"));
            await renderer.ClickButtonAsync(root, "Show selected connection");
            Assert.Contains("Connection page 2 of 3", renderer.Text(root));
            Assert.Equal("true", renderer.Attribute(root, "Select XSLT connection field-200", "aria-pressed"));
            Assert.False(renderer.HasElement(root, "Select XSLT connection field-299"));
            parameters["Connections"] = connections.Take(2).ToArray();
            parameters["SelectedConnection"] = null;
            await renderer.ReplaceSurfaceAsync(root, parameters);
            Assert.False(renderer.HasElement(root, "Connection pages"));
            Assert.False(renderer.HasElement(root, "Selected connection endpoints"));
        });
    }

    [Theory]
    [InlineData(MappingCapabilityKind.ParsedData, "JSON Pointer paths", "Error, Omit or Null")]
    [InlineData(MappingCapabilityKind.NativeXml, "namespace prefixes", "Error, Omit or Default")]
    [InlineData(MappingCapabilityKind.Xslt, "original XSLT runtime", "read-only")]
    public async Task MappingCapabilities_DiscloseBackendBoundaries(MappingCapabilityKind kind, string first, string second)
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var rendered = await renderer.RenderComponentAsync<MappingCapabilities>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Kind"] = kind }));
            var html = rendered.ToHtmlString();
            Assert.Contains("How this map works", html);
            Assert.Contains(first, html);
            Assert.Contains(second, html);
            Assert.Contains("do not edit or save the map", html);
        });
    }

    [Fact]
    public async Task LargeTrees_ClampPageWhenPathsChangeWithoutRestoringStalePage()
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var inputs = Enumerable.Range(0, 2050).Select(index => $"/src/item{index:D4}").ToArray();
            var root = await renderer.MountSurfaceAsync(new Dictionary<string, object?> { ["InputPaths"] = inputs });
            await renderer.ClickAsync(root, "Next source page");
            await renderer.ClickAsync(root, "Next source page");
            Assert.Contains("Source page 3 of 3", renderer.Text(root));
            await renderer.ReplaceSurfaceAsync(root, new Dictionary<string, object?> { ["InputPaths"] = new[] { "/small" } });
            Assert.False(renderer.HasElement(root, "Source tree pages"));
            Assert.True(renderer.HasElement(root, "Select source /small"));
            await renderer.ReplaceSurfaceAsync(root, new Dictionary<string, object?> { ["InputPaths"] = inputs });
            Assert.Contains("Source page 1 of 3", renderer.Text(root));
            Assert.True(renderer.HasElement(root, "Select source /src/item0000"));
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
    public async Task Editor_DragConnectsNestedScopeAndRejectsOverlapsAndStaleGestures()
    {
        using var http = new HttpClient { BaseAddress = new Uri("http://localhost/") };
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["mappingJson"] = "{\"inputFields\":[\"/order/id\",\"/order/other\"],\"outputFields\":[\"/result/id\"],\"fields\":[{\"kind\":\"Object\",\"sourcePath\":\"/order\",\"targetPath\":\"/result\",\"outputFields\":[\"/id\"],\"fields\":[]}]}" };
            var original = settings["mappingJson"];
            var root = await renderer.MountEditorAsync(new Dictionary<string, object?> { ["Settings"] = settings });
            await renderer.ClickAsync(root, "Select connection to /result");
            await renderer.ClickButtonAsync(root, "Open selected child scope");
            await renderer.DragStartAsync(root, "Select source /id");
            await renderer.DropAsync(root, "Select target /id");
            var connected = settings["mappingJson"];
            Assert.NotEqual(original, connected);
            Assert.Equal("[{\"result\":{\"id\":\"42\"}}]", ParsedDataMapping.Map(connected, "{\"order\":{\"id\":\"42\",\"other\":\"wrong\"}}", cancellationToken: TestContext.Current.CancellationToken));
            await renderer.DragStartAsync(root, "Select source /other");
            await renderer.DropAsync(root, "Select target /id");
            Assert.Equal(connected, settings["mappingJson"]);
            Assert.Contains("already mapped", renderer.Text(root));
            await renderer.DragStartAsync(root, "Select source /other");
            await renderer.ClickButtonAsync(root, "Back to parent mappings");
            await renderer.DropAsync(root, "Select target /result/id");
            Assert.Equal(connected, settings["mappingJson"]);
            Assert.Contains("changed during the drag", renderer.Text(root));
            await renderer.ClickButtonAsync(root, "Undo map edit");
            Assert.Equal(original, settings["mappingJson"]);
        });
    }

    [Fact]
    public async Task Editor_ChangingConnectionKindRejectsInFlightDrag()
    {
        using var http = new HttpClient { BaseAddress = new Uri("http://localhost/") };
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var original = "{\"inputFields\":[\"/orders\"],\"outputFields\":[\"/lines\"]}";
            var settings = new Dictionary<string, string> { ["mappingJson"] = original };
            var root = await renderer.MountEditorAsync(new Dictionary<string, object?> { ["Settings"] = settings });
            await renderer.DragStartAsync(root, "Select source /orders");
            await renderer.ChangeAsync(root, "Connection to create", "Array");
            await renderer.DropAsync(root, "Select target /lines");
            Assert.Equal(original, settings["mappingJson"]);
            Assert.Contains("changed during the drag", renderer.Text(root));
            await renderer.DragStartAsync(root, "Select source /orders");
            await renderer.DropAsync(root, "Select target /lines");
            Assert.Equal("Array", Assert.Single(ParsedDataMapping.ReadMap(settings["mappingJson"]).Fields).Kind);
        });
    }

    [Fact]
    public async Task Editor_RemovesSelectedNestedTemplateOnlyAfterReviewAndUndoRestoresIt()
    {
        using var http = new HttpClient { BaseAddress = new Uri("http://localhost/") };
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["mappingJson"] = "{\"fields\":[{\"kind\":\"Object\",\"sourcePath\":\"/order\",\"targetPath\":\"/result\",\"fields\":[{\"sourcePath\":\"/id\",\"targetPath\":\"/id\"}]}]}" };
            var original = settings["mappingJson"];
            var root = await renderer.MountEditorAsync(new Dictionary<string, object?> { ["Settings"] = settings });
            await renderer.ClickAsync(root, "Select connection to /result");
            await renderer.ClickButtonAsync(root, "Review removing selected connection");
            Assert.Contains("1 direct child mapping", renderer.Text(root));
            Assert.Equal(original, settings["mappingJson"]);
            await renderer.ClickButtonAsync(root, "Cancel change");
            Assert.Equal(original, settings["mappingJson"]);
            await renderer.ClickButtonAsync(root, "Review removing selected connection");
            await renderer.ClickButtonAsync(root, "Confirm change");
            Assert.Empty(ParsedDataMapping.ReadMap(settings["mappingJson"]).Fields);
            Assert.Contains("at least one field", Assert.Throws<ArgumentException>(() => ParsedDataMapping.Map(settings["mappingJson"], "{\"order\":{\"id\":\"42\"}}", "Json", TestContext.Current.CancellationToken)).Message);
            await renderer.ClickButtonAsync(root, "Undo map edit");
            Assert.Equal(original, settings["mappingJson"]);
            Assert.Equal("[{\"result\":{\"id\":\"42\"}}]", ParsedDataMapping.Map(settings["mappingJson"], "{\"order\":{\"id\":\"42\"}}", "Json", TestContext.Current.CancellationToken));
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
        Assert.Equal(before, settings["mappingJson"]);
        Invoke(editor, "SelectCanvasInput", "/id");
        Invoke(editor, "SelectCanvasOutput", "/number");
        Invoke(editor, "Connect");
        Assert.Equal("/number", Assert.Single(repeat.Fields).TargetPath);
        Invoke(editor, "Undo");
        Assert.Equal(before, settings["mappingJson"]);
        var scopes = (List<ParsedDataFieldViewModel>)Field(editor, "_scopes").GetValue(editor)!;
        Assert.Equal("/items", Assert.Single(scopes).TargetPath);
        Assert.Empty(scopes[0].Fields);
        Invoke(editor, "Redo");
        Assert.Equal("/number", Assert.Single(Assert.Single(scopes).Fields).TargetPath);
        Invoke(editor, "Undo");
        Invoke(editor, "Undo");
        Assert.Empty(scopes);
        Assert.Contains("nearest unambiguous parent", (string)Field(editor, "_notice").GetValue(editor)!);
    }

    [Fact]
    public void CanvasHistory_AmbiguousTemplateScopeReturnsToSafeParent()
    {
        var settings = new Dictionary<string, string> { ["mappingJson"] = "{\"fields\":[{\"kind\":\"Object\",\"sourcePath\":\"/in\",\"targetPath\":\"/out\"},{\"kind\":\"Object\",\"sourcePath\":\"/in\",\"targetPath\":\"/out\"}]}" };
        var editor = new ParsedDataMappingEditor { Settings = settings };
        Invoke(editor, "OnParametersSet");
        var map = (ParsedDataMapViewModel)Field(editor, "_map").GetValue(editor)!;
        Invoke(editor, "OpenChildren", map.Fields[0]);
        Invoke(editor, "SelectCanvasInput", "/id");
        Invoke(editor, "SelectCanvasOutput", "/id");
        Invoke(editor, "Connect");
        Invoke(editor, "Undo");
        Assert.Empty((List<ParsedDataFieldViewModel>)Field(editor, "_scopes").GetValue(editor)!);
        Assert.Contains("ambiguous", (string)Field(editor, "_notice").GetValue(editor)!);
    }

    [Fact]
    public void CanvasHistory_RestoresNestedScopesAndFallsBackToSurvivingParent()
    {
        var settings = new Dictionary<string, string> { ["mappingJson"] = "{\"fields\":[{\"kind\":\"Object\",\"sourcePath\":\"/order\",\"targetPath\":\"/result\"}]}" };
        var editor = new ParsedDataMappingEditor { Settings = settings };
        Invoke(editor, "OnParametersSet");
        var originalMap = (ParsedDataMapViewModel)Field(editor, "_map").GetValue(editor)!;
        Invoke(editor, "OpenChildren", originalMap.Fields[0]);
        Invoke(editor, "SelectCanvasInput", "/lines");
        Invoke(editor, "SelectCanvasOutput", "/items");
        Invoke(editor, "AddCanvasTemplate", "Array");
        Invoke(editor, "OpenCanvasChildren");
        Invoke(editor, "SelectCanvasInput", "/id");
        Invoke(editor, "SelectCanvasOutput", "/number");
        Invoke(editor, "Connect");
        var scopes = (List<ParsedDataFieldViewModel>)Field(editor, "_scopes").GetValue(editor)!;
        var oldChild = scopes[1];
        Invoke(editor, "Undo");
        Assert.Equal(2, scopes.Count);
        Assert.NotSame(oldChild, scopes[1]);
        Assert.Same(((ParsedDataMapViewModel)Field(editor, "_map").GetValue(editor)!).Fields[0].Fields[0], scopes[1]);
        Assert.Empty(scopes[1].Fields);
        Invoke(editor, "Redo");
        Assert.Equal("/number", Assert.Single(scopes[1].Fields).TargetPath);
        Invoke(editor, "Undo");
        Invoke(editor, "Undo");
        Assert.Equal("/result", Assert.Single(scopes).TargetPath);
        Assert.Contains("nearest unambiguous parent", (string)Field(editor, "_notice").GetValue(editor)!);
    }

    [Fact]
    public void CanvasHistory_DoesNotRecoverAnAmbiguousCurrentScopeOrAnotherOwner()
    {
        var unique = "{\"fields\":[{\"kind\":\"Object\",\"sourcePath\":\"/in\",\"targetPath\":\"/out\"}]}";
        var settings = new Dictionary<string, string> { ["mappingJson"] = unique };
        var editor = new ParsedDataMappingEditor { Settings = settings };
        Invoke(editor, "OnParametersSet");
        var snapshot = Field(editor, "_currentSnapshot").GetValue(editor)!;
        settings["mappingJson"] = "{\"fields\":[{\"kind\":\"Object\",\"sourcePath\":\"/in\",\"targetPath\":\"/out\"},{\"kind\":\"Object\",\"sourcePath\":\"/in\",\"targetPath\":\"/out\"}]}";
        Invoke(editor, "OnParametersSet");
        var map = (ParsedDataMapViewModel)Field(editor, "_map").GetValue(editor)!;
        Invoke(editor, "OpenChildren", map.Fields[1]);
        Invoke(editor, "Restore", snapshot);
        Assert.Empty((List<ParsedDataFieldViewModel>)Field(editor, "_scopes").GetValue(editor)!);
        Assert.Contains("ambiguous", (string)Field(editor, "_notice").GetValue(editor)!);

        map = (ParsedDataMapViewModel)Field(editor, "_map").GetValue(editor)!;
        Invoke(editor, "OpenChildren", map.Fields[0]);
        Invoke(editor, "SelectCanvasInput", "/id");
        Invoke(editor, "SelectCanvasOutput", "/id");
        Invoke(editor, "Connect");
        var other = new Dictionary<string, string> { ["mappingJson"] = unique };
        editor.Settings = other;
        Invoke(editor, "OnParametersSet");
        Invoke(editor, "Undo");
        Assert.Equal(unique, other["mappingJson"]);
        Assert.Empty((List<ParsedDataFieldViewModel>)Field(editor, "_scopes").GetValue(editor)!);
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
#pragma warning disable BL0016 // This test double does not invoke JavaScript.
    private sealed class NoJs : Microsoft.JSInterop.IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args)
            => identifier == "Blazor._internal.InputFile.init" ? ValueTask.FromResult(default(T)!) : throw new NotSupportedException(identifier);
        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args) => InvokeAsync<T>(identifier, args);
    }
#pragma warning restore BL0016

#pragma warning disable BL0006
    private sealed class CanvasRenderer(IServiceProvider services) : Renderer(services, services.GetRequiredService<ILoggerFactory>())
    {
        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();
        protected override void HandleException(Exception exception) => throw exception;
        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => Task.CompletedTask;
        public Task<int> MountAsync(Dictionary<string, object?> parameters) => MountAsync(typeof(TreeMappingCanvas), parameters);
        public Task<int> MountSurfaceAsync(Dictionary<string, object?> parameters) => MountAsync(typeof(TreeMappingSurface), parameters);
        public Task<int> MountEditorAsync(Dictionary<string, object?> parameters) => MountAsync(typeof(ParsedDataMappingEditor), parameters);
        public Task ReplaceSurfaceAsync(int root, Dictionary<string, object?> parameters) => RenderRootComponentAsync(root, ParameterView.FromDictionary(parameters));
        private async Task<int> MountAsync(Type component, Dictionary<string, object?> parameters)
        {
            var id = AssignRootComponentId(InstantiateComponent(component));
            await RenderRootComponentAsync(id, ParameterView.FromDictionary(parameters));
            return id;
        }
        public Task ClickAsync(int root, string label) => DispatchAsync(root, label, "onclick", new MouseEventArgs());
        public Task InputAsync(int root, string label, string value) => DispatchAsync(root, label, "oninput", new ChangeEventArgs { Value = value });
        public Task ChangeAsync(int root, string label, string value) => DispatchAsync(root, label, "onchange", new ChangeEventArgs { Value = value });
        public Task DragStartAsync(int root, string label) => DispatchAsync(root, label, "ondragstart", new DragEventArgs());
        public Task DropAsync(int root, string label) => DispatchAsync(root, label, "ondrop", new DragEventArgs());
        private Task DispatchAsync(int root, string label, string eventName, EventArgs args)
        {
            var attributes = Elements(root).Single(element => element.Attributes.Any(frame => frame.AttributeName == "aria-label" && Equals(frame.AttributeValue, label))).Attributes;
            return DispatchEventAsync(attributes.Single(frame => frame.AttributeName == eventName).AttributeEventHandlerId, null, args);
        }
        public Task ClickButtonAsync(int root, string text)
        {
            var element = Elements(root).Single(element => element.Name == "button" && element.Content.Any(frame => frame.FrameType == RenderTreeFrameType.Text && Equals(frame.TextContent, text)));
            return DispatchEventAsync(element.Attributes.Single(frame => frame.AttributeName == "onclick").AttributeEventHandlerId, null, new MouseEventArgs());
        }
        public bool HasElement(int root, string label) => Elements(root).Any(element => element.Attributes.Any(frame => frame.AttributeName == "aria-label" && Equals(frame.AttributeValue, label)));
        public int CountLabels(int root, string prefix) => Elements(root).Count(element => element.Attributes.Any(frame => frame.AttributeName == "aria-label" && frame.AttributeValue is string label && label.StartsWith(prefix, StringComparison.Ordinal)));
        public object? Attribute(int root, string label, string name) => Elements(root).Single(element => element.Attributes.Any(frame => frame.AttributeName == "aria-label" && Equals(frame.AttributeValue, label))).Attributes.FirstOrDefault(frame => frame.AttributeName == name).AttributeValue;
        public int ConnectionLineCount(int root) => Elements(root).Count(element => element.Name == "path");
        public string Text(int root) => string.Concat(ComponentIds(root).SelectMany(id =>
        {
            var frames = GetCurrentRenderTreeFrames(id);
            return frames.Array.Take(frames.Count)
                .Where(frame => frame.FrameType is RenderTreeFrameType.Text or RenderTreeFrameType.Markup)
                .Select(frame => frame.FrameType == RenderTreeFrameType.Text ? frame.TextContent : frame.MarkupContent);
        }));
        private IEnumerable<(string Name, RenderTreeFrame[] Attributes, RenderTreeFrame[] Content)> Elements(int root)
        {
            foreach (var id in ComponentIds(root))
            {
                var frames = GetCurrentRenderTreeFrames(id);
                for (var index = 0; index < frames.Count; index++)
                {
                    var element = frames.Array[index];
                    if (element.FrameType != RenderTreeFrameType.Element) continue;
                    var content = frames.Array.Skip(index + 1).Take(element.ElementSubtreeLength - 1).ToArray();
                    yield return (element.ElementName, content.TakeWhile(frame => frame.FrameType == RenderTreeFrameType.Attribute).ToArray(), content);
                }
            }
        }
        private IEnumerable<int> ComponentIds(int root)
        {
            yield return root;
            var frames = GetCurrentRenderTreeFrames(root);
            for (var index = 0; index < frames.Count; index++)
                if (frames.Array[index].FrameType == RenderTreeFrameType.Component)
                    foreach (var child in ComponentIds(frames.Array[index].ComponentId)) yield return child;
        }
    }
#pragma warning restore BL0006
}
