using System.Buffers.Binary;

namespace PclIO.Formats.E57;

/// <summary>Writes logical bytes as checksum-protected E57 pages.</summary>
internal sealed class E57PageWriter(Stream stream)
{
    public const int PageSize = 1024;
    private const int PayloadSize = PageSize - sizeof(uint);
    private readonly byte[] _page = new byte[PageSize];
    private int _used;

    public static long Physical(long offset) => checked(offset / PayloadSize * PageSize + offset % PayloadSize);
    public static long Length(long logicalLength) => checked((logicalLength + PayloadSize - 1) / PayloadSize * PageSize);

    public void Write(ReadOnlySpan<byte> bytes)
    {
        while (!bytes.IsEmpty)
        {
            int n = Math.Min(bytes.Length, PayloadSize - _used);
            bytes[..n].CopyTo(_page.AsSpan(_used));
            _used += n;
            bytes = bytes[n..];
            if (_used == PayloadSize) Flush();
        }
    }

    public void Finish()
    {
        if (_used == 0) return;
        _page.AsSpan(_used, PayloadSize - _used).Clear();
        Flush();
    }

    private void Flush()
    {
        BinaryPrimitives.WriteUInt32BigEndian(_page.AsSpan(PayloadSize),
            E57StreamReader.Crc32C.Compute(_page.AsSpan(0, PayloadSize)));
        stream.Write(_page);
        _used = 0;
    }
}
