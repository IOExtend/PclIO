using PclIO.Internal;

namespace PclIO.Formats.Laz;

/// <summary>Metadata for a compressed LAZ chunk.</summary>
internal readonly record struct LaszipChunk(long Offset, uint ByteSize, uint PointCount);

/// <summary>Parser and decompressor for the LASzip chunk table.</summary>
internal static class LaszipChunkTable
{
    private const int MaxChunks = 10_000_000;

    public static LaszipChunk[] Read(FileStream fs, long pointDataOffset, uint declaredChunkSize, long pointCount, long pointDataEnd, int recordLength, bool layered)
    {
        if (pointDataOffset + 8 > pointDataEnd)
            throw FormatError.Truncated("offset to LASzip chunk table");

        fs.Position = pointDataOffset;
        byte[] offsetBytes = new byte[8];
        fs.ReadExactly(offsetBytes);
        long chunkTableOffset = Bytes.ReadInt64LE(offsetBytes);

        if (chunkTableOffset == -1)
        {
            long footerOffset = fs.Length - 8;
            fs.Position = footerOffset;
            fs.ReadExactly(offsetBytes);
            chunkTableOffset = Bytes.ReadInt64LE(offsetBytes);
            pointDataEnd = Math.Min(pointDataEnd, footerOffset);
        }

        long chunksStart = pointDataOffset + 8;
        if (chunkTableOffset + 8 == chunksStart)
            throw FormatError.Corrupted("compressor was interrupted before writing LAZ chunk table.");

        if (chunkTableOffset < chunksStart || chunkTableOffset > pointDataEnd - 8)
            throw FormatError.Corrupted("LAZ chunk table offset is outside the point data.");

        fs.Position = chunkTableOffset;
        byte[] tableHeader = new byte[8];
        fs.ReadExactly(tableHeader);
        uint version = Bytes.ReadUInt32LE(tableHeader.AsSpan(0, 4));
        if (version != 0)
            throw FormatError.Unsupported($"LAZ chunk table version {version} is not supported.");

        uint numberOfChunks = Bytes.ReadUInt32LE(tableHeader.AsSpan(4, 4));
        if (numberOfChunks > MaxChunks)
            throw FormatError.Corrupted($"LAZ file declares {numberOfChunks} chunks; at most {MaxChunks} are accepted.");

        if (numberOfChunks == 0)
        {
            if (pointCount != 0)
                throw FormatError.Corrupted("The LAZ chunk table is empty but the header declares points.");
            if (chunksStart != chunkTableOffset)
                throw FormatError.Corrupted("The empty LAZ chunk table does not account for the compressed point data.");
            return [];
        }

        long tableDataLen = pointDataEnd - (chunkTableOffset + 8);
        if (tableDataLen < 4)
            throw FormatError.Truncated("LAZ chunk table stream");
        if (tableDataLen > Array.MaxLength)
            throw FormatError.Corrupted("LAZ chunk table stream is too large.");

        byte[] tableData = new byte[(int)tableDataLen];
        fs.ReadExactly(tableData);

        var dec = new LaszipArithmeticDecoder(tableData);
        var ic = new LaszipIntegerCompressor(dec, 32, 2);

        bool adaptive = declaredChunkSize is 0 or uint.MaxValue;
        uint[] chunkTotals = new uint[numberOfChunks];
        uint[] chunkSizes = new uint[numberOfChunks];

        for (int i = 0; i < numberOfChunks; i++)
        {
            if (adaptive)
            {
                int predTotal = i > 0 ? (int)chunkTotals[i - 1] : 0;
                chunkTotals[i] = (uint)ic.Decompress(predTotal, 0);
            }
            int predSize = i > 0 ? (int)chunkSizes[i - 1] : 0;
            chunkSizes[i] = (uint)ic.Decompress(predSize, 1);
        }

        var chunks = new LaszipChunk[numberOfChunks];
        long currentOffset = chunksStart;
        long totalPointsAllocated = 0;
        Span<byte> countBytes = stackalloc byte[4];

        for (int i = 0; i < numberOfChunks; i++)
        {
            uint byteSize = chunkSizes[i];
            if (currentOffset + byteSize > chunkTableOffset)
                throw FormatError.Corrupted($"LAZ chunk {i} reaches outside the point data range.");

            uint chunkPts;
            if (adaptive)
            {
                chunkPts = chunkTotals[i];
            }
            else if (i < numberOfChunks - 1)
            {
                chunkPts = declaredChunkSize;
            }
            else
            {
                long remaining = pointCount - totalPointsAllocated;
                chunkPts = (uint)Math.Clamp(remaining, 0, declaredChunkSize);
            }

            // Writers may close a file with an empty chunk after the last one; only a chunk with points needs bytes.
            if (byteSize == 0 && chunkPts != 0)
                throw FormatError.Corrupted($"LAZ chunk {i} has {chunkPts} points but no bytes.");

            // Layered chunks store an independent point count immediately after their seed record.
            // A byte-bearing layered chunk contains a seed, so it cannot represent zero points.
            if (layered && byteSize != 0)
            {
                if (chunkPts == 0)
                    throw FormatError.Corrupted($"LAZ chunk {i} contains a point seed but is assigned no points.");
                if (byteSize < (long)recordLength + countBytes.Length)
                    throw FormatError.Truncated($"LAZ chunk {i} point count");
                fs.Position = currentOffset + recordLength;
                fs.ReadExactly(countBytes);
                uint storedCount = Bytes.ReadUInt32LE(countBytes);
                if (storedCount != chunkPts)
                    throw FormatError.Corrupted($"LAZ chunk {i} declares {storedCount} points but the chunk table assigns {chunkPts}.");
            }

            // A pointwise chunk with no points consists either of no bytes or the four-byte
            // termination of an untouched arithmetic encoder. A short raw seed is not empty.
            if (!layered && chunkPts == 0 && byteSize != 0)
            {
                if (byteSize != countBytes.Length)
                    throw FormatError.Corrupted($"LAZ chunk {i} contains data but is assigned no points.");
                fs.Position = currentOffset;
                fs.ReadExactly(countBytes);
                if (!countBytes.SequenceEqual("\x01\0\0\0"u8))
                    throw FormatError.Corrupted($"LAZ chunk {i} has an invalid empty arithmetic ending.");
            }

            chunks[i] = new LaszipChunk(currentOffset, byteSize, chunkPts);
            currentOffset += byteSize;
            totalPointsAllocated += chunkPts;
        }

        if (currentOffset != chunkTableOffset)
            throw FormatError.Corrupted("The LAZ chunk table does not account for all compressed point data.");

        if (totalPointsAllocated != pointCount)
            throw FormatError.Corrupted($"LAZ chunk table describes {totalPointsAllocated} points but the header declares {pointCount}.");

        return chunks;
    }
}
