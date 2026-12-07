namespace Mulse.Modules.Execution;

/// <summary>Restores the execution context recorded in a retry continuation.</summary>
public static class FlowRetryContext
{
    public static FlowExecutionContext Restore(FlowRetryState retry, string flowId, IReadOnlyList<FetchProcessingReceipt> pendingSourceReceipts)
    {
        ArgumentNullException.ThrowIfNull(retry);
        ArgumentException.ThrowIfNullOrWhiteSpace(flowId);
        ArgumentNullException.ThrowIfNull(pendingSourceReceipts);
        if (!flowId.Equals(retry.FlowId, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The resolved flow does not match the retry.", nameof(flowId));
        var context = new FlowExecutionContext(flowId, retry.ExecutionId, retry.ExecutionStartedAt)
        {
            PendingSourceReceipts = pendingSourceReceipts
        };
        foreach (var receipt in retry.SourceReceipts) context.RegisterSourceReceipt(receipt);
        foreach (var failure in retry.DeliveryFailures) context.RecordDeliveryFailure(failure);
        context.CaptureResponse(new IntegrationBatch(retry.Responses.Select(snapshot => new IntegrationPayload(
            snapshot.Name, BinaryData.FromBytes(Convert.FromBase64String(snapshot.ContentBase64)), snapshot.ContentType,
            new Dictionary<string, string>(snapshot.Metadata, StringComparer.OrdinalIgnoreCase))).ToArray()));
        if (retry.CheckpointFlowId is { } checkpointFlowId && retry.CheckpointCorrelationKey is { } correlationKey)
            context.MarkCheckpointForCompletion(checkpointFlowId, correlationKey);
        return context;
    }
}
