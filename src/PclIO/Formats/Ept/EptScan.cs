using PclIO.Formats.Laz;
using PclIO.Internal;

namespace PclIO.Formats.Ept;

/// <summary>Streams points from an Entwine Point Tile (EPT) octree dataset.</summary>
public sealed class EptScan : PclScan
{
    private const int MaxTileMemory = 64 * 1024 * 1024; // 64 MB max per tile
    private const int BinaryBatchBytes = 64 * 1024;

    /// <inheritdoc />
    public override string Id { get; }

    /// <inheritdoc />
    public override string Name { get; }

    /// <inheritdoc />
    public override long PointCount { get; }

    /// <summary>Path to the EPT manifest file.</summary>
    public string FilePath { get; }

    /// <inheritdoc />
    public override bool HasColors { get; }

    /// <inheritdoc />
    public override bool HasIntensities { get; }

    /// <inheritdoc />
    public override bool HasNormals { get; }

    private readonly IReadOnlyList<EptNode> _nodes;
    private readonly IReadOnlyList<EptDimension> _schema;
    private readonly string _dataType;
    private readonly PclVector3? _nodePadding;

    internal EptScan(
        string id,
        string name,
        long pointCount,
        PclBounds bounds,
        PclBounds octreeBounds,
        string filePath,
        IReadOnlyList<EptNode> nodes,
        IReadOnlyList<EptDimension> schema,
        string dataType)
    {
        Id = id;
        Name = name;
        PointCount = pointCount;
        Bounds = bounds;
        FilePath = filePath;
        _nodes = nodes;
        _schema = schema;
        _dataType = dataType.ToLowerInvariant();
        _nodePadding = HasConsistentNodeCounts() ? GetNodePadding(octreeBounds) : null;

        HasColors = schema.Any(d => d.Name is "Red" or "COLOR_0") || _dataType == "laszip";
        HasIntensities = schema.Any(d => d.Name is "Intensity") || _dataType == "laszip";
        HasNormals = schema.Any(d => d.Name is "NormalX" or "Normal");
    }

    /// <inheritdoc />
    public override IEnumerable<PclPoint> ReadPoints(PclReadOptions? options = null)
    {
        return ReadPointsFromNodes(NodesForRead(options), options);
    }

    // The full reader stops after PointCount points. When counts are unknown or disagree,
    // skipping earlier tiles could change which points fall inside that existing limit.
    private bool HasConsistentNodeCounts()
    {
        long remaining = PointCount;
        foreach (var node in _nodes)
        {
            if (node.PointCount <= 0 || node.PointCount > remaining) return false;
            remaining -= node.PointCount;
        }
        return remaining == 0;
    }

    // Only prune when the tile coordinates come from a known integer schema. LASzip tiles
    // have their own header scale and offset; floating-point schemas need a different error bound.
    private PclVector3? GetNodePadding(PclBounds root)
    {
        if (_dataType == "laszip") return null;
        double? Padding(string axis, double min, double max)
        {
            var dims = _schema.Where(d => d.Name.Equals(axis, StringComparison.OrdinalIgnoreCase) ||
                d.Name.Equals("pos_" + axis, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (dims.Length != 1) return null;
            var dim = dims[0];
            if (dim.Type is not ("signed" or "unsigned") || dim.Size is not (1 or 2 or 4) ||
                !double.IsFinite(dim.Scale) || dim.Scale <= 0 || !double.IsFinite(dim.Offset) ||
                !double.IsFinite(max - min)) return null;

            // Allow one encoded step for quantization across a voxel face, plus roundoff
            // from the voxel calculation and dequantization (including a large offset).
            double magnitude = Math.Max(Math.Max(Math.Abs(min), Math.Abs(max)),
                Math.Max(Math.Abs(dim.Offset), dim.Scale * uint.MaxValue));
            double padding = dim.Scale + magnitude * (16 * 2.2204460492503131e-16);
            return double.IsFinite(padding) ? padding : null;
        }

        double? x = Padding("X", root.Min.X, root.Max.X);
        double? y = Padding("Y", root.Min.Y, root.Max.Y);
        double? z = Padding("Z", root.Min.Z, root.Max.Z);
        return x.HasValue && y.HasValue && z.HasValue ? new(x.Value, y.Value, z.Value) : null;
    }

    internal IEnumerable<EptNode> NodesForRead(PclReadOptions? options)
    {
        // Skipping tiles with a sampling step changes the phase of the running record index.
        // Strict reads retain their existing validation, and transformed queries are not local.
        if (options is not { Bounds: { } bounds, SubsampleStep: 1, Strict: false } ||
            (options.ApplyTransform && !Transform.IsIdentity) || _nodePadding is not { } padding)
            return _nodes;
        if (bounds.IsEmpty) return [];

        PclBounds candidate = new(
            new(Math.BitDecrement(bounds.Min.X - padding.X),
                Math.BitDecrement(bounds.Min.Y - padding.Y),
                Math.BitDecrement(bounds.Min.Z - padding.Z)),
            new(Math.BitIncrement(bounds.Max.X + padding.X),
                Math.BitIncrement(bounds.Max.Y + padding.Y),
                Math.BitIncrement(bounds.Max.Z + padding.Z)));
        return _nodes.Where(node => !FiniteBounds(node.Bounds) || node.Bounds.Intersects(candidate));
    }

    private static bool FiniteBounds(PclBounds bounds) => !bounds.IsEmpty &&
        double.IsFinite(bounds.Min.X) && double.IsFinite(bounds.Min.Y) && double.IsFinite(bounds.Min.Z) &&
        double.IsFinite(bounds.Max.X) && double.IsFinite(bounds.Max.Y) && double.IsFinite(bounds.Max.Z);

    /// <summary>Streams points from the specified octree nodes.</summary>
    internal IEnumerable<PclPoint> ReadPointsFromNodes(IEnumerable<EptNode> nodes, PclReadOptions? options = null) =>
        PclReadOptions.ReadFiltered(options, raw => ReadPointsFromNodesCore(nodes, raw));

    private IEnumerable<PclPoint> ReadPointsFromNodesCore(IEnumerable<EptNode> nodes, PclReadOptions? options)
    {
        options ??= PclReadOptions.Default;
        long targetCount = options.MaxPoints ?? PointCount;
        if (targetCount <= 0 || PointCount <= 0) yield break;
        targetCount = Math.Min(targetCount, PointCount);
        int step = Math.Max(1, options.SubsampleStep);

        long yielded = 0;
        long globalIndex = 0;

        // Resolve schema layout offsets for binary / zstandard streams
        int recordSize = _schema.Sum(d => d.Size);
        int xOff = -1, yOff = -1, zOff = -1;
        int intOff = -1, classOff = -1;
        int redOff = -1, greenOff = -1, blueOff = -1;
        int nxOff = -1, nyOff = -1, nzOff = -1;

        EptDimension? xDim = null, yDim = null, zDim = null;
        EptDimension? intDim = null, classDim = null;
        EptDimension? redDim = null, greenDim = null, blueDim = null;
        EptDimension? nxDim = null, nyDim = null, nzDim = null;

        int curOff = 0;
        foreach (var dim in _schema)
        {
            string name = dim.Name.ToLowerInvariant();
            if (name is "x" or "pos_x") { xOff = curOff; xDim = dim; }
            else if (name is "y" or "pos_y") { yOff = curOff; yDim = dim; }
            else if (name is "z" or "pos_z") { zOff = curOff; zDim = dim; }
            else if (name is "intensity") { intOff = curOff; intDim = dim; }
            else if (name is "classification") { classOff = curOff; classDim = dim; }
            else if (name is "red") { redOff = curOff; redDim = dim; }
            else if (name is "green") { greenOff = curOff; greenDim = dim; }
            else if (name is "blue") { blueOff = curOff; blueDim = dim; }
            else if (name is "normalx") { nxOff = curOff; nxDim = dim; }
            else if (name is "normaly") { nyOff = curOff; nyDim = dim; }
            else if (name is "normalz") { nzOff = curOff; nzDim = dim; }

            curOff += dim.Size;
        }

        foreach (var node in nodes)
        {
            if (node.DataPath == null || !File.Exists(node.DataPath)) continue;

            if (_dataType == "laszip")
            {
                using var lazDoc = LazDocument.Open(node.DataPath);
                foreach (var p in lazDoc.ReadAllPoints())
                {
                    if (globalIndex % step == 0)
                    {
                        var pt = p with { Index = (ulong)yielded };
                        if (options.ApplyTransform)
                            pt = pt with { Position = Transform.TransformPoint(pt.Position) };

                        yield return pt;
                        yielded++;
                        if (yielded >= targetCount) yield break;
                    }
                    globalIndex++;
                }
            }
            else
            {
                // Zstandard still needs one decoded tile; binary data can be read in whole-record batches.
                using var binaryStream = _dataType == "binary" ? File.OpenRead(node.DataPath) : null;
                byte[] dataBytes;
                long tileBytes;
                if (binaryStream is null)
                {
                    byte[] zstBytes = File.ReadAllBytes(node.DataPath);
                    if (zstBytes.Length > MaxTileMemory)
                        throw FormatError.Corrupted($"EPT zstandard tile '{node.DataPath}' exceeds memory limit.");
                    dataBytes = ZstdDecoder.Decompress(zstBytes, MaxTileMemory);
                    tileBytes = dataBytes.Length;
                }
                else
                {
                    tileBytes = binaryStream.Length;
                    if (tileBytes > MaxTileMemory)
                        throw FormatError.Corrupted($"EPT binary tile '{node.DataPath}' exceeds memory limit.");
                    dataBytes = [];
                }

                if (recordSize <= 0) continue;
                if (tileBytes % recordSize != 0)
                    throw FormatError.Truncated($"EPT tile '{node.DataPath}' size {tileBytes} is not a multiple of point record size {recordSize}.");

                int tilePoints = (int)(tileBytes / recordSize);
                int batchPoints = Math.Max(1, BinaryBatchBytes / recordSize);
                if (binaryStream is not null && tilePoints > 0)
                    dataBytes = new byte[Math.Min(tilePoints, batchPoints) * recordSize];

                int nextRead = 0, recStart = 0;
                for (int i = 0; i < tilePoints; i++)
                {
                    if (binaryStream is not null && i == nextRead)
                    {
                        int records = Math.Min(batchPoints, tilePoints - i);
                        binaryStream.ReadExactly(dataBytes.AsSpan(0, records * recordSize));
                        nextRead += records;
                        recStart = 0;
                    }

                    int recordOffset = recStart;
                    recStart += recordSize;

                    if (xDim == null || yDim == null || zDim == null) continue;
                    // Count stored records, including non-finite ones, before decoding selected points.
                    if (globalIndex++ % step != 0) continue;

                    var rec = dataBytes.AsSpan(recordOffset, recordSize);

                    double x = ReadDimValue(rec.Slice(xOff, xDim.Size), xDim);
                    double y = ReadDimValue(rec.Slice(yOff, yDim.Size), yDim);
                    double z = ReadDimValue(rec.Slice(zOff, zDim.Size), zDim);

                    if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z)) continue;

                    float? intensity = null;
                    if (intDim != null)
                    {
                        double rawInt = ReadDimValue(rec.Slice(intOff, intDim.Size), intDim);
                        intensity = (float)(rawInt / (intDim.Size == 1 ? 255.0 : 65535.0));
                    }

                    byte? classification = null;
                    if (classDim != null)
                    {
                        classification = (byte)ReadDimValue(rec.Slice(classOff, classDim.Size), classDim);
                    }

                    PclColor? color = null;
                    if (redDim != null && greenDim != null && blueDim != null)
                    {
                        double rVal = ReadDimValue(rec.Slice(redOff, redDim.Size), redDim);
                        double gVal = ReadDimValue(rec.Slice(greenOff, greenDim.Size), greenDim);
                        double bVal = ReadDimValue(rec.Slice(blueOff, blueDim.Size), blueDim);
                        byte r = (byte)(redDim.Size == 2 ? Math.Clamp(rVal / 257.0, 0, 255) : Math.Clamp(rVal, 0, 255));
                        byte g = (byte)(greenDim.Size == 2 ? Math.Clamp(gVal / 257.0, 0, 255) : Math.Clamp(gVal, 0, 255));
                        byte b = (byte)(blueDim.Size == 2 ? Math.Clamp(bVal / 257.0, 0, 255) : Math.Clamp(bVal, 0, 255));
                        color = new PclColor(r, g, b);
                    }

                    PclVector3? normal = null;
                    if (nxDim != null && nyDim != null && nzDim != null)
                    {
                        double nx = ReadDimValue(rec.Slice(nxOff, nxDim.Size), nxDim);
                        double ny = ReadDimValue(rec.Slice(nyOff, nyDim.Size), nyDim);
                        double nz = ReadDimValue(rec.Slice(nzOff, nzDim.Size), nzDim);
                        normal = new PclVector3(nx, ny, nz);
                    }

                    var pt = new PclPoint(new PclVector3(x, y, z), Color: color, Intensity: intensity,
                        Normal: normal, Classification: classification, Index: (ulong)yielded);
                    if (options.ApplyTransform)
                        pt = pt with { Position = Transform.TransformPoint(pt.Position) };

                    yield return pt;
                    yielded++;
                    if (yielded >= targetCount) yield break;
                }
            }
        }
    }

    private static double ReadDimValue(ReadOnlySpan<byte> span, EptDimension dim)
    {
        double raw = dim.Type switch
        {
            "signed" => dim.Size switch
            {
                1 => (sbyte)span[0],
                2 => Bytes.ReadInt16LE(span),
                4 => Bytes.ReadInt32LE(span),
                8 => Bytes.ReadInt64LE(span),
                _ => 0
            },
            "unsigned" => dim.Size switch
            {
                1 => span[0],
                2 => Bytes.ReadUInt16LE(span),
                4 => Bytes.ReadUInt32LE(span),
                8 => Bytes.ReadUInt64LE(span),
                _ => 0
            },
            "float" => dim.Size switch
            {
                4 => Bytes.ReadSingleLE(span),
                8 => Bytes.ReadDoubleLE(span),
                _ => 0
            },
            _ => 0
        };

        return (raw * dim.Scale) + dim.Offset;
    }
}
