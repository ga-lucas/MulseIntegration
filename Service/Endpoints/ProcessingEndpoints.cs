using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Mulse.Persistence;

namespace Service.Endpoints;

public sealed record ProcessingBacklog(bool DurableInboxSupported, int? UnfinishedMessages, int? PendingMessages,
    int? ClaimedMessages, int? HeldMessages, int? HeldExecutions, int? UnknownDeliveries, int? InFlightDeliveries, int? MaxPendingMessages);

public sealed record FlowWorkerStatusResponse(string FlowId, string State, int? ProcessId, int ConsecutiveFailures,
    DateTimeOffset? RetryAfter, string? Error);

public sealed record FlowWorkerPoolResponse(bool Enabled, int MaxWorkers, int MaxTrackedFlows, int AllocatedWorkers,
    int TrackedFlows, IReadOnlyList<FlowWorkerStatusResponse> Workers);

public static class ProcessingEndpoints
{
    public sealed record MaintenanceRequest(bool Requested);

    public static WebApplication MapProcessingEndpoints(this WebApplication app)
    {
        app.MapGet("/api/workspace/processing", (ProcessingCoordinator coordinator, HttpResponse response) =>
        {
            response.Headers.CacheControl = "no-store";
            return TypedResults.Ok(coordinator.GetStatus());
        }).WithTags("Operations");
        app.MapGet("/api/workspace/processing/workers", (IServiceProvider services, HttpResponse response) =>
        {
            response.Headers.CacheControl = "no-store";
            var supervisor = services.GetService<WorkerSupervisor>();
            FlowWorkerPoolResponse result;
            if (supervisor is null)
            {
                result = new(false, 0, 0, 0, 0, Array.Empty<FlowWorkerStatusResponse>());
            }
            else
            {
                var diagnostics = supervisor.GetDiagnostics();
                var workers = diagnostics.Workers.Select(worker => new FlowWorkerStatusResponse(worker.FlowId, worker.State,
                    worker.ProcessId, worker.ConsecutiveFailures, worker.RetryAfter, worker.Error)).ToArray();
                result = new(true, diagnostics.MaxWorkers, diagnostics.MaxTrackedFlows, diagnostics.AllocatedWorkers, workers.Length, workers);
            }
            return TypedResults.Ok(result);
        }).WithTags("Operations");
        app.MapPost("/api/workspace/processing/workers/{flowId}/reconcile", async (string flowId, IServiceProvider services,
            HttpResponse response, CancellationToken token) =>
        {
            response.Headers.CacheControl = "no-store";
            var supervisor = services.GetService<WorkerSupervisor>();
            if (supervisor is null)
                return Results.Conflict(new { error = "Worker isolation is disabled; there is no worker to reconcile." });
            try
            {
                var worker = await supervisor.ReconcileHeldWorkerAsync(flowId, token).ConfigureAwait(false);
                return Results.Ok(new FlowWorkerStatusResponse(worker.FlowId, worker.State, worker.ProcessId,
                    worker.ConsecutiveFailures, worker.RetryAfter, worker.Error));
            }
            catch (KeyNotFoundException)
            {
                return Results.NotFound();
            }
            catch (InvalidOperationException exception)
            {
                return Results.Conflict(new { error = exception.Message });
            }
        }).WithTags("Operations");
        app.MapGet("/api/workspace/processing/backlog", async (ProcessingCoordinator coordinator, IServiceProvider services, HttpResponse response, CancellationToken token) =>
        {
            response.Headers.CacheControl = "no-store";
            var database = services.GetService<WorkspaceDatabase>();
            if (database is null) return TypedResults.Ok(new ProcessingBacklog(false, null, null, null, null, null, null, null, null));
            var capacity = services.GetRequiredService<IOptions<FlowHistoryOptions>>().Value.MaxPendingMessages;
            return TypedResults.Ok(await database.OperationsAsync(async session => new ProcessingBacklog(true,
                await session.Db.Messages.CountAsync(row => row.State == "Pending" || row.State == "Claimed" || row.State == "Held", token),
                await session.Db.Messages.CountAsync(row => row.State == "Pending", token),
                await session.Db.Messages.CountAsync(row => row.State == "Claimed", token),
                await session.Db.Messages.CountAsync(row => row.State == "Held", token),
                await session.Db.Executions.CountAsync(row => row.State == "Held", token),
                await session.Db.Deliveries.CountAsync(row => row.State == "Unknown", token),
                await session.Db.Deliveries.CountAsync(row => row.State == "InFlight", token), capacity), false, token).ConfigureAwait(false));
        }).WithTags("Operations");
        app.MapPut("/api/workspace/processing/maintenance", async (MaintenanceRequest request, ProcessingCoordinator coordinator, CancellationToken cancellationToken) =>
            TypedResults.Ok(await coordinator.SetMaintenanceAsync(request.Requested, cancellationToken).ConfigureAwait(false)))
            .WithTags("Operations");
        return app;
    }
}
