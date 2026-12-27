using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;
using PclIO.Formats.Ept;
using PclIO.Internal;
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
    [InlineData("asset", "version", "null")]
    [InlineData("content", "uri", "5")]
    [InlineData("content", "uri", "null")]
    [InlineData("content", "url", "null")]
    [InlineData("root", "content", "\"tile.pnts\"")]
    [InlineData("root", "contents", "{}")]
    [InlineData("root", "contents", "[\"tile.pnts\"]")]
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
            if (property == "url") target.AsObject().Remove("uri");
            if (property == "contents") target.AsObject().Remove("content");
            target[property] = JsonNode.Parse(value);
        });

        AssertCorruptThroughBothOpeners(dir.WriteText("tileset.json", edited), p => Tiles3dDocument.Open(p));

        // A tile with no content at all is still read past
        string empty = Edit(tileset, json => json["root"]!.AsObject().Remove("content"));
        Assert.Empty(Tiles3dDocument.Open(dir.WriteText("empty.json", empty)).ReadAllPoints());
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

    private static byte[] EditPntsBatchTable(byte[] pnts, Action<JsonNode> edit) => ReplacePntsBatchTable(pnts, json =>
    {
        edit(json);
        return json;
    });

    private static byte[] ReplacePntsBatchTable(byte[] pnts, Func<JsonNode, JsonNode> replace)
    {
        int ftJsonLength = BinaryPrimitives.ReadInt32LittleEndian(pnts.AsSpan(12));
        int ftBinLength = BinaryPrimitives.ReadInt32LittleEndian(pnts.AsSpan(16));
        int btJsonLength = BinaryPrimitives.ReadInt32LittleEndian(pnts.AsSpan(20));
        int start = 28 + ftJsonLength + ftBinLength;
        var json = replace(JsonNode.Parse(pnts.AsSpan(start, btJsonLength))!);
        byte[] text = Encoding.UTF8.GetBytes(json.ToJsonString());
        int padded = (start + text.Length + 7) / 8 * 8 - start;
        byte[] rest = pnts[(start + btJsonLength)..];
        var result = new byte[start + padded + rest.Length];
        pnts.AsSpan(0, start).CopyTo(result);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(8), result.Length);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(20), padded);
        result.AsSpan(start, padded).Fill((byte)' ');
        text.CopyTo(result, start);
        rest.CopyTo(result, start + padded);
        return result;
    }

    // A PNTS tile with its batch table binary replaced, padded to 8 bytes
    private static byte[] ReplacePntsBatchBinary(byte[] pnts, byte[] binary)
    {
        int ftJsonLength = BinaryPrimitives.ReadInt32LittleEndian(pnts.AsSpan(12));
        int ftBinLength = BinaryPrimitives.ReadInt32LittleEndian(pnts.AsSpan(16));
        int btJsonLength = BinaryPrimitives.ReadInt32LittleEndian(pnts.AsSpan(20));
        int start = 28 + ftJsonLength + ftBinLength + btJsonLength;
        int padded = (binary.Length + 7) / 8 * 8;
        var result = new byte[start + padded];
        pnts.AsSpan(0, start).CopyTo(result);
        binary.CopyTo(result, start);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(8), result.Length);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(24), padded);
        return result;
    }

    [Theory]
    [InlineData("\"0\"")]
    [InlineData("0.5")]
    [InlineData("null")]
    public void Pnts_Rejects_A_Batch_Table_Offset_Of_The_Wrong_Kind(string offset)
    {
        using var dir = new TempDirectory();
        byte[] pnts = SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3, Intensity: 0.5f)], hasIntensity: true, intensityBinary: true);
        Assert.Equal(0.5f, Assert.Single(PclFile.Open(dir.Write("plain.pnts", pnts)).ReadAllPoints()).Intensity);

        byte[] edited = EditPntsBatchTable(pnts, json => json["Intensity"]!["byteOffset"] = JsonNode.Parse(offset));

        AssertCorruptThroughBothOpeners(dir.Write("tile.pnts", edited), p => Tiles3dDocument.Open(p));
    }

    [Fact]
    public void Pnts_Rejects_A_Null_Component_Type_For_A_Binary_Batch_Property()
    {
        using var dir = new TempDirectory();
        byte[] pnts = SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3, Intensity: 0.5f)], hasIntensity: true, intensityBinary: true);
        Assert.Equal(0.5f, Assert.Single(Tiles3dDocument.Open(dir.Write("plain.pnts", pnts)).ReadAllPoints()).Intensity);

        byte[] edited = EditPntsBatchTable(pnts, json => json["Intensity"]!["componentType"] = null);
        AssertCorruptThroughBothOpeners(dir.Write("tile.pnts", edited), p => Tiles3dDocument.Open(p));
    }

    [Theory]
    [InlineData("name")]
    [InlineData("type")]
    public void Ept_Rejects_A_Null_Dimension_Name_Or_Type(string field)
    {
        // A null type was read as unsigned, so a negative coordinate came back as a large positive one
        using var dir = new TempDirectory();
        var (manifest, hierarchy, data, ext) = SyntheticFixtures.CreateSyntheticEpt([new(-1, 2, 3)], dataType: "binary");
        dir.WriteText("ept-hierarchy/0-0-0-0.json", hierarchy);
        dir.Write($"ept-data/0-0-0-0.{ext}", data);
        Assert.True(Assert.Single(EptDocument.Open(dir.WriteText("ept.json", manifest)).ReadAllPoints()).X < 0);

        string edited = Edit(manifest, json => json["schema"]![0]![field] = null);
        AssertCorruptThroughBothOpeners(dir.WriteText("ept.json", edited), p => EptDocument.Open(p));
    }

    [Theory]
    [InlineData("version")]
    [InlineData("octreeDir")]
    public void Potree1_Rejects_A_Null_Version_Or_Octree_Folder(string property)
    {
        // A null version was read as 1.0, whose nodes are placed by another convention
        using var dir = new TempDirectory();
        var (cloudJs, record, _) = SyntheticFixtures.CreateSyntheticPotree1x([new(3, 2, 1)], PclVector3.One, PclVector3.Zero);
        dir.Write("data/r/r.bin", record);
        Assert.Single(PotreeDocument.Open(dir.WriteText("cloud.js", cloudJs)).ReadAllPoints());

        AssertCorruptThroughBothOpeners(dir.WriteText("cloud.js", Edit(cloudJs, json => json[property] = null)), p => PotreeDocument.Open(p));
    }

    [Fact]
    public void Potree2_Keeps_The_Message_For_A_Long_Unsupported_Version_Short()
    {
        using var dir = new TempDirectory();
        var (metadata, record) = SyntheticFixtures.CreateSyntheticPotree2x([new(1, 2, 3)], PclVector3.One, PclVector3.Zero);
        dir.Write("octree.bin", record);
        string path = dir.WriteText("metadata.json", Edit(metadata, json => json["version"] = "3." + new string('x', 1 << 20)));
        foreach (Func<string, PclDocument> open in new Func<string, PclDocument>[] { p => PotreeDocument.Open(p), p => PclFile.Open(p) })
        {
            var error = Assert.IsType<NotSupportedException>(Record.Exception(() => open(path).ReadAllPoints().ToList()));
            Assert.True(error.Message.Length < 500, $"message of {error.Message.Length} characters");
        }
    }

    [Theory]
    [InlineData("schema")]
    [InlineData("bounds")]
    [InlineData("dataType")]
    public void Ept_Manifest_With_One_Damaged_Member_Is_Recognized_And_Reported(string member)
    {
        using var dir = new TempDirectory();
        var (manifest, hierarchy, data, ext) = SyntheticFixtures.CreateSyntheticEpt([new(1, 2, 3)], dataType: "binary");
        dir.WriteText("ept-hierarchy/0-0-0-0.json", hierarchy);
        dir.Write($"ept-data/0-0-0-0.{ext}", data);
        string edited = Edit(manifest, json => json[member] = member == "dataType" ? 5 : "damaged");
        AssertCorruptThroughBothOpeners(dir.WriteText("ept.json", edited), p => EptDocument.Open(p));

        // The same with a long description, so detection reads only the start of the file
        string longer = Edit(edited, json => json["description"] = new string('d', 70_000));
        AssertCorruptThroughBothOpeners(dir.WriteText("ept.json", longer), p => EptDocument.Open(p));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_File_Named_Ept_Json_Is_Not_Taken_For_A_Manifest_By_Words_Inside_Its_Values(bool longFile)
    {
        using var dir = new TempDirectory();
        var json = new JsonObject { ["fields"] = new JsonArray("bounds", "schema", "dataType", "binary") };
        if (longFile) json["description"] = new string('d', 70_000);
        string path = dir.WriteText("ept.json", json.ToJsonString());
        Assert.Equal(PclFileKind.Unknown, PclFile.DetectKind(path));
        Assert.Throws<NotSupportedException>(() => PclFile.Open(path));

        // A real manifest past 64 KiB is still recognized
        var (manifest, hierarchy, data, ext) = SyntheticFixtures.CreateSyntheticEpt([new(1, 2, 3)], dataType: "binary");
        dir.WriteText("ept-hierarchy/0-0-0-0.json", hierarchy);
        dir.Write($"ept-data/0-0-0-0.{ext}", data);
        string real = longFile ? Edit(manifest, m => m["description"] = new string('d', 70_000)) : manifest;
        Assert.Single(PclFile.Open(dir.WriteText("ept.json", real)).ReadAllPoints());
    }

    [Theory]
    [InlineData("RTC_CENTER", "[\"a\",0,0]")]
    [InlineData("CONSTANT_RGBA", "[255,0,0,\"x\"]")]
    [InlineData("CONSTANT_RGBA", "[255,0,0,0.5]")]
    [InlineData("CONSTANT_RGBA", "[255,0,0,300]")]
    [InlineData("CONSTANT_RGBA", "[255,0,0]")]
    [InlineData("CONSTANT_RGBA", "\"red\"")]
    [InlineData("RGB", "5")]
    [InlineData("NORMAL", "[0,0,1]")]
    public void Pnts_Rejects_A_Feature_Table_Value_Of_The_Wrong_Type(string property, string value)
    {
        using var dir = new TempDirectory();
        byte[] pnts = SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3)]);
        Assert.Single(Tiles3dDocument.Open(dir.Write("good.pnts", EditPntsFeatureTable(pnts, _ => { }))).ReadAllPoints());

        byte[] edited = EditPntsFeatureTable(pnts, json => json[property] = JsonNode.Parse(value));

        AssertCorruptThroughBothOpeners(dir.Write("tile.pnts", edited), p => Tiles3dDocument.Open(p));
    }

    [Fact]
    public void Pnts_Reads_A_Constant_Colour_Of_Four_Bytes()
    {
        using var dir = new TempDirectory();
        byte[] pnts = SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3)]);
        Assert.Null(Assert.Single(Tiles3dDocument.Open(dir.Write("plain.pnts", pnts)).ReadAllPoints()).Color);
        byte[] red = EditPntsFeatureTable(pnts, json => json["CONSTANT_RGBA"] = JsonNode.Parse("[255,0,0,128]"));
        foreach (Func<string, PclDocument> open in new Func<string, PclDocument>[] { p => Tiles3dDocument.Open(p), p => PclFile.Open(p) })
        {
            var color = Assert.Single(open(dir.Write("red.pnts", red)).ReadAllPoints()).Color;
            Assert.Equal(new PclColor(255, 0, 0, 128), color);
        }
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

    [Theory]
    [InlineData("boundingBox")]
    [InlineData("tightBoundingBox")]
    public void Potree1_Rejects_A_Present_Bounding_Box_That_Is_Not_An_Object(string property)
    {
        // The box's minimum places the points, so a box that is not read moves them
        using var dir = new TempDirectory();
        var (cloudJs, record, _) = SyntheticFixtures.CreateSyntheticPotree1x([new(3, 2, 1)], PclVector3.One, PclVector3.Zero);
        dir.Write("data/r/r.bin", record);
        string placed = Edit(cloudJs, json => json["boundingBox"]!["lx"] = 100);
        double x = Assert.Single(PotreeDocument.Open(dir.WriteText("cloud.js", placed)).ReadAllPoints()).X;
        Assert.Equal(x, Assert.Single(PclFile.Open(dir.WriteText("cloud.js", placed)).ReadAllPoints()).X);
        Assert.True(x >= 100, $"X = {x}");

        AssertCorruptThroughBothOpeners(dir.WriteText("cloud.js", Edit(placed, json => json[property] = "box")), p => PotreeDocument.Open(p));
    }

    [Fact]
    public void Potree2_Rejects_A_Present_Bounding_Box_Of_The_Wrong_Shape()
    {
        using var dir = new TempDirectory();
        var (metadata, record) = SyntheticFixtures.CreateSyntheticPotree2x([new(1, 2, 3)], PclVector3.One, PclVector3.Zero);
        dir.Write("octree.bin", record);
        Assert.Single(PotreeDocument.Open(dir.WriteText("metadata.json", metadata)).ReadAllPoints());
        foreach (string box in new[] { "\"box\"", "{\"min\":[0,0],\"max\":[1,1,1]}", "{\"min\":\"0\",\"max\":[1,1,1]}" })
            AssertCorruptThroughBothOpeners(dir.WriteText("metadata.json", Edit(metadata, json => json["boundingBox"] = JsonNode.Parse(box))), p => PotreeDocument.Open(p));
    }

    [Theory]
    [InlineData("5", "corrupt")]
    [InlineData("\"\\uD800\"", "corrupt")]
    [InlineData("\"lz4\"", "unsupported")]
    public void Ept_Reports_A_Data_Type_That_Is_Not_Text_Or_Unknown_Through_Both_Openers(string dataType, string outcome)
    {
        using var dir = new TempDirectory();
        var (manifest, hierarchy, data, ext) = SyntheticFixtures.CreateSyntheticEpt([new(1, 2, 3)], dataType: "binary");
        dir.WriteText("ept-hierarchy/0-0-0-0.json", hierarchy);
        dir.Write($"ept-data/0-0-0-0.{ext}", data);
        Assert.Single(PclFile.Open(dir.WriteText("ept.json", manifest)).ReadAllPoints());

        string edited = Edit(manifest, json => json["dataType"] = "TYPE").Replace("\"TYPE\"", dataType, StringComparison.Ordinal);
        string path = dir.WriteText("ept.json", edited);
        foreach (Func<string, PclDocument> open in new Func<string, PclDocument>[] { p => EptDocument.Open(p), p => PclFile.Open(p) })
        {
            var error = Record.Exception(() => open(path).ReadAllPoints().ToList());
            if (outcome == "corrupt") Assert.IsType<InvalidDataException>(error);
            else Assert.IsType<NotSupportedException>(error);
        }

        // A JSON file with another name that names no data type the reader reads is no EPT manifest
        Assert.Throws<NotSupportedException>(() => PclFile.Open(dir.WriteText("other.json", edited)));
    }

    [Fact]
    public void Potree2_Keeps_A_Recognized_Ancestor_Manifest_Over_A_Nearer_Malformed_One()
    {
        using var dir = new TempDirectory();
        var (metadata, record) = SyntheticFixtures.CreateSyntheticPotree2x([new(7, 0, 0)], PclVector3.One, PclVector3.Zero);
        dir.WriteText("metadata.json", metadata);
        dir.Write("octree.bin", record);
        string nested = dir.Write("sub/octree.bin", record);
        foreach (Func<string, PclDocument> open in new Func<string, PclDocument>[] { p => PotreeDocument.Open(p), p => PclFile.Open(p) })
            Assert.Equal(7, Assert.Single(open(nested).ReadAllPoints()).X, 6);

        // A nearer guess with a malformed version does not take the ancestor's place
        dir.WriteText("sub/metadata.json", "{\"version\":1,\"points\":1,\"attributes\":[]}");
        foreach (Func<string, PclDocument> open in new Func<string, PclDocument>[] { p => PotreeDocument.Open(p), p => PclFile.Open(p) })
            Assert.Equal(7, Assert.Single(open(nested).ReadAllPoints()).X, 6);

        // With no recognized manifest above it, that guess is the dataset's, and its version is reported
        using var alone = new TempDirectory();
        string bin = alone.Write("octree.bin", record);
        alone.WriteText("metadata.json", "{\"version\":1,\"points\":1,\"attributes\":[]}");
        AssertCorruptThroughBothOpeners(bin, p => PotreeDocument.Open(p));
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
    [InlineData("version", "null")]
    [InlineData("hierarchyType", "null")]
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
    [InlineData("[0,0,0,1e400,10,10]")]
    [InlineData("[0,0,0,\"10\",10,10]")]
    [InlineData("[0,0,0,10,10]")]
    [InlineData("\"0 0 0 10 10 10\"")]
    public void Ept_Rejects_Conforming_Bounds_That_Are_Not_Six_Finite_Numbers(string value)
    {
        using var dir = new TempDirectory();
        var (manifest, hierarchy, data, ext) = SyntheticFixtures.CreateSyntheticEpt([new(1, 2, 3)], dataType: "binary");
        dir.WriteText("ept-hierarchy/0-0-0-0.json", hierarchy);
        dir.Write($"ept-data/0-0-0-0.{ext}", data);
        var good = EptDocument.Open(dir.WriteText("ept.json", manifest));
        Assert.Single(good.ReadAllPoints());
        Assert.True(double.IsFinite(Assert.Single(good.Scans).Bounds.Max.X));

        string edited = Edit(manifest, json => json["boundsConforming"] = JsonNode.Parse(value));
        AssertCorruptThroughBothOpeners(dir.WriteText("ept.json", edited), p => EptDocument.Open(p));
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

    [Theory]
    [InlineData(@"\uD800", false)]
    [InlineData(@"\uD83D\uDE00", true)]
    public void Ept_Rejects_A_Hierarchy_Key_That_Is_Not_Valid_Text(string escapedSuffix, bool valid)
    {
        using var dir = new TempDirectory();
        var (manifest, _, data, ext) = SyntheticFixtures.CreateSyntheticEpt([new(1, 2, 3)], dataType: "binary");
        // Written as raw text, so the escape reaches the parser as it stands
        dir.WriteText("ept-hierarchy/0-0-0-0.json", "{\"0-0-0-0\":1,\"0-0-0-" + escapedSuffix + "\":1}");
        dir.Write($"ept-data/0-0-0-0.{ext}", data);
        string path = dir.WriteText("ept.json", manifest);

        if (valid)
        {
            Assert.Single(EptDocument.Open(path).ReadAllPoints());
            return;
        }

        var error = Assert.IsType<InvalidDataException>(Record.Exception(() => EptDocument.Open(path).ReadAllPoints().ToList()));
        Assert.Contains("0-0-0-0.json", error.Message, StringComparison.Ordinal);
        AssertCorrupt(() => PclFile.Open(path).ReadAllPoints().ToList());
    }

    [Theory]
    [InlineData("object")]
    [InlineData("null entry")]
    [InlineData("string entry")]
    public void Tileset_Rejects_Children_That_Are_Not_An_Array_Of_Tiles(string shape)
    {
        // The root's tile moved into a child: present children are an array of tiles, so a subtree is never lost unnoticed
        using var dir = new TempDirectory();
        dir.Write("tile.pnts", SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3)]));
        string tileset = SyntheticFixtures.CreateSyntheticTilesetJson("tile.pnts");
        string WithChildren(Func<JsonNode, JsonNode?> children) => Edit(tileset, json =>
        {
            var root = json["root"]!.AsObject();
            JsonNode child = root.DeepClone();
            root.Remove("content");
            root["children"] = children(child);
        });

        // The controls: a child in an array is read, and a tile without children is still read past
        Assert.Single(Tiles3dDocument.Open(dir.WriteText("good.json", WithChildren(child => new JsonArray(child)))).ReadAllPoints());
        Assert.Empty(Tiles3dDocument.Open(dir.WriteText("leaf.json", Edit(tileset, json => json["root"]!.AsObject().Remove("content")))).ReadAllPoints());

        string edited = WithChildren(child => shape switch
        {
            "object" => child,
            "null entry" => new JsonArray(null, child),
            _ => new JsonArray("tile.pnts", child),
        });
        AssertCorruptThroughBothOpeners(dir.WriteText("tileset.json", edited), p => Tiles3dDocument.Open(p));
    }

    [Theory]
    [InlineData("\"Intensity\"")]
    [InlineData("5")]
    [InlineData("null")]
    public void Ept_Rejects_A_Schema_Entry_That_Is_Not_An_Object(string entry)
    {
        // An entry of another kind would shorten the record stride, and every later point would be read shifted
        using var dir = new TempDirectory();
        var (manifest, hierarchy, data, ext) = SyntheticFixtures.CreateSyntheticEpt([new(1, 2, 3)], dataType: "binary");
        dir.WriteText("ept-hierarchy/0-0-0-0.json", hierarchy);
        dir.Write($"ept-data/0-0-0-0.{ext}", data);
        Assert.Single(EptDocument.Open(dir.WriteText("ept.json", manifest)).ReadAllPoints());

        string edited = Edit(manifest, json => json["schema"]!.AsArray().Add(JsonNode.Parse(entry)));
        AssertCorruptThroughBothOpeners(dir.WriteText("ept.json", edited), p => EptDocument.Open(p));
    }

    [Theory]
    [InlineData("5")]
    [InlineData("null")]
    [InlineData("[\"RGB\"]")]
    public void Potree_Rejects_A_Point_Attribute_That_Is_Neither_A_Name_Nor_An_Object(string entry)
    {
        // An entry of another kind would shorten the record stride, and every later point would be read shifted
        using (var dir = new TempDirectory())
        {
            var (cloudJs, rBin, rHrc) = SyntheticFixtures.CreateSyntheticPotree1x([new(1, 2, 3)], new(0.001, 0.001, 0.001), new(0, 0, 0));
            dir.Write("data/r/r.bin", rBin);
            dir.Write("data/r/r.hrc", rHrc);
            Assert.Single(PotreeDocument.Open(dir.WriteText("cloud.js", cloudJs)).ReadAllPoints());
            string edited = Edit(cloudJs, json => json["pointAttributes"]!.AsArray().Add(JsonNode.Parse(entry)));
            AssertCorruptThroughBothOpeners(dir.WriteText("cloud.js", edited), p => PotreeDocument.Open(p));
        }

        using (var dir = new TempDirectory())
        {
            var (metadata, record) = SyntheticFixtures.CreateSyntheticPotree2x([new(1, 2, 3)], PclVector3.One, PclVector3.Zero);
            dir.Write("octree.bin", record);
            Assert.Single(PotreeDocument.Open(dir.WriteText("metadata.json", metadata)).ReadAllPoints());
            string edited = Edit(metadata, json => json["attributes"]!.AsArray().Add(JsonNode.Parse(entry)));
            AssertCorruptThroughBothOpeners(dir.WriteText("metadata.json", edited), p => PotreeDocument.Open(p));
        }
    }

    [Theory]
    [InlineData("Intensity", "\"0.5\"")]
    [InlineData("Intensity", "0.5")]
    [InlineData("Intensity", "null")]
    [InlineData("Classification", "\"2\"")]
    public void Pnts_Rejects_A_Batch_Table_Property_That_Is_Neither_An_Array_Nor_An_Object(string property, string value)
    {
        using var dir = new TempDirectory();
        byte[] pnts = SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3, Intensity: 0.5f)], hasIntensity: true);
        Assert.Equal(0.5f, Assert.Single(PclFile.Open(dir.Write("plain.pnts", pnts)).ReadAllPoints()).Intensity);

        byte[] edited = EditPntsBatchTable(pnts, json => json[property] = JsonNode.Parse(value));
        AssertCorruptThroughBothOpeners(dir.Write("tile.pnts", edited), p => Tiles3dDocument.Open(p));
    }

    [Fact]
    public void Unsupported_Ept_Data_Type_And_Potree_Encoding_Keep_Their_Messages_Short()
    {
        string longValue = new('x', 30_000);
        using (var dir = new TempDirectory())
        {
            var (manifest, hierarchy, data, ext) = SyntheticFixtures.CreateSyntheticEpt([new(1, 2, 3)], dataType: "binary");
            dir.WriteText("ept-hierarchy/0-0-0-0.json", hierarchy);
            dir.Write($"ept-data/0-0-0-0.{ext}", data);
            string path = dir.WriteText("ept.json", Edit(manifest, json => json["dataType"] = longValue));
            foreach (Func<string, PclDocument> open in new Func<string, PclDocument>[] { p => EptDocument.Open(p), p => PclFile.Open(p) })
            {
                var error = Assert.IsType<NotSupportedException>(Record.Exception(() => open(path).ReadAllPoints().ToList()));
                Assert.True(error.Message.Length < 500, $"message of {error.Message.Length} characters");
            }
        }

        using (var dir = new TempDirectory())
        {
            var (metadata, record) = SyntheticFixtures.CreateSyntheticPotree2x([new(1, 2, 3)], PclVector3.One, PclVector3.Zero);
            dir.Write("octree.bin", record);
            string path = dir.WriteText("metadata.json", Edit(metadata, json => json["encoding"] = longValue));
            foreach (Func<string, PclDocument> open in new Func<string, PclDocument>[] { p => PotreeDocument.Open(p), p => PclFile.Open(p) })
            {
                var error = Assert.IsType<NotSupportedException>(Record.Exception(() => open(path).ReadAllPoints().ToList()));
                Assert.True(error.Message.Length < 500, $"message of {error.Message.Length} characters");
            }
        }
    }

    [Fact]
    public void Ept_Json_With_A_Syntax_Error_After_Its_Members_Is_Recognized_And_Reported()
    {
        // Past 64 KiB, detection reads only the start; a syntax error there, after bounds, schema and dataType, is the
        // reader's to report
        using var dir = new TempDirectory();
        var (manifest, hierarchy, data, ext) = SyntheticFixtures.CreateSyntheticEpt([new(1, 2, 3)], dataType: "binary");
        dir.WriteText("ept-hierarchy/0-0-0-0.json", hierarchy);
        dir.Write($"ept-data/0-0-0-0.{ext}", data);
        string compact = JsonNode.Parse(manifest)!.ToJsonString();
        string broken = compact[..compact.LastIndexOf('}')] + ",\"broken\":[1,,2],\"description\":\"" + new string('d', 70_000) + "\"}";
        string path = dir.WriteText("ept.json", broken);
        Assert.Equal(PclFileKind.Ept, PclFile.DetectKind(path));
        AssertCorruptThroughBothOpeners(path, p => EptDocument.Open(p));
    }

    [Theory]
    [InlineData("boundingVolume", "\"box\"")]
    [InlineData("box", "\"[0,0,0,10,0,0,0,10,0,0,0,10]\"")]
    [InlineData("box", "[0,0,0]")]
    [InlineData("sphere", "{}")]
    [InlineData("sphere", "[0,0,0,\"1\"]")]
    public void Tileset_Rejects_A_Bounding_Volume_Box_Or_Sphere_Of_The_Wrong_Shape(string property, string value)
    {
        using var dir = new TempDirectory();
        dir.Write("tile.pnts", SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3)]));
        string tileset = SyntheticFixtures.CreateSyntheticTilesetJson("tile.pnts");
        string With(JsonNode? volume) => Edit(tileset, json => json["root"]!["boundingVolume"] = volume);

        // The controls: a numeric box gives the bounds, and an absent volume or a form not read here gives none
        using (var boxed = Tiles3dDocument.Open(dir.WriteText("box.json", With(JsonNode.Parse("{\"box\":[1,0,0,4,0,0,0,1,0,0,0,1]}")))))
            Assert.Equal(-3, Assert.Single(boxed.Scans).Bounds.Min.X, 6);
        Assert.Single(Tiles3dDocument.Open(dir.WriteText("none.json", Edit(tileset, json => json["root"]!.AsObject().Remove("boundingVolume")))).ReadAllPoints());
        Assert.Single(Tiles3dDocument.Open(dir.WriteText("region.json", With(JsonNode.Parse("{\"region\":[0,0,1,1,0,10]}")))).ReadAllPoints());

        JsonNode? volume = property == "boundingVolume" ? JsonNode.Parse(value) : new JsonObject { [property] = JsonNode.Parse(value) };
        AssertCorruptThroughBothOpeners(dir.WriteText("tileset.json", With(volume)), p => Tiles3dDocument.Open(p));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("\"table\"")]
    [InlineData("wrapped")]
    public void Pnts_Rejects_A_Batch_Table_That_Is_Not_An_Object(string table)
    {
        using var dir = new TempDirectory();
        byte[] pnts = SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3, Intensity: 0.5f)], hasIntensity: true, intensityBinary: true);
        Assert.Equal(0.5f, Assert.Single(PclFile.Open(dir.Write("plain.pnts", pnts)).ReadAllPoints()).Intensity);

        byte[] edited = ReplacePntsBatchTable(pnts, json => table == "wrapped" ? new JsonArray(json.DeepClone()) : JsonNode.Parse(table)!);
        AssertCorruptThroughBothOpeners(dir.Write("tile.pnts", edited), p => Tiles3dDocument.Open(p));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Ept_Manifest_With_A_Property_Name_That_Is_Not_Valid_Text_Is_Recognized_And_Reported(bool topLevel)
    {
        using var dir = new TempDirectory();
        var (manifest, hierarchy, data, ext) = SyntheticFixtures.CreateSyntheticEpt([new(1, 2, 3)], dataType: "binary");
        dir.WriteText("ept-hierarchy/0-0-0-0.json", hierarchy);
        dir.Write($"ept-data/0-0-0-0.{ext}", data);
        string compact = JsonNode.Parse(manifest)!.ToJsonString();
        // A lone surrogate escape, which no string holds, as a name of the manifest or of a schema entry
        string broken = topLevel
            ? "{\"\\uD800\":0," + compact[1..]
            : compact.Replace("\"schema\":[{", "\"schema\":[{\"\\uD800\":0,", StringComparison.Ordinal);
        Assert.NotEqual(compact, broken);
        string path = dir.WriteText("ept.json", broken);
        Assert.Equal(PclFileKind.Ept, PclFile.DetectKind(path));
        AssertCorruptThroughBothOpeners(path, p => EptDocument.Open(p));
    }

    [Fact]
    public void A_Long_Tileset_Named_Metadata_Json_Is_Not_Read_As_A_Potree_Dataset_Beside_It()
    {
        // Past the 8 KiB probe a tileset with Potree-like members is no longer recognized by its prefix, but it is still
        // no Potree manifest, so the octree.bin beside it is not read in its place
        using var dir = new TempDirectory();
        dir.Write("tile.pnts", SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3)]));
        var (_, record) = SyntheticFixtures.CreateSyntheticPotree2x([new(42, 43, 44)], PclVector3.One, PclVector3.Zero);
        dir.Write("octree.bin", record);
        string tileset = Edit(SyntheticFixtures.CreateSyntheticTilesetJson("tile.pnts"), json =>
        {
            json["version"] = "2.0";
            json["points"] = 1;
            json["attributes"] = new JsonArray();
        });
        string shortPath = dir.WriteText("metadata.json", tileset);
        Assert.Equal(1, Assert.Single(PclFile.Open(shortPath).ReadAllPoints()).X, 6);

        string longPath = dir.WriteText("metadata.json", Edit(tileset, json => json["description"] = new string('d', 9_000)));
        var error = Record.Exception(() =>
        {
            foreach (var point in PclFile.Open(longPath).ReadAllPoints())
                Assert.Equal(1, point.X, 6);
        });
        Assert.True(error is null or NotSupportedException, error?.ToString());
        Assert.False(KindDetector.HasPotree2ManifestLayout(longPath));
    }

    [Fact]
    public void A_Long_Ept_Manifest_Named_Metadata_Json_Is_Read_As_Ept_And_Not_As_The_Potree_Dataset_Beside_It()
    {
        // Its members come after the 64 KiB the probe reads, behind a catalog that names them, and it carries
        // Potree-like members too: the whole document tells it as EPT, and the octree.bin beside it is not read
        using var dir = new TempDirectory();
        var (manifest, hierarchy, data, ext) = SyntheticFixtures.CreateSyntheticEpt([new(1, 2, 3)], dataType: "binary");
        dir.WriteText("ept-hierarchy/0-0-0-0.json", hierarchy);
        dir.Write($"ept-data/0-0-0-0.{ext}", data);
        var (_, record) = SyntheticFixtures.CreateSyntheticPotree2x([new(42, 43, 44)], PclVector3.One, PclVector3.Zero);
        dir.Write("octree.bin", record);
        var padded = new JsonObject
        {
            ["catalog"] = new JsonObject { ["bounds"] = 1, ["schema"] = 1, ["dataType"] = "binary" },
            ["description"] = new string('d', 70_000),
            ["version"] = "2.0",
            ["points"] = 1,
            ["attributes"] = new JsonArray(),
        };
        foreach (var (key, value) in JsonNode.Parse(manifest)!.AsObject().ToList())
            if (key is not ("version" or "points")) padded[key] = value?.DeepClone();
        string path = dir.WriteText("metadata.json", padded.ToJsonString());

        Assert.Equal(PclFileKind.Ept, PclFile.DetectKind(path));
        foreach (Func<string, PclDocument> open in new Func<string, PclDocument>[] { p => EptDocument.Open(p), p => PclFile.Open(p) })
            Assert.Equal(1, Assert.Single(open(path).ReadAllPoints()).X, 6);
    }

    [Fact]
    public void A_Long_Ept_Manifest_Named_Ept_Json_Is_Read_From_The_File_And_Its_Folder()
    {
        // Its members come after the 64 KiB the probe reads, behind a catalog that names them: the whole document tells
        // it as EPT under its canonical name too, and with one damaged member it is still EPT, for the reader to report
        using var dir = new TempDirectory();
        var (manifest, hierarchy, data, ext) = SyntheticFixtures.CreateSyntheticEpt([new(1, 2, 3)], dataType: "binary");
        dir.WriteText("ds/ept-hierarchy/0-0-0-0.json", hierarchy);
        dir.Write($"ds/ept-data/0-0-0-0.{ext}", data);
        string Padded(Action<JsonObject>? damage = null)
        {
            var padded = new JsonObject
            {
                ["catalog"] = new JsonObject { ["bounds"] = 1, ["schema"] = 1, ["dataType"] = "binary" },
                ["description"] = new string('d', 70_000),
            };
            foreach (var (key, value) in JsonNode.Parse(manifest)!.AsObject().ToList())
                padded[key] = value?.DeepClone();
            damage?.Invoke(padded);
            return padded.ToJsonString();
        }

        string path = dir.WriteText("ds/ept.json", Padded());
        string folder = Path.GetDirectoryName(path)!;
        Assert.Equal(PclFileKind.Ept, PclFile.DetectKind(path));
        Assert.Equal(PclFileKind.Ept, PclFile.DetectKind(folder));
        foreach (Func<PclDocument> open in new Func<PclDocument>[] { () => EptDocument.Open(path), () => PclFile.Open(path), () => PclFile.Open(folder) })
            Assert.Equal(1, Assert.Single(open().ReadAllPoints()).X, 6);

        dir.WriteText("ds/ept.json", Padded(json => json["dataType"] = 5));
        Assert.Equal(PclFileKind.Ept, PclFile.DetectKind(path));
        AssertCorruptThroughBothOpeners(path, p => EptDocument.Open(p));
    }

    [Theory]
    [InlineData("\\uD800nameSuffix", false)]
    [InlineData("\\uD83D\\uDE00name", true)]
    public void Potree2_And_Ept_Manifests_With_A_Property_Name_That_Is_Not_Valid_Text_Are_Detected_And_Reported(string escape, bool reads)
    {
        // An extra top-level name: detection looks past it, and the reader reports it as corrupt
        const string placeholder = "zzzzzzzzzzzzzzzz";
        using var dir = new TempDirectory();
        var (metadata, record) = SyntheticFixtures.CreateSyntheticPotree2x([new(42, 43, 44)], PclVector3.One, PclVector3.Zero);
        string bin = dir.Write("potree/octree.bin", record);
        string meta = dir.Write("potree/metadata.json",
            WithPlaceholder(Encoding.UTF8.GetBytes(Edit(metadata, json => json[placeholder] = 0)), placeholder, escape));
        foreach (string path in new[] { meta, bin })
        {
            if (reads)
            {
                Assert.Equal(42, Assert.Single(PotreeDocument.Open(path).ReadAllPoints()).X, 6);
                Assert.Equal(42, Assert.Single(PclFile.Open(path).ReadAllPoints()).X, 6);
            }
            else
            {
                AssertCorruptThroughBothOpeners(path, p => PotreeDocument.Open(p));
            }
        }

        var (manifest, hierarchy, data, ext) = SyntheticFixtures.CreateSyntheticEpt([new(1, 2, 3)], dataType: "binary");
        dir.WriteText("ept/ept-hierarchy/0-0-0-0.json", hierarchy);
        dir.Write($"ept/ept-data/0-0-0-0.{ext}", data);
        string ept = dir.Write("ept/cloud.json",
            WithPlaceholder(Encoding.UTF8.GetBytes(Edit(manifest, json => json[placeholder] = 0)), placeholder, escape));
        if (reads)
        {
            Assert.Equal(1, Assert.Single(EptDocument.Open(ept).ReadAllPoints()).X, 6);
            Assert.Equal(1, Assert.Single(PclFile.Open(ept).ReadAllPoints()).X, 6);
        }
        else
        {
            AssertCorruptThroughBothOpeners(ept, p => EptDocument.Open(p));
        }
    }

    [Theory]
    [InlineData("{}", false)]
    [InlineData("1", false)]
    [InlineData("null", true)]
    [InlineData("\"WKT\"", true)]
    public void Ept_Rejects_A_Present_Wkt_That_Is_Not_Text(string wkt, bool reads)
    {
        using var dir = new TempDirectory();
        var (manifest, hierarchy, data, ext) = SyntheticFixtures.CreateSyntheticEpt([new(1, 2, 3)], dataType: "binary");
        dir.WriteText("ept-hierarchy/0-0-0-0.json", hierarchy);
        dir.Write($"ept-data/0-0-0-0.{ext}", data);
        string path = dir.WriteText("ept.json", Edit(manifest, json =>
            json["srs"] = JsonNode.Parse($"{{\"wkt\":{wkt},\"horizontal\":\"32632\"}}")));
        if (!reads)
        {
            AssertCorruptThroughBothOpeners(path, p => EptDocument.Open(p));
            return;
        }

        var document = EptDocument.Open(path);
        // A null WKT leaves the horizontal code
        Assert.Equal(wkt == "null" ? "32632" : "WKT", document.Srs);
        Assert.Single(document.ReadAllPoints());
    }

    [Theory]
    [InlineData("[0.5,0.75]", true)]
    [InlineData("[0.5]", false)]
    [InlineData("[0.5,0.75,1]", false)]
    [InlineData(null, true)]
    public void Pnts_Rejects_A_Json_Batch_Array_With_Another_Length_Than_The_Point_Count(string? values, bool reads)
    {
        using var dir = new TempDirectory();
        byte[] pnts = SyntheticFixtures.CreateSyntheticPnts(
            [new(1, 2, 3, Intensity: 0.5f), new(4, 5, 6, Intensity: 0.75f)], hasIntensity: true, intensityBinary: false);
        byte[] edited = EditPntsBatchTable(pnts, json =>
        {
            if (values is null) json.AsObject().Remove("Intensity");
            else json["Intensity"] = JsonNode.Parse(values);
        });
        string path = dir.Write("tile.pnts", edited);
        if (!reads)
        {
            AssertCorruptThroughBothOpeners(path, p => Tiles3dDocument.Open(p));
            return;
        }

        var read = PclFile.Open(path).ReadAllPoints().ToList();
        Assert.Equal(2, read.Count);
        if (values is null) Assert.All(read, point => Assert.Null(point.Intensity));
        else Assert.Equal([0.5f, 0.75f], read.Select(point => point.Intensity!.Value));
    }

    [Fact]
    public void Pnts_With_Batch_Ids_Opens_With_A_Json_Batch_Array_That_Has_A_Value_Per_Batch()
    {
        // With BATCH_ID the batch table holds BATCH_LENGTH values, not one per point, and both points are in batch 0
        using var dir = new TempDirectory();
        byte[] pnts = SyntheticFixtures.CreateSyntheticPnts(
            [new(1, 2, 3, Intensity: 0.5f), new(4, 5, 6, Intensity: 0.75f)], hasIntensity: true, intensityBinary: false);
        var (edited, offset) = AppendPntsFeatureBinary(pnts, [0, 0]);
        edited = EditPntsBatchTable(edited, json => json["Intensity"] = JsonNode.Parse("[0.25]"));
        edited = EditPntsFeatureTable(edited, json =>
        {
            json["BATCH_LENGTH"] = 1;
            json["BATCH_ID"] = JsonNode.Parse($"{{\"byteOffset\":{offset},\"componentType\":\"UNSIGNED_BYTE\"}}");
        });
        string path = dir.Write("tile.pnts", edited);

        foreach (Func<PclDocument> open in new Func<PclDocument>[] { () => Tiles3dDocument.Open(path), () => PclFile.Open(path) })
            Assert.Equal([0.25f, 0.25f], open().ReadAllPoints().Select(point => point.Intensity!.Value));
    }

    // A tile with these bytes added after its feature table binary, padded to eight bytes; their offset in that binary
    private static (byte[] Tile, int Offset) AppendPntsFeatureBinary(byte[] pnts, byte[] bytes)
    {
        int ftJsonLength = BinaryPrimitives.ReadInt32LittleEndian(pnts.AsSpan(12));
        int ftBinLength = BinaryPrimitives.ReadInt32LittleEndian(pnts.AsSpan(16));
        int at = 28 + ftJsonLength + ftBinLength;
        int padded = (bytes.Length + 7) / 8 * 8;
        var result = new byte[pnts.Length + padded];
        pnts.AsSpan(0, at).CopyTo(result);
        bytes.CopyTo(result, at);
        pnts.AsSpan(at).CopyTo(result.AsSpan(at + padded));
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(8), result.Length);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(16), ftBinLength + padded);
        return (result, ftBinLength);
    }

    [Theory]
    [InlineData("json", false)]
    [InlineData("json", true)]
    [InlineData("binary", false)]
    [InlineData("binary", true)]
    public void Pnts_With_Batch_Ids_Reads_Each_Point_The_Value_Of_Its_Batch(string property, bool reversed)
    {
        // Batch IDs stored on their own pick each point's intensity and class in a table with a value per batch, so
        // reversed IDs give the points the values in reverse
        using var dir = new TempDirectory();
        byte[] pnts = SyntheticFixtures.CreateSyntheticPnts(
            [new(1, 2, 3, Intensity: 0.25f, Classification: 2), new(4, 5, 6, Intensity: 0.75f, Classification: 5)],
            hasIntensity: true, intensityBinary: property == "binary", hasClassification: true);
        var (tile, offset) = AppendPntsFeatureBinary(pnts, reversed ? [1, 0] : [0, 1]);
        tile = EditPntsFeatureTable(tile, json =>
        {
            json["BATCH_LENGTH"] = 2;
            json["BATCH_ID"] = JsonNode.Parse($"{{\"byteOffset\":{offset},\"componentType\":\"UNSIGNED_BYTE\"}}");
        });
        string path = dir.Write("batched.pnts", tile);
        float[] intensities = reversed ? [0.75f, 0.25f] : [0.25f, 0.75f];
        byte?[] classes = reversed ? [5, 2] : [2, 5];
        foreach (Func<PclDocument> open in new Func<PclDocument>[] { () => Tiles3dDocument.Open(path), () => PclFile.Open(path) })
        {
            var read = open().ReadAllPoints().ToList();
            Assert.Equal([1.0, 4.0], read.Select(point => Math.Round(point.X, 4)));
            Assert.Equal(intensities, read.Select(point => point.Intensity!.Value));
            Assert.Equal(classes, read.Select(point => point.Classification));
            var classTwo = open().ReadAllPoints(new PclReadOptions { Classification = 2 }).ToList();
            Assert.Equal(reversed ? 4.0 : 1.0, Math.Round(Assert.Single(classTwo).Position.X, 4));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Pnts_Rejects_A_Batch_Id_Outside_The_Batches_When_The_Point_Is_Read(bool channel)
    {
        // Also when no channel the reader takes picks a value with it
        using var dir = new TempDirectory();
        byte[] pnts = SyntheticFixtures.CreateSyntheticPnts(
            [new(1, 2, 3, Intensity: 0.25f), new(4, 5, 6, Intensity: 0.75f)], hasIntensity: true);
        if (!channel) pnts = EditPntsBatchTable(pnts, json => json["Name"] = json["Intensity"]!.DeepClone());
        if (!channel) pnts = EditPntsBatchTable(pnts, json => json.AsObject().Remove("Intensity"));
        var (tile, offset) = AppendPntsFeatureBinary(pnts, [0, 2]);
        tile = EditPntsFeatureTable(tile, json =>
        {
            json["BATCH_LENGTH"] = 2;
            json["BATCH_ID"] = JsonNode.Parse($"{{\"byteOffset\":{offset},\"componentType\":\"UNSIGNED_BYTE\"}}");
        });
        string path = dir.Write("batched.pnts", tile);
        foreach (Func<PclDocument> open in new Func<PclDocument>[] { () => Tiles3dDocument.Open(path), () => PclFile.Open(path) })
            Assert.IsType<InvalidDataException>(Record.Exception(() => open().ReadAllPoints().ToList()));
    }

    // Three points with batch IDs [1, 0, 1] in two batches, and the batch table edited
    private static byte[] ThreeBatchedPoints(Action<JsonNode> editBatchTable, bool intensityBinary = true)
    {
        byte[] pnts = SyntheticFixtures.CreateSyntheticPnts(
            [new(1, 2, 3, Intensity: 0.5f), new(4, 5, 6, Intensity: 0.5f), new(7, 8, 9, Intensity: 0.5f)],
            hasIntensity: true, intensityBinary: intensityBinary);
        var (tile, offset) = AppendPntsFeatureBinary(pnts, [1, 0, 1]);
        tile = EditPntsFeatureTable(tile, json =>
        {
            json["BATCH_LENGTH"] = 2;
            json["BATCH_ID"] = JsonNode.Parse($"{{\"byteOffset\":{offset},\"componentType\":\"UNSIGNED_BYTE\"}}");
        });
        return EditPntsBatchTable(tile, editBatchTable);
    }

    [Fact]
    public void Pnts_With_Batch_Ids_Leaves_Out_A_Vector_Batch_Property_With_A_Warning()
    {
        // A complete two-record binary VEC2 intensity is left out; the points and the scalar class still open
        using var dir = new TempDirectory();
        string path = dir.Write("batched.pnts", ThreeBatchedPoints(json =>
        {
            json["Intensity"]!["type"] = "VEC2";
            json["Classification"] = JsonNode.Parse("[2,5]");
        }));
        foreach (Func<PclDocument> open in new Func<PclDocument>[] { () => Tiles3dDocument.Open(path), () => PclFile.Open(path) })
        {
            using var doc = open();
            var read = doc.ReadAllPoints().ToList();
            Assert.Equal([1.0, 4.0, 7.0], read.Select(point => Math.Round(point.X, 4)));
            Assert.All(read, point => Assert.Null(point.Intensity));
            Assert.Equal([(byte)5, (byte)2, (byte)5], read.Select(point => point.Classification!.Value));
            Assert.Contains("VEC2", Assert.Single(doc.Warnings), StringComparison.Ordinal);
            Assert.Equal(4.0, Math.Round(Assert.Single(doc.ReadAllPoints(new PclReadOptions { Classification = 2 })).X, 4));
        }
    }

    [Theory]
    [InlineData("[[0.25,0.5],[0.75,1]]", true)]
    [InlineData("[[0.25,0.5,0,0],null]", true)]
    [InlineData("[[1,2,3,4,5],[6,7,8,9,10]]", true)]
    [InlineData("[[0.25,0.5],[0.75]]", true)]
    [InlineData("[[0.25],[\"x\"]]", true)]
    [InlineData("[[0.25,0.5],0.75]", false)]
    [InlineData("[0.25,[0.75,1]]", false)]
    public void Pnts_With_Batch_Ids_Leaves_Out_A_Vector_Stored_Inline_With_A_Warning(string intensity, bool reads)
    {
        // A JSON batch property whose entries are all arrays is left out like a binary vector; arrays mixed with scalars
        // are corrupt
        using var dir = new TempDirectory();
        string path = dir.Write("batched.pnts", ThreeBatchedPoints(json =>
        {
            json["Intensity"] = JsonNode.Parse(intensity);
            json["Classification"] = JsonNode.Parse("[2,5]");
        }, intensityBinary: false));
        if (!reads)
        {
            AssertCorruptThroughBothOpeners(path, p => Tiles3dDocument.Open(p));
            return;
        }

        foreach (Func<PclDocument> open in new Func<PclDocument>[] { () => Tiles3dDocument.Open(path), () => PclFile.Open(path) })
        {
            using var doc = open();
            var read = doc.ReadAllPoints().ToList();
            Assert.All(read, point => Assert.Null(point.Intensity));
            Assert.Equal([(byte)5, (byte)2, (byte)5], read.Select(point => point.Classification!.Value));
            Assert.Contains("arrays", Assert.Single(doc.Warnings), StringComparison.Ordinal);
            Assert.Equal(4.0, Math.Round(Assert.Single(doc.ReadAllPoints(new PclReadOptions { Classification = 2 })).X, 4));
        }
    }

    [Theory]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void Pnts_Rejects_A_Binary_Class_That_Is_Infinite(double value)
    {
        using var dir = new TempDirectory();
        byte[] binary = new byte[16];
        BinaryPrimitives.WriteDoubleLittleEndian(binary, value);
        BinaryPrimitives.WriteDoubleLittleEndian(binary.AsSpan(8), 5);
        byte[] pnts = SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3, Intensity: 0.5f), new(4, 5, 6, Intensity: 0.5f)], hasIntensity: true);
        pnts = EditPntsBatchTable(ReplacePntsBatchBinary(pnts, binary), json =>
        {
            json.AsObject().Remove("Intensity");
            json["Classification"] = JsonNode.Parse("{\"byteOffset\":0,\"componentType\":\"DOUBLE\"}");
        });
        AssertCorruptThroughBothOpeners(dir.Write("class.pnts", pnts), p => Tiles3dDocument.Open(p));
    }

    [Theory]
    [InlineData("json", 1e39, 255)]
    [InlineData("binary", 1e39, 255)]
    [InlineData("json", 300.0, 255)]
    [InlineData("binary", 300.0, 255)]
    [InlineData("json", -1e39, 0)]
    public void Pnts_Clamps_A_Class_Beyond_The_Float_Range_In_Either_Encoding(string form, double value, int expected)
    {
        using var dir = new TempDirectory();
        byte[] binary = new byte[16];
        BinaryPrimitives.WriteDoubleLittleEndian(binary, value);
        BinaryPrimitives.WriteDoubleLittleEndian(binary.AsSpan(8), 5);
        byte[] pnts = SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3, Intensity: 0.5f), new(4, 5, 6, Intensity: 0.5f)], hasIntensity: true);
        pnts = EditPntsBatchTable(ReplacePntsBatchBinary(pnts, binary), json =>
        {
            json.AsObject().Remove("Intensity");
            json["Classification"] = form == "json"
                ? new JsonArray(JsonValue.Create(value), JsonValue.Create(5))
                : JsonNode.Parse("{\"byteOffset\":0,\"componentType\":\"DOUBLE\"}");
        });
        string path = dir.Write("class.pnts", pnts);
        foreach (Func<PclDocument> open in new Func<PclDocument>[] { () => Tiles3dDocument.Open(path), () => PclFile.Open(path) })
            Assert.Equal([(byte)expected, (byte)5], open().ReadAllPoints().Select(point => point.Classification!.Value));
    }

    [Fact]
    public void Pnts_Reads_A_Null_Batch_Value_As_A_Missing_Value()
    {
        using var dir = new TempDirectory();
        string path = dir.Write("batched.pnts", ThreeBatchedPoints(json =>
        {
            json["Intensity"] = JsonNode.Parse("[0.25,null]");
            json["Classification"] = JsonNode.Parse("[2,5]");
        }, intensityBinary: false));
        foreach (Func<PclDocument> open in new Func<PclDocument>[] { () => Tiles3dDocument.Open(path), () => PclFile.Open(path) })
        {
            var read = open().ReadAllPoints().ToList();
            Assert.Equal([null, 0.25f, null], read.Select(point => point.Intensity));
            Assert.Equal([(byte)5, (byte)2, (byte)5], read.Select(point => point.Classification!.Value));
        }

        // A quoted value is still corrupt
        AssertCorruptThroughBothOpeners(dir.Write("quoted.pnts", ThreeBatchedPoints(json => json["Intensity"] = JsonNode.Parse("[0.25,\"x\"]"),
            intensityBinary: false)), p => Tiles3dDocument.Open(p));
    }

    [Theory]
    [InlineData("DOUBLE", 0.5, "0.5")]
    [InlineData("DOUBLE", 1e39, "corrupt")]
    [InlineData("FLOAT", double.PositiveInfinity, "corrupt")]
    [InlineData("FLOAT", double.NaN, "missing")]
    [InlineData("DOUBLE", double.NaN, "missing")]
    public void Pnts_Reads_A_Binary_Intensity_Only_In_The_Float_Range(string componentType, double value, string outcome)
    {
        using var dir = new TempDirectory();
        byte[] binary = new byte[16];
        if (componentType == "DOUBLE") BinaryPrimitives.WriteDoubleLittleEndian(binary, value);
        else BinaryPrimitives.WriteSingleLittleEndian(binary, (float)value);
        byte[] pnts = SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3, Intensity: 0.5f)], hasIntensity: true);
        pnts = EditPntsBatchTable(ReplacePntsBatchBinary(pnts, binary),
            json => json["Intensity"] = JsonNode.Parse($"{{\"byteOffset\":0,\"componentType\":\"{componentType}\"}}"));
        string path = dir.Write("intensity.pnts", pnts);
        foreach (Func<PclDocument> open in new Func<PclDocument>[] { () => Tiles3dDocument.Open(path), () => PclFile.Open(path) })
        {
            // NaN is a missing value, as a JSON null is
            if (outcome == "corrupt") Assert.IsType<InvalidDataException>(Record.Exception(() => open().ReadAllPoints().ToList()));
            else Assert.Equal(outcome == "missing" ? null : 0.5f, Assert.Single(open().ReadAllPoints()).Intensity);
        }
    }

    [Theory]
    [InlineData("{\"byteOffset\":8,\"componentType\":\"FLOAT\"}")]
    [InlineData("{\"byteOffset\":-4,\"componentType\":\"FLOAT\"}")]
    [InlineData("{\"byteOffset\":0,\"componentType\":\"FLOAT32\"}")]
    [InlineData("{\"byteOffset\":0}")]
    [InlineData("{\"componentType\":\"FLOAT\"}")]
    public void Pnts_Rejects_A_Binary_Scalar_Batch_Property_That_Cannot_Be_Read(string descriptor)
    {
        // A scalar reference that runs past the 8-byte body, or has no valid offset or component type, is corrupt
        // instead of a channel dropped unnoticed
        using var dir = new TempDirectory();
        byte[] pnts = SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3, Intensity: 0.5f)], hasIntensity: true);
        Assert.Equal(0.5f, Assert.Single(PclFile.Open(dir.Write("plain.pnts", pnts)).ReadAllPoints()).Intensity);
        string path = dir.Write("intensity.pnts", EditPntsBatchTable(pnts, json => json["Intensity"] = JsonNode.Parse(descriptor)));
        AssertCorruptThroughBothOpeners(path, p => Tiles3dDocument.Open(p));
    }

    [Fact]
    public void Pnts_Leaves_The_Class_Of_A_Binary_NaN_Unknown()
    {
        using var dir = new TempDirectory();
        byte[] binary = new byte[8];
        BinaryPrimitives.WriteSingleLittleEndian(binary, float.NaN);
        BinaryPrimitives.WriteSingleLittleEndian(binary.AsSpan(4), 5);
        byte[] pnts = SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3, Intensity: 0.5f), new(4, 5, 6, Intensity: 0.5f)], hasIntensity: true);
        pnts = EditPntsBatchTable(ReplacePntsBatchBinary(pnts, binary), json =>
        {
            json.AsObject().Remove("Intensity");
            json["Classification"] = JsonNode.Parse("{\"byteOffset\":0,\"componentType\":\"FLOAT\"}");
        });
        string path = dir.Write("class.pnts", pnts);
        foreach (Func<PclDocument> open in new Func<PclDocument>[] { () => Tiles3dDocument.Open(path), () => PclFile.Open(path) })
            Assert.Equal([null, (byte)5], open().ReadAllPoints().Select(point => point.Classification));
    }

    [Theory]
    [InlineData("binary", 7u, 7)]
    [InlineData("binary", 255u, 255)]
    [InlineData("binary", 256u, 255)]
    [InlineData("binary", 4294967295u, 255)]
    [InlineData("json", 7u, 7)]
    [InlineData("json", 4294967295u, 255)]
    public void Pnts_Clamps_A_Class_To_0_To_255_Before_Making_It_An_Integer(string form, uint value, int expected)
    {
        using var dir = new TempDirectory();
        byte[] binary = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(binary, value);
        byte[] pnts = SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3, Intensity: 0.5f)], hasIntensity: true);
        pnts = EditPntsBatchTable(ReplacePntsBatchBinary(pnts, binary), json =>
        {
            json.AsObject().Remove("Intensity");
            json["Classification"] = form == "json"
                ? new JsonArray(JsonValue.Create(value))
                : JsonNode.Parse("{\"byteOffset\":0,\"componentType\":\"UNSIGNED_INT\"}");
        });
        string path = dir.Write("class.pnts", pnts);
        foreach (Func<PclDocument> open in new Func<PclDocument>[] { () => Tiles3dDocument.Open(path), () => PclFile.Open(path) })
            Assert.Equal((byte)expected, Assert.Single(open().ReadAllPoints()).Classification);
    }

    [Theory]
    [InlineData("2", true)]
    [InlineData("[2]", true)]
    [InlineData("binary", true)]
    [InlineData("\"2\"", false)]
    [InlineData("[2,2]", false)]
    [InlineData("4294967295", true)]
    [InlineData("4294967296", false)]
    [InlineData("[4294967296]", false)]
    public void Pnts_Reads_A_Batch_Length_In_Each_Form_A_Global_Count_Takes(string batchLength, bool reads)
    {
        // A number, an array of one number or a uint32 in the feature table binary; a quoted count is corrupt
        using var dir = new TempDirectory();
        byte[] pnts = SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3), new(4, 5, 6)]);
        var (tile, idOffset) = AppendPntsFeatureBinary(pnts, [1, 0]);
        var (withCount, countOffset) = AppendPntsFeatureBinary(tile, [2, 0, 0, 0]);
        Assert.Equal(0, countOffset % 4);
        withCount = EditPntsFeatureTable(withCount, json =>
        {
            json["BATCH_ID"] = JsonNode.Parse($"{{\"byteOffset\":{idOffset},\"componentType\":\"UNSIGNED_BYTE\"}}");
            json["BATCH_LENGTH"] = JsonNode.Parse(batchLength == "binary" ? $"{{\"byteOffset\":{countOffset}}}" : batchLength);
        });
        string path = dir.Write("batched.pnts", withCount);
        if (!reads)
        {
            AssertCorruptThroughBothOpeners(path, p => Tiles3dDocument.Open(p));
            return;
        }

        foreach (Func<PclDocument> open in new Func<PclDocument>[] { () => Tiles3dDocument.Open(path), () => PclFile.Open(path) })
            Assert.Equal([1.0, 4.0], open().ReadAllPoints().Select(point => Math.Round(point.X, 4)));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("2", true)]
    [InlineData("[2]", true)]
    [InlineData("\"2\"", false)]
    [InlineData("null", false)]
    public void Pnts_Checks_A_Batch_Length_On_A_Tile_Without_Batch_Ids(string? batchLength, bool reads)
    {
        using var dir = new TempDirectory();
        byte[] tile = SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3), new(4, 5, 6)]);
        if (batchLength is not null) tile = EditPntsFeatureTable(tile, json => json["BATCH_LENGTH"] = JsonNode.Parse(batchLength));
        string path = dir.Write("plain.pnts", tile);
        if (!reads)
        {
            AssertCorruptThroughBothOpeners(path, p => Tiles3dDocument.Open(p));
            return;
        }

        foreach (Func<PclDocument> open in new Func<PclDocument>[] { () => Tiles3dDocument.Open(path), () => PclFile.Open(path) })
            Assert.Equal([1.0, 4.0], open().ReadAllPoints().Select(point => Math.Round(point.X, 4)));
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    public void Pnts_Reads_A_Quantized_Volume_Stored_In_The_Feature_Table_Binary(bool offsetBinary, bool scaleBinary, bool aligned)
    {
        // QUANTIZED_VOLUME_OFFSET and QUANTIZED_VOLUME_SCALE take the same forms as RTC_CENTER: three numbers or three
        // float32 values in the feature table binary, four-byte aligned
        using var dir = new TempDirectory();
        byte[] pnts = SyntheticFixtures.CreateSyntheticPnts([new(10, 20, 30), new(12, 24, 36)], isQuantized: true,
            qOffset: new PclVector3(10, 20, 30), qScale: new PclVector3(2, 4, 6));
        var vectors = new byte[24];
        float[] values = [10, 20, 30, 2, 4, 6];
        for (int i = 0; i < values.Length; i++) BinaryPrimitives.WriteSingleLittleEndian(vectors.AsSpan(i * 4), values[i]);
        var (tile, offset) = AppendPntsFeatureBinary(pnts, vectors);
        Assert.Equal(0, offset % 4);
        int shift = aligned ? 0 : 2;
        tile = EditPntsFeatureTable(tile, json =>
        {
            json["QUANTIZED_VOLUME_OFFSET"] = JsonNode.Parse(offsetBinary ? $"{{\"byteOffset\":{offset + shift}}}" : "[10,20,30]");
            json["QUANTIZED_VOLUME_SCALE"] = JsonNode.Parse(scaleBinary ? $"{{\"byteOffset\":{offset + 12 + shift}}}" : "[2,4,6]");
        });
        string path = dir.Write("quantized.pnts", tile);
        if (!aligned)
        {
            AssertCorruptThroughBothOpeners(path, p => Tiles3dDocument.Open(p));
            return;
        }

        foreach (Func<PclDocument> open in new Func<PclDocument>[] { () => Tiles3dDocument.Open(path), () => PclFile.Open(path) })
        {
            var read = open().ReadAllPoints(new PclReadOptions { ApplyTransform = false }).ToList();
            Assert.Equal([(10.0, 20.0, 30.0), (12.0, 24.0, 36.0)],
                read.Select(point => (Math.Round(point.Position.X, 3), Math.Round(point.Position.Y, 3), Math.Round(point.Position.Z, 3))));
        }
    }

    [Theory]
    [InlineData("2", true)]
    [InlineData("[2]", true)]
    [InlineData("binary", true)]
    [InlineData("\"2\"", false)]
    [InlineData("[2,2]", false)]
    [InlineData("[4294967296]", false)]
    [InlineData("4294967296", false)]
    public void Pnts_Reads_A_Point_Count_In_Each_Form_A_Global_Count_Takes(string pointsLength, bool reads)
    {
        using var dir = new TempDirectory();
        byte[] pnts = SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3), new(4, 5, 6)]);
        var (tile, countOffset) = AppendPntsFeatureBinary(pnts, [2, 0, 0, 0]);
        Assert.Equal(0, countOffset % 4);
        tile = EditPntsFeatureTable(tile, json =>
            json["POINTS_LENGTH"] = JsonNode.Parse(pointsLength == "binary" ? $"{{\"byteOffset\":{countOffset}}}" : pointsLength));
        string path = dir.Write("count.pnts", tile);
        if (!reads)
        {
            AssertCorruptThroughBothOpeners(path, p => Tiles3dDocument.Open(p));
            return;
        }

        foreach (Func<PclDocument> open in new Func<PclDocument>[] { () => Tiles3dDocument.Open(path), () => PclFile.Open(path) })
            Assert.Equal([1.0, 4.0], open().ReadAllPoints().Select(point => Math.Round(point.X, 4)));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("[0]")]
    [InlineData("binary")]
    public void Pnts_Reads_An_Empty_Batched_Tile_With_No_Batches(string batchLength)
    {
        // Points need a batch, but a tile without points may declare none
        using var dir = new TempDirectory();
        byte[] pnts = SyntheticFixtures.CreateSyntheticPnts([]);
        var (tile, countOffset) = AppendPntsFeatureBinary(pnts, [0, 0, 0, 0]);
        tile = EditPntsFeatureTable(tile, json =>
        {
            json["BATCH_ID"] = JsonNode.Parse("{\"byteOffset\":0,\"componentType\":\"UNSIGNED_BYTE\"}");
            json["BATCH_LENGTH"] = JsonNode.Parse(batchLength == "binary" ? $"{{\"byteOffset\":{countOffset}}}" : batchLength);
        });
        string path = dir.Write("empty.pnts", tile);
        foreach (Func<PclDocument> open in new Func<PclDocument>[] { () => Tiles3dDocument.Open(path), () => PclFile.Open(path) })
            Assert.Empty(open().ReadAllPoints());
    }

    [Theory]
    [InlineData("inline", true)]
    [InlineData("binary", true)]
    [InlineData("past", false)]
    public void Pnts_Reads_A_Constant_Rgba_Stored_In_The_Feature_Table_Binary(string form, bool reads)
    {
        using var dir = new TempDirectory();
        byte[] pnts = SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3), new(4, 5, 6)]);
        var (tile, offset) = AppendPntsFeatureBinary(pnts, [10, 20, 30, 40]);
        tile = EditPntsFeatureTable(tile, json => json["CONSTANT_RGBA"] = JsonNode.Parse(form switch
        {
            "inline" => "[10,20,30,40]",
            "binary" => $"{{\"byteOffset\":{offset}}}",
            _ => $"{{\"byteOffset\":{offset + 6}}}",
        }));
        string path = dir.Write("rgba.pnts", tile);
        if (!reads)
        {
            AssertCorruptThroughBothOpeners(path, p => Tiles3dDocument.Open(p));
            return;
        }

        foreach (Func<PclDocument> open in new Func<PclDocument>[] { () => Tiles3dDocument.Open(path), () => PclFile.Open(path) })
            Assert.All(open().ReadAllPoints(), point => Assert.Equal(new PclColor(10, 20, 30, 40), point.Color));
    }

    [Theory]
    [InlineData("null", "1")]
    [InlineData("[0]", "1")]
    [InlineData("{\"componentType\":\"UNSIGNED_BYTE\"}", "1")]
    [InlineData("{\"byteOffset\":0,\"componentType\":\"FLOAT\"}", "1")]
    [InlineData("{\"byteOffset\":100000,\"componentType\":\"UNSIGNED_BYTE\"}", "1")]
    [InlineData("{\"byteOffset\":0,\"componentType\":\"UNSIGNED_BYTE\"}", null)]
    [InlineData("{\"byteOffset\":0,\"componentType\":\"UNSIGNED_BYTE\"}", "0")]
    [InlineData("{\"byteOffset\":0,\"componentType\":\"UNSIGNED_BYTE\"}", "\"1\"")]
    public void Pnts_Rejects_A_Batch_Id_Descriptor_Or_Batch_Length_That_Is_Not_Valid(string batchId, string? batchLength)
    {
        // A batch property of the wrong kind is corrupt in a tile without batches, and a damaged BATCH_ID does not make
        // the tile one with batches
        using var dir = new TempDirectory();
        byte[] pnts = SyntheticFixtures.CreateSyntheticPnts(
            [new(1, 2, 3, Intensity: 0.5f), new(4, 5, 6, Intensity: 0.75f)], hasIntensity: true, intensityBinary: false);
        byte[] edited = EditPntsBatchTable(pnts, json => json["Intensity"] = JsonNode.Parse("[\"object\"]"));
        AssertCorruptThroughBothOpeners(dir.Write("plain.pnts", edited), p => Tiles3dDocument.Open(p));
        edited = EditPntsFeatureTable(edited, json =>
        {
            json["BATCH_ID"] = JsonNode.Parse(batchId);
            if (batchLength is not null) json["BATCH_LENGTH"] = JsonNode.Parse(batchLength);
        });
        AssertCorruptThroughBothOpeners(dir.Write("batched.pnts", edited), p => Tiles3dDocument.Open(p));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Ept_Reads_A_Manifest_With_A_Wide_Ignored_Object_Beside_The_Names_It_Checks(bool escaped)
    {
        // Many keys in a member the reader ignores, plain or written with an escape, are checked without being read one
        // by one as text
        using var dir = new TempDirectory();
        var (manifest, hierarchy, data, ext) = SyntheticFixtures.CreateSyntheticEpt([new(1, 2, 3)], dataType: "binary");
        dir.WriteText("ept-hierarchy/0-0-0-0.json", hierarchy);
        dir.Write($"ept-data/0-0-0-0.{ext}", data);
        var wide = new JsonObject();
        for (int i = 0; i < 20_000; i++) wide[(escaped ? "\u00E9key" : "key") + i.ToString(System.Globalization.CultureInfo.InvariantCulture)] = i;
        string text = Edit(manifest, json => json["extra"] = wide);
        // The writer escapes a non-ASCII name, so the file holds the escape
        Assert.Equal(escaped, text.Contains("\\u00E9key", StringComparison.Ordinal));
        string path = dir.WriteText("ept.json", text);
        Assert.Equal(1, Assert.Single(EptDocument.Open(path).ReadAllPoints()).X, 6);
        Assert.Equal(1, Assert.Single(PclFile.Open(path).ReadAllPoints()).X, 6);
    }

    // A tile whose bytes hold a 16-byte placeholder, replaced in place by a JSON name escape of the same length
    private static byte[] WithPlaceholder(byte[] bytes, string placeholder, string escape)
    {
        byte[] from = Encoding.ASCII.GetBytes(placeholder);
        byte[] to = Encoding.ASCII.GetBytes(escape);
        Assert.Equal(from.Length, to.Length);
        int at = bytes.AsSpan().IndexOf(from);
        Assert.True(at >= 0);
        byte[] result = bytes.ToArray();
        to.CopyTo(result, at);
        return result;
    }

    [Theory]
    [InlineData("feature", "\\uD800nameSuffix", false)]
    [InlineData("batch", "\\uD800nameSuffix", false)]
    [InlineData("feature", "\\uD83D\\uDE00name", true)]
    [InlineData("batch", "\\uD83D\\uDE00name", true)]
    public void Pnts_Rejects_A_Table_Property_Name_That_Is_Not_Valid_Text(string table, string escape, bool reads)
    {
        using var dir = new TempDirectory();
        byte[] pnts = SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3, Intensity: 0.5f)], hasIntensity: true);
        string placeholder = new('Z', escape.Length);
        byte[] edited = table == "feature"
            ? EditPntsFeatureTable(pnts, json => json[placeholder] = 0)
            : EditPntsBatchTable(pnts, json => json[placeholder] = 0);
        edited = WithPlaceholder(edited, placeholder, escape);
        string path = dir.Write("tile.pnts", edited);
        if (!reads)
        {
            AssertCorruptThroughBothOpeners(path, p => Tiles3dDocument.Open(p));
            return;
        }

        foreach (Func<string, PclDocument> open in new Func<string, PclDocument>[] { p => Tiles3dDocument.Open(p), p => PclFile.Open(p) })
            Assert.Equal(0.5f, Assert.Single(open(path).ReadAllPoints()).Intensity);
    }

    [Fact]
    public void Tileset_Rejects_An_Asset_Property_Name_That_Is_Not_Valid_Text()
    {
        using var dir = new TempDirectory();
        dir.Write("tile.pnts", SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3)]));
        string tileset = Edit(SyntheticFixtures.CreateSyntheticTilesetJson("tile.pnts"), json => json["asset"]!["NAME"] = 0);
        Assert.Single(Tiles3dDocument.Open(dir.WriteText("good.json", tileset)).ReadAllPoints());
        string broken = tileset.Replace("\"NAME\"", "\"\\uD800x\"", StringComparison.Ordinal);
        Assert.NotEqual(tileset, broken);
        AssertCorruptThroughBothOpeners(dir.WriteText("tileset.json", broken), p => Tiles3dDocument.Open(p));
    }

    [Theory]
    [InlineData("\"SCALAR\"", "reads")]
    [InlineData("\"VEC2\"", "omitted")]
    [InlineData("\"VEC4\"", "corrupt")]
    [InlineData("\"MAT9\"", "corrupt")]
    [InlineData("7", "corrupt")]
    [InlineData("null", "corrupt")]
    public void Pnts_Reads_Only_A_Scalar_Binary_Batch_Property(string type, string outcome)
    {
        using var dir = new TempDirectory();
        byte[] pnts = SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3, Intensity: 0.5f)], hasIntensity: true, intensityBinary: true);
        string path = dir.Write("tile.pnts", EditPntsBatchTable(pnts, json => json["Intensity"]!["type"] = JsonNode.Parse(type)));
        foreach (Func<string, PclDocument> open in new Func<string, PclDocument>[] { p => Tiles3dDocument.Open(p), p => PclFile.Open(p) })
        {
            if (outcome == "reads")
            {
                Assert.Equal(0.5f, Assert.Single(open(path).ReadAllPoints()).Intensity);
                continue;
            }

            if (outcome == "omitted")
            {
                // A valid vector is left out with a warning; one that runs past the binary is corrupt
                using var doc = open(path);
                Assert.Null(Assert.Single(doc.ReadAllPoints()).Intensity);
                Assert.Contains("VEC2", Assert.Single(doc.Warnings), StringComparison.Ordinal);
                continue;
            }

            Assert.IsType<InvalidDataException>(Record.Exception(() => open(path).ReadAllPoints().ToList()));
        }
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

    // A PNTS tile with these bytes appended to its feature table binary, and where they start
    private static (byte[] Tile, int Offset) AppendToPntsFeatureBinary(byte[] pnts, byte[] bytes)
    {
        int ftJsonLength = BinaryPrimitives.ReadInt32LittleEndian(pnts.AsSpan(12));
        int ftBinLength = BinaryPrimitives.ReadInt32LittleEndian(pnts.AsSpan(16));
        int end = 28 + ftJsonLength + ftBinLength;
        int added = (bytes.Length + 7) / 8 * 8;
        var result = new byte[pnts.Length + added];
        pnts.AsSpan(0, end).CopyTo(result);
        bytes.CopyTo(result, end);
        pnts.AsSpan(end).CopyTo(result.AsSpan(end + added));
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(8), result.Length);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(16), ftBinLength + added);
        return (result, ftBinLength);
    }

    [Theory]
    [InlineData(0, "ok")]
    [InlineData(2, "corrupt")]
    [InlineData(4096, "corrupt")]
    [InlineData(-1000, "corrupt")]
    public void Pnts_Reads_An_Rtc_Centre_Stored_In_The_Feature_Table_Binary(int shift, string outcome)
    {
        using var dir = new TempDirectory();
        byte[] centre = [.. BitConverter.GetBytes(10f), .. BitConverter.GetBytes(0f), .. BitConverter.GetBytes(0f)];
        var (tile, offset) = AppendToPntsFeatureBinary(SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3)]), centre);
        byte[] edited = EditPntsFeatureTable(tile, json => json["RTC_CENTER"] = JsonNode.Parse($"{{\"byteOffset\":{offset + shift}}}"));
        string path = dir.Write("tile.pnts", edited);

        if (outcome == "ok")
        {
            // The same place as the inline [10, 0, 0]
            Assert.Equal(11, Assert.Single(Tiles3dDocument.Open(path).ReadAllPoints()).X, 6);
            Assert.Equal(11, Assert.Single(PclFile.Open(path).ReadAllPoints()).X, 6);
            return;
        }

        AssertCorruptThroughBothOpeners(path, p => Tiles3dDocument.Open(p));
    }

    [Fact]
    public void Pnts_Rejects_A_Binary_Rtc_Centre_That_Is_Not_Finite()
    {
        using var dir = new TempDirectory();
        byte[] centre = [.. BitConverter.GetBytes(float.PositiveInfinity), .. BitConverter.GetBytes(0f), .. BitConverter.GetBytes(0f)];
        var (tile, offset) = AppendToPntsFeatureBinary(SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3)]), centre);
        byte[] edited = EditPntsFeatureTable(tile, json => json["RTC_CENTER"] = JsonNode.Parse($"{{\"byteOffset\":{offset}}}"));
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
    public void A_Binary_Beside_A_Manifest_Of_Another_Format_Keeps_Its_Own_Kind()
    {
        using var dir = new TempDirectory();
        // A readable tileset named metadata.json whose extra properties have the Potree 2.x layout's shape
        dir.Write("tile.pnts", SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3)]));
        dir.WriteText("metadata.json", Edit(SyntheticFixtures.CreateSyntheticTilesetJson("tile.pnts"), json =>
        {
            json["version"] = "1.1";
            json["points"] = 1;
            json["attributes"] = JsonNode.Parse("[{\"name\":\"position\"}]");
        }));
        string cloud = dir.Write("cloud.bin", SyntheticFixtures.CreateSyntheticCcBin([new(7, 8, 9)]));

        Assert.Equal(7, Assert.Single(PclFile.Open(cloud).ReadAllPoints()).X, 6);

        // An unrelated octree.bin beside it does not stand in for the requested cloud
        var (_, record) = SyntheticFixtures.CreateSyntheticPotree2x([new(42, 43, 44)], PclVector3.One, PclVector3.Zero);
        dir.Write("octree.bin", record);
        Assert.Equal(7, Assert.Single(PclFile.Open(cloud).ReadAllPoints()).X, 6);

        // A CC BIN that is itself named octree.bin keeps its kind, here and from a folder below the manifest, and the
        // tileset named metadata.json still opens as 3D Tiles
        string named = dir.Write("octree.bin", SyntheticFixtures.CreateSyntheticCcBin([new(7, 8, 9)]));
        string nested = dir.Write("a/b/octree.bin", SyntheticFixtures.CreateSyntheticCcBin([new(7, 8, 9)]));
        Assert.Equal(7, Assert.Single(PclFile.Open(named).ReadAllPoints()).X, 6);
        Assert.Equal(7, Assert.Single(PclFile.Open(nested).ReadAllPoints()).X, 6);
        Assert.Equal(PclFileKind.Tiles3d, PclFile.DetectKind(dir.PathOf("metadata.json")));
    }

    [Fact]
    public void A_Binary_Beside_A_Potree_Manifest_With_An_Undecodable_Version_Keeps_Its_Own_Kind()
    {
        using var dir = new TempDirectory();
        var (metadata, record) = SyntheticFixtures.CreateSyntheticPotree2x([new(1, 2, 3)], PclVector3.One, PclVector3.Zero);
        string octree = dir.Write("octree.bin", record);
        dir.WriteText("metadata.json", Edit(metadata, json => json["version"] = "VERSION").Replace("VERSION", "\\uD800", StringComparison.Ordinal));
        string cloud = dir.Write("cloud.bin", SyntheticFixtures.CreateSyntheticCcBin([new(7, 8, 9)]));

        // The dataset's own data file still leads to the manifest, which reports its version; another .bin does not
        Assert.IsType<InvalidDataException>(Record.Exception(() => PclFile.Open(octree).ReadAllPoints().ToList()));
        Assert.Equal(7, Assert.Single(PclFile.Open(cloud).ReadAllPoints()).X, 6);
    }

    [Theory]
    [InlineData("\"2\"")]
    [InlineData("[2,1]")]
    [InlineData("[2,1,1,1]")]
    [InlineData("null")]
    public void Potree1_Rejects_A_Present_Scale_Of_The_Wrong_Shape(string scale)
    {
        using var dir = new TempDirectory();
        var (cloudJs, record, _) = SyntheticFixtures.CreateSyntheticPotree1x([new(3, 2, 1)], PclVector3.One, PclVector3.Zero);
        dir.Write("data/r/r.bin", record);
        double ReadX(string json) => Assert.Single(PotreeDocument.Open(dir.WriteText("cloud.js", json)).ReadAllPoints()).X;
        double plain = ReadX(cloudJs);
        Assert.Equal(2 * plain, ReadX(Edit(cloudJs, json => json["scale"] = JsonNode.Parse("[2,1,1]"))), 6);
        Assert.Equal(2 * plain, ReadX(Edit(cloudJs, json => json["scale"] = 2)), 6);

        AssertCorruptThroughBothOpeners(dir.WriteText("cloud.js", Edit(cloudJs, json => json["scale"] = JsonNode.Parse(scale))), p => PotreeDocument.Open(p));
    }

    [Theory]
    [InlineData("\\uD800", null)]
    [InlineData("\\u0032.0", "ok")]
    [InlineData("null", null)]
    [InlineData("\"3.0\"", "unsupported")]
    public void Potree2_Reports_A_Version_That_Is_Null_Not_Text_Or_Not_2x_Through_Every_Entry_Point(string version, string? outcome)
    {
        using var dir = new TempDirectory();
        var (metadata, record) = SyntheticFixtures.CreateSyntheticPotree2x([new(1, 2, 3)], PclVector3.One, PclVector3.Zero);
        string bin = dir.Write("octree.bin", record);
        string text = Edit(metadata, json => json["version"] = "VERSION");
        string json = version.StartsWith('\\') ? text.Replace("VERSION", version, StringComparison.Ordinal) : text.Replace("\"VERSION\"", version, StringComparison.Ordinal);
        string path = dir.WriteText("metadata.json", json);

        foreach (string entry in new[] { path, bin })
        {
            foreach (Func<string, PclDocument> open in new Func<string, PclDocument>[] { p => PotreeDocument.Open(p), p => PclFile.Open(p) })
            {
                var error = Record.Exception(() => open(entry).ReadAllPoints().ToList());
                if (outcome == "ok") Assert.Null(error);
                else if (outcome == "unsupported") Assert.IsType<NotSupportedException>(error);
                else Assert.IsType<InvalidDataException>(error);
            }
        }
    }

    [Theory]
    [InlineData("DEFAULT", "name")]
    [InlineData("BROTLI", "name")]
    [InlineData("DEFAULT", "type")]
    [InlineData("BROTLI", "type")]
    public void Potree2_Rejects_An_Attribute_Name_Or_Type_That_Is_Not_Text_With_Either_Encoding(string encoding, string field)
    {
        using var dir = new TempDirectory();
        var (metadata, record) = SyntheticFixtures.CreateSyntheticPotree2x([new(1, 2, 3)], PclVector3.One, PclVector3.Zero);
        dir.Write("octree.bin", record);
        string edited = Edit(metadata, json =>
        {
            json["encoding"] = encoding;
            json["attributes"]![0]![field] = "BAD";
        }).Replace("\"BAD\"", "\"\\uD800\"", StringComparison.Ordinal);

        AssertCorruptThroughBothOpeners(dir.WriteText("metadata.json", edited), p => PotreeDocument.Open(p));
    }

    [Theory]
    [InlineData("1e39", false)]
    [InlineData("-1e39", false)]
    [InlineData("1e38", true)]
    public void Pnts_Rejects_A_Json_Batch_Value_That_Overflows_A_Float(string value, bool reads)
    {
        using var dir = new TempDirectory();
        byte[] pnts = SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3, Intensity: 0.5f)], hasIntensity: true, intensityBinary: false);
        byte[] edited = EditPntsBatchTable(pnts, json => json["Intensity"] = JsonNode.Parse("[" + value + "]"));

        if (reads) Assert.Equal(1e38f, Assert.Single(PclFile.Open(dir.Write("tile.pnts", edited)).ReadAllPoints()).Intensity);
        else AssertCorruptThroughBothOpeners(dir.Write("tile.pnts", edited), p => Tiles3dDocument.Open(p));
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

        // The same dataset opened through its binary finds the manifest and reports the version too
        string binary = dir.PathOf("octree.bin");
        AssertCorruptThroughBothOpeners(binary, p => PotreeDocument.Open(p));
    }

    [Fact]
    public void A_Tileset_Named_Like_A_Potree_Manifest_Stays_A_Tileset()
    {
        using var dir = new TempDirectory();
        dir.Write("tile.pnts", SyntheticFixtures.CreateSyntheticPnts([new(1, 2, 3)]));
        string tileset = Edit(SyntheticFixtures.CreateSyntheticTilesetJson("tile.pnts"), json =>
        {
            json["version"] = "1.1";
            json["points"] = 1;
            json["attributes"] = JsonNode.Parse("{\"source\":\"survey\"}");
        });

        string path = dir.WriteText("metadata.json", tileset);

        Assert.Equal(PclFileKind.Tiles3d, PclFile.DetectKind(path));
        Assert.Equal(1, Assert.Single(PclFile.Open(path).ReadAllPoints()).X, 6);
    }

    [Theory]
    [InlineData("offset", "\"99 0 0\"")]
    [InlineData("offset", "[99,0]")]
    [InlineData("offset", "[99,0,0,0]")]
    [InlineData("scale", "[2,1]")]
    [InlineData("scale", "\"2\"")]
    [InlineData("scale", "null")]
    [InlineData("scale", "[2,\"1\",1]")]
    public void Potree2_Rejects_A_Present_Placement_Of_The_Wrong_Shape(string property, string value)
    {
        using var dir = new TempDirectory();
        var (metadata, record) = SyntheticFixtures.CreateSyntheticPotree2x([new(1, 2, 3)], PclVector3.One, PclVector3.Zero);
        dir.Write("octree.bin", record);
        string placed = Edit(metadata, json =>
        {
            json["scale"] = JsonNode.Parse("[2,1,1]");
            json["offset"] = JsonNode.Parse("[99,0,0]");
        });
        Assert.Equal(101, Assert.Single(PotreeDocument.Open(dir.WriteText("metadata.json", placed)).ReadAllPoints()).X, 6);
        string defaults = Edit(metadata, json =>
        {
            json.AsObject().Remove("scale");
            json.AsObject().Remove("offset");
        });
        Assert.Equal(1, Assert.Single(PotreeDocument.Open(dir.WriteText("metadata.json", defaults)).ReadAllPoints()).X, 6);

        string edited = Edit(placed, json => json[property] = JsonNode.Parse(value));

        AssertCorruptThroughBothOpeners(dir.WriteText("metadata.json", edited), p => PotreeDocument.Open(p));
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
