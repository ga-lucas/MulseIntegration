using Microsoft.Extensions.Options;
using Mulse.Modules;

namespace Service.Triggers;

/// <summary>
/// Polls persisted due retries and resumes at most one per flow, subject to the processing execution limit.
/// </summary>
public sealed class RetryDrivenFlowService(
    IFlowRuntime flowRuntime,
    IFlowRetryStateStore flowRetryStateStore,
    TimeProvider timeProvider,
    ILogger<RetryDrivenFlowService> logger,
    FlowJournal? journal = null,
    ProcessingCoordinator? processing = null,
    IOptions<ProcessingOptions>? options = null) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private readonly Dictionary<string, Task> _active = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _nextExecutionOffsets = new(StringComparer.OrdinalIgnoreCase);
    private readonly int _limit = options?.Value.MaxConcurrentExecutions ?? new ProcessingOptions().MaxConcurrentExecutions;
    private int _nextRetryOffset;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_limit < 1) throw new InvalidOperationException("The retry driver requires a positive execution limit.");
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    foreach (var flowId in _active.Where(entry => entry.Value.IsCompleted).Select(entry => entry.Key).ToArray())
                        _active.Remove(flowId);
                    if (processing?.IsAccepting != false && _active.Count < _limit)
                        await ResumeDueRetriesAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(exception, "Retry driver poll failed unexpectedly; will retry on the next poll.");
                }

                await Task.Delay(PollInterval, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            await Task.WhenAll(_active.Values).ConfigureAwait(false);
        }
    }

    private async Task ResumeDueRetriesAsync(CancellationToken stoppingToken)
    {
        var now = timeProvider.GetUtcNow();
        var pendingRetries = await flowRetryStateStore.GetAllAsync(stoppingToken).ConfigureAwait(false);
        var dueRetries = pendingRetries.Where(retry => retry.SourceCompletion?.NotificationsExhausted != true && retry.NextAttemptAt <= now)
            .GroupBy(retry => retry.FlowId, StringComparer.OrdinalIgnoreCase).ToArray();
        var dueFlows = dueRetries.Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var flowId in _nextExecutionOffsets.Keys.Where(flowId => !dueFlows.Contains(flowId)).ToArray())
            _nextExecutionOffsets.Remove(flowId);
        if (dueRetries.Length == 0) return;
        var start = _nextRetryOffset % dueRetries.Length;
        for (var visited = 0; visited < dueRetries.Length && _active.Count < _limit; visited++)
        {
            if (stoppingToken.IsCancellationRequested || processing?.IsAccepting == false) return;
            var index = (start + visited) % dueRetries.Length;
            var group = dueRetries[index];
            _nextRetryOffset = (index + 1) % dueRetries.Length;
            if (_active.ContainsKey(group.Key)) continue;
            var retries = group.ToArray();
            var retryIndex = _nextExecutionOffsets.GetValueOrDefault(group.Key) % retries.Length;
            _nextExecutionOffsets[group.Key] = (retryIndex + 1) % retries.Length;
            _active.Add(group.Key, Task.Run(() => ResumeRetryAsync(retries[retryIndex], stoppingToken)));
        }
    }

    private async Task ResumeRetryAsync(FlowRetryState retryState, CancellationToken stoppingToken)
    {
        try
        {
            stoppingToken.ThrowIfCancellationRequested();
            if (journal is not null && await journal.IsDeliveryHeldAsync(retryState.ExecutionId, stoppingToken).ConfigureAwait(false)) return;
            stoppingToken.ThrowIfCancellationRequested();
            var result = await flowRuntime.ResumeRetryAsync(retryState, stoppingToken).ConfigureAwait(false);
            if (result is not null)
                logger.LogInformation("Resumed flow {FlowId} execution {ExecutionId} stage {StageId}: outcome {Outcome}.",
                    retryState.FlowId, retryState.ExecutionId, retryState.StageId, result.Outcome);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (AdmissionRejectedException) when (processing?.IsAccepting == false) { }
        catch (Exception exception)
        {
            logger.LogError(exception, "Unexpected error resuming flow {FlowId} execution {ExecutionId} stage {StageId}.",
                retryState.FlowId, retryState.ExecutionId, retryState.StageId);
        }
    }
}
