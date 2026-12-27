using System.Runtime.InteropServices;
using System.Text.Json;
using PclIO.Formats.Potree;
using PclIO.Formats.Tiles3d;
using PclIO.Internal;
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

        // Only the inside tile is read. Off Windows a backslash is part of a name, so "..\outside.pnts" names a file
        // inside the folder, which does not exist here
        Assert.Equal(1, doc.TotalPoints);
        if (OperatingSystem.IsWindows() || !uri.Contains('\\'))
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

    // A Potree 1.x set with one point at (x, 2, 3) under each octree folder named, the manifest naming the first
    private static string WritePotreeOctrees(TempDirectory dir, string octreeDir, params (string Folder, double X)[] octrees)
    {
        string cloudJs = "";
        foreach (var (folder, x) in octrees)
        {
            var (json, rBin, rHrc) = SyntheticFixtures.CreateSyntheticPotree1x([new(x, 2, 3)], new(0.001, 0.001, 0.001), new(0, 0, 0));
            dir.Write($"set/{folder}/r/r.bin", rBin);
            dir.Write($"set/{folder}/r/r.hrc", rHrc);
            if (cloudJs.Length == 0) cloudJs = json;
        }

        return dir.WriteText("set/cloud.js", cloudJs.Replace("\"octreeDir\": \"data\"", $"\"octreeDir\": {JsonSerializer.Serialize(octreeDir)}", StringComparison.Ordinal));
    }

    private static void AssertReadsX(string path, double x, Func<string, PclDocument> typed)
    {
        foreach (PclDocument doc in new[] { typed(path), PclFile.Open(path) })
        {
            using (doc)
            {
                Assert.Equal(x, Assert.Single(doc.ReadAllPoints()).X, 3);
                Assert.Empty(doc.Warnings);
            }
        }
    }

    [Fact]
    public void Potree1x_ReadsAnOctreeFolderWithALiteralBackslashAsSpelled()
    {
        // Off Windows a backslash is a character of a folder name, not a separator
        if (OperatingSystem.IsWindows()) return;
        using var dir = new TempDirectory();
        string path = WritePotreeOctrees(dir, "a\\b", ("a\\b", 1), ("a/b", 9));
        AssertReadsX(path, 1, p => PotreeDocument.Open(p));
    }

    [Fact]
    public void Tileset_ReadsATileWithALiteralBackslashAsSpelled()
    {
        if (OperatingSystem.IsWindows()) return;
        using var dir = new TempDirectory();
        dir.Write("set/a\\b.pnts", SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3)]));
        dir.Write("set/a/b.pnts", SyntheticFixtures.CreateSyntheticPnts([new(9, 2, 3)]));
        AssertReadsX(dir.WriteText("set/tileset.json", Tileset("a\\b.pnts")), 1, p => Tiles3dDocument.Open(p));
    }

    [Theory]
    [InlineData("octree:v2")]
    [InlineData("sub/octree:v2")]
    [InlineData(" ")]
    [InlineData("sub/ ")]
    public void Potree1x_ReadsAnOctreeFolderThatIsALegalLocalName(string octreeDir)
    {
        // A colon in any part, and a name of spaces, are local folder names off Windows
        if (OperatingSystem.IsWindows()) return;
        using var dir = new TempDirectory();
        string path = WritePotreeOctrees(dir, octreeDir, (octreeDir, 1));
        AssertReadsX(path, 1, p => PotreeDocument.Open(p));
    }

    [Theory]
    [InlineData("\u00A0")]
    [InlineData("\u2003")]
    [InlineData("sub/\u00A0")]
    public void Potree1x_ReadsAnOctreeFolderNamedWithASpaceOtherThanAnAsciiOne(string octreeDir)
    {
        // A no-break or em space is a legal folder name on every host, Windows included
        using var dir = new TempDirectory();
        string path = WritePotreeOctrees(dir, octreeDir, (octreeDir, 1));
        AssertReadsX(path, 1, p => PotreeDocument.Open(p));
    }

    [Theory]
    [InlineData("\u00A0")]
    [InlineData("\u2003")]
    public void Tileset_ReadsAnExtensionlessTileNamedWithASpaceOtherThanAnAsciiOne(string uri)
    {
        using var dir = new TempDirectory();
        dir.Write("set/" + uri, SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3)]));
        AssertReadsX(dir.WriteText("set/tileset.json", Tileset(uri)), 1, p => Tiles3dDocument.Open(p));
    }

    [Theory]
    [InlineData("octree ", "octree", false)]
    [InlineData("sub /octree", "sub/octree", false)]
    [InlineData("octree ", "octree", true)]
    [InlineData("octree.", "octree", true)]
    [InlineData("sub./octree", "sub/octree", true)]
    public void Potree1x_ReadsOnWindowsAnOctreeFolderWhoseNameEndsInASpaceOrADot(string octreeDir, string sibling, bool verbatim)
    {
        // Windows keeps a space that ends a folder name inside a path, so the named folder is read and not the sibling
        // without it; under a manifest opened by a verbatim path every name is kept, a dot that ends one too
        if (!OperatingSystem.IsWindows()) return;
        using var dir = new TempDirectory();
        string path = Path.GetFullPath(WritePotreeOctrees(dir, "data", ("data", 0), (sibling, 9)));
        string folder = Path.Join(Path.GetDirectoryName(path), octreeDir.Replace('/', Path.DirectorySeparatorChar)); // a verbatim path takes only backslashes
        var (_, rBin, rHrc) = SyntheticFixtures.CreateSyntheticPotree1x([new(1, 2, 3)], new(0.001, 0.001, 0.001), new(0, 0, 0));
        Directory.CreateDirectory(@"\\?\" + Path.Join(folder, "r"));
        File.WriteAllBytes(@"\\?\" + Path.Join(folder, "r", "r.bin"), rBin);
        File.WriteAllBytes(@"\\?\" + Path.Join(folder, "r", "r.hrc"), rHrc);
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"octreeDir\":\"data\"", $"\"octreeDir\":{JsonSerializer.Serialize(octreeDir)}", StringComparison.Ordinal)
            .Replace("\"octreeDir\": \"data\"", $"\"octreeDir\": {JsonSerializer.Serialize(octreeDir)}", StringComparison.Ordinal));
        AssertReadsX(verbatim ? @"\\?\" + path : path, 1, p => PotreeDocument.Open(p));
    }

    [Fact]
    public void Potree1x_RefusesOnWindowsAnOctreeFolderWhoseNameEndsInADot()
    {
        // Windows drops a dot that ends a name in an ordinary path, so the name would read the sibling without it
        if (!OperatingSystem.IsWindows()) return;
        using var dir = new TempDirectory();
        string path = WritePotreeOctrees(dir, "octree.", ("octree", 9));
        foreach (Func<string, PclDocument> open in new Func<string, PclDocument>[] { p => PotreeDocument.Open(p), p => PclFile.Open(p) })
            Assert.IsType<InvalidDataException>(Record.Exception(() => open(path).ReadAllPoints().ToList()));
    }

    [Fact]
    public void Tileset_ReadsOnWindowsATileInAFolderWhoseNameEndsInASpace()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var dir = new TempDirectory();
        dir.Write("set/sub/a.pnts", SyntheticFixtures.CreateSyntheticPnts([new(9, 2, 3)]));
        string path = Path.GetFullPath(dir.WriteText("set/tileset.json", Tileset("sub /a.pnts")));
        // A folder whose own name ends in a space is made by its verbatim path; the tile inside it opens by an ordinary one
        string folder = @"\\?\" + Path.Join(Path.GetDirectoryName(path), "sub ");
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Join(folder, "a.pnts"), SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3)]));
        AssertReadsX(path, 1, p => Tiles3dDocument.Open(p));
    }

    [Fact]
    public void Tileset_ReadsOnWindowsAnExternalTilesetInAFolderWhoseNameEndsInASpace()
    {
        // The external tileset's own folder ends in a space: its tiles are read from that folder, not the one without it
        if (!OperatingSystem.IsWindows()) return;
        using var dir = new TempDirectory();
        dir.Write("set/sub/a.pnts", SyntheticFixtures.CreateSyntheticPnts([new(9, 2, 3)]));
        dir.WriteText("set/sub/nested.json", Tileset("a.pnts"));
        string path = Path.GetFullPath(dir.WriteText("set/tileset.json", Tileset("sub /nested.json")));
        string folder = @"\\?\" + Path.Join(Path.GetDirectoryName(path), "sub ");
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Join(folder, "a.pnts"), SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3)]));
        File.WriteAllText(Path.Join(folder, "nested.json"), Tileset("a.pnts"));
        AssertReadsX(path, 1, p => Tiles3dDocument.Open(p));
    }

    [Fact]
    public void Potree1x_ReadsOnWindowsAManifestInAFolderWhoseNameEndsInASpace()
    {
        // The manifest's own folder ends in a space, and its octree folder is an ordinary name inside it
        if (!OperatingSystem.IsWindows()) return;
        using var dir = new TempDirectory();
        string root = Path.GetFullPath(dir.Root);
        string folder = @"\\?\" + Path.Join(root, "set ");
        var (cloudJs, rBin, rHrc) = SyntheticFixtures.CreateSyntheticPotree1x([new(1, 2, 3)], new(0.001, 0.001, 0.001), new(0, 0, 0));
        Directory.CreateDirectory(Path.Join(folder, "data", "r"));
        File.WriteAllBytes(Path.Join(folder, "data", "r", "r.bin"), rBin);
        File.WriteAllBytes(Path.Join(folder, "data", "r", "r.hrc"), rHrc);
        File.WriteAllText(Path.Join(folder, "cloud.js"), cloudJs);
        WritePotreeOctrees(dir, "data", ("data", 9)); // the folder without the space, beside it
        AssertReadsX(Path.Join(root, "set ", "cloud.js"), 1, p => PotreeDocument.Open(p));
    }

    [Theory]
    [InlineData("a.pnts ")]
    [InlineData("a.pnts.")]
    public void Tileset_DoesNotReadOnWindowsATileWhoseOwnNameWindowsWouldChange(string uri)
    {
        // Windows drops the space or dot that ends the file's own name, so the path would read the sibling without them
        if (!OperatingSystem.IsWindows()) return;
        using var dir = new TempDirectory();
        dir.Write("set/a.pnts", SyntheticFixtures.CreateSyntheticPnts([new(9, 2, 3)]));
        string path = dir.WriteText("set/tileset.json", Tileset(uri));
        // Under a \\.\ device path Windows drops the ending too, so the tileset opened that way refuses the tile as well
        string device = @"\\.\" + Path.GetFullPath(path);
        foreach (PclDocument doc in new PclDocument[] { Tiles3dDocument.Open(path), PclFile.Open(path), Tiles3dDocument.Open(device), PclFile.Open(device) })
        {
            using (doc)
            {
                Assert.Empty(doc.ReadAllPoints());
                Assert.Contains(doc.Warnings, w => w.Contains("inside the tileset folder", StringComparison.Ordinal));
            }
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetShortPathNameW")]
    private static extern uint GetShortPathName(string longPath, char[] shortPath, uint length);

    // The 8.3 short name Windows gives an existing entry, or null where the volume makes none
    private static string? ShortName(string path)
    {
        var buffer = new char[1024];
        uint length = GetShortPathName(path, buffer, (uint)buffer.Length);
        if (length == 0 || length >= buffer.Length) return null;
        string name = Path.GetFileName(new string(buffer, 0, (int)length));
        return name.Equals(Path.GetFileName(path), StringComparison.OrdinalIgnoreCase) ? null : name;
    }

    [Fact]
    public void Tileset_And_Potree1x_Read_On_Windows_An_Entry_By_Its_Short_Name()
    {
        // An 8.3 alias that the file system made for an in-folder tile and an octree folder opens the same entry
        if (!OperatingSystem.IsWindows()) return;
        using var dir = new TempDirectory();
        string tile = Path.GetFullPath(dir.Write("set/LongTileName.pnts", SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3)])));
        string octree = Path.GetFullPath(WritePotreeOctrees(dir, "LongOctreeFolder", ("LongOctreeFolder", 1)));
        string? shortTile = ShortName(tile);
        string? shortOctree = ShortName(Path.Join(Path.GetDirectoryName(octree), "LongOctreeFolder"));
        if (shortTile is null || shortOctree is null) return; // this volume makes no short names

        AssertReadsX(dir.WriteText("set/tileset.json", Tileset("LongTileName.pnts")), 1, p => Tiles3dDocument.Open(p));
        AssertReadsX(dir.WriteText("set/tileset.json", Tileset(shortTile)), 1, p => Tiles3dDocument.Open(p));
        AssertReadsX(octree, 1, p => PotreeDocument.Open(p));
        File.WriteAllText(octree, File.ReadAllText(octree).Replace(
            "\"octreeDir\": \"LongOctreeFolder\"", $"\"octreeDir\": {JsonSerializer.Serialize(shortOctree)}", StringComparison.Ordinal));
        Assert.Contains(shortOctree, File.ReadAllText(octree), StringComparison.Ordinal);
        AssertReadsX(octree, 1, p => PotreeDocument.Open(p));
    }

    [Fact]
    public void Tileset_And_Potree1x_Read_On_Windows_A_Short_Name_Under_A_Spaced_Folder_Opened_In_Other_Case()
    {
        // Expanding the alias gives the folder, whose name ends in a space, its case on disk; that is not a dropped space
        if (!OperatingSystem.IsWindows()) return;
        using var dir = new TempDirectory();
        string root = Path.GetFullPath(dir.Root);
        string folder = @"\\?\" + Path.Join(root, "Spaced Set ");
        var (cloudJs, rBin, rHrc) = SyntheticFixtures.CreateSyntheticPotree1x([new(1, 2, 3)], new(0.001, 0.001, 0.001), new(0, 0, 0));
        Directory.CreateDirectory(Path.Join(folder, "LongOctreeFolder", "r"));
        File.WriteAllBytes(Path.Join(folder, "LongOctreeFolder", "r", "r.bin"), rBin);
        File.WriteAllBytes(Path.Join(folder, "LongOctreeFolder", "r", "r.hrc"), rHrc);
        File.WriteAllBytes(Path.Join(folder, "LongTileName.pnts"), SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3)]));
        string? shortTile = ShortName(Path.Join(folder, "LongTileName.pnts"));
        string? shortOctree = ShortName(Path.Join(folder, "LongOctreeFolder"));
        if (shortTile is null || shortOctree is null) return; // this volume makes no short names

        File.WriteAllText(Path.Join(folder, "tileset.json"), Tileset(shortTile));
        File.WriteAllText(Path.Join(folder, "cloud.js"), cloudJs.Replace(
            "\"octreeDir\": \"data\"", $"\"octreeDir\": {JsonSerializer.Serialize(shortOctree)}", StringComparison.Ordinal));
        Assert.Contains(shortOctree, File.ReadAllText(Path.Join(folder, "cloud.js")), StringComparison.Ordinal);
        foreach (string spelling in new[] { "Spaced Set ", "SPACED SET " })
        {
            AssertReadsX(Path.Join(root, spelling, "tileset.json"), 1, p => Tiles3dDocument.Open(p));
            AssertReadsX(Path.Join(root, spelling, "cloud.js"), 1, p => PotreeDocument.Open(p));
        }
    }

    [Fact]
    public void Resolver_On_Windows_Reads_A_Folder_Ending_In_A_Space_From_A_Dataset_At_A_Drive_Root()
    {
        // Paths only; nothing is created at the drive root. A dataset at the root reads a folder whose name ends in a
        // space, directly and as a sibling of its own folder, as before, and still refuses a dropped ending space
        if (!OperatingSystem.IsWindows()) return;
        string drive = Path.GetPathRoot(Path.GetFullPath(Path.GetTempPath()))!;
        Assert.Equal(Path.Join(drive, "Spaced ", "tile.pnts"), SafePath.Combine(drive, drive, "Spaced /tile.pnts"));
        string sub = Path.Join(drive, "sub") + Path.DirectorySeparatorChar;
        Assert.Equal(Path.Join(drive, "Spaced ", "tile.pnts"), SafePath.Combine(drive, sub, "../Spaced /tile.pnts"));
        Assert.Equal(Path.Join(drive, "tile.pnts"), SafePath.Combine(drive, sub, "../tile.pnts"));
        Assert.Throws<InvalidDataException>(() => SafePath.Combine(drive, drive, "tile.pnts "));
        Assert.Throws<InvalidDataException>(() => SafePath.Combine(drive, sub, "../tile.pnts."));
    }

    [Fact]
    public void Potree1x_StillRefusesAnEmptyOctreeFolder()
    {
        using var dir = new TempDirectory();
        string path = WritePotreeOctrees(dir, "", ("data", 1));
        Assert.IsType<InvalidDataException>(Record.Exception(() => PotreeDocument.Open(path)));
    }
}
