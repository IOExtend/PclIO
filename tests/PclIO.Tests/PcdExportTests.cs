using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using PclIO.CommandLine;
using PclIO.Export;
using PclIO.Formats.Pcd;
using Xunit;

namespace PclIO.Tests;

public sealed class PcdExportTests
{
    private sealed class NonSeekableOutput : MemoryStream
    {
        public override bool CanSeek => false;
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin loc) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(PclPcdEncoding.Ascii, false)]
    [InlineData(PclPcdEncoding.BinaryLittleEndian, false)]
    [InlineData(PclPcdEncoding.Ascii, true)]
    [InlineData(PclPcdEncoding.BinaryLittleEndian, true)]
    public void RoundTripPreservesCoordinatesAndChannelsAtSelectedPrecision(PclPcdEncoding encoding, bool doublePrecision)
    {
        var first = new PclPoint(new(12345678.123456789, -98765432.12345678, 0.0000000123456789),
            new PclColor(10, 20, 30, 40), -17.125f, new PclVector3(0.6, 0.8, 0));
        var second = new PclPoint(new(-1.25, 2.5, 3.75));
        var third = new PclPoint(new(0, 0, 0), Intensity: 321.75f, Normal: new(0, 0, 1));
        using var doc = FakeDocument.Of(first, second, new PclPoint(new(double.NaN, 0, 0)), third,
            new PclPoint(new(0, double.NegativeInfinity, 0)));
        using var output = new NonSeekableOutput();
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            Assert.Equal(3, PclPcdExporter.Export(doc, output, null, encoding, doublePrecision, out long skipped));
            Assert.Equal(2, skipped);
        }
        finally { CultureInfo.CurrentCulture = previous; }

        // The exporter neither seeks nor owns the stream.
        Assert.True(output.CanWrite);
        using var dir = new TempDirectory();
        byte[] bytes = output.ToArray();
        string header = Encoding.ASCII.GetString(bytes).Split("DATA ", 2)[0];
        Assert.Contains("WIDTH 3\nHEIGHT 1\nVIEWPOINT 0 0 0 1 0 0 0\nPOINTS 3\n", header);
        Assert.Contains("FIELDS x y z rgb intensity normal_x normal_y normal_z\n", header);
        int size = doublePrecision ? 8 : 4;
        Assert.Contains($"SIZE {size} {size} {size} 4 4 {size} {size} {size}\n", header);
        Assert.Contains("TYPE F F F U F F F F\n", header);
        string dataHeader = encoding == PclPcdEncoding.Ascii ? "DATA ascii\n" : "DATA binary\n";
        int dataStart = header.Length + dataHeader.Length;
        if (encoding == PclPcdEncoding.Ascii)
        {
            string[] fields = Encoding.ASCII.GetString(bytes[dataStart..]).Split('\n')[0].Split(' ');
            Assert.Equal("660510", fields[3]); // 0x000A141E (RGB without alpha)
        }
        else
        {
            Assert.Equal(dataStart + 3 * (6 * size + 8), bytes.Length);
            int rgbOffset = dataStart + 3 * size;
            Assert.Equal(new byte[] { 30, 20, 10, 0 }, bytes[rgbOffset..(rgbOffset + 4)]);
        }
        using var read = PcdDocument.Open(dir.Write("out.pcd", bytes));
        var scan = Assert.Single(read.Scans);
        Assert.Equal(3, scan.PointCount);
        Assert.True(scan.HasColors);
        Assert.True(scan.HasIntensities);
        Assert.True(scan.HasNormals);
        var points = read.ReadAllPoints().ToArray();
        if (!doublePrecision)
            first = first with { Position = RoundToSingle(first.Position), Normal = RoundToSingle(first.Normal!.Value) };
        Assert.Equal(first with { Color = new PclColor(10, 20, 30), Index = 0 }, points[0]);
        Assert.Equal(second with { Color = new PclColor(255, 255, 255), Intensity = 0, Normal = PclVector3.Zero, Index = 1 }, points[1]);
        Assert.Equal(third with { Color = new PclColor(255, 255, 255), Index = 2 }, points[2]);
        Assert.Equal(encoding == PclPcdEncoding.Ascii ? "ascii" : "binary", read.Metadata["Data"]);
    }

    private static PclVector3 RoundToSingle(PclVector3 vector) =>
        new((float)vector.X, (float)vector.Y, (float)vector.Z);

    [Theory]
    [InlineData(PclPcdEncoding.Ascii)]
    [InlineData(PclPcdEncoding.BinaryLittleEndian)]
    public void EmptyAndPositionOnlyStreamsDoNotAdvertiseMissingChannels(PclPcdEncoding encoding)
    {
        using var dir = new TempDirectory();
        foreach (bool empty in new[] { true, false })
        {
            using var doc = FakeDocument.Of(empty ? [] : [new PclPoint(new(1, 2, 3), Intensity: float.NaN)]);
            using var output = new MemoryStream();
            Assert.Equal(empty ? 0 : 1, PclPcdExporter.Export(doc, output, null, encoding));
            using var read = PcdDocument.Open(dir.Write(empty ? "empty.pcd" : "xyz.pcd", output.ToArray()));
            var scan = Assert.Single(read.Scans);
            Assert.False(scan.HasColors);
            Assert.False(scan.HasIntensities);
            Assert.False(scan.HasNormals);
            Assert.Equal(empty ? 0 : 1, read.ReadAllPoints().Count());
        }
    }

    [Fact]
    public void DefaultIsBinaryAndOptionsAreAppliedBeforeWritingHeader()
    {
        using var doc = FakeDocument.Of(new PclPoint(new(1, 2, 3)), new PclPoint(new(4, 5, 6)));
        using var output = new MemoryStream();
        Assert.Equal(1, PclPcdExporter.Export(doc, output, new PclReadOptions { MaxPoints = 1 }));
        byte[] bytes = output.ToArray();
        string header = "VERSION .7\nFIELDS x y z\nSIZE 4 4 4\nTYPE F F F\nCOUNT 1 1 1\nWIDTH 1\nHEIGHT 1\nVIEWPOINT 0 0 0 1 0 0 0\nPOINTS 1\nDATA binary\n";
        Assert.Equal(Encoding.ASCII.GetBytes(header), bytes[..header.Length]);
        Assert.Equal(header.Length + 12, bytes.Length);
        Assert.Equal(1f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(header.Length)));
        Assert.Equal(2f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(header.Length + 4)));
        Assert.Equal(3f, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(header.Length + 8)));
    }

    [Theory]
    [InlineData(PclPcdEncoding.Ascii)]
    [InlineData(PclPcdEncoding.BinaryLittleEndian)]
    public void RejectsPositionOutsideSinglePrecisionBeforeWriting(PclPcdEncoding encoding)
    {
        var position = new PclVector3(double.MaxValue, 2, 3);
        using var doc = FakeDocument.Of(new PclPoint(position));
        using var output = new MemoryStream();

        Assert.Throws<NotSupportedException>(() => PclPcdExporter.Export(doc, output, null, encoding));
        Assert.Equal(0, output.Length);

        Assert.Equal(1, PclPcdExporter.Export(doc, output, null, encoding, doublePrecision: true));
        using var dir = new TempDirectory();
        using var result = PcdDocument.Open(dir.Write("large.pcd", output.ToArray()));
        Assert.Equal(position, Assert.Single(result.ReadAllPoints()).Position);
    }

    [Fact]
    public void AsciiRoundTripPreservesFiniteFloat32Extrema()
    {
        var point = new PclPoint(new(float.MaxValue, float.MinValue, float.Epsilon), Intensity: float.MaxValue);
        using var doc = FakeDocument.Of(point);
        using var output = new MemoryStream();

        Assert.Equal(1, PclPcdExporter.Export(doc, output, null, PclPcdEncoding.Ascii));

        using var dir = new TempDirectory();
        using var result = PcdDocument.Open(dir.Write("extrema.pcd", output.ToArray()));
        Assert.Equal(point, Assert.Single(result.ReadAllPoints()));
    }

    [Fact]
    public void AsciiSinglePrecisionWritesCompactRoundTripDecimals()
    {
        var point = new PclPoint(new(0.1, -0.2, float.MaxValue),
            Intensity: 0.3f, Normal: new(0.6, 0.8, 0));
        using var doc = FakeDocument.Of(point);
        using var output = new MemoryStream();

        Assert.Equal(1, PclPcdExporter.Export(doc, output, null, PclPcdEncoding.Ascii));

        string text = Encoding.ASCII.GetString(output.ToArray());
        Assert.EndsWith("DATA ascii\n0.1 -0.2 3.4028235E+38 0.3 0.6 0.8 0\n", text, StringComparison.Ordinal);
        using var dir = new TempDirectory();
        using var read = PcdDocument.Open(dir.Write("compact.pcd", output.ToArray()));
        Assert.Equal(point with { Position = RoundToSingle(point.Position), Normal = RoundToSingle(point.Normal!.Value) },
            Assert.Single(read.ReadAllPoints()));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void AsciiRowsPreserveRoundTripFormattingAndChannelDefaults(bool doublePrecision, bool rgba)
    {
        double max = doublePrecision ? double.MaxValue : float.MaxValue;
        double min = doublePrecision ? double.Epsilon : float.Epsilon;
        var first = new PclPoint(new(-max, min, -0.0), new PclColor(255, 255, 255, 255),
            float.MinValue, new(max, -min, -0.0));
        var second = new PclPoint(new(0.1, -0.2, 3), Intensity: float.NaN,
            Normal: new(double.NaN, 1, 2));
        using var doc = FakeDocument.Of(first, second, new PclPoint(new(double.NaN, 0, 0)));
        using var output = new NonSeekableOutput();

        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
            Assert.Equal(2, PclPcdExporter.Export(doc, output, null, PclPcdEncoding.Ascii,
                doublePrecision, rgba, out long skipped));
            Assert.Equal(1, skipped);
        }
        finally { CultureInfo.CurrentCulture = previous; }

        string Format(double v) => doublePrecision
            ? v.ToString("R", CultureInfo.InvariantCulture)
            : ((float)v).ToString("R", CultureInfo.InvariantCulture);
        string color = rgba ? "4294967295" : "16777215";
        string intensity = float.MinValue.ToString("R", CultureInfo.InvariantCulture);
        string expected = $"DATA ascii\n{Format(-max)} {Format(min)} -0 {color} {intensity} {Format(max)} {Format(-min)} -0\n"
            + $"{Format(0.1)} {Format(-0.2)} 3 {color} 0 0 0 0\n";
        Assert.EndsWith(expected, Encoding.ASCII.GetString(output.ToArray()), StringComparison.Ordinal);
        Assert.True(output.CanWrite);
    }

    [Fact]
    public void SourceChangingItsChannelsBetweenPassesFails()
    {
        int pass = 0;
        using var doc = new FakeDocument(() => [new PclPoint(new(1, 2, 3), Color: ++pass == 1 ? null : new PclColor(1, 2, 3))]);
        using var output = new MemoryStream();
        Assert.Throws<InvalidOperationException>(() => PclPcdExporter.Export(doc, output));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void CliExportsPcdByExtensionOrExplicitFormat(bool ascii, bool doublePrecision)
    {
        using var dir = new TempDirectory();
        string input = dir.Write("input.rcs", SyntheticFixtures.CreateSyntheticRcsWithPoints(
            [new RcsSamplePoint(1000, 2000, 3000, 128, 10, 20, 30)], (0, 0, 0)));
        string output = Path.Combine(Path.GetDirectoryName(input)!, ascii ? "output.data" : "output.pcd");
        string[] args = ascii ? ["export", input, output, "--format", "pcd", "--pcd-ascii"] : ["export", input, output];
        if (doublePrecision) args = [.. args, "--pcd-double"];
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        Assert.Equal(Program.ExitOk, Program.Run(args, stdout, stderr));
        Assert.Equal("", stderr.ToString());
        Assert.Contains(doublePrecision ? "SIZE 8 8 8 4 4\n" : "SIZE 4 4 4 4 4\n",
            Encoding.ASCII.GetString(File.ReadAllBytes(output)));
        using var read = PcdDocument.Open(output);
        Assert.Equal(ascii ? "ascii" : "binary", read.Metadata["Data"]);
        var point = Assert.Single(read.ReadAllPoints());
        Assert.Equal(new PclVector3(1, 2, 3), point.Position);
        Assert.Equal(new PclColor(10, 20, 30), point.Color);
        Assert.NotNull(point.Intensity);
    }
    [Fact]
    public void CliFiltersPcdVerticesBeforeApplyingLimit()
    {
        using var dir = new TempDirectory();
        string input = dir.Write("input.las", SyntheticFixtures.CreateSyntheticLas(
            [new(0, 0, 0, Classification: 2), new(10, 20, 30, Classification: 5),
             new(11, 21, 31, Classification: 2), new(12, 22, 32, Classification: 2)]));
        string output = dir.PathOf("filtered.pcd");
        var stderr = new StringWriter();

        int exit = Program.Run(
            ["export", input, output, "--bounds", "10,20,30,12,22,32", "--class", "2", "--limit", "1", "--pcd-ascii"],
            new StringWriter(), stderr);

        Assert.Equal(Program.ExitOk, exit);
        Assert.Empty(stderr.ToString());
        using var result = PcdDocument.Open(output);
        Assert.Equal("ascii", result.Metadata["Data"]);
        Assert.Equal(new PclVector3(11, 21, 31), Assert.Single(result.ReadAllPoints()).Position);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CliExportsUnsignedPackedRgbaOnlyOnRequest(bool ascii)
    {
        using var dir = new TempDirectory();
        string input = dir.WriteText("input.ply", """
            ply
            format ascii 1.0
            element vertex 3
            property float x
            property float y
            property float z
            property uchar red
            property uchar green
            property uchar blue
            property uchar alpha
            end_header
            1 2 3 163 18 52 0
            2 2 3 163 18 52 64
            3 2 3 163 18 52 255

            """);
        foreach (bool rgba in new[] { false, true })
        {
            string output = dir.PathOf(rgba ? "rgba.pcd" : "rgb.pcd");
            string[] args = ["export", input, output];
            if (ascii) args = [.. args, "--pcd-ascii"];
            if (rgba) args = [.. args, "--pcd-rgba"];
            Assert.Equal(Program.ExitOk, Program.Run(args, new StringWriter(), new StringWriter()));

            byte[] bytes = File.ReadAllBytes(output);
            string content = Encoding.ASCII.GetString(bytes);
            Assert.Contains(rgba ? "FIELDS x y z rgba\n" : "FIELDS x y z rgb\n", content);
            Assert.Contains("SIZE 4 4 4 4\nTYPE F F F U\n", content);
            if (ascii)
            {
                uint[] expected = rgba ? [10687028u, 1084428852u, 4288877108u] : [10687028u, 10687028u, 10687028u];
                string[] lines = content.Split("DATA ascii\n", 2)[1].Split('\n', StringSplitOptions.RemoveEmptyEntries);
                Assert.Equal(expected, lines.Select(line => uint.Parse(line.Split(' ')[3], CultureInfo.InvariantCulture)));
            }
            else
            {
                int data = content.IndexOf("DATA binary\n", StringComparison.Ordinal) + "DATA binary\n".Length;
                Assert.Equal(rgba ? 0xFFA31234u : 0x00A31234u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(data + 44)));
            }
            using var read = PcdDocument.Open(output);
            byte[] alphas = rgba ? [0, 64, 255] : [255, 255, 255];
            Assert.Equal(alphas, read.ReadAllPoints().Select(point => point.Color!.Value.A).ToArray());
        }
    }

    [Theory]
    [InlineData("--pcd-ascii")]
    [InlineData("--pcd-double")]
    [InlineData("--pcd-rgba")]
    public void CliRejectsPcdFlagForOtherFormats(string flag)
    {
        using var dir = new TempDirectory();
        string input = dir.WriteText("input.xyz", "1 2 3\n");
        string output = dir.PathOf("output.las");
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        Assert.Equal(Program.ExitUsage, Program.Run(["export", input, output, flag], stdout, stderr));
        Assert.Contains($"{flag} is only supported with --format pcd", stderr.ToString());
        Assert.False(File.Exists(output));
    }

}
