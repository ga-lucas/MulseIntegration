using Mulse.Modules.Execution;
using Mulse.Modules.Pipeline;
using Mulse.WorkerProtocol;

namespace Mulse.FlowWorker;

internal static class WorkerStageContextMapper
{
    public static FlowExecutionContext Create(string flowId, string executionId, DateTimeOffset startedAt, WorkerStageContext? snapshot)
    {
        if (snapshot is not null)
            Mulse.WorkerProtocol.WorkerProtocol.ValidateMessage(new WorkerMessage("context", Mulse.WorkerProtocol.WorkerProtocol.Version, StageContext: snapshot));
        var context = new FlowExecutionContext(flowId, executionId, startedAt)
        {
            PendingSourceReceipts = snapshot?.PendingSourceReceipts?.Select(ToReceipt).ToArray() ?? []
        };
        if (snapshot is null) return context;
        if (snapshot.SourceReceipts is not null)
            foreach (var receipt in snapshot.SourceReceipts) context.RegisterSourceReceipt(ToReceipt(receipt));
        if (snapshot.OrchestrationState is not null) context.ReplaceOrchestrationState(snapshot.OrchestrationState);
        if (snapshot.InstanceId is not null)
            context.SetOrchestrationInstance(snapshot.InstanceId, snapshot.CorrelationKey!, snapshot.Bookmark!, snapshot.IsResumed);
        if (snapshot.SuspensionReason is not null) context.Suspend(snapshot.SuspensionReason);
        if (snapshot.CheckpointFlowId is not null)
            context.MarkCheckpointForCompletion(snapshot.CheckpointFlowId, snapshot.CheckpointCorrelationKey!);
        if (snapshot.DeliveryFailures is not null)
            foreach (var failure in snapshot.DeliveryFailures) context.RecordDeliveryFailure(failure);
        return context;
    }

    public static WorkerStageContext Capture(FlowExecutionContext context)
    {
        if (context.CapturedResponses.Count != 0
            || (context.Disposition == FlowExecutionDisposition.Suspended && context.SuspensionReason is null))
            throw new NotSupportedException("The worker stage changed execution context fields that are not supported by this protocol.");
        if (context.DeliveryFailures.Count > Mulse.WorkerProtocol.WorkerProtocol.MaxDeliveryFailures
            || context.SourceReceipts.Count > Mulse.WorkerProtocol.WorkerProtocol.MaxSourceReceipts
            || context.PendingSourceReceipts.Count > Mulse.WorkerProtocol.WorkerProtocol.MaxSourceReceipts)
            throw new InvalidDataException("Worker stage context contains too many entries.");
        var snapshot = new WorkerStageContext(
            new Dictionary<string, string>(context.OrchestrationState, StringComparer.OrdinalIgnoreCase),
            context.OrchestrationInstanceId, context.OrchestrationCorrelationKey, context.OrchestrationBookmark,
            context.IsResumedOrchestration, context.Disposition == FlowExecutionDisposition.Suspended ? context.SuspensionReason : null,
            context.PendingCheckpointCompletion?.FlowId, context.PendingCheckpointCompletion?.CorrelationKey,
            context.DeliveryFailures.ToArray(), context.SourceReceipts.Select(FromReceipt).ToArray(),
            context.PendingSourceReceipts.Select(FromReceipt).ToArray());
        Mulse.WorkerProtocol.WorkerProtocol.ValidateMessage(new WorkerMessage("context", Mulse.WorkerProtocol.WorkerProtocol.Version, StageContext: snapshot));
        return snapshot;
    }

    private static WorkerSourceReceipt FromReceipt(FetchProcessingReceipt receipt)
    {
        if (receipt is null || receipt.Step is null || receipt.Step.Settings is null || receipt.Data is null)
            throw new InvalidDataException("Worker source receipt is incomplete.");
        var step = receipt.Step;
        if (step.Settings.Count > Mulse.WorkerProtocol.WorkerProtocol.MaxReceiptEntries
            || receipt.Data.Count > Mulse.WorkerProtocol.WorkerProtocol.MaxReceiptEntries)
            throw new InvalidDataException("Worker source receipt has too many entries.");
        var settingsCaseInsensitive = IsCaseInsensitive(step.Settings);
        var dataCaseInsensitive = IsCaseInsensitive(receipt.Data);
        var retry = FromRetry(step.Retry);
        return new WorkerSourceReceipt(receipt.Id, receipt.FetchNodeId, step.Module, step.Name,
            new Dictionary<string, string>(step.Settings, step.Settings.Comparer), settingsCaseInsensitive, retry,
            new Dictionary<string, string>(receipt.Data, receipt.Data.Comparer), dataCaseInsensitive);
    }

    private static bool IsCaseInsensitive(Dictionary<string, string> values)
    {
        if (values.Comparer.Equals(StringComparer.OrdinalIgnoreCase)) return true;
        if (values.Comparer.Equals(StringComparer.Ordinal) || values.Comparer.Equals(EqualityComparer<string>.Default)) return false;
        throw new NotSupportedException("Worker source receipt uses an unsupported dictionary comparer.");
    }

    private static WorkerReceiptRetry? FromRetry(RetryPolicyDefinition? retry) => retry is null ? null
        : new WorkerReceiptRetry(retry.MaxAttempts, retry.Delay.Ticks, (int)retry.Backoff, retry.MaxDelay?.Ticks);

    internal static RetryPolicyDefinition? ToRetry(WorkerReceiptRetry? retry) => retry is null ? null : new RetryPolicyDefinition
    {
        MaxAttempts = retry.MaxAttempts,
        Delay = TimeSpan.FromTicks(retry.DelayTicks),
        Backoff = (RetryBackoffKind)retry.Backoff,
        MaxDelay = retry.MaxDelayTicks is long ticks ? TimeSpan.FromTicks(ticks) : null
    };

    private static FetchProcessingReceipt ToReceipt(WorkerSourceReceipt receipt)
    {
        return new FetchProcessingReceipt(receipt.Id, receipt.FetchNodeId, new ModuleStepDefinition
        {
            Module = receipt.Module,
            Name = receipt.Name,
            Settings = new Dictionary<string, string>(receipt.Settings, receipt.SettingsCaseInsensitive ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal),
            Retry = ToRetry(receipt.Retry)
        }, new Dictionary<string, string>(receipt.Data, receipt.DataCaseInsensitive ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal));
    }
}
