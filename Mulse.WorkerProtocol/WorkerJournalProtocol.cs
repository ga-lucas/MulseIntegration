using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mulse.WorkerProtocol;

public sealed record WorkerJournalMessage(
    string Type,
    int Version,
    long Sequence,
    string? Token = null,
    string? FlowId = null,
    string? ExecutionId = null,
    string? Generation = null,
    string? Stage = null,
    string? State = null,
    string? Detail = null,
    bool ReplaySafe = false,
    bool HasBatch = false,
    WorkerDeliveryAction? DeliveryAction = null,
    bool ExpectsResponse = false,
    Guid? IntentId = null);

public sealed record WorkerDeliveryAction(
    string Module,
    string? Name,
    IReadOnlyDictionary<string, string> Settings,
    bool SettingsCaseInsensitive,
    WorkerReceiptRetry? Retry,
    bool RequireConfirmation);

public sealed record WorkerDeliveryIntent(Guid Id, string State);

public sealed class WorkerDeliveryIntentHeldException()
    : InvalidOperationException("The persisted delivery intent is uncertain; the destination was not invoked.");

public static class WorkerJournalProtocol
{
    public const int Version = 4;
    public const int MaxFrameBytes = 64 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    public static async Task WriteAsync(Stream stream, WorkerJournalMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        Validate(message);
        var payload = JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions);
        if (payload.Length > MaxFrameBytes) throw new InvalidDataException("Worker journal frame exceeds its size limit.");
        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(header, payload.Length);
        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<WorkerJournalMessage> ReadAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header = new byte[sizeof(int)];
        await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length is <= 0 or > MaxFrameBytes) throw new InvalidDataException("Worker journal frame has an invalid size.");
        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        try
        {
            var message = JsonSerializer.Deserialize<WorkerJournalMessage>(payload, JsonOptions)
                ?? throw new InvalidDataException("Worker journal message is empty.");
            Validate(message);
            return message;
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Worker journal message is not valid JSON.", exception);
        }
    }

    public static void ValidateDeliveryAction(WorkerDeliveryAction action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (string.IsNullOrWhiteSpace(action.Module) || action.Module.Length > 256
            || action.Name is { Length: > 1024 } || action.Settings is null || action.Settings.Count > 128
            || action.Settings.Any(entry => string.IsNullOrWhiteSpace(entry.Key) || entry.Key.Length > 256
                || entry.Value is null || entry.Value.Length > 4096)
            || (action.SettingsCaseInsensitive && action.Settings.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != action.Settings.Count)
            || action.Retry is { } retry && (retry.MaxAttempts is < 1 || retry.DelayTicks < 0
                || retry.MaxDelayTicks is < 0 || retry.Backoff is < 0 or > 2))
            throw new InvalidDataException("Worker delivery action contains invalid or oversized fields.");
    }

    private static void Validate(WorkerJournalMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (string.IsNullOrWhiteSpace(message.Type) || message.Type.Length > 32
            || message.Sequence < 0 || message.Token is { Length: > 128 }
            || message.FlowId is { Length: > 256 } || message.ExecutionId is { Length: > 256 }
            || message.Generation is { Length: > 64 } || message.Stage is { Length: > 1024 }
            || message.State is { Length: > 32 } || message.Detail is { Length: > 4096 })
            throw new InvalidDataException("Worker journal message contains invalid or oversized fields.");
        if (message.DeliveryAction is { } action) ValidateDeliveryAction(action);
    }
}
