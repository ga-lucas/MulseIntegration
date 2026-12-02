using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mulse.WorkerProtocol;

public sealed record WorkerReceiptRetry(
    [property: JsonRequired] int? MaxAttempts,
    [property: JsonRequired] long DelayTicks,
    [property: JsonRequired] int Backoff,
    [property: JsonRequired] long? MaxDelayTicks);

public sealed record WorkerSourceReceipt(
    string Id,
    string FetchNodeId,
    string Module,
    [property: JsonRequired] string? Name,
    IReadOnlyDictionary<string, string> Settings,
    [property: JsonRequired] bool SettingsCaseInsensitive,
    [property: JsonRequired] WorkerReceiptRetry? Retry,
    IReadOnlyDictionary<string, string> Data,
    [property: JsonRequired] bool DataCaseInsensitive);

public sealed record WorkerStageStep(
    [property: JsonRequired] string? Name,
    [property: JsonRequired] WorkerReceiptRetry? Retry,
    [property: JsonRequired] bool SettingsCaseInsensitive);

public sealed record WorkerStageContext(
    IReadOnlyDictionary<string, string>? OrchestrationState = null,
    string? InstanceId = null,
    string? CorrelationKey = null,
    string? Bookmark = null,
    bool IsResumed = false,
    string? SuspensionReason = null,
    string? CheckpointFlowId = null,
    string? CheckpointCorrelationKey = null,
    IReadOnlyList<string>? DeliveryFailures = null,
    IReadOnlyList<WorkerSourceReceipt>? SourceReceipts = null,
    IReadOnlyList<WorkerSourceReceipt>? PendingSourceReceipts = null);

public sealed record WorkerMessage(
    string Type,
    int Version,
    string? Token = null,
    int? ProcessId = null,
    string? FlowId = null,
    string? Generation = null,
    string? RequestId = null,
    string? JournalPipe = null,
    string? ExecutionId = null,
    string? Stage = null,
    string? State = null,
    string? Detail = null,
    DateTimeOffset? StartedAt = null,
    string? ModuleId = null,
    IReadOnlyDictionary<string, string>? Settings = null,
    string? PackageId = null,
    string? PackageGeneration = null,
    string? PackageAssemblyPath = null,
    WorkerStageContext? StageContext = null,
    WorkerStageStep? Step = null);

public static class WorkerProtocol
{
    public const int Version = 7;
    public const int MaxFrameBytes = 64 * 1024;
    public const int MaxDeliveryFailures = 128;
    public const int MaxDeliveryFailureLength = 4096;
    public const int MaxSourceReceipts = 128;
    public const int MaxReceiptEntries = 128;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static void ValidateMessage(WorkerMessage message) => _ = SerializeMessage(message);

    private static byte[] SerializeMessage(WorkerMessage message)
    {
        ValidateFields(message);
        using var buffer = new BoundedJsonStream(MaxFrameBytes, "Worker protocol frame exceeds its size limit.");
        JsonSerializer.Serialize(buffer, message, JsonOptions);
        return buffer.ToArray();
    }

    public static async Task WriteAsync(Stream stream, WorkerMessage message, CancellationToken cancellationToken)
    {
        var payload = SerializeMessage(message);
        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(header, payload.Length);
        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<WorkerMessage> ReadAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header = new byte[sizeof(int)];
        await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length is <= 0 or > MaxFrameBytes) throw new InvalidDataException("Worker protocol frame has an invalid size.");
        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        try
        {
            var message = JsonSerializer.Deserialize<WorkerMessage>(payload, JsonOptions);
            if (message is null) throw new InvalidDataException("Worker protocol message is empty.");
            ValidateFields(message);
            return message;
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Worker protocol message is not valid JSON.", exception);
        }
    }

    private static void ValidateFields(WorkerMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var context = message.StageContext;
        if (context is not null &&
            (context.OrchestrationState is { Count: > 128 }
             || context.OrchestrationState?.Any(entry => string.IsNullOrWhiteSpace(entry.Key) || entry.Key.Length > 256
                 || entry.Value is null || entry.Value.Length > 4096) == true
             || (context.OrchestrationState is not null && context.OrchestrationState.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != context.OrchestrationState.Count)
             || context.InstanceId is { Length: > 1024 } || context.CorrelationKey is { Length: > 1024 }
             || context.Bookmark is { Length: > 1024 } || context.SuspensionReason is { Length: > 4096 }
             || context.CheckpointFlowId is { Length: > 256 } || context.CheckpointCorrelationKey is { Length: > 1024 }
             || (context.InstanceId is null) != (context.CorrelationKey is null)
             || (context.InstanceId is null) != (context.Bookmark is null)
             || (context.InstanceId is null && context.IsResumed)
             || (context.CheckpointFlowId is null) != (context.CheckpointCorrelationKey is null)
             || context.DeliveryFailures is { Count: > MaxDeliveryFailures }
             || context.DeliveryFailures?.Any(failure => failure is null || failure.Length > MaxDeliveryFailureLength) == true))
            throw new InvalidDataException("Worker stage context contains invalid or oversized fields.");
        if (context is not null)
        {
            ValidateReceipts(context.SourceReceipts, requireUniqueIds: true);
            ValidateReceipts(context.PendingSourceReceipts, requireUniqueIds: false);
        }
        if (string.IsNullOrWhiteSpace(message.Type) || message.Type.Length > 64
            || message.Token is { Length: > 128 } || message.FlowId is { Length: > 256 }
            || message.Generation is { Length: > 64 } || message.RequestId is { Length: > 64 }
            || message.JournalPipe is { Length: > 128 } || message.ExecutionId is { Length: > 256 }
            || message.Stage is { Length: > 1024 } || message.State is { Length: > 32 }
            || message.Detail is { Length: > 4096 } || message.ProcessId is <= 0
            || message.ModuleId is { Length: > 256 } || message.Settings is { Count: > 256 }
            || message.Settings?.Any(entry => string.IsNullOrWhiteSpace(entry.Key) || entry.Key.Length > 256
                || entry.Value is null || entry.Value.Length > 4096) == true
            || (message.Settings is not null && (message.Step?.SettingsCaseInsensitive ?? true)
                && message.Settings.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != message.Settings.Count)
            || message.Step?.Name is { Length: > 1024 }
            || message.PackageId is { Length: > 256 } || message.PackageGeneration is { Length: > 128 }
            || message.PackageAssemblyPath is { Length: > 4096 })
            throw new InvalidDataException("Worker control message contains invalid or oversized fields.");
    }

    private static void ValidateReceipts(IReadOnlyList<WorkerSourceReceipt>? receipts, bool requireUniqueIds)
    {
        if (receipts is null) return;
        if (receipts.Count > MaxSourceReceipts) throw new InvalidDataException("Worker stage has too many source receipts.");
        var ids = requireUniqueIds ? new HashSet<string>(StringComparer.Ordinal) : null;
        foreach (var receipt in receipts)
        {
            if (receipt is null || string.IsNullOrWhiteSpace(receipt.Id) || receipt.Id.Length > 1024
                || string.IsNullOrWhiteSpace(receipt.FetchNodeId) || receipt.FetchNodeId.Length > 256
                || string.IsNullOrWhiteSpace(receipt.Module) || receipt.Module.Length > 256
                || receipt.Name is { Length: > 1024 } || (ids is not null && !ids.Add(receipt.Id)))
                throw new InvalidDataException("Worker source receipt identity is invalid.");
            ValidateReceiptDictionary(receipt.Settings, receipt.SettingsCaseInsensitive);
            ValidateReceiptDictionary(receipt.Data, receipt.DataCaseInsensitive);
        }
    }

    private static void ValidateReceiptDictionary(IReadOnlyDictionary<string, string>? values, bool caseInsensitive)
    {
        if (values is null || values.Count > MaxReceiptEntries
            || values.Any(entry => string.IsNullOrWhiteSpace(entry.Key) || entry.Key.Length > 256
                || entry.Value is null || entry.Value.Length > 4096)
            || (caseInsensitive && values.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != values.Count))
            throw new InvalidDataException("Worker source receipt contains invalid or oversized entries.");
    }
}
