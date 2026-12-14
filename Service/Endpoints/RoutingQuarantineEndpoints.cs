using Service.Models;

namespace Service.Endpoints;

public static class RoutingQuarantineEndpoints
{
    public static IEndpointRouteBuilder MapRoutingQuarantineEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/quarantine").WithTags("Routing quarantine");
        group.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return await next(context);
        });
        group.MapGet("/", (IRuntimeConfigurationStore store, int? skip) =>
        {
            if (skip < 0) throw new ArgumentException("Quarantine offset cannot be negative.");
            return store.GetState().OrchestrationCheckpoints.Where(item => item.RoutingQuarantine is not null)
                .OrderBy(item => item.RoutingQuarantine!.State is "Released" or "Discarded")
                .ThenByDescending(item => item.UpdatedAt).ThenBy(item => item.FlowId).ThenBy(item => item.CorrelationKey)
                .Skip(skip ?? 0).Take(200).Select(Summary).ToArray();
        });
        group.MapGet("/{flowId}/{id}", async (string flowId, string id, bool? includePayload, IFlowOrchestrationStateStore store, CancellationToken token) =>
        {
            var checkpoint = await FindAsync(store, flowId, id, token);
            return new RoutingQuarantineDetail(Summary(checkpoint), includePayload == true ? checkpoint.Payloads : [], checkpoint.RoutingQuarantine!.UnmatchedPayloadIndices);
        });
        group.MapPost("/{flowId}/{id}/preview", (string flowId, string id, IFlowRuntime runtime, CancellationToken token)
            => runtime.PreviewRoutingQuarantineAsync(flowId, id, token));
        group.MapPost("/{flowId}/{id}/release", (string flowId, string id, RoutingQuarantineAction action, IFlowRuntime runtime, CancellationToken token)
            => runtime.ResolveRoutingQuarantineAsync(flowId, id, action, false, token));
        group.MapPost("/{flowId}/{id}/discard", (string flowId, string id, RoutingQuarantineAction action, IFlowRuntime runtime, CancellationToken token)
            => runtime.ResolveRoutingQuarantineAsync(flowId, id, action, true, token));
        group.MapPost("/{flowId}/{id}/purge", async (string flowId, string id, RoutingQuarantineAction action,
            IFlowOrchestrationStateStore store, TimeProvider time, ILoggerFactory logs, CancellationToken token) =>
        {
            var checkpoint = await FindAsync(store, flowId, id, token);
            var state = checkpoint.RoutingQuarantine!;
            if (action.Confirmation != "PURGE" || string.IsNullOrWhiteSpace(action.Evidence) || action.Evidence.Trim().Length is < 10 or > 4096)
                throw new ArgumentException("Type PURGE and provide 10-4096 characters explaining removal of the terminal audit record.");
            if (state.Version != action.Version || state.State is not ("Released" or "Discarded") || state.ResolvedAt is not { } resolved || resolved > time.GetUtcNow().AddDays(-30))
                throw new InvalidOperationException("Only unchanged terminal quarantine audit records resolved at least 30 days ago can be purged. Unresolved data never expires.");
            await store.DeleteAsync(flowId, id, token);
            logs.CreateLogger("RoutingQuarantine").LogWarning("Purged terminal quarantine audit {Id} for flow {FlowId} after the minimum 30-day retention.", id, flowId);
            return new { purged = true };
        });
        return app;
    }

    private static async Task<FlowOrchestrationCheckpoint> FindAsync(IFlowOrchestrationStateStore store, string flowId, string id, CancellationToken token)
        => (await store.GetAsync(flowId, id, token)) is { RoutingQuarantine: not null } checkpoint
            ? checkpoint : throw new KeyNotFoundException("Routing quarantine was not found.");

    private static RoutingQuarantineSummary Summary(FlowOrchestrationCheckpoint checkpoint)
    {
        var state = checkpoint.RoutingQuarantine!;
        return new(checkpoint.CorrelationKey, checkpoint.FlowId, state.ExecutionId, state.State, state.Version,
            state.CreatedAt, state.ResolvedAt, state.PayloadCount, state.UnmatchedCount, state.Evidence, state.ReleaseDefinitionHash, state.ReleaseEvidence);
    }
}
