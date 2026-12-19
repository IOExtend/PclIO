using System.Globalization;
using System.Text;
using PclIO.CommandLine;
using PclIO.Export;
using PclIO.Formats.Ply;
using Xunit;

namespace PclIO.Tests;

public sealed class PlyExportTests
{
    private sealed class NonSeekableOutput : MemoryStream
    {
        public override bool CanSeek => false;
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin loc) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(PclPlyEncoding.Ascii)]
    [InlineData(PclPlyEncoding.BinaryLittleEndian)]
    public void RoundTripPreservesCoordinatesAndChannelsInMixedPointData(PclPlyEncoding encoding)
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
            Assert.Equal(3, PclPlyExporter.Export(doc, output, null, encoding, out long skipped));
            Assert.Equal(2, skipped);
        }
        finally { CultureInfo.CurrentCulture = previous; }

        // The exporter neither seeks nor owns the stream.
        Assert.True(output.CanWrite);
        using var dir = new TempDirectory();
        byte[] bytes = output.ToArray();
        string header = Encoding.ASCII.GetString(bytes).Split("end_header\n", 2)[0];
        Assert.Contains("element vertex 3\n", header);
        Assert.Contains("property double x\n", header);
        Assert.Contains("property uchar alpha\n", header);
        Assert.Contains("property float intensity\n", header);
        Assert.Contains("property double nz\n", header);
        using var read = PlyDocument.Open(dir.Write("out.ply", bytes));
        var scan = Assert.Single(read.Scans);
        Assert.Equal(3, scan.PointCount);
        Assert.True(scan.HasColors);
        Assert.True(scan.HasIntensities);
        Assert.True(scan.HasNormals);
        var points = read.ReadAllPoints().ToArray();
        Assert.Equal(first with { Index = 0 }, points[0]);
        Assert.Equal(second with { Color = new PclColor(255, 255, 255), Intensity = 0, Normal = PclVector3.Zero, Index = 1 }, points[1]);
        Assert.Equal(third with { Color = new PclColor(255, 255, 255), Index = 2 }, points[2]);
        Assert.Equal(encoding == PclPlyEncoding.Ascii ? "ascii" : "binary_little_endian", read.Data);
    }

    [Theory]
    [InlineData(PclPlyEncoding.Ascii)]
    [InlineData(PclPlyEncoding.BinaryLittleEndian)]
    public void EmptyAndPositionOnlyStreamsDoNotAdvertiseMissingChannels(PclPlyEncoding encoding)
    {
        using var dir = new TempDirectory();
        foreach (bool empty in new[] { true, false })
        {
            using var doc = FakeDocument.Of(empty ? [] : [new PclPoint(new(1, 2, 3), Intensity: float.NaN)]);
            using var output = new MemoryStream();
            Assert.Equal(empty ? 0 : 1, PclPlyExporter.Export(doc, output, null, encoding));
            using var read = PlyDocument.Open(dir.Write(empty ? "empty.ply" : "xyz.ply", output.ToArray()));
            var scan = Assert.Single(read.Scans);
            Assert.False(scan.HasColors);
            Assert.False(scan.HasIntensities);
            Assert.False(scan.HasNormals);
            Assert.Equal(empty ? 0 : 1, read.ReadAllPoints().Count());
        }
    }

    [Fact]
    public void AsciiExportDoesNotAllocateStringsForEachVertex()
    {
        const int vertexCount = 4096;
        var point = new PclPoint(new(1.2345678901234567, -8.25, double.Epsilon),
            new PclColor(1, 20, 230, 40), -1.25f, new PclVector3(double.MaxValue, double.MinValue, -0d));
        using var doc = FakeDocument.Of(Enumerable.Repeat(point, vertexCount).ToArray());

        PclPlyExporter.Export(doc, Stream.Null, null, PclPlyEncoding.Ascii);
        long before = GC.GetAllocatedBytesForCurrentThread();
        long written = PclPlyExporter.Export(doc, Stream.Null, null, PclPlyEncoding.Ascii);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(vertexCount, written);
        Assert.True(allocated < 128 * 1024, $"Allocated {allocated:N0} bytes for {written:N0} ASCII vertices.");
    }

    [Fact]
    public void DefaultIsBinaryAndOptionsAreAppliedBeforeWritingHeader()
    {
        using var doc = FakeDocument.Of(new PclPoint(new(1, 2, 3)), new PclPoint(new(4, 5, 6)));
        using var output = new MemoryStream();
        Assert.Equal(1, PclPlyExporter.Export(doc, output, new PclReadOptions { MaxPoints = 1 }));
        byte[] bytes = output.ToArray();
        string header = "ply\nformat binary_little_endian 1.0\nelement vertex 1\nproperty double x\nproperty double y\nproperty double z\nend_header\n";
        Assert.Equal(Encoding.ASCII.GetBytes(header), bytes[..header.Length]);
        Assert.Equal(header.Length + 24, bytes.Length);
        Assert.Equal(new byte[] { 0, 0, 0, 0, 0, 0, 240, 63 }, bytes[header.Length..(header.Length + 8)]);
    }

    [Fact]
    public void SourceChangingItsChannelsBetweenPassesFails()
    {
        int pass = 0;
        using var doc = new FakeDocument(() => [new PclPoint(new(1, 2, 3), Color: ++pass == 1 ? null : new PclColor(1, 2, 3))]);
        using var output = new MemoryStream();
        Assert.Throws<InvalidOperationException>(() => PclPlyExporter.Export(doc, output));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CliExportsPlyByExtensionOrExplicitFormat(bool ascii)
    {
        using var dir = new TempDirectory();
        string input = dir.Write("input.rcs", SyntheticFixtures.CreateSyntheticRcsWithPoints(
            [new RcsSamplePoint(1000, 2000, 3000, 128, 10, 20, 30)], (0, 0, 0)));
        string output = Path.Combine(Path.GetDirectoryName(input)!, ascii ? "output.data" : "output.ply");
        string[] args = ascii ? ["export", input, output, "--format", "ply", "--ply-ascii"] : ["export", input, output];
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        Assert.Equal(Program.ExitOk, Program.Run(args, stdout, stderr));
        Assert.Equal("", stderr.ToString());
        using var read = PlyDocument.Open(output);
        Assert.Equal(ascii ? "ascii" : "binary_little_endian", read.Data);
        var point = Assert.Single(read.ReadAllPoints());
        Assert.Equal(new PclVector3(1, 2, 3), point.Position);
        Assert.Equal(new PclColor(10, 20, 30), point.Color);
        Assert.NotNull(point.Intensity);
    }
    [Fact]
    public void CliFiltersPlyVerticesBeforeApplyingLimit()
    {
        using var dir = new TempDirectory();
        string input = dir.Write("input.las", SyntheticFixtures.CreateSyntheticLas(
            [new(0, 0, 0, Classification: 2), new(10, 20, 30, Classification: 5),
             new(11, 21, 31, Classification: 2), new(12, 22, 32, Classification: 2)]));
        string output = dir.PathOf("filtered.ply");
        var stderr = new StringWriter();

        int exit = Program.Run(
            ["export", input, output, "--bounds", "10,20,30,12,22,32", "--class", "2", "--limit", "1", "--ply-ascii"],
            new StringWriter(), stderr);

        Assert.Equal(Program.ExitOk, exit);
        Assert.Empty(stderr.ToString());
        using var result = PlyDocument.Open(output);
        Assert.Equal("ascii", result.Data);
        Assert.Equal(new PclVector3(11, 21, 31), Assert.Single(result.ReadAllPoints()).Position);
    }

    [Fact]
    public void CliRejectsPlyEncodingFlagForOtherFormats()
    {
        using var dir = new TempDirectory();
        string input = dir.WriteText("input.xyz", "1 2 3\n");
        string output = dir.PathOf("output.las");
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        Assert.Equal(Program.ExitUsage, Program.Run(["export", input, output, "--ply-ascii"], stdout, stderr));
        Assert.Contains("--ply-ascii is only supported with --format ply", stderr.ToString());
        Assert.False(File.Exists(output));
    }

}
