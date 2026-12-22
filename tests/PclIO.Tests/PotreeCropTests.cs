using System.IO.Compression;
using PclIO.Formats.Potree;
using Xunit;

namespace PclIO.Tests;

public sealed class PotreeCropTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Potree2x_CropUsesPagedHierarchyAndRetainsBoundaryPoints(bool compressed)
    {
        using var dir = new TempDirectory();
        string path = dir.WriteText("metadata.json", $$"""
            {"version":"2.0","encoding":"{{(compressed ? "BROTLI" : "DEFAULT")}}","points":4,
             "scale":[0.001,0.001,0.001],"offset":[0,0,0],
             "boundingBox":{"min":[0,0,0],"max":[100.0008,100.0008,100.0008]},
             "hierarchy":{"firstChunkSize":66},"attributes":[
               {"name":"position","type":"int32","size":12},{"name":"classification","type":"uint8","size":1}]}
            """);
        byte[][] records = [Record(80000, 2), Record(50000, 2), Record(45000, 3), Record(40000, 2)];
        long[] offsets = [0, records[0].Length, records[0].Length + records[1].Length,
            records[0].Length + records[1].Length + records[2].Length];
        dir.Write("octree.bin", records.SelectMany(r => r).ToArray());
        using (var hierarchy = new BinaryWriter(File.Create(Path.Combine(dir.Root, "hierarchy.bin"))))
        {
            // The root and child r0 appear in the first page. r7 is a proxy;
            // the next page contains r7 and r77. Point ranges are in reverse spatial order.
            Entry(0, 0x81, 2);
            Entry(1, 0, 3);
            hierarchy.Write((byte)2);
            hierarchy.Write((byte)0);
            hierarchy.Write(0u);
            hierarchy.Write(66L);
            hierarchy.Write(44L);
            Entry(0, 0x80, 1);
            Entry(1, 0, 0);

            void Entry(byte kind, byte mask, int index)
            {
                hierarchy.Write(kind);
                hierarchy.Write(mask);
                hierarchy.Write(1u);
                hierarchy.Write(offsets[index]);
                hierarchy.Write((long)records[index].Length);
            }
        }

        using var doc = PotreeDocument.Open(path);
        var scan = Assert.IsType<PotreeScan>(Assert.Single(doc.Scans));
        PclBounds crop = new(new(39, 39, 39), new(50, 50, 50));
        var options = new PclReadOptions { Bounds = crop, Classification = 2 };
        Assert.Equal(offsets.Skip(1), scan.NodesForRead(options).Select(n => n.ByteOffset));
        var expected = doc.ReadAllPoints().Where(p => crop.Contains(p.Position) && p.Classification == 2)
            .Select((p, i) => p with { Index = (ulong)i }).ToArray();
        Assert.Equal(new[] { 50.0, 40.0 }, expected.Select(p => p.X));
        Assert.Equal(expected, doc.ReadAllPoints(options).ToArray());
        Assert.Equal(expected, scan.ReadPoints(options).ToArray());
        Assert.Equal(expected.Take(1), doc.ReadAllPoints(options with { MaxPoints = 1 }));
        Assert.Equal(4, scan.NodesForRead(options with { Strict = true }).Count());
        var stepped = options with { SubsampleStep = 2 };
        Assert.Equal(4, scan.NodesForRead(stepped).Count());
        Assert.Equal(doc.ReadAllPoints(new PclReadOptions { SubsampleStep = 2 })
            .Where(p => crop.Contains(p.Position) && p.Classification == 2).Select(p => p.Position),
            doc.ReadAllPoints(stepped).Select(p => p.Position));
        Assert.Empty(doc.ReadAllPoints(options with { Bounds = PclBounds.Empty }));
        Assert.Empty(doc.ReadAllPoints(options with { MaxPoints = 0 }));

        typeof(PclScan).GetProperty("Transform")!.SetValue(scan,
            new PclTransform { Translation = new(100, 100, 100) });
        var world = options with { Bounds = new(new(139, 139, 139), new(150, 150, 150)) };
        Assert.Equal(4, scan.NodesForRead(world).Count());
        Assert.Equal(new[] { 150.0, 140.0 }, doc.ReadAllPoints(world).Select(p => p.X));
        Assert.Equal(expected, doc.ReadAllPoints(options with { ApplyTransform = false }).ToArray());

        // Older manifests may have no root bounds. Keep the complete scan in
        // that case, rather than interpreting an unknown voxel as empty.
        var metadata = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        metadata.Remove("boundingBox");
        File.WriteAllText(path, metadata.ToJsonString());
        using var noBounds = PotreeDocument.Open(path);
        var noBoundsScan = Assert.IsType<PotreeScan>(Assert.Single(noBounds.Scans));
        Assert.Equal(4, noBoundsScan.NodesForRead(options).Count());
        Assert.Equal(expected, noBounds.ReadAllPoints(options).ToArray());

        byte[] Record(int q, byte cls)
        {
            using var raw = new MemoryStream();
            using var writer = new BinaryWriter(raw);
            if (compressed)
            {
                writer.Write(Interleave((uint)q >> 16));
                writer.Write(Interleave((uint)q & 0xffff));
            }
            else
            {
                writer.Write(q);
                writer.Write(q);
                writer.Write(q);
            }

            writer.Write(cls);
            if (!compressed) return raw.ToArray();
            using var output = new MemoryStream();
            using (var zip = new BrotliStream(output, CompressionLevel.Fastest, leaveOpen: true))
                zip.Write(raw.ToArray());
            return output.ToArray();
        }

        static ulong Interleave(uint value)
        {
            ulong result = 0;
            for (int bit = 0; bit < 16; bit++)
                if ((value & (1u << bit)) != 0) result |= 7ul << (3 * bit);
            return result;
        }
    }
}
