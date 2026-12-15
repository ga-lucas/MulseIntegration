using System.Collections;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Mulse.Ui.Components.Pages;
using Mulse.Ui.Components.Shared;
using Mulse.Ui.Models;
using Mulse.Ui.Services;
using ConditionPreview = Mulse.Ui.Components.Shared.ConditionPreview;

namespace Service.Tests;

public sealed class ConditionEditorUiTests
{
    private const string FileCondition = "[{\"source\":\"Metadata\",\"path\":\"TransportType\",\"operator\":\"Equals\",\"value\":\"FILE\"}]";

    [Fact]
    public async Task SharedEditor_RoundTripsExistingConditions_AndDoesNotMutateUntilEdited()
    {
        var activator = new TrackingActivator();
        await using var services = Services(activator);
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            string? saved = null;
            var rendered = await renderer.RenderComponentAsync<ConditionEditor>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Value"] = FileCondition,
                ["ValueChanged"] = EventCallback.Factory.Create<string>(new object(), value => saved = value)
            }));
            var editor = Assert.Single(activator.Created.OfType<ConditionEditor>());
            Assert.Null(saved);
            Assert.Contains("Metadata key", rendered.ToHtmlString());
            Assert.Contains("All conditions must match", rendered.ToHtmlString());
            var conditions = (IList)Field(editor, "_conditions")!;
            Set(conditions[0]!, "Value", "SFTP");
            await Call(editor, "Persist");
            var parsed = Assert.Single(DecisionRuntime.ParseConditions(saved!, "test"));
            Assert.Equal("SFTP", parsed.Value);
            Assert.Equal("TransportType", parsed.Path);
            Assert.Equal("Metadata", parsed.Source.ToString());
            await Call(editor, "Clear");
            await editor.SetParametersAsync(ParameterView.Empty);
            Assert.Equal("[]", saved);
            Assert.Contains("Always run (no conditions)", rendered.ToHtmlString());
        });
    }

    [Theory]
    [InlineData("If", true)]
    [InlineData("While", true)]
    [InlineData("Receive", false)]
    public async Task NativePredicateRequirements_AreVisibleInSharedEditor(string kind, bool required)
    {
        var activator = new TrackingActivator();
        await using var services = Services(activator);
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var rendered = await renderer.RenderComponentAsync<NativeFlowNodesEditor>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Nodes"] = new List<NativeFlowNodeViewModel> { new() { Id = "predicate", Kind = kind } }
            }));
            var editor = Assert.Single(activator.Created.OfType<ConditionEditor>());
            Assert.Equal(required, editor.RequireCondition);
            Assert.Equal(required, rendered.ToHtmlString().Contains("Add at least one condition", StringComparison.Ordinal));
            Assert.Equal(!required, rendered.ToHtmlString().Contains("Always run (no conditions)", StringComparison.Ordinal));
        });
    }

    [Theory]
    [InlineData("[null]")]
    [InlineData("[{\"path\":\"x\",\"futureProperty\":true}]")]
    [InlineData("{not json")]
    public async Task UnsupportedOrMalformedJson_IsPreserved_NotSilentlyReplaced(string original)
    {
        var activator = new TrackingActivator();
        await using var services = Services(activator);
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            string? saved = null;
            var rendered = await renderer.RenderComponentAsync<ConditionEditor>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Value"] = original,
                ["ValueChanged"] = EventCallback.Factory.Create<string>(new object(), value => saved = value)
            }));
            var editor = Assert.Single(activator.Created.OfType<ConditionEditor>());
            Assert.Equal(original, editor.Value);
            Assert.Null(saved);
            Assert.Contains("it has not been replaced", rendered.ToHtmlString());
            Assert.DoesNotContain(">Add condition</button>", rendered.ToHtmlString());
            await Call(editor, "Clear");
            Assert.Equal("[]", saved);
        });
    }

    [Fact]
    public async Task NativeBranches_UseSharedEditor_AndUpdateNativeConditionList()
    {
        var activator = new TrackingActivator();
        await using var services = Services(activator);
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var node = new NativeFlowNodeViewModel { Id = "if", Kind = "If", Conditions = [new() { Path = "TransportType", Value = "FILE" }] };
            var changed = 0;
            await renderer.RenderComponentAsync<NativeFlowNodesEditor>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Nodes"] = new List<NativeFlowNodeViewModel> { node },
                ["Changed"] = EventCallback.Factory.Create(new object(), () => changed++)
            }));
            var editor = Assert.Single(activator.Created.OfType<ConditionEditor>());
            Assert.False(editor.AllowRegex);
            await editor.ValueChanged.InvokeAsync(FileCondition.Replace("FILE", "SFTP", StringComparison.Ordinal));
            Assert.Equal("SFTP", Assert.Single(node.Conditions).Value);
            Assert.Equal(1, changed);
        });
    }

    [Fact]
    public async Task Preview_SendsUnsavedConditionsAndSyntheticSamples_ReportsOverlapsAndNoMatch()
    {
        using var handler = new DesignerHandler();
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var activator = new TrackingActivator();
        await using var services = Services(activator, new MulseApiClient(client));
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var groups = new ConditionGroupViewModel[] { new("File", FileCondition), new("Copy", FileCondition) };
            var rendered = await renderer.RenderComponentAsync<ConditionPreview>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Groups"] = groups }));
            var preview = Assert.Single(activator.Created.OfType<ConditionPreview>());
            await Call(preview, "PreviewAsync");
            await preview.SetParametersAsync(ParameterView.Empty);
            Assert.NotNull(handler.Preview);
            Assert.Equal(groups, handler.Preview.Groups);
            Assert.Contains("Multiple matches", rendered.ToHtmlString());
            Assert.Single(handler.Paths);
            Assert.Equal("/api/flow-designer/conditions/preview", handler.Paths[0]);
            await preview.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Groups"] = new ConditionGroupViewModel[] { new("No match", FileCondition.Replace("FILE", "OTHER", StringComparison.Ordinal)) } }));
            Assert.DoesNotContain("Multiple matches", rendered.ToHtmlString());
            await Call(preview, "PreviewAsync");
            await preview.SetParametersAsync(ParameterView.Empty);
            Assert.Contains("No match", rendered.ToHtmlString());
        });
    }

    [Fact]
    public async Task Designer_ShowsConditionsAcrossStages_CopiesRouteSafely_AndSavesEveryCondition()
    {
        using var handler = new DesignerHandler();
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var activator = new TrackingActivator();
        await using var services = Services(activator, new MulseApiClient(client));
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var rendered = await renderer.RenderComponentAsync<Designer>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["FlowId"] = "conditions" }));
            var designer = Assert.Single(activator.Created.OfType<Designer>());
            var nodes = ((IEnumerable)Field(designer, "_nodes")!).Cast<object>().ToArray();
            Assert.Equal(5, nodes.Length);
            Assert.Contains("CONDITIONAL", rendered.ToHtmlString());
            foreach (var node in nodes)
            {
                Invoke(designer, "SelectNode", node);
                await designer.SetParametersAsync(ParameterView.Empty);
                Assert.Contains("Advanced conditions JSON", rendered.ToHtmlString());
                Assert.Contains("TransportType", rendered.ToHtmlString());
            }
            var originalRender = nodes.Single(node => Property(node, "Stage")!.ToString() == "Render");
            var originalDeliver = nodes.Single(node => Property(node, "Stage")!.ToString() == "Deliver");
            var route = ((IEnumerable)Property(designer, "Routes")!).Cast<object>().Single();
            Invoke(designer, "CopyConditionalRoute", route);
            await designer.SetParametersAsync(ParameterView.Empty);
            Assert.Contains("nonmatching placeholder", rendered.ToHtmlString());
            var afterCopy = ((IEnumerable)Field(designer, "_nodes")!).Cast<object>().ToArray();
            var renderCopy = afterCopy.Last(node => Property(node, "Stage")!.ToString() == "Render");
            var deliverCopy = afterCopy.Last(node => Property(node, "Stage")!.ToString() == "Deliver");
            Assert.NotEqual(Property(originalRender, "RouteId"), Property(renderCopy, "RouteId"));
            var copyCondition = DecisionRuntime.ParseConditions(Settings(renderCopy)["conditionJson"], "copy");
            Assert.False(DecisionRuntime.MatchesAll(new IntegrationPayload("sample", BinaryData.FromString("{}"), "application/json", new Dictionary<string, string>()), copyCondition, "copy"));
            Assert.Null(Property(renderCopy, "AtomicScope"));
            Assert.NotSame(Settings(originalDeliver), Settings(deliverCopy));
            Assert.Equal("{{secret:delivery-token}}", Settings(deliverCopy)["token"]);
            Settings(deliverCopy)["endpoint"] = "copied-destination";
            Assert.Equal("original-destination", Settings(originalDeliver)["endpoint"]);
            Invoke(designer, "HandleNodeModuleChanged", renderCopy, new ChangeEventArgs { Value = "renderer" });
            Assert.True(Settings(renderCopy).ContainsKey("conditionJson"));
            await Call(designer, "SaveAsync");
            Assert.Null(Field(designer, "_errorMessage"));
            Assert.NotNull(handler.Saved);
            Assert.Equal(FileCondition, handler.Saved.Fetches[0].Fetch.Settings["conditionJson"]);
            Assert.Equal(FileCondition, handler.Saved.Parses[0].Parse.Settings["conditionJson"]);
            Assert.Equal(FileCondition, handler.Saved.Augments[0].Settings["conditionJson"]);
            Assert.Equal(FileCondition, handler.Saved.Deliveries[0].Render.Settings["conditionJson"]);
            Assert.Equal(FileCondition, handler.Saved.Deliveries[0].Delivers[0].Deliver.Settings["conditionJson"]);
            Assert.Equal("copied-destination", handler.Saved.Deliveries[1].Delivers[0].Deliver.Settings["endpoint"]);
        });
    }

    [Fact]
    public async Task RoutingDecision_LabelsBranches_OpensSharedEditor_AndDoesNotPersistAnExtraStep()
    {
        using var handler = new DesignerHandler();
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var activator = new TrackingActivator();
        await using var services = Services(activator, new MulseApiClient(client));
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var rendered = await renderer.RenderComponentAsync<Designer>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["FlowId"] = "conditions" }));
            var designer = Assert.Single(activator.Created.OfType<Designer>());
            var nodes = ((IEnumerable)Field(designer, "_nodes")!).Cast<object>().ToArray();
            var render = nodes.Single(node => Property(node, "Stage")!.ToString() == "Render");
            var augment = nodes.Single(node => Property(node, "Stage")!.ToString() == "Augment");
            var html = rendered.ToHtmlString();
            Assert.Contains("class=\"route-decision-graph\"", html);
            Assert.Contains("Metadata[TransportType] Equals FILE", html);
            Assert.Contains("All matching routes run", html);
            Assert.Contains("No match: skip delivery", html);
            Assert.Contains("data-route-input=\"" + Property(augment, "Id") + "\"", html);
            Assert.DoesNotContain("data-edge-to=\"" + Property(render, "Id") + "\"", html);
            Assert.True((double)Property(render, "X")! - (double)Property(augment, "X")! >= 700);
            Invoke(designer, "SelectRouteDecisionByKey", new KeyboardEventArgs { Key = "Enter" });
            await designer.SetParametersAsync(ParameterView.Empty);
            Assert.Null(Field(designer, "_selectedNodeId"));
            Assert.Contains("This diamond represents the existing render conditions", rendered.ToHtmlString());
            var preview = activator.Created.OfType<ConditionPreview>().Last();
            Assert.Equal(FileCondition, Assert.Single(preview.Groups).ConditionJson);
            Invoke(designer, "SelectNode", render);
            await designer.SetParametersAsync(ParameterView.Empty);
            Assert.False((bool)Field(designer, "_showRouteDecision")!);
            Assert.Equal(FileCondition, activator.Created.OfType<ConditionEditor>().Last().Value);
            Assert.Contains("When this step runs (conditions)", rendered.ToHtmlString());
            Assert.Contains("Add C# code to this step / phase", rendered.ToHtmlString());
            Assert.Contains("IRenderModule", rendered.ToHtmlString());
            Assert.Contains("Advanced conditions JSON", rendered.ToHtmlString());
            await Call(designer, "SaveAsync");
            Assert.Equal(5, ((IEnumerable)Field(designer, "_nodes")!).Cast<object>().Count());
            Assert.NotNull(handler.Saved);
            Assert.Single(handler.Saved.Augments);
            Assert.Single(handler.Saved.Deliveries);
            Assert.Equal(FileCondition, handler.Saved.Deliveries[0].Render.Settings["conditionJson"]);
            Assert.DoesNotContain("route-decision", JsonSerializer.Serialize(handler.Saved));
        });
    }

    [Fact]
    public async Task RoutingDecision_UnconditionalAndMalformedBranchesAreExplicit_AndGeometryTracksEdits()
    {
        using var handler = new DesignerHandler();
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var activator = new TrackingActivator();
        await using var services = Services(activator, new MulseApiClient(client));
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var rendered = await renderer.RenderComponentAsync<Designer>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["FlowId"] = "conditions" }));
            var designer = Assert.Single(activator.Created.OfType<Designer>());
            var route = ((IEnumerable)Property(designer, "Routes")!).Cast<object>().Single();
            var original = Property(route, "Render")!;
            var originalX = (double)Property(original, "X")!;
            Invoke(designer, "SetNodeConditions", original, "[ \n ]");
            await designer.SetParametersAsync(ParameterView.Empty);
            Assert.DoesNotContain("class=\"route-decision-graph\"", rendered.ToHtmlString());
            Assert.Equal(originalX - 480, Property(original, "X"));
            Invoke(designer, "SetNodeConditions", original, FileCondition);
            Assert.Equal(originalX, Property(original, "X"));
            Invoke(designer, "CopyConditionalRoute", route);
            var copy = ((IEnumerable)Field(designer, "_nodes")!).Cast<object>().Last(node => Property(node, "Stage")!.ToString() == "Render");
            Invoke(designer, "SetNodeConditions", copy, "[]");
            await designer.SetParametersAsync(ParameterView.Empty);
            Assert.Contains("Always (not a fallback)", rendered.ToHtmlString());
            Assert.Equal(2, rendered.ToHtmlString().Split("class=\"route-branch\"").Length - 1);
            Assert.Single(rendered.ToHtmlString().Split("data-route-input=\"").Skip(1));
            Assert.Equal(4, rendered.ToHtmlString().Split("data-edge-kind=\"flow\"").Length - 1);
            Invoke(designer, "SetNodeConditions", original, "[null]");
            await designer.SetParametersAsync(ParameterView.Empty);
            Assert.Contains("Invalid conditions - open to repair", rendered.ToHtmlString());
            Assert.Equal("[null]", Settings(original)["conditionJson"]);
            Set(copy, "X", -300d);
            Set(copy, "Y", -200d);
            Invoke(designer, "FitView");
            var decision = Property(designer, "RouteDecision")!;
            Assert.Equal(-700d, Property(decision, "X"));
            Assert.True((double)Field(designer, "_viewX")! < -830);
            Assert.True((double)Field(designer, "_viewY")! < -282);
            Invoke(designer, "SelectRouteDecisionByKey", new KeyboardEventArgs { Key = " " });
            Assert.True((bool)Field(designer, "_showRouteDecision")!);
            Invoke(designer, "ClearCanvasSelection");
            Assert.False((bool)Field(designer, "_showRouteDecision")!);
            Invoke(designer, "SelectRouteDecisionByKey", new KeyboardEventArgs { Key = "Escape" });
            Assert.False((bool)Field(designer, "_showRouteDecision")!);
        });
    }

    [Theory]
    [InlineData("[]", "Always (not a fallback)")]
    [InlineData("[ ]", "Always (not a fallback)")]
    [InlineData("null", "Invalid conditions")]
    [InlineData("{bad json", "Invalid or unsupported conditions")]
    [InlineData("[{\"source\":\"metadata\",\"path\":\"TransportType\",\"operator\":\"equals\",\"value\":\"SFTP\"}]", "Metadata[TransportType] equals SFTP")]
    [InlineData("[{\"source\":\"Metadata\",\"path\":\"valid\",\"operator\":\"IsTrue\"}]", "Metadata[valid] IsTrue")]
    public void BranchSummaries_DescribeExistingJson_WithoutChangingIt(string json, string expected)
    {
        var designer = new Designer();
        Invoke(designer, "AddRenderNodeAt", 100d, 100d);
        var render = Assert.Single(((IEnumerable)Field(designer, "_nodes")!).Cast<object>());
        Settings(render)["conditionJson"] = json;
        var method = typeof(Designer).GetMethod("RouteConditionSummary", BindingFlags.Static | BindingFlags.NonPublic)!;
        Assert.Contains(expected, (string)method.Invoke(null, [render, true])!);
        Assert.Equal(json, Settings(render)["conditionJson"]);
    }

    [Fact]
    public void BranchSummaries_KeepFullPredicatesAccessible_WhenCaptionsAreCompacted()
    {
        var designer = new Designer();
        Invoke(designer, "AddRenderNodeAt", 100d, 100d);
        var render = Assert.Single(((IEnumerable)Field(designer, "_nodes")!).Cast<object>());
        var conditions = Enumerable.Range(1, 4).Select(index => new FlowConditionViewModel
        {
            Source = "Metadata", Path = "key" + index, Operator = "Equals", Value = new string('x', 100) + index
        }).ToArray();
        var json = JsonSerializer.Serialize(conditions, JsonSerializerOptions.Web);
        Settings(render)["conditionJson"] = json;
        var method = typeof(Designer).GetMethod("RouteConditionSummary", BindingFlags.Static | BindingFlags.NonPublic)!;
        Assert.Contains("AND 1 more", (string)method.Invoke(null, [render, true])!);
        var full = (string)method.Invoke(null, [render, false])!;
        Assert.Contains("Metadata[key4] Equals " + conditions[3].Value, full);
        Assert.Equal(3, full.Split(" AND ").Length - 1);
        Assert.Equal(json, Settings(render)["conditionJson"]);
        Settings(render)["conditionJson"] = new string('x', 65537);
        Assert.Equal("Advanced conditions - open to review", method.Invoke(null, [render, true]));
    }

    [Fact]
    public async Task RoutingPolicy_TracksDefaultIdentityThroughPriorityUndoSaveAndReload()
    {
        using var handler = new DesignerHandler();
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var api = new MulseApiClient(client);
        var baseline = await api.GetFlowAsync("conditions", TestContext.Current.CancellationToken);
        var activator = new TrackingActivator();
        await using var services = Services(activator, api);
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var rendered = await renderer.RenderComponentAsync<Designer>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["FlowId"] = "conditions" }));
            var designer = Assert.Single(activator.Created.OfType<Designer>());
            var route = ((IEnumerable)Property(designer, "Routes")!).Cast<object>().Single();
            Invoke(designer, "CopyConditionalRoute", route);
            var routes = ((IEnumerable)Property(designer, "Routes")!).Cast<object>().ToArray();
            var defaultRoute = routes[1];
            Invoke(designer, "SetNodeConditions", Property(defaultRoute, "Render"), "[]");
            Invoke(designer, "ResetHistory");
            Invoke(designer, "ChangeRouting", "FirstMatch", "Fail", Property(defaultRoute, "RouteId"));
            Assert.Equal(new DeliveryRoutingViewModel("FirstMatch", "Fail", 1), Property(designer, "RoutingPolicy"));
            Invoke(designer, "SelectRouteDecision");
            await designer.SetParametersAsync(ParameterView.Empty);
            Assert.Contains("First matching route only", rendered.ToHtmlString());
            Assert.Contains("Default: no other route matched", rendered.ToHtmlString());
            Assert.Contains("Unmatched message policy", rendered.ToHtmlString());
            var preview = activator.Created.OfType<ConditionPreview>().Last();
            Assert.Equal(new DeliveryRoutingViewModel("FirstMatch", "Fail", 1), preview.Routing);
            await Call(preview, "PreviewAsync");
            Assert.Equal([0], Assert.Single(((ConditionPreviewResponseViewModel)Field(preview, "_result")!).Results).MatchingGroups);
            Assert.Equal(preview.Routing, handler.Preview?.Routing);
            Invoke(designer, "MoveRoute", defaultRoute, -1);
            Assert.Equal(new DeliveryRoutingViewModel("FirstMatch", "Fail", 0), Property(designer, "RoutingPolicy"));
            Invoke(designer, "UndoEdit");
            Assert.Equal(new DeliveryRoutingViewModel("FirstMatch", "Fail", 1), Property(designer, "RoutingPolicy"));
            Invoke(designer, "UndoEdit");
            Assert.Null(Property(designer, "RoutingPolicy"));
            Invoke(designer, "RedoEdit");
            Invoke(designer, "RedoEdit");
            Assert.Equal(new DeliveryRoutingViewModel("FirstMatch", "Fail", 0), Property(designer, "RoutingPolicy"));
            await Call(designer, "SaveAsync");
            Assert.Null(Field(designer, "_errorMessage"));
            var saved = Assert.IsType<UpdateFlowRequestViewModel>(handler.Saved);
            Assert.Equal(new DeliveryRoutingViewModel("FirstMatch", "Fail", 0), saved.Routing);
            var deliveries = JsonSerializer.Deserialize<DeliveryRouteViewModel[]>(JsonSerializer.Serialize(saved.Deliveries))!;
            Invoke(designer, "BuildFromFlow", baseline with { Routing = saved.Routing, Deliveries = deliveries });
            Assert.Equal(saved.Routing, Property(designer, "RoutingPolicy"));
            var authoringDraft = JsonSerializer.Deserialize<FlowViewModel>((string)Invoke(designer, "CaptureAuthoringDraft")!, JsonSerializerOptions.Web)!;
            Assert.Equal(saved.Routing, authoringDraft.Routing);
            Assert.Equal(0, authoringDraft.Routing!.DefaultRouteIndex);
            var first = ((IEnumerable)Property(designer, "Routes")!).Cast<object>().First();
            Invoke(designer, "SetNodeConditions", Property(first, "Render"), FileCondition);
            await Call(designer, "SaveAsync");
            Assert.Contains("Clear the default route", (string)Field(designer, "_errorMessage")!);
        });
    }

    [Fact]
    public async Task AuthoringProposal_ReordersFirstMatchPriorityAndKeepsDefaultRouteIdentity()
    {
        using var handler = new DesignerHandler();
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var api = new MulseApiClient(client);
        var baseline = await api.GetFlowAsync("conditions", TestContext.Current.CancellationToken);
        var activator = new TrackingActivator();
        await using var services = Services(activator, api);
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            await renderer.RenderComponentAsync<Designer>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["FlowId"] = "conditions" }));
            var designer = Assert.Single(activator.Created.OfType<Designer>());
            FlowStepViewModel Render(string name, string? condition) => new("renderer",
                condition is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["conditionJson"] = condition }, Name: name);
            DeliveryRouteViewModel Route(string name, string? condition) => new(Render(name, condition),
                [new DeliveryActionViewModel(new("delivery", new Dictionary<string, string> { ["endpoint"] = name }))]);

            var firstMatch = "[{\"source\":\"Metadata\",\"path\":\"TransportType\",\"operator\":\"Equals\",\"value\":\"FILE\"}]";
            var secondMatch = firstMatch.Replace("FILE", "SFTP", StringComparison.Ordinal);
            var start = baseline with
            {
                Routing = new DeliveryRoutingViewModel("FirstMatch", "Quarantine", 2),
                Deliveries = [Route("priority-one", firstMatch), Route("priority-two", secondMatch), Route("default", null)]
            };
            Invoke(designer, "BuildFromFlow", start);
            var baseDraft = (string)Invoke(designer, "CaptureAuthoringDraft")!;
            var proposal = JsonSerializer.Deserialize<FlowViewModel>(baseDraft, JsonSerializerOptions.Web)! with
            {
                Deliveries = [start.Deliveries[1], start.Deliveries[0], start.Deliveries[2]],
                Routing = new DeliveryRoutingViewModel("FirstMatch", "Quarantine", 2),
                Enabled = false,
                RunOnStartup = false
            };

            Invoke(designer, "ApplyAuthoringProposal", new FlowAuthoringProposal(baseDraft, JsonSerializer.Serialize(proposal, JsonSerializerOptions.Web)));
            var applied = JsonSerializer.Deserialize<FlowViewModel>((string)Invoke(designer, "CaptureAuthoringDraft")!, JsonSerializerOptions.Web)!;
            Assert.Equal(new[] { "priority-two", "priority-one", "default" }, applied.Deliveries.Select(route => route.Render.Name));
            Assert.Equal(secondMatch, applied.Deliveries[0].Render.Settings["conditionJson"]);
            Assert.Equal(firstMatch, applied.Deliveries[1].Render.Settings["conditionJson"]);
            Assert.False(applied.Deliveries[2].Render.Settings.ContainsKey("conditionJson"));
            Assert.Equal(new DeliveryRoutingViewModel("FirstMatch", "Quarantine", 2), applied.Routing);
            Assert.Contains("AI proposal applied to the unsaved canvas", (string)Field(designer, "_statusMessage")!);
        });
    }

    [Fact]
    public async Task PolicyPreview_ReportsWholeBatchFailure_AndInvalidatesWhenPolicyChanges()
    {
        using var handler = new DesignerHandler();
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var activator = new TrackingActivator();
        await using var services = Services(activator, new MulseApiClient(client));
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var rendered = await renderer.RenderComponentAsync<ConditionPreview>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Groups"] = new ConditionGroupViewModel[] { new("Sftp", FileCondition.Replace("FILE", "SFTP")) },
                ["Routing"] = new DeliveryRoutingViewModel("FirstMatch", "Fail")
            }));
            var preview = Assert.Single(activator.Created.OfType<ConditionPreview>());
            await Call(preview, "PreviewAsync");
            await preview.SetParametersAsync(ParameterView.Empty);
            Assert.Contains("This batch would fail before any render or delivery", rendered.ToHtmlString());
            await preview.SetParametersAsync(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Routing"] = new DeliveryRoutingViewModel("FirstMatch", "Skip") }));
            Assert.Null(Field(preview, "_result"));
        });
    }

    [Fact]
    public void RemovedDefaultRoute_BlocksSaveRatherThanBecomingANormalOrDifferentRoute()
    {
        var designer = new Designer();
        Invoke(designer, "AddRenderNodeAt", 100d, 100d);
        var route = ((IEnumerable)Property(designer, "Routes")!).Cast<object>().Single();
        Invoke(designer, "ChangeRouting", "FirstMatch", "Fail", Property(route, "RouteId"));
        ((IList)Field(designer, "_nodes")!).Clear();
        Invoke(designer, "AddRenderNodeAt", 100d, 100d);
        Assert.Equal(-1, ((DeliveryRoutingViewModel)Property(designer, "RoutingPolicy")!).DefaultRouteIndex);
        var error = Assert.Throws<TargetInvocationException>(() => Invoke(designer, "ValidateRoutingDraft"));
        Assert.Contains("default route was removed", error.InnerException!.Message);
    }

    private static Dictionary<string, string> Settings(object node) => (Dictionary<string, string>)Property(node, "Settings")!;
    private static object? Invoke(object target, string name, params object?[] args) => target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);
    private static Task Call(object target, string name) => (Task)Invoke(target, name)!;
    private static object? Field(object target, string name) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target);
    private static object? Property(object target, string name) => target.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(target);
    private static void Set(object target, string name, object value) => target.GetType().GetProperty(name)!.SetValue(target, value);
    private static ServiceProvider Services(TrackingActivator activator, IMulseApiClient? api = null)
    {
        var services = new ServiceCollection().AddLogging().AddSingleton<IComponentActivator>(activator)
            .AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).AddSingleton<NavigationManager>(new TestNavigation());
        if (api is not null) services.AddSingleton(api);
        return services.BuildServiceProvider();
    }
    private sealed class TrackingActivator : IComponentActivator
    {
        public List<IComponent> Created { get; } = [];
        public IComponent CreateInstance(Type type)
        {
            var component = (IComponent)Activator.CreateInstance(type)!;
            Created.Add(component);
            return component;
        }
    }
    private sealed class NoJs : Microsoft.JSInterop.IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => throw new NotSupportedException();
        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken token, object?[]? args) => throw new NotSupportedException();
    }
    private sealed class TestNavigation : NavigationManager
    {
        public TestNavigation() => Initialize("http://localhost/", "http://localhost/designer/conditions");
        protected override void NavigateToCore(string uri, bool forceLoad) => Uri = ToAbsoluteUri(uri).ToString();
    }
    private sealed class DesignerHandler : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];
        public ConditionPreviewRequestViewModel? Preview { get; private set; }
        public UpdateFlowRequestViewModel? Saved { get; private set; }
        private static Dictionary<string, string> ConditionSettings() => new() { ["conditionJson"] = FileCondition };
        private static readonly ModuleViewModel[] Modules =
        [
            new("fetcher", "Fetch", "Fetch", "", [], [], [], []),
            new("parser", "Parse", "Parse", "", [], [], [], []),
            new("augmenter", "Augment", "OrchestrationAugment", "", [], [], [], []),
            new("renderer", "Render", "Render", "", [], [], [], []),
            new("delivery", "Delivery", "Deliver", "", [], [], [], [])
        ];
        private static FlowViewModel Original => new("conditions", false, "OnDemand", null, false, ["fetch"], ["parse"], ["fetcher"], ["parser"], ["augmenter"], ["renderer"], ["delivery"],
            [new("fetch", new("fetcher", ConditionSettings()), [])], [new("parse", new("parser", ConditionSettings()), ["fetch"])],
            [new("augmenter", ConditionSettings())],
            [new(new("renderer", ConditionSettings()), [new(new("delivery", new Dictionary<string, string> { ["conditionJson"] = FileCondition, ["endpoint"] = "original-destination", ["token"] = "{{secret:delivery-token}}" }))], "original-scope")]);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            Paths.Add(path);
            object result;
            if (path == "/api/flow-designer/conditions/preview")
            {
                Preview = await request.Content!.ReadFromJsonAsync<ConditionPreviewRequestViewModel>(token);
                var evaluated = Service.Flows.ConditionPreview.Evaluate(new(
                    Preview!.Groups.Select(group => new Service.Models.ConditionGroup(group.Name, group.ConditionJson)).ToArray(),
                    Preview.Samples.Select(sample => new Service.Models.ConditionSample(sample.Name, sample.Content, sample.ContentType, sample.Metadata)).ToArray(),
                    Preview.Routing is { } policy ? new Mulse.Modules.Pipeline.DeliveryRoutingDefinition(policy.Mode, policy.Unmatched, policy.DefaultRouteIndex) : null), token);
                result = evaluated;
            }
            else if (path == "/api/modules") result = Modules;
            else if (path == "/api/config-values/references") result = Array.Empty<string>();
            else if (path == "/api/config-values/usages") result = Array.Empty<ConfigReferenceUsageViewModel>();
            else if (path.EndsWith("/checkpoints", StringComparison.Ordinal)) result = Array.Empty<FlowCheckpointViewModel>();
            else if (path == "/api/flows/conditions")
            {
                if (request.Method == HttpMethod.Put) Saved = await request.Content!.ReadFromJsonAsync<UpdateFlowRequestViewModel>(token);
                result = Original;
            }
            else throw new InvalidOperationException("Unexpected API request: " + path);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(result, result.GetType()) };
        }
    }
}
