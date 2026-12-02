namespace Mulse.WorkerProtocol;

internal sealed class BoundedJsonStream(int maximumBytes, string errorMessage) : MemoryStream
{
    public override void Write(byte[] buffer, int offset, int count)
    {
        if (count > maximumBytes - Length) throw new InvalidDataException(errorMessage);
        base.Write(buffer, offset, count);
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length > maximumBytes - Length) throw new InvalidDataException(errorMessage);
        base.Write(buffer);
    }
}
