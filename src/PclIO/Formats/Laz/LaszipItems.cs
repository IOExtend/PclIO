using PclIO.Internal;

namespace PclIO.Formats.Laz;

/// <summary>Item types of the LASzip configuration record (LAZ specification 1.4, clause 7).</summary>
internal enum LaszipItemType : ushort
{
    Byte = 0,
    Point10 = 6,
    GpsTime11 = 7,
    Rgb12 = 8,
    Wavepacket13 = 9,
    Point14 = 10,
    Rgb14 = 11,
    RgbNir14 = 12,
    Wavepacket14 = 13,
    Byte14 = 14,
}

/// <summary>One item of a compressed point record: its type, size in bytes and compression version.</summary>
internal readonly record struct LaszipItem(LaszipItemType Type, int Size, int Version);

/// <summary>
/// The items that make up a point record compressed with the layered compressor (point formats 6 to 10), in record
/// order. Only item version 3, the version the LAZ 1.4 specification defines, is accepted.
/// </summary>
internal sealed class LaszipLayeredItems
{
    /// <summary>Size of a Point14 item.</summary>
    public const int Point14Size = 30;

    /// <summary>Size of a Wavepacket14 item.</summary>
    public const int WavepacketSize = 29;

    /// <summary>Item version the specification defines for the layered items.</summary>
    public const int SupportedVersion = 3;

    private LaszipLayeredItems(int rgbSize, bool hasWavepacket, int extraBytes, int rgbOffset, int wavepacketOffset, int extraOffset)
    {
        RgbSize = rgbSize;
        HasWavepacket = hasWavepacket;
        ExtraBytes = extraBytes;
        RgbOffset = rgbOffset;
        WavepacketOffset = wavepacketOffset;
        ExtraOffset = extraOffset;
        RecordLength = Point14Size + rgbSize + (hasWavepacket ? WavepacketSize : 0) + extraBytes;
    }

    /// <summary>0 without colour, 6 for an RGB14 item, 8 for an RGBNIR14 item.</summary>
    public int RgbSize { get; }

    /// <summary>Whether the record holds a Wavepacket14 item.</summary>
    public bool HasWavepacket { get; }

    /// <summary>Number of bytes of the Byte14 item; 0 when there is none.</summary>
    public int ExtraBytes { get; }

    /// <summary>Offset of the colour item in the record.</summary>
    public int RgbOffset { get; }

    /// <summary>Offset of the wavepacket item in the record.</summary>
    public int WavepacketOffset { get; }

    /// <summary>Offset of the extra bytes in the record.</summary>
    public int ExtraOffset { get; }

    /// <summary>Size of the whole decompressed point record.</summary>
    public int RecordLength { get; }

    /// <summary>
    /// Builds the layout from the item list of the LASzip record. Point14 comes first; the other items follow in any order
    /// but the record layout of LAS point formats 6 to 10 puts colour before the wavepacket and the extra bytes last.
    /// </summary>
    /// <exception cref="InvalidDataException">The item list is malformed.</exception>
    /// <exception cref="NotSupportedException">An item type or version is not one the layered compressor defines.</exception>
    public static LaszipLayeredItems FromItems(IReadOnlyList<LaszipItem> items)
    {
        if (items.Count == 0 || items[0].Type != LaszipItemType.Point14)
            throw FormatError.Corrupted("the layered LAZ compressor needs a Point14 item first in the item list.");

        int rgbSize = 0, extraBytes = 0;
        bool hasWavepacket = false;
        int offset = 0, rgbOffset = 0, wavepacketOffset = 0, extraOffset = 0;
        var seen = new HashSet<LaszipItemType>();
        foreach (var item in items)
        {
            if (!seen.Add(item.Type))
                throw FormatError.Corrupted($"LAZ item list names item type {(int)item.Type} twice.");
            if (item.Version != SupportedVersion)
                throw FormatError.Unsupported(
                    $"LAZ item type {(int)item.Type} version {item.Version} is not supported; the layered compressor is read for version {SupportedVersion}.");

            int expected = item.Type switch
            {
                LaszipItemType.Point14 => Point14Size,
                LaszipItemType.Rgb14 => 6,
                LaszipItemType.RgbNir14 => 8,
                LaszipItemType.Wavepacket14 => WavepacketSize,
                LaszipItemType.Byte14 => item.Size,
                _ => throw FormatError.Unsupported($"LAZ item type {(int)item.Type} cannot be used with the layered compressor."),
            };
            if (item.Size != expected || item.Size <= 0)
                throw FormatError.Corrupted($"LAZ item type {(int)item.Type} declares size {item.Size}.");

            switch (item.Type)
            {
                case LaszipItemType.Rgb14:
                case LaszipItemType.RgbNir14:
                    if (rgbSize != 0) throw FormatError.Corrupted("LAZ item list declares two colour items.");
                    rgbSize = item.Size;
                    rgbOffset = offset;
                    break;
                case LaszipItemType.Wavepacket14:
                    hasWavepacket = true;
                    wavepacketOffset = offset;
                    break;
                case LaszipItemType.Byte14:
                    extraBytes = item.Size;
                    extraOffset = offset;
                    break;
            }
            offset += item.Size;
        }

        // Decoded records are written in the LAS layout, so the items must already be in that order.
        if ((rgbSize != 0 && rgbOffset != Point14Size) ||
            (hasWavepacket && wavepacketOffset != Point14Size + rgbSize) ||
            (extraBytes != 0 && extraOffset != offset - extraBytes))
            throw FormatError.Unsupported("LAZ items are not stored in the order of the LAS point record.");

        return new LaszipLayeredItems(rgbSize, hasWavepacket, extraBytes, rgbOffset, wavepacketOffset, extraOffset);
    }

    /// <summary>
    /// Builds the layout a LAS point format implies (Point14, then RGB14 for formats 7, RGBNIR14 for 8 and 10, Wavepacket14
    /// for 9 and 10, and Byte14 for the rest of the record), for files that hold no item list.
    /// </summary>
    public static LaszipLayeredItems ForPointFormat(int pointFormat, int recordLength)
    {
        var items = new List<LaszipItem> { new(LaszipItemType.Point14, Point14Size, SupportedVersion) };
        int size = Point14Size;
        if (pointFormat == 7) { items.Add(new(LaszipItemType.Rgb14, 6, SupportedVersion)); size += 6; }
        else if (pointFormat is 8 or 10) { items.Add(new(LaszipItemType.RgbNir14, 8, SupportedVersion)); size += 8; }
        if (pointFormat is 9 or 10) { items.Add(new(LaszipItemType.Wavepacket14, WavepacketSize, SupportedVersion)); size += WavepacketSize; }
        if (recordLength < size)
            throw FormatError.Corrupted($"LAS point record length {recordLength} is smaller than the {size} bytes point format {pointFormat} needs.");
        if (recordLength > size) items.Add(new(LaszipItemType.Byte14, recordLength - size, SupportedVersion));
        return FromItems(items);
    }

    /// <summary>Reads the item list of a LASzip configuration record (it starts at byte 32 with the item count).</summary>
    /// <exception cref="InvalidDataException">The record is too short for its item list.</exception>
    public static List<LaszipItem> ParseItemList(ReadOnlySpan<byte> vlr)
    {
        const int CountOffset = 32;
        if (vlr.Length < CountOffset + 2) throw FormatError.Truncated("LASzip item count");
        int count = Bytes.ReadUInt16LE(vlr.Slice(CountOffset, 2));
        if (vlr.Length < CountOffset + 2 + (count * 6)) throw FormatError.Truncated("LASzip item list");

        var items = new List<LaszipItem>(count);
        for (int i = 0; i < count; i++)
        {
            var entry = vlr.Slice(CountOffset + 2 + (i * 6), 6);
            items.Add(new LaszipItem(
                (LaszipItemType)Bytes.ReadUInt16LE(entry[..2]),
                Bytes.ReadUInt16LE(entry.Slice(2, 2)),
                Bytes.ReadUInt16LE(entry.Slice(4, 2))));
        }
        return items;
    }
}
