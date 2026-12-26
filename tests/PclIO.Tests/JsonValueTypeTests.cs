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
}
