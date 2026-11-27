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
    bool ReplaySafe = false);

public static class WorkerJournalProtocol
{
    public const int Version = 1;
    public const int MaxFrameBytes = 64 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    public static async Task WriteAsync(Stream stream, WorkerJournalMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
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
            return JsonSerializer.Deserialize<WorkerJournalMessage>(payload, JsonOptions)
                ?? throw new InvalidDataException("Worker journal message is empty.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Worker journal message is not valid JSON.", exception);
        }
    }
}
