using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mulse.WorkerProtocol;

public sealed record WorkerPayloadDescriptor(string Name, string ContentType, long Length, IReadOnlyDictionary<string, string> Metadata,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool MetadataCaseInsensitive = false);

public sealed record WorkerBatchEnvelope(IReadOnlyList<WorkerPayloadDescriptor> Payloads, IReadOnlyDictionary<string, string>? SourceReceipt = null);

public static class WorkerBatchProtocol
{
    public const int MaxEnvelopeBytes = 1024 * 1024;
    public const int MaxPayloadCount = 10_000;
    public const int MaxMetadataEntries = 256;
    public const int MaxMetadataKeyLength = 256;
    public const int MaxMetadataValueLength = 4096;
    public const long MaxBatchBytes = 64L * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static void ValidateEnvelope(WorkerBatchEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        _ = SerializeEnvelope(envelope);
    }

    public static bool AreEquivalent(WorkerBatchEnvelope first, WorkerBatchEnvelope second)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        Validate(first);
        Validate(second);
        return first.Payloads.Count == second.Payloads.Count
            && first.Payloads.Zip(second.Payloads).All(pair =>
                pair.First.Name == pair.Second.Name
                && pair.First.ContentType == pair.Second.ContentType
                && pair.First.Length == pair.Second.Length
                && pair.First.MetadataCaseInsensitive == pair.Second.MetadataCaseInsensitive
                && MetadataEquals(pair.First.Metadata, pair.Second.Metadata))
            && (first.SourceReceipt is null
                ? second.SourceReceipt is null
                : second.SourceReceipt is not null && MetadataEquals(first.SourceReceipt, second.SourceReceipt));
    }

    public static async Task WriteEnvelopeAsync(Stream destination, WorkerBatchEnvelope envelope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(envelope);
        if (!destination.CanWrite) throw new ArgumentException("The destination must be writable.", nameof(destination));
        var payload = SerializeEnvelope(envelope);
        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(header, payload.Length);
        await destination.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await destination.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<WorkerBatchEnvelope> ReadEnvelopeAsync(Stream source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!source.CanRead) throw new ArgumentException("The source must be readable.", nameof(source));
        var header = new byte[sizeof(int)];
        await source.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length is <= 0 or > MaxEnvelopeBytes) throw new InvalidDataException("Worker batch envelope has an invalid size.");
        var payload = new byte[length];
        await source.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        try
        {
            var envelope = JsonSerializer.Deserialize<WorkerBatchEnvelope>(payload, JsonOptions)
                ?? throw new InvalidDataException("Worker batch envelope is empty.");
            Validate(envelope);
            return envelope;
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Worker batch envelope is not valid JSON.", exception);
        }
    }

    public static async Task WritePayloadsAsync(Stream destination, IReadOnlyList<Stream> payloads,
        WorkerBatchEnvelope envelope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(payloads);
        ArgumentNullException.ThrowIfNull(envelope);
        Validate(envelope);
        if (payloads.Count != envelope.Payloads.Count) throw new ArgumentException("Payload streams do not match the envelope.", nameof(payloads));
        for (var index = 0; index < payloads.Count; index++)
            await WorkerPayloadTransfer.WriteAsync(destination, payloads[index], envelope.Payloads[index].Length, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads payload frames in descriptor order and verifies each descriptor length and digest.</summary>
    /// <remarks>All destination streams are untrusted until the entire batch has been read successfully; stage them before exposing content.</remarks>
    public static async Task ReadPayloadsAsync(Stream source, IReadOnlyList<Stream> destinations,
        WorkerBatchEnvelope envelope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destinations);
        ArgumentNullException.ThrowIfNull(envelope);
        Validate(envelope);
        if (destinations.Count != envelope.Payloads.Count) throw new ArgumentException("Payload destinations do not match the envelope.", nameof(destinations));
        for (var index = 0; index < destinations.Count; index++)
            await WorkerPayloadTransfer.ReadAsync(source, destinations[index], cancellationToken, envelope.Payloads[index].Length).ConfigureAwait(false);
    }

    private static byte[] SerializeEnvelope(WorkerBatchEnvelope envelope)
    {
        Validate(envelope);
        using var buffer = new BoundedJsonStream(MaxEnvelopeBytes, "Worker batch envelope exceeds its size limit.");
        JsonSerializer.Serialize(buffer, envelope, JsonOptions);
        return buffer.ToArray();
    }

    private static void Validate(WorkerBatchEnvelope envelope)
    {
        if (envelope.Payloads is null || envelope.Payloads.Count > MaxPayloadCount)
            throw new InvalidDataException("Worker batch has too many payloads or no payload list.");
        long totalBytes = 0;
        foreach (var payload in envelope.Payloads)
        {
            if (payload is null || string.IsNullOrWhiteSpace(payload.Name) || payload.Name.Length > 1024
                || string.IsNullOrWhiteSpace(payload.ContentType) || payload.ContentType.Length > 256
                || payload.Length is < 0 or > WorkerPayloadTransfer.MaxPayloadBytes || payload.Metadata is null)
                throw new InvalidDataException("Worker payload descriptor is invalid.");
            totalBytes = checked(totalBytes + payload.Length);
            if (totalBytes > MaxBatchBytes) throw new InvalidDataException("Worker batch exceeds its total payload limit.");
            ValidateMetadata(payload.Metadata);
            if (payload.MetadataCaseInsensitive && payload.Metadata.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != payload.Metadata.Count)
                throw new InvalidDataException("Worker payload metadata contains conflicting case-insensitive keys.");
        }
        if (envelope.SourceReceipt is not null) ValidateMetadata(envelope.SourceReceipt);
    }

    private static bool MetadataEquals(IReadOnlyDictionary<string, string> first, IReadOnlyDictionary<string, string> second)
        => first.Count == second.Count && first.All(entry => second.TryGetValue(entry.Key, out var value) && value == entry.Value);

    private static void ValidateMetadata(IReadOnlyDictionary<string, string> metadata)
    {
        if (metadata.Count > MaxMetadataEntries) throw new InvalidDataException("Worker metadata has too many entries.");
        foreach (var (key, value) in metadata)
            if (string.IsNullOrWhiteSpace(key) || key.Length > MaxMetadataKeyLength
                || value is null || value.Length > MaxMetadataValueLength)
                throw new InvalidDataException("Worker metadata entry is invalid or oversized.");
    }
}
