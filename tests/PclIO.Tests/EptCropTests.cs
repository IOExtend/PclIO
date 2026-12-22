using PclIO.Formats.Ept;
using Xunit;

namespace PclIO.Tests;

public sealed class EptCropTests
{
    [Theory]
    [InlineData("binary")]
    [InlineData("zstandard")]
    public void Ept_BoundsPruneUnrelatedTilesButRetainQuantizedBoundaryPoints(string dataType)
    {
        using var dir = new TempDirectory();
        // The center of this octree is 50.0004. A point originally above that face
        // can be rounded to 50.000 in its stored, millimetre-resolution tile.
        var root = new PclBounds(new(0, 0, 0), new(100.0008, 100.0008, 100.0008));
        EptSamplePoint[] first = [new(10, 10, 10, Classification: 3), new(40, 40, 40, Classification: 2)];
        EptSamplePoint[] second = [new(50.00041, 50.00041, 50.00041, Classification: 2),
            new(70, 70, 70, Classification: 3)];
        EptSamplePoint[] third = [new(10, 90, 90, Classification: 2)];
        var (manifest, _, _, ext) = SyntheticFixtures.CreateSyntheticEpt([.. first, .. second, .. third],
            dataType: dataType, bounds: root);
        string path = dir.WriteText("ept.json", manifest);
        dir.WriteText("ept-hierarchy/0-0-0-0.json", "{\"1-0-0-0\":2,\"1-1-1-1\":2,\"2-0-3-3\":1}");
        foreach (var (key, points) in new[] { ("1-0-0-0", first), ("1-1-1-1", second), ("2-0-3-3", third) })
        {
            var (_, _, bytes, _) = SyntheticFixtures.CreateSyntheticEpt(points, dataType: dataType, bounds: root);
            dir.Write($"ept-data/{key}.{ext}", bytes);
        }

        using var doc = EptDocument.Open(path);
        var scan = Assert.IsType<EptScan>(Assert.Single(doc.Scans));
        var crop = new PclBounds(new(39, 39, 39), new(50, 50, 50));
        var options = new PclReadOptions { Bounds = crop, Classification = 2 };
        Assert.Equal(new[] { "1-0-0-0", "1-1-1-1" }, scan.NodesForRead(options).Select(n => n.Key.ToString()));
        var expected = doc.ReadAllPoints().Where(p => crop.Contains(p.Position) && p.Classification == 2)
            .Select((p, i) => p with { Index = (ulong)i }).ToArray();
        Assert.Equal(new[] { 40.0, 50.0 }, expected.Select(p => p.X));
        Assert.Equal(expected, doc.ReadAllPoints(options).ToArray());
        Assert.Equal(expected, scan.ReadPoints(options).ToArray());
        Assert.Equal(expected.Take(1), doc.ReadAllPoints(options with { MaxPoints = 1 }));

        // A stepped read must preserve its original sampling phase across all tiles.
        var stepped = new PclReadOptions { Bounds = new(new(69, 69, 69), new(71, 71, 71)), SubsampleStep = 3 };
        Assert.Equal(3, scan.NodesForRead(stepped).Count());
        Assert.Equal(doc.ReadAllPoints(new PclReadOptions { SubsampleStep = 3 })
            .Where(p => stepped.Bounds!.Value.Contains(p.Position)).Select(p => p.Position),
            doc.ReadAllPoints(stepped).Select(p => p.Position));
        Assert.Equal(70, Assert.Single(doc.ReadAllPoints(stepped)).X);
        Assert.Equal(3, scan.NodesForRead(options with { Strict = true }).Count());
        Assert.Empty(doc.ReadAllPoints(options with { Bounds = PclBounds.Empty }));
        Assert.Empty(doc.ReadAllPoints(options with { MaxPoints = 0 }));

        var localCrop = new PclReadOptions { Bounds = new(new(9, 9, 9), new(11, 11, 11)) };
        Assert.Single(scan.NodesForRead(localCrop));
        typeof(PclScan).GetProperty("Transform")!.SetValue(scan,
            new PclTransform { Translation = new(100, 100, 100) });
        var worldCrop = localCrop with { Bounds = new(new(109, 109, 109), new(111, 111, 111)) };
        Assert.Equal(3, scan.NodesForRead(worldCrop).Count());
        Assert.Equal(110, Assert.Single(doc.ReadAllPoints(worldCrop)).X);
        Assert.Equal(10, Assert.Single(doc.ReadAllPoints(localCrop with { ApplyTransform = false })).X);
    }

    [Theory]
    [InlineData("laszip")]
    [InlineData("float")]
    public void Ept_NonIntegerTileCoordinatesKeepFullTraversal(string dataType)
    {
        using var dir = new TempDirectory();
        var root = new PclBounds(new(0, 0, 0), new(100, 100, 100));
        var first = new EptSamplePoint(10, 10, 10);
        var second = new EptSamplePoint(80, 80, 80);
        string manifest, ext;
        byte[] bytes1, bytes2;
        if (dataType == "laszip")
        {
            (manifest, _, bytes1, ext) = SyntheticFixtures.CreateSyntheticEpt([first], "laszip", root);
            (_, _, bytes2, _) = SyntheticFixtures.CreateSyntheticEpt([second], "laszip", root);
            manifest = manifest.Replace("\"points\": 1", "\"points\": 2", StringComparison.Ordinal);
        }
        else
        {
            manifest = """
                {"bounds":[0,0,0,100,100,100],"points":2,"dataType":"binary","span":128,
                 "schema":[{"name":"X","type":"float","size":8},{"name":"Y","type":"float","size":8},
                           {"name":"Z","type":"float","size":8}]}
                """;
            ext = "bin";
            static byte[] Point(EptSamplePoint point)
            {
                using var stream = new MemoryStream();
                using var writer = new BinaryWriter(stream);
                writer.Write(point.X);
                writer.Write(point.Y);
                writer.Write(point.Z);
                return stream.ToArray();
            }
            bytes1 = Point(first);
            bytes2 = Point(second);
        }
        string path = dir.WriteText("ept.json", manifest);
        dir.WriteText("ept-hierarchy/0-0-0-0.json", "{\"1-0-0-0\":1,\"1-1-1-1\":1}");
        dir.Write($"ept-data/1-0-0-0.{ext}", bytes1);
        dir.Write($"ept-data/1-1-1-1.{ext}", bytes2);
        using var doc = EptDocument.Open(path);
        var scan = Assert.IsType<EptScan>(Assert.Single(doc.Scans));
        var options = new PclReadOptions { Bounds = new(new(9, 9, 9), new(11, 11, 11)) };
        Assert.Equal(2, scan.NodesForRead(options).Count());
        Assert.Equal(new PclVector3(10, 10, 10), Assert.Single(doc.ReadAllPoints(options)).Position);
    }
    [Theory]
    [InlineData(1, true)]
    [InlineData(3, true)]
    [InlineData(2, false)]
    public void Ept_UnconfirmedHierarchyCountKeepsFullTraversal(int declaredCount, bool hasHierarchy)
    {
        using var dir = new TempDirectory();
        var root = new PclBounds(new(0, 0, 0), new(100, 100, 100));
        EptSamplePoint[] first = [new(10, 10, 10)];
        EptSamplePoint[] second = [new(80, 80, 80)];
        var (manifest, _, _, ext) = SyntheticFixtures.CreateSyntheticEpt([.. first, .. second], bounds: root);
        manifest = manifest.Replace("\"points\": 2", $"\"points\": {declaredCount}", StringComparison.Ordinal);
        string path = dir.WriteText("ept.json", manifest);
        if (hasHierarchy)
            dir.WriteText("ept-hierarchy/0-0-0-0.json", "{\"1-0-0-0\":1,\"1-1-1-1\":1}");
        foreach (var (key, points) in new[] { ("1-0-0-0", first), ("1-1-1-1", second) })
        {
            var (_, _, bytes, _) = SyntheticFixtures.CreateSyntheticEpt(points, bounds: root);
            dir.Write($"ept-data/{key}.{ext}", bytes);
        }

        using var doc = EptDocument.Open(path);
        var scan = Assert.IsType<EptScan>(Assert.Single(doc.Scans));
        var crop = new PclBounds(new(79, 79, 79), new(81, 81, 81));
        var options = new PclReadOptions { Bounds = crop };
        var expected = doc.ReadAllPoints().Where(p => crop.Contains(p.Position))
            .Select((p, i) => p with { Index = (ulong)i }).ToArray();
        Assert.Equal(expected, doc.ReadAllPoints(options with { Strict = true }).ToArray());
        Assert.Equal(expected, doc.ReadAllPoints(options).ToArray());
        Assert.Equal(2, scan.NodesForRead(options).Count());
    }

}
