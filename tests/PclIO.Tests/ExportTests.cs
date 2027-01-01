using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PclIO.Export;
using PclIO.CommandLine;
using Xunit;

namespace PclIO.Tests;

/// <summary>A document whose points come from a delegate, so tests control exactly what the exporters see.</summary>
internal sealed class FakeDocument(Func<IEnumerable<PclPoint>> source, string filePath = "sample.xyz", long declaredCount = 0) : PclDocument(filePath, 0)
{
    private readonly FakeScan _scan = new(source, declaredCount);

    public FakeDocument(Func<IEnumerable<PclPoint>> source, string filePath, long declaredCount, string? coordinateSystem)
        : this(source, filePath, declaredCount) => CoordinateSystem = coordinateSystem;

    public override PclFileKind Kind => PclFileKind.RecapScan;

    public override IReadOnlyList<PclScan> Scans => [_scan];

    public override long TotalPointCount => _scan.PointCount;

    private sealed class FakeScan(Func<IEnumerable<PclPoint>> source, long declaredCount) : PclScan
    {
        public override string Id => "1";

        public override string Name => "fake";

        public override long PointCount => declaredCount;

        public override IEnumerable<PclPoint> ReadPoints(PclReadOptions? options = null) => source();
    }

    public static FakeDocument Of(params PclPoint[] points) => new(() => points, declaredCount: points.Length);

    public static FakeDocument WithCoordinateSystem(string? coordinateSystem, params PclPoint[] points) =>
        new(() => points, "sample.xyz", points.Length, coordinateSystem);
}

public sealed class ExportTests
{
    private const string GeographicWkt = "GEOGCS[\"WGS 84\",DATUM[\"WGS_1984\",SPHEROID[\"WGS 84\",6378137,298.257223563]],"
        + "PRIMEM[\"Greenwich\",0],UNIT[\"degree\",0.0174532925199433]]";
    private const string ProjectedWktPrefix = "PROJCS[\"WGS 84 / UTM zone 32N\"," + GeographicWkt
        + ",PROJECTION[\"Transverse_Mercator\"],PARAMETER[\"latitude_of_origin\",0],PARAMETER[\"central_meridian\",9],"
        + "PARAMETER[\"scale_factor\",0.9996],PARAMETER[\"false_easting\",500000],PARAMETER[\"false_northing\",0],UNIT[\"metre\",1]";
    private const string SampleWkt = ProjectedWktPrefix + "]";
    private const string ProjectedXyWkt = ProjectedWktPrefix + ",AXIS[\"Easting\",EAST],AXIS[\"Northing\",NORTH]]";
    private const string VerticalWktPrefix = "VERT_CS[\"Gravity-related height\",VERT_DATUM[\"Geoid\",2005],UNIT[\"metre\",1]";
    private const string VerticalWkt = VerticalWktPrefix + ",AXIS[\"Height\",UP]]";
    private const string GeocentricWkt = "GEOCCS[\"WGS 84\",DATUM[\"WGS_1984\",SPHEROID[\"WGS 84\",6378137,298.257223563]],"
        + "PRIMEM[\"Greenwich\",0],UNIT[\"metre\",1]]";
    private const string LocalXyWkt = "LOCAL_CS[\"Local XY\",LOCAL_DATUM[\"Engineering\",10000],UNIT[\"metre\",1],"
        + "AXIS[\"Easting\",EAST],AXIS[\"Northing\",NORTH]";
    private const string IncompleteWkt = "PROJCS[\"WGS 84 / Synthetic\",GEOGCS[\"WGS 84\"]]";
    private const string DynamicWkt2 = "GEOGCRS[\"ITRF2014\",DYNAMIC[FRAMEEPOCH[2010]],"
        + "DATUM[\"International Terrestrial Reference Frame 2014\",ELLIPSOID[\"GRS 1980\",6378137,298.257222101,LENGTHUNIT[\"metre\",1]]],"
        + "CS[ellipsoidal,2],AXIS[\"geodetic latitude (Lat)\",north,ORDER[1]],AXIS[\"geodetic longitude (Lon)\",east,ORDER[2]],"
        + "ANGLEUNIT[\"degree\",0.0174532925199433]]";

    private static int WktVlrSize => 54 + Encoding.UTF8.GetByteCount(SampleWkt) + 1;

    private static int Las14DataStart => 375 + WktVlrSize;

    private static PclPoint At(double x, double y, double z, PclColor? color = null, float? intensity = null) =>
        new(new PclVector3(x, y, z), color, intensity);

    private static string Text(Func<TextWriter, long> export, out long count)
    {
        var sw = new StringWriter { NewLine = "\n" };
        count = export(sw);
        return sw.ToString();
    }

    private static readonly PclPoint[] Mixed =
    [
        At(1, 2, 3, new PclColor(10, 20, 30), 0.25f),
        At(-4.5, 5.25, 6.125, null, 0.5f),
        At(7, 8, 9),
    ];

    // ---- XYZ -------------------------------------------------------------------------------------------------

    [Fact]
    public void Xyz_Writes_One_Line_Per_Point_With_The_Columns_The_Point_Has()
    {
        using var doc = FakeDocument.Of(Mixed);

        string text = Text(w => PclXyzExporter.Export(doc, w), out long count);

        Assert.Equal(3, count);
        Assert.Equal("1.0000 2.0000 3.0000 10 20 30\n-4.5000 5.2500 6.1250 0.500\n7.0000 8.0000 9.0000\n", text);
    }

    [Fact]
    public void Xyz_Skips_Points_With_Non_Finite_Coordinates_And_Reports_Them()
    {
        using var doc = FakeDocument.Of(At(1, 2, 3), At(double.NaN, 0, 0), At(0, double.PositiveInfinity, 0), At(0, 0, double.NegativeInfinity), At(4, 5, 6));
        var sw = new StringWriter { NewLine = "\n" };

        long written = PclXyzExporter.Export(doc, sw, null, out long skipped);

        Assert.Equal(2, written);
        Assert.Equal(3, skipped);
        Assert.Equal("1.0000 2.0000 3.0000\n4.0000 5.0000 6.0000\n", sw.ToString());
    }

    [Fact]
    public void Xyz_Clamps_Intensity_And_Ignores_NaN_Intensity()
    {
        using var doc = FakeDocument.Of(At(0, 0, 0, null, 7f), At(0, 0, 0, null, -3f), At(0, 0, 0, null, float.NaN));

        string text = Text(w => PclXyzExporter.Export(doc, w), out _);

        Assert.Equal("0.0000 0.0000 0.0000 1.000\n0.0000 0.0000 0.0000 0.000\n0.0000 0.0000 0.0000\n", text);
    }

    [Fact]
    public void Xyz_Applies_The_Limit_Passed_In_The_Options()
    {
        var points = Enumerable.Range(0, 10).Select(i => At(i, 0, 0)).ToArray();
        using var doc = new FakeDocument(() => points);

        Text(w => PclXyzExporter.Export(doc, w, new PclReadOptions { MaxPoints = 4 }), out long limited);
        Text(w => PclXyzExporter.Export(doc, w, new PclReadOptions { MaxPoints = 0 }), out long none);

        Assert.Equal(4, limited);
        Assert.Equal(0, none);
    }

    [Fact]
    public void Xyz_Rejects_Null_Arguments()
    {
        using var doc = FakeDocument.Of();
        Assert.Throws<ArgumentNullException>(() => PclXyzExporter.Export(null!, new StringWriter()));
        Assert.Throws<ArgumentNullException>(() => PclXyzExporter.Export(doc, null!));
    }

    // ---- PTS -------------------------------------------------------------------------------------------------

    [Fact]
    public void Pts_Header_Equals_The_Number_Of_Point_Lines()
    {
        using var doc = FakeDocument.Of(Mixed);

        string text = Text(w => PclPtsExporter.Export(doc, w), out long count);
        string[] lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(3, count);
        Assert.Equal("3", lines[0]);
        Assert.Equal(lines.Length - 1, long.Parse(lines[0], CultureInfo.InvariantCulture));
        Assert.Equal("1.0000 2.0000 3.0000 511 10 20 30", lines[1]);
        Assert.Equal("-4.5000 5.2500 6.1250 1023 255 255 255", lines[2]);

        // No intensity means full intensity, and every line has all seven columns.
        Assert.Equal("7.0000 8.0000 9.0000 2047 255 255 255", lines[3]);
        Assert.All(lines.Skip(1), l => Assert.Equal(7, l.Split(' ').Length));
    }

    [Fact]
    public void Pts_Can_Preserve_Signed_Intensity_And_Still_Skip_Invalid_Positions()
    {
        using var doc = FakeDocument.Of(At(1, 2, 3, intensity: -2048), At(2, 2, 3, intensity: -123),
            At(3, 2, 3, intensity: 0), At(4, 2, 3, intensity: 2047), At(5, 2, 3),
            At(double.NaN, 2, 3, intensity: float.PositiveInfinity));
        using var output = new StringWriter();

        long count = PclPtsExporter.Export(doc, output, null, preserveSignedIntensity: true, out long skipped);

        Assert.Equal(5, count);
        Assert.Equal(1, skipped);
        Assert.Equal("5\n1.0000 2.0000 3.0000 -2048 255 255 255\n2.0000 2.0000 3.0000 -123 255 255 255\n"
            + "3.0000 2.0000 3.0000 0 255 255 255\n4.0000 2.0000 3.0000 2047 255 255 255\n"
            + "5.0000 2.0000 3.0000 2047 255 255 255\n", output.ToString());
    }

    [Theory]
    [InlineData(-2049f)]
    [InlineData(2048f)]
    [InlineData(2.5f)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.NaN)]
    public void Pts_Signed_Intensity_Rejects_Unrepresentable_Values_Before_Writing(float intensity)
    {
        using var doc = FakeDocument.Of(At(0, 0, 0, intensity: 10), At(1, 2, 3, intensity: intensity));
        using var output = new StringWriter();

        Assert.Throws<InvalidDataException>(() =>
            PclPtsExporter.Export(doc, output, null, preserveSignedIntensity: true, out _));
        Assert.Equal("", output.ToString());
    }

    [Fact]
    public void Pts_Does_Not_Count_Skipped_Points_In_The_Header()
    {
        using var doc = FakeDocument.Of(At(1, 1, 1), At(double.NaN, 1, 1), At(2, 2, 2));
        var sw = new StringWriter { NewLine = "\n" };

        long written = PclPtsExporter.Export(doc, sw, null, out long skipped);

        Assert.Equal(2, written);
        Assert.Equal(1, skipped);
        string[] lines = sw.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("2", lines[0]);
        Assert.Equal(3, lines.Length);
    }

    [Fact]
    public void Pts_Of_An_Empty_Source_Is_Just_A_Zero_Header()
    {
        using var doc = FakeDocument.Of();
        Assert.Equal("0\n", Text(w => PclPtsExporter.Export(doc, w), out _));
    }

    [Fact]
    public void Pts_Fails_When_The_Source_Changes_Between_The_Two_Passes()
    {
        int pass = 0;
        using var doc = new FakeDocument(() => ++pass == 1 ? [At(1, 1, 1)] : [At(1, 1, 1), At(2, 2, 2)]);

        Assert.Throws<InvalidOperationException>(() => PclPtsExporter.Export(doc, new StringWriter()));
    }

    [Fact]
    public void Pts_Fails_When_The_Source_Loses_Points_Between_The_Two_Passes()
    {
        int pass = 0;
        using var doc = new FakeDocument(() => ++pass == 1 ? [At(1, 1, 1), At(2, 2, 2)] : [At(1, 1, 1)]);

        Assert.Throws<InvalidOperationException>(() => PclPtsExporter.Export(doc, new StringWriter()));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Text_Exports_Preserve_Fixed_Decimal_Rows_For_All_Finite_Coordinates(bool pts, bool signed)
    {
        PclPoint[] points =
        [
            At(double.MinValue, double.MaxValue, double.MinValue, new PclColor(255, 0, 128), signed ? -2048 : 0.75f),
            At(-0.0, double.Epsilon, -double.Epsilon, intensity: signed ? 2047 : 0.25f),
            At(1.23455, -3.14159, 999999.00005),
            At(double.NaN, 0, 0),
        ];
        using var doc = FakeDocument.Of(points);
        var expected = new StringBuilder();
        if (pts) expected.Append("3\n");
        foreach (PclPoint pt in points.Take(3))
        {
            expected.Append(pt.X.ToString("F4", CultureInfo.InvariantCulture)).Append(' ')
                .Append(pt.Y.ToString("F4", CultureInfo.InvariantCulture)).Append(' ')
                .Append(pt.Z.ToString("F4", CultureInfo.InvariantCulture));
            if (pts)
            {
                int i = signed ? (int)(pt.Intensity ?? 2047) : (int)((pt.Intensity ?? 1f) * 2047f);
                PclColor c = pt.Color ?? new PclColor(255, 255, 255);
                expected.Append(CultureInfo.InvariantCulture, $" {i} {c.R} {c.G} {c.B}");
            }
            else if (pt.Color is { } c)
                expected.Append(CultureInfo.InvariantCulture, $" {c.R} {c.G} {c.B}");
            else if (pt.Intensity is { } intensity)
                expected.Append(CultureInfo.InvariantCulture, $" {intensity:F3}");
            expected.Append('\n');
        }

        long Write(TextWriter writer) => pts
            ? PclPtsExporter.Export(doc, writer, null, signed, out _)
            : PclXyzExporter.Export(doc, writer);
        using var output = new MemoryStream();
        using (var stream = new StreamWriter(output, new UTF8Encoding(false), 128, leaveOpen: true))
            Assert.Equal(3, Write(stream));
        Assert.Equal(Encoding.UTF8.GetBytes(expected.ToString()), output.ToArray());

        // Some callers implement Write(string) and Write(char), not the span overload.
        using var custom = new StringRowsWriter();
        Assert.Equal(3, Write(custom));
        Assert.Equal(expected.ToString(), custom.ToString());
    }

    private sealed class StringRowsWriter : TextWriter
    {
        private readonly StringBuilder _text = new();
        public override Encoding Encoding => Encoding.UTF8;
        public override void Write(string? value) => _text.Append(value);
        public override void Write(char value) => _text.Append(value);
        public override void Write(ReadOnlySpan<char> buffer) => throw new NotSupportedException();
        public override string ToString() => _text.ToString();
    }

    // ---- LAS -------------------------------------------------------------------------------------------------

    private const int LasHeaderSize = 227;
    private const int LasRecordSize = 26;

    [Theory]
    [InlineData("las", false)]
    [InlineData("las", true)]
    [InlineData("laz", false)]
    [InlineData("laz", true)]
    public void Cli_LasGrid_Uses_The_Selected_Origin_And_Scale(string format, bool extended)
    {
        using var dir = new TempDirectory();
        using var source = FakeDocument.WithCoordinateSystem(SampleWkt, At(-12.125, 4.25, 11), At(-9.25, 5, 12.125));
        string input = dir.Write("input.las", Las(source, new PclLasOptions { Version = LasVersion.V14, PointFormat = 7 }));
        string output = dir.PathOf("output." + format);
        string[] args = ["export", input, output, "--las-scale", "1.25e-1", "--las-offset", "-10,5,12"];
        if (extended) args = [.. args, "--las14"];
        Assert.Equal(Program.ExitOk, Program.Run(args, TextWriter.Null, TextWriter.Null));

        byte[] bytes = File.ReadAllBytes(output);
        Assert.Equal(extended ? 7 : 2, bytes[104] & 63);
        for (int i = 0; i < 3; i++)
            Assert.Equal(0.125, BinaryPrimitives.ReadDoubleLittleEndian(bytes.AsSpan(131 + 8 * i)));
        Assert.Equal(-10, BinaryPrimitives.ReadDoubleLittleEndian(bytes.AsSpan(155)));
        Assert.Equal(5, BinaryPrimitives.ReadDoubleLittleEndian(bytes.AsSpan(163)));
        Assert.Equal(12, BinaryPrimitives.ReadDoubleLittleEndian(bytes.AsSpan(171)));
        using var reopened = PclFile.Open(output);
        Assert.Equal(source.ReadAllPoints().Select(p => p.Position), reopened.ReadAllPoints().Select(p => p.Position));
    }

    [Theory]
    [InlineData("--las-scale", "0.01")]
    [InlineData("--las-offset", "1500000,0,0")]
    public void Cli_LasGrid_Can_Fit_A_Wide_Survey_Without_Changing_Defaults(string option, string value)
    {
        using var dir = new TempDirectory();
        string input = dir.Write("wide.xyz", "0 0 0\n3000000 0 0\n"u8.ToArray());
        string output = dir.PathOf("wide.las");
        Assert.Equal(Program.ExitFormatError, Program.Run(["export", input, output], TextWriter.Null, TextWriter.Null));
        Assert.False(File.Exists(output));
        Assert.Equal(Program.ExitOk, Program.Run(["export", input, output, option, value], TextWriter.Null, TextWriter.Null));
        using var reopened = PclFile.Open(output);
        Assert.Equal(new[] { 0d, 3_000_000d }, reopened.ReadAllPoints().Select(p => p.Position.X));
    }

    [Theory]
    [InlineData("las", "--las-scale", "0")]
    [InlineData("laz", "--las-scale", "-1")]
    [InlineData("las", "--las-scale", "1e999")]
    [InlineData("las", "--las-scale", "0,01")]
    [InlineData("las", "--las-offset", "1,2")]
    [InlineData("laz", "--las-offset", "1,2,NaN")]
    [InlineData("las", "--las-offset", "1,2,3,4")]
    [InlineData("ply", "--las-scale", "0.1")]
    [InlineData("xyz", "--las-offset", "1,2,3")]
    public void Cli_LasGrid_Rejects_Invalid_Options_Before_Opening_Input(string format, string option, string value)
    {
        using var dir = new TempDirectory();
        using var error = new StringWriter();
        string[] args = ["export", dir.PathOf("missing.xyz"), dir.PathOf("out." + format), option, value];
        Assert.Equal(Program.ExitUsage, Program.Run(args, TextWriter.Null, error));
        Assert.Contains(option, error.ToString());
        Assert.Empty(Directory.GetFiles(dir.Root));
    }

    private static byte[] Las(PclDocument doc, PclReadOptions? options = null)
    {
        using var ms = new MemoryStream();
        PclLasExporter.Export(doc, ms, options);
        return ms.ToArray();
    }

    private static byte[] Las(PclDocument doc, PclLasOptions lasOptions)
    {
        using var ms = new MemoryStream();
        PclLasExporter.Export(doc, ms, null, lasOptions);
        return ms.ToArray();
    }

    [Theory]
    [InlineData(32)]
    [InlineData(34)]
    [InlineData(255)]
    public void Las12_Rejects_Unrepresentable_Classification_Before_Writing(byte classification)
    {
        using var doc = FakeDocument.Of(At(1, 2, 3) with { Classification = 31 },
            At(4, 5, 6) with { Classification = classification });
        using var output = new MemoryStream();
        var ex = Assert.Throws<NotSupportedException>(() => PclLasExporter.Export(doc, output));
        Assert.Contains("use LAS 1.4", ex.Message);
        Assert.Equal(0, output.Length);
    }

    [Fact]
    public void Las12_Preserves_Five_Bits_And_Ignores_A_Class_On_A_Skipped_Point()
    {
        using var doc = FakeDocument.Of(At(1, 2, 3) with { Classification = 31 },
            At(double.NaN, 0, 0) with { Classification = 255 }, At(4, 5, 6));
        using var output = new MemoryStream();
        Assert.Equal(2, PclLasExporter.Export(doc, output, null, out long skipped));
        Assert.Equal(1, skipped);
        byte[] bytes = output.ToArray();
        Assert.Equal(31, bytes[LasHeaderSize + 15]);
        Assert.Equal(0, bytes[LasHeaderSize + LasRecordSize + 15]);
    }

    [Fact]
    public void Cli_Las14_Preserves_Extended_Classes_Instead_Of_Truncating()
    {
        using var dir = new TempDirectory();
        string input = Path.Combine(dir.Root, "input.las");
        string output = Path.Combine(dir.Root, "output.las");
        using (var source = new FakeDocument(() =>
            [At(1, 2, 3, new PclColor(12, 34, 56)) with { Classification = 34 },
             At(4, 5, 6) with { Classification = 255 }], "sample.xyz", 2, SampleWkt))
        {
            File.WriteAllBytes(input, Las(source, new PclLasOptions { Version = LasVersion.V14, PointFormat = 7 }));
        }

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        Assert.Equal(Program.ExitFormatError, Program.Run(["export", input, output], stdout, stderr));
        Assert.Contains("Classification 34", stderr.ToString());
        Assert.False(File.Exists(output));
        Assert.Single(Directory.GetFiles(dir.Root));

        Assert.Equal(Program.ExitOk, Program.Run(["export", input, output, "--las14"], stdout, stderr));
        byte[] bytes = File.ReadAllBytes(output);
        Assert.Equal(4, bytes[25]);
        Assert.Equal(7, bytes[104]);
        Assert.Equal(0x10, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(6, 2)));
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(100, 4)));
        Assert.Equal((uint)Las14DataStart, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(96, 4)));
        Assert.Equal("LASF_Projection", Encoding.ASCII.GetString(bytes, 375 + 2, 15));
        Assert.Equal(2112, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(375 + 18, 2)));
        int wktBytes = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(375 + 20, 2));
        Assert.Equal(Encoding.UTF8.GetByteCount(SampleWkt) + 1, wktBytes);
        Assert.Equal(SampleWkt, Encoding.UTF8.GetString(bytes, 375 + 54, wktBytes - 1));
        Assert.Equal(0, bytes[375 + 54 + wktBytes - 1]);
        using var done = PclFile.Open(output);
        var points = done.ReadAllPoints().ToArray();
        Assert.Equal(new byte?[] { 34, 255 }, points.Select(p => p.Classification));
        Assert.Equal(new PclColor(12, 34, 56), points[0].Color);
        Assert.Equal(new PclVector3(4, 5, 6), points[1].Position);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Cli_Las14_Preserves_Copc_Crs_Class_And_Flags(bool wktInEvlr)
    {
        using var dir = new TempDirectory();
        const PclClassificationFlags Flags = PclClassificationFlags.Withheld | PclClassificationFlags.Overlap;
        string input = dir.Write("input.copc.laz", SyntheticFixtures.CreateSyntheticCopc(pointFormat: 7,
            classification: 34, classificationFlags: Flags, wkt: SampleWkt, wktInEvlr: wktInEvlr));
        string output = dir.PathOf("output.las");
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        Assert.Equal(Program.ExitFormatError, Program.Run(["export", input, output], stdout, stderr));
        Assert.Contains("Classification 34", stderr.ToString());
        Assert.False(File.Exists(output));
        stderr.GetStringBuilder().Clear();
        int exitCode = Program.Run(["export", input, output, "--las14"], stdout, stderr);
        Assert.True(exitCode == Program.ExitOk, stderr.ToString());

        using var source = PclFile.Open(input);
        Assert.Equal(SampleWkt, source.CoordinateSystem);
        Assert.Equal(SampleWkt, source.Metadata["CoordinateSystem"]);
        using var readback = PclFile.Open(output);
        Assert.Equal(SampleWkt, readback.CoordinateSystem);
        var point = Assert.Single(readback.ReadAllPoints());
        Assert.Equal((byte)34, point.Classification);
        Assert.Equal(Flags, point.ClassificationFlags);
        Assert.Equal(new PclVector3(10, 20, 30), point.Position);
        Assert.Equal(new PclColor(200, 100, 50), point.Color);
    }

    [Fact]
    public void Cli_Las14_Preserves_Ept_Manifest_Wkt_And_Class()
    {
        using var dir = new TempDirectory();
        var (manifest, hierarchy, data, extension) = SyntheticFixtures.CreateSyntheticEpt(
            [new(10, 20, 30, new PclColor(200, 100, 50), Classification: 34)]);
        var json = JsonNode.Parse(manifest)!.AsObject();
        json["srs"] = new JsonObject { ["wkt"] = SampleWkt, ["horizontal"] = "32632" };
        string input = dir.WriteText("ept.json", json.ToJsonString());
        dir.WriteText("ept-hierarchy/0-0-0-0.json", hierarchy);
        dir.Write($"ept-data/0-0-0-0.{extension}", data);
        string output = dir.PathOf("output.las");
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        Assert.Equal(Program.ExitFormatError, Program.Run(["export", input, output], stdout, stderr));
        Assert.Contains("Classification 34", stderr.ToString());
        Assert.False(File.Exists(output));
        stderr.GetStringBuilder().Clear();
        int exitCode = Program.Run(["export", input, output, "--las14"], stdout, stderr);
        Assert.True(exitCode == Program.ExitOk, stderr.ToString());

        using var source = PclFile.Open(input);
        Assert.Equal(SampleWkt, source.CoordinateSystem);
        using var readback = PclFile.Open(output);
        Assert.Equal(SampleWkt, readback.CoordinateSystem);
        var point = Assert.Single(readback.ReadAllPoints());
        Assert.Equal((byte)34, point.Classification);
        Assert.Equal(new PclVector3(10, 20, 30), point.Position);
        Assert.Equal(new PclColor(200, 100, 50), point.Color);
    }

    [Fact]
    public void Cli_Las14_Fails_Explicitly_When_The_Source_Has_No_Wkt()
    {
        using var dir = new TempDirectory();
        string input = dir.Write("plain.las", SyntheticFixtures.CreateSyntheticLas([new LasSamplePoint(1, 2, 3)]));
        string output = dir.PathOf("out.las");
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        Assert.Equal(Program.ExitFormatError, Program.Run(["export", input, output, "--las14"], stdout, stderr));
        Assert.Contains("WKT", stderr.ToString());
        Assert.False(File.Exists(output));
    }

    [Theory]
    [InlineData(4, IncompleteWkt)]
    [InlineData(5, DynamicWkt2)]
    [InlineData(4, "COMPD_CS[\"Two horizontal CRSs\"," + SampleWkt + "," + GeographicWkt + "]")]
    [InlineData(4, "COMPD_CS[\"Geocentric plus height\"," + GeocentricWkt + "," + VerticalWkt + "]")]
    [InlineData(4, "COMPD_CS[\"Local XYZ plus height\"," + LocalXyWkt + ",AXIS[\"Up\",UP]]," + VerticalWkt + "]")]
    [InlineData(4, "COMPD_CS[\"Projected axis points up\"," + ProjectedWktPrefix
        + ",AXIS[\"Easting\",EAST],AXIS[\"Height\",UP]]," + VerticalWkt + "]")]
    [InlineData(4, "COMPD_CS[\"Vertical axis points east\"," + ProjectedXyWkt + ","
        + VerticalWktPrefix + ",AXIS[\"Height\",EAST]]]")]
    public void Cli_Las14_Rejects_Unwritable_Crs_Without_Replacing_Destination(int sourceVersion, string wkt)
    {
        using var dir = new TempDirectory();
        string input = dir.Write("input.las", SyntheticFixtures.CreateSyntheticLas([new(1, 2, 3)],
            versionMinor: sourceVersion, pointFormat: 7, vlrs: [SyntheticFixtures.LasWktVlr(wkt)],
            globalEncoding: 0x10, legacyCountOverride: 0));
        byte[] original = [1, 2, 3];
        string output = dir.Write("output.las", original);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        using var doc = PclFile.Open(input);
        Assert.Equal(wkt, doc.CoordinateSystem);
        Assert.Equal(Program.ExitFormatError, Program.Run(["export", input, output, "--las14", "--force"], stdout, stderr));
        Assert.Contains("WKT", stderr.ToString());
        Assert.Equal(original, File.ReadAllBytes(output));
        Assert.Equal(2, Directory.GetFiles(dir.Root).Length);
    }

    [Theory]
    [InlineData(4, SampleWkt)]
    [InlineData(5, SampleWkt)]
    [InlineData(4, GeographicWkt)]
    [InlineData(5, "COMPD_CS[\"UTM and height\"," + SampleWkt + "," + VerticalWkt + "]")]
    [InlineData(4, "COMPD_CS[\"UTM and height with explicit axes\"," + ProjectedXyWkt + "," + VerticalWkt + "]")]
    [InlineData(4, "COMPD_CS[\"Local XY and height\"," + LocalXyWkt + "]," + VerticalWkt + "]")]
    public void Las14_Writes_Complete_Wkt1_With_Parentheses(int sourceVersion, string bracketedWkt)
    {
        using var dir = new TempDirectory();
        string wkt = bracketedWkt.Replace('[', '(').Replace(']', ')');
        using var doc = PclFile.Open(dir.Write("input.las", SyntheticFixtures.CreateSyntheticLas([new(1, 2, 3)],
            versionMinor: sourceVersion, pointFormat: 7, vlrs: [SyntheticFixtures.LasWktVlr(wkt)],
            globalEncoding: 0x10, legacyCountOverride: 0)));

        byte[] result = Las(doc, new PclLasOptions { Version = LasVersion.V14, PointFormat = 7 });
        using var readback = PclFile.Open(dir.Write("output.las", result));
        Assert.Equal(bracketedWkt, readback.CoordinateSystem);
        Assert.Equal(new PclVector3(1, 2, 3), Assert.Single(readback.ReadAllPoints()).Position);
    }

    [Theory]
    [InlineData("Stereographic", "Latitude_Of_Origin", 90, "SOUTH", true)]
    [InlineData("Polar_Stereographic_Variant_A", "latitude_of_origin", -90, "NORTH", true)]
    [InlineData("Lambert_Azimuthal_Equal_Area", "Latitude of natural origin", 90, "SOUTH", true)]
    [InlineData("Polar_Stereographic", "latitude_of_origin", 90, "SOUTH", true)]
    [InlineData("Stereographic", "Latitude_Of_Origin", 70, "SOUTH", false)]
    [InlineData("Polar_Stereographic_Variant_A", "latitude_of_origin", -71, "NORTH", false)]
    [InlineData("Lambert_Azimuthal_Equal_Area", "Latitude of natural origin", 52, "SOUTH", false)]
    [InlineData("Stereographic", "Latitude_Of_Origin", 90, "NORTH", false)]
    [InlineData("Transverse_Mercator", "latitude_of_origin", 0, "NORTH", false)]
    public void Las14_Exports_Repeated_Projected_Axis_Directions_Only_At_A_Pole(
        string projection, string latitudeParameter, int latitude, string direction, bool accepted)
    {
        string wkt = FormattableString.Invariant($"""
            PROJCS["Synthetic grid",{GeographicWkt},PROJECTION["{projection}"],PARAMETER["{latitudeParameter}",{latitude}],PARAMETER["central_meridian",0],UNIT["metre",1],AXIS["X",{direction}],AXIS["Y",{direction}]]
            """);
        using var dir = new TempDirectory();
        var position = new PclVector3(1234.5, 6789.25, 12.75);
        string input = dir.Write("input.las", SyntheticFixtures.CreateSyntheticLas([new(position.X, position.Y, position.Z)],
            versionMinor: 4, pointFormat: 7, vlrs: [SyntheticFixtures.LasWktVlr(wkt)],
            globalEncoding: 0x10, legacyCountOverride: 0));

        foreach (string extension in new[] { "las", "laz" })
        {
            byte[] original = [1, 2, 3];
            string output = dir.Write("output." + extension, original);
            using var stderr = new StringWriter();
            int exit = Program.Run(["export", input, output, "--las14", "--force"], TextWriter.Null, stderr);
            if (!accepted)
            {
                Assert.Equal(Program.ExitFormatError, exit);
                Assert.Contains("WKT", stderr.ToString());
                Assert.Equal(original, File.ReadAllBytes(output));
                continue;
            }

            Assert.True(exit == 0, stderr.ToString());
            using var readback = PclFile.Open(output);
            Assert.Equal(wkt, readback.CoordinateSystem);
            Assert.Equal(position, Assert.Single(readback.ReadAllPoints()).Position);
        }
    }

    [Fact]
    public void Las14_Preserves_Delimiters_Inside_Quoted_Wkt_Names()
    {
        const string Input = "VERT_CS(\"Elevation (local) [test]\",VERT_DATUM(\"a \"\"quoted\"\" datum\",2005),UNIT(\"metre\",1))";
        const string Expected = "VERT_CS[\"Elevation (local) [test]\",VERT_DATUM[\"a \"\"quoted\"\" datum\",2005],UNIT[\"metre\",1]]";
        using var dir = new TempDirectory();
        using var doc = new FakeDocument(() => [], "sample.xyz", 0, Input);

        byte[] result = Las(doc, new PclLasOptions { Version = LasVersion.V14, PointFormat = 7 });
        using var readback = PclFile.Open(dir.Write("output.las", result));
        Assert.Equal(Expected, readback.CoordinateSystem);
    }

    [Theory]
    [InlineData(0, 130, PclClassificationFlags.None)]
    [InlineData(2, 2, PclClassificationFlags.Withheld)]
    public void Las_Classification_Byte_Depends_On_The_Header_Version(
        int versionMinor, byte classification, PclClassificationFlags flags)
    {
        using var dir = new TempDirectory();
        byte[] bytes = SyntheticFixtures.CreateSyntheticLas([new(1, 2, 3)], versionMinor: versionMinor, pointFormat: 0);
        int start = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(96, 4));
        bytes[start + 15] = 130;
        using var doc = PclFile.Open(dir.Write("input.las", bytes));

        var point = Assert.Single(doc.ReadAllPoints());
        Assert.Equal(classification, point.Classification);
        Assert.Equal(flags, point.ClassificationFlags);
        using var output = new MemoryStream();
        if (versionMinor == 0)
        {
            var error = Assert.Throws<NotSupportedException>(() => PclLasExporter.Export(doc, output));
            Assert.Contains("Classification 130", error.Message);
            Assert.Equal(0, output.Length);
        }
        else
        {
            Assert.Equal(1, PclLasExporter.Export(doc, output));
            Assert.Equal(130, output.ToArray()[LasHeaderSize + 15]);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void Laz_Classification_Byte_Depends_On_The_Header_Version(int versionMinor)
    {
        using var dir = new TempDirectory();
        byte[] bytes = SyntheticFixtures.CreateSyntheticLazWithClasses(versionMinor, SampleWkt, [0x82, 0x82, 8, 12]);
        using var doc = PclFile.Open(dir.Write("input.laz", bytes));
        Assert.Equal(PclFileKind.Laz, doc.Kind);
        byte?[] classes = versionMinor == 0 ? [130, 130, 8, 12] : [2, 2, 8, 12];
        PclClassificationFlags firstFlags = versionMinor == 0 ? PclClassificationFlags.None : PclClassificationFlags.Withheld;
        var points = doc.ReadAllPoints().ToArray();
        Assert.Equal(classes, points.Select(p => p.Classification));
        Assert.Equal(new[] { firstFlags, firstFlags, PclClassificationFlags.None, PclClassificationFlags.None },
            points.Select(p => p.ClassificationFlags));

        using var output12 = new MemoryStream();
        if (versionMinor == 0)
        {
            var error = Assert.Throws<NotSupportedException>(() => PclLasExporter.Export(doc, output12));
            Assert.Contains("Classification 130", error.Message);
            Assert.Equal(0, output12.Length);
        }
        else
        {
            Assert.Equal(4, PclLasExporter.Export(doc, output12));
            using var readback12 = PclFile.Open(dir.Write("output12.las", output12.ToArray()));
            Assert.Equal(points.Select(p => (p.Classification, p.ClassificationFlags)),
                readback12.ReadAllPoints().Select(p => (p.Classification, p.ClassificationFlags)));
        }

        byte[] output14 = Las(doc, new PclLasOptions { Version = LasVersion.V14, PointFormat = 7 });
        using var readback14 = PclFile.Open(dir.Write("output14.las", output14));
        var exported = readback14.ReadAllPoints().ToArray();
        Assert.Equal(versionMinor == 0 ? classes : [2, 2, 0, 0], exported.Select(p => p.Classification));
        Assert.Equal(new[] { firstFlags, firstFlags,
            versionMinor == 0 ? PclClassificationFlags.None : PclClassificationFlags.KeyPoint,
            versionMinor == 0 ? PclClassificationFlags.None : PclClassificationFlags.Overlap },
            exported.Select(p => p.ClassificationFlags));
    }

    [Fact]
    public void Las14_Does_Not_Translate_Las10_Classes_Into_Flags()
    {
        using var dir = new TempDirectory();
        using var doc = PclFile.Open(dir.Write("input.las", SyntheticFixtures.CreateSyntheticLas(
            [new(1, 2, 3, Classification: 8), new(4, 5, 6, Classification: 12)],
            versionMinor: 0, pointFormat: 0, vlrs: [SyntheticFixtures.LasWktVlr(SampleWkt)])));
        byte[] result = Las(doc, new PclLasOptions { Version = LasVersion.V14, PointFormat = 7 });
        using var readback = PclFile.Open(dir.Write("output.las", result));
        var points = readback.ReadAllPoints().ToArray();
        Assert.Equal(new byte?[] { 8, 12 }, points.Select(p => p.Classification));
        Assert.All(points, p => Assert.Equal(PclClassificationFlags.None, p.ClassificationFlags));
    }

    [Fact]
    public void Cli_Las14_Translates_Legacy_Key_Point_And_Overlap_Classes_To_Flags()
    {
        using var dir = new TempDirectory();
        var legacyPoints = new[]
        {
            new LasSamplePoint(1, 2, 3, 1.0f, new PclColor(10, 20, 30), 2),
            new LasSamplePoint(4, 5, 6, 1.0f, new PclColor(40, 50, 60), 8),
            new LasSamplePoint(7, 8, 9, 1.0f, new PclColor(70, 80, 90), 12),
        };
        byte[] inputBytes = SyntheticFixtures.CreateSyntheticLas(legacyPoints,
            versionMinor: 2, pointFormat: 2, vlrs: [SyntheticFixtures.LasWktVlr(SampleWkt)]);
        int inputStart = (int)BinaryPrimitives.ReadUInt32LittleEndian(inputBytes.AsSpan(96, 4));
        inputBytes[inputStart + 26 + 15] |= 0x20; // synthetic key-point
        inputBytes[inputStart + (2 * 26) + 15] |= 0x80; // withheld overlap
        string input = dir.Write("legacy.las", inputBytes);
        string output12 = dir.PathOf("out12.las");
        string output14 = dir.PathOf("out14.las");
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        Assert.Equal(Program.ExitOk, Program.Run(["export", input, output12], stdout, stderr));
        byte[] legacy = File.ReadAllBytes(output12);
        Assert.Equal(2, legacy[25]);
        Assert.Equal(2, legacy[104]);
        int legacyStart = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(legacy.AsSpan(96, 4)));
        Assert.Equal(new byte[] { 2, 0x28, 0x8C },
            Enumerable.Range(0, 3).Select(i => legacy[legacyStart + (i * 26) + 15]).ToArray());

        Assert.Equal(Program.ExitOk, Program.Run(["export", input, output14, "--las14"], stdout, stderr));
        byte[] las14 = File.ReadAllBytes(output14);
        Assert.Equal(4, las14[25]);
        Assert.Equal(7, las14[104]);
        Assert.Equal(0x10, BinaryPrimitives.ReadUInt16LittleEndian(las14.AsSpan(6, 2)));
        int start = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(las14.AsSpan(96, 4)));
        Assert.Equal(Las14DataStart, start);
        // Legacy class 8 becomes Key-Point and 12 becomes Overlap; the reserved codes themselves are cleared.
        Assert.Equal(new byte[] { 0x00, 0x03, 0x0C },
            Enumerable.Range(0, 3).Select(i => las14[start + (i * 36) + 15]).ToArray());
        Assert.Equal(new byte[] { 2, 0, 0 },
            Enumerable.Range(0, 3).Select(i => las14[start + (i * 36) + 16]).ToArray());
        using var doc = PclFile.Open(output14);
        Assert.Equal(new[] { PclClassificationFlags.None, PclClassificationFlags.Synthetic | PclClassificationFlags.KeyPoint,
            PclClassificationFlags.Withheld | PclClassificationFlags.Overlap }, doc.ReadAllPoints().Select(p => p.ClassificationFlags));
    }

    [Fact]
    public void Cli_Las14_Preserves_Modern_Classification_Flags()
    {
        using var dir = new TempDirectory();
        byte[] inputBytes = SyntheticFixtures.CreateSyntheticLas([new(1, 2, 3, Classification: 2), new(4, 5, 6)],
            versionMinor: 4, pointFormat: 7, vlrs: [SyntheticFixtures.LasWktVlr(SampleWkt)],
            globalEncoding: 0x10, legacyCountOverride: 0);
        int start = (int)BinaryPrimitives.ReadUInt32LittleEndian(inputBytes.AsSpan(96, 4));
        inputBytes[start + 15] = 0xF4; // withheld, with unrelated bits in the upper nibble
        inputBytes[start + 36 + 15] = 0x0F; // all four classification flags
        string input = dir.Write("modern.las", inputBytes);
        string output = dir.PathOf("out14.las");
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        Assert.Equal(Program.ExitOk, Program.Run(["export", input, output, "--las14"], stdout, stderr));
        byte[] result = File.ReadAllBytes(output);
        int resultStart = (int)BinaryPrimitives.ReadUInt32LittleEndian(result.AsSpan(96, 4));
        Assert.Equal(0x04, result[resultStart + 15]);
        Assert.Equal(0x0F, result[resultStart + 36 + 15]);
        using var doc = PclFile.Open(output);
        var points = doc.ReadAllPoints().ToArray();
        Assert.Equal(new byte?[] { 2, 0 }, points.Select(p => p.Classification));
        Assert.Equal(PclClassificationFlags.Withheld, points[0].ClassificationFlags);
        Assert.Equal((PclClassificationFlags)0x0F, points[1].ClassificationFlags);
    }

    [Fact]
    public void Las12_Rejects_Overlap_Flag_Before_Writing()
    {
        using var doc = FakeDocument.Of(At(1, 2, 3) with { ClassificationFlags = PclClassificationFlags.Overlap });
        using var output = new MemoryStream();
        Assert.Contains("Overlap", Assert.Throws<NotSupportedException>(() => PclLasExporter.Export(doc, output)).Message);
        Assert.Equal(0, output.Length);
    }

    [Fact]
    public void Las_Header_Describes_The_Records_That_Follow()
    {
        using var doc = FakeDocument.Of(Mixed);

        byte[] bytes = Las(doc);

        Assert.Equal(LasHeaderSize + (3 * LasRecordSize), bytes.Length);
        Assert.Equal("LASF", Encoding.ASCII.GetString(bytes, 0, 4));
        Assert.Equal(1, bytes[24]);
        Assert.Equal(2, bytes[25]);
        Assert.Equal(LasHeaderSize, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(94, 2)));
        Assert.Equal((uint)LasHeaderSize, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(96, 4)));
        Assert.Equal(2, bytes[104]);
        Assert.Equal(LasRecordSize, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(105, 2)));
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(107, 4)));
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(111, 4)));

        double Double(int at) => BinaryPrimitives.ReadDoubleLittleEndian(bytes.AsSpan(at, 8));
        Assert.Equal(0.001, Double(131));
        Assert.Equal(-4.5, Double(155));
        Assert.Equal(2.0, Double(163));
        Assert.Equal(3.0, Double(171));

        // Maximum and minimum are stored interleaved per axis: X max, X min, Y max, Y min, Z max, Z min.
        Assert.Equal(7.0, Double(179));
        Assert.Equal(-4.5, Double(187));
        Assert.Equal(8.0, Double(195));
        Assert.Equal(2.0, Double(203));
        Assert.Equal(9.0, Double(211));
        Assert.Equal(3.0, Double(219));
    }

    [Theory]
    [InlineData(LasVersion.V12, 2)]
    [InlineData(LasVersion.V14, 6)]
    [InlineData(LasVersion.V14, 7)]
    [InlineData(LasVersion.V14, 8)]
    public void Las_Header_Bounds_Match_Quantized_Records(LasVersion version, int format)
    {
        PclPoint[] points = [At(-0.00149, 0.00251, -0.00151), At(0.00151, -0.00249, 0.00149)];
        int pass = 0;
        using var doc = new FakeDocument(() => { pass++; return points; }, "sample.xyz", points.Length, SampleWkt);
        using var ms = new NonSeekableOutput();
        Assert.Equal(2, PclLasExporter.Export(doc, ms, null,
            new PclLasOptions { Version = version, PointFormat = format, Offset = PclVector3.Zero }));
        Assert.Equal(2, pass);
        byte[] bytes = ms.ToArray();

        AssertLasBounds(bytes, [-1, 3, -2], [2, -2, 1]);
    }

    [Theory]
    [InlineData(LasVersion.V12, 2)]
    [InlineData(LasVersion.V14, 6)]
    public void Las_Accepts_Values_That_Round_To_Int32_Endpoints(LasVersion version, int format)
    {
        using var doc = FakeDocument.WithCoordinateSystem(SampleWkt, At(int.MinValue - 0.5, 0, 0), At(int.MaxValue + 0.25, 0, 0));
        var options = new PclLasOptions { Version = version, PointFormat = format, Scale = 1, Offset = PclVector3.Zero };
        AssertLasBounds(Las(doc, options), [int.MinValue, 0, 0], [int.MaxValue, 0, 0]);
    }

    [Theory]
    [InlineData(int.MinValue - 0.75)]
    [InlineData(int.MaxValue + 0.5)]
    public void Las_Rejects_Values_That_Round_Outside_Int32_Before_Writing(double x)
    {
        using var doc = FakeDocument.Of(At(x, 0, 0));
        using var output = new NonSeekableOutput();
        var options = new PclLasOptions { Scale = 1, Offset = PclVector3.Zero };

        Assert.Throws<NotSupportedException>(() => PclLasExporter.Export(doc, output, null, options));
        Assert.Equal(0, output.Length);
    }

    [Theory]
    [InlineData(LasVersion.V12, 2)]
    [InlineData(LasVersion.V14, 7)]
    public void Las_Quantizes_A_Coordinate_Whose_Offset_Difference_Overflows(LasVersion version, int format)
    {
        // 9.1e307 - (-9.1e307) overflows to infinity; the grid point 1 still fits int32 and decodes to a finite value.
        using var doc = FakeDocument.WithCoordinateSystem(SampleWkt, At(9.1e307, 0, 0));
        var options = new PclLasOptions { Version = version, PointFormat = format, Scale = 1.7e308, Offset = new PclVector3(-9.1e307, 0, 0), Rounding = LasGridRounding.Exact };
        byte[] bytes = Las(doc, options);

        int start = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(96, 4)));
        int x = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(start, 4));
        Assert.Equal(1, x);
        double decoded = options.Offset!.Value.X + x * options.Scale;
        Assert.True(double.IsFinite(decoded));
        Assert.InRange(decoded, 7.89e307, 7.91e307);
    }

    // Every difference below overflows. In turn: just below index 1.5 and its mirror, just below 2.5 although the rounded
    // operands give 2.5000000000000004, and exactly 2.5.
    [Theory]
    [InlineData(5.1e307, 1.2e308, -1.2899999999999998e308, 1)]
    [InlineData(-5.1e307, 1.2e308, 1.2899999999999998e308, -1)]
    [InlineData(5.735199132217728e307, 7.730010411246852e307, -1.3589826895899401e308, 2)]
    [InlineData(9.83113433127829e307, 7.864907465022632e307, -9.83113433127829e307, 2)]
    public void Las_Rounds_An_Overflowing_Difference_Toward_Its_Nearest_Index(double x, double scale, double offset, int index)
    {
        using var doc = FakeDocument.Of(At(x, 0, 0));
        byte[] bytes = Las(doc, new PclLasOptions { Scale = scale, Offset = new PclVector3(offset, 0, 0), Rounding = LasGridRounding.Exact });

        int start = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(96, 4)));
        Assert.Equal(index, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(start, 4)));
        Assert.True(double.IsFinite(offset + index * scale));
    }

    // The nearest index is 3 (or -3), although dividing the terms first gives 2.5; that bin has no finite coordinate.
    [Theory]
    [InlineData(1e307, -1.7000000000000001e308)]
    [InlineData(-1e307, 1.7000000000000001e308)]
    public void Las_Rejects_An_Overflowing_Difference_Above_The_Midpoint_Of_A_Non_Finite_Bin(double x, double offset)
    {
        using var doc = FakeDocument.Of(At(x, 0, 0));
        using var output = new NonSeekableOutput();
        var options = new PclLasOptions { Scale = 7.2e307, Offset = new PclVector3(offset, 0, 0), Rounding = LasGridRounding.Exact };

        var error = Assert.Throws<NotSupportedException>(() => PclLasExporter.Export(doc, output, null, options));
        Assert.Contains("not finite", error.Message);
        Assert.Equal(0, output.Length);
    }

    [Theory]
    [InlineData("las")]
    [InlineData("laz")]
    public void Cli_LasGrid_Rounds_Both_Sides_Of_An_Overflowing_Midpoint(string format)
    {
        using var dir = new TempDirectory();
        string below = dir.Write("below.xyz", "5.1e307 0 0\n"u8.ToArray());
        string output = dir.PathOf("below." + format);
        Assert.Equal(Program.ExitOk, Program.Run(["export", below, output, "--las-scale", "1.2e308", "--las-offset", "-1.2899999999999998e308,0,0", "--las-rounding", "exact"],
            TextWriter.Null, TextWriter.Null));
        using (var reopened = PclFile.Open(output))
            Assert.InRange(Assert.Single(reopened.ReadAllPoints()).Position.X, -9.1e306, -8.9e306);

        string above = dir.Write("above.xyz", "1e307 0 0\n"u8.ToArray());
        string rejected = dir.PathOf("above." + format);
        Assert.Equal(Program.ExitFormatError, Program.Run(["export", above, rejected, "--las-scale", "7.2e307", "--las-offset", "-1.7000000000000001e308,0,0", "--las-rounding", "exact"],
            TextWriter.Null, TextWriter.Null));
        Assert.False(File.Exists(rejected));
    }

    [Fact]
    public void Las_Still_Rejects_A_Grid_Point_Outside_Int32_After_The_Overflow_Fix()
    {
        // The difference overflows, and the quotient (about 6e9) is outside int32, so the export must still fail.
        using var doc = FakeDocument.Of(At(1e308, 0, 0));
        using var output = new NonSeekableOutput();
        var options = new PclLasOptions { Scale = 3.3333e298, Offset = new PclVector3(-1e308, 0, 0) };

        Assert.Throws<NotSupportedException>(() => PclLasExporter.Export(doc, output, null, options));
        Assert.Equal(0, output.Length);
    }

    [Theory]
    [InlineData("las")]
    [InlineData("laz")]
    public void Cli_LasGrid_Quantizes_An_Overflowing_Offset_Difference(string format)
    {
        using var dir = new TempDirectory();
        string input = dir.Write("huge.xyz", "9.1e307 0 0\n"u8.ToArray());
        string output = dir.PathOf("huge." + format);
        Assert.Equal(Program.ExitOk, Program.Run(["export", input, output, "--las-scale", "1.7e308", "--las-offset", "-9.1e307,0,0", "--las-rounding", "exact"],
            TextWriter.Null, TextWriter.Null));

        using var reopened = PclFile.Open(output);
        double x = Assert.Single(reopened.ReadAllPoints()).Position.X;
        Assert.InRange(x, 7.89e307, 7.91e307);
    }

    [Theory]
    [InlineData("las")]
    [InlineData("laz")]
    public void Cli_LasGrid_Keeps_Interior_Points_When_Only_One_Extreme_Overflows(string format)
    {
        using var dir = new TempDirectory();
        string input = dir.Write("mixed.xyz", "-2e292 0 0\n0 0 0\n1.2e292 0 0\n"u8.ToArray());
        string output = dir.PathOf("mixed." + format);
        Assert.Equal(Program.ExitOk, Program.Run(["export", input, output, "--las-scale", "1.0272532199213233e307",
            "--las-offset", "-1.7976931348623157e308,0,0", "--las-rounding", "exact"], TextWriter.Null, TextWriter.Null));

        // The middle quotient rounds to a false 17.5 in double arithmetic. Index 18 would decode to infinity.
        double expected = 17 * 1.0272532199213233e307 - double.MaxValue;
        using var reopened = PclFile.Open(output);
        Assert.Equal(new[] { expected, expected, expected }, reopened.ReadAllPoints().Select(point => point.Position.X));
        byte[] bytes = File.ReadAllBytes(output);
        Assert.Equal(expected, BinaryPrimitives.ReadDoubleLittleEndian(bytes.AsSpan(179)));
        Assert.Equal(expected, BinaryPrimitives.ReadDoubleLittleEndian(bytes.AsSpan(187)));
    }

    [Theory]
    [InlineData("las", false)]
    [InlineData("las", true)]
    [InlineData("laz", false)]
    [InlineData("laz", true)]
    public void Cli_LasGrid_Preserves_Default_Double_Midpoints(string format, bool extended)
    {
        using var dir = new TempDirectory();
        using var source = FakeDocument.WithCoordinateSystem(SampleWkt, At(0, 0, 0), At(0.1875, 0, 0));
        string input = dir.Write("input.las", Las(source, new PclLasOptions
        {
            Version = LasVersion.V14,
            PointFormat = 7,
            Scale = 0.0625,
        }));
        string output = dir.PathOf("default." + format);
        string[] args = ["export", input, output];
        if (extended) args = [.. args, "--las14"];
        Assert.Equal(Program.ExitOk, Program.Run(args, TextWriter.Null, TextWriter.Null));

        // The historical double quotient is exactly 187.5, even though the exact ratio is slightly smaller.
        using var reopened = PclFile.Open(output);
        Assert.Equal(new[] { 0.0, 188 * 0.001 }, reopened.ReadAllPoints().Select(p => p.Position.X));
        Assert.Equal(188 * 0.001, BinaryPrimitives.ReadDoubleLittleEndian(File.ReadAllBytes(output).AsSpan(179)));
    }

    // Historical rounding keeps the double quotient of earlier releases for every grid; exact rounding follows the stored
    // double values. Both are selected by Rounding alone, so a custom scale does not change the rule.
    [Fact]
    public void Las_Rounding_Mode_Selects_The_Rule_Whatever_The_Grid()
    {
        using var doc = FakeDocument.Of(At(0, 0, 0), At(0.1875, 0, 0));
        var grid = new PclLasOptions { Scale = 0.005 };

        Assert.Equal(new[] { 0, 38 }, LasXIndices(Las(doc, grid)));
        Assert.Equal(new[] { 0, 37 }, LasXIndices(Las(doc, grid with { Rounding = LasGridRounding.Exact })));
    }

    [Fact]
    public void Las_Historical_Rounding_Writes_Int_Min_And_Exact_Rounding_Rejects_The_Same_Request()
    {
        using var doc = FakeDocument.Of(At(-2147483.6485, 0, 0));
        var historical = new PclLasOptions { Scale = 0.001, Offset = new PclVector3(0, 0, 0) };

        Assert.Equal(new[] { int.MinValue }, LasXIndices(Las(doc, historical)));
        Assert.Throws<NotSupportedException>(() => Las(doc, historical with { Rounding = LasGridRounding.Exact }));
    }

    [Theory]
    [InlineData(LasGridRounding.Historical, 188)]
    [InlineData(LasGridRounding.Exact, 187)]
    public void Las_Explicit_Restatement_Of_The_Inferred_Origin_Writes_The_Same_File(LasGridRounding rounding, int index)
    {
        using var doc = FakeDocument.Of(At(0, 0, 0), At(0.1875, 0, 0));
        byte[] inferred = Las(doc, new PclLasOptions { Rounding = rounding });
        byte[] restated = Las(doc, new PclLasOptions { Rounding = rounding, Offset = new PclVector3(0, 0, 0) });

        Assert.Equal(inferred, restated);
        Assert.Equal(new[] { 0, index }, LasXIndices(restated));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Cli_LasRounding_Selects_The_Rule_And_Restating_The_Origin_Keeps_It(bool exact)
    {
        using var dir = new TempDirectory();
        using var source = FakeDocument.WithCoordinateSystem(SampleWkt, At(0, 0, 0), At(0.1875, 0, 0));
        string input = dir.Write("input.las", Las(source, new PclLasOptions { Version = LasVersion.V14, PointFormat = 7, Scale = 0.0625 }));
        string rounding = exact ? "exact" : "historical";
        int index = exact ? 187 : 188;

        string implicitOutput = dir.PathOf("implicit.las");
        string restatedOutput = dir.PathOf("restated.las");
        string selectedOutput = dir.PathOf("selected.las");
        Assert.Equal(Program.ExitOk, Program.Run(["export", input, implicitOutput], TextWriter.Null, TextWriter.Null));
        Assert.Equal(Program.ExitOk, Program.Run(["export", input, restatedOutput, "--las-offset", "0,0,0"], TextWriter.Null, TextWriter.Null));
        Assert.Equal(Program.ExitOk, Program.Run(["export", input, selectedOutput, "--las-offset", "0,0,0", "--las-rounding", rounding],
            TextWriter.Null, TextWriter.Null));

        byte[] implicitBytes = File.ReadAllBytes(implicitOutput);
        Assert.Equal(new[] { 0, 188 }, LasXIndices(implicitBytes));
        Assert.Equal(implicitBytes, File.ReadAllBytes(restatedOutput));
        Assert.Equal(new[] { 0, index }, LasXIndices(File.ReadAllBytes(selectedOutput)));
    }

    [Theory]
    [InlineData("--las-rounding", "nearest", "--las-rounding")]
    [InlineData("--las-rounding", "Exact", "--las-rounding")]
    public void Cli_LasRounding_Rejects_Unknown_Values_Before_Opening_Input(string option, string value, string expectedText)
    {
        using var dir = new TempDirectory();
        using var error = new StringWriter();
        Assert.Equal(Program.ExitUsage, Program.Run(["export", dir.PathOf("missing.xyz"), dir.PathOf("out.las"), option, value],
            TextWriter.Null, error));
        Assert.Contains(expectedText, error.ToString());
        Assert.Empty(Directory.GetFiles(dir.Root));
    }

    // Near-tie points at a tiny nonzero origin: the exact decision must not allocate per coordinate. The output buffer is
    // allocated before the measurement, so only the exporter's own allocations count.
    [Fact]
    public void Las_Exact_Rounding_Near_Ties_With_Tiny_Origin_Does_Not_Allocate_Per_Point()
    {
        const int count = 240_000;
        var points = new PclPoint[count];
        for (int i = 0; i < count; i++)
        {
            double value = 65536 + (2 * (i % 8192) + 1) / 16.0;
            points[i] = At(value, value, value);
        }

        using var doc = FakeDocument.Of(points);
        var las = new PclLasOptions { Scale = 0.125, Offset = new PclVector3(1e-17, 1e-17, 1e-17), Rounding = LasGridRounding.Exact };
        using var output = new MemoryStream(new byte[LasHeaderSize + count * LasRecordSize]);

        long before = GC.GetAllocatedBytesForCurrentThread();
        long written = PclLasExporter.Export(doc, output, null, las);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(count, written);
        Assert.True(allocated < 4 * 1024 * 1024, $"Export allocated {allocated} bytes.");
        // Each value lies a little above a half step, but the origin moves it just below, so it rounds down.
        Assert.Equal(Enumerable.Range(0, count).Select(i => 524288 + i % 8192), LasXIndices(output.ToArray()));
    }

    // Exact rounding against an independent BigInteger reference over values at and around half steps, with tiny,
    // ordinary and negative origins.
    [Fact]
    public void Las_Exact_Rounding_Matches_A_Rational_Reference_Near_Half_Steps()
    {
        double[] scales = [0.125, 0.0625, 0.001, 0.005, 0.1875, 3.0e-4];
        double[] offsets = [0, 1e-17, -1e-17, 3.3e-12, -0.7, 1234.5678, 65536.0009];
        var random = new Random(20261231);
        foreach (var (scale, offset) in scales.SelectMany(s => offsets.Select(o => (s, o))))
        {
            var points = new PclPoint[400];
            var expected = new int[points.Length];
            for (int i = 0; i < points.Length; i++)
            {
                long k = random.NextInt64(-200_000, 200_000);
                double value = offset + (k + 0.5) * scale;
                for (int steps = random.Next(-3, 4); steps != 0; steps += steps > 0 ? -1 : 1)
                    value = steps > 0 ? Math.BitIncrement(value) : Math.BitDecrement(value);
                points[i] = At(value, 0, 0);
                expected[i] = (int)ReferenceRound(value, offset, scale);
            }

            using var doc = FakeDocument.Of(points);
            var las = new PclLasOptions { Scale = scale, Offset = new PclVector3(offset, 0, 0), Rounding = LasGridRounding.Exact };
            Assert.Equal(expected, LasXIndices(Las(doc, las)).Take(points.Length));
        }
    }

    // Half to even of (value - offset) / scale from the exact binary values, with no shortcut for near ties.
    private static BigInteger ReferenceRound(double value, double offset, double scale)
    {
        var (valueMantissa, valueExponent) = Dyadic(value);
        var (offsetMantissa, offsetExponent) = Dyadic(offset);
        var (scaleMantissa, scaleExponent) = Dyadic(scale);
        int unit = Math.Min(Math.Min(valueExponent, offsetExponent), scaleExponent);
        BigInteger numerator = (valueMantissa << (valueExponent - unit)) - (offsetMantissa << (offsetExponent - unit));
        BigInteger denominator = scaleMantissa << (scaleExponent - unit);
        BigInteger quotient = BigInteger.DivRem(numerator, denominator, out BigInteger remainder);
        if (remainder.Sign < 0)
        {
            quotient -= 1;
            remainder += denominator;
        }
        int half = (remainder * 2).CompareTo(denominator);
        if (half > 0 || (half == 0 && !quotient.IsEven)) quotient += 1;
        return quotient;
    }

    // A finite double as mantissa * 2^exponent.
    private static (BigInteger Mantissa, int Exponent) Dyadic(double number)
    {
        long bits = BitConverter.DoubleToInt64Bits(number);
        int biased = (int)((bits >> 52) & 0x7FF);
        long fraction = bits & 0xF_FFFF_FFFF_FFFF;
        long mantissa = biased == 0 ? fraction : fraction | (1L << 52);
        return (bits < 0 ? -mantissa : mantissa, (biased == 0 ? 1 : biased) - 1075);
    }

    // A point gets the same index whether or not another point that overflows the offset difference is exported with it, and
    // whatever the order of the points. The first grid is the review's case (the probe is at the midpoint of index 1 and 2 in
    // double arithmetic; its exact quotient is below 1.5); the second is the three-point regression, with the probe at 0.
    [Theory]
    [InlineData(3.9999999999999984e307, 1.1e308, 8e307, -8e307, 1)]
    [InlineData(0.0, 1.2e292, 1.0272532199213233e307, -1.7976931348623157e308, 17)]
    [InlineData(0.0, -2e292, 1.0272532199213233e307, -1.7976931348623157e308, 17)]
    public void Las_Index_Of_A_Point_Does_Not_Depend_On_Other_Retained_Points(double probe, double other, double scale, double offset, int index)
    {
        var las = new PclLasOptions { Scale = scale, Offset = new PclVector3(offset, 0, 0), Rounding = LasGridRounding.Exact };
        using var alone = FakeDocument.Of(At(probe, 0, 0));
        using var probeFirst = FakeDocument.Of(At(probe, 0, 0), At(other, 0, 0));
        using var otherFirst = FakeDocument.Of(At(other, 0, 0), At(probe, 0, 0));

        Assert.Equal(new[] { index }, LasXIndices(Las(alone, las)));
        Assert.Equal(index, LasXIndices(Las(probeFirst, las))[0]);
        Assert.Equal(index, LasXIndices(Las(otherFirst, las))[1]);
    }

    // The X index of every point record, read from the header's point data offset, record length and point count.
    private static int[] LasXIndices(byte[] bytes)
    {
        int start = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(96, 4)));
        int size = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(105, 2));
        int count = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(107, 4)));
        return Enumerable.Range(0, count).Select(i => BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(start + i * size, 4))).ToArray();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Las_Bounds_Use_Selected_Offset(bool explicitOffset)
    {
        using var doc = FakeDocument.Of(At(10.0002, 20.0031, -30.0028), At(10.0038, 20.0002, -30.0002));
        var las = new PclLasOptions { Offset = explicitOffset ? new PclVector3(10, 20, -30) : null };
        byte[] bytes = Las(doc, las);
        if (explicitOffset)
            AssertLasBounds(bytes, [0, 3, -3], [4, 0, 0]);
        else
            AssertLasBounds(bytes, [0, 3, 0], [4, 0, 3]);
    }

    [Theory]
    [InlineData(double.MaxValue)]
    [InlineData(double.MinValue)]
    public void Las_Rejects_Non_Finite_Quantized_Bounds_Before_Writing(double x)
    {
        using var doc = FakeDocument.Of(At(x, 0, 0));
        using var output = new NonSeekableOutput();
        var options = new PclLasOptions { Scale = 1e308, Offset = PclVector3.Zero };

        Assert.Throws<NotSupportedException>(() => PclLasExporter.Export(doc, output, null, options));
        Assert.Equal(0, output.Length);
    }

    [Theory]
    [InlineData(LasVersion.V12, 2)]
    [InlineData(LasVersion.V14, 7)]
    public void Las_Empty_Cloud_Keeps_Zero_Bounds_With_Explicit_Offset(LasVersion version, int format)
    {
        using var doc = FakeDocument.WithCoordinateSystem(SampleWkt);
        byte[] bytes = Las(doc, new PclLasOptions { Version = version, PointFormat = format, Offset = new PclVector3(0.0003, 1.0003, -2.0003) });
        for (int i = 0; i < 6; i++)
            Assert.Equal(0.0, BinaryPrimitives.ReadDoubleLittleEndian(bytes.AsSpan(179 + i * 8, 8)));
        Assert.Equal(bytes.Length, (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(96, 4)));
    }

    private static void AssertLasBounds(byte[] bytes, int[] first, int[] second)
    {
        int start = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(96, 4)));
        int stride = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(105, 2));
        Assert.Equal(start + 2 * stride, bytes.Length);
        double Double(int at) => BinaryPrimitives.ReadDoubleLittleEndian(bytes.AsSpan(at, 8));
        var positions = new double[2, 3];

        for (int axis = 0; axis < 3; axis++)
        {
            double scale = Double(131 + axis * 8);
            double offset = Double(155 + axis * 8);
            int a = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(start + axis * 4, 4));
            int b = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(start + stride + axis * 4, 4));
            Assert.Equal(first[axis], a);
            Assert.Equal(second[axis], b);
            positions[0, axis] = offset + a * scale;
            positions[1, axis] = offset + b * scale;
            Assert.Equal(Math.Max(positions[0, axis], positions[1, axis]), Double(179 + axis * 16));
            Assert.Equal(Math.Min(positions[0, axis], positions[1, axis]), Double(187 + axis * 16));
        }

        using var directory = new TempDirectory();
        string path = directory.Write("bounds.las", bytes);
        using var loaded = PclFile.Open(path);
        var points = loaded.ReadAllPoints().ToArray();
        Assert.Equal(2, points.Length);
        for (int i = 0; i < points.Length; i++)
            Assert.Equal(new PclVector3(positions[i, 0], positions[i, 1], positions[i, 2]), points[i].Position);
    }

    private sealed class NonSeekableOutput : MemoryStream
    {
        public override bool CanSeek => false;
        public override long Seek(long offset, SeekOrigin loc) => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    }

    [Fact]
    public void Las_Records_Hold_Scaled_Coordinates_Intensity_And_Colour()
    {
        using var doc = FakeDocument.Of(Mixed);

        byte[] bytes = Las(doc);
        ReadOnlySpan<byte> first = bytes.AsSpan(LasHeaderSize, LasRecordSize);
        ReadOnlySpan<byte> second = bytes.AsSpan(LasHeaderSize + LasRecordSize, LasRecordSize);
        ReadOnlySpan<byte> third = bytes.AsSpan(LasHeaderSize + (2 * LasRecordSize), LasRecordSize);

        // Offsets are the minimum of each axis, the scale is one millimetre.
        Assert.Equal(5500, BinaryPrimitives.ReadInt32LittleEndian(first[..4]));
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(first.Slice(4, 4)));
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(first.Slice(8, 4)));
        Assert.Equal(11500, BinaryPrimitives.ReadInt32LittleEndian(third[..4]));

        Assert.Equal((ushort)Math.Round(0.25f * 65535f), BinaryPrimitives.ReadUInt16LittleEndian(first.Slice(12, 2)));
        Assert.Equal(0x09, first[14]);

        // 8-bit channels are spread over the 16-bit range, so 255 becomes 65535.
        Assert.Equal(10 * 257, BinaryPrimitives.ReadUInt16LittleEndian(first.Slice(20, 2)));
        Assert.Equal(20 * 257, BinaryPrimitives.ReadUInt16LittleEndian(first.Slice(22, 2)));
        Assert.Equal(30 * 257, BinaryPrimitives.ReadUInt16LittleEndian(first.Slice(24, 2)));

        // Missing colour is written white, missing intensity as full intensity.
        Assert.Equal(65535, BinaryPrimitives.ReadUInt16LittleEndian(second.Slice(20, 2)));
        Assert.Equal(65535, BinaryPrimitives.ReadUInt16LittleEndian(third.Slice(12, 2)));
        Assert.Equal(65535, BinaryPrimitives.ReadUInt16LittleEndian(third.Slice(24, 2)));
    }

    [Fact]
    public void Las_Of_An_Empty_Source_Is_A_Header_With_Zero_Points()
    {
        using var doc = FakeDocument.Of();

        byte[] bytes = Las(doc);

        Assert.Equal(LasHeaderSize, bytes.Length);
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(107, 4)));
    }

    [Fact]
    public void Las_Skips_Non_Finite_Points_And_Keeps_The_Header_Consistent()
    {
        using var doc = FakeDocument.Of(At(1, 1, 1), At(double.NaN, 0, 0), At(3, 3, 3));
        using var ms = new MemoryStream();

        long written = PclLasExporter.Export(doc, ms, null, out long skipped);

        Assert.Equal(2, written);
        Assert.Equal(1, skipped);
        Assert.Equal(LasHeaderSize + (2 * LasRecordSize), ms.Length);
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(ms.ToArray().AsSpan(107, 4)));
    }

    [Fact]
    public void Las_Rejects_An_Extent_That_Does_Not_Fit_The_Coordinate_Scale()
    {
        using var doc = FakeDocument.Of(At(0, 0, 0), At(3_000_000, 0, 0));
        using var ms = new MemoryStream();

        Assert.Throws<NotSupportedException>(() => PclLasExporter.Export(doc, ms));
        Assert.Equal(0, ms.Length);
    }

    [Fact]
    public void Las_Fails_When_The_Source_Changes_Between_The_Two_Passes()
    {
        int pass = 0;
        using var doc = new FakeDocument(() => ++pass == 1 ? [At(1, 1, 1)] : [At(1, 1, 1), At(2, 2, 2)]);

        Assert.Throws<InvalidOperationException>(() => PclLasExporter.Export(doc, new MemoryStream()));
    }

    [Fact]
    public void Las_Applies_The_Point_Limit()
    {
        var points = Enumerable.Range(0, 10).Select(i => At(i, 0, 0)).ToArray();
        using var doc = new FakeDocument(() => points);

        using var ms = new MemoryStream();
        long written = PclLasExporter.Export(doc, ms, new PclReadOptions { MaxPoints = 4 });

        Assert.Equal(4, written);
        Assert.Equal(LasHeaderSize + (4 * LasRecordSize), ms.Length);
    }

    [Fact]
    public void Las_Of_Real_Synthetic_Rcs_Points_Matches_What_Was_Written()
    {
        using var dir = new TempDirectory();
        string path = dir.Write("points.rcs", SyntheticFixtures.CreateSyntheticRcsWithPoints(
            [new RcsSamplePoint(1000, 2000, 3000, 255, 1, 2, 3), new RcsSamplePoint(0, 0, 0, 0, 4, 5, 6)], (0, 0, 0)));
        using var doc = PclFile.Open(path);

        byte[] bytes = Las(doc);

        Assert.Equal(LasHeaderSize + (2 * LasRecordSize), bytes.Length);
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(107, 4)));
    }

    [Fact]
    public void Las14_Header_Describes_Version_Format_Scale_Offset_And_Counts()
    {
        var points = new[]
        {
            new PclPoint(new PclVector3(1, 2, 3), new PclColor(10, 20, 30), 0.25f, null, 5),
            new PclPoint(new PclVector3(-4.5, 5.25, 6.125), null, 0.5f),
            new PclPoint(new PclVector3(7, 8, 9)),
        };
        using var doc = new FakeDocument(() => points, "sample.xyz", points.Length, SampleWkt);
        var las = new PclLasOptions
        {
            Version = LasVersion.V14,
            PointFormat = 7,
            Scale = 0.01,
            Offset = new PclVector3(1, 2, 3),
        };
        byte[] bytes = Las(doc, las);

        Assert.Equal(1, bytes[24]);
        Assert.Equal(4, bytes[25]);
        Assert.Equal(0x10, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(6, 2)));
        Assert.Equal(375, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(94, 2)));
        Assert.Equal((uint)Las14DataStart, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(96, 4)));
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(100, 4)));
        Assert.Equal("LASF_Projection", Encoding.ASCII.GetString(bytes, 375 + 2, 15));
        Assert.Equal(2112, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(375 + 18, 2)));
        Assert.Equal(7, bytes[104]);
        Assert.Equal(36, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(105, 2)));
        // Format 7 keeps the legacy counts at zero; the extended counts carry the number.
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(107, 4)));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(111, 4)));
        Assert.Equal(3ul, BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(247, 8)));
        Assert.Equal(3ul, BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(255, 8)));

        Assert.Equal(0.01, BinaryPrimitives.ReadDoubleLittleEndian(bytes.AsSpan(131, 8)));
        Assert.Equal(1.0, BinaryPrimitives.ReadDoubleLittleEndian(bytes.AsSpan(155, 8)));
        Assert.Equal(2.0, BinaryPrimitives.ReadDoubleLittleEndian(bytes.AsSpan(163, 8)));
        Assert.Equal(3.0, BinaryPrimitives.ReadDoubleLittleEndian(bytes.AsSpan(171, 8)));
        Assert.Equal(7.0, BinaryPrimitives.ReadDoubleLittleEndian(bytes.AsSpan(179, 8)));
        Assert.Equal(-4.5, BinaryPrimitives.ReadDoubleLittleEndian(bytes.AsSpan(187, 8)));

        Assert.Equal(Las14DataStart + (3 * 36), bytes.Length);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("EPSG:3857")]
    [InlineData("PROJCS[\"unterminated\"")]
    [InlineData(GeographicWkt + "]")]
    [InlineData(GeographicWkt + "," + GeographicWkt)]
    [InlineData("PROJCS[\"Wrong nested dialect\"," + DynamicWkt2 + ",PROJECTION[\"Transverse_Mercator\"],UNIT[\"metre\",1]]")]
    [InlineData("PROJCS[\"Invalid units\"," + GeographicWkt + ",PROJECTION[\"Transverse_Mercator\"],UNIT[\"metre\",0]]")]
    public void Las14_Rejects_A_Source_Without_A_Wkt_Coordinate_System_Before_Writing(string? coordinateSystem)
    {
        using var doc = new FakeDocument(() => [], "sample.xyz", 0, coordinateSystem);
        using var output = new MemoryStream();

        var error = Assert.Throws<NotSupportedException>(() =>
            PclLasExporter.Export(doc, output, null, new PclLasOptions { Version = LasVersion.V14, PointFormat = 6 }));
        Assert.Contains("WKT", error.Message);
        Assert.Equal(0, output.Length);
    }

    [Fact]
    public void Las12_Coordinate_System_Writes_A_Geotiff_Record()
    {
        using var doc = new FakeDocument(() => [], "sample.xyz", 0, "EPSG:3857");
        byte[] bytes = Las(doc, new PclLasOptions { WriteCoordinateSystem = true });

        Assert.Equal(LasHeaderSize + 78, bytes.Length);
        Assert.Equal(0, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(LasHeaderSize, 2)));
        Assert.Equal("LASF_Projection", Encoding.ASCII.GetString(bytes, LasHeaderSize + 2, 15));
        Assert.Equal(34735, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(LasHeaderSize + 18, 2)));
        Assert.Equal(24u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(LasHeaderSize + 20, 4)));
        Assert.Equal("GeoTIFF", Encoding.ASCII.GetString(bytes, LasHeaderSize + 24, 7));

        int keys = LasHeaderSize + 54;
        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(keys, 2)));
        Assert.Equal(2, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(keys + 6, 2)));
        Assert.Equal(1024, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(keys + 8, 2)));
        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(keys + 14, 2)));
        Assert.Equal(3072, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(keys + 16, 2)));
        Assert.Equal(3857, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(keys + 22, 2)));
    }

    [Theory]
    [InlineData("LOCAL_GRID_SYSTEM")]
    [InlineData("EPSG:999999")]
    [InlineData("EPSG:12x4")]
    [InlineData("EPSG:4326")]
    [InlineData("EPSG:32767")]
    [InlineData("epsg:3857")]
    public void Las_Coordinate_System_Record_Needs_A_Projected_Epsg_Code_That_Fits(string? coordinateSystem)
    {
        bool written = coordinateSystem is "epsg:3857";
        using var doc = new FakeDocument(() => [], "sample.xyz", 0, coordinateSystem);
        byte[] bytes = Las(doc, new PclLasOptions { WriteCoordinateSystem = true });

        Assert.Equal(written ? LasHeaderSize + 78 : LasHeaderSize, bytes.Length);
        Assert.Equal(written ? 1u : 0u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(100, 4)));
    }

    [Fact]
    public void Las_Writes_No_Coordinate_System_Record_By_Default()
    {
        using var doc = new FakeDocument(() => [], "sample.xyz", 0, "EPSG:3857");

        Assert.Equal(LasHeaderSize, Las(doc).Length);
    }

    [Fact]
    public void Las14_Round_Trip_Reads_Back_Positions_Intensity_Colour_And_Classification()
    {
        var points = new[]
        {
            new PclPoint(new PclVector3(1, 2, 3), new PclColor(10, 20, 30), 0.25f, null, 5),
            new PclPoint(new PclVector3(-4.5, 5.25, 6.125), null, 0.5f),
            new PclPoint(new PclVector3(7, 8, 9)),
        };
        using var doc = new FakeDocument(() => points, "sample.xyz", points.Length, SampleWkt);
        var las = new PclLasOptions { Version = LasVersion.V14, PointFormat = 7, Scale = 0.01, Offset = new PclVector3(1, 2, 3) };
        byte[] bytes = Las(doc, las);

        const int recordSize = 36;
        int dataStart = Las14DataStart;
        Assert.Equal(dataStart + (3 * recordSize), bytes.Length);

        // Raw stored integers, then the decoded values.
        int[] rawX = [0, -550, 600];
        int[] rawY = [0, 325, 600];
        int[] rawZ = [0, 312, 600];
        ushort[] rawIntensity = [16384, 32768, 65535];

        for (int i = 0; i < 3; i++)
        {
            ReadOnlySpan<byte> rec = bytes.AsSpan(dataStart + (i * recordSize), recordSize);

            Assert.Equal(rawX[i], BinaryPrimitives.ReadInt32LittleEndian(rec[..4]));
            Assert.Equal(rawY[i], BinaryPrimitives.ReadInt32LittleEndian(rec.Slice(4, 4)));
            Assert.Equal(rawZ[i], BinaryPrimitives.ReadInt32LittleEndian(rec.Slice(8, 4)));
            Assert.Equal(rawIntensity[i], BinaryPrimitives.ReadUInt16LittleEndian(rec.Slice(12, 2)));

            Assert.Equal(0x11, rec[14]);
            Assert.Equal(0, rec[15]);
            Assert.Equal(0.0, BinaryPrimitives.ReadDoubleLittleEndian(rec.Slice(22, 8)));

            double x = (BinaryPrimitives.ReadInt32LittleEndian(rec[..4]) * 0.01) + 1;
            double y = (BinaryPrimitives.ReadInt32LittleEndian(rec.Slice(4, 4)) * 0.01) + 2;
            double z = (BinaryPrimitives.ReadInt32LittleEndian(rec.Slice(8, 4)) * 0.01) + 3;
            Assert.Equal(points[i].X, x, 0.006);
            Assert.Equal(points[i].Y, y, 0.006);
            Assert.Equal(points[i].Z, z, 0.006);
        }

        Assert.Equal(new PclColor(10, 20, 30),
            new PclColor((byte)(BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(dataStart + 30, 2)) / 257),
                (byte)(BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(dataStart + 32, 2)) / 257),
                (byte)(BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(dataStart + 34, 2)) / 257)));
        Assert.Equal(5, bytes[dataStart + 16]);
        Assert.Equal(new PclColor(255, 255, 255),
            new PclColor((byte)(BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(dataStart + 36 + 30, 2)) / 257),
                (byte)(BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(dataStart + 36 + 32, 2)) / 257),
                (byte)(BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(dataStart + 36 + 34, 2)) / 257)));
    }

    [Fact]
    public void Las14_Format_6_Has_No_Colour_And_Format_8_Has_Zero_Nir()
    {
        var points = new[] { new PclPoint(new PclVector3(1, 2, 3), new PclColor(10, 20, 30), 0.5f, null, 200) };
        using var doc = new FakeDocument(() => points, "sample.xyz", points.Length, SampleWkt);

        byte[] six = Las(doc, new PclLasOptions { Version = LasVersion.V14, PointFormat = 6 });
        byte[] eight = Las(doc, new PclLasOptions { Version = LasVersion.V14, PointFormat = 8 });

        Assert.Equal(Las14DataStart + 30, six.Length);
        Assert.Equal(Las14DataStart + 38, eight.Length);
        Assert.Equal(30, BinaryPrimitives.ReadUInt16LittleEndian(six.AsSpan(105, 2)));
        Assert.Equal(38, BinaryPrimitives.ReadUInt16LittleEndian(eight.AsSpan(105, 2)));

        // A full classification byte, not the five bits of LAS 1.2.
        Assert.Equal(200, six[Las14DataStart + 16]);
        Assert.Equal(200, eight[Las14DataStart + 16]);

        // Format 8 stores no near infrared from points.
        Assert.Equal(0, BinaryPrimitives.ReadUInt16LittleEndian(eight.AsSpan(Las14DataStart + 36, 2)));

        // The colour of format 8 defaults to white without a colour.
        using var plain = FakeDocument.WithCoordinateSystem(SampleWkt, new PclPoint(new PclVector3(1, 2, 3)));
        byte[] white = Las(plain, new PclLasOptions { Version = LasVersion.V14, PointFormat = 8 });
        Assert.Equal(65535, BinaryPrimitives.ReadUInt16LittleEndian(white.AsSpan(Las14DataStart + 30, 2)));
    }

    [Theory]
    [InlineData(LasVersion.V12, 6)]
    [InlineData(LasVersion.V12, 7)]
    [InlineData(LasVersion.V12, 8)]
    [InlineData(LasVersion.V14, 2)]
    public void Las_Rejects_A_Version_And_Format_That_Do_Not_Match(LasVersion version, int format)
    {
        using var doc = FakeDocument.Of(At(1, 2, 3));

        Assert.Throws<NotSupportedException>(() =>
            PclLasExporter.Export(doc, new MemoryStream(), null, new PclLasOptions { Version = version, PointFormat = format }));
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 2)]
    [InlineData(false, 255)]
    [InlineData(true, 255)]
    public void Las_Rejects_Unknown_Rounding_Before_Reading_Or_Writing(bool compressed, int code)
    {
        using var doc = new FakeDocument(() => throw new InvalidOperationException("Unexpected point read."), declaredCount: 1);
        using var output = new MemoryStream();
        var grid = new PclLasOptions { Rounding = (LasGridRounding)code };

        var error = Assert.Throws<NotSupportedException>(() => compressed
            ? PclLazExporter.Export(doc, output, null, grid)
            : PclLasExporter.Export(doc, output, null, grid));

        Assert.Contains("rounding", error.Message);
        Assert.Equal(0, output.Length);
    }

    [Fact]
    public void Las_Writes_The_Configured_Scale_And_Offset()
    {
        using var doc = FakeDocument.Of(new PclPoint(new PclVector3(11, 21, 31)));
        var las = new PclLasOptions { Scale = 1.0, Offset = new PclVector3(10, 20, 30) };
        byte[] bytes = Las(doc, las);

        Assert.Equal(1.0, BinaryPrimitives.ReadDoubleLittleEndian(bytes.AsSpan(131, 8)));
        Assert.Equal(10.0, BinaryPrimitives.ReadDoubleLittleEndian(bytes.AsSpan(155, 8)));
        Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(LasHeaderSize, 4)));
        Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(LasHeaderSize + 4, 4)));
        Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(LasHeaderSize + 8, 4)));
    }

    [Fact]
    public void Las_Rejects_An_Offset_The_Coordinates_Do_Not_Fit()
    {
        using var doc = FakeDocument.Of(new PclPoint(new PclVector3(0, 0, 0)));
        var las = new PclLasOptions { Offset = new PclVector3(1e15, 0, 0) };

        Assert.Throws<NotSupportedException>(() => PclLasExporter.Export(doc, new MemoryStream(), null, las));
    }

    [Theory]
    [InlineData(double.NaN, 0, 0)]
    [InlineData(0, double.PositiveInfinity, 0)]
    [InlineData(0, 0, double.NegativeInfinity)]
    public void Las_Rejects_A_Non_Finite_Offset_Before_Writing(double x, double y, double z)
    {
        // A non-finite offset would slip through the extent check and write a corrupt header, so it is rejected
        // when the options are built, before anything reaches the output.
        Assert.Throws<ArgumentOutOfRangeException>(() => new PclLasOptions { Offset = new PclVector3(x, y, z) });

        using var doc = FakeDocument.Of();
        using var output = new MemoryStream();
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PclLasExporter.Export(doc, output, null, new PclLasOptions { Offset = new PclVector3(x, y, z) }));
        Assert.Equal(0, output.Length);
    }

    // ---- JSON ------------------------------------------------------------------------------------------------

    [Fact]
    public void Json_Describes_The_Document_And_Lists_The_Requested_Sample_Points()
    {
        using var doc = FakeDocument.Of(Mixed);

        string json = Text(w => PclJsonExporter.Export(doc, w, indented: false, maxPoints: 2), out long written);
        using var parsed = JsonDocument.Parse(json);
        var root = parsed.RootElement;

        Assert.Equal(2, written);
        Assert.Equal("RecapScan", root.GetProperty("format").GetString());
        Assert.Equal(3, root.GetProperty("totalPointCount").GetInt64());
        Assert.Equal("1", root.GetProperty("scans")[0].GetProperty("id").GetString());
        Assert.False(root.TryGetProperty("coordinateSystem", out _));

        var samples = root.GetProperty("samplePoints");
        Assert.Equal(2, samples.GetArrayLength());
        Assert.Equal(1.0, samples[0].GetProperty("x").GetDouble());
        Assert.Equal(10, samples[0].GetProperty("r").GetInt32());
        Assert.False(samples[1].TryGetProperty("r", out _));
    }

    [Fact]
    public void Json_Writes_Only_The_File_Name_Never_The_Directory()
    {
        string path = Path.Combine(Path.GetTempPath(), "some-folder", "scan.rcs");
        using var doc = new FakeDocument(() => [], path);

        string json = Text(w => PclJsonExporter.Export(doc, w), out _);
        using var parsed = JsonDocument.Parse(json);

        Assert.Equal("scan.rcs", parsed.RootElement.GetProperty("fileName").GetString());
        Assert.DoesNotContain("some-folder", json);
    }

    [Fact]
    public void Json_Without_A_Limit_Has_No_Sample_Points()
    {
        using var doc = FakeDocument.Of(Mixed);

        using var none = JsonDocument.Parse(Text(w => PclJsonExporter.Export(doc, w), out long a));
        using var zero = JsonDocument.Parse(Text(w => PclJsonExporter.Export(doc, w, true, 0), out long b));

        Assert.Equal(0, a + b);
        Assert.False(none.RootElement.TryGetProperty("samplePoints", out _));
        Assert.False(zero.RootElement.TryGetProperty("samplePoints", out _));
    }

    [Fact]
    public void Json_Skips_Non_Finite_Sample_Points_And_Stays_Valid()
    {
        using var doc = FakeDocument.Of(At(double.NaN, 1, 1), At(1, 2, 3), At(double.PositiveInfinity, 0, 0));

        string json = Text(w => PclJsonExporter.Export(doc, w, true, 10, out _), out long written);
        using var parsed = JsonDocument.Parse(json);

        Assert.Equal(1, written);
        Assert.Equal(1, parsed.RootElement.GetProperty("samplePoints").GetArrayLength());
    }

    [Fact]
    public void Json_Reports_The_Number_Of_Skipped_Sample_Points()
    {
        using var doc = FakeDocument.Of(At(double.NaN, 1, 1), At(1, 2, 3));
        var sw = new StringWriter();

        long written = PclJsonExporter.Export(doc, sw, true, 10, out long skipped);

        Assert.Equal(1, written);
        Assert.Equal(1, skipped);
    }

    // ---- Text output is the same in every culture ---------------------------------------------------------------

    [Fact]
    public void Text_Exports_Do_Not_Depend_On_The_Current_Culture()
    {
        using var doc = FakeDocument.Of(Mixed);

        string All() => string.Join("|",
            Text(w => PclXyzExporter.Export(doc, w), out _),
            Text(w => PclPtsExporter.Export(doc, w), out _),
            Text(w => PclJsonExporter.Export(doc, w, false, 3), out _));

        string expected = ModelAndMathTests.WithCulture(CultureInfo.InvariantCulture, All);

        Assert.Contains("-4.5000", expected);
        Assert.Equal(expected, ModelAndMathTests.WithCulture(new CultureInfo("fr-FR"), All));
        Assert.Equal(expected, ModelAndMathTests.WithCulture(new CultureInfo("de-DE"), All));
    }

    [Fact]
    public void Exports_Are_Deterministic()
    {
        using var doc = FakeDocument.Of(Mixed);

        Assert.Equal(Text(w => PclXyzExporter.Export(doc, w), out _), Text(w => PclXyzExporter.Export(doc, w), out _));
        Assert.Equal(Text(w => PclPtsExporter.Export(doc, w), out _), Text(w => PclPtsExporter.Export(doc, w), out _));
        Assert.Equal(Text(w => PclJsonExporter.Export(doc, w, true, 3), out _), Text(w => PclJsonExporter.Export(doc, w, true, 3), out _));
        Assert.Equal(Las(doc), Las(doc));
    }
}
