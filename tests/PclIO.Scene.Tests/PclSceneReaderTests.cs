using System.Buffers.Binary;
using System.Text;
using IOScene;
using PclIO;
using PclIO.Scene;
using PclIO.Tests;
using Xunit;

namespace PclIO.Scene.Tests;

public sealed class PclSceneReaderTests
{
    private static string XyzFile(TempDirectory dir, int points, string name = "cloud.xyz")
    {
        var sb = new StringBuilder();
        for (int i = 0; i < points; i++)
            sb.Append(i).Append(' ').Append(i * 2).Append(' ').Append(i * 3).Append('\n');
        return dir.Write(name, Encoding.ASCII.GetBytes(sb.ToString()));
    }

    private static string PtsFileWithChannels(TempDirectory dir)
    {
        string text = "2\n1 2 3 0.5 10 20 30\n4 5 6 0.8 100 150 200\n";
        return dir.Write("channels.pts", Encoding.ASCII.GetBytes(text));
    }

    private static string PlyFileWithNormals(TempDirectory dir)
    {
        string text =
            "ply\nformat ascii 1.0\nelement vertex 2\n" +
            "property float x\nproperty float y\nproperty float z\n" +
            "property float nx\nproperty float ny\nproperty float nz\n" +
            "end_header\n" +
            "1 2 3 0 0 1\n4 5 6 0 1 0\n";
        return dir.Write("normals.ply", Encoding.ASCII.GetBytes(text));
    }

    /// <summary>A one-row PTG scan with one point per column, float XYZ only (properties 0x01), in the binary TLV layout.
    /// The optional transform is in the PTG row-vector convention (translation in the last row).</summary>
    private static byte[] PtgChunk((float X, float Y, float Z)[] columnPoints, double[]? transform = null, bool pointValid = true)
    {
        using var ms = new MemoryStream();
        ms.Write([0x50, 0x54, 0x47, 0x00]);
        Span<byte> magic = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(magic, 0x928FA3C7);
        ms.Write(magic);

        void Record(string key, byte[] value)
        {
            byte[] name = Encoding.ASCII.GetBytes(key + "\0");
            Span<byte> u32 = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(u32, (uint)name.Length);
            ms.Write(u32);
            ms.Write(name);
            ms.Write(value);
        }
        void U32(string key, uint value)
        {
            byte[] buf = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(buf, value);
            Record(key, buf);
        }

        Record("%%header_begin", []);
        U32("%%version", 1);
        U32("%%cols", (uint)columnPoints.Length);
        U32("%%rows", 1);
        if (transform is { Length: 16 } m)
        {
            byte[] matrixBytes = new byte[128];
            for (int i = 0; i < 16; i++)
                BinaryPrimitives.WriteDoubleLittleEndian(matrixBytes.AsSpan(i * 8, 8), m[i]);
            Record("%%transform", matrixBytes);
        }
        U32("%%properties", 0x01);
        Record("%%header_end", []);

        long dataStart = ms.Position + columnPoints.Length * 8;
        int blockSize = 1 + (pointValid ? 12 : 0);
        Span<byte> u64 = stackalloc byte[8];
        for (int c = 0; c < columnPoints.Length; c++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(u64, dataStart + c * blockSize);
            ms.Write(u64);
        }
        Span<byte> record = stackalloc byte[12];
        foreach (var point in columnPoints)
        {
            ms.Write([pointValid ? (byte)0x80 : (byte)0x00]); // one row, most significant bit first
            if (!pointValid) continue;
            BinaryPrimitives.WriteSingleLittleEndian(record[0..], point.X);
            BinaryPrimitives.WriteSingleLittleEndian(record[4..], point.Y);
            BinaryPrimitives.WriteSingleLittleEndian(record[8..], point.Z);
            ms.Write(record);
        }
        return ms.ToArray();
    }

    private static string PtgIndex(TempDirectory dir)
    {
        string folder = Path.Combine(dir.Root, "Scans");
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "a.ptg"), PtgChunk([(1, 2, 3), (4, 5, 6)]));
        File.WriteAllBytes(Path.Combine(folder, "b.ptg"), PtgChunk([(7, 8, 9)]));
        string index = "PTG index file\n--------------\nScans\\a.ptg\nScans\\b.ptg\n";
        return dir.Write("site.ptg", Encoding.ASCII.GetBytes(index));
    }

    private static void AssertNoErrors(SceneDocument scene)
    {
        var errors = scene.Validate().Where(d => d.Severity == SceneSeverity.Error).ToList();
        Assert.True(errors.Count == 0, string.Join("; ", errors.Select(e => $"{e.Code}: {e.Message}")));
    }

    [Fact]
    public void Read_Xyz_File_Produces_A_Valid_Scene()
    {
        using var dir = new TempDirectory();
        string path = XyzFile(dir, 3);

        var result = PclSceneReader.Read(path);

        Assert.Equal(1, result.ScanCount);
        Assert.Equal(1, result.ScansWithPoints);
        Assert.Equal(3, result.PointCount);
        Assert.Equal(1.0, result.MetresPerUnit);
        Assert.Empty(result.Diagnostics);

        SceneDocument scene = result.Document;
        Assert.Equal(SceneDocument.DocumentKind, scene.Kind);
        Assert.Equal(SceneDocument.CurrentFormat, scene.Format);
        Assert.Equal("cloud.xyz", scene.Title);
        AssertNoErrors(scene);

        SceneModel model = Assert.Single(scene.Models);
        Assert.Equal("cloud.xyz", model.Key);
        Assert.Equal("cloud.xyz", model.Name);
        Assert.Equal("xyz", model.SourceFormat);
        Assert.Equal(path, model.Path);
        Assert.StartsWith("PclIO.Scene ", model.Producer);

        Assert.Equal(2, scene.Elements.Count);
        SceneElement root = scene.Elements[0];
        Assert.Equal(SceneNodeKind.Model, root.Kind);
        Assert.Null(root.SourceId);
        SceneElement scan = scene.Elements[1];
        Assert.Equal(SceneNodeKind.Element, scan.Kind);
        Assert.Equal(root.Id, scan.ParentId);
        Assert.Equal("Point Cloud", scan.Category);
        Assert.Equal("xyz", scan.TypeName);

        // The frozen identity derivation: the element's SourceId is the engine's scan id.
        using var document = PclFile.Open(path);
        Assert.Equal(document.Scans[0].Id, scan.SourceId);

        SceneGeometry geometry = Assert.Single(scene.Geometries);
        Assert.Equal(SceneTopology.Points, geometry.Topology);
        Assert.Empty(geometry.Indices);
        Assert.Equal(3, geometry.Vertices.Count);
        Assert.Equal(new Vector3d(0, 0, 0), geometry.Vertices[0]);
        Assert.Equal(new Vector3d(2, 4, 6), geometry.Vertices[2]);
        Assert.Null(geometry.Normals);

        SceneInstance instance = Assert.Single(scene.Instances);
        Assert.Equal(scan.Id, instance.ElementId);
        Assert.Equal(geometry.Id, instance.GeometryId);
        Assert.Null(instance.Transform);
        Assert.Null(instance.Color);
    }

    private static string PotreeFolder(string folder, int x)
    {
        Directory.CreateDirectory(folder);
        string manifest = Path.Combine(folder, "metadata.json");
        File.WriteAllText(manifest, """
            {"version":"2.0","encoding":"DEFAULT","points":1,
             "scale":[1,1,1],"offset":[0,0,0],
             "boundingBox":{"min":[0,0,0],"max":[10,10,10]},
             "hierarchy":{"firstChunkSize":22},"attributes":[
               {"name":"position","type":"int32","size":12}]}
            """);
        byte[] points = new byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(points.AsSpan(0, 4), x);
        BinaryPrimitives.WriteInt32LittleEndian(points.AsSpan(4, 4), 2);
        BinaryPrimitives.WriteInt32LittleEndian(points.AsSpan(8, 4), 3);
        File.WriteAllBytes(Path.Combine(folder, "octree.bin"), points);
        byte[] hierarchy = new byte[22];
        BinaryPrimitives.WriteUInt32LittleEndian(hierarchy.AsSpan(2, 4), 1);
        BinaryPrimitives.WriteInt64LittleEndian(hierarchy.AsSpan(14, 8), points.Length);
        File.WriteAllBytes(Path.Combine(folder, "hierarchy.bin"), hierarchy);
        return manifest;
    }

    [Theory]
    [InlineData("")]
    [InlineData("/")]
    [InlineData("//")]
    [InlineData("/.")]
    public void Read_Dataset_Folder_Derives_Key_From_Folder_Name(string suffix)
    {
        using var dir = new TempDirectory();
        string manifest = PotreeFolder(dir.PathOf("cloud"), 1);

        string folder = dir.PathOf("cloud") + suffix;
        var scene = PclSceneReader.Read(folder).Document;
        Assert.Equal("cloud", Assert.Single(scene.Models).Key);
        Assert.Equal("cloud", scene.Models[0].Name);
        Assert.Equal("cloud", scene.Title);
        Assert.Equal(folder, scene.Models[0].Path);
        Assert.Equal(new Vector3d(1, 2, 3), Assert.Single(Assert.Single(scene.Geometries).Vertices));
        AssertNoErrors(scene);

        // Explicit overrides and the established manifest/document-overload keys are unchanged.
        Assert.Equal("custom", PclSceneReader.Read(folder, new PclSceneOptions { ModelKey = "custom" }).Document.Models[0].Key);
        Assert.Equal("metadata.json", PclSceneReader.Read(manifest).Document.Models[0].Key);
        using var document = PclFile.Open(folder);
        Assert.Equal("metadata.json", PclSceneReader.Read(document).Document.Models[0].Key);
    }

    [Theory]
    [InlineData("")]
    [InlineData("/")]
    [InlineData("/.")]
    public void Read_Dataset_Folders_With_Significant_Spaces_Keep_Distinct_Keys(string suffix)
    {
        using var dir = new TempDirectory();
        string plain = dir.PathOf("north");
        string spaced = dir.PathOf("north ");
        PotreeFolder(plain, 1);
        // Create the literal trailing-space folder on Windows rather than its trimmed sibling.
        // The ordinary path is then used for opening the dataset, not the verbatim spelling.
        string exact = OperatingSystem.IsWindows() ? @"\\?\" + Path.GetFullPath(dir.Root) + Path.DirectorySeparatorChar + "north " : spaced;
        try
        {
            PotreeFolder(exact, 9);
            foreach ((string folder, string key, int x) in new[] { (plain, "north", 1), (spaced, "north ", 9) })
            {
                string input = folder + suffix;
                var scene = PclSceneReader.Read(input).Document;
                Assert.Equal(key, Assert.Single(scene.Models).Key);
                Assert.Equal(key, scene.Models[0].Name);
                Assert.Equal(key, scene.Title);
                Assert.Equal(input, scene.Models[0].Path);
                Assert.Equal("0", scene.Elements[1].SourceId);
                Assert.Equal(new Vector3d(x, 2, 3), Assert.Single(Assert.Single(scene.Geometries).Vertices));
                AssertNoErrors(scene);
            }
            Assert.Throws<ArgumentException>(() => PclSceneReader.Read(spaced, new PclSceneOptions { ModelKey = "" }));
        }
        finally
        {
            if (Directory.Exists(exact)) Directory.Delete(exact, recursive: true);
        }
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("...")]
    public void Read_Dataset_Folders_Whose_Name_Is_Only_Spaces_Or_Periods_Keep_Distinct_Keys(string leaf)
    {
        using var dir = new TempDirectory();
        string parent = dir.Root;
        string child = dir.PathOf(leaf);
        string exact = OperatingSystem.IsWindows() ? @"\\?\" + Path.GetFullPath(parent) + Path.DirectorySeparatorChar + leaf : child;
        try
        {
            PotreeFolder(parent, 2);
            PotreeFolder(exact, 4);
            foreach (string suffix in new[] { "", "/", "/." })
            {
                string input = child + suffix;
                var scene = PclSceneReader.Read(input).Document;
                Assert.Equal(leaf, Assert.Single(scene.Models).Key);
                Assert.Equal(leaf, scene.Title);
                Assert.Equal(input, scene.Models[0].Path);
                Assert.Equal(new Vector3d(4, 2, 3), Assert.Single(Assert.Single(scene.Geometries).Vertices));
                AssertNoErrors(scene);
            }
        }
        finally
        {
            if (Directory.Exists(exact)) Directory.Delete(exact, recursive: true);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("/")]
    [InlineData("/.")]
    public void Read_Faro_Folders_With_Significant_Spaces_Keep_Distinct_Keys(string suffix)
    {
        // The FARO reader resolves the folder itself, unlike the readers that open a manifest inside it.
        using var dir = new TempDirectory();
        string plain = dir.PathOf("north");
        string spaced = dir.PathOf("north ");
        string exact = OperatingSystem.IsWindows() ? @"\\?\" + Path.GetFullPath(dir.Root) + Path.DirectorySeparatorChar + "north " : spaced;
        static void FaroFolder(string folder, ushort millimetres)
        {
            string scan = Path.Combine(folder, "Scans", "1");
            Directory.CreateDirectory(scan);
            File.WriteAllText(Path.Combine(scan, "Params"), """
                Name "ScannerSerNo" Value "SN-1"
                NumRows = 4
                NumCols = 8
                RowStartAngle = -1.0
                RowEndAngle = 1.0
                ColEndAngle = 6.28
                """);
            byte[] samples = new byte[4 * 8 * 8];
            for (int i = 0; i < 4 * 8; i++)
                BinaryPrimitives.WriteUInt16LittleEndian(samples.AsSpan(i * 8, 2), millimetres);
            File.WriteAllBytes(Path.Combine(scan, "ScanDataStream0"), samples);
        }

        void AssertReads(string folder, string key, double metres)
        {
            var scene = PclSceneReader.Read(folder + suffix).Document;
            Assert.Equal(key, Assert.Single(scene.Models).Key);
            Assert.Equal(folder + suffix, scene.Models[0].Path);
            Assert.Equal("SN-1", scene.Elements[1].SourceId);
            var point = Assert.Single(scene.Geometries).Vertices[0];
            Assert.Equal(metres, Math.Sqrt((point.X * point.X) + (point.Y * point.Y) + (point.Z * point.Z)), 3);
        }

        try
        {
            FaroFolder(plain, 1000);
            FaroFolder(exact, 9000);
            AssertReads(plain, "north", 1);
            AssertReads(spaced, "north ", 9);

            // The folder is found without the sibling that Windows would resolve its name to.
            Directory.Delete(plain, recursive: true);
            AssertReads(spaced, "north ", 9);
        }
        finally
        {
            if (Directory.Exists(exact)) Directory.Delete(exact, recursive: true);
        }
    }

    [Fact]
    public void Dataset_Folder_At_Root_Uses_Manifest_Key_Including_Relative_Path()
    {
        // No files are created at a filesystem root. Exercise the same key resolver as Read(path),
        // including the relative "." spelling that resolves to the root.
        string original = Directory.GetCurrentDirectory();
        string root = Path.GetPathRoot(original)!;
        string manifest = Path.Combine(root, "metadata.json");
        try
        {
            Directory.SetCurrentDirectory(root);
            Assert.Equal("metadata.json", PclSceneReader.DatasetFolderKey(".", manifest));
            Assert.Equal("metadata.json", PclSceneReader.DatasetFolderKey(root, manifest));
            Assert.Equal("metadata.json", PclSceneReader.DatasetFolderKey(Path.Combine(root, "."), manifest));
            Assert.Throws<ArgumentException>(() => PclSceneReader.Read(".", new PclSceneOptions { ModelKey = "" }));
            if (OperatingSystem.IsWindows() && root.Length == 3 && root[1] == ':')
                Assert.Equal("metadata.json", PclSceneReader.DatasetFolderKey(root[..2], manifest));
        }
        finally
        {
            Directory.SetCurrentDirectory(original);
        }
    }

    [Fact]
    public void Drive_Specifier_Reads_The_Current_Directory_Of_That_Drive_Not_Its_Root()
    {
        // A bare "C:" is the current directory of that drive. No files are created at the root.
        if (!OperatingSystem.IsWindows()) return;
        using var dir = new TempDirectory();
        string folder = dir.PathOf("north");
        PotreeFolder(folder, 4);
        string original = Directory.GetCurrentDirectory();
        try
        {
            Directory.SetCurrentDirectory(folder);
            // The drive of the folder: its bare specifier names this current directory.
            string drive = Path.GetPathRoot(Directory.GetCurrentDirectory())![..2];
            Assert.Equal(Directory.GetCurrentDirectory(), PclSceneReader.DatasetInput(drive));
            foreach (string input in new[] { drive, "." })
            {
                var scene = PclSceneReader.Read(input).Document;
                Assert.Equal("north", Assert.Single(scene.Models).Key);
                Assert.Equal(new Vector3d(4, 2, 3), Assert.Single(Assert.Single(scene.Geometries).Vertices));
            }
        }
        finally
        {
            Directory.SetCurrentDirectory(original);
        }
    }

    [Fact]
    public void ModelKey_Override_And_Validation()
    {
        using var dir = new TempDirectory();
        string path = XyzFile(dir, 1);

        var result = PclSceneReader.Read(path, new PclSceneOptions { ModelKey = "Site#1" });
        Assert.Equal("Site#1", result.Document.Models[0].Key);

        Assert.Throws<ArgumentException>(() => PclSceneReader.Read(path, new PclSceneOptions { ModelKey = "" }));
        Assert.Throws<ArgumentException>(() => PclSceneReader.Read(""));
    }

    [Fact]
    public void Read_Document_Overload_Derives_The_Key_From_The_File_Path()
    {
        using var dir = new TempDirectory();
        string path = XyzFile(dir, 2);

        using var document = PclFile.Open(path);
        var result = PclSceneReader.Read(document);
        Assert.Equal("cloud.xyz", result.Document.Models[0].Key);
        Assert.Null(result.Document.Models[0].Path);
        Assert.Equal(2, result.PointCount);

        var named = PclSceneReader.Read(document, new PclSceneOptions { ModelKey = "k" });
        Assert.Equal("k", named.Document.Models[0].Key);

        Assert.Throws<ArgumentNullException>(() => PclSceneReader.Read((PclDocument)null!));
    }

    [Fact]
    public void Colours_And_Intensities_Are_Reported_Dropped()
    {
        using var dir = new TempDirectory();
        string path = PtsFileWithChannels(dir);

        var result = PclSceneReader.Read(path);

        Assert.Equal(2, result.PointCount);
        Assert.Contains(result.Diagnostics, d => d.Severity == SceneSeverity.Info && d.Code == "colours-dropped");
        Assert.Contains(result.Diagnostics, d => d.Severity == SceneSeverity.Info && d.Code == "intensities-dropped");
        Assert.All(result.Document.Instances, i => Assert.Null(i.Color));
        AssertNoErrors(result.Document);
    }

    [Fact]
    public void MaxPoints_Caps_The_Scene_And_Reports_It()
    {
        using var dir = new TempDirectory();
        string path = XyzFile(dir, 10);

        var capped = PclSceneReader.Read(path, new PclSceneOptions { MaxPoints = 4 });
        Assert.Equal(4, capped.PointCount);
        var diagnostic = Assert.Single(capped.Diagnostics, d => d.Code == "points-capped");
        Assert.Equal(SceneSeverity.Warning, diagnostic.Severity);
        Assert.Equal(4, capped.Document.Geometries[0].Vertices.Count);

        var zero = PclSceneReader.Read(path, new PclSceneOptions { MaxPoints = 0 });
        Assert.Equal(0, zero.PointCount);
        Assert.Equal(0, zero.ScansWithPoints);
        Assert.Empty(zero.Document.Geometries);
        Assert.Empty(zero.Document.Instances);
        // Scans skipped because of the cap are reported by points-capped alone, not as empty scans.
        Assert.Contains(zero.Diagnostics, d => d.Code == "points-capped");
        Assert.DoesNotContain(zero.Diagnostics, d => d.Code == "empty-scan");
        AssertNoErrors(zero.Document);

        Assert.Throws<ArgumentOutOfRangeException>(() => new PclSceneOptions { MaxPoints = -1 });
    }

    [Fact]
    public void Zero_Cap_With_Filters_Keeps_Metadata_Without_A_Cap_Diagnostic()
    {
        using var dir = new TempDirectory();
        string path = XyzFile(dir, 10);
        var options = new PclSceneOptions { Bounds = new(new(-100, -100, -100), new(100, 100, 100)) };
        Assert.Equal(10, PclSceneReader.Read(path, options).PointCount);

        var result = PclSceneReader.Read(path, options with { MaxPoints = 0 });

        Assert.Equal(0, result.PointCount);
        Assert.Equal(2, result.Document.Elements.Count);
        Assert.Empty(result.Document.Geometries);
        Assert.DoesNotContain(result.Diagnostics, d => d.Code is "points-capped" or "empty-scan");
    }

    [Fact]
    public void A_Scan_That_Yields_No_Points_Is_Reported_Empty()
    {
        using var dir = new TempDirectory();
        string path = dir.Write("empty.ptg", PtgChunk([(0, 0, 0)], pointValid: false));

        var result = PclSceneReader.Read(path);

        Assert.Equal(1, result.ScanCount);
        Assert.Equal(0, result.ScansWithPoints);
        Assert.Equal(0, result.PointCount);
        Assert.Empty(result.Document.Geometries);
        var diagnostic = Assert.Single(result.Diagnostics, d => d.Code == "empty-scan");
        Assert.Equal(SceneSeverity.Info, diagnostic.Severity);
        AssertNoErrors(result.Document);
    }

    [Fact]
    public void SubsampleStep_Thins_The_Points()
    {
        using var dir = new TempDirectory();
        string path = XyzFile(dir, 10);

        var observed = new List<(int Geometry, PclPoint Point)>();
        var result = PclSceneReader.Read(path, new PclSceneOptions
        {
            SubsampleStep = 2,
            PointObserver = (id, point) => observed.Add((id, point)),
        });
        var geometry = Assert.Single(result.Document.Geometries);
        Assert.All(observed, item => Assert.Equal(geometry.Id, item.Geometry));
        Assert.Equal(geometry.Vertices, observed.Select(item => new Vector3d(item.Point.X, item.Point.Y, item.Point.Z)));

        Assert.Equal(5, result.PointCount);
        Assert.Throws<ArgumentOutOfRangeException>(() => new PclSceneOptions { SubsampleStep = 0 });
    }

    [Fact]
    public void MetresPerUnit_Scales_The_Positions()
    {
        using var dir = new TempDirectory();
        string path = XyzFile(dir, 2);

        var result = PclSceneReader.Read(path, new PclSceneOptions { MetresPerUnit = 0.5 });

        Assert.Equal(0.5, result.MetresPerUnit);
        Assert.Equal(new Vector3d(0.5, 1, 1.5), result.Document.Geometries[0].Vertices[1]);
        Assert.Throws<ArgumentOutOfRangeException>(() => new PclSceneOptions { MetresPerUnit = 0 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new PclSceneOptions { MetresPerUnit = double.NaN });
    }

    [Fact]
    public void MultiScan_Ptg_Index_Becomes_One_Element_Per_Scan()
    {
        using var dir = new TempDirectory();
        string path = PtgIndex(dir);

        var result = PclSceneReader.Read(path);

        Assert.Equal(2, result.ScanCount);
        Assert.Equal(2, result.ScansWithPoints);
        Assert.Equal(3, result.PointCount);
        Assert.Equal("ptg", result.Document.Models[0].SourceFormat);

        SceneElement root = result.Document.Elements[0];
        Assert.Equal(3, result.Document.Elements.Count);
        Assert.Equal(["scan-0", "scan-1"], result.Document.Elements.Skip(1).Select(e => e.SourceId));
        Assert.All(result.Document.Elements.Skip(1), e => Assert.Equal(root.Id, e.ParentId));
        Assert.Equal(2, result.Document.Geometries.Count);
        Assert.Equal(2, result.Document.Instances.Count);

        // Scan properties are text properties of the element's set.
        SceneElement first = result.Document.Elements[1];
        int setId = Assert.Single(first.PropertySetIds);
        ScenePropertySet set = result.Document.PropertySets.Single(s => s.Id == setId);
        Assert.Contains(set.Properties, p => p.Name == "Columns" && p.Value.Text == "2");
        Assert.All(set.Properties, p => Assert.Equal(SceneValueKind.Text, p.Value.Kind));
        AssertNoErrors(result.Document);
    }

    [Theory]
    [InlineData(10, false)]
    [InlineData(11, true)]
    public void Filtered_Scene_Crops_After_Placement_Preserves_Identities_And_Looks_Across_Scans(int maxX, bool capped)
    {
        using var dir = new TempDirectory();
        string path = PtgIndex(dir);
        double[] transform = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 10, 20, 30, 1];
        File.WriteAllBytes(Path.Combine(dir.Root, "Scans", "a.ptg"), PtgChunk([(0, 0, 0), (-1, 0, 0)], transform));
        File.WriteAllBytes(Path.Combine(dir.Root, "Scans", "b.ptg"), PtgChunk([(1, 0, 0)], transform));
        var observed = new List<PclPoint>();
        var result = PclSceneReader.Read(path, new PclSceneOptions
        {
            Bounds = new(new(10, 20, 30), new(maxX, 20, 30)),
            MetresPerUnit = 0.5,
            MaxPoints = 1,
            PointObserver = (_, point) => observed.Add(point),
        });

        Assert.Equal(1, result.PointCount);
        Assert.Equal(new PclVector3(10, 20, 30), Assert.Single(observed).Position);
        Assert.Equal(new Vector3d(5, 10, 15), Assert.Single(Assert.Single(result.Document.Geometries).Vertices));
        Assert.Equal(["scan-0", "scan-1"], result.Document.Elements.Skip(1).Select(e => e.SourceId));
        Assert.Equal(result.Document.Elements[1].Id, Assert.Single(result.Document.Instances).ElementId);
        Assert.Equal(capped, result.Diagnostics.Any(d => d.Code == "points-capped"));
        AssertNoErrors(result.Document);
    }

    [Fact]
    public void Ptg_Scanner_Pose_Is_Baked_Into_The_Positions()
    {
        using var dir = new TempDirectory();
        double[] matrix =
        [
            1, 0, 0, 0,
            0, 1, 0, 0,
            0, 0, 1, 0,
            10, 20, 30, 1,
        ];
        string path = dir.Write("posed.ptg", PtgChunk([(1, 0, 0)], matrix));

        var result = PclSceneReader.Read(path);

        Assert.Equal(new Vector3d(11, 20, 30), result.Document.Geometries[0].Vertices[0]);
    }

    [Fact]
    public void Normals_Are_Kept_When_Every_Point_Has_One()
    {
        using var dir = new TempDirectory();
        string path = PlyFileWithNormals(dir);

        var result = PclSceneReader.Read(path);

        SceneGeometry geometry = Assert.Single(result.Document.Geometries);
        Assert.NotNull(geometry.Normals);
        Assert.Equal(2, geometry.Normals!.Count);
        Assert.Equal(new Vector3d(0, 0, 1), geometry.Normals[0]);
        AssertNoErrors(result.Document);
    }

    [Fact]
    public void SceneJson_Roundtrip_Keeps_The_Points()
    {
        using var dir = new TempDirectory();
        string path = XyzFile(dir, 3);
        var result = PclSceneReader.Read(path);

        string scenePath = dir.PathOf("cloud.scene.json");
        SceneJson.Save(result.Document, scenePath);
        SceneDocument read = SceneJson.Load(scenePath);

        AssertNoErrors(read);
        Assert.Equal(result.Document.Geometries[0].Vertices, read.Geometries[0].Vertices);
        Assert.Equal("cloud.xyz", read.Models[0].Key);
    }
}
