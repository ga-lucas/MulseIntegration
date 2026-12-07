using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Mulse.Persistence;

namespace Service.Execution;

public sealed class FlowHistoryOptions
{
    public bool CaptureStagePayloads { get; set; }
    public int RetentionDays { get; set; } = 30;
    public int MaxPendingMessages { get; set; } = 10000;
}

public sealed class FlowJournal : IDurableInbox, IWorkerExecutionJournal
{
    private readonly WorkspaceDatabase database;
    private readonly IRuntimeConfigurationStore store;
    private readonly Microsoft.Extensions.Options.IOptions<FlowHistoryOptions> options;
    private readonly TimeProvider timeProvider;

    public FlowJournal(WorkspaceDatabase database, IRuntimeConfigurationStore store,
        Microsoft.Extensions.Options.IOptions<FlowHistoryOptions> options, TimeProvider timeProvider)
    {
        _ = store.GetState();
        this.store = store;
        this.database = database;
        this.options = options;
        this.timeProvider = timeProvider;
    }

    public void EnsureAvailable() => database.EnsureAvailable();

    internal Task MutateRetryForWorkerAsync(string flowId, string executionId, string? stageId, FlowRetryState? retry,
        Guid incarnation, Guid assignment, CancellationToken cancellationToken)
    {
        ValidateWorkerAssignment(flowId, executionId, incarnation);
        if (assignment == Guid.Empty) throw new ArgumentException("A nonempty worker assignment is required.", nameof(assignment));
        if (store is not RuntimeConfigurationStore runtimeStore)
            throw new InvalidOperationException("Worker retry operations require the database-backed runtime configuration store.");
        return runtimeStore.MutateWorkerRetryAsync(flowId, executionId, stageId, retry, incarnation, assignment, cancellationToken);
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private long Now => timeProvider.GetUtcNow().UtcTicks;
    private static string Key(string executionId) => WorkspaceDocument.Identity(executionId);
    private static string MessageIdentity(Guid id) => "message:" + id.ToString("N");
    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Json);
    private static List<FlowOrchestrationPayloadSnapshot> Snapshot(IntegrationBatch batch)
        => batch.Payloads.Select(FlowOrchestrationPayloadSnapshot.Capture).ToList();

    private async Task<T> UseAsync<T>(Func<OperationalSession, Task<T>> action, bool write, CancellationToken cancellationToken, bool preserveCancellation = false)
    {
        try { return await database.OperationsAsync(action, write, cancellationToken).ConfigureAwait(false); }
        catch (Exception exception) when (exception is not (FlowDurabilityException or KeyNotFoundException or ArgumentException or AdmissionRejectedException)
            && !(preserveCancellation && cancellationToken.IsCancellationRequested && exception is OperationCanceledException))
        {
            throw new FlowDurabilityException("Execution storage failed. Processing is held; inspect persisted state before replaying external effects.", exception);
        }
    }

    public Task EnqueueAsync(string channel, string? flowId, Guid messageId, IntegrationBatch batch, CancellationToken cancellationToken)
        => EnqueueCoreAsync(channel, flowId, messageId, batch, false, cancellationToken);

    public Task EnqueueConfirmedAsync(string channel, Guid messageId, IntegrationBatch batch, CancellationToken cancellationToken)
        => EnqueueCoreAsync(channel, null, messageId, batch, true, cancellationToken);

    private Task EnqueueCoreAsync(string channel, string? flowId, Guid messageId, IntegrationBatch batch, bool retainForConfirmation, CancellationToken cancellationToken)
        => UseAsync(async session =>
        {
            var existing = await session.Db.Messages.SingleOrDefaultAsync(row => row.Id == messageId, cancellationToken).ConfigureAwait(false);
            var serialized = Serialize(Snapshot(batch));
            if (existing is not null)
            {
                if (existing.RetainForConfirmation != retainForConfirmation
                    || existing.ChannelKey != WorkspaceDocument.Identity(channel) || (existing.FlowId != flowId
                    && !(flowId is null && channel.StartsWith("flow-link:", StringComparison.OrdinalIgnoreCase)))
                    || session.Decode(existing.Payload, MessageIdentity(messageId)) != serialized)
                    throw new FlowDurabilityException("The message identity was already used with different content or ownership; no duplicate was queued.");
                return true;
            }
            if (await session.Db.Messages.CountAsync(row => row.State == "Pending" || row.State == "Claimed" || row.State == "Held", cancellationToken).ConfigureAwait(false) >= options.Value.MaxPendingMessages)
                throw new AdmissionRejectedException("Durable inbox capacity reached; retry later.");
            session.Db.Messages.Add(new()
            {
                RetainForConfirmation = retainForConfirmation,
                Id = messageId, ChannelKey = WorkspaceDocument.Identity(channel), Channel = channel, FlowId = flowId,
                CreatedUtcTicks = Now, UpdatedUtcTicks = Now,
                Payload = session.Encode(serialized, MessageIdentity(messageId))
            });
            return true;
        }, true, cancellationToken);

    public Task<bool> ContainsAsync(string channel, Guid messageId, IntegrationBatch batch, CancellationToken cancellationToken)
        => UseAsync(async session =>
        {
            var existing = await session.Db.Messages.SingleOrDefaultAsync(row => row.Id == messageId, cancellationToken).ConfigureAwait(false);
            if (existing is null) return false;
            if (!existing.RetainForConfirmation || existing.ChannelKey != WorkspaceDocument.Identity(channel)
                || session.Decode(existing.Payload, MessageIdentity(messageId)) != Serialize(Snapshot(batch)))
                throw new FlowDurabilityException("The message identity belongs to different content or channel.");
            return true;
        }, false, cancellationToken);

    public Task<IntegrationBatch> ClaimAsync(string channel, FlowExecutionContext context, CancellationToken cancellationToken)
        => ClaimCoreAsync(channel, context, null, cancellationToken);

    internal Task<IntegrationBatch> ClaimForWorkerAsync(string channel, FlowExecutionContext context, Guid incarnation, Guid assignment, CancellationToken cancellationToken)
    {
        ValidateWorkerAssignment(context.FlowId, context.ExecutionId, incarnation);
        if (assignment == Guid.Empty) throw new ArgumentException("A nonempty worker assignment is required.", nameof(assignment));
        return ClaimCoreAsync(channel, context, (incarnation, assignment), cancellationToken);
    }

    private Task<IntegrationBatch> ClaimCoreAsync(string channel, FlowExecutionContext context,
        (Guid Incarnation, Guid Assignment)? worker, CancellationToken cancellationToken)
        => UseAsync(async session =>
        {
            var execution = await FindOwnedExecutionAsync(session, context.FlowId, context.ExecutionId, cancellationToken).ConfigureAwait(false);
            EnsureInboxWorkerWriteAllowed(execution, worker);
            await EnsureMessageOwnershipAsync(session, context.FlowId, context.ExecutionId, cancellationToken).ConfigureAwait(false);
            var channelKey = WorkspaceDocument.Identity(channel);
            var rows = await session.Db.Messages.Where(row => row.ChannelKey == channelKey && row.State == "Pending")
                .OrderBy(row => row.CreatedUtcTicks).Take(100).ToListAsync(cancellationToken).ConfigureAwait(false);
            var payloads = new List<IntegrationPayload>();
            foreach (var row in rows)
            {
                if (row.FlowId is not null && !row.FlowId.Equals(context.FlowId, StringComparison.OrdinalIgnoreCase))
                    throw new FlowDurabilityException("An inbound route belongs to another flow. No queued messages were claimed.");
                var snapshots = JsonSerializer.Deserialize<List<FlowOrchestrationPayloadSnapshot>>(session.Decode(row.Payload, MessageIdentity(row.Id)), Json)
                    ?? throw new FlowDurabilityException("Invalid persisted message payload.");
                payloads.AddRange(snapshots.Select(snapshot =>
                {
                    var payload = snapshot.Restore();
                    if (!channel.StartsWith("http:", StringComparison.OrdinalIgnoreCase)) return payload;
                    var metadata = new Dictionary<string, string>(payload.Metadata, StringComparer.OrdinalIgnoreCase)
                    {
                        ["flowId"] = context.FlowId, ["executionId"] = context.ExecutionId
                    };
                    return payload with { Metadata = metadata };
                }));
                row.State = "Claimed";
                row.FlowId = context.FlowId;
                row.ExecutionId = context.ExecutionId;
                row.ExecutionKey = Key(context.ExecutionId);
                row.UpdatedUtcTicks = Now;
            }
            return new IntegrationBatch(payloads);
        }, true, cancellationToken);

    public Task CompleteAsync(FlowExecutionContext context, string channel, bool succeeded, CancellationToken cancellationToken)
        => CompleteCoreAsync(context, channel, succeeded, null, cancellationToken);

    internal Task CompleteForWorkerAsync(FlowExecutionContext context, string channel, bool succeeded, Guid incarnation, Guid assignment, CancellationToken cancellationToken)
    {
        ValidateWorkerAssignment(context.FlowId, context.ExecutionId, incarnation);
        if (assignment == Guid.Empty) throw new ArgumentException("A nonempty worker assignment is required.", nameof(assignment));
        return CompleteCoreAsync(context, channel, succeeded, (incarnation, assignment), cancellationToken);
    }

    private Task CompleteCoreAsync(FlowExecutionContext context, string channel, bool succeeded,
        (Guid Incarnation, Guid Assignment)? worker, CancellationToken cancellationToken)
        => UseAsync(async session =>
        {
            var execution = await FindOwnedExecutionAsync(session, context.FlowId, context.ExecutionId, cancellationToken).ConfigureAwait(false);
            EnsureInboxWorkerWriteAllowed(execution, worker);
            await EnsureMessageOwnershipAsync(session, context.FlowId, context.ExecutionId, cancellationToken).ConfigureAwait(false);
            var key = Key(context.ExecutionId);
            var channelKey = WorkspaceDocument.Identity(channel);
            foreach (var row in await session.Db.Messages.Where(row => row.ExecutionKey == key && row.ChannelKey == channelKey
                && (row.State == "Claimed" || row.State == "Held")).ToListAsync(cancellationToken).ConfigureAwait(false))
            {
                if (row.FlowId is null || !row.FlowId.Equals(context.FlowId, StringComparison.OrdinalIgnoreCase))
                    throw new FlowDurabilityException("An inbound message belongs to another flow. No claimed messages were completed.");
                row.State = succeeded ? "Completed" : "Failed";
                row.UpdatedUtcTicks = Now;
            }
            return true;
        }, true, cancellationToken);

    public Task BeginAsync(PipelineDefinition pipeline, FlowExecutionContext context, CancellationToken cancellationToken)
        => UseAsync(async session =>
        {
            var key = Key(context.ExecutionId);
            var flowKey = WorkspaceDocument.Identity(context.FlowId);
            if (WorkspaceDocument.Identity(pipeline.Id) != flowKey)
                throw new FlowDurabilityException("The execution definition does not belong to the requested flow.");
            var execution = await FindOwnedExecutionAsync(session, context.FlowId, context.ExecutionId, cancellationToken).ConfigureAwait(false);
            if (execution is not null) EnsureWorkerWriteAllowed(execution, null);
            await EnsureMessageOwnershipAsync(session, context.FlowId, context.ExecutionId, cancellationToken).ConfigureAwait(false);
            var uncertain = await session.Db.Deliveries.Where(row => row.ExecutionKey == key && (row.State == "Unknown" || row.State == "InFlight")).ToArrayAsync(cancellationToken).ConfigureAwait(false);
            var retries = store.GetState().PendingRetries;
            if (uncertain.Any(row => !EligibleForConfirmation(session, row, retries, pipeline)))
                throw new FlowDurabilityException("This execution has an uncertain delivery. Reconcile destination evidence before resuming; no effect was replayed.");
            if (execution is null)
            {
                execution = new()
                {
                    Key = key, ExecutionId = context.ExecutionId, FlowId = context.FlowId, FlowKey = WorkspaceDocument.Identity(context.FlowId),
                    StartedUtcTicks = context.StartedAt.UtcTicks,
                    Definition = session.Encode(Serialize(pipeline), "execution:" + key)
                };
                session.Db.Executions.Add(execution);
            }
            execution.State = "Running";
            execution.UpdatedUtcTicks = Now;
            AddEvent(session, key, "execution", "Running", null);
            return true;
        }, true, cancellationToken);

    public Task FinishAsync(FlowExecutionContext context, string state, string? detail, CancellationToken cancellationToken)
        => FinishCoreAsync(context, state, detail, null, cancellationToken);

    internal Task FinishForWorkerAsync(FlowExecutionContext context, string state, string? detail,
        Guid incarnation, Guid assignment, CancellationToken cancellationToken)
    {
        ValidateWorkerAssignment(context.FlowId, context.ExecutionId, incarnation);
        if (assignment == Guid.Empty) throw new ArgumentException("A nonempty worker assignment is required.", nameof(assignment));
        return FinishCoreAsync(context, state, detail, (incarnation, assignment), cancellationToken);
    }

    private Task FinishCoreAsync(FlowExecutionContext context, string state, string? detail,
        (Guid Incarnation, Guid Assignment)? worker, CancellationToken cancellationToken)
        => UseAsync(async session =>
        {
            var key = Key(context.ExecutionId);
            var execution = await RequireOwnedExecutionAsync(session, context.FlowId, context.ExecutionId, cancellationToken).ConfigureAwait(false);
            EnsureWorkerWriteAllowed(execution, worker);
            if (worker is not null && state is "Completed" or "Retrying")
            {
                var hasRetry = await session.Db.Retries.AnyAsync(row => row.ExecutionKey == key, cancellationToken).ConfigureAwait(false);
                var uncertain = await session.Db.Deliveries.AnyAsync(row => row.ExecutionKey == key && (row.State == "InFlight" || row.State == "Unknown"), cancellationToken).ConfigureAwait(false);
                var heldInput = await session.Db.Messages.AnyAsync(row => row.ExecutionKey == key && row.State == "Held", cancellationToken).ConfigureAwait(false);
                if (state == "Completed" && (hasRetry || uncertain || heldInput
                    || await session.Db.Messages.AnyAsync(row => row.ExecutionKey == key && row.State == "Claimed", cancellationToken).ConfigureAwait(false)))
                    throw new FlowDurabilityException("The worker execution has pending retries, uncertain deliveries or unresolved input; completion is blocked.");
                if (state == "Retrying" && (!hasRetry || uncertain || heldInput))
                    throw new FlowDurabilityException("A worker retry requires a saved continuation and no uncertain delivery or held input.");
            }
            execution.State = state;
            execution.UpdatedUtcTicks = Now;
            AddEvent(session, key, "execution", state, detail);
            return true;
        }, true, cancellationToken);

    public Task StageAsync(FlowExecutionContext context, string stage, string state, IntegrationBatch? batch, string? detail, CancellationToken cancellationToken, bool replaySafe = false)
        => StageCoreAsync(context, stage, state, batch, detail, null, cancellationToken, replaySafe);

    internal Task StageForWorkerAsync(FlowExecutionContext context, string stage, string state, IntegrationBatch? batch, string? detail,
        Guid incarnation, Guid assignment, CancellationToken cancellationToken, bool replaySafe = false)
    {
        ValidateWorkerAssignment(context.FlowId, context.ExecutionId, incarnation);
        if (assignment == Guid.Empty) throw new ArgumentException("A nonempty worker assignment is required.", nameof(assignment));
        return StageCoreAsync(context, stage, state, batch, detail, (incarnation, assignment), cancellationToken, replaySafe);
    }

    private Task StageCoreAsync(FlowExecutionContext context, string stage, string state, IntegrationBatch? batch, string? detail,
        (Guid Incarnation, Guid Assignment)? worker, CancellationToken cancellationToken, bool replaySafe)
        => UseAsync(async session =>
        {
            var key = Key(context.ExecutionId);
            var execution = await RequireOwnedExecutionAsync(session, context.FlowId, context.ExecutionId, cancellationToken).ConfigureAwait(false);
            EnsureWorkerWriteAllowed(execution, worker);
            AddEvent(session, key, stage, state, detail);
            var definition = System.Text.Json.Nodes.JsonNode.Parse(session.Decode(execution.Definition, "execution:" + key))
                ?? throw new FlowDurabilityException("Invalid execution definition.");
            definition["runtimeStage"] = JsonSerializer.SerializeToNode(new StageCursor(stage, state, replaySafe), Json);
            execution.Definition = session.Encode(definition.ToJsonString(), "execution:" + key);
            if (options.Value.CaptureStagePayloads && batch is { Count: > 0 })
            {
                var id = Guid.NewGuid();
                session.Db.Messages.Add(new()
                {
                    Id = id, Channel = stage + ":" + state, ChannelKey = WorkspaceDocument.Identity(stage),
                    FlowId = context.FlowId, ExecutionId = context.ExecutionId, ExecutionKey = key, State = "Snapshot",
                    CreatedUtcTicks = Now, UpdatedUtcTicks = Now,
                    Payload = session.Encode(Serialize(Snapshot(batch)), MessageIdentity(id))
                });
            }
            return true;
        }, true, cancellationToken);

    private sealed record StageCursor(string Stage, string State, bool ReplaySafe);

    private static async Task EnsureMessageOwnershipAsync(OperationalSession session, string flowId, string executionId, CancellationToken cancellationToken)
    {
        var executionKey = Key(executionId);
        var flowKey = WorkspaceDocument.Identity(flowId);
        await foreach (var owner in session.Db.Messages.AsNoTracking().Where(row => row.ExecutionKey == executionKey)
            .Select(row => row.FlowId).AsAsyncEnumerable().WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (string.IsNullOrWhiteSpace(owner) || WorkspaceDocument.Identity(owner) != flowKey)
                throw new FlowDurabilityException("An execution's retained messages have conflicting flow ownership; inspect the persisted state before continuing.");
        }
    }

    private static async Task<ExecutionRecord?> FindOwnedExecutionAsync(OperationalSession session, string flowId, string executionId, CancellationToken cancellationToken)
    {
        var execution = await session.Db.Executions.SingleOrDefaultAsync(row => row.Key == Key(executionId), cancellationToken).ConfigureAwait(false);
        if (execution is not null && execution.FlowKey != WorkspaceDocument.Identity(flowId))
            throw new FlowDurabilityException("The execution identity belongs to another flow; no changes were made.");
        return execution;
    }

    private static async Task<ExecutionRecord> RequireOwnedExecutionAsync(OperationalSession session, string flowId, string executionId, CancellationToken cancellationToken)
        => await FindOwnedExecutionAsync(session, flowId, executionId, cancellationToken).ConfigureAwait(false)
            ?? throw new FlowDurabilityException("The execution was not found; no changes were made.");

    private static void EnsureWorkerWriteAllowed(ExecutionRecord execution, (Guid Incarnation, Guid Assignment)? worker)
    {
        if (worker is { } owner)
        {
            if (execution.State != "Running" || execution.WorkerIncarnation != owner.Incarnation || execution.WorkerAssignment != owner.Assignment)
                throw new FlowDurabilityException("The worker assignment is stale or the execution is not running; no journal write was made.");
        }
        else if (execution.WorkerIncarnation is not null || execution.WorkerAssignment is not null)
            throw new FlowDurabilityException("The execution has a worker assignment; an unfenced journal write is not permitted.");
    }

    private static void EnsureInboxWorkerWriteAllowed(ExecutionRecord? execution, (Guid Incarnation, Guid Assignment)? worker)
    {
        if (execution is not null) EnsureWorkerWriteAllowed(execution, worker);
        else if (worker is not null) throw new FlowDurabilityException("The execution was not found; no inbox changes were made.");
    }

    private static StageCursor? ReadCursor(OperationalSession session, ExecutionRecord execution)
    {
        using var definition = JsonDocument.Parse(session.Decode(execution.Definition, "execution:" + execution.Key));
        return definition.RootElement.TryGetProperty("runtimeStage", out var cursor) ? cursor.Deserialize<StageCursor>(Json) : null;
    }

    internal Task<string> ReadRetryForWorkerAsync(string flowId, string executionId, string stageId, Guid incarnation, Guid assignment, CancellationToken cancellationToken)
    {
        ValidateWorkerAssignment(flowId, executionId, incarnation);
        if (assignment == Guid.Empty) throw new ArgumentException("A nonempty worker assignment is required.", nameof(assignment));
        if (string.IsNullOrWhiteSpace(stageId) || stageId.Length > 1024) throw new ArgumentException("A stage of at most 1024 characters is required.", nameof(stageId));
        return UseAsync(async session =>
        {
            var execution = await RequireOwnedExecutionAsync(session, flowId, executionId, cancellationToken).ConfigureAwait(false);
            EnsureWorkerWriteAllowed(execution, (incarnation, assignment));
            var key = WorkspaceDocument.Identity(flowId, executionId, stageId);
            var retry = await session.Db.Retries.SingleOrDefaultAsync(row => row.Key == key, cancellationToken).ConfigureAwait(false);
            if (retry is null || retry.FlowKey != execution.FlowKey || retry.ExecutionKey != execution.Key)
                throw new FlowDurabilityException("The assigned execution has no matching saved continuation.");
            return session.Decode(retry.Payload, WorkspaceDocumentKind.Retry + ":" + key);
        }, false, cancellationToken, preserveCancellation: true);
    }

    public Task ValidateStageResumeAsync(FlowRetryState retry, bool replaySafeAvailable, CancellationToken cancellationToken)
        => ValidateStageResumeCoreAsync(retry, replaySafeAvailable, null, cancellationToken);

    internal Task ValidateStageResumeForWorkerAsync(FlowRetryState retry, bool replaySafeAvailable, Guid incarnation, Guid assignment, CancellationToken cancellationToken)
    {
        ValidateWorkerAssignment(retry.FlowId, retry.ExecutionId, incarnation);
        if (assignment == Guid.Empty) throw new ArgumentException("A nonempty worker assignment is required.", nameof(assignment));
        return ValidateStageResumeCoreAsync(retry, replaySafeAvailable, (incarnation, assignment), cancellationToken);
    }

    private Task ValidateStageResumeCoreAsync(FlowRetryState retry, bool replaySafeAvailable,
        (Guid Incarnation, Guid Assignment)? worker, CancellationToken cancellationToken)
        => UseAsync(async session =>
        {
            var execution = await FindOwnedExecutionAsync(session, retry.FlowId, retry.ExecutionId, cancellationToken).ConfigureAwait(false);
            if (execution is not null) EnsureWorkerWriteAllowed(execution, worker);
            else if (worker is not null) throw new FlowDurabilityException("The execution was not found; the worker continuation was not validated.");
            ValidateStageResume(session, execution, retry, replaySafeAvailable);
            return true;
        }, false, cancellationToken);

    private static void ValidateStageResume(OperationalSession session, ExecutionRecord? execution, FlowRetryState retry, bool replaySafeAvailable)
    {
        var cursor = execution is null ? null : ReadCursor(session, execution);
        var delivery = retry.StageId.StartsWith("delivery:", StringComparison.Ordinal) && retry.StageId.Contains(":deliver:", StringComparison.Ordinal);
        if (retry.ReplaySafeStage && !replaySafeAvailable)
            throw new FlowDurabilityException("The pinned stage no longer provides the replay-safe contract; recovery is held.");
        if (retry.ReplaySafeStage && (execution is null || retry.PipelineSnapshot is null
            || Serialize(JsonSerializer.Deserialize<PipelineDefinition>(session.Decode(execution.Definition, "execution:" + execution.Key), Json)) != Serialize(retry.PipelineSnapshot)))
            throw new FlowDurabilityException("The pure-stage continuation differs from the execution's pinned definition; recovery is held.");
        if (cursor is not null && (cursor.Stage != retry.StageId
            || (!delivery && cursor.State == "Started" && !(cursor.ReplaySafe && retry.ReplaySafeStage && replaySafeAvailable))))
            throw new FlowDurabilityException("An unsafe or different stage was started after this continuation. No stage was replayed.");
    }

    private void AddEvent(OperationalSession session, string key, string stage, string state, string? detail)
    {
        var id = Guid.NewGuid();
        session.Db.ExecutionEvents.Add(new()
        {
            Id = id, ExecutionKey = key, Stage = stage, State = state, CreatedUtcTicks = Now,
            Detail = session.Encode(Serialize(detail), "event:" + id.ToString("N"))
        });
    }

    public sealed record DeliveryIntent(Guid Id, string State);

    public async Task<bool> PrepareDeliveryAsync(FlowExecutionContext context, string stage, ModuleStepDefinition step, IntegrationBatch batch, CancellationToken cancellationToken)
        => (await PrepareDeliveryIntentAsync(context, stage, new DeliveryActionDefinition { Deliver = step }, batch, cancellationToken).ConfigureAwait(false)).State != "Succeeded";

    async Task<FlowDeliveryIntent> IFlowExecutionJournal.PrepareDeliveryIntentAsync(FlowExecutionContext context, string stage, DeliveryActionDefinition action, IntegrationBatch batch, CancellationToken cancellationToken)
    {
        var result = await PrepareDeliveryIntentAsync(context, stage, action, batch, cancellationToken).ConfigureAwait(false);
        return new FlowDeliveryIntent(result.Id, result.State);
    }

    public Task<DeliveryIntent> PrepareDeliveryIntentAsync(FlowExecutionContext context, string stage, DeliveryActionDefinition action, IntegrationBatch batch, CancellationToken cancellationToken)
        => PrepareDeliveryIntentCoreAsync(context, stage, action, batch, null, cancellationToken);

    internal Task<DeliveryIntent> PrepareDeliveryIntentForWorkerAsync(FlowExecutionContext context, string stage, DeliveryActionDefinition action,
        IntegrationBatch batch, Guid incarnation, Guid assignment, CancellationToken cancellationToken)
    {
        ValidateWorkerAssignment(context.FlowId, context.ExecutionId, incarnation);
        if (assignment == Guid.Empty) throw new ArgumentException("A nonempty worker assignment is required.", nameof(assignment));
        return PrepareDeliveryIntentCoreAsync(context, stage, action, batch, (incarnation, assignment), cancellationToken);
    }

    private Task<DeliveryIntent> PrepareDeliveryIntentCoreAsync(FlowExecutionContext context, string stage, DeliveryActionDefinition action,
        IntegrationBatch batch, (Guid Incarnation, Guid Assignment)? worker, CancellationToken cancellationToken)
        => UseAsync(async session =>
        {
            var execution = await RequireOwnedExecutionAsync(session, context.FlowId, context.ExecutionId, cancellationToken).ConfigureAwait(false);
            EnsureWorkerWriteAllowed(execution, worker);
            var key = WorkspaceDocument.Identity(context.ExecutionId, stage);
            var row = await session.Db.Deliveries.FindAsync([key], cancellationToken).ConfigureAwait(false);
            if (row is null)
            {
                row = new()
                {
                    Key = key, Id = Guid.NewGuid(), ExecutionKey = Key(context.ExecutionId), Stage = stage, UpdatedUtcTicks = Now,
                    Payload = session.Encode(Serialize(new { step = action.Deliver, payloads = Snapshot(batch), requireConfirmation = action.RequireConfirmation }), "delivery:" + key)
                };
                session.Db.Deliveries.Add(row);
            }
            else
            {
                using var saved = JsonDocument.Parse(session.Decode(row.Payload, "delivery:" + key));
                var root = saved.RootElement;
                var step = root.GetProperty("step").Deserialize<ModuleStepDefinition>(Json);
                var payloads = root.GetProperty("payloads").Deserialize<List<FlowOrchestrationPayloadSnapshot>>(Json);
                var confirmed = root.TryGetProperty("requireConfirmation", out var flag) && flag.ValueKind == JsonValueKind.True;
                if (Serialize(step) != Serialize(action.Deliver) || Serialize(payloads) != Serialize(Snapshot(batch)) || confirmed != action.RequireConfirmation)
                    throw new FlowDurabilityException("The delivery intent does not match the pinned continuation; no effect was replayed.");
                if (row.State == "Succeeded" && root.TryGetProperty("responses", out var responses))
                {
                    var snapshots = responses.Deserialize<List<FlowOrchestrationPayloadSnapshot>>(Json)
                        ?? throw new FlowDurabilityException("Invalid completed delivery response snapshots.");
                    context.CaptureResponse(new IntegrationBatch(snapshots.Select(snapshot => snapshot.Restore()).ToArray()));
                }
                if (row.State != "Prepared" && row.State != "Succeeded"
                    && (worker is not null || !(confirmed && (row.State == "Unknown" || row.State == "InFlight"))))
                    throw new FlowDurabilityException("Delivery outcome is uncertain; automatic replay is blocked.");
            }
            return new DeliveryIntent(row.Id, row.State);
        }, true, cancellationToken);

    public Task DeliveryStateAsync(FlowExecutionContext context, string stage, string state, CancellationToken cancellationToken, int responseStart = 0)
        => DeliveryStateCoreAsync(context, stage, state, null, cancellationToken, responseStart);

    internal Task DeliveryStateForWorkerAsync(FlowExecutionContext context, string stage, string state, Guid incarnation, Guid assignment,
        CancellationToken cancellationToken, int responseStart = 0)
    {
        ValidateWorkerAssignment(context.FlowId, context.ExecutionId, incarnation);
        if (assignment == Guid.Empty) throw new ArgumentException("A nonempty worker assignment is required.", nameof(assignment));
        return DeliveryStateCoreAsync(context, stage, state, (incarnation, assignment), cancellationToken, responseStart);
    }

    private Task DeliveryStateCoreAsync(FlowExecutionContext context, string stage, string state,
        (Guid Incarnation, Guid Assignment)? worker, CancellationToken cancellationToken, int responseStart)
        => UseAsync(async session =>
        {
            var execution = await RequireOwnedExecutionAsync(session, context.FlowId, context.ExecutionId, cancellationToken).ConfigureAwait(false);
            EnsureWorkerWriteAllowed(execution, worker);
            var key = WorkspaceDocument.Identity(context.ExecutionId, stage);
            var row = await session.Db.Deliveries.SingleAsync(row => row.Key == key, cancellationToken).ConfigureAwait(false);
            if (worker is not null && (row.State, state) is not (("Prepared", "InFlight") or ("InFlight", "Succeeded") or ("InFlight", "Unknown")))
                throw new FlowDurabilityException("The worker delivery transition is invalid or its outcome requires independent reconciliation; no state was changed.");
            row.State = state;
            row.UpdatedUtcTicks = Now;
            if (state == "Succeeded")
            {
                var payload = System.Text.Json.Nodes.JsonNode.Parse(session.Decode(row.Payload, "delivery:" + key))
                    ?? throw new FlowDurabilityException("Invalid delivery intent payload.");
                payload["responses"] = JsonSerializer.SerializeToNode(Snapshot(new IntegrationBatch(context.CapturedResponses.Skip(responseStart).ToArray())), Json);
                row.Payload = session.Encode(payload.ToJsonString(), "delivery:" + key);
            }
            return true;
        }, true, cancellationToken);

    public Task<bool> IsBlockedAsync(string flowId, CancellationToken cancellationToken)
        => UseAsync(session => session.Db.Executions.AnyAsync(row => row.FlowKey == WorkspaceDocument.Identity(flowId)
            && (row.State == "Held" || row.State == "Running" || row.WorkerAssignment != null || row.WorkerIncarnation != null), cancellationToken), false, cancellationToken);

    internal Task<Guid> BeginAndAssignWorkerAsync(PipelineDefinition pipeline, FlowExecutionContext context, Guid incarnation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(context);
        ValidateWorkerAssignment(context.FlowId, context.ExecutionId, incarnation);
        var flowKey = WorkspaceDocument.Identity(context.FlowId);
        if (string.IsNullOrWhiteSpace(pipeline.Id) || pipeline.Id.Length > 256 || WorkspaceDocument.Identity(pipeline.Id) != flowKey)
            throw new FlowDurabilityException("The execution definition does not belong to the requested flow.");
        var assignment = Guid.NewGuid();
        return UseAsync(async session =>
        {
            var key = Key(context.ExecutionId);
            if (await session.Db.Executions.AnyAsync(row => row.Key == key, cancellationToken).ConfigureAwait(false))
                throw new FlowDurabilityException("The execution identity already exists; begin-and-assign is only valid for a new execution.");
            if (await session.Db.Executions.AnyAsync(row => row.FlowKey == flowKey
                && (row.State == "Held" || row.State == "Running" || row.WorkerAssignment != null || row.WorkerIncarnation != null), cancellationToken).ConfigureAwait(false))
                throw new FlowDurabilityException("This flow has an interrupted or active execution held in history. Inspect recovery state before fetching more input.");
            await EnsureMessageOwnershipAsync(session, context.FlowId, context.ExecutionId, cancellationToken).ConfigureAwait(false);
            if (await session.Db.Deliveries.AnyAsync(row => row.ExecutionKey == key, cancellationToken).ConfigureAwait(false)
                || await session.Db.Messages.AnyAsync(row => row.ExecutionKey == key, cancellationToken).ConfigureAwait(false))
                throw new FlowDurabilityException("The execution identity already has persisted work; inspect recovery state before starting a new execution.");
            session.Db.Executions.Add(new()
            {
                Key = key, ExecutionId = context.ExecutionId, FlowId = context.FlowId, FlowKey = flowKey,
                StartedUtcTicks = context.StartedAt.UtcTicks, Definition = session.Encode(Serialize(pipeline), "execution:" + key),
                State = "Running", UpdatedUtcTicks = Now, WorkerIncarnation = incarnation, WorkerAssignment = assignment
            });
            AddEvent(session, key, "execution", "Running", null);
            return assignment;
        }, true, cancellationToken, preserveCancellation: true);
    }

    internal Task<Guid> ResumeAndAssignWorkerAsync(FlowRetryState retry, bool replaySafeAvailable, Guid incarnation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(retry);
        ValidateWorkerAssignment(retry.FlowId, retry.ExecutionId, incarnation);
        if (string.IsNullOrWhiteSpace(retry.StageId) || retry.StageId == "source-outcome" || retry.PipelineSnapshot is null || retry.SourceCompletion is not null)
            throw new FlowDurabilityException("A saved processing continuation with its pinned definition is required; source outcome retries are not supported.");
        var assignment = Guid.NewGuid();
        return UseAsync(async session =>
        {
            var execution = await RequireOwnedExecutionAsync(session, retry.FlowId, retry.ExecutionId, cancellationToken).ConfigureAwait(false);
            EnsureWorkerWriteAllowed(execution, null);
            if (execution.State != "Retrying")
                throw new FlowDurabilityException("Only an unassigned retrying execution can be resumed; inspect its current state.");
            var flowKey = WorkspaceDocument.Identity(retry.FlowId);
            var retryKey = WorkspaceDocument.Identity(retry.FlowId, retry.ExecutionId, retry.StageId);
            var saved = await session.Db.Retries.SingleOrDefaultAsync(row => row.Key == retryKey, cancellationToken).ConfigureAwait(false);
            if (saved is null || saved.FlowKey != flowKey || saved.ExecutionKey != execution.Key
                || saved.NextAttemptUtcTicks != retry.NextAttemptAt.UtcTicks || saved.NotificationsExhausted
                || Serialize(JsonSerializer.Deserialize<FlowRetryState>(session.Decode(saved.Payload, WorkspaceDocumentKind.Retry + ":" + saved.Key), Json)) != Serialize(retry))
                throw new FlowDurabilityException("The processing continuation changed or no longer exists; no worker was assigned.");
            var definition = JsonSerializer.Deserialize<PipelineDefinition>(session.Decode(execution.Definition, "execution:" + execution.Key), Json);
            if (definition is null || WorkspaceDocument.Identity(retry.PipelineSnapshot.Id) != flowKey
                || Serialize(definition) != Serialize(retry.PipelineSnapshot) || execution.StartedUtcTicks != retry.ExecutionStartedAt.UtcTicks)
                throw new FlowDurabilityException("The continuation does not match the execution's pinned definition or start time; recovery is held.");
            if (await session.Db.Executions.AnyAsync(row => row.FlowKey == flowKey && row.Key != execution.Key
                && (row.State == "Held" || row.State == "Running" || row.WorkerAssignment != null || row.WorkerIncarnation != null), cancellationToken).ConfigureAwait(false))
                throw new FlowDurabilityException("Another execution for this flow is active or held; recovery is blocked.");
            await EnsureMessageOwnershipAsync(session, retry.FlowId, retry.ExecutionId, cancellationToken).ConfigureAwait(false);
            if (await session.Db.Deliveries.AnyAsync(row => row.ExecutionKey == execution.Key && (row.State == "Unknown" || row.State == "InFlight"), cancellationToken).ConfigureAwait(false))
                throw new FlowDurabilityException("This execution has an uncertain delivery; reconcile destination evidence before resuming.");
            if (await session.Db.Messages.AnyAsync(row => row.ExecutionKey == execution.Key && row.State == "Held", cancellationToken).ConfigureAwait(false))
                throw new FlowDurabilityException("This execution has held input; reconcile it before resuming.");
            ValidateStageResume(session, execution, retry, replaySafeAvailable);
            execution.State = "Running";
            execution.UpdatedUtcTicks = Now;
            execution.WorkerIncarnation = incarnation;
            execution.WorkerAssignment = assignment;
            AddEvent(session, execution.Key, "execution", "Running", null);
            return assignment;
        }, true, cancellationToken, preserveCancellation: true);
    }

    internal Task<Guid> AssignWorkerAsync(string flowId, string executionId, Guid incarnation, CancellationToken cancellationToken)
    {
        ValidateWorkerAssignment(flowId, executionId, incarnation);
        var assignment = Guid.NewGuid();
        return UseAsync(async session =>
        {
            var execution = await RequireOwnedExecutionAsync(session, flowId, executionId, cancellationToken).ConfigureAwait(false);
            if (execution.State != "Running" || execution.WorkerIncarnation is not null || execution.WorkerAssignment is not null)
                throw new FlowDurabilityException("The execution is not running or already has a worker assignment; inspect its persisted state.");
            execution.WorkerIncarnation = incarnation;
            execution.WorkerAssignment = assignment;
            return assignment;
        }, true, cancellationToken, preserveCancellation: true);
    }

    // Call only after the assigned worker has stopped and its host operations have drained.
    internal Task RevokeWorkerAssignmentAsync(string flowId, string executionId, Guid incarnation, Guid assignment, CancellationToken cancellationToken)
    {
        ValidateWorkerAssignment(flowId, executionId, incarnation);
        if (assignment == Guid.Empty) throw new ArgumentException("A nonempty worker assignment is required.", nameof(assignment));
        return UseAsync(async session =>
        {
            var execution = await RequireOwnedExecutionAsync(session, flowId, executionId, cancellationToken).ConfigureAwait(false);
            if (execution.WorkerIncarnation != incarnation || execution.WorkerAssignment != assignment)
                throw new FlowDurabilityException("The worker assignment no longer matches; no ownership was released.");
            execution.WorkerIncarnation = null;
            execution.WorkerAssignment = null;
            return true;
        }, true, cancellationToken, preserveCancellation: true);
    }

    // The supervisor calls this only after confirmed worker exit and session drainage.
    internal Task ReconcileStoppedWorkerAsync(string flowId, string executionId, Guid incarnation, Guid assignment, CancellationToken cancellationToken)
    {
        ValidateWorkerAssignment(flowId, executionId, incarnation);
        if (assignment == Guid.Empty) throw new ArgumentException("A nonempty worker assignment is required.", nameof(assignment));
        return UseAsync(async session =>
        {
            var execution = await RequireOwnedExecutionAsync(session, flowId, executionId, cancellationToken).ConfigureAwait(false);
            if (execution.WorkerIncarnation != incarnation || execution.WorkerAssignment != assignment)
                throw new FlowDurabilityException("The worker assignment no longer matches; no ownership was released.");
            await EnsureMessageOwnershipAsync(session, flowId, executionId, cancellationToken).ConfigureAwait(false);
            var uncertain = await session.Db.Deliveries.AnyAsync(row => row.ExecutionKey == execution.Key && (row.State == "InFlight" || row.State == "Unknown"), cancellationToken).ConfigureAwait(false);
            var claimed = await session.Db.Messages.AnyAsync(row => row.ExecutionKey == execution.Key && row.State == "Claimed", cancellationToken).ConfigureAwait(false);
            if (execution.State == "Running" || uncertain || claimed)
                await RecoverExecutionCoreAsync(session, execution, cancellationToken).ConfigureAwait(false);
            execution.WorkerIncarnation = null;
            execution.WorkerAssignment = null;
            return true;
        }, true, cancellationToken);
    }

    private static void ValidateWorkerAssignment(string flowId, string executionId, Guid incarnation)
    {
        if (string.IsNullOrWhiteSpace(flowId) || flowId.Length > 256) throw new ArgumentException("A flow ID of at most 256 characters is required.", nameof(flowId));
        if (string.IsNullOrWhiteSpace(executionId) || executionId.Length > 256) throw new ArgumentException("An execution ID of at most 256 characters is required.", nameof(executionId));
        if (incarnation == Guid.Empty) throw new ArgumentException("A nonempty host incarnation is required.", nameof(incarnation));
    }

    Task IWorkerExecutionJournal.VerifyRunningExecutionAsync(string flowId, string executionId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(flowId) || flowId.Length > 256) throw new ArgumentException("A flow ID of at most 256 characters is required.", nameof(flowId));
        if (string.IsNullOrWhiteSpace(executionId) || executionId.Length > 256) throw new ArgumentException("An execution ID of at most 256 characters is required.", nameof(executionId));
        cancellationToken.ThrowIfCancellationRequested();
        return UseAsync(async session =>
        {
            var key = Key(executionId);
            var execution = await session.Db.Executions.AsNoTracking().SingleOrDefaultAsync(row => row.Key == key, cancellationToken).ConfigureAwait(false);
            if (execution is null || execution.FlowKey != WorkspaceDocument.Identity(flowId) || execution.State != "Running")
                throw new FlowDurabilityException("A running execution belonging to the assigned flow is required; the worker session was not assigned.");
            EnsureWorkerWriteAllowed(execution, null);
            return true;
        }, false, cancellationToken, preserveCancellation: true);
    }

    public Task<IReadOnlyList<string>> PendingChannelsAsync(CancellationToken cancellationToken)
        => UseAsync<IReadOnlyList<string>>(async session => await session.Db.Messages.Where(row => row.State == "Pending")
            .Select(row => row.ChannelKey).Distinct().ToArrayAsync(cancellationToken).ConfigureAwait(false), false, cancellationToken);

    public Task<bool> IsDeliveryHeldAsync(string executionId, CancellationToken cancellationToken)
        => UseAsync(async session =>
        {
            var rows = await session.Db.Deliveries.Where(row => row.ExecutionKey == Key(executionId)
                && (row.State == "Unknown" || row.State == "InFlight")).ToArrayAsync(cancellationToken).ConfigureAwait(false);
            var retries = store.GetState().PendingRetries;
            if (rows.Any(row => !EligibleForConfirmation(session, row, retries, null))) return true;
            var execution = await session.Db.Executions.FindAsync([Key(executionId)], cancellationToken).ConfigureAwait(false);
            var cursor = execution is null ? null : ReadCursor(session, execution);
            return cursor is { State: "Started", ReplaySafe: false } && !cursor.Stage.Contains(":deliver:", StringComparison.Ordinal);

        }, false, cancellationToken);

    private static bool EligibleForConfirmation(OperationalSession session, DeliveryRecord row, IReadOnlyList<FlowRetryState> retries, PipelineDefinition? pipeline)
    {
        var retry = retries.SingleOrDefault(item => Key(item.ExecutionId) == row.ExecutionKey && item.StageId == row.Stage);
        if (retry?.PipelineSnapshot is not { } pinned || (pipeline is not null && Serialize(pinned) != Serialize(pipeline))) return false;
        var parts = row.Stage.Split(':');
        if (parts.Length != 4 || parts[0] != "delivery" || parts[2] != "deliver"
            || !int.TryParse(parts[1], out var route) || !int.TryParse(parts[3], out var index)
            || route < 0 || route >= pinned.Deliveries.Count || index < 0 || index >= pinned.Deliveries[route].Delivers.Count) return false;
        var action = pinned.Deliveries[route].Delivers[index];
        if (!action.RequireConfirmation) return false;
        using var payload = JsonDocument.Parse(session.Decode(row.Payload, "delivery:" + row.Key));
        return payload.RootElement.TryGetProperty("requireConfirmation", out var flag) && flag.ValueKind == JsonValueKind.True
            && payload.RootElement.TryGetProperty("step", out var step)
            && Serialize(step.Deserialize<ModuleStepDefinition>(Json)) == Serialize(action.Deliver);
    }

    // The supervisor must fence host operations and confirm worker termination before invoking this method.
    internal Task RecoverInterruptedExecutionAsync(string flowId, string executionId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(flowId)) throw new ArgumentException("A flow ID is required.", nameof(flowId));
        if (string.IsNullOrWhiteSpace(executionId)) throw new ArgumentException("An execution ID is required.", nameof(executionId));
        return UseAsync(async session =>
        {
            var key = Key(executionId);
            var execution = await session.Db.Executions.SingleOrDefaultAsync(row => row.Key == key, cancellationToken).ConfigureAwait(false)
                ?? throw new KeyNotFoundException("Interrupted execution was not found.");
            if (execution.FlowKey != WorkspaceDocument.Identity(flowId))
                throw new FlowDurabilityException("Interrupted execution does not belong to the specified flow; nothing was recovered.");
            if (execution.State != "Running")
                throw new FlowDurabilityException("Only a running interrupted execution can be recovered; inspect its current state.");
            EnsureWorkerWriteAllowed(execution, null);
            await EnsureMessageOwnershipAsync(session, flowId, executionId, cancellationToken).ConfigureAwait(false);
            await RecoverExecutionCoreAsync(session, execution, cancellationToken).ConfigureAwait(false);
            return true;
        }, true, cancellationToken);
    }

    private async Task RecoverExecutionCoreAsync(OperationalSession session, ExecutionRecord execution, CancellationToken cancellationToken)
    {
        var key = execution.Key;
        var deliveries = await session.Db.Deliveries.Where(row => row.ExecutionKey == key && (row.State == "Unknown" || row.State == "InFlight"))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var hasRetry = await session.Db.Retries.AnyAsync(row => row.ExecutionKey == key, cancellationToken).ConfigureAwait(false);
        execution.State = deliveries.Count == 0 && hasRetry ? "Retrying" : "Held";
        execution.UpdatedUtcTicks = Now;
        AddEvent(session, key, "recovery", execution.State, "Interrupted execution retained. Uncertain effects are not replayed automatically.");
        foreach (var delivery in deliveries.Where(row => row.State == "InFlight")) delivery.State = "Unknown";
        foreach (var message in await session.Db.Messages.Where(row => row.ExecutionKey == key && row.State == "Claimed")
            .ToListAsync(cancellationToken).ConfigureAwait(false)) message.State = "Held";
    }

    public Task<IReadOnlyList<(string FlowId, string ExecutionId)>> RecoverAsync(CancellationToken cancellationToken)
        => UseAsync<IReadOnlyList<(string FlowId, string ExecutionId)>>(async session =>
        {
            var assignments = await session.Db.Executions.AsNoTracking()
                .Where(row => row.WorkerAssignment != null || row.WorkerIncarnation != null)
                .Select(row => new { row.FlowId, row.ExecutionId }).ToArrayAsync(cancellationToken).ConfigureAwait(false);
            foreach (var row in await session.Db.Executions.Where(row => row.State == "Running" && row.WorkerAssignment == null && row.WorkerIncarnation == null).ToListAsync(cancellationToken).ConfigureAwait(false))
            {
                var uncertain = await session.Db.Deliveries.AnyAsync(delivery => delivery.ExecutionKey == row.Key
                    && (delivery.State == "Unknown" || delivery.State == "InFlight"), cancellationToken).ConfigureAwait(false);
                row.State = !uncertain && await session.Db.Retries.AnyAsync(retry => retry.ExecutionKey == row.Key, cancellationToken).ConfigureAwait(false) ? "Retrying" : "Held";
                row.UpdatedUtcTicks = Now;
                AddEvent(session, row.Key, "recovery", row.State, "Interrupted execution retained. Uncertain effects are not replayed automatically.");
            }
            foreach (var row in await session.Db.Deliveries.Where(row => row.State == "InFlight"
                && !session.Db.Executions.Any(execution => execution.Key == row.ExecutionKey && (execution.WorkerAssignment != null || execution.WorkerIncarnation != null)))
                .ToListAsync(cancellationToken).ConfigureAwait(false)) row.State = "Unknown";
            foreach (var row in await session.Db.Messages.Where(row => row.State == "Claimed"
                && !session.Db.Executions.Any(execution => execution.Key == row.ExecutionKey && (execution.WorkerAssignment != null || execution.WorkerIncarnation != null)))
                .ToListAsync(cancellationToken).ConfigureAwait(false)) row.State = "Held";
            return assignments.Select(row => (row.FlowId, row.ExecutionId)).ToArray();
        }, true, cancellationToken);

    public Task<IReadOnlyList<ExecutionRecord>> ListAsync(string? flowId, int take, CancellationToken cancellationToken)
        => UseAsync<IReadOnlyList<ExecutionRecord>>(async session =>
        {
            var query = session.Db.Executions.AsNoTracking();
            if (!string.IsNullOrWhiteSpace(flowId)) query = query.Where(row => row.FlowKey == WorkspaceDocument.Identity(flowId));
            return await query.OrderByDescending(row => row.StartedUtcTicks).Take(take).ToArrayAsync(cancellationToken).ConfigureAwait(false);
        }, false, cancellationToken);

    public Task<object> DetailAsync(string executionId, CancellationToken cancellationToken)
        => UseAsync<object>(async session =>
        {
            var key = Key(executionId);
            var execution = await session.Db.Executions.SingleOrDefaultAsync(row => row.Key == key, cancellationToken).ConfigureAwait(false)
                ?? throw new KeyNotFoundException("Execution not found.");
            var events = await session.Db.ExecutionEvents.Where(row => row.ExecutionKey == key).OrderBy(row => row.CreatedUtcTicks).Take(1000).ToArrayAsync(cancellationToken).ConfigureAwait(false);
            var messages = await session.Db.Messages.Where(row => row.ExecutionKey == key).OrderBy(row => row.CreatedUtcTicks).Take(1000).ToArrayAsync(cancellationToken).ConfigureAwait(false);
            var deliveries = await session.Db.Deliveries.Where(row => row.ExecutionKey == key).Take(1000).ToArrayAsync(cancellationToken).ConfigureAwait(false);
            return new
            {
                execution = Summary(execution),
                events = events.Select(row => new { row.Id, row.Stage, row.State, row.CreatedUtcTicks, detail = JsonSerializer.Deserialize<string?>(session.Decode(row.Detail, "event:" + row.Id.ToString("N")), Json) }),
                messages = messages.Select(row => new { row.Id, row.Channel, row.State, row.ExecutionId, row.CreatedUtcTicks }),
                deliveries = deliveries.Select(row => new { row.Id, row.Stage, row.State, row.UpdatedUtcTicks })
            };
        }, false, cancellationToken);

    /// <summary>A run in the shape the assistant reads: states, stage names and event text. Message content is never loaded.</summary>
    public Task<Service.Models.AssistRunSource> RunForAssistAsync(string executionId, CancellationToken cancellationToken)
        => UseAsync(async session =>
        {
            var key = Key(executionId);
            var execution = await session.Db.Executions.AsNoTracking().SingleOrDefaultAsync(row => row.Key == key, cancellationToken).ConfigureAwait(false)
                ?? throw new KeyNotFoundException("Execution not found.");
            var events = await session.Db.ExecutionEvents.AsNoTracking().Where(row => row.ExecutionKey == key).OrderBy(row => row.CreatedUtcTicks).Take(1000).ToArrayAsync(cancellationToken).ConfigureAwait(false);
            var deliveries = await session.Db.Deliveries.AsNoTracking().Where(row => row.ExecutionKey == key).Take(1000).ToArrayAsync(cancellationToken).ConfigureAwait(false);
            return new Service.Models.AssistRunSource(execution.ExecutionId, execution.FlowId, new Service.Models.AssistRunInput(execution.State,
                [.. events.Select(row => new Service.Models.AssistRunEventInput(row.Stage, row.State, JsonSerializer.Deserialize<string?>(session.Decode(row.Detail, "event:" + row.Id.ToString("N")), Json)))],
                [.. deliveries.Select(row => new Service.Models.AssistRunDeliveryInput(row.Stage, row.State))]));
        }, false, cancellationToken);

    /// <summary>The most recent failed, held or retrying runs with only their trouble events (not the routine ones) and delivery states. Message content is never loaded.</summary>
    public Task<(IReadOnlyList<Service.Models.AssistFailureRun> Runs, int Total)> FailuresForAssistAsync(int take, CancellationToken cancellationToken)
        => UseAsync<(IReadOnlyList<Service.Models.AssistFailureRun>, int)>(async session =>
        {
            var problem = session.Db.Executions.AsNoTracking().Where(row => row.State == "Failed" || row.State == "Held" || row.State == "Retrying");
            var total = await problem.CountAsync(cancellationToken).ConfigureAwait(false);
            var executions = await problem.OrderByDescending(row => row.StartedUtcTicks).Take(take).ToArrayAsync(cancellationToken).ConfigureAwait(false);
            var keys = executions.Select(row => row.Key).ToArray();
            var events = await session.Db.ExecutionEvents.AsNoTracking()
                .Where(row => keys.Contains(row.ExecutionKey) && row.State != "Started" && row.State != "Succeeded" && row.State != "Completed")
                .OrderBy(row => row.CreatedUtcTicks).ToArrayAsync(cancellationToken).ConfigureAwait(false);
            var deliveries = await session.Db.Deliveries.AsNoTracking().Where(row => keys.Contains(row.ExecutionKey)).ToArrayAsync(cancellationToken).ConfigureAwait(false);
            var runs = executions.Select(execution => new Service.Models.AssistFailureRun(
                new(execution.ExecutionId, execution.FlowId, new Service.Models.AssistRunInput(execution.State,
                    [.. events.Where(row => row.ExecutionKey == execution.Key).Select(row => new Service.Models.AssistRunEventInput(row.Stage, row.State,
                        JsonSerializer.Deserialize<string?>(session.Decode(row.Detail, "event:" + row.Id.ToString("N")), Json)))],
                    [.. deliveries.Where(row => row.ExecutionKey == execution.Key).Select(row => new Service.Models.AssistRunDeliveryInput(row.Stage, row.State))])),
                execution.StartedUtcTicks)).ToArray();
            return (runs, total);
        }, false, cancellationToken);

    public static object Summary(ExecutionRecord row) => new { id = row.ExecutionId, row.FlowId, row.State, row.StartedUtcTicks, row.UpdatedUtcTicks };

    public Task<string> ReadMessageAsync(Guid id, CancellationToken cancellationToken)
        => UseAsync(async session =>
        {
            var row = await session.Db.Messages.SingleOrDefaultAsync(row => row.Id == id, cancellationToken).ConfigureAwait(false)
                ?? throw new KeyNotFoundException("Message not found or expired.");
            return session.Decode(row.Payload, MessageIdentity(id));
        }, false, cancellationToken);

    public Task<object> MessagesAsync(int take, CancellationToken cancellationToken)
        => UseAsync<object>(async session =>
        {
            var rows = await session.Db.Messages.OrderByDescending(row => row.State == "Pending" || row.State == "Claimed" || row.State == "Held")
                .ThenByDescending(row => row.CreatedUtcTicks).Take(take).ToArrayAsync(cancellationToken).ConfigureAwait(false);
            return rows.Select(row => new { row.Id, row.Channel, row.State, row.ExecutionId, row.CreatedUtcTicks }).ToArray();
        }, false, cancellationToken);

    public Task ConfirmDeliveredAsync(string executionId, Guid deliveryId, string evidence, CancellationToken cancellationToken)
        => UseAsync(async session =>
        {
            if (string.IsNullOrWhiteSpace(evidence) || evidence.Trim().Length is < 10 or > 4096)
                throw new ArgumentException("Supply 10-4096 characters of independently verified destination evidence.");
            var key = Key(executionId);
            var delivery = await session.Db.Deliveries.SingleOrDefaultAsync(row => row.Id == deliveryId && row.ExecutionKey == key, cancellationToken).ConfigureAwait(false)
                ?? throw new KeyNotFoundException("Delivery not found.");
            if (delivery.State != "Unknown") throw new FlowDurabilityException("Refresh history: only an Unknown delivery can be reconciled, never an active or already confirmed effect.");
            using var payload = JsonDocument.Parse(session.Decode(delivery.Payload, "delivery:" + delivery.Key));
            var step = payload.RootElement.GetProperty("step").Deserialize<ModuleStepDefinition>(Json)
                ?? throw new FlowDurabilityException("Invalid persisted delivery intent.");
            if (step.Settings.TryGetValue("expectsResponse", out var expectsResponse) && bool.TryParse(expectsResponse, out var expects) && expects)
                throw new FlowDurabilityException("Request-response deliveries require verified response data; this one-way confirmation cannot safely resume them.");
            var execution = await session.Db.Executions.SingleAsync(row => row.Key == key, cancellationToken).ConfigureAwait(false);
            EnsureWorkerWriteAllowed(execution, null);
            var retryKey = WorkspaceDocument.Identity(execution.FlowId, executionId, delivery.Stage);
            if (!await session.Db.Retries.AnyAsync(row => row.Key == retryKey, cancellationToken).ConfigureAwait(false))
                throw new FlowDurabilityException("No saved continuation exists for this delivery. This execution cannot safely resume through delivery confirmation.");
            delivery.State = "Succeeded";
            delivery.UpdatedUtcTicks = Now;
            execution.State = "Retrying";
            execution.UpdatedUtcTicks = Now;
            AddEvent(session, key, delivery.Stage, "Reconciled", evidence.Trim());
            return true;
        }, true, cancellationToken);

    public Task CloseHeldAsync(string executionId, string evidence, CancellationToken cancellationToken)
        => UseAsync(async session =>
        {
            if (string.IsNullOrWhiteSpace(evidence) || evidence.Trim().Length is < 10 or > 4096)
                throw new ArgumentException("Supply 10-4096 characters documenting independent review and the decision to abandon held input without replay.");
            var key = Key(executionId);
            var execution = await session.Db.Executions.SingleOrDefaultAsync(row => row.Key == key, cancellationToken).ConfigureAwait(false)
                ?? throw new KeyNotFoundException("Execution not found.");
            EnsureWorkerWriteAllowed(execution, null);
            if (execution.State != "Held") throw new FlowDurabilityException("Refresh history: only a held execution can be closed without replay.");
            if (await session.Db.Retries.AnyAsync(row => row.ExecutionKey == key, cancellationToken).ConfigureAwait(false)
                || await session.Db.Checkpoints.AnyAsync(row => row.FlowKey == execution.FlowKey, cancellationToken).ConfigureAwait(false))
                throw new FlowDurabilityException("Resolve the existing retry/checkpoint recovery first. This action cannot discard a saved runtime continuation.");
            foreach (var message in await session.Db.Messages.Where(row => row.ExecutionKey == key && (row.State == "Claimed" || row.State == "Held"))
                .ToArrayAsync(cancellationToken).ConfigureAwait(false))
            {
                message.State = "Abandoned";
                message.UpdatedUtcTicks = Now;
            }
            execution.State = "Closed";
            execution.UpdatedUtcTicks = Now;
            AddEvent(session, key, "recovery", "Closed", evidence.Trim());
            return true;
        }, true, cancellationToken);

    public Task<int> PurgeAsync(CancellationToken cancellationToken)
        => UseAsync(async session =>
        {
            var cutoff = timeProvider.GetUtcNow().AddDays(-options.Value.RetentionDays).UtcTicks;
            var old = await session.Db.Executions.Where(row => (row.State == "Completed" || row.State == "Failed" || row.State == "Closed") && row.UpdatedUtcTicks < cutoff
                && row.WorkerAssignment == null && row.WorkerIncarnation == null
                && !session.Db.Retries.Any(retry => retry.ExecutionKey == row.Key)
                && !session.Db.Checkpoints.Any(checkpoint => checkpoint.FlowKey == row.FlowKey)
                && !session.Db.Messages.Any(message => message.ExecutionKey == row.Key && (message.State == "Pending" || message.State == "Claimed" || message.State == "Held"))
                && !session.Db.Deliveries.Any(delivery => delivery.ExecutionKey == row.Key && delivery.State != "Succeeded"))
                .OrderBy(row => row.UpdatedUtcTicks).Take(100).ToArrayAsync(cancellationToken).ConfigureAwait(false);
            foreach (var execution in old)
            {
                var messages = await session.Db.Messages.Where(row => row.ExecutionKey == execution.Key && !row.RetainForConfirmation).ToArrayAsync(cancellationToken).ConfigureAwait(false);
                session.Db.Messages.RemoveRange(messages);
                session.Db.Executions.Remove(execution);
            }
            return session.Db.ChangeTracker.Entries<ExecutionRecord>().Count(entry => entry.State == EntityState.Deleted);
        }, true, cancellationToken);
}
