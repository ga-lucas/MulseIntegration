using Mulse.Modules;
using Mulse.Modules.Decisions;
using Mulse.Modules.Pipeline;

namespace Service.Flows;

public static class DeliveryRouting
{
    public static void Validate(DeliveryRoutingDefinition? policy, IReadOnlyList<IReadOnlyList<DecisionConditionDefinition>> conditions)
    {
        if (policy is null) return;
        if (policy.Mode is not ("AllMatches" or "FirstMatch") || policy.Unmatched is not ("Skip" or "Fail" or "Quarantine"))
            throw new ArgumentException("Routing requires mode AllMatches or FirstMatch and unmatched policy Skip, Fail or Quarantine.");
        if (conditions.Count == 0) throw new ArgumentException("A routing policy requires at least one delivery route.");
        if (policy.DefaultRouteIndex is { } fallback)
        {
            if (fallback < 0 || fallback >= conditions.Count) throw new ArgumentException("The default route index must identify an existing delivery route (zero-based).");
            if (conditions[fallback].Count > 0) throw new ArgumentException("The default route must have no render conditions. Clear them explicitly before making it the default.");
        }
    }

    public static IReadOnlyList<IReadOnlyList<DecisionConditionDefinition>> ReadConditions(PipelineDefinition pipeline)
        => pipeline.Deliveries.Select(route => DecisionRuntime.ParseConditions(
            string.IsNullOrWhiteSpace(route.Render.Settings.GetValueOrDefault("conditionJson")) ? "[]" : route.Render.Settings["conditionJson"], pipeline.Id)).ToArray();

    public static IReadOnlyList<int> Select(IntegrationPayload payload, IReadOnlyList<IReadOnlyList<DecisionConditionDefinition>> conditions,
        DeliveryRoutingDefinition? policy, string ownerId, CancellationToken cancellationToken)
    {
        var matches = new List<int>();
        for (var index = 0; index < conditions.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (index == policy?.DefaultRouteIndex) continue;
            if (!DecisionRuntime.MatchesAll(payload, conditions[index], ownerId)) continue;
            matches.Add(index);
            if (policy?.Mode == "FirstMatch") break;
        }
        if (matches.Count == 0 && policy?.DefaultRouteIndex is { } fallback) matches.Add(fallback);
        return matches;
    }

    public static IReadOnlyList<IntegrationBatch> Plan(PipelineDefinition pipeline, IntegrationBatch batch, CancellationToken cancellationToken)
        => Plan(pipeline, batch, cancellationToken, out _);

    public static IReadOnlyList<IntegrationBatch> Plan(PipelineDefinition pipeline, IntegrationBatch batch, CancellationToken cancellationToken, out IReadOnlyList<int> unmatchedIndices)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var conditions = ReadConditions(pipeline);
        Validate(pipeline.Routing, conditions);
        var routes = pipeline.Deliveries.Select(_ => new List<IntegrationPayload>()).ToArray();
        var unmatched = new List<int>();
        for (var payloadIndex = 0; payloadIndex < batch.Payloads.Count; payloadIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var matches = Select(batch.Payloads[payloadIndex], conditions, pipeline.Routing, pipeline.Id, cancellationToken);
            if (matches.Count == 0) unmatched.Add(payloadIndex);
            foreach (var index in matches) routes[index].Add(batch.Payloads[payloadIndex]);
        }
        unmatchedIndices = unmatched;
        if (unmatched.Count > 0 && pipeline.Routing?.Unmatched == "Fail")
            throw new InvalidOperationException($"Flow '{pipeline.Id}' has {unmatched.Count} unmatched post-augment message(s). Routing policy Fail stopped this batch before any render or delivery in the outer delivery routes. Sources and augments may already have performed effects. No quarantine or automatic routing retry was created.");
        return routes.Select(payloads => new IntegrationBatch(payloads)).ToArray();
    }
}
