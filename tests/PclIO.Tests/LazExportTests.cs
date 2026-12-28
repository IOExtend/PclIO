using System.Buffers.Binary;
using PclIO.Export;
using PclIO.Formats.Laz;
using Xunit;

namespace PclIO.Tests;

public sealed class LazExportTests
{
    private const string Wkt = "PROJCS[\"WGS 84 / UTM zone 32N\",GEOGCS[\"WGS 84\",DATUM[\"WGS_1984\",SPHEROID[\"WGS 84\",6378137,298.257223563]],"
        + "PRIMEM[\"Greenwich\",0],UNIT[\"degree\",0.0174532925199433]],PROJECTION[\"Transverse_Mercator\"],PARAMETER[\"latitude_of_origin\",0],"
        + "PARAMETER[\"central_meridian\",9],PARAMETER[\"scale_factor\",0.9996],PARAMETER[\"false_easting\",500000],"
        + "PARAMETER[\"false_northing\",0],UNIT[\"metre\",1]]";

    // A scan line of points with noise, jumps, grey and coloured points, missing values and repeated positions, so that
    // every branch of the item coders is taken.
    private static List<PclPoint> Points(int count, bool extendedClasses = false)
    {
        var random = new Random(1234);
        var points = new List<PclPoint>(count);
        double x = 500_000, y = 5_400_000, z = 120;
        for (int i = 0; i < count; i++)
        {
            int kind = random.Next(10);
            if (kind == 0) { x += random.Next(-50_000, 50_000) * 0.001; y += random.Next(-50_000, 50_000) * 0.001; }
            else if (kind != 1) { x += random.Next(1, 40) * 0.001; y += random.Next(-5, 5) * 0.001; }
            z += random.Next(-20, 21) * 0.001;

            PclColor? color = random.Next(6) switch
            {
                0 => null,
                1 => new PclColor(128, 128, 128),
                2 => new PclColor((byte)(i % 256), (byte)(i % 256), (byte)(i % 256)),
                _ => new PclColor((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256)),
            };
            float? intensity = random.Next(5) == 0 ? null : (float)random.NextDouble();
            byte? classification = random.Next(4) == 0 ? null : (byte)random.Next(extendedClasses ? 256 : 32);
            var flags = (PclClassificationFlags)random.Next(extendedClasses ? 16 : 8);
            points.Add(new PclPoint(new PclVector3(x, y, z), color, intensity) { Classification = classification, ClassificationFlags = flags });
        }

        return points;
    }

    private static byte[] Write(PclDocument doc, PclLasOptions? options, bool compressed, bool seekable = true)
    {
        using var ms = new MemoryStream();
        Stream output = seekable ? ms : new ForwardOnlyStream(ms);
        if (compressed) PclLazExporter.Export(doc, output, null, options);
        else PclLasExporter.Export(doc, output, null, options);
        return ms.ToArray();
    }

    private static List<PclPoint> Read(byte[] bytes, string extension, out PclDocument document, TempDirectory dir)
    {
        string path = Path.Combine(dir.Root, "cloud" + Guid.NewGuid().ToString("N") + extension);
        File.WriteAllBytes(path, bytes);
        document = PclFile.Open(path);
        return [.. document.ReadAllPoints(new PclReadOptions())];
    }

    public static TheoryData<int, int> Formats => new()
    {
        { 2, 120_003 },
        { 6, 50_000 },
        { 7, 100_001 },
        { 8, 7 },
    };

    [Theory]
    [MemberData(nameof(Formats))]
    public void Laz_Reads_Back_The_Points_Of_The_Las_Export_And_Is_Smaller(int pointFormat, int count)
    {
        var points = Points(count, extendedClasses: pointFormat != 2);
        using var doc = new FakeDocument(() => points, "sample.xyz", points.Count, Wkt);
        var options = new PclLasOptions { Version = pointFormat == 2 ? LasVersion.V12 : LasVersion.V14, PointFormat = pointFormat };

        byte[] las = Write(doc, options, compressed: false);
        byte[] laz = Write(doc, options, compressed: true);
        using var dir = new TempDirectory();
        var fromLas = Read(las, ".las", out var lasDoc, dir);
        var fromLaz = Read(laz, ".laz", out var lazDoc, dir);
        using (lasDoc)
        using (lazDoc)
        {
            Assert.IsType<LazDocument>(lazDoc);
            Assert.Equal(pointFormat, ((LazDocument)lazDoc).PointFormat);
            Assert.Equal(lasDoc.CoordinateSystem, lazDoc.CoordinateSystem);
            Assert.Equal(count, fromLaz.Count);
            Assert.Equal(fromLas, fromLaz);
        }

        // The header and the records it describes are those of the LAS export, apart from the compression mark
        Assert.Equal(las[105..107], laz[105..107]);
        Assert.Equal(las[107..111], laz[107..111]);
        Assert.Equal(las[131..227], laz[131..227]);
        Assert.Equal(pointFormat | 0x80, laz[104]);
        if (count > 1000) Assert.True(laz.Length * 2 < las.Length, $"LAZ {laz.Length} bytes, LAS {las.Length} bytes");
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(1u)]
    public void Laz_Rejects_A_Chunk_Table_That_Does_Not_Cover_The_Header_Count(uint tableChunks)
    {
        var points = Enumerable.Range(0, 50_001).Select(i => new PclPoint(new PclVector3(i, 0, 0))).ToArray();
        using var doc = new FakeDocument(() => points, "sample.xyz", points.Length);
        byte[] file = Write(doc, null, compressed: true);
        int pointData = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(96));
        int table = checked((int)BinaryPrimitives.ReadInt64LittleEndian(file.AsSpan(pointData)));
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(table + 4), tableChunks);
        using var dir = new TempDirectory();
        string path = dir.Write("short-table.laz", file);

        Assert.Throws<InvalidDataException>(() => LazDocument.Open(path));
    }

    [Theory]
    [InlineData(2, 0, 0)]
    [InlineData(7, 0, 0)]
    [InlineData(2, 1, 50_000)]
    [InlineData(7, 1, 50_000)]
    [InlineData(2, 2, 50_000)]
    public void Laz_Rejects_Chunks_That_Would_Be_Silently_Omitted(int pointFormat, int tableChunks, int headerCount)
    {
        var points = Enumerable.Range(0, 50_003).Select(i => new PclPoint(new PclVector3(i, 0, 0))).ToArray();
        using var doc = new FakeDocument(() => points, "sample.xyz", points.Length, Wkt);
        var options = new PclLasOptions { Version = pointFormat == 2 ? LasVersion.V12 : LasVersion.V14, PointFormat = pointFormat };
        byte[] file = Write(doc, options, compressed: true);
        int pointData = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(96));
        int table = checked((int)BinaryPrimitives.ReadInt64LittleEndian(file.AsSpan(pointData)));
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(table + 4)));
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(table + 4), (uint)tableChunks);
        if (pointFormat == 2)
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(107), (uint)headerCount);
        else
            BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan(247), (ulong)headerCount);
        using var dir = new TempDirectory();
        string path = dir.Write("omitted-chunk.laz", file);

        Assert.Throws<InvalidDataException>(() => LazDocument.Open(path));
        string output = dir.PathOf("omitted-chunk.xyz");
        using var stderr = new StringWriter();
        Assert.Equal(CommandLine.Program.ExitFormatError,
            CommandLine.Program.Run(["export", path, output], TextWriter.Null, stderr));
        Assert.False(File.Exists(output));
    }

    [Theory]
    [InlineData(50_001, 50_002)]
    [InlineData(50_003, 50_002)]
    [InlineData(50_002, 50_001)]
    [InlineData(50_002, 50_003)]
    public void Laz_Pointwise_Rejects_Wrong_Final_Count_During_Full_Read(int actualCount, int declaredCount)
    {
        var points = Enumerable.Range(0, actualCount)
            .Select(i => new PclPoint(new PclVector3(i * 0.01, 0, 0))).ToArray();
        using var doc = new FakeDocument(() => points, "sample.xyz", points.Length);
        byte[] file = Write(doc, new PclLasOptions { Version = LasVersion.V12, PointFormat = 2 }, compressed: true);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(107), (uint)declaredCount);
        using var dir = new TempDirectory();
        string path = dir.Write("wrong-final-count.laz", file);
        using var laz = LazDocument.Open(path);
        Assert.Equal(declaredCount, laz.TotalPointCount);
        Assert.Equal(5, laz.ReadAllPoints(new PclReadOptions { MaxPoints = 5 }).Count());
        Assert.Throws<InvalidDataException>(() => laz.ReadAllPoints().ToList());
        string output = dir.PathOf("wrong-final-count.xyz");
        Assert.Equal(CommandLine.Program.ExitFormatError,
            CommandLine.Program.Run(["export", path, output], TextWriter.Null, TextWriter.Null));
        Assert.False(File.Exists(output));
    }

    [Fact]
    public void Laz_Pointwise_Arithmetic_Termination_Requires_Zero_Lookahead()
    {
        var encoder = new LaszipArithmeticEncoder();
        encoder.WriteBits(3, 2);
        encoder.Done();
        byte[] bytes = encoder.Bytes.ToArray();
        var good = new LaszipArithmeticDecoder(bytes);
        Assert.Equal(2u, good.ReadBits(3));
        good.ValidatePointwiseEnd();

        // The changed low bit still lies in the final arithmetic interval, but is not valid padding.
        bytes[^1] = 1;
        var bad = new LaszipArithmeticDecoder(bytes);
        Assert.Equal(2u, bad.ReadBits(3));
        Assert.Throws<InvalidDataException>(bad.ValidatePointwiseEnd);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public void Laz_Pointwise_Empty_Trailing_Chunk_Without_Seed_Is_Accepted(int byteCount)
    {
        var points = Enumerable.Range(0, 50_000).Select(i => new PclPoint(new PclVector3(i, 0, 0))).ToArray();
        using var doc = new FakeDocument(() => points, "sample.xyz", points.Length);
        byte[] file = Write(doc, new PclLasOptions { Version = LasVersion.V12, PointFormat = 2 }, compressed: true);
        int pointData = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(96));
        int table = checked((int)BinaryPrimitives.ReadInt64LittleEndian(file.AsSpan(pointData)));
        int chunkLength = table - pointData - 8;
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(table + 4)));
        BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan(pointData), table + byteCount);
        var encoder = new LaszipArithmeticEncoder();
        encoder.Done();
        byte[] empty = byteCount == 0 ? [] : encoder.Bytes.ToArray();
        Assert.Equal(byteCount, empty.Length);
        file = [.. file[..table], .. empty,
            .. LazLayeredWriter.CompressChunkTable([(50_000, chunkLength), (0, byteCount)], variable: false)];

        using var dir = new TempDirectory();
        using var laz = LazDocument.Open(dir.Write("trailing-empty.laz", file));
        Assert.Equal(points.Select(p => p.Position), laz.Scans[0].ReadPoints().Select(p => p.Position));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(25)]
    public void Laz_Pointwise_Rejects_Truncated_Seed_Declared_Empty(int byteCount)
    {
        const int count = 50_001;
        var points = Enumerable.Range(0, count).Select(i => new PclPoint(new PclVector3(i, 0, 0))).ToArray();
        using var doc = new FakeDocument(() => points, "sample.xyz", points.Length);
        byte[] file = Write(doc, new PclLasOptions { Version = LasVersion.V12, PointFormat = 2 }, compressed: true);
        int pointData = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(96));
        int table = checked((int)BinaryPrimitives.ReadInt64LittleEndian(file.AsSpan(pointData)));
        // Encode the first chunk independently; the final chunk in the original contains a raw seed and
        // an arithmetic ending. Retain only a prefix of that seed and write a matching chunk table.
        using var firstDoc = new FakeDocument(() => points.Take(count - 1), "sample.xyz", count - 1);
        byte[] first = Write(firstDoc, new PclLasOptions { Version = LasVersion.V12, PointFormat = 2 }, compressed: true);
        int firstTable = checked((int)BinaryPrimitives.ReadInt64LittleEndian(first.AsSpan(pointData)));
        int firstLength = firstTable - pointData - 8;
        Assert.Equal(first.AsSpan(pointData + 8, firstLength).ToArray(), file.AsSpan(pointData + 8, firstLength).ToArray());
        Assert.True(firstTable + byteCount < table);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(107), count - 1);
        BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan(pointData), firstTable + byteCount);
        file = [.. file[..(firstTable + byteCount)],
            .. LazLayeredWriter.CompressChunkTable([(count - 1, firstLength), (0, byteCount)], variable: false)];
        using var dir = new TempDirectory();
        string path = dir.Write("truncated-seed.laz", file);
        Assert.Throws<InvalidDataException>(() => LazDocument.Open(path));
        string output = dir.PathOf("truncated-seed.xyz");
        Assert.Equal(CommandLine.Program.ExitFormatError,
            CommandLine.Program.Run(["export", path, output], TextWriter.Null, TextWriter.Null));
        Assert.False(File.Exists(output));
    }

    [Fact]
    public void Laz_Format2_Reads_Zero_Intensity_After_Each_Nonzero_Chunk_Seed()
    {
        const int chunkSize = 50_000;
        const float seedIntensity = 1f / ushort.MaxValue;
        var points = Enumerable.Range(0, chunkSize + 3).Select(i => new PclPoint(new PclVector3(i, 0, 0),
            Intensity: i is 0 or chunkSize ? seedIntensity : 0f)).ToArray();
        using var doc = new FakeDocument(() => points, "sample.xyz", points.Length);
        var options = new PclLasOptions { Version = LasVersion.V12, PointFormat = 2 };
        using var dir = new TempDirectory();

        var read = Read(Write(doc, options, compressed: true), ".laz", out var lazDoc, dir);
        using (lazDoc)
        {
            Assert.Equal(points.Select(p => p.Position), read.Select(p => p.Position));
            Assert.Equal(points.Select(p => p.Intensity), read.Select(p => p.Intensity));
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(7)]
    public void Laz_Written_To_A_Forward_Only_Stream_Stores_The_Chunk_Table_Offset_At_The_End(int pointFormat)
    {
        var points = Points(60_000);
        using var doc = new FakeDocument(() => points, "sample.xyz", points.Count, Wkt);
        var options = new PclLasOptions { Version = pointFormat == 2 ? LasVersion.V12 : LasVersion.V14, PointFormat = pointFormat };
        byte[] seekable = Write(doc, options, compressed: true);
        byte[] forward = Write(doc, options, compressed: true, seekable: false);

        int pointData = (int)BinaryPrimitives.ReadUInt32LittleEndian(forward.AsSpan(96));
        long tableOffset = BinaryPrimitives.ReadInt64LittleEndian(seekable.AsSpan(pointData));
        Assert.Equal(-1, BinaryPrimitives.ReadInt64LittleEndian(forward.AsSpan(pointData)));
        Assert.Equal(tableOffset, BinaryPrimitives.ReadInt64LittleEndian(forward.AsSpan(forward.Length - 8)));
        Assert.Equal(seekable.Length + 8, forward.Length);
        Assert.Equal(seekable.AsSpan(pointData + 8).ToArray(), forward.AsSpan(pointData + 8, seekable.Length - pointData - 8).ToArray());

        using var dir = new TempDirectory();
        var read = Read(forward, ".laz", out var lazDoc, dir);
        using (lazDoc) Assert.Equal(points.Count, read.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Cli_Export_Writes_Laz_By_Extension_And_With_Las14(bool las14)
    {
        using var dir = new TempDirectory();
        string input = Path.Combine(dir.Root, "input.las");
        string output = Path.Combine(dir.Root, "output.laz");
        var points = Points(1000);
        using (var source = new FakeDocument(() => points, "sample.xyz", points.Count, Wkt))
            File.WriteAllBytes(input, Write(source, new PclLasOptions { Version = LasVersion.V14, PointFormat = 7 }, compressed: false));

        using var stderr = new StringWriter();
        string[] args = las14 ? ["export", input, output, "--las14"] : ["export", input, output];
        Assert.Equal(CommandLine.Program.ExitOk, CommandLine.Program.Run(args, TextWriter.Null, stderr));

        using var source2 = PclFile.Open(input);
        using var written = Assert.IsType<LazDocument>(PclFile.Open(output));
        Assert.Equal(las14 ? 7 : 2, written.PointFormat);
        Assert.Equal(source2.ReadAllPoints().Select(p => p.Position), written.ReadAllPoints().Select(p => p.Position));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Cli_Laz_Export_Rejects_The_Reserved_Copc_Suffix(bool explicitFormat, bool existingOutput)
    {
        using var dir = new TempDirectory();
        string input = dir.Write("input.las", SyntheticFixtures.CreateSyntheticLas());
        string output = dir.PathOf(explicitFormat ? "output.CoPc.LaZ" : "output.copc.laz");
        byte[] original = [1, 2, 3];
        if (existingOutput) File.WriteAllBytes(output, original);

        var args = new List<string> { "export", input, output };
        if (explicitFormat) args.AddRange(["--format", "laz"]);
        if (existingOutput) args.Add("--force");
        using var stderr = new StringWriter();
        Assert.Equal(CommandLine.Program.ExitUsage, CommandLine.Program.Run([.. args], TextWriter.Null, stderr));
        Assert.Contains("LAZ, not COPC", stderr.ToString());
        if (existingOutput) Assert.Equal(original, File.ReadAllBytes(output));
        else Assert.False(File.Exists(output));
    }

    [Theory]
    [InlineData("output.bin")]
    [InlineData("output.las")]
    public void Cli_Laz_Export_With_Explicit_Format_Requires_A_Laz_Name(string name)
    {
        using var dir = new TempDirectory();
        string input = dir.Write("input.las", SyntheticFixtures.CreateSyntheticLas());
        string output = dir.PathOf(name);

        using var stderr = new StringWriter();
        Assert.Equal(CommandLine.Program.ExitUsage, CommandLine.Program.Run(["export", input, output, "--format", "laz"], TextWriter.Null, stderr));
        Assert.Contains(".laz file name", stderr.ToString());
        Assert.False(File.Exists(output));
    }

    [Fact]
    public void Cli_Laz_Export_With_Explicit_Format_Writes_A_Readable_Laz_Name()
    {
        using var dir = new TempDirectory();
        string input = dir.Write("input.las", SyntheticFixtures.CreateSyntheticLas());
        string output = dir.PathOf("output.LAZ");

        using var stderr = new StringWriter();
        Assert.Equal(CommandLine.Program.ExitOk, CommandLine.Program.Run(["export", input, output, "--format", "laz"], TextWriter.Null, stderr));
        using var written = Assert.IsType<LazDocument>(PclFile.Open(output));
        Assert.Equal(2, written.PointFormat);
    }

    [Fact]
    public void Laz_Without_Points_Reads_Back_Empty()
    {
        using var doc = FakeDocument.Of();
        byte[] laz = Write(doc, null, compressed: true);
        using var dir = new TempDirectory();
        var read = Read(laz, ".laz", out var lazDoc, dir);
        using (lazDoc)
        {
            Assert.IsType<LazDocument>(lazDoc);
            Assert.Empty(read);
        }
    }

    [Fact]
    public void Laz_Is_Detected_As_Laz_And_Reports_Skipped_Points()
    {
        using var doc = FakeDocument.Of(new PclPoint(new PclVector3(1, 2, 3)), new PclPoint(new PclVector3(double.NaN, 0, 0)));
        using var ms = new MemoryStream();
        Assert.Equal(1, PclLazExporter.Export(doc, ms, null, out long skipped));
        Assert.Equal(1, skipped);
        ms.Position = 0;
        Assert.Equal(PclFileKind.Laz, PclFile.DetectKind(ms, "out.laz"));
    }

    [Fact]
    public void Laz_Rejects_What_The_Las_Export_Rejects_Before_Writing()
    {
        using var doc = FakeDocument.Of(new PclPoint(new PclVector3(1, 2, 3)) { Classification = 40 });
        using var ms = new MemoryStream();
        Assert.Throws<NotSupportedException>(() => PclLazExporter.Export(doc, ms));
        Assert.Equal(0, ms.Length);
    }

    [Fact]
    public void Arithmetic_Coder_Round_Trips_Bits_Symbols_And_Raw_Values()
    {
        var random = new Random(7);
        var ops = new List<(int Kind, uint Value)>();
        for (int i = 0; i < 20_000; i++)
        {
            int kind = random.Next(4);
            uint value = kind switch
            {
                0 => (uint)random.Next(2),
                1 => (uint)(random.Next(10) < 8 ? random.Next(3) : random.Next(300)),
                2 => (uint)random.Next(1 << 16),
                _ => (uint)random.NextInt64(1L << 32),
            };
            ops.Add((kind, value));
        }

        var enc = new LaszipArithmeticEncoder();
        var bit = new LaszipBitModel();
        var symbols = new LaszipDataModel(300);
        var ints = new LaszipIntegerEncoder(enc, 32, 2);
        foreach (var (kind, value) in ops)
        {
            switch (kind)
            {
                case 0: enc.EncodeBit(bit, (int)value); break;
                case 1: enc.EncodeSymbol(symbols, (int)value); break;
                case 2: enc.WriteBits(16 - (int)(value % 5), value & ((1u << (16 - (int)(value % 5))) - 1)); break;
                default: ints.Compress(12345, (int)value, (int)(value & 1)); break;
            }
        }

        enc.Done();
        var dec = new LaszipArithmeticDecoder(enc.Bytes.ToArray());
        var bit2 = new LaszipBitModel();
        var symbols2 = new LaszipDataModel(300);
        var ints2 = new LaszipIntegerCompressor(dec, 32, 2);
        foreach (var (kind, value) in ops)
        {
            uint read = kind switch
            {
                0 => dec.DecodeBit(bit2),
                1 => dec.DecodeSymbol(symbols2),
                2 => dec.ReadBits(16 - (int)(value % 5)),
                _ => (uint)ints2.Decompress(12345, (int)(value & 1)),
            };
            uint expected = kind == 2 ? value & ((1u << (16 - (int)(value % 5))) - 1) : value;
            Assert.Equal(expected, read);
        }
    }

    private sealed class ForwardOnlyStream(Stream inner) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override void Write(ReadOnlySpan<byte> buffer) => inner.Write(buffer);
    }
}
