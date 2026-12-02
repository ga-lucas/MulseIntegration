using System.Runtime.ExceptionServices;

namespace Service.Execution;

public sealed partial class FlowRuntime
{
    private const string SourceOutcomeStage = "source-outcome";

    private Task<FlowExecutionResult> RunWithSourceOutcomesAsync(
        PipelineDefinition pipeline, FlowExecutionContext context,
        Func<Task<FlowExecutionResult>> run, CancellationToken cancellationToken, FlowRetryState? retry = null, bool replaySafeAvailable = false)
        => TrackExecutionAsync(pipeline, context, () => RunWithSourceOutcomesCoreAsync(pipeline, context, run, cancellationToken), cancellationToken, retry, replaySafeAvailable);

    private async Task<FlowExecutionResult> TrackExecutionAsync(PipelineDefinition pipeline, FlowExecutionContext context,
        Func<Task<FlowExecutionResult>> run, CancellationToken cancellationToken, FlowRetryState? retry = null, bool replaySafeAvailable = false)
    {
        await ValidateConfirmationAsync(pipeline, cancellationToken).ConfigureAwait(false);
        if (journal is null) return await RunAndDrainAsync(context, run, cancellationToken).ConfigureAwait(false);
        if (retry is not null && journal is IFlowRetryAdmissionJournal retryJournal)
            await retryJournal.BeginRetryAsync(pipeline, context, retry, replaySafeAvailable, cancellationToken).ConfigureAwait(false);
        else
            await journal.BeginAsync(pipeline, context, cancellationToken).ConfigureAwait(false);
        using var ownerScope = journal is FlowJournal ? FlowJournal.EnterLocalOwnerScope(context) : null;
        try
        {
            var result = await RunAndDrainAsync(context, run, cancellationToken).ConfigureAwait(false);
            var state = result.Outcome == FlowExecutionOutcome.Retrying ? "Retrying"
                : result.Outcome == FlowExecutionOutcome.Suspended ? "Suspended" : "Completed";
            await journal.FinishAsync(context, state, result.Detail, cancellationToken).ConfigureAwait(false);
            return result;
        }
        catch (FlowRetryScheduledSignal signal)
        {
            await journal.FinishAsync(context, "Retrying", signal.Result.Detail, cancellationToken).ConfigureAwait(false);
            throw;
        }
        catch (Exception exception)
        {
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var state = HasUncertainWork(exception) ? "OwnershipUncertain"
                : exception is OperationCanceledException or FlowDurabilityException
                    or Mulse.Modules.Orchestration.OdxAmbiguousEffectException or Mulse.Modules.Orchestration.OdxPersistenceException
                    or Mulse.Modules.ControlFlow.NativeAmbiguousEffectException or Mulse.Modules.ControlFlow.NativePersistenceException ? "Held" : "Failed";
            await journal.FinishAsync(context, state, exception.Message, recovery.Token).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<FlowExecutionResult> RunAndDrainAsync(FlowExecutionContext context,
        Func<Task<FlowExecutionResult>> run, CancellationToken cancellationToken)
    {
        Exception? failure = null;
        try { return await run().ConfigureAwait(false); }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            try { await context.Work.CloseAndDrainAsync(cancellationToken).ConfigureAwait(false); }
            catch (Exception exception)
            {
                throw new FlowDurabilityException("Registered execution work or an external effect did not drain with a known outcome; inspect before recovery.",
                    new WorkDrainUncertainException(failure is null ? exception : new AggregateException(failure, exception)));
            }
        }
    }

    private sealed class WorkDrainUncertainException(Exception inner) : Exception("Execution work drainage was not confirmed.", inner);

    private static bool HasUncertainWork(Exception exception)
        => exception is WorkDrainUncertainException
            || (exception is AggregateException aggregate && aggregate.InnerExceptions.Any(HasUncertainWork))
            || (exception.InnerException is { } inner && HasUncertainWork(inner));

    internal static async Task<T> InvokeAndDrainStageAsync<T>(FlowExecutionContext context, Func<Task<T>> invoke, CancellationToken cancellationToken)
    {
        using var scope = context.BeginStageWork();
        Exception? failure = null;
        try { return await invoke().ConfigureAwait(false); }
        catch (Exception exception) { failure = exception; throw; }
        finally
        {
            try { await scope.Tracker.CloseAndDrainAsync(cancellationToken).ConfigureAwait(false); }
            catch (Exception exception)
            {
                context.MarkStageWorkUncertain();
                throw new FlowDurabilityException("Registered stage work or an external effect did not drain with a known outcome; inspect before recovery.",
                    new WorkDrainUncertainException(failure is null ? exception : new AggregateException(failure, exception)));
            }
        }
    }

    private async Task<FlowExecutionResult> RunWithSourceOutcomesCoreAsync(
        PipelineDefinition pipeline, FlowExecutionContext context,
        Func<Task<FlowExecutionResult>> run, CancellationToken cancellationToken)
    {
        FlowExecutionResult result;
        try
        {
            result = await run().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (FlowRetryScheduledSignal or OperationCanceledException or FlowDurabilityException
            or Mulse.Modules.Orchestration.OdxAmbiguousEffectException or Mulse.Modules.Orchestration.OdxPersistenceException
            or Mulse.Modules.Orchestration.OdxUnmatchedMessageException
            or Mulse.Modules.ControlFlow.NativeAmbiguousEffectException or Mulse.Modules.ControlFlow.NativePersistenceException or Mulse.Modules.ControlFlow.NativeUnmatchedMessageException))
        {
            if (context.SourceReceipts.Count == 0) throw;
            return await CompleteSourcesAsync(pipeline, context, new FlowSourceCompletion
            {
                Outcome = new(false, exception.Message),
                ThrowProcessingFailure = true
            }, 0, 0, cancellationToken, exception).ConfigureAwait(false);
        }

        if (result.Outcome != FlowExecutionOutcome.Completed) return result;
        if (context.SourceReceipts.Count == 0)
        {
            if (context.DeliveryFailures.Count == 0 && context.PendingCheckpointCompletion is { } pending)
                await orchestrationStateStore.DeleteAsync(pending.FlowId, pending.CorrelationKey, cancellationToken).ConfigureAwait(false);
            await flowRetryStateStore.DeleteAllForExecutionAsync(pipeline.Id, context.ExecutionId, cancellationToken).ConfigureAwait(false);
            return result;
        }
        return await CompleteSourcesAsync(pipeline, context, new FlowSourceCompletion
        {
            Outcome = new(context.DeliveryFailures.Count == 0, result.Detail),
            PayloadCount = result.PayloadCount,
            DeliverModules = result.DeliverModules.ToList(),
            Responses = SnapshotBatch(new IntegrationBatch(context.CapturedResponses)),
            CheckpointFlowId = context.PendingCheckpointCompletion?.FlowId,
            CheckpointCorrelationKey = context.PendingCheckpointCompletion?.CorrelationKey
        }, 0, 0, cancellationToken).ConfigureAwait(false);
    }

    private async Task<FlowExecutionResult> CompleteSourcesAsync(
        PipelineDefinition pipeline, FlowExecutionContext context, FlowSourceCompletion completion,
        int startIndex, int attemptsAlreadyMade, CancellationToken cancellationToken, Exception? originalError = null)
    {
        for (var index = startIndex; index < context.SourceReceipts.Count; index++)
        {
            var receipt = context.SourceReceipts[index];
            if (completion.CompletedReceiptIds.Contains(receipt.Id, StringComparer.Ordinal)) continue;
            var attempts = index == startIndex ? attemptsAlreadyMade : 0;
            // Write intent before invoking. A crash can repeat a callback, but cannot replay deliveries.
            await PersistSourceCompletionAsync(pipeline, context, completion, index, attempts, timeProvider.GetUtcNow(), null, cancellationToken).ConfigureAwait(false);
            try
            {
                await using (var lease = await moduleCatalog.LeaseFetchAsync(receipt.Step.Module, cancellationToken).ConfigureAwait(false))
                {
                    if (lease.Module is not IFetchOutcomeModule source)
                        throw new InvalidOperationException($"Fetch module '{receipt.Step.Module}' no longer supports pending source outcomes.");
                    await InvokeAndDrainStageAsync(context, async () =>
                    {
                        await source.OnProcessingCompletedAsync(context, receipt, completion.Outcome, cancellationToken).ConfigureAwait(false);
                        return true;
                    }, cancellationToken).ConfigureAwait(false);
                }
                completion.CompletedReceiptIds.Add(receipt.Id);
                logger.LogInformation("Flow {FlowId} execution {ExecutionId} notified source {FetchNodeId} receipt {ReceiptId}: processing succeeded={Succeeded}.",
                    pipeline.Id, context.ExecutionId, receipt.FetchNodeId, receipt.Id, completion.Outcome.Succeeded);
            }
            catch (Exception exception) when (exception is not (OperationCanceledException or FlowDurabilityException))
            {
                var attempt = attempts + 1;
                var policy = EffectiveRetry(pipeline, receipt.Step);
                if (policy.AllowsAnotherAttempt(attempt))
                {
                    var next = timeProvider.GetUtcNow().Add(policy.ComputeDelay(attempt + 1));
                    await PersistSourceCompletionAsync(pipeline, context, completion, index, attempt, next, exception.Message, cancellationToken).ConfigureAwait(false);
                    logger.LogWarning(exception, "Flow {FlowId} execution {ExecutionId} source {FetchNodeId} outcome notification failed; retry scheduled without replaying deliveries.",
                        pipeline.Id, context.ExecutionId, receipt.FetchNodeId);
                    throw new FlowRetryScheduledSignal(new FlowExecutionResult(pipeline.Id, context.StartedAt, timeProvider.GetUtcNow(),
                        completion.PayloadCount, completion.DeliverModules, FlowExecutionOutcome.Retrying,
                        $"Source outcome notification for '{receipt.FetchNodeId}' failed: {exception.Message}. Processing outcome: {completion.Outcome.Error ?? "success"}",
                        null, next));
                }
                logger.LogError(exception, "Flow {FlowId} execution {ExecutionId} source {FetchNodeId} outcome notification failed permanently; processing outcome was succeeded={Succeeded}.",
                    pipeline.Id, context.ExecutionId, receipt.FetchNodeId, completion.Outcome.Succeeded);
                completion.CallbackErrors.Add($"Source '{receipt.FetchNodeId}' outcome notification failed: {exception.Message}");
            }
        }

        if (completion.CallbackErrors.Count > 0)
        {
            completion.NotificationsExhausted = true;
            await PersistSourceCompletionAsync(pipeline, context, completion, context.SourceReceipts.Count, 0,
                DateTimeOffset.MaxValue, string.Join("; ", completion.CallbackErrors), cancellationToken).ConfigureAwait(false);
            var errors = completion.CallbackErrors.Select(message => new InvalidOperationException(message)).Cast<Exception>().ToList();
            if (!completion.Outcome.Succeeded)
                errors.Insert(0, originalError ?? new InvalidOperationException(completion.Outcome.Error ?? "Processing failed."));
            throw new AggregateException($"Source outcome notification failed. New runs are blocked to prevent resending data. After resolving the issue, POST /api/flows/{Uri.EscapeDataString(pipeline.Id)}/source-outcomes/retry to retry notifications only.", errors);
        }
        await PersistSourceCompletionAsync(pipeline, context, completion, context.SourceReceipts.Count, 0,
            timeProvider.GetUtcNow(), null, cancellationToken).ConfigureAwait(false);
        if (completion.Outcome.Succeeded && completion.CheckpointFlowId is { } checkpointFlow && completion.CheckpointCorrelationKey is { } checkpointKey)
            await orchestrationStateStore.DeleteAsync(checkpointFlow, checkpointKey, cancellationToken).ConfigureAwait(false);
        await flowRetryStateStore.DeleteAllForExecutionAsync(pipeline.Id, context.ExecutionId, cancellationToken).ConfigureAwait(false);
        if (completion.ThrowProcessingFailure)
        {
            if (originalError is not null) ExceptionDispatchInfo.Capture(originalError).Throw();
            throw new InvalidOperationException(completion.Outcome.Error ?? "Processing failed before source notification.");
        }
        return new FlowExecutionResult(pipeline.Id, context.StartedAt, timeProvider.GetUtcNow(), completion.PayloadCount,
            completion.DeliverModules, FlowExecutionOutcome.Completed, completion.Outcome.Error,
            completion.Responses.Count > 0 ? RestoreBatch(completion.Responses).Payloads : null);
    }

    private Task PersistSourceCompletionAsync(PipelineDefinition pipeline, FlowExecutionContext context, FlowSourceCompletion completion,
        int index, int attempts, DateTimeOffset next, string? error, CancellationToken cancellationToken)
        => flowRetryStateStore.UpsertAsync(new FlowRetryState
        {
            FlowId = pipeline.Id, ExecutionId = context.ExecutionId, ExecutionStartedAt = context.StartedAt,
            StageId = SourceOutcomeStage, AttemptsMade = attempts, NextAttemptAt = next, LastError = error,
            SourceReceipts = context.SourceReceipts.ToList(), DeliveryFailures = context.DeliveryFailures.ToList(),
            SourceCompletion = completion, SourceReceiptIndex = index
        }, cancellationToken);
}
