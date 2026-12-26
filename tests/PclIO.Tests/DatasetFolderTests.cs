using System.Text.Json;
using PclIO.Formats.Potree;
using PclIO.Formats.Tiles3d;
using Xunit;

namespace PclIO.Tests;

/// <summary>Tilesets and Potree 1.x datasets read files only from their own folder and below it.</summary>
public sealed class DatasetFolderTests
{
    private static readonly PntsSamplePoint[] Points = [new(1, 2, 3)];

    private static string Tileset(params string[] uris) => JsonSerializer.Serialize(new
    {
        asset = new { version = "1.0" },
        geometricError = 1.0,
        root = new
        {
            geometricError = 0.0,
            boundingVolume = new { box = new double[] { 0, 0, 0, 10, 0, 0, 0, 10, 0, 0, 0, 10 } },
            children = uris.Select(uri => new
            {
                geometricError = 0.0,
                boundingVolume = new { box = new double[] { 0, 0, 0, 10, 0, 0, 0, 10, 0, 0, 0, 10 } },
                content = new { uri },
            }).ToArray(),
        },
    });

    [Theory]
    [InlineData("../outside.pnts")]
    [InlineData("tiles/../../outside.pnts")]
    [InlineData("..\\outside.pnts")]
    public void Tileset_DoesNotReadContentOutsideItsFolder(string uri)
    {
        using var dir = new TempDirectory();
        dir.Write("outside.pnts", SyntheticFixtures.CreateSyntheticPnts(Points));
        dir.Write("set/inside.pnts", SyntheticFixtures.CreateSyntheticPnts(Points));
        string path = dir.WriteText("set/tileset.json", Tileset("inside.pnts", uri));

        using var doc = Tiles3dDocument.Open(path);

        Assert.Equal(1, doc.TotalPoints);
        Assert.Contains(doc.Warnings, w => w.Contains("inside the tileset folder", StringComparison.Ordinal));
    }

    [Fact]
    public void Tileset_DoesNotReadContentAtAnAbsolutePath()
    {
        using var dir = new TempDirectory();
        string outside = dir.Write("outside.pnts", SyntheticFixtures.CreateSyntheticPnts(Points));
        string path = dir.WriteText("set/tileset.json", Tileset(outside.Replace('\\', '/')));

        using var doc = Tiles3dDocument.Open(path);

        Assert.Equal(0, doc.TotalPoints);
        Assert.Contains(doc.Warnings, w => w.Contains("inside the tileset folder", StringComparison.Ordinal));
    }

    [Fact]
    public void Tileset_LetsAnExternalTilesetReferToASiblingFolderOfTheSameDataset()
    {
        using var dir = new TempDirectory();
        dir.Write("set/shared/a.pnts", SyntheticFixtures.CreateSyntheticPnts(Points));
        dir.Write("outside.pnts", SyntheticFixtures.CreateSyntheticPnts(Points));
        dir.WriteText("set/sub/nested.json", Tileset("../shared/a.pnts", "../../outside.pnts"));
        string path = dir.WriteText("set/tileset.json", Tileset("sub/nested.json"));

        using var doc = Tiles3dDocument.Open(path);

        Assert.Equal(1, doc.TotalPoints);
        Assert.Single(doc.Warnings, w => w.Contains("../../outside.pnts", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("../data")]
    [InlineData("data/../../data")]
    public void Potree1x_DoesNotReadAnOctreeOutsideItsFolder(string octreeDir)
    {
        using var dir = new TempDirectory();
        var (cloudJs, rBin, rHrc) = SyntheticFixtures.CreateSyntheticPotree1x(
            [new(1, 2, 3)], new(0.001, 0.001, 0.001), new(0, 0, 0));
        dir.Write("data/r/r.bin", rBin);
        dir.Write("data/r/r.hrc", rHrc);
        string json = cloudJs.Replace("\"octreeDir\": \"data\"", $"\"octreeDir\": {JsonSerializer.Serialize(octreeDir)}", StringComparison.Ordinal);
        Assert.NotEqual(cloudJs, json);
        string path = dir.WriteText("set/cloud.js", json);

        Assert.IsType<InvalidDataException>(Record.Exception(() => PotreeDocument.Open(path)));
    }

    [Theory]
    [InlineData(".")]
    [InlineData("./")]
    public void Potree1x_ReadsAnOctreeInTheFolderOfItsManifest(string octreeDir)
    {
        using var dir = new TempDirectory();
        var (cloudJs, rBin, rHrc) = SyntheticFixtures.CreateSyntheticPotree1x(
            [new(1, 2, 3)], new(0.001, 0.001, 0.001), new(0, 0, 0));
        dir.Write("set/r/r.bin", rBin);
        dir.Write("set/r/r.hrc", rHrc);
        string path = dir.WriteText("set/cloud.js", cloudJs.Replace("\"octreeDir\": \"data\"", $"\"octreeDir\": {JsonSerializer.Serialize(octreeDir)}", StringComparison.Ordinal));

        foreach (PclDocument doc in new PclDocument[] { PotreeDocument.Open(path), PclFile.Open(path) })
        {
            using (doc)
            {
                var point = Assert.Single(doc.ReadAllPoints());
                Assert.Equal(1.0, point.X, 3);
                Assert.Equal(3.0, point.Z, 3);
            }
        }
    }

    [Fact]
    public void Potree1x_StillReadsAnOctreeInASubfolder()
    {
        using var dir = new TempDirectory();
        var (cloudJs, rBin, rHrc) = SyntheticFixtures.CreateSyntheticPotree1x(
            [new(1, 2, 3)], new(0.001, 0.001, 0.001), new(0, 0, 0));
        dir.Write("set/nested/data/r/r.bin", rBin);
        dir.Write("set/nested/data/r/r.hrc", rHrc);
        string path = dir.WriteText("set/cloud.js", cloudJs.Replace("\"octreeDir\": \"data\"", "\"octreeDir\": \"nested/data\"", StringComparison.Ordinal));

        using var doc = PotreeDocument.Open(path);
        Assert.Equal(1, doc.TotalPoints);
    }

    [Theory]
    [InlineData("tiles/scan:1.pnts")]
    [InlineData("tiles/scan*?.pnts")]
    public void Tileset_ReadsAnInFolderNameThatTheHostAllows(string uri)
    {
        // Windows allows none of these characters in a file name, so only another host can hold such a tile
        if (OperatingSystem.IsWindows()) return;
        using var dir = new TempDirectory();
        dir.Write("set/" + uri, SyntheticFixtures.CreateSyntheticPnts(Points));
        string path = dir.WriteText("set/tileset.json", Tileset(uri));

        using var doc = Tiles3dDocument.Open(path);

        Assert.Equal(1, doc.TotalPoints);
        Assert.Empty(doc.Warnings);
    }

    [Theory]
    [InlineData("http:tiles/a.pnts")]
    [InlineData("C:a.pnts")]
    public void Tileset_DoesNotReadAContentPathWithASchemeOrADrive(string uri)
    {
        using var dir = new TempDirectory();
        string path = dir.WriteText("set/tileset.json", Tileset(uri));

        using var doc = Tiles3dDocument.Open(path);

        Assert.Equal(0, doc.TotalPoints);
        Assert.Contains(doc.Warnings, w => w.Contains("inside the tileset folder", StringComparison.Ordinal));
    }

    [Fact]
    public void Potree1x_ReadsAnOctreeFolderNameThatTheHostAllows()
    {
        if (OperatingSystem.IsWindows()) return;
        using var dir = new TempDirectory();
        var (cloudJs, rBin, rHrc) = SyntheticFixtures.CreateSyntheticPotree1x(
            [new(1, 2, 3)], new(0.001, 0.001, 0.001), new(0, 0, 0));
        dir.Write("set/octree/v:2/r/r.bin", rBin);
        dir.Write("set/octree/v:2/r/r.hrc", rHrc);
        string path = dir.WriteText("set/cloud.js", cloudJs.Replace("\"octreeDir\": \"data\"", "\"octreeDir\": \"octree/v:2\"", StringComparison.Ordinal));

        using var doc = PotreeDocument.Open(path);
        Assert.Equal(1, doc.TotalPoints);
    }
}
