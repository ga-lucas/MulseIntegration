using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using Mulse.Modules;

namespace Service.Execution;

/// <summary>
/// Executes configured flows as a sequence of named, independently retryable "stages":
/// <c>fetch:{fetchNodeId}</c> for every fetch node and <c>parse:{parseNodeId}</c> for every parse node in the flow's
/// source graph (run together in one topological order of <see cref="FetchNodeDefinition.InputParseIds"/> and
/// <see cref="ParseNodeDefinition.FetchNodeIds"/>), then <c>augment:{index}</c> over the merged parsed batch, then
/// per delivery route <c>delivery:{route}:render</c> (the route's single, shared render step) followed by one
/// <c>delivery:{route}:deliver:{deliverIndex}</c> stage per deliver action of that route. Each stage's effective
/// <see cref="RetryPolicyDefinition"/> (step override, falling back to the flow-level default, falling back to a
/// single attempt) governs what happens when that stage throws: if another attempt is allowed, the stage's input
/// batch (plus, for source-graph stages, the already resolved per-fetch-node raw batches and per-parse-node parsed
/// batches, and for delivery stages the shared post-augment batch) is snapshotted to persistent storage via
/// <see cref="IFlowRetryStateStore"/> and execution returns immediately with a
/// <see cref="FlowExecutionOutcome.Retrying"/> result; a separate background driver is responsible for waiting
/// out the delay and calling <see cref="ResumeRetryAsync"/>. Recovery requires a saved continuation; it is not
/// universal replay. Database-backed deliveries also persist intent and hold uncertain effects for reconciliation.
/// </summary>
public sealed partial class FlowRuntime(
    IFlowDefinitionService flowDefinitionService,
    IModuleCatalog moduleCatalog,
    IFlowOrchestrationStateStore orchestrationStateStore,
    IFlowRetryStateStore flowRetryStateStore,
    IConfigValueResolver configValueResolver,
    TimeProvider timeProvider,
    ILogger<FlowRuntime> logger,
    FlowJournal? journal = null) : IFlowRuntime
{
    private const string ConditionJsonSetting = "conditionJson";
    private const string ExpectsResponseSetting = "expectsResponse";
    private const string SourceIdMetadataKey = "sourceId";
    private const string FetchStagePrefix = "fetch:";
    private const string ParseStagePrefix = "parse:";
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _flowLocks = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<PipelineDefinition> GetConfiguredFlows()
    {
        return flowDefinitionService.GetAll();
    }

    public async Task<FlowExecutionResult> ExecuteAsync(string flowId, CancellationToken cancellationToken)
    {
        var pipeline = GetConfiguredFlow(flowId);
        var gate = _flowLocks.GetOrAdd(pipeline.Id, static _ => new SemaphoreSlim(1, 1));

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            pipeline = GetConfiguredFlow(flowId);
            if (journal is not null && await journal.IsBlockedAsync(pipeline.Id, cancellationToken).ConfigureAwait(false))
                throw new FlowDurabilityException("This flow has an interrupted or active execution held in history. Inspect recovery state before fetching more input.");
            using var moduleUsage = moduleCatalog.PinFlowModules(pipeline);
            await ValidateConfirmationAsync(pipeline, cancellationToken).ConfigureAwait(false);
            var pendingSourceWork = (await flowRetryStateStore.GetAllAsync(cancellationToken).ConfigureAwait(false))
                .FirstOrDefault(state => state.FlowId.Equals(pipeline.Id, StringComparison.OrdinalIgnoreCase)
                    && (state.SourceReceipts.Count > 0 || state.CheckpointCorrelationKey is not null
                        || pipeline.Augments.Any(step => step.Module.Equals("durable-batch-augment", StringComparison.OrdinalIgnoreCase)
                            || step.Module.Equals(Mulse.Modules.BuiltIn.Augment.OdxProgramAugmentModule.ModuleId, StringComparison.OrdinalIgnoreCase)
                            || IsNativeDurable(step))));
            if (pendingSourceWork?.SourceCompletion?.NotificationsExhausted == true)
                throw new InvalidOperationException($"Flow '{pipeline.Id}' has failed source outcome notifications: {pendingSourceWork.LastError}. New runs are blocked to prevent resending data. POST /api/flows/{Uri.EscapeDataString(pipeline.Id)}/source-outcomes/retry after resolving the source issue.");
            if (pendingSourceWork is not null)
                return new FlowExecutionResult(pipeline.Id, pendingSourceWork.ExecutionStartedAt, timeProvider.GetUtcNow(), 0, [],
                    FlowExecutionOutcome.Retrying, "An earlier execution still has pending source processing or notification. No new data was fetched.", null, pendingSourceWork.NextAttemptAt);
            var checkpoints = await orchestrationStateStore.GetAllAsync(pipeline.Id, cancellationToken).ConfigureAwait(false);
            if (checkpoints.Any(checkpoint => checkpoint.RoutingQuarantine is { State: "Pending" or "Releasing" or "Discarding" }))
                throw new InvalidOperationException("This flow has routing quarantine awaiting deliberate release/discard or recovery. No new input was fetched. Open Routing quarantine.");
            if (checkpoints.FirstOrDefault(checkpoint => checkpoint.Native?.RecoveryPending == true) is { } nativeRecovery)
                throw new InvalidOperationException($"Flow '{pipeline.Id}' has native instance '{nativeRecovery.InstanceId}' awaiting recovery/completion. No new data was fetched; ambiguous effects cannot be replayed automatically.");
            if (checkpoints.FirstOrDefault(checkpoint => checkpoint.Odx?.RecoveryPending == true) is { } odxRecovery)
                throw new InvalidOperationException($"Flow '{pipeline.Id}' has ODX instance '{odxRecovery.InstanceId}' awaiting recovery/completion. No new data was fetched; ambiguous effects cannot be replayed automatically.");
            var frozenBatch = checkpoints.FirstOrDefault(checkpoint => checkpoint.Batch?.Ready == true);
            if (frozenBatch is not null)
                throw new InvalidOperationException($"Flow '{pipeline.Id}' has released durable batch '{frozenBatch.InstanceId}' awaiting recovery/completion. No new data was fetched. Inspect the checkpoint and delivery outcomes; do not automatically replay a possibly delivered batch.");
            if (FindDueBatch(checkpoints) is { } due)
                return await ReleaseBatchCoreAsync(pipeline, due, cancellationToken).ConfigureAwait(false);
            if (FindDueOdx(checkpoints) is { } dueOdx)
                return await ResumeOdxCoreAsync(pipeline, dueOdx, cancellationToken).ConfigureAwait(false);
            if (FindDueNative(checkpoints) is { } dueNative)
                return await ResumeNativeCoreAsync(pipeline, dueNative, cancellationToken).ConfigureAwait(false);
            var startedAt = timeProvider.GetUtcNow();
            var context = new FlowExecutionContext(pipeline.Id, Guid.CreateVersion7().ToString(), startedAt)
            {
                PendingSourceReceipts = await orchestrationStateStore.GetPendingSourceReceiptsAsync(pipeline.Id, cancellationToken).ConfigureAwait(false)
            };

            try
            {
                return await RunWithSourceOutcomesAsync(pipeline, context, () => RunSourceGraphOnwardAsync(
                    pipeline, context, startedAt,
                    resolvedFetches: [with(StringComparer.OrdinalIgnoreCase)],
                    resolvedParses: [with(StringComparer.OrdinalIgnoreCase)],
                    resumeStageId: null, resumeInput: null, resumeAttempts: 0,
                    cancellationToken), cancellationToken).ConfigureAwait(false);
            }
            catch (FlowRetryScheduledSignal signal)
            {
                return signal.Result;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Resolves every fetch and parse node in the flow's source graph (in one combined topological order of
    /// <see cref="FetchNodeDefinition.InputParseIds"/> and <see cref="ParseNodeDefinition.FetchNodeIds"/>) and then
    /// hands the merged, <c>sourceId</c>-tagged output of every parse node to the augment chain.
    /// <paramref name="resolvedFetches"/> (raw batches) and <paramref name="resolvedParses"/> (parsed, tagged
    /// batches) carry nodes already resolved by an earlier attempt of this same execution, so a resumed run never
    /// re-fetches upstream fetch nodes. <paramref name="resumeStageId"/> names the stalled stage being resumed
    /// (<c>fetch:{id}</c> or <c>parse:{id}</c>), if any.
    /// </summary>
    private async Task<FlowExecutionResult> RunSourceGraphOnwardAsync(
        PipelineDefinition pipeline,
        FlowExecutionContext context,
        DateTimeOffset startedAt,
        Dictionary<string, IntegrationBatch> resolvedFetches,
        Dictionary<string, IntegrationBatch> resolvedParses,
        string? resumeStageId,
        IntegrationBatch? resumeInput,
        int resumeAttempts,
        CancellationToken cancellationToken)
    {
        var orderedSteps = OrderSourceGraphTopologically(pipeline);

        foreach (var step in orderedSteps)
        {
            if (step.Kind == SourceGraphNodeKind.Fetch)
            {
                var fetchNode = step.Fetch!;
                if (resolvedFetches.ContainsKey(fetchNode.Id))
                {
                    continue;
                }

                var stageId = $"{FetchStagePrefix}{fetchNode.Id}";
                var isResumed = string.Equals(stageId, resumeStageId, StringComparison.OrdinalIgnoreCase);
                var fetchInput = isResumed && resumeInput is not null
                    ? resumeInput
                    : MergeBatches(DistinctIds(fetchNode.InputParseIds).Select(inputParseId => ResolveInputParse(pipeline, resolvedParses, fetchNode, inputParseId)));
                var fetchStep = fetchNode.Fetch;

                resolvedFetches[fetchNode.Id] = await RunStageAsync(
                    pipeline, context, startedAt, stageId, EffectiveRetry(pipeline, fetchStep), isResumed ? resumeAttempts : 0,
                    fetchInput, committedAtomicDeliveries: [], failedAtomicScopes: [], postAugmentBatchForSnapshot: null,
                    resolvedFetchesForSnapshot: resolvedFetches, resolvedParsesForSnapshot: resolvedParses,
                    invoke: async ct =>
                    {
                        var applicableInput = fetchInput;
                        if (fetchStep.Settings.TryGetValue(ConditionJsonSetting, out var fetchCondition) && !string.IsNullOrWhiteSpace(fetchCondition)
                            && DecisionRuntime.ParseConditions(fetchCondition, fetchStep.Module).Count > 0)
                        {
                            var conditionInput = fetchNode.InputParseIds.Count == 0
                                ? new IntegrationBatch([new IntegrationPayload(fetchNode.Id, BinaryData.FromString("{}"), "application/json",
                                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                                    {
                                        ["flowId"] = context.FlowId, ["executionId"] = context.ExecutionId, ["fetchNodeId"] = fetchNode.Id
                                    })])
                                : fetchInput;
                            var applicable = SplitBatch(conditionInput, fetchStep).ApplicableBatch;
                            if (applicable.Count == 0)
                            {
                                logger.LogInformation("Flow {FlowId} execution {ExecutionId} fetch {FetchNodeId} skipped: no input matched its conditions.",
                                    pipeline.Id, context.ExecutionId, fetchNode.Id);
                                return IntegrationBatch.Empty;
                            }
                            if (fetchNode.InputParseIds.Count != 0) applicableInput = applicable;
                        }
                        await using var fetch = await moduleCatalog.LeaseFetchAsync(fetchStep.Module, ct).ConfigureAwait(false);
                        var fetched = await fetch.Module.FetchAsync(context, applicableInput, fetchStep, ct).ConfigureAwait(false);
                        if (fetch.Module is IFetchOutcomeModule && fetched.SourceReceipt is { } receipt)
                        {
                            context.RegisterSourceReceipt(new FetchProcessingReceipt($"{context.ExecutionId}:{fetchNode.Id}", fetchNode.Id,
                                new ModuleStepDefinition
                                {
                                    Module = fetchStep.Module,
                                    Settings = new Dictionary<string, string>(fetchStep.Settings, StringComparer.OrdinalIgnoreCase),
                                    Retry = EffectiveRetry(pipeline, fetchStep)
                                }, new Dictionary<string, string>(receipt, StringComparer.OrdinalIgnoreCase)));
                        }
                        return fetched;
                    },
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var parseNode = step.Parse!;
                if (resolvedParses.ContainsKey(parseNode.Id))
                {
                    continue;
                }

                var stageId = $"{ParseStagePrefix}{parseNode.Id}";
                var isResumed = string.Equals(stageId, resumeStageId, StringComparison.OrdinalIgnoreCase);
                var parseStep = parseNode.Parse;

                // Every input fetch node's raw batch is parsed independently (same module + settings), so a parse
                // module never sees documents from two fetches in one call. On resume the raw batches come from the
                // restored resolvedFetches rather than the snapshotted (merged) stage input.
                var rawBatches = DistinctIds(parseNode.FetchNodeIds)
                    .Select(fetchNodeId => ResolveInputFetch(pipeline, resolvedFetches, parseNode, fetchNodeId))
                    .ToArray();

                var parsedBatch = await RunStageAsync(
                    pipeline, context, startedAt, stageId, EffectiveRetry(pipeline, parseStep), isResumed ? resumeAttempts : 0,
                    MergeBatches(rawBatches), committedAtomicDeliveries: [], failedAtomicScopes: [], postAugmentBatchForSnapshot: null,
                    resolvedFetchesForSnapshot: resolvedFetches, resolvedParsesForSnapshot: resolvedParses,
                    invoke: async ct =>
                    {
                        var parsedBatches = new List<IntegrationBatch>(rawBatches.Length);
                        foreach (var rawBatch in rawBatches)
                        {
                            await using var parse = await moduleCatalog.LeaseParseAsync(parseStep.Module, ct).ConfigureAwait(false);
                            parsedBatches.Add(await ProcessConditionalStepAsync(
                                rawBatch, parseStep, applicableBatch => parse.Module.ParseAsync(context, applicableBatch, parseStep, ct), ct).ConfigureAwait(false));
                        }

                        return MergeBatches(parsedBatches);
                    },
                    cancellationToken).ConfigureAwait(false);

                resolvedParses[parseNode.Id] = TagWithParseId(parsedBatch, parseNode.Id);
            }
        }

        // Every parse node's output (each payload tagged with its parse node id under "sourceId") forms the augment
        // input, including parse nodes whose output was also consumed as another fetch node's input.
        var mergedBatch = MergeBatches(orderedSteps
            .Where(static step => step.Kind == SourceGraphNodeKind.Parse)
            .Select(step => resolvedParses[step.Id]));
        return await RunAugmentOnwardAsync(pipeline, context, startedAt, augmentIndex: 0, mergedBatch, attemptsAlreadyMade: 0, cancellationToken).ConfigureAwait(false);
    }

    private static IntegrationBatch ResolveInputParse(
        PipelineDefinition pipeline,
        Dictionary<string, IntegrationBatch> resolvedParses,
        FetchNodeDefinition fetchNode,
        string inputParseId)
    {
        if (resolvedParses.TryGetValue(inputParseId, out var batch))
        {
            return batch;
        }

        throw new InvalidOperationException(
            $"Flow '{pipeline.Id}' fetch node '{fetchNode.Id}' declares input parse node '{inputParseId}', which is not a parse node of this flow.");
    }

    private static IntegrationBatch ResolveInputFetch(
        PipelineDefinition pipeline,
        Dictionary<string, IntegrationBatch> resolvedFetches,
        ParseNodeDefinition parseNode,
        string fetchNodeId)
    {
        if (resolvedFetches.TryGetValue(fetchNodeId, out var batch))
        {
            return batch;
        }

        throw new InvalidOperationException(
            $"Flow '{pipeline.Id}' parse node '{parseNode.Id}' declares fetch node '{fetchNodeId}', which is not a fetch node of this flow.");
    }

    /// <summary>
    /// Stamps every payload leaving a parse node with that parse node's id (under the <c>sourceId</c> metadata key,
    /// kept for compatibility with modules such as the multi-source join), so downstream fetch nodes and the join
    /// engine can tell the merged payloads apart.
    /// </summary>
    private static IntegrationBatch TagWithParseId(IntegrationBatch batch, string parseId)
    {
        return new IntegrationBatch([.. batch.Payloads.Select(payload =>
        {
            var metadata = new Dictionary<string, string>(payload.Metadata, StringComparer.OrdinalIgnoreCase)
            {
                [SourceIdMetadataKey] = parseId
            };
            return payload with { Metadata = metadata };
        })]);
    }

    /// <summary>
    /// Merges several batches by simple payload concatenation. Fetch or augment modules that need more structure
    /// than a flat list should read <c>payload.Metadata["sourceId"]</c> to disambiguate which parse node each
    /// payload came from.
    /// </summary>
    private static IntegrationBatch MergeBatches(IEnumerable<IntegrationBatch> batches)
    {
        var payloads = new List<IntegrationPayload>();
        foreach (var batch in batches)
        {
            payloads.AddRange(batch.Payloads);
        }

        return payloads.Count == 0 ? IntegrationBatch.Empty : new IntegrationBatch(payloads);
    }

    private static bool IsSourceGraphStageId(string stageId)
        => stageId.StartsWith(FetchStagePrefix, StringComparison.Ordinal)
            || stageId.StartsWith(ParseStagePrefix, StringComparison.Ordinal);

    private async Task<FlowExecutionResult> RunAugmentOnwardAsync(
        PipelineDefinition pipeline, FlowExecutionContext context, DateTimeOffset startedAt, int augmentIndex, IntegrationBatch batch, int attemptsAlreadyMade, CancellationToken cancellationToken)
    {
        if (augmentIndex >= pipeline.Augments.Count)
        {
            return await RunDeliveryLoopAsync(
                pipeline, context, startedAt, batch, startRouteIndex: 0,
                resumeRenderInput: null, resumeRenderAttempts: 0, resumeDeliverIndex: null, resumeRenderedBatch: null, resumeDeliverAttempts: 0,
                committedAtomicDeliveries: [], failedAtomicScopes: [with(StringComparer.Ordinal)], cancellationToken).ConfigureAwait(false);
        }

        var augment = pipeline.Augments[augmentIndex];
        var outputBatch = await RunStageAsync(
            pipeline, context, startedAt, $"augment:{augmentIndex}", EffectiveRetry(pipeline, augment), attemptsAlreadyMade,
            batch, committedAtomicDeliveries: [], failedAtomicScopes: [], postAugmentBatchForSnapshot: null, resolvedFetchesForSnapshot: null, resolvedParsesForSnapshot: null,
            invoke: async ct =>
            {
                await using var augmentModule = await moduleCatalog.LeaseOrchestrationAugmentAsync(augment.Module, ct).ConfigureAwait(false);
                if (batch.Count == 0 && context.IsResumedOrchestration
                    && (augment.Module.Equals(Mulse.Modules.BuiltIn.Augment.OdxProgramAugmentModule.ModuleId, StringComparison.OrdinalIgnoreCase) || IsNativeDurable(augment)))
                    return await augmentModule.Module.AugmentAsync(context, batch, augment, ct).ConfigureAwait(false);
                return await ProcessConditionalStepAsync(
                    batch, augment, applicableBatch => augmentModule.Module.AugmentAsync(context, applicableBatch, augment, ct), ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);

        if (context.Disposition == FlowExecutionDisposition.Suspended)
        {
            var suspendedAt = timeProvider.GetUtcNow();
            await flowRetryStateStore.DeleteAllForExecutionAsync(pipeline.Id, context.ExecutionId, cancellationToken).ConfigureAwait(false);
            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation(
                    "Flow {FlowId} execution {ExecutionId} suspended after augment {ModuleId}. Reason: {Reason}",
                    pipeline.Id, context.ExecutionId, augment.Module, context.SuspensionReason ?? "n/a");
            }
            return new FlowExecutionResult(pipeline.Id, startedAt, suspendedAt, outputBatch.Count, [], FlowExecutionOutcome.Suspended, context.SuspensionReason);
        }

        return await RunAugmentOnwardAsync(pipeline, context, startedAt, augmentIndex + 1, outputBatch, attemptsAlreadyMade: 0, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs every delivery route from <paramref name="startRouteIndex"/> onward. Each route renders once
    /// (<c>delivery:{route}:render</c>) and then hands the rendered batch to each of its deliver actions in order
    /// (<c>delivery:{route}:deliver:{deliverIndex}</c>). Deliver actions run independently and best-effort: a
    /// permanent failure of a deliver action in a route WITHOUT an atomic scope is logged, recorded in the result's
    /// <see cref="FlowExecutionResult.Detail"/>, and the remaining deliver actions and routes still run. A permanent
    /// failure (render or deliver) in a route WITH an atomic scope compensates every committed deliver action of that
    /// scope, skips the scope's remaining deliver actions (in this and later routes), lets unrelated routes continue,
    /// and is rethrown once every route has been processed. When resuming, <paramref name="resumeRenderInput"/>
    /// resumes the start route's render sub-stage, while <paramref name="resumeDeliverIndex"/> (with
    /// <paramref name="resumeRenderedBatch"/>) skips the start route's render and its deliver actions before that
    /// index, which already succeeded (or already failed independently) before the retry was scheduled.
    /// </summary>
    private async Task<FlowExecutionResult> RunDeliveryLoopAsync(
        PipelineDefinition pipeline,
        FlowExecutionContext context,
        DateTimeOffset startedAt,
        IntegrationBatch postAugmentBatch,
        int startRouteIndex,
        IntegrationBatch? resumeRenderInput,
        int resumeRenderAttempts,
        int? resumeDeliverIndex,
        IntegrationBatch? resumeRenderedBatch,
        int resumeDeliverAttempts,
        List<FlowRetryCommittedDelivery> committedAtomicDeliveries,
        HashSet<string> failedAtomicScopes,
        CancellationToken cancellationToken)
    {
        // Recompute from the complete saved batch, including earlier routes, so first-match/default selection
        // cannot send an already-selected message to a later route when a delivery retry resumes.
        IReadOnlyList<int> unmatched = [];
        var routingPlan = pipeline.Routing is null ? null : DeliveryRouting.Plan(pipeline, postAugmentBatch, cancellationToken, out unmatched);
        if (pipeline.Routing?.Unmatched == "Quarantine" && unmatched.Count > 0)
            return await QuarantineRoutingAsync(pipeline, context, postAugmentBatch, unmatched, cancellationToken).ConfigureAwait(false);
        var atomicScopeFailures = new List<Exception>();

        for (var routeIndex = startRouteIndex; routeIndex < pipeline.Deliveries.Count; routeIndex++)
        {
            var delivery = pipeline.Deliveries[routeIndex];
            var isResumedRoute = routeIndex == startRouteIndex;
            var atomicScope = string.IsNullOrWhiteSpace(delivery.AtomicScope) ? null : delivery.AtomicScope;

            if (atomicScope is not null && failedAtomicScopes.Contains(atomicScope))
            {
                logger.LogWarning(
                    "Flow {FlowId} execution {ExecutionId} skipping delivery route {RouteIndex}: atomic scope {Scope} already failed and was compensated earlier in this execution.",
                    pipeline.Id, context.ExecutionId, routeIndex, atomicScope);
                continue;
            }

            var failingModule = delivery.Render.Module;
            try
            {
                IntegrationBatch renderedBatch;
                var firstDeliverIndex = 0;
                if (isResumedRoute && resumeDeliverIndex is { } resumedDeliverIndex && resumeRenderedBatch is { } resumedRenderedBatch)
                {
                    // The render sub-stage (and every deliver action before the resumed one) already ran before the
                    // crash/failure; jump straight to the resumed deliver action.
                    renderedBatch = resumedRenderedBatch;
                    firstDeliverIndex = resumedDeliverIndex;
                }
                else
                {
                    var renderApplicableBatch = isResumedRoute && resumeRenderInput is { } resumedRenderBatch
                        ? resumedRenderBatch
                        : routingPlan is not null ? routingPlan[routeIndex] : SplitBatch(postAugmentBatch, delivery.Render).ApplicableBatch;

                    if (renderApplicableBatch.Count == 0)
                    {
                        continue;
                    }

                    var renderAttempts = isResumedRoute ? resumeRenderAttempts : 0;
                    renderedBatch = await RunStageAsync(
                        pipeline, context, startedAt, $"delivery:{routeIndex}:render", EffectiveRetry(pipeline, delivery.Render), renderAttempts,
                        renderApplicableBatch, committedAtomicDeliveries, failedAtomicScopes, postAugmentBatchForSnapshot: postAugmentBatch, resolvedFetchesForSnapshot: null, resolvedParsesForSnapshot: null,
                        invoke: async ct =>
                        {
                            await using var renderModule = await moduleCatalog.LeaseRenderAsync(delivery.Render.Module, ct).ConfigureAwait(false);
                            return await renderModule.Module.RenderAsync(context, renderApplicableBatch, delivery.Render, ct).ConfigureAwait(false);
                        },
                        cancellationToken).ConfigureAwait(false);
                }

                for (var deliverIndex = firstDeliverIndex; deliverIndex < delivery.Delivers.Count; deliverIndex++)
                {
                    var action = delivery.Delivers[deliverIndex];
                    failingModule = action.Deliver.Module;
                    var deliverAttempts = isResumedRoute && deliverIndex == resumeDeliverIndex ? resumeDeliverAttempts : 0;

                    try
                    {
                        await RunDeliverActionAsync(
                            pipeline, context, startedAt, postAugmentBatch, routeIndex, deliverIndex, atomicScope, action, renderedBatch,
                            deliverAttempts, committedAtomicDeliveries, failedAtomicScopes, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (atomicScope is null && exception is not (FlowRetryScheduledSignal or OperationCanceledException or FlowDurabilityException))
                    {
                        // Independent (no atomic scope) deliver actions are best-effort: record the failure and keep
                        // going with the route's remaining deliver actions rather than failing the whole execution.
                        logger.LogError(
                            exception,
                            "Flow {FlowId} execution {ExecutionId} delivery route {RouteIndex} deliver action {DeliverIndex} ({Module}) failed permanently; continuing with the remaining deliver actions.",
                            pipeline.Id, context.ExecutionId, routeIndex, deliverIndex, action.Deliver.Module);
                        context.RecordDeliveryFailure($"route {routeIndex} deliver {deliverIndex} ({action.Deliver.Module}): {exception.Message}");
                    }
                }
            }
            catch (FlowRetryScheduledSignal)
            {
                // Not a genuine failure - a retry has already been persisted; bubble straight up without compensating.
                throw;
            }
            catch (Exception exception) when (atomicScope is not null && exception is not FlowDurabilityException
                && !(exception is OperationCanceledException && delivery.Delivers.Any(action => action.RequireConfirmation)))
            {
                logger.LogError(
                    exception,
                    "Flow {FlowId} execution {ExecutionId} delivery route {RouteIndex} ({Module}) failed permanently inside atomic scope {Scope}; compensating prior committed deliveries in that scope.",
                    pipeline.Id, context.ExecutionId, routeIndex, failingModule, atomicScope);
                await CompensateAtomicScopeAsync(pipeline, context, committedAtomicDeliveries, atomicScope, cancellationToken).ConfigureAwait(false);
                committedAtomicDeliveries.RemoveAll(committed => string.Equals(committed.AtomicScope, atomicScope, StringComparison.Ordinal));

                if (exception is OperationCanceledException)
                {
                    await flowRetryStateStore.DeleteAllForExecutionAsync(pipeline.Id, context.ExecutionId, cancellationToken).ConfigureAwait(false);
                    throw;
                }

                // The scope is now failed: its remaining deliver actions are skipped, but unrelated routes still run.
                failedAtomicScopes.Add(atomicScope);
                atomicScopeFailures.Add(exception);
            }
        }

        if (atomicScopeFailures.Count > 0 || failedAtomicScopes.Count > 0)
        {
            await flowRetryStateStore.DeleteAllForExecutionAsync(pipeline.Id, context.ExecutionId, cancellationToken).ConfigureAwait(false);
            if (atomicScopeFailures.Count == 1)
            {
                ExceptionDispatchInfo.Capture(atomicScopeFailures[0]).Throw();
            }

            var failedScopesMessage = $"Flow '{pipeline.Id}' execution '{context.ExecutionId}' failed: atomic scope(s) {string.Join(", ", failedAtomicScopes.Order(StringComparer.Ordinal))} failed permanently and were compensated.";
            throw atomicScopeFailures.Count > 1
                ? new AggregateException(failedScopesMessage, atomicScopeFailures)
                : new InvalidOperationException(failedScopesMessage);
        }

        var completedAt = timeProvider.GetUtcNow();
        string? detail = null;
        if (context.DeliveryFailures.Count > 0)
        {
            detail = $"{context.DeliveryFailures.Count} deliver action(s) failed: {string.Join("; ", context.DeliveryFailures)}";
            logger.LogWarning(
                "Flow {FlowId} execution {ExecutionId} completed with {PayloadCount} payload(s); {FailedDeliverCount} independent deliver action(s) failed.",
                pipeline.Id, context.ExecutionId, postAugmentBatch.Count, context.DeliveryFailures.Count);
        }
        else if(logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "Flow {FlowId} execution {ExecutionId} completed with {PayloadCount} payload(s).",
                pipeline.Id, context.ExecutionId, postAugmentBatch.Count);
        }

        return new FlowExecutionResult(
            pipeline.Id,
            startedAt,
            completedAt,
            postAugmentBatch.Count,
            [.. pipeline.Deliveries.SelectMany(static route => route.Delivers.Select(static action => action.Deliver.Module))],
            FlowExecutionOutcome.Completed,
            detail,
            context.CapturedResponses.Count > 0 ? context.CapturedResponses : null);
    }

    /// <summary>
    /// Runs one deliver action of a route (stage <c>delivery:{route}:deliver:{deliverIndex}</c>) against the route's
    /// rendered batch, filtered by the action's own conditions. The full rendered batch is what gets snapshotted if a
    /// retry is scheduled, so the route's remaining deliver actions can still run after a resume. Records the action
    /// as committed for compensation when the route has an atomic scope.
    /// </summary>
    private async Task RunDeliverActionAsync(
        PipelineDefinition pipeline,
        FlowExecutionContext context,
        DateTimeOffset startedAt,
        IntegrationBatch postAugmentBatch,
        int routeIndex,
        int deliverIndex,
        string? atomicScope,
        DeliveryActionDefinition action,
        IntegrationBatch renderedBatch,
        int attemptsAlreadyMade,
        List<FlowRetryCommittedDelivery> committedAtomicDeliveries,
        IReadOnlyCollection<string> failedAtomicScopes,
        CancellationToken cancellationToken)
    {
        var deliverStep = action.Deliver;
        var deliverApplicableBatch = SplitBatch(renderedBatch, deliverStep).ApplicableBatch;
        if (deliverApplicableBatch.Count == 0)
        {
            return;
        }

        await RunStageAsync(
            pipeline, context, startedAt, $"delivery:{routeIndex}:deliver:{deliverIndex}", EffectiveRetry(pipeline, deliverStep), attemptsAlreadyMade,
            renderedBatch, committedAtomicDeliveries, failedAtomicScopes, postAugmentBatchForSnapshot: postAugmentBatch, resolvedFetchesForSnapshot: null, resolvedParsesForSnapshot: null,
            invoke: async ct =>
            {
                var stage = $"delivery:{routeIndex}:deliver:{deliverIndex}";
                var responseStart = context.CapturedResponses.Count;
                var intent = journal is null ? null : await journal.PrepareDeliveryIntentAsync(context, stage, action, deliverApplicableBatch, ct).ConfigureAwait(false);
                if (intent?.State == "Succeeded") return deliverApplicableBatch;
                await using var deliverModule = await moduleCatalog.LeaseDeliverAsync(deliverStep.Module, ct).ConfigureAwait(false);
                if (action.RequireConfirmation)
                {
                    if (journal is null || intent is null || deliverModule.Module is not IConfirmedDeliveryModule { IsConfirmationAvailable: true } confirmed)
                        throw new FlowDurabilityException("Confirmed delivery requires database storage and a confirmation-capable destination.");
                    if (intent.State is "Unknown" or "InFlight")
                    {
                        ConfirmedDeliveryResult verification;
                        try
                        {
                            journal.EnsureAvailable();
                            verification = await confirmed.ConfirmAsync(intent.Id, context, deliverApplicableBatch, deliverStep, ct).ConfigureAwait(false);
                        }
                        catch (Exception exception) { throw new FlowDurabilityException("Destination confirmation failed; delivery remains held.", exception); }
                        if (verification.Status == DeliveryConfirmationStatus.Confirmed)
                        {
                            if (ExpectsResponse(deliverStep) && verification.Responses is null)
                                throw new FlowDurabilityException("Destination confirmation did not include the required captured response.");
                            if (verification.Responses is not null) context.CaptureResponse(verification.Responses);
                            await journal.DeliveryStateAsync(context, stage, "Succeeded", ct, responseStart).ConfigureAwait(false);
                            return deliverApplicableBatch;
                        }
                        if (verification.Status != DeliveryConfirmationStatus.NotDelivered)
                            throw new FlowDurabilityException("Destination confirmation remains unknown; no delivery was replayed.");
                    }
                    await journal.DeliveryStateAsync(context, stage, "InFlight", ct).ConfigureAwait(false);
                    try
                    {
                        journal.EnsureAvailable();
                        var result = await confirmed.DeliverOnceAsync(intent.Id, context, deliverApplicableBatch, deliverStep, ct).ConfigureAwait(false);
                        if (result.Status != DeliveryConfirmationStatus.Confirmed)
                            throw new FlowDurabilityException("Destination did not confirm delivery; verification is required before retry.");
                        if (ExpectsResponse(deliverStep) && result.Responses is null)
                            throw new FlowDurabilityException("Destination did not return the required captured response.");
                        if (result.Responses is not null) context.CaptureResponse(result.Responses);
                    }
                    catch (Exception exception)
                    {
                        using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                        await journal.DeliveryStateAsync(context, stage, "Unknown", recovery.Token).ConfigureAwait(false);
                        throw new FlowDurabilityException("Delivery outcome is uncertain; destination verification is required.", exception);
                    }
                }
                else
                {
                    if (journal is not null) await journal.DeliveryStateAsync(context, stage, "InFlight", ct).ConfigureAwait(false);
                    try
                    {
                        journal?.EnsureAvailable();
                        if (ExpectsResponse(deliverStep) && deliverModule.Module is IRequestResponseDeliverModule requestResponseModule)
                            context.CaptureResponse(await requestResponseModule.DeliverAndCaptureResponseAsync(context, deliverApplicableBatch, deliverStep, ct).ConfigureAwait(false));
                        else
                            await deliverModule.Module.DeliverAsync(context, deliverApplicableBatch, deliverStep, ct).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (journal is not null)
                    {
                        using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                        await journal.DeliveryStateAsync(context, stage, "Unknown", recovery.Token).ConfigureAwait(false);
                        throw new FlowDurabilityException("Delivery was attempted but its outcome is uncertain. Automatic replay is blocked; inspect destination evidence.", exception);
                    }
                }
                if (journal is not null) await journal.DeliveryStateAsync(context, stage, "Succeeded", ct, responseStart).ConfigureAwait(false);
                return deliverApplicableBatch;
            },
            cancellationToken).ConfigureAwait(false);

        if (atomicScope is not null)
        {
            committedAtomicDeliveries.Add(new FlowRetryCommittedDelivery
            {
                RouteIndex = routeIndex,
                DeliverIndex = deliverIndex,
                AtomicScope = atomicScope,
                CompensationModule = action.Compensation?.Module,
                CompensationSettings = action.Compensation is null
                    ? [with(StringComparer.OrdinalIgnoreCase)]
                    : new Dictionary<string, string>(action.Compensation.Settings, StringComparer.OrdinalIgnoreCase),
                DeliveredPayloads = SnapshotBatch(deliverApplicableBatch)
            });
        }
    }

    /// <summary>
    /// Runs a single stage attempt. On failure, either persists a <see cref="FlowRetryState"/> and throws
    /// <see cref="FlowRetryScheduledSignal"/> (if the effective retry policy allows another attempt) or clears
    /// any stale retry row for this stage and rethrows the original exception (once attempts are exhausted).
    /// On success, clears any stale retry row left over from a prior failed attempt at this same stage.
    /// </summary>
    private async Task<IntegrationBatch> RunStageAsync(
        PipelineDefinition pipeline,
        FlowExecutionContext context,
        DateTimeOffset executionStartedAt,
        string stageId,
        RetryPolicyDefinition retryPolicy,
        int attemptsAlreadyMade,
        IntegrationBatch inputBatch,
        IReadOnlyList<FlowRetryCommittedDelivery> committedAtomicDeliveries,
        IReadOnlyCollection<string> failedAtomicScopes,
        IntegrationBatch? postAugmentBatchForSnapshot,
        IReadOnlyDictionary<string, IntegrationBatch>? resolvedFetchesForSnapshot,
        IReadOnlyDictionary<string, IntegrationBatch>? resolvedParsesForSnapshot,
        Func<CancellationToken, Task<IntegrationBatch>> invoke,
        CancellationToken cancellationToken)
    {
        var attemptNumber = attemptsAlreadyMade + 1;
        IntegrationBatch output;
        var durableDelivery = journal is not null && stageId.StartsWith("delivery:", StringComparison.Ordinal) && stageId.Contains(":deliver:", StringComparison.Ordinal);
        var replaySafeStage = journal is not null && await IsReplaySafeStageAsync(pipeline, stageId, cancellationToken).ConfigureAwait(false);
        FlowRetryState SnapshotRetry(int attempts, DateTimeOffset next, string? error) => new()
        {
            FlowId = pipeline.Id, ExecutionId = context.ExecutionId, PipelineSnapshot = pipeline, StageId = stageId,
            AttemptsMade = attempts, NextAttemptAt = next, LastError = error, ExecutionStartedAt = executionStartedAt, ReplaySafeStage = replaySafeStage,
            InputPayloads = SnapshotBatch(inputBatch), ResolvedFetchPayloads = SnapshotResolvedBatches(resolvedFetchesForSnapshot),
            ResolvedParsePayloads = SnapshotResolvedBatches(resolvedParsesForSnapshot),
            PostAugmentPayloads = postAugmentBatchForSnapshot is null ? null : SnapshotBatch(postAugmentBatchForSnapshot),
            CommittedAtomicDeliveries = [.. committedAtomicDeliveries],
            FailedAtomicScopes = [.. failedAtomicScopes],
            SourceReceipts = [.. context.SourceReceipts],
            DeliveryFailures = [.. context.DeliveryFailures],
            Responses = SnapshotBatch(new IntegrationBatch(context.CapturedResponses)),
            CheckpointFlowId = context.PendingCheckpointCompletion?.FlowId, CheckpointCorrelationKey = context.PendingCheckpointCompletion?.CorrelationKey
        };

        try
        {
            if (replaySafeStage)
                await flowRetryStateStore.UpsertAsync(SnapshotRetry(attemptsAlreadyMade, timeProvider.GetUtcNow(), "Prepared pure-stage continuation."), cancellationToken).ConfigureAwait(false);
            if (journal is not null) await journal.StageAsync(context, stageId, "Started", inputBatch, null, cancellationToken, replaySafeStage).ConfigureAwait(false);
            if (durableDelivery)
                await flowRetryStateStore.UpsertAsync(SnapshotRetry(attemptsAlreadyMade, timeProvider.GetUtcNow(), "Prepared delivery continuation; outcome journal controls safe resumption."), cancellationToken).ConfigureAwait(false);
            output = await invoke(cancellationToken).ConfigureAwait(false);
            if (journal is not null) await journal.StageAsync(context, stageId, "Succeeded", output, null, cancellationToken, replaySafeStage).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or FlowDurabilityException or Mulse.Modules.Orchestration.OdxAmbiguousEffectException or Mulse.Modules.Orchestration.OdxPersistenceException
            or Mulse.Modules.ControlFlow.NativeAmbiguousEffectException or Mulse.Modules.ControlFlow.NativePersistenceException or Mulse.Modules.ControlFlow.NativeUnmatchedMessageException)
            && !IsOdxStage(pipeline, stageId) && !IsNativeDurableStage(pipeline, stageId))
        {
            if (journal is not null) await journal.StageAsync(context, stageId, "Failed", null, exception.Message, cancellationToken).ConfigureAwait(false);
            if (retryPolicy.AllowsAnotherAttempt(attemptNumber))
            {
                var nextAttemptAt = timeProvider.GetUtcNow().Add(retryPolicy.ComputeDelay(attemptNumber + 1));
                var retryState = SnapshotRetry(attemptNumber, nextAttemptAt, exception.Message);
                await flowRetryStateStore.UpsertAsync(retryState, cancellationToken).ConfigureAwait(false);
                logger.LogWarning(
                    exception,
                    "Flow {FlowId} execution {ExecutionId} stage {StageId} failed on attempt {Attempt}; attempt {NextAttempt} scheduled for {NextAttemptAt}.",
                    pipeline.Id, context.ExecutionId, stageId, attemptNumber, attemptNumber + 1, nextAttemptAt);

                throw new FlowRetryScheduledSignal(new FlowExecutionResult(
                    pipeline.Id,
                    executionStartedAt,
                    timeProvider.GetUtcNow(),
                    inputBatch.Count,
                    [],
                    FlowExecutionOutcome.Retrying,
                    $"Stage '{stageId}' failed on attempt {attemptNumber}: {exception.Message}",
                    null,
                    nextAttemptAt));
            }

            await flowRetryStateStore.DeleteAsync(pipeline.Id, context.ExecutionId, stageId, cancellationToken).ConfigureAwait(false);
            logger.LogError(
                exception,
                "Flow {FlowId} execution {ExecutionId} stage {StageId} permanently failed after {Attempts} attempt(s).",
                pipeline.Id, context.ExecutionId, stageId, attemptNumber);
            throw;
        }

        if ((durableDelivery || replaySafeStage) && attemptsAlreadyMade == 0)
            await flowRetryStateStore.DeleteAsync(pipeline.Id, context.ExecutionId, stageId, cancellationToken).ConfigureAwait(false);
        if (attemptsAlreadyMade > 0)
        {
            await flowRetryStateStore.DeleteAsync(pipeline.Id, context.ExecutionId, stageId, cancellationToken).ConfigureAwait(false);
            if(logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation(
                    "Flow {FlowId} execution {ExecutionId} stage {StageId} succeeded on attempt {Attempt} after a prior failure.",
                    pipeline.Id, context.ExecutionId, stageId, attemptNumber);
            }
        }

        return output;
    }

    private async Task<bool> IsReplaySafeStageAsync(PipelineDefinition pipeline, string stage, CancellationToken cancellationToken)
    {
        if (IsOdxStage(pipeline, stage) || IsNativeDurableStage(pipeline, stage)) return false;
        if (stage.StartsWith(ParseStagePrefix, StringComparison.Ordinal))
        {
            var node = pipeline.Parses.SingleOrDefault(item => item.Id == stage[ParseStagePrefix.Length..]);
            if (node is null) return false;
            await using var lease = await moduleCatalog.LeaseParseAsync(node.Parse.Module, cancellationToken).ConfigureAwait(false);
            return lease.Module is IReplaySafeModule;
        }
        var parts = stage.Split(':');
        if (parts.Length == 2 && parts[0] == "augment" && int.TryParse(parts[1], out var augment) && augment >= 0 && augment < pipeline.Augments.Count)
        {
            if (pipeline.Augments[augment].Module.Equals(Mulse.Modules.ControlFlow.NativeFlowDefinition.ModuleId, StringComparison.OrdinalIgnoreCase)) return false;
            await using var lease = await moduleCatalog.LeaseOrchestrationAugmentAsync(pipeline.Augments[augment].Module, cancellationToken).ConfigureAwait(false);
            return lease.Module is IReplaySafeModule;
        }
        if (parts.Length == 3 && parts[0] == "delivery" && parts[2] == "render" && int.TryParse(parts[1], out var route) && route >= 0 && route < pipeline.Deliveries.Count)
        {
            await using var lease = await moduleCatalog.LeaseRenderAsync(pipeline.Deliveries[route].Render.Module, cancellationToken).ConfigureAwait(false);
            return lease.Module is IReplaySafeModule;
        }
        return false;
    }

    private async Task ValidateConfirmationAsync(PipelineDefinition pipeline, CancellationToken cancellationToken)
    {
        var actions = pipeline.Deliveries.SelectMany(route => route.Delivers).Where(action => action.RequireConfirmation).ToArray();
        if (actions.Length == 0) return;
        if (journal is null) throw new FlowDurabilityException("Confirmed delivery requires database storage; JSON mode cannot run this flow.");
        foreach (var action in actions)
        {
            await using var lease = await moduleCatalog.LeaseDeliverAsync(action.Deliver.Module, cancellationToken).ConfigureAwait(false);
            if (lease.Module is not IConfirmedDeliveryModule { IsConfirmationAvailable: true })
                throw new FlowDurabilityException($"Delivery module '{action.Deliver.Module}' does not provide available confirmed delivery.");
        }
    }

    private static bool ExpectsResponse(ModuleStepDefinition step)
        => step.Settings.TryGetValue(ExpectsResponseSetting, out var value)
            && bool.TryParse(value, out var expectsResponse)
            && expectsResponse;

    private static async Task<IntegrationBatch> ProcessConditionalStepAsync(
        IntegrationBatch batch,
        ModuleStepDefinition step,
        Func<IntegrationBatch, Task<IntegrationBatch>> processor,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (applicableBatch, passthroughBatch) = SplitBatch(batch, step);
        if (applicableBatch.Count == 0)
        {
            return batch;
        }

        var processedBatch = await processor(applicableBatch).ConfigureAwait(false);
        return passthroughBatch.Count == 0
            ? processedBatch
            : new IntegrationBatch([.. processedBatch.Payloads, .. passthroughBatch.Payloads]);
    }

    private static (IntegrationBatch ApplicableBatch, IntegrationBatch PassthroughBatch) SplitBatch(IntegrationBatch batch, ModuleStepDefinition step)
    {
        if (!step.Settings.TryGetValue(ConditionJsonSetting, out var conditionJson) || string.IsNullOrWhiteSpace(conditionJson))
        {
            return (batch, IntegrationBatch.Empty);
        }

        var conditions = DecisionRuntime.ParseConditions(conditionJson, step.Module);
        if (conditions.Count == 0)
        {
            return (batch, IntegrationBatch.Empty);
        }

        var applicable = new List<IntegrationPayload>(batch.Payloads.Count);
        var passthrough = new List<IntegrationPayload>(batch.Payloads.Count);

        foreach (var payload in batch.Payloads)
        {
            if (DecisionRuntime.MatchesAll(payload, conditions, step.Module))
            {
                applicable.Add(payload);
            }
            else
            {
                passthrough.Add(payload);
            }
        }

        return (new IntegrationBatch(applicable), new IntegrationBatch(passthrough));
    }

    private PipelineDefinition GetConfiguredFlow(string flowId)
    {
        var pipeline = flowDefinitionService.GetById(flowId);
        FlowMigrationReadiness.EnsureReady(pipeline);

        if (!pipeline.Enabled)
        {
            throw new InvalidOperationException($"Flow '{flowId}' is disabled.");
        }

        if (pipeline.Fetches.Count == 0 || pipeline.Parses.Count == 0)
        {
            throw new InvalidOperationException($"Flow '{flowId}' does not define any fetch and parse nodes.");
        }

        foreach (var fetchNode in pipeline.Fetches)
        {
            if (string.IsNullOrWhiteSpace(fetchNode.Fetch.Module))
            {
                throw new InvalidOperationException($"Flow '{flowId}' fetch node '{fetchNode.Id}' does not define a fetch module.");
            }
        }

        foreach (var parseNode in pipeline.Parses)
        {
            if (string.IsNullOrWhiteSpace(parseNode.Parse.Module))
            {
                throw new InvalidOperationException($"Flow '{flowId}' parse node '{parseNode.Id}' does not define a parse module.");
            }
        }

        _ = OrderSourceGraphTopologically(pipeline);
        // Resolve settings before checking dependencies, including mappingJson configuration references.
        var resolved = configValueResolver.Resolve(pipeline);
        if (resolved.Routing is not null) DeliveryRouting.Validate(resolved.Routing, DeliveryRouting.ReadConditions(resolved));
        DurableBatchSafety.Validate(resolved);
        DurableBatchSafety.ValidateResolvedSchedule(resolved);
        FlowModuleDependencies.EnsureAvailable(resolved, moduleCatalog.GetAll());
        return resolved;
    }
}
