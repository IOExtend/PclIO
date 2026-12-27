using System.Buffers.Binary;
using System.Text;
using PclIO.Formats.Laz;

namespace PclIO.Tests;

// Builds LAZ and COPC point data of formats 6 to 10 from records of the tests' own, so that tests can check that the
// reader returns them unchanged. The arithmetic coder and the Point14 and RGB items come from the library's LAZ writer;
// the Byte14 and Wavepacket14 items, which it does not write, are encoded here.

internal static class LaszipArithmeticEncoderExtensions
{
    /// <summary>Ends the stream and returns its bytes.</summary>
    public static byte[] Finish(this LaszipArithmeticEncoder encoder)
    {
        encoder.Done();
        return encoder.Bytes.ToArray();
    }
}

/// <summary>Encoder of Byte14 (specification 13.4).</summary>
internal sealed class LazByte14Encoder : LaszipFollowerCompressor
{
    private readonly LaszipArithmeticEncoder[] _layers;
    private readonly LaszipDataModel[][] _models = new LaszipDataModel[4][];

    public LazByte14Encoder(LaszipArithmeticEncoder[] layers, ReadOnlySpan<byte> first, int context) : base(first, context)
    {
        _layers = layers;
        CreateModels(context);
    }

    protected override void CreateModels(int context)
    {
        _models[context] = new LaszipDataModel[_layers.Length];
        for (int i = 0; i < _layers.Length; i++) _models[context][i] = new LaszipDataModel(256);
    }

    protected override void CompressItem(ReadOnlySpan<byte> item, ReadOnlySpan<byte> last, int context)
    {
        for (int i = 0; i < _layers.Length; i++) _layers[i].EncodeSymbol(_models[context][i], (item[i] - last[i]) & 0xFF);
    }
}

/// <summary>Encoder of Wavepacket14 (specification 13.5).</summary>
internal sealed class LazWavepacket14Encoder : LaszipFollowerCompressor
{
    private sealed class Models
    {
        public LaszipDataModel PacketIndex = null!;
        public readonly LaszipDataModel[] OffsetKind = new LaszipDataModel[4];
        public LaszipIntegerEncoder OffsetDiff = null!, PacketSize = null!, ReturnPoint = null!, Xyz = null!;
        public int LastOffsetKind, LastOffsetDiff;
    }

    private readonly LaszipArithmeticEncoder _layer;
    private readonly Models[] _models = new Models[4];

    public LazWavepacket14Encoder(LaszipArithmeticEncoder layer, ReadOnlySpan<byte> first, int context) : base(first, context)
    {
        _layer = layer;
        CreateModels(context);
    }

    protected override void CreateModels(int context)
    {
        var m = new Models { PacketIndex = new LaszipDataModel(256) };
        for (int i = 0; i < 4; i++) m.OffsetKind[i] = new LaszipDataModel(4);
        m.OffsetDiff = new LaszipIntegerEncoder(_layer, 32);
        m.PacketSize = new LaszipIntegerEncoder(_layer, 32);
        m.ReturnPoint = new LaszipIntegerEncoder(_layer, 32);
        m.Xyz = new LaszipIntegerEncoder(_layer, 32, 3);
        _models[context] = m;
    }

    protected override void CompressItem(ReadOnlySpan<byte> item, ReadOnlySpan<byte> last, int context)
    {
        var m = _models[context];
        _layer.EncodeSymbol(m.PacketIndex, item[0]);

        ulong offset = BinaryPrimitives.ReadUInt64LittleEndian(item[1..]);
        ulong lastOffset = BinaryPrimitives.ReadUInt64LittleEndian(last[1..]);
        uint lastSize = BinaryPrimitives.ReadUInt32LittleEndian(last[9..]);
        long diff = unchecked((long)(offset - lastOffset));
        int kind = offset == lastOffset ? 0 : offset == lastOffset + lastSize ? 1 : diff is >= int.MinValue and <= int.MaxValue ? 2 : 3;
        _layer.EncodeSymbol(m.OffsetKind[m.LastOffsetKind], kind);
        m.LastOffsetKind = kind;
        if (kind == 2)
        {
            m.OffsetDiff.Compress(m.LastOffsetDiff, (int)diff);
            m.LastOffsetDiff = (int)diff;
        }
        else if (kind == 3)
        {
            _layer.WriteInt((uint)offset);
            _layer.WriteInt((uint)(offset >> 32));
        }

        m.PacketSize.Compress((int)lastSize, BinaryPrimitives.ReadInt32LittleEndian(item[9..]));
        m.ReturnPoint.Compress(BinaryPrimitives.ReadInt32LittleEndian(last[13..]), BinaryPrimitives.ReadInt32LittleEndian(item[13..]));
        for (int i = 0; i < 3; i++)
        {
            int at = 17 + (i * 4);
            m.Xyz.Compress(BinaryPrimitives.ReadInt32LittleEndian(last[at..]), BinaryPrimitives.ReadInt32LittleEndian(item[at..]), i);
        }
    }
}

/// <summary>Builds layered chunks, chunk tables and whole LAZ files of point formats 6 to 10 for tests.</summary>
internal static class LazLayeredWriter
{
    /// <summary>LAS record length of a point format without extra bytes.</summary>
    public static int BaseRecordLength(int pointFormat) => pointFormat switch
    {
        6 => 30,
        7 => 36,
        8 => 38,
        9 => 59,
        10 => 67,
        _ => throw new ArgumentOutOfRangeException(nameof(pointFormat)),
    };

    /// <summary>
    /// Compresses the records of one chunk. A layer whose field keeps the value of the first point in every record is
    /// written empty, as the specification allows. No records give an empty chunk, as some writers close a file with.
    /// </summary>
    public static byte[] CompressChunk(int pointFormat, int extraBytes, IReadOnlyList<byte[]> records)
    {
        int rgbSize = pointFormat == 7 ? 6 : pointFormat is 8 or 10 ? 8 : 0;
        bool wave = pointFormat is 9 or 10;
        int rgbOffset = 30, waveOffset = 30 + rgbSize, extraOffset = waveOffset + (wave ? 29 : 0);
        if (records.Count == 0) return [];
        byte[] first = records[0];
        var output = new List<byte>(first);

        var point = new LaszipArithmeticEncoder[9];
        for (int i = 0; i < point.Length; i++) point[i] = new LaszipArithmeticEncoder();
        var pointEncoder = new LaszipPoint14Compressor(point, first);
        int context = LaszipPoint14.Read(first).ScannerChannel;

        LaszipArithmeticEncoder? rgb = rgbSize != 0 ? new() : null;
        LaszipArithmeticEncoder? nir = rgbSize == 8 ? new() : null;
        LaszipArithmeticEncoder? wavepacket = wave ? new() : null;
        var bytes = new LaszipArithmeticEncoder[extraBytes];
        for (int i = 0; i < extraBytes; i++) bytes[i] = new LaszipArithmeticEncoder();

        var rgbEncoder = rgb != null ? new LaszipRgbNir14Compressor(rgb, nir, first.AsSpan(rgbOffset, rgbSize), context) : null;
        var waveEncoder = wavepacket != null ? new LazWavepacket14Encoder(wavepacket, first.AsSpan(waveOffset, 29), context) : null;
        var byteEncoder = extraBytes > 0 ? new LazByte14Encoder(bytes, first.AsSpan(extraOffset, extraBytes), context) : null;

        for (int p = 1; p < records.Count; p++)
        {
            byte[] record = records[p];
            int itemContext = pointEncoder.Compress(record);
            rgbEncoder?.Compress(record.AsSpan(rgbOffset, rgbSize), itemContext);
            waveEncoder?.Compress(record.AsSpan(waveOffset, 29), itemContext);
            byteEncoder?.Compress(record.AsSpan(extraOffset, extraBytes), itemContext);
        }

        // Ranges of the record each Point14 layer covers, to tell whether the layer changes in the chunk.
        (int Offset, int Length, int Mask)[] pointFields =
        [
            (0, 0, 0), (8, 4, 0xFF), (16, 1, 0xFF), (15, 1, 0xCF), (12, 2, 0xFF), (18, 2, 0xFF), (17, 1, 0xFF), (20, 2, 0xFF), (22, 8, 0xFF),
        ];
        var layers = new List<byte[]>();
        for (int i = 0; i < point.Length; i++)
            layers.Add(i == 0 || Changes(records, pointFields[i].Offset, pointFields[i].Length, pointFields[i].Mask) ? point[i].Finish() : []);
        if (rgb != null) layers.Add(Changes(records, rgbOffset, 6, 0xFF) ? rgb.Finish() : []);
        if (nir != null) layers.Add(Changes(records, rgbOffset + 6, 2, 0xFF) ? nir.Finish() : []);
        if (wavepacket != null) layers.Add(Changes(records, waveOffset, 29, 0xFF) ? wavepacket.Finish() : []);
        for (int i = 0; i < extraBytes; i++) layers.Add(Changes(records, extraOffset + i, 1, 0xFF) ? bytes[i].Finish() : []);

        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(word, (uint)records.Count);
        output.AddRange(word.ToArray());
        foreach (var layer in layers)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(word, (uint)layer.Length);
            output.AddRange(word.ToArray());
        }
        foreach (var layer in layers) output.AddRange(layer);
        return [.. output];
    }

    /// <summary>Compresses a chunk table (specification 10.3): chunk point counts when chunks vary in size, and byte sizes.</summary>
    public static byte[] CompressChunkTable(IReadOnlyList<(int Points, int Bytes)> chunks, bool variable)
    {
        var enc = new LaszipArithmeticEncoder();
        var ic = new LaszipIntegerEncoder(enc, 32, 2);
        int lastPoints = 0, lastBytes = 0;
        foreach (var (points, bytes) in chunks)
        {
            if (variable)
            {
                ic.Compress(lastPoints, points, 0);
                lastPoints = points;
            }
            ic.Compress(lastBytes, bytes, 1);
            lastBytes = bytes;
        }

        byte[] data = enc.Finish();
        byte[] table = new byte[8 + data.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(table, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(4), (uint)chunks.Count);
        data.CopyTo(table, 8);
        return table;
    }

    /// <summary>The LASzip record (specification clause 7) for the layered compressor and its item list.</summary>
    public static byte[] LaszipRecord(int pointFormat, int extraBytes, uint chunkSize, ushort itemVersion = 3)
    {
        var items = new List<(ushort Type, ushort Size)> { (10, 30) };
        if (pointFormat == 7) items.Add((11, 6));
        if (pointFormat is 8 or 10) items.Add((12, 8));
        if (pointFormat is 9 or 10) items.Add((13, 29));
        if (extraBytes > 0) items.Add((14, (ushort)extraBytes));

        byte[] vlr = new byte[34 + (items.Count * 6)];
        BinaryPrimitives.WriteUInt16LittleEndian(vlr, 3); // layered chunked compressor
        BinaryPrimitives.WriteUInt16LittleEndian(vlr.AsSpan(2), 0); // arithmetic coder
        vlr[4] = 3; // version 3.4 release 3 of the format description
        vlr[5] = 4;
        BinaryPrimitives.WriteUInt16LittleEndian(vlr.AsSpan(6), 3);
        BinaryPrimitives.WriteUInt32LittleEndian(vlr.AsSpan(8), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(vlr.AsSpan(12), chunkSize);
        BinaryPrimitives.WriteInt64LittleEndian(vlr.AsSpan(16), -1);
        BinaryPrimitives.WriteInt64LittleEndian(vlr.AsSpan(24), -1);
        BinaryPrimitives.WriteUInt16LittleEndian(vlr.AsSpan(32), (ushort)items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(vlr.AsSpan(34 + (i * 6)), items[i].Type);
            BinaryPrimitives.WriteUInt16LittleEndian(vlr.AsSpan(36 + (i * 6)), items[i].Size);
            BinaryPrimitives.WriteUInt16LittleEndian(vlr.AsSpan(38 + (i * 6)), itemVersion);
        }
        return vlr;
    }

    /// <summary>
    /// Builds a LAZ file: LAS 1.4 or 1.5 header with scale 0.01 and offset 0, the LASzip record, the chunks and the chunk
    /// table. <paramref name="chunkSizes"/> splits the records into chunks; with <paramref name="variable"/> the chunk table
    /// lists the point count of each chunk, otherwise every chunk but the last holds <paramref name="fixedChunkSize"/>.
    /// </summary>
    public static byte[] BuildFile(int pointFormat, int extraBytes, IReadOnlyList<byte[]> records, IReadOnlyList<int> chunkSizes,
        bool variable, int minor = 4, uint fixedChunkSize = 50000, ushort itemVersion = 3, Func<byte[], byte[]>? editLaszipRecord = null,
        (string UserId, ushort RecordId, byte[] Data)? vlr = null, (string UserId, ushort RecordId, byte[] Data)? evlr = null)
    {
        int recordLength = BaseRecordLength(pointFormat) + extraBytes;
        int headerSize = minor >= 5 ? 393 : 375;
        byte[] vlrPayload = LaszipRecord(pointFormat, extraBytes, variable ? uint.MaxValue : fixedChunkSize, itemVersion);
        if (editLaszipRecord != null) vlrPayload = editLaszipRecord(vlrPayload);
        int pointDataOffset = headerSize + 54 + vlrPayload.Length;
        if (vlr is { } record) pointDataOffset += 54 + record.Data.Length;

        var chunks = new List<byte[]>();
        int index = 0;
        foreach (int size in chunkSizes)
        {
            chunks.Add(CompressChunk(pointFormat, extraBytes, records.Skip(index).Take(size).ToList()));
            index += size;
        }
        if (index != records.Count) throw new ArgumentException("Chunk sizes do not add up to the record count.", nameof(chunkSizes));

        byte[] table = CompressChunkTable(chunks.Select((c, i) => (chunkSizes[i], c.Length)).ToList(), variable);
        long tableOffset = pointDataOffset + 8L + chunks.Sum(c => (long)c.Length);

        var file = new List<byte>();
        byte[] header = new byte[headerSize];
        "LASF"u8.CopyTo(header);
        header[24] = 1;
        header[25] = (byte)minor;
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(94), (ushort)headerSize);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(96), (uint)pointDataOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(100), vlr.HasValue ? 2u : 1u);
        header[104] = (byte)(pointFormat | 0x80);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(105), (ushort)recordLength);
        BinaryPrimitives.WriteDoubleLittleEndian(header.AsSpan(131), 0.01);
        BinaryPrimitives.WriteDoubleLittleEndian(header.AsSpan(139), 0.01);
        BinaryPrimitives.WriteDoubleLittleEndian(header.AsSpan(147), 0.01);
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(247), (ulong)records.Count);
        if (evlr.HasValue)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(235), (ulong)(tableOffset + table.Length));
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(243), 1);
        }
        file.AddRange(header);

        byte[] vlrHeader = new byte[54];
        Encoding.ASCII.GetBytes("laszip encoded").CopyTo(vlrHeader, 2);
        BinaryPrimitives.WriteUInt16LittleEndian(vlrHeader.AsSpan(18), 22204);
        BinaryPrimitives.WriteUInt16LittleEndian(vlrHeader.AsSpan(20), (ushort)vlrPayload.Length);
        file.AddRange(vlrHeader);
        file.AddRange(vlrPayload);
        if (vlr is { } extraVlr)
        {
            byte[] extraHeader = new byte[54];
            Encoding.ASCII.GetBytes(extraVlr.UserId).CopyTo(extraHeader, 2);
            BinaryPrimitives.WriteUInt16LittleEndian(extraHeader.AsSpan(18), extraVlr.RecordId);
            BinaryPrimitives.WriteUInt16LittleEndian(extraHeader.AsSpan(20), (ushort)extraVlr.Data.Length);
            file.AddRange(extraHeader);
            file.AddRange(extraVlr.Data);
        }

        byte[] offset = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(offset, tableOffset);
        file.AddRange(offset);
        foreach (var chunk in chunks) file.AddRange(chunk);
        file.AddRange(table);
        if (evlr is { } extended)
        {
            byte[] extendedHeader = new byte[60];
            Encoding.ASCII.GetBytes(extended.UserId).CopyTo(extendedHeader, 2);
            BinaryPrimitives.WriteUInt16LittleEndian(extendedHeader.AsSpan(18), extended.RecordId);
            BinaryPrimitives.WriteUInt64LittleEndian(extendedHeader.AsSpan(20), (ulong)extended.Data.Length);
            file.AddRange(extendedHeader);
            file.AddRange(extended.Data);
        }
        return [.. file];
    }

    private static bool Changes(IReadOnlyList<byte[]> records, int offset, int length, int mask)
    {
        for (int p = 1; p < records.Count; p++)
            for (int i = 0; i < length; i++)
                if (((records[p][offset + i] ^ records[0][offset + i]) & mask) != 0) return true;
        return false;
    }
}
