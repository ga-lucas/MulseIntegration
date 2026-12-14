using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Components.Web;
using Mulse.Ui.Models;

namespace Mulse.Ui.Components.Pages;

public partial class Designer
{
    private const double RouteDecisionGap = 480;
    private const double RouteDecisionRadius = 28;
    private bool _showRouteDecision;
    private string _routingMode = "AllMatches";
    private string _unmatchedPolicy = "Skip";
    private string? _defaultRouteId;
    private DeliveryRoutingViewModel? RoutingPolicy => _routingMode == "AllMatches" && _unmatchedPolicy == "Skip" && _defaultRouteId is null
        ? null : new(_routingMode, _unmatchedPolicy, _defaultRouteId is null ? null : Routes.FindIndex(route => route.RouteId == _defaultRouteId));
    private string RoutingModeLabel => _routingMode == "FirstMatch" ? "First matching route only" : "All matching routes run";
    private string UnmatchedLabel => _unmatchedPolicy switch { "Fail" => "No match: fail before delivery", "Quarantine" => "No match: quarantine batch", _ => "No match: skip delivery" };
    private string RoutingDescription => $"{RoutingModeLabel}. {UnmatchedLabel}. A configured default receives only messages with no other matching route. Selection is per original post-augment message, before rendering. An unconditional normal route is not a fallback. Delivery filters and failures never trigger fallback.";

    private string BranchCaption(FlowNode render, bool compact = true) => render.RouteId == _defaultRouteId
        ? HasConditions(render) ? "Invalid default: clear render conditions" : "Default: no other route matched"
        : RouteConditionSummary(render, compact);

    private void ChangeRouting(string mode, string unmatched, string? defaultRouteId)
    {
        var hadDecision = RouteDecision is not null;
        _routingMode = mode;
        _unmatchedPolicy = unmatched;
        _defaultRouteId = string.IsNullOrEmpty(defaultRouteId) ? null : defaultRouteId;
        UpdateRoutingLayout(hadDecision);
        RecordChange();
    }

    private void ValidateRoutingDraft()
    {
        if (_routingMode is not ("AllMatches" or "FirstMatch") || _unmatchedPolicy is not ("Skip" or "Fail" or "Quarantine"))
            throw new InvalidOperationException("Choose a supported routing mode and unmatched-message policy.");
        if (RoutingPolicy is not null && Routes.Count == 0) throw new InvalidOperationException("A routing policy requires a delivery route.");
        if (_defaultRouteId is null) return;
        var route = Routes.SingleOrDefault(route => route.RouteId == _defaultRouteId);
        if (route?.Render is null) throw new InvalidOperationException("The default route was removed. Select another route or None before saving.");
        if (HasConditions(route.Render)) throw new InvalidOperationException("Clear the default route's render conditions explicitly before saving.");
    }

    private void MoveRoute(RouteView route, int delta)
    {
        var routes = Routes;
        var index = routes.FindIndex(candidate => candidate.RouteId == route.RouteId);
        var target = index + delta;
        if (index < 0 || target < 0 || target >= routes.Count) return;
        (routes[index], routes[target]) = (routes[target], routes[index]);
        for (var order = 0; order < routes.Count; order++)
            foreach (var node in _nodes.Where(node => node.RouteId == routes[order].RouteId && node.Stage is NodeStage.Render or NodeStage.Deliver))
                node.Order = order;
        AutoLayout();
        FitView();
        RecordChange();
    }

    private void UpdateRoutingLayout(bool hadDecision)
    {
        if (hadDecision == (RouteDecision is not null)) return;
        foreach (var routeNode in _nodes.Where(candidate => candidate.Stage is NodeStage.Render or NodeStage.Deliver))
            routeNode.X += hadDecision ? -RouteDecisionGap : RouteDecisionGap;
        FitView();
    }

    private static readonly JsonSerializerOptions ConditionSummaryOptions = new(JsonSerializerDefaults.Web) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    private RouteDecisionView? RouteDecision
    {
        get
        {
            var renders = Routes.Select(route => route.Render).OfType<FlowNode>().ToArray();
            if (renders.Length == 0 || renders.Length == 1 && !HasConditions(renders[0]) && RoutingPolicy is null) return null;
            return new(renders.Min(node => node.X) - RouteDecisionGap + 80,
                (renders.Min(node => node.Y) + renders.Max(node => node.Y) + NodeHeight) / 2,
                renders.Min(node => node.Y) - 82, renders);
        }
    }

    private sealed record RouteDecisionView(double X, double Y, double HeaderY, IReadOnlyList<FlowNode> Renders);

    private void SelectRouteDecision()
    {
        _selectedNodeId = null;
        _showRouteDecision = true;
    }

    private void SelectRouteDecisionByKey(KeyboardEventArgs args)
    {
        if (args.Key is "Enter" or " ") SelectRouteDecision();
    }

    private void ClearCanvasSelection()
    {
        _selectedNodeId = null;
        _showRouteDecision = false;
    }

    private static string RouteCurve(double x1, double y1, double x2, double y2)
    {
        var control = (x1 + x2) / 2;
        return $"M {F(x1)} {F(y1)} C {F(control)} {F(y1)}, {F(control)} {F(y2)}, {F(x2)} {F(y2)}";
    }

    private static string RouteConditionSummary(FlowNode render, bool compact = true)
    {
        var json = render.Settings.GetValueOrDefault("conditionJson", "[]");
        if (string.IsNullOrWhiteSpace(json)) return "Always (not a fallback)";
        try
        {
            if (json.Length > 65536) return "Advanced conditions - open to review";
            var conditions = JsonSerializer.Deserialize<List<FlowConditionViewModel>>(json, ConditionSummaryOptions);
            if (conditions is null || conditions.Any(condition => condition is null || condition.Source is null || condition.Path is null || condition.Operator is null))
                return "Invalid conditions - open to repair";
            if (conditions.Count == 0) return "Always (not a fallback)";
            string Display(string text) => compact ? Truncate(text, 80) : text;
            var descriptions = conditions.Take(compact ? 3 : conditions.Count).Select(condition =>
            {
                var source = condition.Source.ToLowerInvariant() switch
                {
                    "metadata" => $"Metadata[{Display(condition.Path)}]",
                    "payload" => $"JSON[{Display(condition.Path.Length == 0 ? "$" : condition.Path)}]",
                    "payloadname" => "Message name", "contenttype" => "Content type", "literal" => $"Literal[{Display(condition.Path)}]",
                    _ => $"Unknown source [{Display(condition.Source)}]"
                };
                var value = condition.Operator.Equals("Exists", StringComparison.OrdinalIgnoreCase)
                    || condition.Operator.Equals("IsTrue", StringComparison.OrdinalIgnoreCase) || condition.Operator.Equals("IsFalse", StringComparison.OrdinalIgnoreCase)
                    ? "" : $" {Display(condition.Value ?? "(missing value)")}";
                return $"{source} {Display(condition.Operator)}{value}";
            });
            return string.Join(" AND ", descriptions) + (compact && conditions.Count > 3 ? $" AND {conditions.Count - 3} more" : "");
        }
        catch (JsonException) { return "Invalid or unsupported conditions - open to repair"; }
    }

    private static bool HasConditions(FlowNode node)
    {
        if (!node.Settings.TryGetValue("conditionJson", out var json) || string.IsNullOrWhiteSpace(json)) return false;
        if (json.Length > 65536) return true;
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind != JsonValueKind.Array || document.RootElement.GetArrayLength() > 0;
        }
        catch (JsonException) { return true; } // Keep malformed conditions visible for repair.
    }

    private string ConditionGuidance(FlowNode node) => node.Stage switch
    {
        NodeStage.Fetch when node.InputParseIds.Count == 0 => "Before fetching, evaluate execution context only: metadata flowId, executionId, fetchNodeId; message name is the fetch node ID; content type is application/json; JSON content is {}. Incoming documents do not exist yet. No match skips the source call. The module still receives its original empty input.",
        NodeStage.Fetch => "Before fetching, test each upstream parsed message. Only matching messages are passed to this fetch. No matches skips the source call; unmatched inputs remain available on their original parse branch.",
        NodeStage.Parse => "Before parsing, test each raw input message. Nonmatching messages pass through unchanged, so later modules must accept their original format.",
        NodeStage.Augment => "Before this augment, test each current message. Nonmatching messages pass through unchanged.",
        NodeStage.Render => node.RouteId == _defaultRouteId ? "Default route: keep render conditions empty. Receives a message only when no other route matches, regardless of its position. Delivery filters or failures do not cause fallback." : RoutingDescription,
        NodeStage.Deliver => "Test rendered output before this delivery. Nonmatches are excluded from this delivery only. The renderer may have replaced metadata; put transport routing conditions on the render node to inspect original metadata.",
        _ => "Test each message before this step."
    };

    private void SetNodeConditions(FlowNode node, string value)
    {
        var hadDecision = RouteDecision is not null;
        if (value.Trim() == "[]") node.Settings.Remove("conditionJson");
        else node.Settings["conditionJson"] = value;
        UpdateRoutingLayout(hadDecision);
        RecordChange();
    }

    private IReadOnlyList<ConditionGroupViewModel> RouteConditionGroups()
        => Routes.Select((route, index) => route.Render is { } render
            ? new ConditionGroupViewModel($"Route {index + 1}: {NodeHeading(render)}", render.Settings.GetValueOrDefault("conditionJson", "[]"))
            : new ConditionGroupViewModel($"Route {index + 1}: missing render - repair the route", "null")).ToArray();

    private void CopyConditionalRoute(RouteView route)
    {
        if (route.Render is not { } original) return;
        var routeId = Guid.NewGuid().ToString("n");
        var order = Routes.Select(candidate => candidate.Order).DefaultIfEmpty(-1).Max() + 1;
        var render = CreateNode(NodeStage.Render, original.ModuleId, original.Settings, order, routeId, name: $"{NodeHeading(original)} copy");
        render.Retry = original.Retry;
        // A new route must not start sending copies of existing traffic before its condition is configured.
        render.Settings["conditionJson"] = JsonSerializer.Serialize(new FlowConditionViewModel[]
        {
            new() { Source = "Literal", Path = "Not configured", Operator = "Equals", Value = "Configure this route" }
        }, JsonSerializerOptions.Web);
        foreach (var source in route.Delivers)
        {
            var deliver = CreateNode(NodeStage.Deliver, source.ModuleId, source.Settings, order, routeId, name: source.Name);
            deliver.Retry = source.Retry;
            deliver.RequireConfirmation = source.RequireConfirmation;
            deliver.Compensation = source.Compensation is { } compensation
                ? compensation with { Settings = new(compensation.Settings, StringComparer.OrdinalIgnoreCase) } : null;
        }
        AutoLayout();
        SelectNode(render);
        _statusMessage = "Copied route with a nonmatching placeholder condition. Configure its conditions and review every destination, credential, host verification and compensation. Atomic scope was not copied; explicitly configure one if required.";
        RecordChange();
    }
}
