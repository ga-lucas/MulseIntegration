using System.Buffers.Binary;
using System.Text.Json;

namespace Mulse.WorkerProtocol;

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
    IReadOnlyDictionary<string, string>? Settings = null);

public static class WorkerProtocol
{
    public const int Version = 1;
    public const int MaxFrameBytes = 64 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task WriteAsync(Stream stream, WorkerMessage message, CancellationToken cancellationToken)
    {
        ValidateMessage(message);
        var payload = JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions);
        if (payload.Length > MaxFrameBytes) throw new InvalidDataException("Worker protocol frame exceeds its size limit.");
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
            ValidateMessage(message);
            return message;
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Worker protocol message is not valid JSON.", exception);
        }
    }

    private static void ValidateMessage(WorkerMessage message)
    {
        if (string.IsNullOrWhiteSpace(message.Type) || message.Type.Length > 64
            || message.Token is { Length: > 128 } || message.FlowId is { Length: > 256 }
            || message.Generation is { Length: > 64 } || message.RequestId is { Length: > 64 }
            || message.JournalPipe is { Length: > 128 } || message.ExecutionId is { Length: > 256 }
            || message.Stage is { Length: > 1024 } || message.State is { Length: > 32 }
            || message.Detail is { Length: > 4096 } || message.ProcessId is <= 0
            || message.ModuleId is { Length: > 256 } || message.Settings is { Count: > 256 }
            || message.Settings?.Any(entry => string.IsNullOrWhiteSpace(entry.Key) || entry.Key.Length > 256
                || entry.Value is null || entry.Value.Length > 4096) == true)
            throw new InvalidDataException("Worker control message contains invalid or oversized fields.");
    }
}
