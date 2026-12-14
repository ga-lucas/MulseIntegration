using System.Security.Cryptography;
using System.Text.Json;
using Service.Models;

namespace Service.Execution;

public sealed partial class FlowRuntime
{
    private async Task<FlowExecutionResult> QuarantineRoutingAsync(PipelineDefinition pipeline, FlowExecutionContext context,
        IntegrationBatch batch, IReadOnlyList<int> unmatched, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var id = "routing-" + context.ExecutionId;
        var parent = context.PendingCheckpointCompletion;
        var checkpoint = new FlowOrchestrationCheckpoint
        {
            FlowId = pipeline.Id, InstanceId = id, CorrelationKey = id, Bookmark = "routing-quarantine", UpdatedAt = now,
            Payloads = SnapshotBatch(batch), SourceReceipts = context.SourceReceipts.ToList(),
            RoutingQuarantine = new()
            {
                ExecutionId = context.ExecutionId, StartedAt = context.StartedAt, CreatedAt = now,
                UnmatchedCount = unmatched.Count, UnmatchedPayloadIndices = unmatched.ToList(), PayloadCount = batch.Count, OriginalDefinition = pipeline,
                ParentCheckpointFlowId = parent?.FlowId, ParentCheckpointKey = parent?.CorrelationKey
            }
        };
        await SaveQuarantineAsync(checkpoint, cancellationToken).ConfigureAwait(false);
        logger.LogWarning("Flow {FlowId} execution {ExecutionId} quarantined all {PayloadCount} messages because {UnmatchedCount} have no route. No outer delivery was invoked.",
            pipeline.Id, context.ExecutionId, batch.Count, unmatched.Count);
        return new(pipeline.Id, context.StartedAt, now, batch.Count, [], FlowExecutionOutcome.Suspended,
            $"Routing quarantine '{id}': {unmatched.Count} unmatched message(s); the entire {batch.Count}-message batch is retained before outer delivery. Inspect and explicitly release or discard it. Sources/augments may already have performed effects; source retention is not guaranteed.");
    }

    private async Task SaveQuarantineAsync(FlowOrchestrationCheckpoint checkpoint, CancellationToken cancellationToken)
    {
        try { await orchestrationStateStore.UpsertAsync(checkpoint, cancellationToken).ConfigureAwait(false); }
        catch (Exception exception) when (exception is not (OperationCanceledException or FlowDurabilityException))
        {
            throw new FlowDurabilityException("Routing quarantine state could not be committed. Processing is held; inspect persisted state, source acknowledgements and external effects before recovery.", exception);
        }
    }

    private async Task<FlowOrchestrationCheckpoint> GetQuarantineAsync(string flowId, string id, CancellationToken cancellationToken)
    {
        var checkpoint = await orchestrationStateStore.GetAsync(flowId, id, cancellationToken).ConfigureAwait(false);
        return checkpoint?.RoutingQuarantine is not null ? checkpoint : throw new KeyNotFoundException("Routing quarantine was not found.");
    }

    private static string DefinitionHash(PipelineDefinition pipeline)
        => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(pipeline)));

    private static RoutingQuarantinePreview PreviewQuarantine(FlowOrchestrationCheckpoint checkpoint, PipelineDefinition pipeline, CancellationToken cancellationToken)
    {
        var conditions = DeliveryRouting.ReadConditions(pipeline);
        DeliveryRouting.Validate(pipeline.Routing, conditions);
        var counts = new int[pipeline.Deliveries.Count];
        var unmatched = 0;
        foreach (var payload in checkpoint.Payloads)
        {
            var matches = DeliveryRouting.Select(payload.Restore(), conditions, pipeline.Routing, pipeline.Id, cancellationToken);
            if (matches.Count == 0) unmatched++;
            foreach (var route in matches) counts[route]++;
        }
        return new(checkpoint.RoutingQuarantine!.Version, DefinitionHash(pipeline), counts, unmatched);
    }

    public async Task<RoutingQuarantinePreview> PreviewRoutingQuarantineAsync(string flowId, string id, CancellationToken cancellationToken)
    {
        var checkpoint = await GetQuarantineAsync(flowId, id, cancellationToken).ConfigureAwait(false);
        if (checkpoint.RoutingQuarantine!.State != "Pending") throw new InvalidOperationException("Only pending quarantine can be previewed for release.");
        var pipeline = configValueResolver.Resolve(flowDefinitionService.GetById(flowId));
        return PreviewQuarantine(checkpoint, pipeline, cancellationToken);
    }

    public async Task<FlowExecutionResult> ResolveRoutingQuarantineAsync(string flowId, string id, RoutingQuarantineAction action, bool discard, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (action.Confirmation != (discard ? "DISCARD" : "RELEASE") || string.IsNullOrWhiteSpace(action.Evidence) || action.Evidence.Trim().Length is < 10 or > 4096)
            throw new ArgumentException("Type the exact action and provide 10-4096 characters of recovery evidence. Discard abandons the entire held batch, never replays deliveries, and reports failure to sources.");
        var gate = _flowLocks.GetOrAdd(flowId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var checkpoint = await GetQuarantineAsync(flowId, id, cancellationToken).ConfigureAwait(false);
            var state = checkpoint.RoutingQuarantine!;
            if (state.Version != action.Version) throw new InvalidOperationException("Quarantine changed since inspection. Reload it before acting.");
            if (state.State != "Pending" && !(discard && state.State is "Releasing" or "Discarding"))
                throw new InvalidOperationException("Quarantine is no longer pending. A release cannot be replayed; inspect saved retries/history before recovery.");
            if ((await flowRetryStateStore.GetAllAsync(cancellationToken).ConfigureAwait(false)).Any(retry => retry.FlowId.Equals(flowId, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Saved retries/source acknowledgements must finish or be reconciled before quarantine can be resolved.");
            var pipeline = discard ? state.OriginalDefinition ?? throw new InvalidOperationException("Quarantine has no original definition.") : GetConfiguredFlow(flowId);
            using var moduleUsage = discard ? null : moduleCatalog.PinFlowModules(pipeline);
            await ValidateConfirmationAsync(pipeline, cancellationToken).ConfigureAwait(false);
            if (journal is not null) await journal.EnsureNoUncertainDeliveriesAsync(state.ExecutionId, cancellationToken).ConfigureAwait(false);
            if (!discard)
            {
                var preview = PreviewQuarantine(checkpoint, pipeline, cancellationToken);
                if (action.DefinitionHash != preview.DefinitionHash) throw new InvalidOperationException("The resolved flow changed. Preview the current enabled flow again before release.");
                if (preview.UnmatchedCount > 0) throw new InvalidOperationException("Release requires a route for every held message, even when the current unmatched policy is Skip. Repair routing or explicitly discard.");
            }
            var context = new FlowExecutionContext(flowId, state.ExecutionId, state.StartedAt);
            foreach (var receipt in checkpoint.SourceReceipts) context.RegisterSourceReceipt(receipt);
            context.MarkCheckpointForCompletion(flowId, id);
            // Commit the one-way transition before any external effect. A crash must never offer another release.
            await SaveQuarantineAsync(CopyQuarantine(checkpoint, state with
            {
                State = discard ? "Discarding" : "Releasing", Version = Guid.NewGuid().ToString("N"),
                Evidence = action.Evidence.Trim(), ReleaseDefinition = discard ? null : pipeline,
                ReleaseDefinitionHash = discard ? state.ReleaseDefinitionHash : DefinitionHash(pipeline),
                ReleaseEvidence = discard ? state.ReleaseEvidence : action.Evidence.Trim()
            }), cancellationToken).ConfigureAwait(false);
            logger.LogWarning("Routing quarantine {QuarantineId} for flow {FlowId} explicitly transitioning to {Action}.", id, flowId, discard ? "Discarding" : "Releasing");
            try
            {
                if (discard)
                    return await TrackExecutionAsync(pipeline, context, async () =>
                    {
                        if (context.SourceReceipts.Count > 0)
                            return await CompleteSourcesAsync(pipeline, context, new FlowSourceCompletion
                            {
                                Outcome = new(false, "Routing quarantine deliberately discarded by operator."), PayloadCount = state.PayloadCount,
                                CheckpointFlowId = flowId, CheckpointCorrelationKey = id
                            }, 0, 0, cancellationToken).ConfigureAwait(false);
                        await CompleteCheckpointAsync(flowId, id, cancellationToken).ConfigureAwait(false);
                        return new(flowId, state.StartedAt, timeProvider.GetUtcNow(), state.PayloadCount, [], FlowExecutionOutcome.Completed, "Routing quarantine deliberately discarded; no additional delivery was invoked. Earlier effects were not undone.");
                    }, cancellationToken).ConfigureAwait(false);
                return await RunWithSourceOutcomesAsync(pipeline, context, () => RunDeliveryLoopAsync(pipeline, context, state.StartedAt,
                    RestoreBatch(checkpoint.Payloads), 0, null, 0, null, null, 0, [], new(StringComparer.OrdinalIgnoreCase), cancellationToken), cancellationToken).ConfigureAwait(false);
            }
            catch (FlowRetryScheduledSignal signal) { return signal.Result; }
        }
        finally { gate.Release(); }
    }

    private FlowOrchestrationCheckpoint CopyQuarantine(FlowOrchestrationCheckpoint checkpoint, FlowRoutingQuarantineState state, bool clear = false)
        => new()
        {
            FlowId = checkpoint.FlowId, InstanceId = checkpoint.InstanceId, CorrelationKey = checkpoint.CorrelationKey,
            Bookmark = "routing-quarantine", UpdatedAt = timeProvider.GetUtcNow(), RoutingQuarantine = state,
            Payloads = clear ? [] : checkpoint.Payloads, SourceReceipts = clear ? [] : checkpoint.SourceReceipts
        };

    private async Task CompleteCheckpointAsync(string flowId, string key, CancellationToken cancellationToken)
    {
        var checkpoint = await orchestrationStateStore.GetAsync(flowId, key, cancellationToken).ConfigureAwait(false);
        if (checkpoint?.RoutingQuarantine is not { } state)
        {
            await orchestrationStateStore.DeleteAsync(flowId, key, cancellationToken).ConfigureAwait(false);
            return;
        }
        if (state.State is "Released" or "Discarded") return;
        if (state.State is not ("Releasing" or "Discarding")) throw new FlowDurabilityException("Quarantine cannot be completed in its current state.");
        if (state.ParentCheckpointFlowId is { } parentFlow && state.ParentCheckpointKey is { } parentKey)
            await orchestrationStateStore.DeleteAsync(parentFlow, parentKey, cancellationToken).ConfigureAwait(false);
        await SaveQuarantineAsync(CopyQuarantine(checkpoint, state with
        {
            State = state.State == "Discarding" ? "Discarded" : "Released", ResolvedAt = timeProvider.GetUtcNow(),
            Version = Guid.NewGuid().ToString("N"), OriginalDefinition = null, ReleaseDefinition = null, UnmatchedPayloadIndices = []
        }, clear: true), cancellationToken).ConfigureAwait(false);
    }
}
