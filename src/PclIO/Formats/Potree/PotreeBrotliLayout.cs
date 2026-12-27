using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;
using PclIO.Internal;

namespace PclIO.Formats.Potree;

/// <summary>Reads attribute planes from a bounded Potree 2.x Brotli node.</summary>
internal sealed class PotreeBrotliLayout
{
    private const int MaxNodeBytes = 64 * 1024 * 1024;
    private readonly Plane[] _planes;
    private readonly int _bytesPerPoint;

    private enum Coding { Scalar, Position, Color }

    private readonly record struct Plane(int RecordOffset, int PlaneOffset, int Width, Coding Coding);

    internal PotreeBrotliLayout(JsonElement attrs)
    {
        var planes = new List<Plane>();
        int recordOffset = 0, planeOffset = 0;
        bool hasPosition = false, hasColor = false;
        foreach (var item in attrs.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("name", out var nameValue)
                || nameValue.ValueKind != JsonValueKind.String
                || !item.TryGetProperty("size", out var sizeValue)
                || sizeValue.ValueKind != JsonValueKind.Number
                || !sizeValue.TryGetInt32(out int size) || size <= 0)
                throw FormatError.Corrupted("Potree Brotli attribute metadata is incomplete.");

            string name = JsonValues.String(nameValue, "Potree Brotli attribute name")!.ToUpperInvariant();

            // The shared record parser reads these two fields as well, so a supplied value must have the type it expects.
            string? type = null;
            if (item.TryGetProperty("type", out var typeValue))
            {
                if (typeValue.ValueKind != JsonValueKind.String)
                    throw FormatError.Corrupted($"Potree Brotli attribute '{name}' must declare 'type' as a string.");
                type = JsonValues.String(typeValue, $"Potree Brotli attribute '{name}' type");
            }

            int? elementCount = null;
            if (item.TryGetProperty("numElements", out var elements))
            {
                if (elements.ValueKind != JsonValueKind.Number || !elements.TryGetInt32(out int declared))
                    throw FormatError.Corrupted($"Potree Brotli attribute '{name}' must declare 'numElements' as an integer.");
                elementCount = declared;
            }

            var coding = Coding.Scalar;
            int width = size;
            if (name is "POSITION" or "POSITION_CARTESIAN")
            {
                if (hasPosition || size != 12 || type != "int32" || elementCount is not (null or 3))
                    throw FormatError.Unsupported("Potree Brotli positions must be one int32 XYZ attribute.");
                hasPosition = true;
                coding = Coding.Position;
                width = 16;
            }
            else if (name == "RGB")
            {
                if (hasColor || size != 6 || type != "uint16" || elementCount is not (null or 3))
                    throw FormatError.Unsupported("Potree Brotli colors must be one uint16 RGB attribute.");
                hasColor = true;
                coding = Coding.Color;
                width = 8;
            }
            else if (name is "RGBA" or "NORMAL" or "NORMALS"
                || elementCount is not (null or 1)
                || size is not (1 or 2 or 4 or 8)
                || (name == "INTENSITY" && (type, size) is not (("uint8", 1) or ("uint16", 2) or ("float", 4)))
                || (name == "CLASSIFICATION" && (type, size) != ("uint8", 1)))
            {
                throw FormatError.Unsupported($"Potree Brotli attribute '{name}' has an unsupported layout.");
            }

            planes.Add(new Plane(recordOffset, planeOffset, width, coding));
            recordOffset += size;
            planeOffset += width;
            if (planeOffset > MaxNodeBytes || planes.Count > 1024)
                throw FormatError.Unsupported("Potree Brotli attribute layout exceeds the supported limits.");
        }

        if (!hasPosition)
            throw FormatError.Corrupted("Potree Brotli metadata is missing a position attribute.");
        _planes = planes.ToArray();
        _bytesPerPoint = planeOffset;
    }

    internal byte[] ReadNode(Stream stream, PotreeNode node)
    {
        long expected = node.PointCount * _bytesPerPoint;
        if (node.ByteLength > MaxNodeBytes || expected > MaxNodeBytes)
            throw FormatError.Unsupported("Potree Brotli node exceeds the 64 MiB encoded or decoded size limit.");

        byte[] compressed = ArrayPool<byte>.Shared.Rent((int)node.ByteLength);
        try
        {
            var chunk = compressed.AsSpan(0, (int)node.ByteLength);
            if (stream.ReadAtLeast(chunk, chunk.Length, throwOnEndOfStream: false) != chunk.Length)
                throw FormatError.Truncated("Potree Brotli node ended prematurely.");
            byte[] decoded = GC.AllocateUninitializedArray<byte>((int)expected);
            using var decoder = new BrotliDecoder();
            if (decoder.Decompress(chunk, decoded, out int used, out int written) != OperationStatus.Done
                || used != chunk.Length || written != decoded.Length)
                throw FormatError.Corrupted("Potree Brotli node does not match its declared point payload.");
            return decoded;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(compressed);
        }
    }

    internal void CopyPoint(ReadOnlySpan<byte> node, int count, int index, Span<byte> record)
    {
        foreach (var plane in _planes)
        {
            var source = node.Slice(plane.PlaneOffset * count + index * plane.Width, plane.Width);
            var destination = record[plane.RecordOffset..];
            switch (plane.Coding)
            {
                case Coding.Position:
                    ulong high = BinaryPrimitives.ReadUInt64LittleEndian(source);
                    ulong low = BinaryPrimitives.ReadUInt64LittleEndian(source[8..]);
                    for (int axis = 0; axis < 3; axis++)
                        BinaryPrimitives.WriteUInt32LittleEndian(destination[(axis * 4)..],
                            (TakeMortonLane(high, axis) << 16) | TakeMortonLane(low, axis));
                    break;
                case Coding.Color:
                    ulong color = BinaryPrimitives.ReadUInt64LittleEndian(source);
                    for (int channel = 0; channel < 3; channel++)
                    {
                        // Preserve the declared uint16 sample. The common reader uses
                        // its high byte, just as it does for uncompressed Potree RGB.
                        BinaryPrimitives.WriteUInt16LittleEndian(destination[(channel * 2)..],
                            (ushort)TakeMortonLane(color, channel));
                    }
                    break;
                default:
                    source.CopyTo(destination);
                    break;
            }
        }
    }

    private static uint TakeMortonLane(ulong word, int lane)
    {
        uint result = 0;
        for (int bit = 0; bit < 16; bit++)
            result |= (uint)((word >> (3 * bit + lane)) & 1) << bit;
        return result;
    }
}
