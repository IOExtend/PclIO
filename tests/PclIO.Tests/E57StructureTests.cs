using PclIO.Formats.E57;
using Xunit;

namespace PclIO.Tests;

/// <summary>Bit-packed fields, grid indices, scan grids and times in synthetic E57 files.</summary>
public sealed class E57StructureTests
{
    private static readonly PclReadOptions NoTransform = new() { ApplyTransform = false };

    private static E57Scan Scan(E57Document doc) => (E57Scan)doc.Scans[0];

    private static byte[] Floats(params float[] values) => [.. values.SelectMany(BitConverter.GetBytes)];

    private static byte[] Doubles(params double[] values) => [.. values.SelectMany(BitConverter.GetBytes)];

    private static void AssertNear(PclVector3 expected, PclVector3 actual, double tolerance = 1e-6)
    {
        Assert.True(Math.Abs(expected.X - actual.X) <= tolerance, $"X: expected {expected.X}, got {actual.X}");
        Assert.True(Math.Abs(expected.Y - actual.Y) <= tolerance, $"Y: expected {expected.Y}, got {actual.Y}");
        Assert.True(Math.Abs(expected.Z - actual.Z) <= tolerance, $"Z: expected {expected.Z}, got {actual.Z}");
    }

    [Fact]
    public void Bits_Of_A_Field_Continue_From_One_Packet_To_The_Next()
    {
        // 13 bits per value: the first packet ends three bits into the second record.
        const string prototype = """
            <prototype type="Structure">
              <cartesianX type="ScaledInteger" minimum="-4096" maximum="4095" scale="0.01"/>
              <cartesianY type="Float" precision="single"/>
              <cartesianZ type="Float" precision="single"/>
            </prototype>
            """;
        byte[] xs = E57Spec.Bits(13, -4096 + 4096, 1234 + 4096, 4095 + 4096);
        byte[] packets =
        [
            .. E57Spec.DataPacket([xs[..2], Floats(1, 2, 3), Floats(4, 5, 6)]),
            .. E57Spec.DataPacket([xs[2..], [], []]),
        ];
        var spec = new E57Spec { PrototypeXml = prototype, Points = [], RecordCount = 3, RawPackets = packets };
        using var dir = new TempDirectory();
        using var doc = E57Document.Open(dir.Write("split.e57", spec.Build()));

        var points = Scan(doc).ReadPoints(NoTransform).ToList();

        Assert.Equal(3, points.Count);
        AssertNear(new PclVector3(-40.96, 1, 4), points[0].Position);
        AssertNear(new PclVector3(12.34, 2, 5), points[1].Position);
        AssertNear(new PclVector3(40.95, 3, 6), points[2].Position);
    }

    [Fact]
    public void Packet_Buffer_Is_Reused_And_Not_Grown_For_An_Impossible_Range()
    {
        using var dir = new TempDirectory();
        string path = dir.Write("packet-buffer.e57", new E57Spec().Build());
        using var reader = new E57StreamReader(path, E57StreamReader.FixedPageSize);
        byte[] buffer = [];
        reader.ReadPacket(0, 1021, ref buffer);
        Assert.Equal(reader.ReadLogical(0, 1021), buffer.AsSpan(0, 1021).ToArray());
        byte[] original = buffer;
        reader.ReadPacket(1019, 4, ref buffer);
        Assert.Same(original, buffer);
        Assert.Equal(reader.ReadLogical(1019, 4), buffer.AsSpan(0, 4).ToArray());
        Assert.Throws<InvalidDataException>(() => reader.ReadPacket(ulong.MaxValue, 65536, ref buffer));
        Assert.Same(original, buffer);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Different_Packet_Sizes_And_NonData_Packets_Preserve_All_Point_Channels(bool indexPacket)
    {
        var points = E57Spec.DefaultPoints(3518);
        byte[] nonData = indexPacket ? E57Spec.RawPacket(0, 32) : E57Spec.RawPacket(2, 4);
        if (indexPacket)
        {
            // A level-zero entry points to the first data packet (48-byte file + 32-byte section header).
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(nonData.AsSpan(4), 1);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(nonData.AsSpan(24), 80);
        }
        byte[] packets =
        [
            .. E57Spec.DataPacket(points.Take(3000).ToArray()),
            .. nonData,
            .. E57Spec.DataPacket(points.Skip(3000).Take(1).ToArray()),
            .. E57Spec.DataPacket(points.Skip(3001).Take(512).ToArray()),
            .. E57Spec.DataPacket(points.Skip(3513).ToArray()),
        ];
        var spec = new E57Spec { Points = [], RecordCount = points.Count, RawPackets = packets };
        using var dir = new TempDirectory();
        using var doc = E57Document.Open(dir.Write("varying-packets.e57", spec.Build()));
        var scan = Scan(doc);
        var result = scan.ReadRecords(NoTransform).ToList();
        Assert.Equal(points.Count, result.Count);
        for (int i = 0; i < result.Count; i++)
        {
            var expected = points[i];
            var actual = result[i].Point;
            Assert.Equal(new PclVector3(expected.X, expected.Y, expected.Z), actual.Position);
            Assert.Equal(new PclColor(expected.R, expected.G, expected.B), actual.Color);
            Assert.Equal(expected.Intensity / 255.0f, actual.Intensity);
            Assert.Equal((ulong)i, actual.Index);
        }
        var stepped = scan.ReadPoints(NoTransform with { SubsampleStep = 17 }).ToList();
        Assert.Equal(result.Where((_, i) => i % 17 == 0).Select((r, i) => r.Point with { Index = (ulong)i }), stepped);
    }

    [Fact]
    public void Short_Packet_After_Large_Packet_Does_Not_Read_Past_Its_Declared_Length()
    {
        var points = E57Spec.DefaultPoints(1000);
        byte[] shortPacket = E57Spec.DataPacket(E57Spec.DefaultPoints(1));
        // The shorter packet's first stream length no longer fits its physical packet.
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(shortPacket.AsSpan(6), 200);
        byte[] packets = [.. E57Spec.DataPacket(points), .. shortPacket];
        var spec = new E57Spec { Points = [], RecordCount = points.Count + 1, RawPackets = packets };
        using var dir = new TempDirectory();
        using var doc = E57Document.Open(dir.Write("short-packet.e57", spec.Build()));
        var scan = Scan(doc);
        Assert.Equal(points.Count, scan.ReadPoints(NoTransform with { MaxPoints = points.Count }).Count());
        Assert.Throws<InvalidDataException>(() => scan.ReadPoints(NoTransform).ToList());
    }

    [Fact]
    public void An_Integer_Field_With_Equal_Limits_Takes_No_Bits()
    {
        const string prototype = """
            <prototype type="Structure">
              <cartesianX type="Float" precision="single"/>
              <cartesianY type="Float" precision="single"/>
              <cartesianZ type="ScaledInteger" minimum="7" maximum="7" scale="0.5"/>
            </prototype>
            """;
        var spec = new E57Spec { PrototypeXml = prototype, Points = [], RecordCount = 2, RawPackets = E57Spec.DataPacket([Floats(1, 2), Floats(3, 4), []]) };
        using var dir = new TempDirectory();
        using var doc = E57Document.Open(dir.Write("constant.e57", spec.Build()));

        var points = Scan(doc).ReadPoints(NoTransform).ToList();

        Assert.Equal(2, points.Count);
        Assert.All(points, p => Assert.Equal(3.5, p.Z));
    }

    private const string GridPrototype = """
        <prototype type="Structure">
          <cartesianX type="Float" precision="single"/>
          <cartesianY type="Float" precision="single"/>
          <cartesianZ type="Float" precision="single"/>
          <intensity type="Integer" minimum="0" maximum="255"/>
          <rowIndex type="Integer" minimum="0" maximum="7"/>
          <columnIndex type="Integer" minimum="0" maximum="3"/>
          <returnIndex type="Integer" minimum="0" maximum="1"/>
          <returnCount type="Integer" minimum="1" maximum="2"/>
        </prototype>
        """;

    private const string GridBounds = """
        <indexBounds type="Structure">
          <rowMinimum type="Integer">0</rowMinimum><rowMaximum type="Integer">2</rowMaximum>
          <columnMinimum type="Integer">0</columnMinimum><columnMaximum type="Integer">3</columnMaximum>
          <returnMinimum type="Integer">0</returnMinimum><returnMaximum type="Integer">1</returnMaximum>
        </indexBounds>
        """;

    // Five records on a 3 by 4 grid: three cells filled, a second return on cell (0, 0) and one record on row 6,
    // outside the index bounds.
    private static E57Spec GridSpec(string scanXml = GridBounds) => new()
    {
        PrototypeXml = GridPrototype,
        ScanXml = scanXml,
        Points = [],
        RecordCount = 5,
        RawPackets = E57Spec.DataPacket([
            Floats(5, 2, 0, 4, 1),
            Floats(0, 0, 0, 0, 1),
            Floats(0, 0, 3, 0, 1),
            [10, 20, 30, 40, 50],
            E57Spec.Bits(3, 0, 0, 2, 0, 6),
            E57Spec.Bits(2, 0, 1, 3, 0, 0),
            E57Spec.Bits(1, 0, 0, 0, 1, 0),
            E57Spec.Bits(1, 2 - 1, 1 - 1, 1 - 1, 2 - 1, 1 - 1),
        ]),
    };

    [Fact]
    public void Records_Carry_Row_Column_And_Return_Indices()
    {
        using var dir = new TempDirectory();
        using var doc = E57Document.Open(dir.Write("grid.e57", GridSpec().Build()));
        var scan = Scan(doc);

        Assert.True(scan.HasGridIndices);
        Assert.True(scan.HasReturnIndices);
        Assert.Equal(new E57IndexBounds(0, 2, 0, 3, 0, 1), scan.IndexBounds);
        Assert.Equal("rows 0..2, columns 0..3, returns 0..1", scan.Properties["IndexBounds"]);

        var records = scan.ReadRecords(NoTransform).ToList();
        Assert.Equal(5, records.Count);
        Assert.Equal([0L, 0, 2, 0, 6], records.Select(r => r.Row!.Value));
        Assert.Equal([0L, 1, 3, 0, 0], records.Select(r => r.Column!.Value));
        Assert.Equal([0L, 0, 0, 1, 0], records.Select(r => r.ReturnIndex!.Value));
        Assert.Equal([2L, 1, 1, 2, 1], records.Select(r => r.ReturnCount!.Value));
        Assert.Equal(5.0, records[0].Range, 6);
        Assert.Equal(3.0, records[2].Range, 6);
        Assert.Equal([0L, 1, 2, 3, 4], records.Select(r => r.RecordNumber));
    }

    [Fact]
    public void A_Scan_With_Grid_Indices_Reads_As_A_Grid_With_Empty_Cells()
    {
        using var dir = new TempDirectory();
        using var doc = E57Document.Open(dir.Write("grid.e57", GridSpec().Build()));

        var grid = Scan(doc).ReadGrid();

        Assert.Equal(3, grid.Rows);
        Assert.Equal(4, grid.Columns);
        Assert.Equal(3, grid.FilledCells);
        Assert.Equal(1, grid.OverlappingRecords);
        Assert.Equal(1, grid.OutsideRecords);

        // The first return wins the cell it shares with a later return.
        Assert.True(grid.TryGetCell(0, 0, out var first));
        AssertNear(new PclVector3(5, 0, 0), first.Position);
        Assert.Equal(5.0, first.Depth, 6);
        Assert.Equal(10 / 255.0f, first.Intensity);
        Assert.Null(first.Color);

        Assert.True(grid.TryGetCell(2, 3, out var corner));
        Assert.Equal(3.0, corner.Depth, 6);
        Assert.False(grid.TryGetCell(1, 1, out _));

        float[] depth = grid.CreateDepthMap();
        Assert.Equal(12, depth.Length);
        Assert.Equal(2.0f, depth[1]);
        Assert.True(float.IsNaN(depth[4]));
        Assert.Equal(3.0f, depth[11]);

        float[] intensity = grid.CreateIntensityMap();
        Assert.Equal(20 / 255.0f, intensity[1]);
        Assert.True(float.IsNaN(intensity[5]));
        Assert.Equal(new byte[36], grid.CreateColorImage());
    }

    [Theory]
    [InlineData(255, 254, 8)]
    [InlineData(1000, 999, 10)]
    public void Grid_Keeps_The_Lowest_Return_Index_Without_Clamping(int high, int low, int bits)
    {
        string prototype = GridPrototype
            .Replace("maximum=\"1\"/>", $"maximum=\"{high}\"/>", StringComparison.Ordinal)
            .Replace("minimum=\"1\" maximum=\"2\"/>", $"minimum=\"{high + 1}\" maximum=\"{high + 1}\"/>", StringComparison.Ordinal);
        var spec = new E57Spec
        {
            PrototypeXml = prototype,
            Points = [],
            RecordCount = 3,
            RawPackets = E57Spec.DataPacket([
                Floats(10, 20, 30), Floats(0, 0, 0), Floats(0, 0, 0),
                [10, 20, 30],
                E57Spec.Bits(3, 0, 0, 0), E57Spec.Bits(2, 0, 0, 0),
                E57Spec.Bits(bits, high, low, low), [],
            ]),
        };
        using var dir = new TempDirectory();
        using var doc = E57Document.Open(dir.Write("large-return-index.e57", spec.Build()));
        var scan = Scan(doc);
        Assert.Equal(new long[] { high, low, low }, scan.ReadRecords(NoTransform).Select(r => r.ReturnIndex!.Value));
        var grid = scan.ReadGrid();
        Assert.True(grid.TryGetCell(0, 0, out var cell));
        Assert.Equal(new PclVector3(20, 0, 0), cell.Position);
        Assert.Equal(20, cell.Depth);
        Assert.Equal(20 / 255.0f, cell.Intensity);
        Assert.Equal(2, grid.OverlappingRecords);
    }

    [Fact]
    public void Grid_Without_Intensity_Or_Return_Indices_Does_Not_Allocate_Their_Arrays()
    {
        const int side = 1024;
        const string prototype = """
            <prototype type="Structure">
              <cartesianX type="Float" precision="single"/>
              <cartesianY type="Float" precision="single"/>
              <cartesianZ type="Float" precision="single"/>
              <rowIndex type="Integer" minimum="0" maximum="1023"/>
              <columnIndex type="Integer" minimum="0" maximum="1023"/>
            </prototype>
            """;
        var spec = new E57Spec
        {
            PrototypeXml = prototype,
            Points = [],
            RecordCount = 2,
            RawPackets = E57Spec.DataPacket([
                Floats(1, 2), Floats(0, 0), Floats(0, 0),
                E57Spec.Bits(10, 0, 0), E57Spec.Bits(10, 0, 0),
            ]),
        };
        using var dir = new TempDirectory();
        using var doc = E57Document.Open(dir.Write("positions-only.e57", spec.Build()));
        var scan = Scan(doc);
        Assert.False(scan.HasIntensities);
        Assert.False(scan.HasReturnIndices);
        long before = GC.GetAllocatedBytesForCurrentThread();
        var grid = scan.ReadGrid();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(side, grid.Rows);
        Assert.Equal(side, grid.Columns);
        Assert.Equal(1, grid.FilledCells);
        Assert.Equal(1, grid.OverlappingRecords);
        Assert.True(grid.TryGetCell(0, 0, out var first));
        Assert.Equal(new PclVector3(1, 0, 0), first.Position);
        Assert.Null(first.Intensity);
        Assert.False(grid.TryGetCell(1, 1, out _));
        Assert.All(grid.CreateIntensityMap(), v => Assert.True(float.IsNaN(v)));
        // Four float fields and one flag byte per cell, plus small decoding overhead.
        Assert.True(allocated < 18L * side * side, $"Allocated {allocated} bytes for a position-only grid.");
    }

    [Fact]
    public void Grid_With_A_Constant_Return_Index_Does_Not_Allocate_A_Rank_Array()
    {
        const int side = 1024;
        const string prototype = """
            <prototype type="Structure">
              <cartesianX type="Float" precision="single"/>
              <cartesianY type="Float" precision="single"/>
              <cartesianZ type="Float" precision="single"/>
              <rowIndex type="Integer" minimum="0" maximum="1023"/>
              <columnIndex type="Integer" minimum="0" maximum="1023"/>
              <returnIndex type="Integer" minimum="256" maximum="256"/>
            </prototype>
            """;
        var spec = new E57Spec
        {
            PrototypeXml = prototype,
            Points = [],
            RecordCount = 2,
            RawPackets = E57Spec.DataPacket([
                Floats(10, 20), Floats(0, 0), Floats(0, 0),
                E57Spec.Bits(10, 0, 0), E57Spec.Bits(10, 0, 0),
                [],
            ]),
        };
        using var dir = new TempDirectory();
        using var doc = E57Document.Open(dir.Write("constant-return.e57", spec.Build()));
        var scan = Scan(doc);
        Assert.Equal([256L, 256L], scan.ReadRecords(NoTransform).Select(r => r.ReturnIndex!.Value));
        long before = GC.GetAllocatedBytesForCurrentThread();
        var grid = scan.ReadGrid();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(side, grid.Rows);
        Assert.Equal(side, grid.Columns);
        Assert.Equal(1, grid.FilledCells);
        Assert.Equal(1, grid.OverlappingRecords);
        // A constant return index cannot reorder records, so the first record keeps the cell.
        Assert.True(grid.TryGetCell(0, 0, out var first));
        Assert.Equal(new PclVector3(10, 0, 0), first.Position);
        // Four float fields and one flag byte per cell, plus small decoding overhead.
        Assert.True(allocated < 18L * side * side, $"Allocated {allocated} bytes for a constant return index grid.");
    }

    [Fact]
    public void Grid_With_A_Wide_Return_Index_Allocates_A_Compact_Rank_Array()
    {
        const int side = 1024;
        const string prototype = """
            <prototype type="Structure">
              <cartesianX type="Float" precision="single"/>
              <cartesianY type="Float" precision="single"/>
              <cartesianZ type="Float" precision="single"/>
              <rowIndex type="Integer" minimum="0" maximum="1023"/>
              <columnIndex type="Integer" minimum="0" maximum="1023"/>
              <returnIndex type="Integer" minimum="0" maximum="511"/>
            </prototype>
            """;
        var spec = new E57Spec
        {
            PrototypeXml = prototype,
            Points = [],
            RecordCount = 2,
            RawPackets = E57Spec.DataPacket([
                Floats(10, 20), Floats(0, 0), Floats(0, 0),
                E57Spec.Bits(10, 0, 0), E57Spec.Bits(10, 0, 0),
                E57Spec.Bits(9, 10, 9),
            ]),
        };
        using var dir = new TempDirectory();
        using var doc = E57Document.Open(dir.Write("wide-return.e57", spec.Build()));
        var scan = Scan(doc);
        Assert.Equal([10L, 9L], scan.ReadRecords(NoTransform).Select(r => r.ReturnIndex!.Value));
        long before = GC.GetAllocatedBytesForCurrentThread();
        var grid = scan.ReadGrid();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(side, grid.Rows);
        Assert.Equal(side, grid.Columns);
        Assert.Equal(1, grid.FilledCells);
        Assert.Equal(1, grid.OverlappingRecords);
        // The second record carries the lower return index and takes the cell.
        Assert.True(grid.TryGetCell(0, 0, out var cell));
        Assert.Equal(new PclVector3(20, 0, 0), cell.Position);
        // Four float fields, one flag byte and a byte rank per cell, plus small decoding overhead.
        Assert.True(allocated < 20L * side * side, $"Allocated {allocated} bytes for a 9-bit return index grid.");
    }

    [Theory]
    [InlineData(33, false, 19)]
    [InlineData(17, true, 23)]
    public void Grid_With_A_Wide_Declared_Return_Range_Allocates_Only_A_Byte_Rank_For_Small_Ranks(
        int returnBits, bool withIntensity, int bytesPerCellBudget)
    {
        const int side = 2048;
        string intensity = withIntensity
            ? """<intensity type="Integer" minimum="0" maximum="255"/>"""
            : "";
        string prototype = $"""
            <prototype type="Structure">
              <cartesianX type="Float" precision="single"/>
              <cartesianY type="Float" precision="single"/>
              <cartesianZ type="Float" precision="single"/>
              {intensity}
              <rowIndex type="Integer" minimum="0" maximum="{side - 1}"/>
              <columnIndex type="Integer" minimum="0" maximum="{side - 1}"/>
              <returnIndex type="Integer" minimum="0" maximum="{(1L << returnBits) - 1}"/>
            </prototype>
            """;
        var streams = new List<byte[]> { Floats(10, 20), Floats(0, 0), Floats(0, 0) };
        if (withIntensity) streams.Add([0, 0]);
        streams.Add(E57Spec.Bits(11, 0, 0));
        streams.Add(E57Spec.Bits(11, 0, 0));
        streams.Add(E57Spec.Bits(returnBits, 1, 0));
        var spec = new E57Spec
        {
            PrototypeXml = prototype,
            Points = [],
            RecordCount = 2,
            RawPackets = E57Spec.DataPacket(streams),
        };
        using var dir = new TempDirectory();
        using var doc = E57Document.Open(dir.Write("wide-declared-return.e57", spec.Build()));
        var scan = Scan(doc);
        long before = GC.GetAllocatedBytesForCurrentThread();
        var grid = scan.ReadGrid();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(side, grid.Rows);
        Assert.Equal(side, grid.Columns);
        Assert.Equal(1, grid.FilledCells);
        Assert.Equal(1, grid.OverlappingRecords);
        // The second record carries the lower return index and takes the cell.
        Assert.True(grid.TryGetCell(0, 0, out var cell));
        Assert.Equal(new PclVector3(20, 0, 0), cell.Position);
        Assert.True(allocated < bytesPerCellBudget * (long)side * side,
            $"Allocated {allocated} bytes for a grid with a {returnBits}-bit declared return range.");
    }

    [Theory]
    [InlineData(17, 65536, true, true)]
    [InlineData(17, 65536, true, false)]
    [InlineData(33, 4294967296, false, true)]
    [InlineData(33, 4294967296, false, false)]
    public void Grid_At_The_Cell_Limit_Does_Not_Widen_Every_Rank_For_One_Large_Return_Index(
        int returnBits, long high, bool withIntensity, bool highFirst)
    {
        const int side = 4096;
        Assert.Equal(E57ScanGrid.DefaultMaxCells, (long)side * side);
        string intensity = withIntensity
            ? """<intensity type="Integer" minimum="0" maximum="255"/>"""
            : "";
        string prototype = $"""
            <prototype type="Structure">
              <cartesianX type="Float" precision="single"/>
              <cartesianY type="Float" precision="single"/>
              <cartesianZ type="Float" precision="single"/>
              {intensity}
              <rowIndex type="Integer" minimum="0" maximum="{side - 1}"/>
              <columnIndex type="Integer" minimum="0" maximum="{side - 1}"/>
              <returnIndex type="Integer" minimum="0" maximum="{(1L << returnBits) - 1}"/>
            </prototype>
            """;
        var streams = new List<byte[]> { Floats(10, 20), Floats(0, 0), Floats(0, 0) };
        if (withIntensity) streams.Add([0, 0]);
        streams.Add(E57Spec.Bits(12, 0, 0));
        streams.Add(E57Spec.Bits(12, 0, 0));
        streams.Add(E57Spec.Bits(returnBits, highFirst ? high : 1, highFirst ? 1 : high));
        var spec = new E57Spec
        {
            PrototypeXml = prototype,
            Points = [],
            RecordCount = 2,
            RawPackets = E57Spec.DataPacket(streams),
        };
        using var dir = new TempDirectory();
        using var doc = E57Document.Open(dir.Write("grid-limit-return.e57", spec.Build()));
        var scan = Scan(doc);
        long before = GC.GetAllocatedBytesForCurrentThread();
        var grid = scan.ReadGrid();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(1, grid.FilledCells);
        Assert.Equal(1, grid.OverlappingRecords);
        Assert.True(grid.TryGetCell(0, 0, out var cell));
        Assert.Equal(new PclVector3(highFirst ? 20 : 10, 0, 0), cell.Position);
        // Four float fields, one flag and one rank byte per cell, plus intensity when present and a small overhead.
        long budget = (withIntensity ? 23L : 19L) * side * side;
        Assert.True(allocated < budget, $"Allocated {allocated} bytes for one large return index.");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Grid_Does_Not_Accumulate_Rank_Storage_For_Replaced_Wide_Returns(bool wideFirst)
    {
        const int indexBits = 10;
        const int side = 1 << indexBits;
        const int stride = 64;
        const int pairCount = side * side / stride / 2;
        const int pairsPerPacket = 512;
        string prototype = $"""
            <prototype type="Structure">
              <cartesianX type="Integer" minimum="10" maximum="11"/>
              <cartesianY type="Integer" minimum="0" maximum="0"/>
              <cartesianZ type="Integer" minimum="0" maximum="0"/>
              <intensity type="Integer" minimum="0" maximum="255"/>
              <rowIndex type="Integer" minimum="0" maximum="{side - 1}"/>
              <columnIndex type="Integer" minimum="0" maximum="{side - 1}"/>
              <returnIndex type="Integer" minimum="0" maximum="511"/>
            </prototype>
            """;
        using var packets = new MemoryStream();
        long[] x = new long[2 * pairsPerPacket];
        byte[] intensity = new byte[x.Length];
        long[] rows = new long[x.Length];
        long[] columns = new long[x.Length];
        long[] returns = new long[x.Length];
        for (int start = 0; start < pairCount; start += pairsPerPacket)
        {
            for (int i = 0; i < pairsPerPacket; i++)
            {
                int cell = (start + i) * stride;
                int wide = 2 * i + (wideFirst ? 0 : 1);
                int narrow = wide ^ 1;
                rows[wide] = rows[narrow] = cell / side;
                columns[wide] = columns[narrow] = cell % side;
                returns[wide] = 256;
                returns[narrow] = 1;
                x[narrow] = 1;
                intensity[narrow] = 255;
            }
            packets.Write(E57Spec.DataPacket([
                E57Spec.Bits(1, x), [], [], intensity,
                E57Spec.Bits(indexBits, rows), E57Spec.Bits(indexBits, columns), E57Spec.Bits(9, returns),
            ]));
        }
        var spec = new E57Spec
        {
            PrototypeXml = prototype,
            Points = [],
            RecordCount = 2 * pairCount,
            RawPackets = packets.ToArray(),
        };
        using var dir = new TempDirectory();
        using var doc = E57Document.Open(dir.Write("replaced-wide-returns.e57", spec.Build()));
        var scan = Scan(doc);

        long before = GC.GetAllocatedBytesForCurrentThread();
        var grid = scan.ReadGrid();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(pairCount, grid.FilledCells);
        Assert.Equal(pairCount, grid.OverlappingRecords);
        for (int i = 0; i < pairCount; i++)
        {
            int cell = i * stride;
            Assert.True(grid.TryGetCell(cell / side, cell % side, out var point));
            Assert.Equal(new PclVector3(11, 0, 0), point.Position);
            Assert.Equal(1f, point.Intensity);
        }
        // Five floats, one flag and one rank byte per cell, plus decoding overhead. At most one wide rank is live.
        Assert.True(allocated < 23L * side * side, $"Allocated {allocated} bytes for paired returns.");
    }

    [Fact]
    public void Grid_Compares_Large_Return_Indices_Cell_By_Cell()
    {
        const string prototype = """
            <prototype type="Structure">
              <cartesianX type="Float" precision="single"/>
              <cartesianY type="Float" precision="single"/>
              <cartesianZ type="Float" precision="single"/>
              <rowIndex type="Integer" minimum="0" maximum="0"/>
              <columnIndex type="Integer" minimum="0" maximum="129"/>
              <returnIndex type="Integer" minimum="0" maximum="9223372036854775807"/>
            </prototype>
            """;
        long[] columns = [0, 1, 0, 1, 63, 63, 64, 64, 129, 129, 0, 1];
        long[] returns = [1000, 700, 999, 800, 255, 254, 254, 255, long.MaxValue, long.MaxValue - 1, 998, 750];
        float[] x = [.. Enumerable.Range(1, columns.Length).Select(i => (float)i)];
        byte[] zeros = Floats(new float[columns.Length]);
        var spec = new E57Spec
        {
            PrototypeXml = prototype,
            Points = [],
            RecordCount = columns.Length,
            RawPackets = E57Spec.DataPacket([Floats(x), zeros, zeros, [], E57Spec.Bits(8, columns), E57Spec.Bits(63, returns)]),
        };
        using var dir = new TempDirectory();
        using var doc = E57Document.Open(dir.Write("large-return-cells.e57", spec.Build()));

        var grid = Scan(doc).ReadGrid();

        Assert.Equal(5, grid.FilledCells);
        Assert.Equal(7, grid.OverlappingRecords);
        foreach ((int column, double expected) in new[] { (0, 11.0), (1, 2.0), (63, 6.0), (64, 7.0), (129, 10.0) })
        {
            Assert.True(grid.TryGetCell(0, column, out var cell));
            Assert.Equal(expected, cell.Position.X);
        }
    }

    [Theory]
    [InlineData(9, 256)]
    [InlineData(17, 65536)]
    [InlineData(33, 4294967296)]
    public void Grid_Keeps_A_Return_Index_Wider_Than_A_Byte_When_Choosing_A_Cell(int bits, long high)
    {
        string prototype = $"""
            <prototype type="Structure">
              <cartesianX type="Float" precision="single"/>
              <cartesianY type="Float" precision="single"/>
              <cartesianZ type="Float" precision="single"/>
              <rowIndex type="Integer" minimum="0" maximum="0"/>
              <columnIndex type="Integer" minimum="0" maximum="0"/>
              <returnIndex type="Integer" minimum="0" maximum="{(1L << bits) - 1}"/>
            </prototype>
            """;
        // The first record has a wide return index and the second a low one, so the second must take the cell.
        var spec = new E57Spec
        {
            PrototypeXml = prototype,
            Points = [],
            RecordCount = 2,
            RawPackets = E57Spec.DataPacket([
                Floats(10, 20), Floats(0, 0), Floats(0, 0),
                [], [],
                E57Spec.Bits(bits, high, 1),
            ]),
        };
        using var dir = new TempDirectory();
        using var doc = E57Document.Open(dir.Write("wide-return-index.e57", spec.Build()));
        var scan = Scan(doc);

        Assert.Equal(new long[] { high, 1 }, scan.ReadRecords(NoTransform).Select(r => r.ReturnIndex!.Value));
        var grid = scan.ReadGrid();
        Assert.Equal(1, grid.FilledCells);
        Assert.Equal(1, grid.OverlappingRecords);
        Assert.True(grid.TryGetCell(0, 0, out var cell));
        Assert.Equal(new PclVector3(20, 0, 0), cell.Position);
    }

    [Fact]
    public void Grid_Keeps_The_Lowest_Return_Index_Of_A_Field_With_A_Non_Zero_Minimum()
    {
        const string prototype = """
            <prototype type="Structure">
              <cartesianX type="Float" precision="single"/>
              <cartesianY type="Float" precision="single"/>
              <cartesianZ type="Float" precision="single"/>
              <rowIndex type="Integer" minimum="0" maximum="0"/>
              <columnIndex type="Integer" minimum="0" maximum="1"/>
              <returnIndex type="Integer" minimum="256" maximum="511"/>
            </prototype>
            """;
        // Both records fall in cell (0, 0) with return indices 258 and 257, stored as offsets 2 and 1.
        var spec = new E57Spec
        {
            PrototypeXml = prototype,
            Points = [],
            RecordCount = 2,
            RawPackets = E57Spec.DataPacket([
                Floats(10, 20), Floats(0, 0), Floats(0, 0),
                [], E57Spec.Bits(1, 0, 0),
                E57Spec.Bits(8, 2, 1),
            ]),
        };
        using var dir = new TempDirectory();
        using var doc = E57Document.Open(dir.Write("offset-return-index.e57", spec.Build()));

        var grid = Scan(doc).ReadGrid();

        Assert.True(grid.TryGetCell(0, 0, out var cell));
        Assert.Equal(new PclVector3(20, 0, 0), cell.Position);
        Assert.Equal(1, grid.OverlappingRecords);
    }

    [Fact]
    public void A_Grid_Without_Index_Bounds_Uses_The_Field_Limits()
    {
        using var dir = new TempDirectory();
        using var doc = E57Document.Open(dir.Write("grid.e57", GridSpec(scanXml: "").Build()));

        var grid = Scan(doc).ReadGrid();

        Assert.Null(Scan(doc).IndexBounds);
        Assert.Equal(8, grid.Rows);
        Assert.Equal(4, grid.Columns);
        Assert.Equal(4, grid.FilledCells);
        Assert.Equal(0, grid.OutsideRecords);
        Assert.True(grid.TryGetCell(6, 0, out _));
    }

    [Fact]
    public void A_Decimated_Grid_Keeps_One_Point_Per_Block_Of_Cells()
    {
        using var dir = new TempDirectory();
        using var doc = E57Document.Open(dir.Write("grid.e57", GridSpec().Build()));

        var grid = Scan(doc).ReadGrid(decimation: 2);

        Assert.Equal(2, grid.Rows);
        Assert.Equal(2, grid.Columns);
        Assert.Equal(2, grid.Decimation);
        Assert.Equal(2, grid.FilledCells);
        Assert.Equal(2, grid.OverlappingRecords);

        // Rows 0..1 and columns 0..1 fall in one cell; the first record that reached it stays.
        Assert.True(grid.TryGetCell(0, 0, out var cell));
        Assert.Equal(5.0, cell.Depth, 6);
        Assert.True(grid.TryGetCell(1, 1, out _));
    }

    [Fact]
    public void A_Grid_Larger_Than_The_Cell_Limit_Is_Refused_Before_Reading()
    {
        using var dir = new TempDirectory();
        using var doc = E57Document.Open(dir.Write("grid.e57", GridSpec().Build()));

        var error = Assert.Throws<NotSupportedException>(() => Scan(doc).ReadGrid(maxCells: 11));
        Assert.Contains("decimation", error.Message);
        Assert.Throws<ArgumentOutOfRangeException>(() => Scan(doc).ReadGrid(decimation: 0));
    }

    [Fact]
    public void A_Scan_Without_Grid_Indices_Cannot_Be_Read_As_A_Grid()
    {
        using var dir = new TempDirectory();
        using var doc = E57Document.Open(dir.Write("plain.e57", new E57Spec().Build()));
        var scan = Scan(doc);

        Assert.False(scan.HasGridIndices);
        Assert.All(scan.ReadRecords(new PclReadOptions { MaxPoints = 3 }), r => Assert.Null(r.Row));
        Assert.Throws<NotSupportedException>(() => scan.ReadGrid());
    }

    [Theory]
    [InlineData("", 2)]
    [InlineData("""<columnMaximum type="Integer"/>""", 1)]
    public void Grid_Uses_Prototype_Only_For_Missing_Column_Bounds(string columnBounds, int expectedColumns)
    {
        const string prototype = """
            <prototype type="Structure">
              <cartesianX type="Float" precision="single"/>
              <cartesianY type="Float" precision="single"/>
              <cartesianZ type="Float" precision="single"/>
              <rowIndex type="Integer" minimum="0" maximum="0"/>
              <columnIndex type="Integer" minimum="0" maximum="1"/>
            </prototype>
            """;
        var spec = new E57Spec
        {
            PrototypeXml = prototype,
            ScanXml = $"""
                <indexBounds type="Structure">
                  <rowMinimum type="Integer"/><rowMaximum type="Integer"/>
                  {columnBounds}
                </indexBounds>
                """,
            Points = [],
            RecordCount = 1,
            RawPackets = E57Spec.DataPacket([Floats(1), Floats(0), Floats(0), [], E57Spec.Bits(1, 1)]),
        };
        using var dir = new TempDirectory();
        using var doc = E57Document.Open(dir.Write("grid.e57", spec.Build()));

        var grid = Scan(doc).ReadGrid();

        Assert.Equal(expectedColumns, grid.Columns);
        Assert.Equal(expectedColumns - 1, grid.FilledCells);
        Assert.Equal(2 - expectedColumns, grid.OutsideRecords);
        if (expectedColumns == 2) Assert.True(grid.TryGetCell(0, 1, out _));
    }

    [Fact]
    public void Grid_Cells_Keep_The_Point_Colour()
    {
        const string prototype = """
            <prototype type="Structure">
              <cartesianX type="Float" precision="single"/>
              <cartesianY type="Float" precision="single"/>
              <cartesianZ type="Float" precision="single"/>
              <colorRed type="Integer" minimum="0" maximum="255"/>
              <colorGreen type="Integer" minimum="0" maximum="255"/>
              <colorBlue type="Integer" minimum="0" maximum="255"/>
              <rowIndex type="Integer" minimum="0" maximum="0"/>
              <columnIndex type="Integer" minimum="0" maximum="1"/>
            </prototype>
            """;
        var spec = new E57Spec
        {
            PrototypeXml = prototype,
            Points = [],
            RecordCount = 1,
            RawPackets = E57Spec.DataPacket([Floats(1), Floats(0), Floats(0), [200], [100], [50], [], E57Spec.Bits(1, 1)]),
        };
        using var dir = new TempDirectory();
        using var doc = E57Document.Open(dir.Write("colour-grid.e57", spec.Build()));

        var grid = Scan(doc).ReadGrid();

        Assert.True(grid.HasColors);
        Assert.Equal(1, grid.Rows);
        Assert.Equal(2, grid.Columns);
        Assert.True(grid.TryGetCell(0, 1, out var cell));
        Assert.Equal(new PclColor(200, 100, 50), cell.Color);
        Assert.Equal(new byte[] { 0, 0, 0, 200, 100, 50 }, grid.CreateColorImage());
    }

    private const string TimePrototype = """
        <prototype type="Structure">
          <cartesianX type="Float" precision="single"/>
          <cartesianY type="Float" precision="single"/>
          <cartesianZ type="Float" precision="single"/>
          <timeStamp type="Float"/>
          <isTimeStampInvalid type="Integer" minimum="0" maximum="1"/>
        </prototype>
        """;

    // 1 January 2020, 00:00:00 UTC is this many GPS seconds: GPS time was 18 seconds ahead of UTC then.
    private static readonly double Gps2020 = (new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero) - E57DateTime.GpsEpoch).TotalSeconds + 18;

    [Fact]
    public void Acquisition_Times_And_Point_Time_Stamps_Are_Read()
    {
        string times = $"""
            <acquisitionStart type="Structure"><dateTimeValue type="Float">{Gps2020.ToString("R", System.Globalization.CultureInfo.InvariantCulture)}</dateTimeValue><isAtomicClockReferenced type="Integer">1</isAtomicClockReferenced></acquisitionStart>
            <acquisitionEnd type="Structure"><dateTimeValue type="Float">{(Gps2020 + 90).ToString("R", System.Globalization.CultureInfo.InvariantCulture)}</dateTimeValue></acquisitionEnd>
            """;
        var spec = new E57Spec
        {
            PrototypeXml = TimePrototype,
            ScanXml = times,
            RootXml = """<creationDateTime type="Structure"><dateTimeValue type="Float">0</dateTimeValue></creationDateTime>""",
            Points = [],
            RecordCount = 3,
            RawPackets = E57Spec.DataPacket([Floats(1, 2, 3), Floats(0, 0, 0), Floats(0, 0, 0), Doubles(0.5, 1.25, 9), E57Spec.Bits(1, 0, 0, 1)]),
        };
        using var dir = new TempDirectory();
        using var doc = E57Document.Open(dir.Write("times.e57", spec.Build()));
        var scan = Scan(doc);

        Assert.Equal("1980-01-06T00:00:00Z", doc.Metadata["CreationDateTime"]);
        Assert.True(scan.HasTimeStamps);
        Assert.Equal(new E57DateTime(Gps2020, IsAtomicClockReferenced: true), scan.AcquisitionStart);
        Assert.False(scan.AcquisitionEnd!.Value.IsAtomicClockReferenced);
        Assert.Equal(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero), scan.AcquisitionStart!.Value.ToUtc());
        Assert.Equal("2020-01-01T00:00:00Z", scan.Properties["AcquisitionStart"]);
        Assert.Equal("2020-01-01T00:01:30Z", scan.Properties["AcquisitionEnd"]);

        var records = scan.ReadRecords(NoTransform).ToList();
        Assert.Equal(0.5, records[0].TimeStamp);
        Assert.Equal(1.25, records[1].TimeStamp);
        Assert.Null(records[2].TimeStamp);

        // A time stamp counts from the start of the acquisition.
        var taken = scan.AcquisitionStart.Value.AddSeconds(records[1].TimeStamp!.Value).ToUtc();
        Assert.Equal(new DateTimeOffset(2020, 1, 1, 0, 0, 1, 250, TimeSpan.Zero), taken);
    }

    [Theory]
    [InlineData(1981, 6, 30, 23, 59, 59, 0)]
    [InlineData(1981, 7, 1, 0, 0, 0, 1)]
    [InlineData(2016, 12, 31, 23, 59, 59, 17)]
    [InlineData(2017, 1, 1, 0, 0, 0, 18)]
    [InlineData(2026, 12, 14, 8, 0, 0, 18)]
    public void Gps_Seconds_Turn_Into_Utc_With_The_Leap_Seconds_Of_Their_Time(int year, int month, int day, int hour, int minute, int second, int leap)
    {
        var utc = new DateTimeOffset(year, month, day, hour, minute, second, TimeSpan.Zero);
        var time = new E57DateTime((utc - E57DateTime.GpsEpoch).TotalSeconds + leap);

        Assert.Equal(leap, time.LeapSecondOffset);
        Assert.Equal(utc, time.ToUtc());
    }

    [Fact]
    public void A_Gps_Time_Outside_The_Date_Range_Is_Refused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new E57DateTime(double.NaN).ToUtc());
        Assert.Throws<ArgumentOutOfRangeException>(() => new E57DateTime(1e300).ToUtc());
        Assert.Equal(E57DateTime.GpsEpoch, new E57DateTime(0).ToUtc());
    }

    [Fact]
    public void Float_Colour_Channels_Are_Scaled_Between_The_Colour_Limits()
    {
        const string prototype = """
            <prototype type="Structure">
              <cartesianX type="Float" precision="single"/>
              <cartesianY type="Float" precision="single"/>
              <cartesianZ type="Float" precision="single"/>
              <colorRed type="Float" precision="single"/>
              <colorGreen type="Float" precision="single"/>
              <colorBlue type="Float" precision="single"/>
            </prototype>
            """;
        const string limits = """
            <colorLimits type="Structure">
              <colorRedMinimum type="Float">0</colorRedMinimum><colorRedMaximum type="Float">1</colorRedMaximum>
              <colorGreenMinimum type="Float">0</colorGreenMinimum><colorGreenMaximum type="Float">1</colorGreenMaximum>
              <colorBlueMinimum type="Float">0</colorBlueMinimum><colorBlueMaximum type="Float">1</colorBlueMaximum>
            </colorLimits>
            """;
        byte[] packet = E57Spec.DataPacket([Floats(1), Floats(1), Floats(1), Floats(1), Floats(0.5f), Floats(2)]);
        using var dir = new TempDirectory();
        using var withLimits = E57Document.Open(dir.Write("limits.e57",
            new E57Spec { PrototypeXml = prototype, ScanXml = limits, Points = [], RecordCount = 1, RawPackets = packet }.Build()));
        using var withoutLimits = E57Document.Open(dir.Write("no-limits.e57",
            new E57Spec { PrototypeXml = prototype, Points = [], RecordCount = 1, RawPackets = packet }.Build()));

        Assert.True(withLimits.Scans[0].HasColors);
        Assert.Equal(new PclColor(255, 128, 255), withLimits.Scans[0].ReadPoints(NoTransform).Single().Color);

        // A Float channel says nothing of its range, so without colour limits the scan has no colour.
        Assert.False(withoutLimits.Scans[0].HasColors);
        Assert.Null(withoutLimits.Scans[0].ReadPoints(NoTransform).Single().Color);
    }

    [Fact]
    public void A_Codec_Other_Than_Bit_Packing_Lists_The_Scan_But_Is_Not_Decoded()
    {
        var spec = new E57Spec { CodecsXml = """<vectorChild type="Structure"><inputs type="Vector"/></vectorChild>""" };
        using var dir = new TempDirectory();
        using var doc = E57Document.Open(dir.Write("codec.e57", spec.Build()));

        Assert.Single(doc.Scans);
        Assert.Throws<NotSupportedException>(() => Scan(doc).ReadPoints().ToList());
    }
}
