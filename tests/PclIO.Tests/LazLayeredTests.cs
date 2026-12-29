using System.Buffers.Binary;
using System.Text;
using PclIO.Formats.Copc;
using PclIO.Formats.Ept;
using PclIO.Formats.Laz;
using Xunit;

namespace PclIO.Tests;

/// <summary>
/// LAZ and COPC point formats 6 to 10 (layered chunked compressor 3). The point data is built in the tests with
/// <see cref="LazLayeredWriter"/> from records made here, so every round trip is synthetic.
/// </summary>
public sealed class LazLayeredTests
{
    public static TheoryData<int, int> FormatsAndExtraBytes => new()
    {
        { 6, 0 }, { 6, 3 }, { 7, 0 }, { 7, 2 }, { 8, 0 }, { 8, 1 }, { 9, 0 }, { 9, 2 }, { 10, 0 }, { 10, 4 },
    };

    [Theory]
    [MemberData(nameof(FormatsAndExtraBytes))]
    public void Chunk_Round_Trips_Every_Record_Byte_For_Byte(int pointFormat, int extraBytes)
    {
        var records = Records(pointFormat, extraBytes, 1500, seed: pointFormat * 10 + extraBytes);

        AssertChunkRoundTrip(pointFormat, extraBytes, records);
    }

    [Theory]
    [MemberData(nameof(FormatsAndExtraBytes))]
    public void File_With_Several_Chunks_Reads_Every_Point(int pointFormat, int extraBytes)
    {
        using var dir = new TempDirectory();
        var records = Records(pointFormat, extraBytes, 2300, seed: 100 + pointFormat * 10 + extraBytes);
        byte[] file = LazLayeredWriter.BuildFile(pointFormat, extraBytes, records, [1000, 1000, 300], variable: false,
            fixedChunkSize: 1000);
        string path = dir.Write("layered.laz", file);

        using var doc = LazDocument.Open(path);
        Assert.Equal(pointFormat, doc.PointFormat);
        Assert.Empty(doc.Warnings);
        var scan = Assert.Single(doc.Scans);
        Assert.Equal(records.Count, scan.PointCount);
        Assert.Equal(pointFormat is 7 or 8 or 10, scan.HasColors);

        AssertPoints(pointFormat, records, scan.ReadPoints().ToList());

        using var generic = PclFile.Open(path);
        Assert.Equal(PclFileKind.Laz, generic.Kind);
        Assert.Equal(records.Count, generic.Scans[0].ReadPoints().Count());
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(uint.MaxValue)]
    public void Variable_Chunks_Including_Single_Point_And_Trailing_Empty_Chunk_Are_Read(uint chunkSize)
    {
        using var dir = new TempDirectory();
        var records = Records(8, 2, 739, seed: 7);
        byte[] file = LazLayeredWriter.BuildFile(8, 2, records, [1, 37, 500, 1, 200, 0], variable: true, editLaszipRecord: vlr =>
        {
            BinaryPrimitives.WriteUInt32LittleEndian(vlr.AsSpan(12), chunkSize);
            return vlr;
        });
        string path = dir.Write("variable.laz", file);

        using var doc = LazDocument.Open(path);
        Assert.Equal(chunkSize, doc.ChunkSize);
        Assert.Equal(records.Count, doc.Scans[0].PointCount);
        AssertPoints(8, records, doc.Scans[0].ReadPoints().ToList());
    }

    [Theory]
    [InlineData(false, 7)]
    [InlineData(false, 5)]
    [InlineData(false, 3)]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(true, 7)]
    [InlineData(true, 5)]
    public void Chunk_Table_Point_Count_Must_Match_Header(bool variable, int headerCount)
    {
        using var dir = new TempDirectory();
        var records = Records(7, 0, 6, seed: 7);
        byte[] file = LazLayeredWriter.BuildFile(7, 0, records, [3, 3], variable, fixedChunkSize: 3);
        BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan(247), (ulong)headerCount);
        string path = dir.Write("wrong-count.laz", file);

        Assert.Throws<InvalidDataException>(() => LazDocument.Open(path));
        string output = dir.PathOf("wrong-count.xyz");
        using var stderr = new StringWriter();
        Assert.Equal(CommandLine.Program.ExitFormatError,
            CommandLine.Program.Run(["export", path, output], TextWriter.Null, stderr));
        Assert.False(File.Exists(output));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Layered_Chunk_With_Seed_Cannot_Declare_Zero_Points(bool variable)
    {
        using var dir = new TempDirectory();
        var records = Records(7, 0, 6, seed: 7);
        byte[] file = LazLayeredWriter.BuildFile(7, 0, records, [3, 3], variable, fixedChunkSize: 3);
        int pointDataOffset = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(96));
        int tableOffset = checked((int)BinaryPrimitives.ReadInt64LittleEndian(file.AsSpan(pointDataOffset)));
        int firstChunkSize = LazLayeredWriter.CompressChunk(7, 0, records.Take(3).ToList()).Length;
        int secondChunkSize = tableOffset - pointDataOffset - 8 - firstChunkSize;

        // Leave both compressed chunks intact except for the second chunk's count word. Both the table
        // and the header now describe only the first three points, but the second seed still exists.
        BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan(247), 3);
        int secondCount = pointDataOffset + 8 + firstChunkSize + LazLayeredWriter.BaseRecordLength(7);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(secondCount), 0);
        if (variable)
            file = [.. file[..tableOffset], .. LazLayeredWriter.CompressChunkTable([(3, firstChunkSize), (0, secondChunkSize)], variable: true)];

        string path = dir.Write("zero-layered-count.laz", file);
        Assert.Throws<InvalidDataException>(() => LazDocument.Open(path));
        string output = dir.PathOf("zero-layered-count.xyz");
        using var stderr = new StringWriter();
        Assert.Equal(CommandLine.Program.ExitFormatError,
            CommandLine.Program.Run(["export", path, output], TextWriter.Null, stderr));
        Assert.False(File.Exists(output));
    }

    [Fact]
    public void Layered_Chunk_Count_Must_Fit_Within_The_Chunk()
    {
        using var dir = new TempDirectory();
        var records = Records(7, 0, 3, seed: 7);
        byte[] file = LazLayeredWriter.BuildFile(7, 0, records, [3], variable: false, fixedChunkSize: 3);
        int pointDataOffset = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(96));
        int shortChunkSize = LazLayeredWriter.BaseRecordLength(7) + 3;
        int tableOffset = pointDataOffset + 8 + shortChunkSize;
        BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan(pointDataOffset), tableOffset);
        file = [.. file[..tableOffset], .. LazLayeredWriter.CompressChunkTable([(3, shortChunkSize)], variable: false)];

        Assert.Throws<InvalidDataException>(() => LazDocument.Open(dir.Write("short-prefix.laz", file)));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Empty_Layered_File_With_Chunk_Table_Is_Read(bool variable, bool chunkTableOffsetAtEnd)
    {
        using var dir = new TempDirectory();
        byte[] file = LazLayeredWriter.BuildFile(7, 0, [], [], variable, fixedChunkSize: 3);
        if (chunkTableOffsetAtEnd)
        {
            int pointDataOffset = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(96));
            byte[] tableOffset = file.AsSpan(pointDataOffset, 8).ToArray();
            BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan(pointDataOffset), -1);
            file = [.. file, .. tableOffset];
        }

        using var doc = LazDocument.Open(dir.Write("empty.laz", file));
        Assert.Equal(0, doc.Scans[0].PointCount);
        Assert.Empty(doc.Scans[0].ReadPoints());
    }

    [Fact]
    public void Empty_Layered_File_Without_Point_Data_Is_Read()
    {
        using var dir = new TempDirectory();
        byte[] file = LazLayeredWriter.BuildFile(7, 0, [], [], variable: true);
        int pointDataOffset = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(96));

        using var doc = LazDocument.Open(dir.Write("empty-without-table.laz", file[..pointDataOffset]));
        Assert.Equal(0, doc.Scans[0].PointCount);
        Assert.Empty(doc.Scans[0].ReadPoints());
    }

    [Fact]
    public void Fixed_Chunks_With_A_Trailing_Empty_Chunk_Are_Read()
    {
        using var dir = new TempDirectory();
        var records = Records(7, 0, 6, seed: 7);
        byte[] file = LazLayeredWriter.BuildFile(7, 0, records, [3, 3, 0], variable: false, fixedChunkSize: 3);

        using var doc = LazDocument.Open(dir.Write("trailing-empty.laz", file));
        AssertPoints(7, records, doc.Scans[0].ReadPoints().ToList());
    }

    [Fact]
    public void Las_1_5_Header_Is_Accepted()
    {
        using var dir = new TempDirectory();
        var records = Records(7, 0, 300, seed: 15);
        byte[] file = LazLayeredWriter.BuildFile(7, 0, records, [300], variable: false, minor: 5);
        string path = dir.Write("las15.laz", file);

        using var doc = LazDocument.Open(path);
        Assert.Equal("1.5", doc.Version);
        AssertPoints(7, records, doc.Scans[0].ReadPoints().ToList());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Las_1_5_Reads_Wkt_From_An_Evlr(bool chunkTableOffsetAtEnd)
    {
        const string Wkt = "LOCAL_CS[\"Test grid\",LOCAL_DATUM[\"Local datum\",0],UNIT[\"metre\",1]]";
        using var dir = new TempDirectory();
        var records = Records(7, 0, 3, seed: 15);
        byte[] file = LazLayeredWriter.BuildFile(7, 0, records, [3], variable: false, minor: 5,
            vlr: SyntheticFixtures.LasEpsgVlr(3857), evlr: SyntheticFixtures.LasWktVlr(Wkt));
        if (chunkTableOffsetAtEnd)
        {
            int pointDataOffset = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(96));
            byte[] tableOffset = file.AsSpan(pointDataOffset, 8).ToArray();
            BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan(pointDataOffset), -1);
            file = [.. file, .. tableOffset];
        }

        using var doc = LazDocument.Open(dir.Write("wkt.laz", file));
        Assert.Equal(Wkt, doc.CoordinateSystem);
        Assert.Equal(Wkt, doc.Metadata["CoordinateSystem"]);
        AssertPoints(7, records, doc.Scans[0].ReadPoints().ToList());
    }

    [Theory]
    [InlineData(4, "EPSG:3857")]
    [InlineData(5, null)]
    public void GeoTiff_Crs_Is_Only_Read_Before_Las_1_5(int minor, string? expectedCrs)
    {
        using var dir = new TempDirectory();
        var records = Records(7, 0, 3, seed: 15);
        byte[] file = LazLayeredWriter.BuildFile(7, 0, records, [3], variable: false, minor: minor,
            vlr: SyntheticFixtures.LasEpsgVlr(3857));

        using var doc = LazDocument.Open(dir.Write("geotiff.laz", file));
        Assert.Equal(expectedCrs, doc.CoordinateSystem);
        Assert.Equal(expectedCrs, doc.Metadata.GetValueOrDefault("CoordinateSystem"));
    }

    [Fact]
    public void Scanner_Channel_Switches_Back_And_Forth_Keep_Each_Channel_Apart()
    {
        // Each channel keeps its own history in the layered compressor, and the followers (colour, near infrared,
        // wave packets and extra bytes) switch with it. Every point gets values of its own so that a history taken from
        // the wrong channel shows.
        int[] channels = [0, 1, 0, 2, 2, 3, 1, 0, 3, 3, 3, 2, 1, 1, 0, 2, 0, 3, 1, 2];
        var rnd = new Random(3);
        var records = new List<byte[]>();
        for (int i = 0; i < channels.Length * 12; i++)
        {
            int channel = channels[i % channels.Length];
            var r = new RecordBuilder(10, 3)
            {
                X = 1000 + (channel * 5000) + i,
                Y = -2000 - (channel * 3000) + (i * 2),
                Z = (channel * 100) + (i % 7),
                Intensity = (ushort)((channel * 9000) + i),
                ReturnNumber = 1 + (i % 3),
                NumberOfReturns = 3,
                Channel = channel,
                Classification = (byte)(channel + 1),
                UserData = (byte)i,
                ScanAngle = (short)(channel * 1000),
                PointSource = (ushort)(channel + 10),
                GpsTime = 1000.0 + (channel * 50000.0) + (i * 0.001),
                Rgb = [(ushort)(channel * 10000 + i), (ushort)(channel * 7000 + i), (ushort)(i * 13)],
                Nir = (ushort)(channel * 11000 + i),
                WaveDescriptor = (byte)channel,
                WaveOffset = (ulong)(channel * 100000 + i * 64),
                WaveSize = 64,
                WaveFloats = [i, channel, -i, 0.5f],
                Extra = [(byte)channel, (byte)i, (byte)rnd.Next(256)],
            };
            records.Add(r.Build());
        }

        AssertChunkRoundTrip(10, 3, records);
    }

    [Fact]
    public void Gps_Time_Cases_Round_Trip()
    {
        // Equal times, small steps, steps backwards, jumps that start a new reference frame, returns to an earlier
        // frame and times that have to be stored whole.
        double[] times =
        [
            1000.0, 1000.0, 1000.0001, 1000.0002, 1000.0002, 1000.0001, 950.0, 1000.0003, 5.0e8, 5.0e8 + 0.0001,
            1000.0004, 5.0e8 + 0.0002, -12.5, -12.4999, 1.0e-9, 3.3e9, 1000.0005, 3.3e9 + 0.25, 0.0, 1000.0006,
            1000.0006, 1000.5, 1001.0, 1001.5, 1002.0, 1002.5, 7.0e5, 1003.0, 7.0e5 + 1.0, 1003.5,
        ];
        var records = new List<byte[]>();
        for (int i = 0; i < times.Length * 4; i++)
        {
            var r = new RecordBuilder(6, 0)
            {
                X = i * 3,
                Y = i * 5,
                Z = i,
                ReturnNumber = 1 + (i % 2),
                NumberOfReturns = 2,
                Channel = (i / 25) % 2,
                GpsTime = times[i % times.Length] + (i / times.Length),
            };
            records.Add(r.Build());
        }

        AssertChunkRoundTrip(6, 0, records);
    }

    [Fact]
    public void Fields_That_Never_Change_Give_Empty_Layers()
    {
        var records = new List<byte[]>();
        for (int i = 0; i < 200; i++)
        {
            var r = new RecordBuilder(10, 2)
            {
                X = i * 7,
                Y = -i * 3,
                Z = 5,
                Intensity = 100,
                Classification = 2,
                GpsTime = 1000.0,
                Rgb = [100, 200, 300],
                Nir = 400,
                WaveOffset = 64,
                WaveSize = 64,
                Extra = [9, (byte)(i % 3)],
            };
            records.Add(r.Build());
        }

        byte[] chunk = LazLayeredWriter.CompressChunk(10, 2, records);
        int recordLength = LazLayeredWriter.BaseRecordLength(10) + 2;
        uint[] layerSizes = LayerSizes(chunk, recordLength, layerCount: 9 + 2 + 1 + 2);
        Assert.Equal(0u, layerSizes[1]); // Z
        Assert.Equal(0u, layerSizes[4]); // intensity
        Assert.Equal(0u, layerSizes[8]); // GPS time
        Assert.Equal(0u, layerSizes[9]); // RGB
        Assert.Equal(0u, layerSizes[10]); // NIR
        Assert.Equal(0u, layerSizes[11]); // wave packet
        Assert.Equal(0u, layerSizes[12]); // first extra byte
        Assert.NotEqual(0u, layerSizes[13]); // second extra byte

        AssertChunkRoundTrip(10, 2, records);
    }

    [Fact]
    public void Selective_Decoding_Returns_The_Selected_Fields()
    {
        var records = Records(8, 2, 900, seed: 21);
        byte[] chunk = LazLayeredWriter.CompressChunk(8, 2, records);
        var items = LaszipLayeredItems.ForPointFormat(8, 40);
        var reader = new LaszipLayeredChunkReader(items, chunk, chunk.Length, records.Count, LaszipLayers.Points);
        byte[] record = new byte[items.RecordLength];
        for (int i = 0; i < records.Count; i++)
        {
            reader.ReadPoint(record);
            Assert.True(record.AsSpan(0, 14).SequenceEqual(records[i].AsSpan(0, 14)), $"point {i}: position or intensity");
            Assert.Equal(records[i][16], record[16]);
            Assert.True(record.AsSpan(30, 6).SequenceEqual(records[i].AsSpan(30, 6)), $"point {i}: colour");
        }
    }

    // One chunk of point format 10 with two extra bytes (48 records from Records(10, 2, 48, seed: 77)), compressed by a
    // widely used reference compressor of the format outside this repository. It checks the reader, and the test-only
    // writer, against data that neither of them produced.
    private const string ReferenceChunkFormat10 = """
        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
        """;

    [Fact]
    public void Chunk_From_A_Reference_Compressor_Decodes_To_Its_Records()
    {
        byte[] chunk = Convert.FromBase64String(ReferenceChunkFormat10.Replace("\n", "", StringComparison.Ordinal).Replace("\r", "", StringComparison.Ordinal));
        var records = Records(10, 2, 48, seed: 77);
        Assert.Equal(4, records.Select(r => (r[15] >> 4) & 3).Distinct().Count());

        var items = LaszipLayeredItems.ForPointFormat(10, 69);
        var reader = new LaszipLayeredChunkReader(items, chunk, chunk.Length, records.Count, LaszipLayers.All);
        byte[] record = new byte[items.RecordLength];
        for (int i = 0; i < records.Count; i++)
        {
            reader.ReadPoint(record);
            Assert.True(record.AsSpan().SequenceEqual(records[i]), $"record {i} differs");
        }

        // The test-only writer makes the same choices as the reference compressor, byte for byte.
        Assert.Equal(chunk, LazLayeredWriter.CompressChunk(10, 2, records));
    }

    [Fact]
    public void Item_Version_4_Is_Not_Supported()
    {
        using var dir = new TempDirectory();
        var records = Records(6, 0, 20, seed: 1);
        string path = dir.Write("v4.laz", LazLayeredWriter.BuildFile(6, 0, records, [20], variable: false, itemVersion: 4));

        Assert.Throws<NotSupportedException>(() => LazDocument.Open(path));
    }

    [Fact]
    public void Point_Format_6_With_Pointwise_Chunked_Compressor_Is_Not_Supported()
    {
        using var dir = new TempDirectory();
        var records = Records(6, 0, 20, seed: 1);
        byte[] file = LazLayeredWriter.BuildFile(6, 0, records, [20], variable: false, editLaszipRecord: vlr =>
        {
            BinaryPrimitives.WriteUInt16LittleEndian(vlr, 2);
            return vlr;
        });
        string path = dir.Write("compressor2.laz", file);

        Assert.Throws<NotSupportedException>(() => LazDocument.Open(path));
    }

    [Fact]
    public void Point_Format_6_In_Las_1_3_And_Format_3_In_Las_1_5_Are_Not_Supported()
    {
        using var dir = new TempDirectory();
        var records = Records(6, 0, 20, seed: 1);
        byte[] las13 = LazLayeredWriter.BuildFile(6, 0, records, [20], variable: false);
        las13[25] = 3;
        byte[] format3 = LazLayeredWriter.BuildFile(6, 0, records, [20], variable: false, minor: 5);
        format3[104] = 0x83;

        Assert.Throws<NotSupportedException>(() => LazDocument.Open(dir.Write("las13.laz", las13)));
        Assert.Throws<NotSupportedException>(() => LazDocument.Open(dir.Write("format3.laz", format3)));
    }

    [Fact]
    public void Items_That_Do_Not_Match_The_Record_Length_Are_Rejected()
    {
        using var dir = new TempDirectory();
        var records = Records(6, 3, 20, seed: 1);
        byte[] file = LazLayeredWriter.BuildFile(6, 3, records, [20], variable: false, editLaszipRecord: vlr =>
        {
            BinaryPrimitives.WriteUInt16LittleEndian(vlr.AsSpan(34 + 6 + 2), 2); // extra bytes item: 2 instead of 3
            return vlr;
        });
        string path = dir.Write("mismatch.laz", file);

        Assert.Throws<InvalidDataException>(() => LazDocument.Open(path));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(50)]
    public void Damaged_Chunks_Are_Rejected(int pointCount)
    {
        var records = Records(7, 0, pointCount, seed: 2);
        byte[] chunk = LazLayeredWriter.CompressChunk(7, 0, records);
        var items = LaszipLayeredItems.ForPointFormat(7, 36);
        int layerCount = 9 + 1;

        // Layer table cut off.
        Assert.Throws<InvalidDataException>(() =>
            new LaszipLayeredChunkReader(items, chunk, 36 + 4 + (layerCount * 4) - 1, records.Count, LaszipLayers.All));

        // A layer that reaches past the chunk.
        byte[] oversized = (byte[])chunk.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(oversized.AsSpan(36 + 4), (uint)chunk.Length);
        Assert.Throws<InvalidDataException>(() =>
            new LaszipLayeredChunkReader(items, oversized, oversized.Length, records.Count, LaszipLayers.All));

        // Point count of the chunk differs from the chunk table.
        Assert.Throws<InvalidDataException>(() =>
            new LaszipLayeredChunkReader(items, chunk, chunk.Length, records.Count + 1, LaszipLayers.All));

        // First record cut off.
        Assert.Throws<InvalidDataException>(() =>
            new LaszipLayeredChunkReader(items, chunk, 20, records.Count, LaszipLayers.All));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(50)]
    public void Damaged_Chunk_Point_Count_In_A_File_Throws_InvalidDataException_At_Open(int pointCount)
    {
        using var dir = new TempDirectory();
        var records = Records(7, 0, pointCount, seed: 2);
        byte[] file = LazLayeredWriter.BuildFile(7, 0, records, [pointCount], variable: false);
        int pointDataOffset = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(96));
        int chunkStart = pointDataOffset + 8;
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(chunkStart + 36), (uint)(pointCount + 1)); // declared point count
        string path = dir.Write("damaged.laz", file);

        Assert.Throws<InvalidDataException>(() => LazDocument.Open(path));
    }

    [Theory]
    [InlineData(6, true)]
    [InlineData(7, true)]
    [InlineData(8, false)]
    public void Copc_Layered_Nodes_Read_Every_Point(int pointFormat, bool withLaszipRecord)
    {
        using var dir = new TempDirectory();
        var all = Records(pointFormat, 0, 1300, seed: 40 + pointFormat);
        List<List<byte[]>> nodes = [all.Take(700).ToList(), all.Skip(700).Take(1).ToList(), all.Skip(701).ToList()];
        string path = dir.Write("layered.copc.laz", BuildCopc(pointFormat, nodes, withLaszipRecord));

        using var doc = CopcDocument.Open(path);
        Assert.Empty(doc.Warnings);
        var scan = Assert.Single(doc.Scans);
        Assert.Equal(all.Count, scan.PointCount);
        AssertPoints(pointFormat, all, scan.ReadPoints().ToList());
    }

    [Fact]
    public void Ept_Laszip_Tile_Of_Point_Format_7_Reads_Every_Point()
    {
        using var dir = new TempDirectory();
        var records = Records(7, 0, 400, seed: 70);
        var samples = records.Select(r => new EptSamplePoint(
            BinaryPrimitives.ReadInt32LittleEndian(r) * 0.01,
            BinaryPrimitives.ReadInt32LittleEndian(r.AsSpan(4)) * 0.01,
            BinaryPrimitives.ReadInt32LittleEndian(r.AsSpan(8)) * 0.01)).ToList();
        var (manifest, hierarchy, _, _) = SyntheticFixtures.CreateSyntheticEpt(samples, dataType: "laszip");
        string eptPath = dir.WriteText("ept.json", manifest);
        dir.WriteText("ept-hierarchy/0-0-0-0.json", hierarchy);
        dir.Write("ept-data/0-0-0-0.laz", LazLayeredWriter.BuildFile(7, 0, records, [150, 250], variable: true));

        using var doc = EptDocument.Open(eptPath);
        AssertPoints(7, records, doc.ReadAllPoints().ToList());
    }

    // ---- helpers --------------------------------------------------------------------------------------------------

    private static void AssertChunkRoundTrip(int pointFormat, int extraBytes, List<byte[]> records)
    {
        int recordLength = LazLayeredWriter.BaseRecordLength(pointFormat) + extraBytes;
        byte[] chunk = LazLayeredWriter.CompressChunk(pointFormat, extraBytes, records);
        var items = LaszipLayeredItems.ForPointFormat(pointFormat, recordLength);
        var reader = new LaszipLayeredChunkReader(items, chunk, chunk.Length, records.Count, LaszipLayers.All);
        byte[] record = new byte[recordLength];
        for (int i = 0; i < records.Count; i++)
        {
            reader.ReadPoint(record);
            if (!record.AsSpan().SequenceEqual(records[i]))
                Assert.Fail($"Record {i} differs: expected {Convert.ToHexString(records[i])}, read {Convert.ToHexString(record)}.");
        }
        Assert.Equal(0, reader.Remaining);
    }

    private static void AssertPoints(int pointFormat, List<byte[]> records, List<PclPoint> points)
    {
        Assert.Equal(records.Count, points.Count);
        int rgbOffset = 30;
        for (int i = 0; i < records.Count; i++)
        {
            byte[] r = records[i];
            var p = points[i];
            Assert.Equal(BinaryPrimitives.ReadInt32LittleEndian(r) * 0.01, p.Position.X, 9);
            Assert.Equal(BinaryPrimitives.ReadInt32LittleEndian(r.AsSpan(4)) * 0.01, p.Position.Y, 9);
            Assert.Equal(BinaryPrimitives.ReadInt32LittleEndian(r.AsSpan(8)) * 0.01, p.Position.Z, 9);
            Assert.Equal(BinaryPrimitives.ReadUInt16LittleEndian(r.AsSpan(12)) / 65535.0f, p.Intensity);
            Assert.Equal(r[16], p.Classification);
            Assert.Equal((PclClassificationFlags)(r[15] & 0x0F), p.ClassificationFlags);
            if (pointFormat is 7 or 8 or 10)
            {
                var expected = new PclColor(
                    (byte)(BinaryPrimitives.ReadUInt16LittleEndian(r.AsSpan(rgbOffset)) / 257),
                    (byte)(BinaryPrimitives.ReadUInt16LittleEndian(r.AsSpan(rgbOffset + 2)) / 257),
                    (byte)(BinaryPrimitives.ReadUInt16LittleEndian(r.AsSpan(rgbOffset + 4)) / 257));
                Assert.Equal(expected, p.Color);
            }
            else
            {
                Assert.Null(p.Color);
            }
        }
    }

    private static uint[] LayerSizes(byte[] chunk, int recordLength, int layerCount)
    {
        var sizes = new uint[layerCount];
        for (int i = 0; i < layerCount; i++)
            sizes[i] = BinaryPrimitives.ReadUInt32LittleEndian(chunk.AsSpan(recordLength + 4 + (i * 4)));
        return sizes;
    }

    /// <summary>
    /// Records with a mix of changes: scanner channel switches, return numbers, small and large coordinate steps, GPS
    /// times that step, go back, jump to new reference frames and return to earlier ones, colours with equal and unequal
    /// components, wave packet offsets that follow the previous packet, step or are stored whole, and extra bytes.
    /// </summary>
    private static List<byte[]> Records(int pointFormat, int extraBytes, int count, int seed)
    {
        var rnd = new Random(seed);
        var r = new RecordBuilder(pointFormat, extraBytes)
        {
            Intensity = 100,
            ReturnNumber = 1,
            NumberOfReturns = 1,
            Classification = 2,
            PointSource = 7,
            GpsTime = 1000.0,
            Rgb = [1000, 2000, 3000],
            Nir = 500,
            WaveSize = 64,
        };
        var earlierTimes = new List<double> { 1000.0 };
        var records = new List<byte[]>(count);
        for (int i = 0; i < count; i++)
        {
            if (rnd.NextDouble() < 0.2) r.Channel = rnd.Next(4);
            r.X += rnd.Next(-50, 51);
            r.Y += rnd.Next(-50, 51);
            r.Z += rnd.Next(-20, 21);
            if (rnd.NextDouble() < 0.01) r.X += rnd.Next(-2_000_000, 2_000_000);
            if (rnd.NextDouble() < 0.3)
            {
                r.NumberOfReturns = rnd.Next(1, 16);
                r.ReturnNumber = rnd.Next(1, r.NumberOfReturns + 1);
            }
            else if (r.ReturnNumber < r.NumberOfReturns)
            {
                r.ReturnNumber++;
            }

            double g = rnd.NextDouble();
            if (g < 0.3) r.GpsTime += 0.0001;
            else if (g < 0.35) r.GpsTime += rnd.NextDouble() * 1e5;
            else if (g < 0.4) r.GpsTime -= 0.0005;
            else if (g < 0.42) r.GpsTime = rnd.NextDouble() * 1e9;
            else if (g < 0.45) r.GpsTime = earlierTimes[rnd.Next(earlierTimes.Count)];
            if (earlierTimes.Count < 16 && rnd.NextDouble() < 0.05) earlierTimes.Add(r.GpsTime);

            if (rnd.NextDouble() < 0.5) r.Intensity = (ushort)rnd.Next(65536);
            if (rnd.NextDouble() < 0.2) r.Classification = (byte)rnd.Next(256);
            if (rnd.NextDouble() < 0.1) r.ScanAngle = (short)rnd.Next(-30000, 30001);
            if (rnd.NextDouble() < 0.05) r.PointSource = (ushort)rnd.Next(65536);
            if (rnd.NextDouble() < 0.1) r.UserData = (byte)rnd.Next(256);
            r.ClassificationFlags = rnd.NextDouble() < 0.1 ? rnd.Next(16) : 0;
            r.ScanDirection = rnd.Next(2);
            r.EdgeOfFlightLine = rnd.NextDouble() < 0.05 ? 1 : 0;

            if (rnd.NextDouble() < 0.5)
            {
                if (rnd.NextDouble() < 0.5)
                    r.Rgb = [(ushort)rnd.Next(65536), (ushort)rnd.Next(65536), (ushort)rnd.Next(65536)];
                else
                    r.Rgb = [.. Enumerable.Repeat((ushort)rnd.Next(65536), 3)];
            }
            if (rnd.NextDouble() < 0.5) r.Nir = (ushort)rnd.Next(65536);

            double w = rnd.NextDouble();
            if (w < 0.3) r.WaveOffset += r.WaveSize;
            else if (w < 0.5) r.WaveOffset = unchecked(r.WaveOffset + (ulong)rnd.Next(-1000, 1001));
            else if (w < 0.55) r.WaveOffset = (ulong)rnd.NextInt64(1L << 60);
            if (rnd.NextDouble() < 0.2) r.WaveSize = (uint)rnd.Next(1 << 20);
            r.WaveDescriptor = (byte)rnd.Next(3);
            r.WaveFloats = [(float)rnd.NextDouble(), (float)rnd.NextDouble(), (float)rnd.NextDouble(), (float)rnd.NextDouble()];

            for (int k = 0; k < extraBytes; k++) r.Extra[k] = rnd.NextDouble() < 0.5 ? (byte)rnd.Next(256) : (byte)0;
            records.Add(r.Build());
        }
        return records;
    }

    /// <summary>COPC file of LAS 1.4 with one octree node per entry of <paramref name="nodes"/>.</summary>
    private static byte[] BuildCopc(int pointFormat, List<List<byte[]>> nodes, bool withLaszipRecord)
    {
        int recordLength = LazLayeredWriter.BaseRecordLength(pointFormat);
        byte[] laszip = LazLayeredWriter.LaszipRecord(pointFormat, 0, uint.MaxValue);
        int vlrBytes = 54 + 160 + (withLaszipRecord ? 54 + laszip.Length : 0);
        int pointDataOffset = 375 + vlrBytes;
        long total = nodes.Sum(n => (long)n.Count);

        byte[] header = new byte[375];
        "LASF"u8.CopyTo(header);
        header[24] = 1;
        header[25] = 4;
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(94), 375);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(96), (uint)pointDataOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(100), withLaszipRecord ? 2u : 1u);
        header[104] = (byte)(pointFormat | 0x80);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(105), (ushort)recordLength);
        for (int i = 0; i < 3; i++) BinaryPrimitives.WriteDoubleLittleEndian(header.AsSpan(131 + (i * 8)), 0.01);
        for (int i = 0; i < 6; i++)
            BinaryPrimitives.WriteDoubleLittleEndian(header.AsSpan(179 + (i * 8)), i % 2 == 0 ? 1e5 : -1e5);
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(247), (ulong)total);

        var chunks = nodes.Select(n => LazLayeredWriter.CompressChunk(pointFormat, 0, n)).ToList();
        int hierarchyOffset = pointDataOffset;
        int hierarchySize = nodes.Count * 32;

        byte[] info = new byte[160];
        BinaryPrimitives.WriteDoubleLittleEndian(info.AsSpan(24), 1e5); // half size around the origin
        BinaryPrimitives.WriteDoubleLittleEndian(info.AsSpan(32), 1.0);
        BinaryPrimitives.WriteUInt64LittleEndian(info.AsSpan(40), (ulong)hierarchyOffset);
        BinaryPrimitives.WriteUInt64LittleEndian(info.AsSpan(48), (ulong)hierarchySize);

        byte[] hierarchy = new byte[hierarchySize];
        long chunkOffset = hierarchyOffset + hierarchySize;
        for (int i = 0; i < nodes.Count; i++)
        {
            var entry = hierarchy.AsSpan(i * 32, 32);
            BinaryPrimitives.WriteInt32LittleEndian(entry, i == 0 ? 0 : 1);
            BinaryPrimitives.WriteInt32LittleEndian(entry[4..], i == 0 ? 0 : (i - 1) & 1);
            BinaryPrimitives.WriteInt32LittleEndian(entry[8..], i == 0 ? 0 : ((i - 1) >> 1) & 1);
            BinaryPrimitives.WriteInt32LittleEndian(entry[12..], 0);
            BinaryPrimitives.WriteUInt64LittleEndian(entry[16..], (ulong)chunkOffset);
            BinaryPrimitives.WriteInt32LittleEndian(entry[24..], chunks[i].Length);
            BinaryPrimitives.WriteInt32LittleEndian(entry[28..], nodes[i].Count);
            chunkOffset += chunks[i].Length;
        }

        var file = new List<byte>(header);
        file.AddRange(VlrHeader("copc", 1, 160));
        file.AddRange(info);
        if (withLaszipRecord)
        {
            file.AddRange(VlrHeader("laszip encoded", 22204, laszip.Length));
            file.AddRange(laszip);
        }
        file.AddRange(hierarchy);
        foreach (var chunk in chunks) file.AddRange(chunk);
        return [.. file];
    }

    private static byte[] VlrHeader(string userId, ushort recordId, int length)
    {
        byte[] vlr = new byte[54];
        Encoding.ASCII.GetBytes(userId).CopyTo(vlr, 2);
        BinaryPrimitives.WriteUInt16LittleEndian(vlr.AsSpan(18), recordId);
        BinaryPrimitives.WriteUInt16LittleEndian(vlr.AsSpan(20), (ushort)length);
        return vlr;
    }

    /// <summary>Fields of one point record of formats 6 to 10, written in the LAS 1.4 layout.</summary>
    private sealed class RecordBuilder(int pointFormat, int extraBytes)
    {
        public int X, Y, Z;
        public ushort Intensity;
        public int ReturnNumber = 1, NumberOfReturns = 1;
        public int ClassificationFlags, Channel, ScanDirection, EdgeOfFlightLine;
        public byte Classification, UserData;
        public short ScanAngle;
        public ushort PointSource;
        public double GpsTime;
        public ushort[] Rgb = [0, 0, 0];
        public ushort Nir;
        public byte WaveDescriptor;
        public ulong WaveOffset;
        public uint WaveSize;
        public float[] WaveFloats = [0, 0, 0, 0];
        public byte[] Extra = new byte[extraBytes];

        public byte[] Build()
        {
            byte[] r = new byte[LazLayeredWriter.BaseRecordLength(pointFormat) + extraBytes];
            BinaryPrimitives.WriteInt32LittleEndian(r, X);
            BinaryPrimitives.WriteInt32LittleEndian(r.AsSpan(4), Y);
            BinaryPrimitives.WriteInt32LittleEndian(r.AsSpan(8), Z);
            BinaryPrimitives.WriteUInt16LittleEndian(r.AsSpan(12), Intensity);
            r[14] = (byte)((NumberOfReturns << 4) | ReturnNumber);
            r[15] = (byte)((EdgeOfFlightLine << 7) | (ScanDirection << 6) | (Channel << 4) | ClassificationFlags);
            r[16] = Classification;
            r[17] = UserData;
            BinaryPrimitives.WriteInt16LittleEndian(r.AsSpan(18), ScanAngle);
            BinaryPrimitives.WriteUInt16LittleEndian(r.AsSpan(20), PointSource);
            BinaryPrimitives.WriteDoubleLittleEndian(r.AsSpan(22), GpsTime);
            int at = 30;
            if (pointFormat is 7 or 8 or 10)
            {
                for (int i = 0; i < 3; i++) BinaryPrimitives.WriteUInt16LittleEndian(r.AsSpan(at + (i * 2)), Rgb[i]);
                at += 6;
                if (pointFormat != 7)
                {
                    BinaryPrimitives.WriteUInt16LittleEndian(r.AsSpan(at), Nir);
                    at += 2;
                }
            }
            if (pointFormat is 9 or 10)
            {
                r[at] = WaveDescriptor;
                BinaryPrimitives.WriteUInt64LittleEndian(r.AsSpan(at + 1), WaveOffset);
                BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(at + 9), WaveSize);
                for (int i = 0; i < 4; i++) BinaryPrimitives.WriteSingleLittleEndian(r.AsSpan(at + 13 + (i * 4)), WaveFloats[i]);
                at += 29;
            }
            Extra.CopyTo(r, at);
            return r;
        }
    }
}
