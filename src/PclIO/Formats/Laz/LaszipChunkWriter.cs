using System.Buffers.Binary;

namespace PclIO.Formats.Laz;

/// <summary>
/// Writes LAS point records as LASzip compressed point data: the chunk table offset, chunks of
/// <see cref="ChunkSize"/> points and the chunk table (LAZ specification 1.4, clause 10). Point format 2 uses the
/// pointwise chunked compressor (2) with POINT10 and RGB12 version 2; formats 6 to 8 the layered chunked compressor (3)
/// with Point14, RGB14 and RGBNIR14 version 3. The output stream does not need to be seekable: when it is not, the chunk
/// table offset is written after the table, as LASzip does for streams.
/// </summary>
internal sealed class LaszipChunkWriter
{
    /// <summary>Points in every chunk but the last.</summary>
    public const uint ChunkSize = 50_000;

    private const int Point14Size = 30;

    // Byte ranges of the record that each Point14 layer after the first codes, and the bits that count: the flags layer
    // leaves out the scanner channel, which the first layer codes.
    private static readonly (int Offset, int Length, int Mask)[] Point14Fields =
    [
        (0, 0, 0), (8, 4, 0xFF), (16, 1, 0xFF), (15, 1, 0xCF), (12, 2, 0xFF), (18, 2, 0xFF), (17, 1, 0xFF), (20, 2, 0xFF), (22, 8, 0xFF),
    ];

    private readonly Stream _output;
    private readonly int _pointFormat;
    private readonly int _recordLength;
    private readonly int _rgbSize;
    private readonly long _pointDataOffset;
    private readonly long _offsetFieldPosition;
    private readonly List<uint> _chunkBytes = [];
    private readonly byte[] _first;
    private long _written;
    private int _pointsInChunk;

    // Pointwise chunk state
    private LaszipArithmeticEncoder? _encoder;
    private LaszipPoint10Compressor? _point10;
    private LaszipRgb12Compressor? _rgb12;

    // Layered chunk state
    private LaszipArithmeticEncoder[]? _layers;
    private LaszipArithmeticEncoder? _rgbLayer, _nirLayer;
    private LaszipPoint14Compressor? _point14;
    private LaszipRgbNir14Compressor? _rgb14;
    private readonly bool[] _changed = new bool[11];

    /// <summary>Writes the chunk table offset; <paramref name="pointDataOffset"/> is where it starts in the file.</summary>
    public LaszipChunkWriter(Stream output, int pointFormat, int recordLength, long pointDataOffset)
    {
        if (pointFormat is not (2 or 6 or 7 or 8)) throw new ArgumentOutOfRangeException(nameof(pointFormat));
        _output = output;
        _pointFormat = pointFormat;
        _recordLength = recordLength;
        _rgbSize = pointFormat switch { 7 => 6, 8 => 8, _ => 0 };
        _pointDataOffset = pointDataOffset;
        _first = new byte[recordLength];
        _offsetFieldPosition = output.CanSeek ? output.Position : -1;

        // -1 asks the reader to take the offset from the last 8 bytes of the file, unless it is patched at the end
        Span<byte> offset = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(offset, -1);
        _output.Write(offset);
        _written = 8;
    }

    /// <summary>The payload of the LASzip variable length record (user "laszip encoded", record 22204).</summary>
    public static byte[] LaszipRecord(int pointFormat)
    {
        (ushort Type, ushort Size, ushort Version)[] items = pointFormat switch
        {
            2 => [((ushort)LaszipItemType.Point10, 20, 2), ((ushort)LaszipItemType.Rgb12, 6, 2)],
            6 => [((ushort)LaszipItemType.Point14, Point14Size, 3)],
            7 => [((ushort)LaszipItemType.Point14, Point14Size, 3), ((ushort)LaszipItemType.Rgb14, 6, 3)],
            8 => [((ushort)LaszipItemType.Point14, Point14Size, 3), ((ushort)LaszipItemType.RgbNir14, 8, 3)],
            _ => throw new ArgumentOutOfRangeException(nameof(pointFormat)),
        };

        byte[] vlr = new byte[34 + (items.Length * 6)];
        BinaryPrimitives.WriteUInt16LittleEndian(vlr, (ushort)(pointFormat == 2 ? 2 : 3)); // pointwise or layered chunked
        BinaryPrimitives.WriteUInt16LittleEndian(vlr.AsSpan(2), 0); // arithmetic coder
        vlr[4] = 3; // LASzip 3.4 revision 3, the release the specification describes
        vlr[5] = 4;
        BinaryPrimitives.WriteUInt16LittleEndian(vlr.AsSpan(6), 3);
        BinaryPrimitives.WriteUInt32LittleEndian(vlr.AsSpan(8), 0); // options
        BinaryPrimitives.WriteUInt32LittleEndian(vlr.AsSpan(12), ChunkSize);
        BinaryPrimitives.WriteInt64LittleEndian(vlr.AsSpan(16), -1); // no special extended records
        BinaryPrimitives.WriteInt64LittleEndian(vlr.AsSpan(24), -1);
        BinaryPrimitives.WriteUInt16LittleEndian(vlr.AsSpan(32), (ushort)items.Length);
        for (int i = 0; i < items.Length; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(vlr.AsSpan(34 + (i * 6)), items[i].Type);
            BinaryPrimitives.WriteUInt16LittleEndian(vlr.AsSpan(36 + (i * 6)), items[i].Size);
            BinaryPrimitives.WriteUInt16LittleEndian(vlr.AsSpan(38 + (i * 6)), items[i].Version);
        }

        return vlr;
    }

    /// <summary>Adds one LAS point record of the writer's format.</summary>
    public void Add(ReadOnlySpan<byte> record)
    {
        if (_pointsInChunk == 0)
        {
            record[.._recordLength].CopyTo(_first);
            StartChunk();
        }
        else if (_pointFormat == 2)
        {
            _point10!.Compress(record);
            _rgb12!.Compress(record[20..]);
        }
        else
        {
            int context = _point14!.Compress(record);
            _rgb14?.Compress(record.Slice(Point14Size, _rgbSize), context);
            for (int i = 1; i < Point14Fields.Length; i++)
                _changed[i] = _changed[i] || Differs(record, Point14Fields[i].Offset, Point14Fields[i].Length, Point14Fields[i].Mask);
            if (_rgbSize != 0)
            {
                _changed[9] = _changed[9] || Differs(record, Point14Size, 6, 0xFF);
                _changed[10] = _changed[10] || Differs(record, Point14Size + 6, _rgbSize - 6, 0xFF);
            }
        }

        if (++_pointsInChunk == ChunkSize) EndChunk();
    }

    /// <summary>Ends the last chunk and writes the chunk table; returns the bytes written since the constructor.</summary>
    public long Finish()
    {
        if (_pointsInChunk > 0) EndChunk();

        long tableOffset = _pointDataOffset + _written;
        Span<byte> word = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(word, 0); // chunk table version
        BinaryPrimitives.WriteUInt32LittleEndian(word[4..], (uint)_chunkBytes.Count);
        _output.Write(word);
        _written += 8;

        if (_chunkBytes.Count > 0)
        {
            var encoder = new LaszipArithmeticEncoder();
            var sizes = new LaszipIntegerEncoder(encoder, 32, 2);
            uint last = 0;
            foreach (uint bytes in _chunkBytes)
            {
                // Chunks have a fixed point count, so only their byte sizes are listed
                sizes.Compress((int)last, (int)bytes, 1);
                last = bytes;
            }

            encoder.Done();
            _output.Write(encoder.Bytes);
            _written += encoder.Length;
        }

        BinaryPrimitives.WriteInt64LittleEndian(word, tableOffset);
        if (_offsetFieldPosition >= 0)
        {
            long end = _output.Position;
            _output.Position = _offsetFieldPosition;
            _output.Write(word);
            _output.Position = end;
        }
        else
        {
            _output.Write(word);
            _written += 8;
        }

        return _written;
    }

    private void StartChunk()
    {
        if (_pointFormat == 2)
        {
            _encoder = new LaszipArithmeticEncoder();
            _point10 = new LaszipPoint10Compressor(_encoder, _first);
            _rgb12 = new LaszipRgb12Compressor(_encoder, _first.AsSpan(20));
            return;
        }

        _layers = new LaszipArithmeticEncoder[Point14Fields.Length];
        for (int i = 0; i < _layers.Length; i++) _layers[i] = new LaszipArithmeticEncoder();
        _point14 = new LaszipPoint14Compressor(_layers, _first);
        int context = (_first[15] >> 4) & 3;
        _rgbLayer = _rgbSize != 0 ? new LaszipArithmeticEncoder() : null;
        _nirLayer = _rgbSize == 8 ? new LaszipArithmeticEncoder() : null;
        _rgb14 = _rgbLayer != null ? new LaszipRgbNir14Compressor(_rgbLayer, _nirLayer, _first.AsSpan(Point14Size, _rgbSize), context) : null;
        Array.Clear(_changed);
    }

    private void EndChunk()
    {
        long before = _written;
        _output.Write(_first);
        _written += _first.Length;

        if (_pointFormat == 2)
        {
            _encoder!.Done();
            _output.Write(_encoder.Bytes);
            _written += _encoder.Length;
        }
        else
        {
            // A layer whose field keeps the value of the first point is left empty, as the specification allows
            var streams = new List<LaszipArithmeticEncoder?>(_layers!);
            if (_rgbLayer != null) streams.Add(_rgbLayer);
            if (_nirLayer != null) streams.Add(_nirLayer);
            for (int i = 0; i < streams.Count; i++)
            {
                if (i == 0 || _changed[i]) streams[i]!.Done();
                else streams[i] = null;
            }

            Span<byte> word = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(word, (uint)_pointsInChunk);
            _output.Write(word);
            foreach (var stream in streams)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(word, (uint)(stream?.Length ?? 0));
                _output.Write(word);
            }

            _written += 4 + (4 * streams.Count);
            foreach (var stream in streams)
            {
                if (stream == null) continue;
                _output.Write(stream.Bytes);
                _written += stream.Length;
            }
        }

        long size = _written - before;
        if (size > uint.MaxValue) throw new NotSupportedException("A compressed LAZ chunk is larger than 4 GiB.");
        _chunkBytes.Add((uint)size);
        _pointsInChunk = 0;
        _encoder = null;
        _point10 = null;
        _rgb12 = null;
        _layers = null;
        _point14 = null;
        _rgb14 = null;
    }

    private bool Differs(ReadOnlySpan<byte> record, int offset, int length, int mask)
    {
        for (int i = 0; i < length; i++)
            if (((record[offset + i] ^ _first[offset + i]) & mask) != 0) return true;
        return false;
    }
}
