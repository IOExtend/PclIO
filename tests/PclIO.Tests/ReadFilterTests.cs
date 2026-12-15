using PclIO.CommandLine;
using PclIO.Formats.Copc;
using PclIO.Formats.Ept;
using Xunit;

namespace PclIO.Tests;

public sealed class ReadFilterTests
{
    [Fact]
    public void Document_Filters_Before_Limit_When_Scan_Does_Not_Apply_Options()
    {
        using var doc = FakeDocument.Of(
            new PclPoint(new(0, 0, 0), Classification: 2),
            new PclPoint(new(10, 0, 0), Classification: 1),
            new PclPoint(new(10, 0, 0), Classification: 2, Index: 42));
        var options = new PclReadOptions
        {
            Bounds = new(new(10, 0, 0), new(10, 0, 0)),
            Classification = 2,
            MaxPoints = 1
        };

        var point = Assert.Single(doc.ReadAllPoints(options));
        Assert.Equal(10, point.X);
        Assert.Equal((byte)2, point.Classification);
        Assert.Equal(0UL, point.Index);
    }

    [Fact]
    public void Las_Crop_And_Class_Apply_Before_Limit()
    {
        using var dir = new TempDirectory();
        var path = dir.Write("filter.las", SyntheticFixtures.CreateSyntheticLas(
            [new(0, 0, 0, Classification: 2), new(10, 20, 30, Classification: 5),
             new(11, 21, 31, Classification: 2), new(12, 22, 32, Classification: 2)]));
        using var doc = PclFile.Open(path);
        var options = new PclReadOptions
        {
            Bounds = new(new(10, 20, 30), new(12, 22, 32)),
            Classification = 2,
            MaxPoints = 1
        };
        var point = Assert.Single(doc.Scans[0].ReadPoints(options));
        Assert.Equal(new PclVector3(11, 21, 31), point.Position);
        Assert.Equal(0UL, point.Index);
        var all = doc.ReadAllPoints(options with { MaxPoints = null }).ToArray();
        Assert.Equal(new ulong[] { 0, 1 }, all.Select(p => p.Index));
        Assert.Equal(12, all[1].X);
        Assert.Equal(4, doc.ReadAllPoints().Count());
        Assert.Empty(doc.ReadAllPoints(options with { MaxPoints = 0 }));
        Assert.Empty(doc.ReadAllPoints(options with { Bounds = PclBounds.Empty }));
    }

    [Fact]
    public void E57_Bounds_Follow_Rotated_Translated_Pose()
    {
        using var dir = new TempDirectory();
        var pose = E57Spec.DefaultPose.Replace(">1</w>", ">0.7071067811865476</w>")
            .Replace(">0</z></rotation>", ">0.7071067811865476</z></rotation>");
        var path = dir.Write("pose.e57", new E57Spec
        {
            PoseXml = pose,
            Points = [new(0, 0, 0, 1, 2, 3, 4), new(2, 0, 0, 5, 6, 7, 8)]
        }.Build());
        using var doc = PclFile.Open(path);
        var options = new PclReadOptions { Bounds = new(new(1.49, 4.49, 3.49), new(1.51, 4.51, 3.51)), MaxPoints = 1 };
        var point = Assert.Single(doc.ReadAllPoints(options));
        Assert.Equal(4.5, point.Y, 6);
        Assert.Empty(doc.ReadAllPoints(options with { ApplyTransform = false }));
        Assert.Single(doc.ReadAllPoints(options with { ApplyTransform = false, Bounds = new(new(2, 0, 0), new(2, 0, 0)) }));
        Assert.Empty(doc.ReadAllPoints(options with { Classification = 2 }));
    }

    [Fact]
    public void MultiScan_Crop_Respects_Global_Limit_And_Index()
    {
        using var dir = new TempDirectory();
        double[] matrix = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
        PtxSampleScan Scan(PtxSamplePoint[] points) =>
            new(points.Length, 1, new(0, 0, 0), new(1, 0, 0), new(0, 1, 0), new(0, 0, 1), matrix, points, 4);
        var path = dir.Write("multi.ptx", SyntheticFixtures.CreateSyntheticMultiScanPtx(
            [Scan([new(1, 1, 1), new(10, 10, 10)]), Scan([new(2, 2, 2), new(11, 11, 11), new(12, 12, 12)])]));
        using var doc = PclFile.Open(path);
        var points = doc.ReadAllPoints(new PclReadOptions { Bounds = new(new(10, 10, 10), new(12, 12, 12)), MaxPoints = 2 }).ToArray();
        Assert.Equal(new double[] { 10, 11 }, points.Select(p => p.X));
        Assert.Equal(new ulong[] { 0, 1 }, points.Select(p => p.Index));
    }

    [Fact]
    public void Rcp_Filters_After_Project_Transform_Not_Child_Scan_Transform()
    {
        using var dir = new TempDirectory();
        string path = dir.Write("site.rcp", SyntheticFixtures.CreateSyntheticRcpZip());
        dir.Write(Path.Combine("site Support", "scan1.rcs"), SyntheticFixtures.CreateSyntheticRcsWithPoints(
            [new(100, 200, 300, 128, 10, 20, 30), new(1000, 2000, 3000, 128, 10, 20, 30)], (0, 0, 0)));
        using var doc = PclFile.Open(path);
        var options = new PclReadOptions { Bounds = new(new(11.49, 22.49, 7.99), new(11.51, 22.51, 8.01)), MaxPoints = 1 };
        Assert.Equal(11.5, Assert.Single(doc.ReadAllPoints(options)).X, 6);
        Assert.Empty(doc.ReadAllPoints(options with { ApplyTransform = false }));
    }

    [Fact]
    public void Copc_Explicit_Node_Query_Also_Respects_Filters()
    {
        using var dir = new TempDirectory();
        using var doc = CopcDocument.Open(dir.Write("test.copc.laz", SyntheticFixtures.CreateSyntheticCopc(classification: 2)));
        var options = new PclReadOptions { Classification = 2, Bounds = new(new(9, 19, 29), new(11, 21, 31)), MaxPoints = 1 };
        Assert.Single(doc.ReadPoints(doc.Nodes[0], options));
        Assert.Empty(doc.ReadPoints(doc.Nodes[0], options with { Classification = 5 }));
        Assert.Empty(doc.ReadPoints(doc.Nodes[0], options with { Bounds = new(new(0, 0, 0), new(1, 1, 1)) }));
    }

    [Fact]
    public void Copc_Selects_Intersecting_Nodes_Without_Changing_Point_Filter_Or_Sampling_Phase()
    {
        using var dir = new TempDirectory();
        const int size = 26;
        var bytes = new byte[4 * size];
        int[] xs = [-10, 11, 10, 10];
        for (int i = 0; i < xs.Length; i++)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(i * size), xs[i]);
            bytes[i * size + 15] = 2;
            bytes[i * size + 12] = (byte)(i + 1);
        }
        var box = new PclBounds(new(10, 0, 0), new(10, 0, 0));
        var info = new CopcInfo(PclVector3.Zero, 20, 1, 0, 0, null, null);
        CopcVoxelKey[] keys = [new(1, 0, 1, 1), new(1, 1, 1, 1), new(2, 3, 2, 2), new(2, 2, 2, 2)];
        var nodes = keys.Select((key, i) => new CopcNode(key, key.GetBounds(info.Center, info.HalfSize),
            (ulong)(i * size), size, 1)).ToArray();
        var scan = new CopcScan("scan", "scan", xs.Length, new CopcVoxelKey(0, 0, 0, 0).GetBounds(info.Center, info.HalfSize),
            dir.Write("chunks.bin", bytes), 2, size, PclVector3.One, PclVector3.Zero, nodes, info);
        var filter = new PclReadOptions { Bounds = box, Classification = 2, MaxPoints = 1 };
        var expected = Assert.Single(scan.ReadPointsFromNodes(nodes, filter));

        Assert.Equal(nodes.Skip(1), scan.NodesForRead(filter));
        Assert.Equal(expected, Assert.Single(scan.ReadPoints(filter)));
        Assert.Equal(10, expected.X);
        Assert.Equal(0UL, expected.Index);

        var stepped = filter with { SubsampleStep = 2 };
        Assert.Equal(nodes, scan.NodesForRead(stepped));
        Assert.Equal(expected, Assert.Single(scan.ReadPoints(stepped)));
        Assert.NotEqual(expected, Assert.Single(scan.ReadPointsFromNodes(nodes.Skip(1), stepped)));
    }

    [Theory]
    [InlineData(-0.1, 0.2, 1e-20, 0.1)]
    [InlineData(0.3, 0.19999999999999993, 0.01, 0.0)]
    public void Copc_Exact_Crop_Retains_A_Point_At_A_Rounded_Voxel_Face(
        double centerX, double halfSize, double scaleX, double offsetX)
    {
        using var dir = new TempDirectory();
        byte[] file = SyntheticFixtures.CreateSyntheticCopc(x: 0.1, y: 0, z: 0, pointFormat: 7);
        const int infoOffset = 375 + 54;
        System.Buffers.Binary.BinaryPrimitives.WriteDoubleLittleEndian(file.AsSpan(131), scaleX);
        System.Buffers.Binary.BinaryPrimitives.WriteDoubleLittleEndian(file.AsSpan(155), offsetX);
        System.Buffers.Binary.BinaryPrimitives.WriteDoubleLittleEndian(file.AsSpan(infoOffset), centerX);
        System.Buffers.Binary.BinaryPrimitives.WriteDoubleLittleEndian(file.AsSpan(infoOffset + 24), halfSize);
        using var doc = CopcDocument.Open(dir.Write("edge.copc.laz", file));
        var point = Assert.Single(doc.ReadAllPoints());
        Assert.Equal(new PclVector3(0.1, 0, 0), point.Position);
        Assert.False(doc.Nodes[0].Bounds.Contains(point.Position));

        var crop = new PclReadOptions { Bounds = new(point.Position, point.Position) };
        Assert.Equal(point, Assert.Single(doc.ReadAllPoints(crop)));
        Assert.Empty(doc.ReadAllPoints(crop with { Bounds = new(new(0.101, 0, 0), new(0.101, 0, 0)) }));
    }

    [Fact]
    public void Ept_Binary_SmallRead_DoesNotAllocateAWholeTile()
    {
        const int count = 100_001;
        using var dir = new TempDirectory();
        var source = Enumerable.Range(0, count).Select(i =>
            new EptSamplePoint(i, 0, 0, Classification: (byte)(i % 3))).ToArray();
        var (manifest, hierarchy, data, extension) = SyntheticFixtures.CreateSyntheticEpt(source);
        string path = dir.WriteText("ept.json", manifest);
        dir.WriteText("ept-hierarchy/0-0-0-0.json", hierarchy);
        dir.Write($"ept-data/0-0-0-0.{extension}", data);
        using var doc = EptDocument.Open(path);

        var limit = new PclReadOptions { MaxPoints = 1 };
        _ = doc.ReadAllPoints(limit).Single();
        long before = GC.GetAllocatedBytesForCurrentThread();
        var first = doc.ReadAllPoints(limit).Single();
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 512 * 1024);
        Assert.Equal(0, first.X);

        var crop = new PclReadOptions
        {
            Bounds = new(new(3_000, 0, 0), new(6_500, 0, 0)),
            Classification = 2,
            SubsampleStep = 7,
        };
        var expected = source.Where((_, i) => i % crop.SubsampleStep == 0)
            .Where(p => crop.Bounds.GetValueOrDefault().Contains(new(p.X, p.Y, p.Z)) && p.Classification == 2).ToArray();
        var actual = doc.ReadAllPoints(crop).ToArray();
        Assert.Equal(expected.Select(p => p.X), actual.Select(p => p.X));
        Assert.Equal(Enumerable.Range(0, actual.Length).Select(i => (ulong)i), actual.Select(p => p.Index));
    }

    [Fact]
    public void Ept_Explicit_Node_Query_Filters_Before_Limit()
    {
        using var dir = new TempDirectory();
        var (manifest, hierarchy, data, extension) = SyntheticFixtures.CreateSyntheticEpt(
            [new(10, 10, 10, Classification: 1), new(20, 20, 20, Classification: 2)], dataType: "binary");
        string path = dir.WriteText("ept.json", manifest);
        dir.WriteText("ept-hierarchy/0-0-0-0.json", hierarchy);
        dir.Write($"ept-data/0-0-0-0.{extension}", data);
        using var doc = EptDocument.Open(path);
        var options = new PclReadOptions { Classification = 2, MaxPoints = 1 };
        Assert.Equal(20, Assert.Single(doc.ReadPoints(doc.Nodes[0], options)).X, 6);
    }

    [Fact]
    public void Cli_Crop_Before_Limit_And_Reject_Invalid_Bounds()
    {
        using var dir = new TempDirectory();
        var path = dir.Write("filter.las", SyntheticFixtures.CreateSyntheticLas(
            [new(0, 0, 0, Classification: 2), new(10, 20, 30, Classification: 2)]));
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        int exit = Program.Run(["points", path, "--bounds", "10,20,30,10,20,30", "--class", "2", "--limit", "1", "--format", "json"], stdout, stderr);
        Assert.Equal(Program.ExitOk, exit);
        using var point = System.Text.Json.JsonDocument.Parse(stdout.ToString());
        Assert.Equal(10, point.RootElement.GetProperty("x").GetDouble());
        Assert.NotEqual(Program.ExitOk, Program.Run(["points", path, "--bounds", "10,0,0,0,0,0"], new StringWriter(), new StringWriter()));
        string output = Path.Combine(Path.GetDirectoryName(path)!, "cropped.las");
        Assert.Equal(Program.ExitOk, Program.Run(["export", path, output, "--bounds", "10,20,30,10,20,30", "--class", "2", "--limit", "1"], new StringWriter(), new StringWriter()));
        using var exported = PclFile.Open(output);
        Assert.Equal(10, Assert.Single(exported.ReadAllPoints()).X);
        Assert.NotEqual(Program.ExitOk, Program.Run(["export", path, output + ".json", "--class", "2"], new StringWriter(), new StringWriter()));
    }
}
