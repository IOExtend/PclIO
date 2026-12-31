using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using PclIO.CommandLine;
using PclIO.Export;
using PclIO.Formats.E57;
using Xunit;

namespace PclIO.Tests;

public sealed class E57ExportTests
{
    private const string ProjectWkt = "LOCAL_CS[\"Site & works\",LOCAL_DATUM[\"Engineering\",10000],UNIT[\"metre\",1],"
        + "AXIS[\"Easting\",EAST],AXIS[\"Northing\",NORTH]]";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NativeCoordinateMetadataIsPreservedOnlyInProjectCoordinates(bool applyTransform)
    {
        using var temp = new TempDirectory();
        string path = temp.Write("source.e57", new E57Spec
        {
            RootXml = new XElement("coordinateMetadata", new XAttribute("type", "String"), ProjectWkt).ToString(),
            Points = [new(10, 20, 30, 32, 64, 128, 170)],
        }.Build());
        using var input = PclFile.Open(path);
        Assert.Equal(ProjectWkt, input.CoordinateSystem);

        using var info = new StringWriter();
        Assert.Equal(0, Program.Run(["info", path, "--json"], info, TextWriter.Null));
        using var json = JsonDocument.Parse(info.ToString());
        Assert.Equal(ProjectWkt, json.RootElement.GetProperty("coordinateSystem").GetString());

        string target = temp.PathOf("target.e57");
        string[] args = ["export", path, target];
        if (!applyTransform) args = [.. args, "--no-transform"];
        Assert.Equal(0, Program.Run(args, TextWriter.Null, TextWriter.Null));
        using var reopened = Assert.IsType<E57Document>(PclFile.Open(target));
        Assert.Equal(applyTransform ? ProjectWkt : null, reopened.CoordinateSystem);
        var root = XDocument.Parse(reopened.XmlContent).Root!;
        Assert.Equal(applyTransform ? ProjectWkt : null, root.Element(root.Name.Namespace + "coordinateMetadata")?.Value);
        Assert.Equal(Assert.Single(input.ReadAllPoints(new() { ApplyTransform = applyTransform })), Assert.Single(reopened.ReadAllPoints()));
        Assert.Equal(new PclVector3(10, 20, 30), Assert.Single(reopened.ReadAllPoints(new() { ApplyTransform = false })).Position);
    }

    [Fact]
    public void NativeCoordinateMetadataIsWrittenAsSplitCdataSections()
    {
        const string crs = "LOCAL_CS[\"Site & <works> ]]> end\",LOCAL_DATUM[\"Engineering\",10000],UNIT[\"metre\",1],"
            + "AXIS[\"Easting\",EAST],AXIS[\"Northing\",NORTH]]";
        string rootXml = "<coordinateMetadata type=\"String\"><![CDATA["
            + crs.Replace("]]>", "]]]]><![CDATA[>", StringComparison.Ordinal) + "]]></coordinateMetadata>";
        using var temp = new TempDirectory();
        using var input = PclFile.Open(temp.Write("source.e57", new E57Spec
        {
            RootXml = rootXml,
            Points = [new(1, 2, 3, 0, 0, 0, 0)],
        }.Build()));
        Assert.Equal(crs, input.CoordinateSystem);

        using var output = new MemoryStream();
        PclE57Exporter.Export(input, output);
        using var reopened = Assert.IsType<E57Document>(PclFile.Open(temp.Write("target.e57", output.ToArray())));
        Assert.Equal(crs, reopened.CoordinateSystem);
        var root = XDocument.Parse(reopened.XmlContent).Root!;
        var metadata = root.Element(root.Name.Namespace + "coordinateMetadata")!;
        Assert.Equal(2, metadata.Nodes().Count());
        Assert.All(metadata.Nodes(), node => Assert.IsType<XCData>(node));
        Assert.Equal(crs, metadata.Value);
        string xml = Encoding.UTF8.GetString(output.ToArray());
        Assert.DoesNotContain("&amp;", xml);
        Assert.DoesNotContain("&lt;", xml);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<coordinateMetadata type=\"String\">  </coordinateMetadata>")]
    [InlineData("<coordinateMetadata xmlns=\"urn:unrelated\" type=\"String\">ignored</coordinateMetadata>")]
    [InlineData("<coordinateMetadata type=\"Integer\">42</coordinateMetadata>")]
    [InlineData("<coordinateMetadata type=\"String\"><nested>ignored</nested></coordinateMetadata>")]
    public void AbsentOrNonStringCoordinateMetadataDoesNotDeclareACrs(string rootXml)
    {
        using var temp = new TempDirectory();
        using var input = PclFile.Open(temp.Write("source.e57", new E57Spec
        {
            RootXml = rootXml,
            ScanXml = "<coordinateMetadata type=\"String\">scan local extension</coordinateMetadata>",
            Points = [new(1, 2, 3, 0, 0, 0, 0)],
        }.Build()));
        Assert.Null(input.CoordinateSystem);
        using var output = new MemoryStream();
        Assert.Equal(1, PclE57Exporter.Export(input, output));
        using var reopened = Assert.IsType<E57Document>(PclFile.Open(temp.Write("output.e57", output.ToArray())));
        var root = XDocument.Parse(reopened.XmlContent).Root!;
        Assert.Null(root.Element(root.Name.Namespace + "coordinateMetadata"));
    }

    [Theory]
    [InlineData("las")]
    [InlineData("laz")]
    public void E57ToLas14DoesNotLabelRawScannerCoordinatesWithTheProjectCrs(string extension)
    {
        using var temp = new TempDirectory();
        string path = temp.Write("source.e57", new E57Spec
        {
            RootXml = new XElement("coordinateMetadata", new XAttribute("type", "String"), ProjectWkt).ToString(),
            Points = [new(10, 20, 30, 32, 64, 128, 170)],
        }.Build());
        string target = temp.PathOf("project." + extension);
        using var stderr = new StringWriter();
        int exit = Program.Run(["export", path, target, "--las14"], TextWriter.Null, stderr);
        Assert.True(exit == 0, stderr.ToString());
        using var projected = PclFile.Open(target);
        Assert.Equal(ProjectWkt, projected.CoordinateSystem);
        Assert.Equal(new PclVector3(11.5, 22.5, 33.5), Assert.Single(projected.ReadAllPoints()).Position);
        string raw = temp.PathOf("raw." + extension);
        stderr.GetStringBuilder().Clear();
        Assert.Equal(Program.ExitFormatError, Program.Run(["export", path, raw, "--las14", "--no-transform"], TextWriter.Null, stderr));
        Assert.Contains("WKT", stderr.ToString());
        Assert.False(File.Exists(raw));
    }

    [Theory]
    [InlineData("LOCAL_CS[\"Feet\",LOCAL_DATUM[\"Engineering\",10000],UNIT[\"foot\",0.3048],AXIS[\"X\",EAST],AXIS[\"Y\",NORTH]]")]
    [InlineData("GEOGCS[\"WGS 84\",DATUM[\"WGS_1984\",SPHEROID[\"WGS 84\",6378137,298.257223563]],PRIMEM[\"Greenwich\",0],UNIT[\"degree\",0.0174532925199433]]")]
    [InlineData("COMPD_CS[\"Compound\"," + ProjectWkt + ",VERT_CS[\"Feet height\",VERT_DATUM[\"Height\",2005],UNIT[\"foot\",0.3048],AXIS[\"Height\",UP]]]")]
    public void E57ToLas14RejectsIncompatibleCrsUnitsWithoutRelabellingCoordinates(string wkt)
    {
        using var temp = new TempDirectory();
        using var input = PclFile.Open(temp.Write("source.e57", new E57Spec
        {
            RootXml = new XElement("coordinateMetadata", new XAttribute("type", "String"), wkt).ToString(),
            Points = [new(1, 2, 3, 0, 0, 0, 0)],
        }.Build()));
        using var native = new MemoryStream();
        PclE57Exporter.Export(input, native);
        using var reopened = PclFile.Open(temp.Write("native.e57", native.ToArray()));
        Assert.Equal(wkt, reopened.CoordinateSystem);
        using var las = new MemoryStream();
        Assert.Throws<NotSupportedException>(() => PclLasExporter.Export(input, las, null, new PclLasOptions
        {
            Version = LasVersion.V14,
            PointFormat = 7,
        }));
        Assert.Equal(0, las.Length);
    }

    [Theory]
    [InlineData("las", "LOCAL_CS[\"Baseline\",LOCAL_DATUM[\"Engineering\",10000],UNIT[\"metre\",1],AXIS[\"X\",EAST]]")]
    [InlineData("laz", "LOCAL_CS[\"Baseline\",LOCAL_DATUM[\"Engineering\",10000],UNIT[\"metre\",1],AXIS[\"X\",EAST]]")]
    [InlineData("las", "LOCAL_CS[\"Engineering\",LOCAL_DATUM[\"Engineering\",10000],UNIT[\"metre\",1],"
        + "AXIS[\"X\",EAST],AXIS[\"Y\",NORTH],AXIS[\"Z\",UP],AXIS[\"W\",EAST]]")]
    [InlineData("laz", "LOCAL_CS[\"Engineering\",LOCAL_DATUM[\"Engineering\",10000],UNIT[\"metre\",1],"
        + "AXIS[\"X\",EAST],AXIS[\"Y\",NORTH],AXIS[\"Z\",UP],AXIS[\"W\",EAST]]")]
    [InlineData("las", "COMPD_CS[\"Local XYZ plus height\",LOCAL_CS[\"Local\",LOCAL_DATUM[\"Engineering\",10000],"
        + "UNIT[\"metre\",1],AXIS[\"X\",EAST],AXIS[\"Y\",NORTH],AXIS[\"Z\",UP]],"
        + "VERT_CS[\"Height\",VERT_DATUM[\"Height\",2005],UNIT[\"metre\",1],AXIS[\"Height\",UP]]]")]
    public void E57ToLas14RejectsLocalCrsWithoutTwoOrThreeAxes(string extension, string wkt)
    {
        using var temp = new TempDirectory();
        using var input = PclFile.Open(temp.Write("source.e57", new E57Spec
        {
            RootXml = new XElement("coordinateMetadata", new XAttribute("type", "String"), wkt).ToString(),
            Points = [new(1, 2, 3, 0, 0, 0, 0)],
        }.Build()));
        string target = temp.PathOf("target." + extension);
        using var stderr = new StringWriter();
        Assert.Equal(Program.ExitFormatError, Program.Run(["export", temp.PathOf("source.e57"), target, "--las14"],
            TextWriter.Null, stderr));
        Assert.Contains("WKT", stderr.ToString());
        Assert.False(File.Exists(target));

        using var native = new MemoryStream();
        PclE57Exporter.Export(input, native);
        using var reopened = PclFile.Open(temp.Write("native.e57", native.ToArray()));
        Assert.Equal(wkt, reopened.CoordinateSystem);
    }

    [Theory]
    [InlineData("las")]
    [InlineData("laz")]
    public void E57ToLas14AcceptsThreeAxisMetreLocalCrs(string extension)
    {
        const string wkt = "LOCAL_CS[\"Engineering\",LOCAL_DATUM[\"Engineering\",10000],UNIT[\"metre\",1],"
            + "AXIS[\"X\",EAST],AXIS[\"Y\",NORTH],AXIS[\"Z\",UP]]";
        using var temp = new TempDirectory();
        string source = temp.Write("source.e57", new E57Spec
        {
            RootXml = new XElement("coordinateMetadata", new XAttribute("type", "String"), wkt).ToString(),
            Points = [new(1, 2, 3, 0, 0, 0, 0)],
        }.Build());
        string target = temp.PathOf("target." + extension);
        using var stderr = new StringWriter();
        int exit = Program.Run(["export", source, target, "--las14"], TextWriter.Null, stderr);
        Assert.True(exit == 0, stderr.ToString());
        using var projected = PclFile.Open(target);
        Assert.Equal(wkt, projected.CoordinateSystem);
        Assert.Single(projected.ReadAllPoints());
    }

    [Theory]
    [InlineData("las", "PROJCS[\"WGS 84 / UTM zone 32N\",GEOGCS[\"WGS 84\",DATUM[\"WGS_1984\",SPHEROID[\"WGS 84\",6378137,298.257223563]],PRIMEM[\"Greenwich\",0],UNIT[\"degree\",0.0174532925199433]],PROJECTION[\"Transverse_Mercator\"],PARAMETER[\"central_meridian\",9],PARAMETER[\"scale_factor\",0.9996],PARAMETER[\"false_easting\",500000],PARAMETER[\"false_northing\",0],UNIT[\"metre\",1],AXIS[\"Easting\",EAST],AXIS[\"Northing\",UP]]")]
    [InlineData("laz", "PROJCS[\"WGS 84 / UTM zone 32N\",GEOGCS[\"WGS 84\",DATUM[\"WGS_1984\",SPHEROID[\"WGS 84\",6378137,298.257223563]],PRIMEM[\"Greenwich\",0],UNIT[\"degree\",0.0174532925199433]],PROJECTION[\"Transverse_Mercator\"],PARAMETER[\"central_meridian\",9],PARAMETER[\"scale_factor\",0.9996],PARAMETER[\"false_easting\",500000],PARAMETER[\"false_northing\",0],UNIT[\"metre\",1],AXIS[\"Easting\",UP],AXIS[\"Northing\",NORTH]]")]
    [InlineData("laz", "PROJCS[\"WGS 84 / UTM zone 32N\",GEOGCS[\"WGS 84\",DATUM[\"WGS_1984\",SPHEROID[\"WGS 84\",6378137,298.257223563]],PRIMEM[\"Greenwich\",0],UNIT[\"degree\",0.0174532925199433]],PROJECTION[\"Transverse_Mercator\"],PARAMETER[\"central_meridian\",9],PARAMETER[\"scale_factor\",0.9996],PARAMETER[\"false_easting\",500000],PARAMETER[\"false_northing\",0],UNIT[\"metre\",1],AXIS[\"Easting\",NORTH],AXIS[\"Northing\",SOUTH]]")]
    [InlineData("laz", "PROJCS[\"WGS 84 / UTM zone 32N\",GEOGCS[\"WGS 84\",DATUM[\"WGS_1984\",SPHEROID[\"WGS 84\",6378137,298.257223563]],PRIMEM[\"Greenwich\",0],UNIT[\"degree\",0.0174532925199433]],PROJECTION[\"Transverse_Mercator\"],PARAMETER[\"central_meridian\",9],PARAMETER[\"scale_factor\",0.9996],PARAMETER[\"false_easting\",500000],PARAMETER[\"false_northing\",0],UNIT[\"metre\",1],AXIS[\"Easting\",NORTH],AXIS[\"Northing\",NORTH]]")]
    [InlineData("las", "PROJCS[\"WGS 84 / UTM zone 32N\",GEOGCS[\"WGS 84\",DATUM[\"WGS_1984\",SPHEROID[\"WGS 84\",6378137,298.257223563]],PRIMEM[\"Greenwich\",0],UNIT[\"degree\",0.0174532925199433]],PROJECTION[\"Transverse_Mercator\"],PARAMETER[\"central_meridian\",9],PARAMETER[\"scale_factor\",0.9996],PARAMETER[\"false_easting\",500000],PARAMETER[\"false_northing\",0],UNIT[\"metre\",1],AXIS[\"Easting\",NORTH],AXIS[\"Northing\",NORTH]]")]
    [InlineData("las", "LOCAL_CS[\"Stacked\",LOCAL_DATUM[\"Engineering\",10000],UNIT[\"metre\",1],AXIS[\"X\",UP],AXIS[\"Y\",UP],AXIS[\"Z\",UP]]")]
    [InlineData("laz", "LOCAL_CS[\"Opposed\",LOCAL_DATUM[\"Engineering\",10000],UNIT[\"metre\",1],AXIS[\"X\",EAST],AXIS[\"Y\",WEST]]")]
    [InlineData("las", "COMPD_CS[\"Opposed XY and height\",LOCAL_CS[\"Local\",LOCAL_DATUM[\"Engineering\",10000],"
        + "UNIT[\"metre\",1],AXIS[\"X\",NORTH],AXIS[\"Y\",SOUTH]],"
        + "VERT_CS[\"Height\",VERT_DATUM[\"Height\",2005],UNIT[\"metre\",1],AXIS[\"Height\",UP]]]")]
    public void E57ToLas14RejectsProjectedAndLocalAxesThatAreNotACartesianBasis(string extension, string wkt)
    {
        using var temp = new TempDirectory();
        string source = temp.Write("source.e57", new E57Spec
        {
            RootXml = new XElement("coordinateMetadata", new XAttribute("type", "String"), wkt).ToString(),
            Points = [new(1, 2, 3, 0, 0, 0, 0)],
        }.Build());
        string target = temp.PathOf("target." + extension);
        using var stderr = new StringWriter();
        Assert.Equal(Program.ExitFormatError, Program.Run(["export", source, target, "--las14"], TextWriter.Null, stderr));
        Assert.Contains("WKT", stderr.ToString());
        Assert.False(File.Exists(target));

        // The native E57 copy keeps the declared string.
        using var input = PclFile.Open(source);
        using var native = new MemoryStream();
        PclE57Exporter.Export(input, native);
        using var reopened = PclFile.Open(temp.Write("native.e57", native.ToArray()));
        Assert.Equal(wkt, reopened.CoordinateSystem);
    }

    [Theory]
    [InlineData("las", "PROJCS[\"WGS 84 / UTM zone 32N\",GEOGCS[\"WGS 84\",DATUM[\"WGS_1984\",SPHEROID[\"WGS 84\",6378137,298.257223563]],PRIMEM[\"Greenwich\",0],UNIT[\"degree\",0.0174532925199433]],PROJECTION[\"Transverse_Mercator\"],PARAMETER[\"central_meridian\",9],PARAMETER[\"scale_factor\",0.9996],PARAMETER[\"false_easting\",500000],PARAMETER[\"false_northing\",0],UNIT[\"metre\",1],AXIS[\"Easting\",EAST],AXIS[\"Northing\",NORTH]]")]
    [InlineData("laz", "PROJCS[\"WGS 84 / UTM zone 32N\",GEOGCS[\"WGS 84\",DATUM[\"WGS_1984\",SPHEROID[\"WGS 84\",6378137,298.257223563]],PRIMEM[\"Greenwich\",0],UNIT[\"degree\",0.0174532925199433]],PROJECTION[\"Transverse_Mercator\"],PARAMETER[\"central_meridian\",9],PARAMETER[\"scale_factor\",0.9996],PARAMETER[\"false_easting\",500000],PARAMETER[\"false_northing\",0],UNIT[\"metre\",1],AXIS[\"Easting\",EAST],AXIS[\"Northing\",NORTH]]")]
    [InlineData("las", "PROJCS[\"WGS 84 / UPS North\",GEOGCS[\"WGS 84\",DATUM[\"WGS_1984\",SPHEROID[\"WGS 84\",6378137,298.257223563]],PRIMEM[\"Greenwich\",0],UNIT[\"degree\",0.0174532925199433]],PROJECTION[\"Polar_Stereographic\"],PARAMETER[\"latitude_of_origin\",90],PARAMETER[\"central_meridian\",0],PARAMETER[\"scale_factor\",0.994],PARAMETER[\"false_easting\",2000000],PARAMETER[\"false_northing\",2000000],UNIT[\"metre\",1],AXIS[\"Easting\",SOUTH],AXIS[\"Northing\",SOUTH]]")]
    [InlineData("laz", "PROJCS[\"WGS 84 / UPS North\",GEOGCS[\"WGS 84\",DATUM[\"WGS_1984\",SPHEROID[\"WGS 84\",6378137,298.257223563]],PRIMEM[\"Greenwich\",0],UNIT[\"degree\",0.0174532925199433]],PROJECTION[\"Polar_Stereographic\"],PARAMETER[\"latitude_of_origin\",90],PARAMETER[\"central_meridian\",0],PARAMETER[\"scale_factor\",0.994],PARAMETER[\"false_easting\",2000000],PARAMETER[\"false_northing\",2000000],UNIT[\"metre\",1],AXIS[\"Easting\",SOUTH],AXIS[\"Northing\",SOUTH]]")]
    [InlineData("las", "LOCAL_CS[\"Local\",LOCAL_DATUM[\"Engineering\",10000],UNIT[\"metre\",1],AXIS[\"X\",EAST],AXIS[\"Y\",NORTH],AXIS[\"Z\",UP]]")]
    public void E57ToLas14KeepsHorizontalProjectedAndDistinctLocalAxes(string extension, string wkt)
    {
        using var temp = new TempDirectory();
        string source = temp.Write("source.e57", new E57Spec
        {
            RootXml = new XElement("coordinateMetadata", new XAttribute("type", "String"), wkt).ToString(),
            Points = [new(1, 2, 3, 0, 0, 0, 0)],
        }.Build());
        string target = temp.PathOf("target." + extension);
        using var stderr = new StringWriter();
        int exit = Program.Run(["export", source, target, "--las14"], TextWriter.Null, stderr);
        Assert.True(exit == 0, stderr.ToString());
        using var projected = PclFile.Open(target);
        Assert.Equal(wkt, projected.CoordinateSystem);
    }

    // Only a pole-centred projection repeats an axis direction: both axes then point away from that pole.
    [Theory]
    [InlineData("Transverse_Mercator", "latitude_of_origin", 0, "EAST", "EAST", false)]
    [InlineData("Transverse_Mercator", "latitude_of_origin", 0, "SOUTH", "SOUTH", false)]
    [InlineData("Transverse_Mercator", "latitude_of_origin", 90, "SOUTH", "SOUTH", false)]
    [InlineData("Polar_Stereographic", "latitude_of_origin", 90, "SOUTH", "SOUTH", true)]
    [InlineData("Polar_Stereographic", "latitude_of_origin", 70, "SOUTH", "SOUTH", true)]
    [InlineData("Polar_Stereographic", "latitude_of_origin", -71, "NORTH", "NORTH", true)]
    [InlineData("Polar_Stereographic", "latitude_of_origin", 90, "NORTH", "NORTH", false)]
    [InlineData("Polar_Stereographic", "latitude_of_origin", -90, "SOUTH", "SOUTH", false)]
    [InlineData("Polar_Stereographic", "latitude_of_origin", 90, "EAST", "EAST", false)]
    [InlineData("Polar_Stereographic", "latitude_of_origin", 90, "NORTH", "SOUTH", false)]
    [InlineData("Polar_Stereographic", "false_easting", 90, "SOUTH", "SOUTH", false)]
    [InlineData("Stereographic_North_Pole", "standard_parallel_1", 70, "SOUTH", "SOUTH", true)]
    [InlineData("Stereographic_South_Pole", "standard_parallel_1", -71, "NORTH", "NORTH", true)]
    [InlineData("Lambert_Azimuthal_Equal_Area", "latitude_of_center", 90, "SOUTH", "SOUTH", true)]
    [InlineData("Lambert_Azimuthal_Equal_Area", "Latitude_Of_Origin", -90, "NORTH", "NORTH", true)]
    [InlineData("Lambert_Azimuthal_Equal_Area", "latitude_of_center", 52, "SOUTH", "SOUTH", false)]
    [InlineData("Lambert_Azimuthal_Equal_Area", "latitude_of_center", 100, "SOUTH", "SOUTH", true, 0.015707963267949)]
    [InlineData("Azimuthal_Equidistant", "latitude_of_center", -90, "NORTH", "NORTH", true)]
    [InlineData("Azimuthal_Equidistant", "latitude_of_center", 0, "NORTH", "NORTH", false)]
    public void MetreProjectedCrsRepeatsAnAxisDirectionOnlyAroundAPole(string projection, string parameter,
        double latitude, string first, string second, bool accepted, double radiansPerUnit = 0.0174532925199433)
    {
        string wkt = FormattableString.Invariant($"""
            PROJCS["Grid",GEOGCS["WGS 84",DATUM["WGS_1984",SPHEROID["WGS 84",6378137,298.257223563]],PRIMEM["Greenwich",0],UNIT["angle",{radiansPerUnit}]],
            PROJECTION["{projection}"],PARAMETER["{parameter}",{latitude}],UNIT["metre",1],AXIS["X",{first}],AXIS["Y",{second}]]
            """);
        Assert.Equal(accepted, LasWkt1.IsMetreCartesianCoordinateSystem(wkt));
    }

    [Fact]
    public void E57ExportDoesNotInferACrsFromAnotherFormat()
    {
        using var input = FakeDocument.WithCoordinateSystem("EPSG:32632", new PclPoint(new(1, 2, 3)));
        using var output = new MemoryStream();
        PclE57Exporter.Export(input, output);
        using var temp = new TempDirectory();
        using var reopened = PclFile.Open(temp.Write("target.e57", output.ToArray()));
        Assert.Null(reopened.CoordinateSystem);
    }

    [Fact]
    public void RoundTripPreservesMixedChannelsAcrossPacketBoundaries()
    {
        PclPoint[] points = Enumerable.Range(0, 2053).Select(i => new PclPoint(
            new PclVector3(i + 1.23456789012345, -i - 0.000000123456, i * 2),
            i % 3 != 0 ? new PclColor((byte)i, 10, 255) : null,
            i % 5 != 0 ? i - 12.125f : null)).ToArray();
        using var doc = FakeDocument.Of([.. points, new PclPoint(new(double.NaN, 0, 0))]);
        using var first = new MemoryStream();
        using var second = new MemoryStream();
        Assert.Equal(points.Length, PclE57Exporter.Export(doc, first, null, out long skipped));
        Assert.Equal(1, skipped);
        Assert.Equal(points.Length, PclE57Exporter.Export(doc, second));
        byte[] bytes = first.ToArray();
        Assert.Equal(bytes, second.ToArray());
        Assert.Equal(0, bytes.Length % 1024);

        using var temp = new TempDirectory();
        using var actual = PclFile.Open(temp.Write("output.e57", bytes));
        var scan = Assert.IsType<E57Scan>(Assert.Single(actual.Scans));
        Assert.Equal(points.Length, scan.PointCount);
        Assert.Equal(points[0].X, scan.Bounds.Min.X);
        Assert.Equal(points[^1].X, scan.Bounds.Max.X);
        Assert.Equal(points, scan.ReadPoints().Select(p => p with { Index = 0 }).ToArray());

        int data = (int)BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(64));
        int index = (int)BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(72));
        Assert.True(index > data);
        Assert.Equal(0, bytes[index]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CliCropUsesSelectedCoordinatesAndRetainsNativePoseWhenEnabled(bool transform)
    {
        using var temp = new TempDirectory();
        string source = temp.Write("source.e57", new E57Spec
        {
            Points = [new(10, 20, 30, 32, 64, 128, 170), new(40, 50, 60, 0, 0, 0, 0)]
        }.Build());
        string output = temp.PathOf("target.e57");
        string bounds = transform ? "11,22,33,12,23,34" : "9,19,29,11,21,31";
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        string[] args = ["export", source, output, "--bounds", bounds];
        if (!transform) args = [.. args, "--no-transform"];
        Assert.Equal(0, Program.Run(args, stdout, stderr));

        using var actual = PclFile.Open(output);
        PclPoint p = Assert.Single(actual.ReadAllPoints());
        Assert.Equal(transform ? new(11.5, 22.5, 33.5) : new PclVector3(10, 20, 30), p.Position);
        Assert.Equal(new PclVector3(10, 20, 30),
            Assert.Single(actual.ReadAllPoints(new() { ApplyTransform = false })).Position);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FiltersCustomScansBeforeApplyingTheLimit(bool crop)
    {
        using var doc = FakeDocument.Of(
            new PclPoint(new(0, 0, 0), Classification: 2),
            new PclPoint(new(10, 0, 0), Classification: 1),
            new PclPoint(new(10, 0, 0), Classification: 2, Index: 42));
        var options = new PclReadOptions
        {
            Bounds = crop ? new PclBounds(new(10, 0, 0), new(10, 0, 0)) : null,
            Classification = 2,
            MaxPoints = crop ? 1 : null
        };
        using var output = new MemoryStream();
        PclE57Exporter.Export(doc, output, options, out long skipped);
        Assert.Equal(0, skipped);
        using var temp = new TempDirectory();
        using var actual = PclFile.Open(temp.Write("filtered.e57", output.ToArray()));
        Assert.Equal(doc.ReadAllPoints(options).Select(p => p.X), actual.ReadAllPoints().Select(p => p.X));
    }

    [Fact]
    public void CliRejectsOverflowingQuaternionNormBeforeExport()
    {
        using var temp = new TempDirectory();
        string source = temp.Write("source.e57", new E57Spec
        {
            PoseXml = E57Spec.DefaultPose.Replace(">1</w>", ">1e200</w>")
        }.Build());
        string output = temp.PathOf("target.e57");
        using var stderr = new StringWriter();
        Assert.Equal(3, Program.Run(["export", source, output], TextWriter.Null, stderr));
        Assert.Contains("quaternion", stderr.ToString());
        Assert.False(File.Exists(output));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SkipsOverflowingPlacedPositionOnlyWhenApplyingPose(bool transform)
    {
        using var temp = new TempDirectory();
        byte[] x = new byte[8];
        BinaryPrimitives.WriteDoubleLittleEndian(x, 1e308);
        using var doc = PclFile.Open(temp.Write("source.e57", new E57Spec
        {
            PoseXml = E57Spec.DefaultPose.Replace(">1.5</x>", ">1e308</x>"),
            PrototypeXml = E57Spec.DefaultPrototype.Replace("precision=\"single\"", "precision=\"double\""),
            RecordCount = 1,
            RawPackets = E57Spec.DataPacket([x, new byte[8], new byte[8], [0], [0], [0], [0]])
        }.Build()));
        using var output = new MemoryStream();
        var options = new PclReadOptions { ApplyTransform = transform };
        Assert.Equal(transform ? 0 : 1, PclE57Exporter.Export(doc, output, options, out long skipped));
        Assert.Equal(transform ? 1 : 0, skipped);
        using var actual = PclFile.Open(temp.Write("target.e57", output.ToArray()));
        if (transform) Assert.Empty(actual.ReadAllPoints());
        else Assert.Equal(1e308, Assert.Single(actual.ReadAllPoints()).X);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SkipsOverflowFromNormalizingTheSavedRotationOnlyWhenApplyingPose(bool transform)
    {
        using var temp = new TempDirectory();
        using var doc = PclFile.Open(temp.Write("source.e57", PoseSource(RotatedPose("1", "1", "0"), -double.MaxValue)));
        Assert.True(double.IsFinite(Assert.Single(doc.ReadAllPoints()).X));
        using var output = new MemoryStream();
        var options = new PclReadOptions { ApplyTransform = transform };
        long written = PclE57Exporter.Export(doc, output, options, out long skipped);
        using var actual = PclFile.Open(temp.Write("target.e57", output.ToArray()));
        if (transform) Assert.Empty(actual.ReadAllPoints());
        else Assert.Equal(new PclVector3(0, -double.MaxValue, 0), Assert.Single(actual.ReadAllPoints()).Position);
        Assert.Equal(transform ? 0 : 1, written);
        Assert.Equal(transform ? 1 : 0, skipped);
    }

    [Theory]
    [InlineData("0", -10)]
    [InlineData("1.725673441581533e308", -1e308)]
    public void RotatedPoseGivesTheSamePlacementAtTheCropBoundary(string translationX, double y)
    {
        using var temp = new TempDirectory();
        using var doc = PclFile.Open(temp.Write("source.e57", PoseSource(
            RotatedPose("0.999350591692255", "0.036033246930303", translationX), y)));
        PclVector3 placed = Assert.Single(doc.ReadAllPoints()).Position;
        Assert.True(double.IsFinite(placed.X));
        var crop = new PclReadOptions { Bounds = new PclBounds(placed, placed) };
        using var output = new MemoryStream();
        Assert.Equal(1, PclE57Exporter.Export(doc, output, crop, out long skipped));
        Assert.Equal(0, skipped);
        using var actual = PclFile.Open(temp.Write("target.e57", output.ToArray()));
        Assert.Equal(placed, Assert.Single(actual.ReadAllPoints(crop)).Position);
    }

    [Theory]
    [InlineData(0.999350591692255, 0.036033246930303, 0.999350591692255, 0.036033246930303)]
    [InlineData(3.0, 4.0, 0.6, 0.8)]
    public void KeepsNearUnitRotationComponentsAndNormalizesOthers(double w, double z, double savedW, double savedZ)
    {
        using var temp = new TempDirectory();
        using var doc = PclFile.Open(temp.Write("source.e57", PoseSource(RotatedPose(
            w.ToString("R", CultureInfo.InvariantCulture), z.ToString("R", CultureInfo.InvariantCulture), "0"), -10)));
        using var output = new MemoryStream();
        PclE57Exporter.Export(doc, output);
        using var actual = PclFile.Open(temp.Write("target.e57", output.ToArray()));
        E57RigidPose pose = Assert.IsType<E57Scan>(Assert.Single(actual.Scans)).Pose!.Value;
        Assert.Equal((savedW, 0.0, 0.0, savedZ), (pose.W, pose.X, pose.Y, pose.Z));
    }

    [Theory]
    [InlineData(@"A\u0001B", 3)]
    [InlineData(@"A\rB", 0)]
    public void CliValidatesXmlScanNamesAndPreservesCarriageReturns(string jsonName, int exitCode)
    {
        using var temp = new TempDirectory();
        string manifest = $$"""{ "DataObjects": [ { "HashId": "h1", "Locations": [ { "HashId": "{{jsonName}}" } ] } ] }""";
        temp.Write("h1.bin", SyntheticFixtures.CreateSyntheticPinPointBin([(1, 2, 3)]));
        string source = temp.WriteText("project.smf", manifest);
        string output = temp.PathOf("target.e57");
        using var stderr = new StringWriter();
        Assert.Equal(exitCode, Program.Run(["export", source, output], TextWriter.Null, stderr));
        if (exitCode != 0)
        {
            Assert.Contains("XML", stderr.ToString());
            Assert.False(File.Exists(output));
            return;
        }
        using var actual = PclFile.Open(output);
        Assert.Equal("A\rB", Assert.Single(actual.Scans).Name);
        Assert.Single(actual.ReadAllPoints());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void WritesValidityStreamsOnlyForPartiallyMissingChannels(bool missingColor, bool missingIntensity)
    {
        PclPoint[] source = [new(new(1, 2, 3), new PclColor(2, 4, 6), 2),
            new(new(4, 5, 6), missingColor ? null : new PclColor(9, 8, 7), missingIntensity ? null : 10f)];
        using var doc = FakeDocument.Of(source);
        using var output = new MemoryStream();
        Assert.Equal(2, PclE57Exporter.Export(doc, output));
        var bytes = output.ToArray();
        int dataOffset = (int)BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(64));
        int fields = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(dataOffset + 4));
        Assert.Equal(7 + (missingColor ? 1 : 0) + (missingIntensity ? 1 : 0), fields);
        using var temp = new TempDirectory();
        using var actual = PclFile.Open(temp.Write("validity.e57", bytes));
        Assert.Equal(source, actual.ReadAllPoints().Select(p => p with { Index = 0 }).ToArray());
    }

    [Fact]
    public void AZeroLimitWritesAnEmptyScan()
    {
        using var doc = FakeDocument.Of(new PclPoint(new(1, 2, 3)));
        using var output = new MemoryStream();
        Assert.Equal(0, PclE57Exporter.Export(doc, output, new() { MaxPoints = 0 }));
        using var temp = new TempDirectory();
        using var actual = PclFile.Open(temp.Write("empty.e57", output.ToArray()));
        Assert.Equal(0, Assert.Single(actual.Scans).PointCount);
        Assert.Empty(actual.ReadAllPoints());
    }

    [Fact]
    public void PointLimitSpansScansAndPreservesEmptySections()
    {
        using var doc = new MultiScanDocument();
        using var output = new MemoryStream();
        Assert.Equal(3, PclE57Exporter.Export(doc, output, new() { MaxPoints = 3 }, out long skipped));
        Assert.Equal(0, skipped);

        using var temp = new TempDirectory();
        using var actual = PclFile.Open(temp.Write("scans.e57", output.ToArray()));
        Assert.Equal(new[] { "first", "empty", "partial", "last" }, actual.Scans.Select(s => s.Name));
        Assert.Equal(new long[] { 2, 0, 1, 0 }, actual.Scans.Select(s => s.PointCount));
        Assert.Equal(doc.ReadAllPoints().Take(3).Select(p => p.Position), actual.ReadAllPoints().Select(p => p.Position));
    }

    private sealed class MultiScanDocument() : PclDocument("scans", 0)
    {
        public override PclFileKind Kind => PclFileKind.E57;
        public override IReadOnlyList<PclScan> Scans { get; } =
        [
            new NamedScan("first", 1, 2), new NamedScan("empty", 3, 0),
            new NamedScan("partial", 3, 2), new NamedScan("last", 5, 4)
        ];
    }

    private sealed class NamedScan(string name, int start, int count) : PclScan
    {
        public override string Id => name;
        public override string Name => name;
        public override long PointCount => count;
        public override IEnumerable<PclPoint> ReadPoints(PclReadOptions? options = null) =>
            Enumerable.Range(start, count).Select(i => new PclPoint(new(i, -i, i * 2)));
    }

    [Fact]
    public void ScaledByteIntensityRetainsExtremaAndMissingValues()
    {
        using var doc = FakeDocument.Of(new(new(1, 2, 3), Intensity: -100),
            new(new(2, 3, 4), Intensity: -7.5f), new(new(3, 4, 5), Intensity: 155),
            new(new(4, 5, 6)));
        using var bytes = new MemoryStream();
        Assert.Equal(4, PclE57Exporter.Export(doc, bytes, null, byteIntensity: true, out _));
        using var temp = new TempDirectory();
        using var actual = PclFile.Open(temp.Write("scaled.e57", bytes.ToArray()));
        var points = actual.ReadAllPoints().ToArray();
        Assert.Equal(-100f, points[0].Intensity);
        Assert.Equal(-8f, points[1].Intensity);
        Assert.Equal(155f, points[2].Intensity);
        Assert.Null(points[3].Intensity);
    }

    [Fact]
    public void RejectsChangedCoordinatesEvenWhenTheCountIsUnchanged()
    {
        int pass = 0;
        using var doc = new FakeDocument(() => [new PclPoint(new(++pass, 0, 0))]);
        using var output = new MemoryStream();
        Assert.Throws<InvalidOperationException>(() => PclE57Exporter.Export(doc, output));
    }

    [Fact]
    public void RejectsEscapedMetadataOverTheXmlLimitWithoutBufferingIt()
    {
        using var temp = new TempDirectory();
        // 7.2 million characters in the names, but each ampersand is written as five bytes.
        using var doc = OpenNamedLocations(temp, locations: 8, nameLength: 900_000);
        using var output = new MemoryStream();
        long before = GC.GetAllocatedBytesForCurrentThread();
        var ex = Assert.Throws<NotSupportedException>(() => PclE57Exporter.Export(doc, output));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Contains("XML size limit", ex.Message);
        Assert.Equal(0, output.Length);
        Assert.True(allocated < 8 * 1024 * 1024, $"Allocated {allocated} bytes before rejecting the metadata.");
    }

    [Fact]
    public void AcceptsXmlUpToTheLimitAndRejectsOneMoreEscapedCharacter()
    {
        const int limit = 32 * 1024 * 1024;
        // The XML grows by five bytes for each ampersand in the name, so a short name gives the fixed part.
        using var temp = new TempDirectory();
        long fixedBytes;
        using (var small = OpenNamedLocations(temp, 1, 1000))
        using (var output = new MemoryStream())
        {
            PclE57Exporter.Export(small, output);
            fixedBytes = XmlLength(output.GetBuffer()) - 5 * 1000;
        }

        int fits = (int)((limit - fixedBytes) / 5);
        using (var doc = OpenNamedLocations(temp, 1, fits))
        using (var output = new MemoryStream())
        {
            Assert.Equal(1, PclE57Exporter.Export(doc, output));
            Assert.InRange(XmlLength(output.GetBuffer()), limit - 4, limit);
        }

        using var tooLong = OpenNamedLocations(temp, 1, fits + 1);
        using var rejected = new MemoryStream();
        var ex = Assert.Throws<NotSupportedException>(() => PclE57Exporter.Export(tooLong, rejected));
        Assert.Contains("XML size limit", ex.Message);
    }

    private static string RotatedPose(string w, string z, string translationX) => $"""
        <pose type="Structure">
          <rotation type="Structure"><w type="Float">{w}</w><x type="Float">0</x><y type="Float">0</y><z type="Float">{z}</z></rotation>
          <translation type="Structure"><x type="Float">{translationX}</x><y type="Float">0</y><z type="Float">0</z></translation>
        </pose>
        """;

    // One double-precision point at (0, y, 0) in the local frame of the scan.
    private static byte[] PoseSource(string poseXml, double y)
    {
        byte[] bytes = new byte[8];
        BinaryPrimitives.WriteDoubleLittleEndian(bytes, y);
        return new E57Spec
        {
            PoseXml = poseXml,
            PrototypeXml = E57Spec.DefaultPrototype.Replace("precision=\"single\"", "precision=\"double\""),
            RecordCount = 1,
            RawPackets = E57Spec.DataPacket([new byte[8], bytes, new byte[8], [0], [0], [0], [0]])
        }.Build();
    }

    // A PinPoint project of one-point locations whose names have the given number of ampersands.
    private static PclDocument OpenNamedLocations(TempDirectory temp, int locations, int nameLength)
    {
        string location = $$"""{ "HashId": "{{new string('&', nameLength)}}" }""";
        string manifest = $$"""{ "DataObjects": [ { "HashId": "h1", "Locations": [ {{string.Join(',', Enumerable.Repeat(location, locations))}} ] } ] }""";
        temp.Write("h1.bin", SyntheticFixtures.CreateSyntheticPinPointBin([(1, 2, 3)]));
        return PclFile.Open(temp.WriteText("project.smf", manifest));
    }

    private static long XmlLength(byte[] file) => BinaryPrimitives.ReadInt64LittleEndian(file.AsSpan(32));
}
