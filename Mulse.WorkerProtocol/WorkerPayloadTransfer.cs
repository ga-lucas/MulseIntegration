using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Mulse.WorkerProtocol;

public static class WorkerPayloadTransfer
{
    public const int ChunkBytes = 64 * 1024;
    public const long MaxPayloadBytes = 64L * 1024 * 1024;
    private const int HeaderBytes = sizeof(long);
    private const int DigestBytes = 32;

    public static async Task WriteAsync(Stream destination, Stream source, long length, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(source);
        if (!destination.CanWrite) throw new ArgumentException("The destination must be writable.", nameof(destination));
        if (!source.CanRead) throw new ArgumentException("The source must be readable.", nameof(source));
        if (length is < 0 or > MaxPayloadBytes) throw new InvalidDataException("Worker payload length exceeds its limit.");

        var header = new byte[HeaderBytes];
        BinaryPrimitives.WriteInt64BigEndian(header, length);
        await destination.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[ChunkBytes];
        var remaining = length;
        while (remaining > 0)
        {
            var count = (int)Math.Min(buffer.Length, remaining);
            await source.ReadExactlyAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
            hash.AppendData(buffer, 0, count);
            await destination.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
            remaining -= count;
        }
        await destination.WriteAsync(hash.GetHashAndReset(), cancellationToken).ConfigureAwait(false);
        await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads one bounded payload frame and validates its digest before reporting success.</summary>
    /// <remarks>Bytes written to <paramref name="destination"/> are untrusted if this method throws; stage them until validation succeeds.</remarks>
    public static async Task<long> ReadAsync(Stream source, Stream destination, CancellationToken cancellationToken, long? expectedLength = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        if (!source.CanRead) throw new ArgumentException("The source must be readable.", nameof(source));
        if (!destination.CanWrite) throw new ArgumentException("The destination must be writable.", nameof(destination));

        var header = new byte[HeaderBytes];
        await source.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt64BigEndian(header);
        if (length is < 0 or > MaxPayloadBytes) throw new InvalidDataException("Worker payload length exceeds its limit.");
        if (expectedLength is { } expected && length != expected)
            throw new InvalidDataException("Worker payload length does not match its descriptor.");

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[ChunkBytes];
        var remaining = length;
        while (remaining > 0)
        {
            var count = (int)Math.Min(buffer.Length, remaining);
            await source.ReadExactlyAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
            hash.AppendData(buffer, 0, count);
            await destination.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
            remaining -= count;
        }

        var expectedDigest = new byte[DigestBytes];
        await source.ReadExactlyAsync(expectedDigest, cancellationToken).ConfigureAwait(false);
        if (!CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), expectedDigest))
            throw new InvalidDataException("Worker payload digest does not match.");
        await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
        return length;
    }
}
