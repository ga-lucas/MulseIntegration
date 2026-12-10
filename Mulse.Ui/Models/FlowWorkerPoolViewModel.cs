namespace Mulse.Ui.Models;

public sealed record FlowWorkerStatusViewModel(string FlowId, string State, int? ProcessId, int ConsecutiveFailures,
    DateTimeOffset? RetryAfter, string? Error);

public sealed record FlowWorkerPoolViewModel(bool Enabled, int MaxWorkers, int MaxTrackedFlows, int AllocatedWorkers,
    int TrackedFlows, IReadOnlyList<FlowWorkerStatusViewModel> Workers);
