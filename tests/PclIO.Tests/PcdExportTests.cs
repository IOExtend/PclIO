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
    [InlineData(PclPcdEncoding.Ascii)]
    [InlineData(PclPcdEncoding.BinaryLittleEndian)]
    public void RoundTripPreservesCoordinatesAndChannelsInMixedPointData(PclPcdEncoding encoding)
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
            Assert.Equal(3, PclPcdExporter.Export(doc, output, null, encoding, out long skipped));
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
        Assert.Contains("SIZE 8 8 8 4 4 8 8 8\n", header);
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
            Assert.Equal(dataStart + 3 * 56, bytes.Length);
            Assert.Equal(new byte[] { 30, 20, 10, 0 }, bytes[(dataStart + 24)..(dataStart + 28)]);
        }
        using var read = PcdDocument.Open(dir.Write("out.pcd", bytes));
        var scan = Assert.Single(read.Scans);
        Assert.Equal(3, scan.PointCount);
        Assert.True(scan.HasColors);
        Assert.True(scan.HasIntensities);
        Assert.True(scan.HasNormals);
        var points = read.ReadAllPoints().ToArray();
        Assert.Equal(first with { Color = new PclColor(10, 20, 30), Index = 0 }, points[0]);
        Assert.Equal(second with { Color = new PclColor(255, 255, 255), Intensity = 0, Normal = PclVector3.Zero, Index = 1 }, points[1]);
        Assert.Equal(third with { Color = new PclColor(255, 255, 255), Index = 2 }, points[2]);
        Assert.Equal(encoding == PclPcdEncoding.Ascii ? "ascii" : "binary", read.Metadata["Data"]);
    }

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
        string header = "VERSION .7\nFIELDS x y z\nSIZE 8 8 8\nTYPE F F F\nCOUNT 1 1 1\nWIDTH 1\nHEIGHT 1\nVIEWPOINT 0 0 0 1 0 0 0\nPOINTS 1\nDATA binary\n";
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
        Assert.Throws<InvalidOperationException>(() => PclPcdExporter.Export(doc, output));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CliExportsPcdByExtensionOrExplicitFormat(bool ascii)
    {
        using var dir = new TempDirectory();
        string input = dir.Write("input.rcs", SyntheticFixtures.CreateSyntheticRcsWithPoints(
            [new RcsSamplePoint(1000, 2000, 3000, 128, 10, 20, 30)], (0, 0, 0)));
        string output = Path.Combine(Path.GetDirectoryName(input)!, ascii ? "output.data" : "output.pcd");
        string[] args = ascii ? ["export", input, output, "--format", "pcd", "--pcd-ascii"] : ["export", input, output];
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        Assert.Equal(Program.ExitOk, Program.Run(args, stdout, stderr));
        Assert.Equal("", stderr.ToString());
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

    [Fact]
    public void CliRejectsPcdEncodingFlagForOtherFormats()
    {
        using var dir = new TempDirectory();
        string input = dir.WriteText("input.xyz", "1 2 3\n");
        string output = dir.PathOf("output.las");
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        Assert.Equal(Program.ExitUsage, Program.Run(["export", input, output, "--pcd-ascii"], stdout, stderr));
        Assert.Contains("--pcd-ascii is only supported with --format pcd", stderr.ToString());
        Assert.False(File.Exists(output));
    }

}
