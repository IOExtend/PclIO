using System.Buffers.Binary;
using Xunit;

namespace PclIO.Tests;

public sealed class KindDetectionTests
{
    private static readonly byte[] Ole2Signature = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];

    private static PclFileKind Detect(byte[] bytes, string name)
    {
        using var ms = new MemoryStream(bytes);
        return PclFile.DetectKind(ms, name);
    }

    // Detection identifies a likely reader, not full file validity. Keep these rows
    // explicit as new enum values are introduced; specialized tests below cover variants.
    private static readonly (PclFileKind Kind, string Name)[] Formats =
    [
        (PclFileKind.E57, "sample.e57"),
        (PclFileKind.RecapProject, "project.rcp"),
        (PclFileKind.RecapScan, "scan.rcs"),
        (PclFileKind.LeicaLgsx, "site.lgsx"),
        (PclFileKind.LeicaLgs, "site.lgs"),
        (PclFileKind.FaroFls, "scanner.fls"),
        (PclFileKind.PinPoint, "project.smf"),
        (PclFileKind.EdgeWise, "database.c3db"),
        (PclFileKind.Las, "sample.las"),
        (PclFileKind.Pcd, "sample.pcd"),
        (PclFileKind.Ply, "sample.ply"),
        (PclFileKind.Pts, "sample.pts"),
        (PclFileKind.Ptx, "sample.ptx"),
        (PclFileKind.Xyz, "sample.xyz"),
        (PclFileKind.Sbf, "sample.sbf"),
        (PclFileKind.Tiles3d, "sample.pnts"),
        (PclFileKind.Potree, "cloud.js"),
        (PclFileKind.Laz, "sample.laz"),
        (PclFileKind.Copc, "sample.copc.laz"),
        (PclFileKind.Ept, "ept.json"),
        (PclFileKind.LeicaPtg, "scan.ptg"),
        (PclFileKind.CcBin, "scan.bin"),
    ];

    public static TheoryData<PclFileKind, string> FormatMatrix
    {
        get
        {
            var data = new TheoryData<PclFileKind, string>();
            foreach (var (kind, name) in Formats)
                data.Add(kind, name);
            return data;
        }
    }

    [Fact]
    public void Matrix_Covers_Every_Known_Format()
    {
        Assert.Equal(Enum.GetValues<PclFileKind>().Where(kind => kind != PclFileKind.Unknown).OrderBy(kind => kind),
            Formats.Select(row => row.Kind).Distinct().OrderBy(kind => kind));
    }

    private static byte[] MatrixFixture(PclFileKind kind) => kind switch
    {
        PclFileKind.E57 => SyntheticFixtures.CreateSyntheticE57(),
        PclFileKind.RecapProject => SyntheticFixtures.CreateSyntheticRcpZip(),
        PclFileKind.RecapScan => SyntheticFixtures.CreateSyntheticRcs(),
        PclFileKind.LeicaLgsx => SyntheticFixtures.CreateSyntheticLgsx(containerMarker: (byte)'X'),
        PclFileKind.LeicaLgs => SyntheticFixtures.CreateSyntheticLgsx(containerMarker: (byte)'*'),
        PclFileKind.FaroFls => SyntheticFixtures.CreateSyntheticFlsContainer(),
        PclFileKind.PinPoint => SyntheticFixtures.CreateSyntheticPinPointSmf(),
        PclFileKind.EdgeWise => System.Text.Encoding.UTF8.GetBytes(SyntheticFixtures.CreateSyntheticC3db()),
        PclFileKind.Las => SyntheticFixtures.CreateSyntheticLas(),
        PclFileKind.Pcd => SyntheticFixtures.CreateSyntheticPcd(),
        PclFileKind.Ply => SyntheticFixtures.CreateSyntheticPly(),
        PclFileKind.Pts => SyntheticFixtures.CreateSyntheticPts(),
        PclFileKind.Ptx => SyntheticFixtures.CreateSyntheticPtx(),
        PclFileKind.Xyz => SyntheticFixtures.CreateSyntheticXyz(),
        PclFileKind.Sbf => SyntheticFixtures.CreateSyntheticSbf().Item1,
        PclFileKind.Tiles3d => SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3)]),
        PclFileKind.Potree => System.Text.Encoding.UTF8.GetBytes(SyntheticFixtures.CreateSyntheticPotree1x([new(1, 2, 3)], new(0.01, 0.01, 0.01), PclVector3.Zero).cloudJs),
        PclFileKind.Laz => SyntheticFixtures.CreateSyntheticLaz(),
        PclFileKind.Copc => SyntheticFixtures.CreateSyntheticCopc(),
        PclFileKind.Ept => System.Text.Encoding.UTF8.GetBytes(SyntheticFixtures.CreateSyntheticEpt([new(1, 2, 3)]).manifestJson),
        PclFileKind.LeicaPtg => SyntheticFixtures.CreateSyntheticPtgBinary(),
        PclFileKind.CcBin => SyntheticFixtures.CreateSyntheticCcBin([new(1, 2, 3)]),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    [Theory]
    [MemberData(nameof(FormatMatrix))]
    public void Every_Format_Detects_From_Stream_And_File(PclFileKind kind, string name)
    {
        byte[] bytes = MatrixFixture(kind);
        using var stream = new MemoryStream(bytes);
        Assert.Equal(kind, PclFile.DetectKind(stream, name));
        Assert.Equal(0, stream.Position);
        using var directory = new TempDirectory();
        Assert.Equal(kind, PclFile.DetectKind(directory.Write(name, bytes)));
        Assert.Equal(kind, Detect(bytes, name.ToUpperInvariant()));

        // Renaming is not universally an error: some formats have signatures,
        // while others require a suffix or use it to distinguish related formats.
        PclFileKind renamed = kind switch
        {
            PclFileKind.RecapProject or PclFileKind.FaroFls or PclFileKind.PinPoint
                or PclFileKind.Xyz or PclFileKind.Potree or PclFileKind.Ept => PclFileKind.Unknown,
            PclFileKind.Laz => PclFileKind.Las,
            _ => kind
        };
        Assert.Equal(renamed, Detect(bytes, "renamed.dat"));
        Assert.Equal(renamed, PclFile.DetectKind(directory.Write("renamed.dat", bytes)));
    }

    [Theory]
    [MemberData(nameof(FormatMatrix))]
    public void Unrelated_Content_And_Short_Files_Follow_Detection_Contract(PclFileKind kind, string name)
    {
        // EdgeWise deliberately uses the extension when no stronger signature exists.
        PclFileKind expected = kind == PclFileKind.EdgeWise ? kind : PclFileKind.Unknown;
        using var directory = new TempDirectory();
        foreach (byte[] bytes in new[] { Array.Empty<byte>(), new byte[2], "unrelated text document"u8.ToArray() })
        {
            Assert.Equal(expected, Detect(bytes, name));
            Assert.Equal(expected, PclFile.DetectKind(directory.Write(name, bytes)));
        }
    }

    [Fact]
    public void Detects_ASTM_E57_Signature() =>
        Assert.Equal(PclFileKind.E57, Detect(SyntheticFixtures.CreateSyntheticE57(), "sample.e57"));

    [Fact]
    public void Detects_Recap_Rcs_Signature() =>
        Assert.Equal(PclFileKind.RecapScan, Detect(SyntheticFixtures.CreateSyntheticRcs(), "scan.rcs"));

    [Fact]
    public void Detects_Recap_Rcp_Archive_By_Extension() =>
        Assert.Equal(PclFileKind.RecapProject, Detect(SyntheticFixtures.CreateSyntheticRcpZip(), "project.rcp"));

    [Fact]
    public void Detects_Leica_Lgsx_Signature() =>
        Assert.Equal(PclFileKind.LeicaLgsx, Detect(SyntheticFixtures.CreateSyntheticLgsx(), "site.lgsx"));

    [Fact]
    public void Detects_Leica_Lgs_By_Extension() =>
        Assert.Equal(PclFileKind.LeicaLgs, Detect(SyntheticFixtures.CreateSyntheticLgsx(), "site.lgs"));

    [Theory]
    [InlineData((byte)'*', "renamed.lgsx", PclFileKind.LeicaLgs)]
    [InlineData((byte)'X', "renamed.lgs", PclFileKind.LeicaLgsx)]
    [InlineData((byte)'*', "renamed.dat", PclFileKind.LeicaLgs)]
    public void Leica_Footer_Distinguishes_The_Container_Regardless_Of_Extension(byte marker, string name, PclFileKind expected)
    {
        byte[] bytes = SyntheticFixtures.CreateSyntheticLgsx(containerMarker: marker);
        using var stream = new MemoryStream(bytes);
        Assert.Equal(expected, PclFile.DetectKind(stream, name));
        Assert.Equal(0, stream.Position);
    }

    [Theory]
    [InlineData("project.smf")]
    [InlineData("project.srf")]
    public void Detects_PinPoint_Json_Manifests(string name) =>
        Assert.Equal(PclFileKind.PinPoint, Detect(SyntheticFixtures.CreateSyntheticPinPointSmf(), name));

    [Fact]
    public void Detects_Faro_Fls_With_Container_Signature_And_Extension()
    {
        byte[] bytes = SyntheticFixtures.CreateSyntheticFlsContainer();
        Assert.Equal(PclFileKind.FaroFls, Detect(bytes, "scanner.fls"));
    }

    [Theory]
    [InlineData("sample.las")]
    [InlineData("SAMPLE.LAS")]
    [InlineData("sample.bin")]
    public void Detects_Las_By_Signature(string name) =>
        Assert.Equal(PclFileKind.Las, Detect(SyntheticFixtures.CreateSyntheticLas(), name));

    [Fact]
    public void Las_Needs_The_Signature_Not_Just_The_Extension() =>
        Assert.Equal(PclFileKind.Unknown, Detect(new byte[100], "sample.las"));

    [Fact]
    public void A_Laz_File_Is_Not_Detected_As_Las() =>
        Assert.Equal(PclFileKind.Unknown, Detect(SyntheticFixtures.CreateSyntheticLas(), "sample.laz"));

    [Theory]
    [InlineData("sample.laz")]
    [InlineData("SAMPLE.LAZ")]
    public void Detects_Laz_By_Signature_And_Header(string name) =>
        Assert.Equal(PclFileKind.Laz, Detect(SyntheticFixtures.CreateSyntheticLaz(), name));

    [Fact]
    public void Laz_Needs_The_Signature_Not_Just_The_Extension() =>
        Assert.Equal(PclFileKind.Unknown, Detect(new byte[100], "sample.laz"));

    [Theory]
    [InlineData("sample.copc.laz")]
    [InlineData("SAMPLE.COPC.LAZ")]
    [InlineData("sample.laz")]
    [InlineData("sample.dat")]
    public void Detects_Copc_By_Signature_And_Vlr(string name) =>
        Assert.Equal(PclFileKind.Copc, Detect(SyntheticFixtures.CreateSyntheticCopc(), name));

    [Fact]
    public void Copc_Needs_The_Signature_And_Vlr_Not_Just_The_Extension() =>
        Assert.Equal(PclFileKind.Unknown, Detect(new byte[100], "sample.copc.laz"));

    [Fact]
    public void Copc_With_Las_Content_And_Wrong_Extension_Returns_Unknown() =>
        Assert.Equal(PclFileKind.Unknown, Detect(SyntheticFixtures.CreateSyntheticLas(), "sample.copc.laz"));

    [Theory]
    [InlineData("sample.ply")]
    [InlineData("SAMPLE.PLY")]
    [InlineData("sample.dat")]
    public void Detects_Ply_By_Header_Structure(string name) =>
        Assert.Equal(PclFileKind.Ply, Detect(SyntheticFixtures.CreateSyntheticPly(), name));

    [Theory]
    [InlineData("format ascii 1.0", "element\tvertex 1", "property\tfloat\tx")]
    [InlineData("format\tascii\t1.0", "element vertex\t1", "property float x")]
    [InlineData("format  ascii 1.0", "element  vertex 1", "property float  x")]
    public void Detects_And_Reads_Ply_Whose_Header_Separates_Words_With_Tabs_Or_Several_Spaces(string format, string element, string property)
    {
        string header = $"ply\n{format}\n{element}\n{property}\nproperty float y\nproperty float z\nend_header\n1 2 3\n";
        Assert.Equal(PclFileKind.Ply, Detect(System.Text.Encoding.ASCII.GetBytes(header), "sample.ply"));
        using var dir = new TempDirectory();
        using var doc = PclFile.Open(dir.Write("sample.ply", System.Text.Encoding.ASCII.GetBytes(header)));
        Assert.Equal(new PclVector3(1, 2, 3), Assert.Single(doc.ReadAllPoints()).Position);
    }

    [Fact]
    public void Detects_And_Reads_Ply_With_Blanks_At_The_End_Of_Header_Lines()
    {
        byte[] file = "ply \nformat ascii 1.0\t\nelement vertex 1\nproperty float x\nproperty float y\nproperty float z \n \nend_header \n 1 2 3 \n"u8.ToArray();
        Assert.Equal(PclFileKind.Ply, Detect(file, "sample.ply"));
        using var dir = new TempDirectory();
        using var doc = PclFile.Open(dir.Write("sample.ply", file));
        Assert.Equal(new PclVector3(1, 2, 3), Assert.Single(doc.ReadAllPoints()).Position);
    }

    [Theory]
    [InlineData("elementvertex 1")]
    [InlineData("element")]
    public void Ply_Header_Lines_Need_A_Keyword_And_A_Value(string element)
    {
        string header = $"ply\nformat ascii 1.0\n{element}\nproperty float x\nend_header\n";
        Assert.Equal(PclFileKind.Unknown, Detect(System.Text.Encoding.ASCII.GetBytes(header), "sample.ply"));
    }

    [Fact]
    public void Ply_Needs_The_Header_Structure_Not_Just_The_Extension() =>
        Assert.Equal(PclFileKind.Unknown, Detect("just some text"u8.ToArray(), "sample.ply"));

    [Theory]
    [InlineData("sample.pcd")]
    [InlineData("SAMPLE.PCD")]
    [InlineData("sample.dat")]
    public void Detects_Pcd_By_Header_Structure(string name) =>
        Assert.Equal(PclFileKind.Pcd, Detect(SyntheticFixtures.CreateSyntheticPcd(), name));

    [Fact]
    public void Pcd_Needs_The_Header_Structure_Not_Just_The_Extension() =>
        Assert.Equal(PclFileKind.Unknown, Detect("just some text"u8.ToArray(), "sample.pcd"));

    [Theory]
    [InlineData("sample.pts")]
    [InlineData("SAMPLE.PTS")]
    [InlineData("sample.dat")]
    public void Detects_Pts_By_Count_Header(string name) =>
        Assert.Equal(PclFileKind.Pts, Detect(SyntheticFixtures.CreateSyntheticPts(), name));

    [Theory]
    [InlineData("sample.pts")]
    [InlineData("SAMPLE.PTS")]
    public void Detects_Pts_Headerless_By_Extension(string name) =>
        Assert.Equal(PclFileKind.Pts, Detect(SyntheticFixtures.CreateSyntheticPts(withCountHeader: false), name));

    [Fact]
    public void Pts_Headerless_Needs_The_Pts_Extension() =>
        Assert.Equal(PclFileKind.Unknown, Detect(SyntheticFixtures.CreateSyntheticPts(withCountHeader: false), "sample.dat"));

    [Fact]
    public void Pts_Needs_The_Structure_Not_Just_The_Extension()
    {
        Assert.Equal(PclFileKind.Unknown, Detect("just some text"u8.ToArray(), "sample.pts"));
        Assert.Equal(PclFileKind.Unknown, Detect(new byte[100], "sample.pts"));
    }

    [Theory]
    [InlineData("sample.ptx")]
    [InlineData("SAMPLE.PTX")]
    [InlineData("sample.dat")]
    public void Detects_Ptx_By_Header_Structure(string name) =>
        Assert.Equal(PclFileKind.Ptx, Detect(SyntheticFixtures.CreateSyntheticPtx(), name));

    [Fact]
    public void Ptx_Needs_The_Header_Structure_Not_Just_The_Extension()
    {
        Assert.Equal(PclFileKind.Unknown, Detect("just some text"u8.ToArray(), "sample.ptx"));
        Assert.Equal(PclFileKind.Unknown, Detect(new byte[100], "sample.ptx"));
    }

    [Theory]
    [InlineData("sample.xyz")]
    [InlineData("SAMPLE.XYZ")]
    [InlineData("sample.asc")]
    [InlineData("SAMPLE.ASC")]
    [InlineData("sample.txt")]
    [InlineData("SAMPLE.TXT")]
    [InlineData("sample.csv")]
    [InlineData("SAMPLE.CSV")]
    public void Detects_Xyz_Numeric_Lines_By_Extension(string name) =>
        Assert.Equal(PclFileKind.Xyz, Detect(SyntheticFixtures.CreateSyntheticXyz(), name));

    [Theory]
    [InlineData("sample.xyz")]
    [InlineData("sample.csv")]
    [InlineData("sample.asc")]
    [InlineData("sample.txt")]
    [InlineData("sample.dat")]
    public void Detects_Xyz_Explicit_Header_In_Any_Extension(string name)
    {
        byte[] bytes = SyntheticFixtures.CreateSyntheticXyz(delimiter: ',', header: "x,y,z,nx,ny,nz", columns: 6);
        Assert.Equal(PclFileKind.Xyz, Detect(bytes, name));
    }

    [Theory]
    [InlineData("sample.xyz")]
    [InlineData("sample.csv")]
    [InlineData("sample.asc")]
    [InlineData("sample.txt")]
    public void Xyz_Rejects_Right_Extension_With_Wrong_Content(string name)
    {
        Assert.Equal(PclFileKind.Unknown, Detect("just some text\nline two\nline three"u8.ToArray(), name));
        Assert.Equal(PclFileKind.Unknown, Detect("Name,Age,City\nAlice,30,London\nBob,25,Paris"u8.ToArray(), name));
        Assert.Equal(PclFileKind.Unknown, Detect(new byte[100], name));
    }

    [Fact]
    public void Xyz_Headerless_Needs_Recognized_Extension() =>
        Assert.Equal(PclFileKind.Unknown, Detect(SyntheticFixtures.CreateSyntheticXyz(), "sample.dat"));

    [Fact]
    public void Faro_Needs_The_Container_Signature_Not_Just_The_Extension() =>
        Assert.Equal(PclFileKind.Unknown, Detect(new byte[100], "scanner.fls"));

    [Fact]
    public void A_Generic_Compound_File_With_Another_Extension_Is_Unknown()
    {
        byte[] bytes = SyntheticFixtures.CreateSyntheticFlsContainer();
        Assert.Equal(PclFileKind.Unknown, Detect(bytes, "scanner.doc"));
        Assert.Equal(PclFileKind.Unknown, Detect(Ole2Signature.Concat(new byte[64]).ToArray(), "scanner.c3sc"));
    }

    [Fact]
    public void An_Arbitrary_Zip_Is_Not_A_Project()
    {
        byte[] zip = SyntheticFixtures.CreateZip("readme.txt", "hello");
        Assert.Equal(PclFileKind.Unknown, Detect(zip, "archive.zip"));
        Assert.Equal(PclFileKind.Unknown, Detect(SyntheticFixtures.CreateSyntheticRcpZip(), "project.zip"));
    }

    [Fact]
    public void An_Rcp_Name_On_Something_That_Is_Not_A_Zip_Is_Unknown() =>
        Assert.Equal(PclFileKind.Unknown, Detect("not an archive"u8.ToArray(), "project.rcp"));

    [Fact]
    public void A_Random_Json_File_Is_Unknown() =>
        Assert.Equal(PclFileKind.Unknown, Detect("""{ "a": 1 }"""u8.ToArray(), "data.json"));

    [Fact]
    public void A_Json_Start_Needs_The_PinPoint_Extension() =>
        Assert.Equal(PclFileKind.Unknown, Detect(SyntheticFixtures.CreateSyntheticPinPointSmf(), "project.txt"));

    [Theory]
    [InlineData("database.c3db")]
    [InlineData("cluster.c3ptx")]
    [InlineData("DATABASE.C3DB")]
    public void EdgeWise_Is_Detected_By_Extension(string name) =>
        Assert.Equal(PclFileKind.EdgeWise, Detect(new byte[16], name));

    [Theory]
    [InlineData("database.c3db")]
    [InlineData("cluster.c3ptx")]
    public void EdgeWise_Extension_Applies_To_A_Stream_Shorter_Than_The_Shortest_Signature(string name) =>
        Assert.Equal(PclFileKind.EdgeWise, Detect(new byte[2], name));

    [Fact]
    public void EdgeWise_Text_Signatures_Are_Detected_Without_Extension()
    {
        Assert.Equal(PclFileKind.EdgeWise, Detect("_Tree ( 1 1 1 ) ( 0 0 0 )"u8.ToArray(), "data.dat"));
        Assert.Equal(PclFileKind.EdgeWise, Detect("2\r\n _Tree"u8.ToArray(), "data.dat"));
    }

    [Fact]
    public void Returns_Unknown_For_Random_Bytes() =>
        Assert.Equal(PclFileKind.Unknown, Detect([0xDE, 0xAD, 0xBE, 0xEF, 0x01, 0x02, 0x03, 0x04], "test.dat"));

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public void Returns_Unknown_For_Streams_Shorter_Than_The_Shortest_Signature(int length) =>
        Assert.Equal(PclFileKind.Unknown, Detect(new byte[length], "empty.bin"));

    [Fact]
    public void Detection_Restores_The_Stream_Position()
    {
        using var ms = new MemoryStream(SyntheticFixtures.CreateSyntheticE57());
        ms.Position = 0;
        PclFile.DetectKind(ms, "sample.e57");
        Assert.Equal(0, ms.Position);
    }

    [Fact]
    public void A_Stream_That_Cannot_Seek_Is_Rejected()
    {
        using var ms = new NonSeekableStream(SyntheticFixtures.CreateSyntheticE57());
        Assert.Throws<NotSupportedException>(() => PclFile.DetectKind(ms, "sample.e57"));
    }

    [Fact]
    public void A_Missing_Path_Throws_FileNotFound()
    {
        string missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "missing.e57");
        Assert.Throws<FileNotFoundException>(() => PclFile.DetectKind(missing));
    }

    [Fact]
    public void Detects_Directory_Layouts()
    {
        using var dir = new TempDirectory();

        string faro = SyntheticFixtures.WriteFaroFolder(dir);
        Assert.Equal(PclFileKind.FaroFls, PclFile.DetectKind(faro));

        string byManifest = Path.GetDirectoryName(dir.WriteText("pin1/ScanProject.json", "{}"))!;
        Assert.Equal(PclFileKind.PinPoint, PclFile.DetectKind(byManifest));

        string bySmf = Path.GetDirectoryName(dir.WriteText("pin2/project.smf", "{}"))!;
        Assert.Equal(PclFileKind.PinPoint, PclFile.DetectKind(bySmf));

        var (eptManifest, _, _, _) = SyntheticFixtures.CreateSyntheticEpt([new(1, 2, 3)]);
        string eptDir = Path.GetDirectoryName(dir.WriteText("ept_dataset/ept.json", eptManifest))!;
        Assert.Equal(PclFileKind.Ept, PclFile.DetectKind(eptDir));

        string fakeEptDir = Path.GetDirectoryName(dir.WriteText("fake_ept/ept.json", "{}"))!;
        Assert.Equal(PclFileKind.Unknown, PclFile.DetectKind(fakeEptDir));

        string empty = dir.PathOf("empty");
        Directory.CreateDirectory(empty);
        Assert.Equal(PclFileKind.Unknown, PclFile.DetectKind(empty));
    }

    [Theory]
    [InlineData("sample.sbf")]
    [InlineData("SAMPLE.SBF")]
    [InlineData("sample.txt")]
    [InlineData("sample.dat")]
    public void Detects_Sbf_Text_Header_By_Content(string name)
    {
        var (header, _) = SyntheticFixtures.CreateSyntheticSbf();
        Assert.Equal(PclFileKind.Sbf, Detect(header, name));
    }

    [Theory]
    [InlineData("sample.sbf.data")]
    [InlineData("sample.data")]
    [InlineData("sample.bin")]
    public void Detects_Sbf_Binary_Data_By_Structure(string name)
    {
        var (_, data) = SyntheticFixtures.CreateSyntheticSbf();
        Assert.Equal(PclFileKind.Sbf, Detect(data, name));
    }

    [Theory]
    [InlineData("sample.sbf")]
    [InlineData("SAMPLE.SBF")]
    public void Sbf_Rejects_Right_Extension_With_Wrong_Content(string name)
    {
        Assert.Equal(PclFileKind.Unknown, Detect("just some text\nline two"u8.ToArray(), name));
        Assert.Equal(PclFileKind.Unknown, Detect("POINTS 100\n1 2 3"u8.ToArray(), name));
        Assert.Equal(PclFileKind.Unknown, Detect(new byte[100], name));
    }

    [Theory]
    [InlineData("sample.pnts")]
    [InlineData("SAMPLE.PNTS")]
    [InlineData("sample.bin")]
    public void Detects_Pnts_By_Signature_And_Header(string name)
    {
        byte[] pnts = SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3)]);
        Assert.Equal(PclFileKind.Tiles3d, Detect(pnts, name));
    }

    [Theory]
    [InlineData("sample.pnts")]
    [InlineData("SAMPLE.PNTS")]
    public void Pnts_Rejects_Right_Extension_With_Wrong_Content(string name)
    {
        Assert.Equal(PclFileKind.Unknown, Detect("just some random text"u8.ToArray(), name));
        Assert.Equal(PclFileKind.Unknown, Detect(new byte[100], name));
        // Wrong magic but 28 bytes
        byte[] wrongMagic = new byte[28];
        wrongMagic[0] = 0xAA;
        Assert.Equal(PclFileKind.Unknown, Detect(wrongMagic, name));
        // Right magic but corrupt header length
        byte[] badLen = SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3)]);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(badLen.AsSpan(8, 4), 999999);
        Assert.Equal(PclFileKind.Unknown, Detect(badLen, name));
    }

    [Theory]
    [InlineData("sample.glb")]
    [InlineData("SAMPLE.GLB")]
    [InlineData("sample.bin")]
    public void Detects_Glb_Point_Cloud_By_Signature_And_Mode0(string name)
    {
        byte[] glb = SyntheticFixtures.CreateSyntheticGlbPoints([new(1, 2, 3)]);
        Assert.Equal(PclFileKind.Tiles3d, Detect(glb, name));
    }

    [Theory]
    [InlineData("sample.glb")]
    [InlineData("SAMPLE.GLB")]
    public void Glb_Rejects_Right_Extension_With_Wrong_Content_Or_Mesh_Only(string name)
    {
        Assert.Equal(PclFileKind.Unknown, Detect(new byte[100], name));
        Assert.Equal(PclFileKind.Unknown, Detect("glTF not really a gltf"u8.ToArray(), name));
    }

    [Theory]
    [InlineData("tileset.json")]
    [InlineData("TILESET.JSON")]
    [InlineData("my_tileset.json")]
    public void Detects_Tileset_Json_By_Content(string name)
    {
        string json = SyntheticFixtures.CreateSyntheticTilesetJson("points.pnts");
        Assert.Equal(PclFileKind.Tiles3d, Detect(System.Text.Encoding.UTF8.GetBytes(json), name));
    }

    [Fact]
    public void Tileset_Json_Rejects_Arbitrary_Json()
    {
        Assert.Equal(PclFileKind.Unknown, Detect("{\"name\": \"John\", \"age\": 30}"u8.ToArray(), "data.json"));
    }

    [Theory]
    [InlineData("cloud.js")]
    [InlineData("CLOUD.JS")]
    [InlineData("data.js")]
    public void Detects_Potree_CloudJs(string name)
    {
        var (cloudJs, _, _) = SyntheticFixtures.CreateSyntheticPotree1x(
            [new(1, 2, 3)], new PclVector3(0.01, 0.01, 0.01), PclVector3.Zero);
        Assert.Equal(PclFileKind.Potree, Detect(System.Text.Encoding.UTF8.GetBytes(cloudJs), name));
    }

    [Theory]
    [InlineData("metadata.json")]
    [InlineData("METADATA.JSON")]
    [InlineData("meta.json")]
    public void Detects_Potree_MetadataJson(string name)
    {
        var (metaJson, _) = SyntheticFixtures.CreateSyntheticPotree2x(
            [new(1, 2, 3)], new PclVector3(0.01, 0.01, 0.01), PclVector3.Zero);
        Assert.Equal(PclFileKind.Potree, Detect(System.Text.Encoding.UTF8.GetBytes(metaJson), name));
    }

    [Fact]
    public void Detects_Potree_Hrc()
    {
        byte[] hrc = new byte[10]; // 2 valid nodes
        BinaryPrimitives.WriteUInt32LittleEndian(hrc.AsSpan(1, 4), 100);
        BinaryPrimitives.WriteUInt32LittleEndian(hrc.AsSpan(6, 4), 200);
        Assert.Equal(PclFileKind.Potree, Detect(hrc, "r.hrc"));
    }

    [Fact]
    public void Potree_Rejects_Invalid_Hrc_Or_Js()
    {
        // Not divisible by 5
        Assert.Equal(PclFileKind.Unknown, Detect(new byte[7], "r.hrc"));
        // Count too high
        byte[] badHrc = new byte[5];
        BinaryPrimitives.WriteUInt32LittleEndian(badHrc.AsSpan(1, 4), 600_000_000);
        Assert.Equal(PclFileKind.Unknown, Detect(badHrc, "r.hrc"));
        // Invalid JS/JSON
        Assert.Equal(PclFileKind.Unknown, Detect("var x = 42;"u8.ToArray(), "cloud.js"));
    }

    [Theory]
    [InlineData("ept.json")]
    [InlineData("EPT.JSON")]
    [InlineData("manifest.json")]
    public void Detects_Ept_Json_By_Content(string name)
    {
        var (manifest, _, _, _) = SyntheticFixtures.CreateSyntheticEpt([new(1, 2, 3)]);
        Assert.Equal(PclFileKind.Ept, Detect(System.Text.Encoding.UTF8.GetBytes(manifest), name));
    }

    [Fact]
    public void Ept_Rejects_Invalid_Manifest()
    {
        // Not JSON
        Assert.Equal(PclFileKind.Unknown, Detect("not json"u8.ToArray(), "ept.json"));
        // Empty object
        Assert.Equal(PclFileKind.Unknown, Detect("{}"u8.ToArray(), "ept.json"));
        // Missing schema
        Assert.Equal(PclFileKind.Unknown, Detect("{\"bounds\":[0,0,0,1,1,1],\"dataType\":\"binary\"}"u8.ToArray(), "ept.json"));
        // Wrong data type
        Assert.Equal(PclFileKind.Unknown, Detect("{\"bounds\":[0,0,0,1,1,1],\"dataType\":\"custom\",\"schema\":[]}"u8.ToArray(), "ept.json"));
    }

    [Fact]
    public void Detects_Files_On_Disk_The_Same_Way()
    {
        using var dir = new TempDirectory();
        Assert.Equal(PclFileKind.E57, PclFile.DetectKind(dir.Write("a.e57", SyntheticFixtures.CreateSyntheticE57())));
        Assert.Equal(PclFileKind.Unknown, PclFile.DetectKind(dir.Write("zero.fls", new byte[100])));
        Assert.Equal(PclFileKind.Tiles3d, PclFile.DetectKind(dir.Write("points.pnts", SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3)]))));
        Assert.Equal(PclFileKind.Tiles3d, PclFile.DetectKind(dir.Write("model.glb", SyntheticFixtures.CreateSyntheticGlbPoints([new(1, 2, 3)]))));
        Assert.Equal(PclFileKind.Tiles3d, PclFile.DetectKind(dir.WriteText("tileset.json", SyntheticFixtures.CreateSyntheticTilesetJson("points.pnts"))));
        // Directory with tileset.json
        Assert.Equal(PclFileKind.Tiles3d, PclFile.DetectKind(dir.Root));

        // Potree directory and ancestor .bin
        using var potreeDir = new TempDirectory();
        var (cloudJs, rBin, rHrc) = SyntheticFixtures.CreateSyntheticPotree1x([new(1, 2, 3)], new PclVector3(0.01, 0.01, 0.01), PclVector3.Zero);
        potreeDir.WriteText("cloud.js", cloudJs);
        string dataR = Path.Combine(potreeDir.Root, "data", "r");
        Directory.CreateDirectory(dataR);
        string binPath = Path.Combine(dataR, "r.bin");
        File.WriteAllBytes(binPath, rBin);

        Assert.Equal(PclFileKind.Potree, PclFile.DetectKind(potreeDir.Root));
        Assert.Equal(PclFileKind.Potree, PclFile.DetectKind(binPath));

        // EPT manifest and directory
        using var eptDir = new TempDirectory();
        var (eptJson, _, _, _) = SyntheticFixtures.CreateSyntheticEpt([new(1, 2, 3)]);
        string eptFile = eptDir.WriteText("ept.json", eptJson);
        Assert.Equal(PclFileKind.Ept, PclFile.DetectKind(eptFile));
        Assert.Equal(PclFileKind.Ept, PclFile.DetectKind(eptDir.Root));
        string badEptFile = eptDir.WriteText("sub/ept.json", "{}");
        Assert.Equal(PclFileKind.Unknown, PclFile.DetectKind(badEptFile));
        Assert.Equal(PclFileKind.Unknown, PclFile.DetectKind(Path.GetDirectoryName(badEptFile)!));

        // PTG binary and index
        using var ptgDir = new TempDirectory();
        string ptgBin = ptgDir.Write("scan.ptg", SyntheticFixtures.CreateSyntheticPtgBinary());
        Assert.Equal(PclFileKind.LeicaPtg, PclFile.DetectKind(ptgBin));
        string ptgIdx = ptgDir.Write("index.ptg", SyntheticFixtures.CreateSyntheticPtgIndex(["scan.ptg"]));
        Assert.Equal(PclFileKind.LeicaPtg, PclFile.DetectKind(ptgIdx));
        string badPtg = ptgDir.WriteText("bad.ptg", "Not a ptg file");
        Assert.Equal(PclFileKind.Unknown, PclFile.DetectKind(badPtg));
    }

    [Fact]
    public void Detects_Binary_Ptg_In_Various_Extensions_And_Streams()
    {
        byte[] ptgBytes = SyntheticFixtures.CreateSyntheticPtgBinary();
        Assert.Equal(PclFileKind.LeicaPtg, Detect(ptgBytes, "scan.ptg"));
        Assert.Equal(PclFileKind.LeicaPtg, Detect(ptgBytes, "scan.dat"));
        using var ms = new MemoryStream(ptgBytes);
        Assert.Equal(PclFileKind.LeicaPtg, PclFile.DetectKind(ms));
    }

    [Fact]
    public void Detects_Ascii_Ptg_Index_With_Ptg_Extension()
    {
        byte[] idxBytes = SyntheticFixtures.CreateSyntheticPtgIndex(["scan1.ptg", "scan2.ptg"]);
        Assert.Equal(PclFileKind.LeicaPtg, Detect(idxBytes, "project.ptg"));
        // Without .ptg extension, an index file is not LeicaPtg
        Assert.NotEqual(PclFileKind.LeicaPtg, Detect(idxBytes, "project.txt"));
    }

    [Fact]
    public void Rejects_Invalid_Content_With_Ptg_Extension()
    {
        // Corrupt magic
        byte[] corruptMagic = SyntheticFixtures.CreateSyntheticPtgBinary(corruptMagic: true);
        Assert.Equal(PclFileKind.Unknown, Detect(corruptMagic, "scan.ptg"));

        // Random binary data
        byte[] randomBin = [0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08];
        Assert.Equal(PclFileKind.Unknown, Detect(randomBin, "random.ptg"));

        // Plain text that is not a PTG index
        byte[] plainText = "Hello world\nThis is not a ptg"u8.ToArray();
        Assert.Equal(PclFileKind.Unknown, Detect(plainText, "text.ptg"));
    }

    [Theory]
    [InlineData("scan.bin")]
    [InlineData("SCAN.BIN")]
    [InlineData("scan.dat")]
    public void Detects_Cc_Bin_By_Signature(string name)
    {
        byte[] bytes = SyntheticFixtures.CreateSyntheticCcBin([new CcBinSamplePoint(1, 2, 3)]);
        Assert.Equal(PclFileKind.CcBin, Detect(bytes, name));

        using var ms = new MemoryStream(bytes);
        Assert.Equal(PclFileKind.CcBin, PclFile.DetectKind(ms));
    }

    [Fact]
    public void Cc_Bin_Needs_The_Signature_Not_Just_The_Extension()
    {
        byte[] randomBin = [0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08];
        Assert.Equal(PclFileKind.Unknown, Detect(randomBin, "random.bin"));
    }

    [Fact]
    public void Detects_Cc_Bin_File_Path()
    {
        using var tempDir = new TempDirectory();
        byte[] bytes = SyntheticFixtures.CreateSyntheticCcBin([new CcBinSamplePoint(10, 20, 30)]);
        string binPath = tempDir.Write("test.bin", bytes);
        Assert.Equal(PclFileKind.CcBin, PclFile.DetectKind(binPath));

        string badBin = tempDir.Write("bad.bin", [0x00, 0x01, 0x02, 0x03]);
        Assert.Equal(PclFileKind.Unknown, PclFile.DetectKind(badBin));
    }

    [Fact]
    public void Potree_Node_With_Cc_Magic_Coordinates_Is_Detected_As_Potree_Near_Manifest()
    {
        using var tempDir = new TempDirectory();
        const double scale = 0.001;
        var (manifest, data, hierarchy) = SyntheticFixtures.CreateSyntheticPotree1x(
            [new(0x32424343 * scale, 47 * scale, 257 * scale), new(0, 100 * scale, 0)],
            new PclVector3(scale, scale, scale), PclVector3.Zero, hasColors: false, normalType: "",
            hasIntensity: false, hasClassification: false);
        tempDir.WriteText("cloud.js", manifest);
        tempDir.WriteText("data/r/metadata.json", "{}");
        tempDir.Write("data/r/r.hrc", hierarchy);
        string rBinPath = tempDir.Write("data/r/r.bin", data);

        Assert.Equal(PclFileKind.CcBin, Detect(data, "r.bin"));
        Assert.Equal(PclFileKind.Potree, PclFile.DetectKind(rBinPath));
        using var doc = PclFile.Open(rBinPath);
        Assert.Equal(2, doc.ReadAllPoints().Count());
    }

    [Theory]
    [InlineData("metadata.json")]
    [InlineData("cloud.js")]
    public void Unrelated_Manifest_Does_Not_Hide_Cc_Bin(string manifestName)
    {
        using var dir = new TempDirectory();
        dir.WriteText(manifestName, "{}");
        string path = dir.Write("cloud.bin", SyntheticFixtures.CreateSyntheticCcBin([new(1, 2, 3)]));

        using var doc = PclFile.Open(path);
        Assert.Equal(PclFileKind.CcBin, doc.Kind);
        Assert.Single(doc.ReadAllPoints());
    }

    private sealed class NonSeekableStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }
}
