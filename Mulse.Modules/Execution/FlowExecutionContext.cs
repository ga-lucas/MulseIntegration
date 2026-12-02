namespace Mulse.Modules.Execution;

public sealed class FlowExecutionContext
{
    private readonly Dictionary<string, string> _orchestrationState = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<FetchProcessingReceipt> _sourceReceipts = [];
    private readonly List<string> _deliveryFailures = [];
    private readonly AsyncLocal<FlowWorkTracker?> _stageWork = new();
    private readonly FlowWorkTracker _executionWork = new();

    public IReadOnlyList<FetchProcessingReceipt> SourceReceipts => _sourceReceipts;
    public IReadOnlyList<string> DeliveryFailures => _deliveryFailures;

    /// <summary>Sources already held by suspended checkpoints, not participants in this execution unless resumed.</summary>
    public IReadOnlyList<FetchProcessingReceipt> PendingSourceReceipts { get; init; } = [];

    public void RegisterSourceReceipt(FetchProcessingReceipt receipt)
    {
        if (!_sourceReceipts.Any(existing => existing.Id == receipt.Id)) _sourceReceipts.Add(receipt);
    }

    public void RecordDeliveryFailure(string failure) => _deliveryFailures.Add(failure);

    public FlowExecutionContext(string flowId, string executionId, DateTimeOffset startedAt)
    {
        FlowId = flowId;
        ExecutionId = executionId;
        StartedAt = startedAt;
    }

    public string FlowId { get; }

    public string ExecutionId { get; }

    public DateTimeOffset StartedAt { get; }

    /// <summary>
    /// Cooperative work registered by plugins. Register before launching work and capture this tracker when
    /// execution context propagation is suppressed. Unregistered work and destination outcomes are not independently verified.
    /// </summary>
    public FlowWorkTracker Work => _stageWork.Value ?? _executionWork;

    internal StageWorkScope BeginStageWork()
    {
        var previous = _stageWork.Value;
        var tracker = new FlowWorkTracker();
        _stageWork.Value = tracker;
        return new StageWorkScope(this, tracker, previous);
    }

    internal sealed class StageWorkScope(FlowExecutionContext context, FlowWorkTracker tracker, FlowWorkTracker? previous) : IDisposable
    {
        public FlowWorkTracker Tracker { get; } = tracker;
        public void Dispose() => context._stageWork.Value = previous;
    }

    internal void MarkStageWorkUncertain() => _executionWork.RegisterWork().MarkUncertain();

    public FlowExecutionDisposition Disposition { get; private set; } = FlowExecutionDisposition.Continue;

    public string? SuspensionReason { get; private set; }

    public string? OrchestrationInstanceId { get; private set; }

    public string? OrchestrationCorrelationKey { get; private set; }

    public string? OrchestrationBookmark { get; private set; }

    public bool IsResumedOrchestration { get; private set; }

    public IReadOnlyDictionary<string, string> OrchestrationState => _orchestrationState;

    public (string FlowId, string CorrelationKey)? PendingCheckpointCompletion { get; private set; }

    private readonly List<IntegrationPayload> _capturedResponses = [];

    /// <summary>Synchronous reply payloads captured from request-response deliver modules (e.g. a two-way WCF port). Empty for fire-and-forget flows.</summary>
    public IReadOnlyList<IntegrationPayload> CapturedResponses => _capturedResponses;

    public void CaptureResponse(IntegrationBatch response)
    {
        _capturedResponses.AddRange(response.Payloads);
    }

    public void SetOrchestrationInstance(string instanceId, string correlationKey, string bookmark, bool isResumed)
    {
        OrchestrationInstanceId = instanceId;
        OrchestrationCorrelationKey = correlationKey;
        OrchestrationBookmark = bookmark;
        IsResumedOrchestration = isResumed;
    }

    public void ReplaceOrchestrationState(IReadOnlyDictionary<string, string> values)
    {
        _orchestrationState.Clear();
        foreach (var entry in values)
        {
            _orchestrationState[entry.Key] = entry.Value;
        }
    }

    public void Suspend(string reason)
    {
        Disposition = FlowExecutionDisposition.Suspended;
        SuspensionReason = reason;
    }

    public void MarkCheckpointForCompletion(string flowId, string correlationKey)
    {
        PendingCheckpointCompletion = (flowId, correlationKey);
    }
}
