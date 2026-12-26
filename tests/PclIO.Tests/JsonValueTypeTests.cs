using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;
using PclIO.Formats.Ept;
using PclIO.Formats.Potree;
using PclIO.Formats.Tiles3d;
using Xunit;

namespace PclIO.Tests;

/// <summary>JSON manifests whose values have the wrong JSON type are corrupt data, reported as InvalidDataException.</summary>
public class JsonValueTypeTests
{
    private static string Edit(string json, Action<JsonNode> edit)
    {
        var node = JsonNode.Parse(json)!;
        edit(node);
        return node.ToJsonString();
    }

    private static void AssertCorrupt(Action read) => Assert.IsType<InvalidDataException>(Record.Exception(read));

    [Theory]
    [InlineData("asset", "version", "1")]
    [InlineData("root", "transform", "[\"x\",0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1]")]
    [InlineData("content", "uri", "5")]
    public void Tileset_Rejects_A_Value_Of_The_Wrong_Type(string owner, string property, string value)
    {
        using var dir = new TempDirectory();
        dir.Write("tile.pnts", SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3)]));
        string tileset = SyntheticFixtures.CreateSyntheticTilesetJson("tile.pnts");
        Assert.Single(Tiles3dDocument.Open(dir.WriteText("good.json", tileset)).ReadAllPoints());

        string edited = Edit(tileset, json =>
        {
            JsonNode target = owner switch
            {
                "asset" => json["asset"]!,
                "root" => json["root"]!,
                _ => json["root"]!["content"]!,
            };
            target[property] = JsonNode.Parse(value);
        });

        AssertCorrupt(() => Tiles3dDocument.Open(dir.WriteText("tileset.json", edited)).ReadAllPoints().ToList());
    }

    // A PNTS tile with its feature table JSON replaced, padded to 8 bytes as the writer pads it
    private static byte[] EditPntsFeatureTable(byte[] pnts, Action<JsonNode> edit)
    {
        int ftJsonLength = BinaryPrimitives.ReadInt32LittleEndian(pnts.AsSpan(12));
        var json = JsonNode.Parse(pnts.AsSpan(28, ftJsonLength))!;
        edit(json);
        byte[] text = Encoding.UTF8.GetBytes(json.ToJsonString());
        int padded = (28 + text.Length + 7) / 8 * 8 - 28;
        byte[] rest = pnts[(28 + ftJsonLength)..];
        var result = new byte[28 + padded + rest.Length];
        pnts.AsSpan(0, 28).CopyTo(result);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(8), result.Length);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(12), padded);
        result.AsSpan(28, padded).Fill((byte)' ');
        text.CopyTo(result, 28);
        rest.CopyTo(result, 28 + padded);
        return result;
    }

    [Theory]
    [InlineData("RTC_CENTER", "[\"a\",0,0]")]
    [InlineData("CONSTANT_RGBA", "[255,0,0,\"x\"]")]
    [InlineData("CONSTANT_RGBA", "[255,0,0,0.5]")]
    [InlineData("CONSTANT_RGBA", "[255,0,0,300]")]
    public void Pnts_Rejects_A_Feature_Table_Value_Of_The_Wrong_Type(string property, string value)
    {
        using var dir = new TempDirectory();
        byte[] pnts = SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3)]);
        Assert.Single(Tiles3dDocument.Open(dir.Write("good.pnts", EditPntsFeatureTable(pnts, _ => { }))).ReadAllPoints());

        byte[] edited = EditPntsFeatureTable(pnts, json => json[property] = JsonNode.Parse(value));

        AssertCorrupt(() => Tiles3dDocument.Open(dir.Write("tile.pnts", edited)).ReadAllPoints().ToList());
    }

    [Theory]
    [InlineData("points", "\"many\"")]
    [InlineData("points", "1.5")]
    [InlineData("version", "2")]
    [InlineData("name", "[]")]
    public void Potree2_Rejects_A_Metadata_Value_Of_The_Wrong_Type(string property, string value)
    {
        using var dir = new TempDirectory();
        var (metadata, record) = SyntheticFixtures.CreateSyntheticPotree2x([new(1, 2, 3)], PclVector3.One, PclVector3.Zero);
        dir.Write("octree.bin", record);
        Assert.Single(PotreeDocument.Open(dir.WriteText("metadata.json", metadata)).ReadAllPoints());

        string edited = Edit(metadata, json => json[property] = JsonNode.Parse(value));

        AssertCorrupt(() => PotreeDocument.Open(dir.WriteText("metadata.json", edited)).ReadAllPoints().ToList());
    }

    [Fact]
    public void Potree1_Rejects_A_Bounding_Box_That_Is_Not_Numbers()
    {
        using var dir = new TempDirectory();
        var (cloudJs, record, _) = SyntheticFixtures.CreateSyntheticPotree1x([new(1, 2, 3)], PclVector3.One, PclVector3.Zero);
        dir.Write("data/r/r.bin", record);
        Assert.Single(PotreeDocument.Open(dir.WriteText("cloud.js", cloudJs)).ReadAllPoints());

        string edited = Edit(cloudJs, json => json["boundingBox"]!["lx"] = "zero");

        AssertCorrupt(() => PotreeDocument.Open(dir.WriteText("cloud.js", edited)).ReadAllPoints().ToList());
    }

    [Theory]
    [InlineData("span", "1.5")]
    [InlineData("points", "\"3\"")]
    [InlineData("version", "1")]
    public void Ept_Rejects_A_Manifest_Value_Of_The_Wrong_Type(string property, string value)
    {
        using var dir = new TempDirectory();
        var (manifest, hierarchy, data, ext) = SyntheticFixtures.CreateSyntheticEpt([new(1, 2, 3)], dataType: "binary");
        dir.WriteText("ept-hierarchy/0-0-0-0.json", hierarchy);
        dir.Write($"ept-data/0-0-0-0.{ext}", data);
        Assert.Single(EptDocument.Open(dir.WriteText("ept.json", manifest)).ReadAllPoints());

        string edited = Edit(manifest, json => json[property] = JsonNode.Parse(value));

        AssertCorrupt(() => EptDocument.Open(dir.WriteText("ept.json", edited)).ReadAllPoints().ToList());
    }

    [Theory]
    [InlineData("{\"0-0-0-0\":\"one\"}")]
    [InlineData("{\"0-0-0-0\":1.5}")]
    [InlineData("{\"0-0-0-0\":")]
    public void Ept_Rejects_A_Hierarchy_Page_With_A_Count_Of_The_Wrong_Type_Or_Broken_Json(string page)
    {
        using var dir = new TempDirectory();
        var (manifest, _, data, ext) = SyntheticFixtures.CreateSyntheticEpt([new(1, 2, 3)], dataType: "binary");
        dir.WriteText("ept-hierarchy/0-0-0-0.json", page);
        dir.Write($"ept-data/0-0-0-0.{ext}", data);

        AssertCorrupt(() => EptDocument.Open(dir.WriteText("ept.json", manifest)).ReadAllPoints().ToList());
    }

    private static void AssertCorruptThroughBothOpeners(string path, Func<string, PclDocument> typed)
    {
        AssertCorrupt(() => typed(path).ReadAllPoints().ToList());
        AssertCorrupt(() => PclFile.Open(path).ReadAllPoints().ToList());
    }

    [Theory]
    [InlineData("asset", "[]")]
    [InlineData("root", "\"tile\"")]
    [InlineData("geometricError", "\"big\"")]
    [InlineData("geometricError", "1e400")]
    public void Tileset_Rejects_A_Top_Level_Element_Of_The_Wrong_Kind(string property, string value)
    {
        using var dir = new TempDirectory();
        dir.Write("tile.pnts", SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3)]));
        string edited = Edit(SyntheticFixtures.CreateSyntheticTilesetJson("tile.pnts"), json => json[property] = JsonNode.Parse(value));

        AssertCorruptThroughBothOpeners(dir.WriteText("tileset.json", edited), p => Tiles3dDocument.Open(p));
    }

    [Theory]
    [InlineData("\"[1,0,0,0, 0,1,0,0, 0,0,1,0, 100,0,0,1]\"")]
    [InlineData("[1,0,0,0, 0,1,0,0, 0,0,1,0, 100,0,0]")]
    [InlineData("[1,0,0,0, 0,1,0,0, 0,0,1,0, 1e400,0,0,1]")]
    public void Tileset_Rejects_A_Present_Transform_Of_The_Wrong_Shape(string transform)
    {
        using var dir = new TempDirectory();
        dir.Write("tile.pnts", SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3)]));
        string tileset = SyntheticFixtures.CreateSyntheticTilesetJson("tile.pnts");
        string moved = Edit(tileset, json => json["root"]!["transform"] = JsonNode.Parse("[1,0,0,0, 0,1,0,0, 0,0,1,0, 100,0,0,1]"));
        Assert.Equal(101, Assert.Single(Tiles3dDocument.Open(dir.WriteText("moved.json", moved)).ReadAllPoints()).X, 6);
        Assert.Equal(1, Assert.Single(Tiles3dDocument.Open(dir.WriteText("plain.json", tileset)).ReadAllPoints()).X, 6);

        string edited = Edit(tileset, json => json["root"]!["transform"] = JsonNode.Parse(transform));

        AssertCorruptThroughBothOpeners(dir.WriteText("tileset.json", edited), p => Tiles3dDocument.Open(p));
    }

    [Theory]
    [InlineData("POINTS_LENGTH", "\"1\"")]
    [InlineData("RTC_CENTER", "[1e400,0,0]")]
    [InlineData("RTC_CENTER", "\"0 0 0\"")]
    [InlineData("POSITION", "{\"byteOffset\":\"0\"}")]
    public void Pnts_Rejects_A_Count_Offset_Or_Centre_Of_The_Wrong_Kind(string property, string value)
    {
        using var dir = new TempDirectory();
        byte[] pnts = SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3)]);
        byte[] centred = EditPntsFeatureTable(pnts, json => json["RTC_CENTER"] = JsonNode.Parse("[10,0,0]"));
        Assert.Equal(11, Assert.Single(Tiles3dDocument.Open(dir.Write("centred.pnts", centred)).ReadAllPoints()).X, 6);

        byte[] edited = EditPntsFeatureTable(pnts, json => json[property] = JsonNode.Parse(value));

        AssertCorruptThroughBothOpeners(dir.Write("tile.pnts", edited), p => Tiles3dDocument.Open(p));
    }

    [Theory]
    [InlineData("\\uD800", false)]
    [InlineData("\\u0031.0", true)]
    public void Manifests_Reject_A_String_That_Is_Not_Valid_Text(string escapedVersion, bool valid)
    {
        using var dir = new TempDirectory();
        dir.Write("tile.pnts", SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3)]));
        string tileset = Edit(SyntheticFixtures.CreateSyntheticTilesetJson("tile.pnts"), json => json["asset"]!["version"] = "VERSION");
        string tilesetPath = dir.WriteText("tileset.json", tileset.Replace("VERSION", escapedVersion, StringComparison.Ordinal));

        var (cloudJs, record, _) = SyntheticFixtures.CreateSyntheticPotree1x([new(1, 2, 3)], PclVector3.One, PclVector3.Zero);
        dir.Write("potree/data/r/r.bin", record);
        string cloud = Edit(cloudJs, json => json["version"] = "VERSION");
        string cloudPath = dir.WriteText("potree/cloud.js", cloud.Replace("VERSION", escapedVersion, StringComparison.Ordinal));

        if (valid)
        {
            Assert.Single(PclFile.Open(tilesetPath).ReadAllPoints());
            Assert.Single(PclFile.Open(cloudPath).ReadAllPoints());
            return;
        }

        AssertCorruptThroughBothOpeners(tilesetPath, p => Tiles3dDocument.Open(p));
        AssertCorruptThroughBothOpeners(cloudPath, p => PotreeDocument.Open(p));
    }

    [Fact]
    public void Potree1_Rejects_A_Spacing_That_Is_Not_A_Number()
    {
        using var dir = new TempDirectory();
        var (cloudJs, record, _) = SyntheticFixtures.CreateSyntheticPotree1x([new(1, 2, 3)], PclVector3.One, PclVector3.Zero);
        dir.Write("data/r/r.bin", record);

        string edited = Edit(cloudJs, json => json["spacing"] = "wide");

        AssertCorruptThroughBothOpeners(dir.WriteText("cloud.js", edited), p => PotreeDocument.Open(p));
    }

    [Fact]
    public void Potree2_Rejects_A_Version_That_Is_Not_A_String_Through_File_Detection()
    {
        using var dir = new TempDirectory();
        var (metadata, record) = SyntheticFixtures.CreateSyntheticPotree2x([new(1, 2, 3)], PclVector3.One, PclVector3.Zero);
        dir.Write("octree.bin", record);
        Assert.Single(PclFile.Open(dir.WriteText("metadata.json", metadata)).ReadAllPoints());

        string edited = Edit(metadata, json => json["version"] = 2);

        AssertCorruptThroughBothOpeners(dir.WriteText("metadata.json", edited), p => PotreeDocument.Open(p));
        Assert.Throws<NotSupportedException>(() => PclFile.Open(dir.WriteText("other.json", edited)));
    }

    [Fact]
    public void Error_For_A_Large_Value_Of_The_Wrong_Type_Stays_Short()
    {
        using var dir = new TempDirectory();
        var (metadata, record) = SyntheticFixtures.CreateSyntheticPotree2x([new(1, 2, 3)], PclVector3.One, PclVector3.Zero);
        dir.Write("octree.bin", record);
        string edited = Edit(metadata, json => json["points"] = new string('x', 1 << 20));

        var error = Assert.IsType<InvalidDataException>(Record.Exception(() => PotreeDocument.Open(dir.WriteText("metadata.json", edited))));
        Assert.True(error.Message.Length < 200, error.Message);
        Assert.Contains("a string", error.Message, StringComparison.Ordinal);
    }
}
