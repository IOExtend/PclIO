using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using PclIO.Internal;

namespace PclIO.Formats.Tiles3d;

/// <summary>Represents a point cloud scan stored in an OGC 3D Tiles .pnts tile file.</summary>
public sealed class PntsScan : PclScan
{
    private const int PntsHeaderSize = 28;
    private const int MaxTileBytes = 512 * 1024 * 1024;
    private const int MaxPointsLimit = 500_000_000;

    private readonly string _filePath;
    private readonly int _ftJsonOffset;
    private readonly int _ftJsonLen;
    private readonly int _ftBinOffset;
    private readonly int _ftBinLen;
    private readonly int _btJsonOffset;
    private readonly int _btJsonLen;
    private readonly int _btBinOffset;
    private readonly int _btBinLen;

    // Feature table attributes
    private readonly bool _isQuantized;
    private readonly int _posOffset;
    private readonly PclVector3 _qOffset;
    private readonly PclVector3 _qScale;
    private readonly PclVector3? _rtcCenter;

    private readonly ColorFormat _colorFormat;
    private readonly int _colOffset;
    private readonly PclColor _constantColor;

    private readonly NormalFormat _normalFormat;
    private readonly int _normOffset;

    // Batch table attributes
    private readonly BatchProperty? _intensityProp;
    private readonly BatchProperty? _classProp;

    // In a batched tile each point's BATCH_ID picks its value in the batch table: the IDs' offset in the feature table
    // binary (or -1 for no batches), their size in bytes and the number of batches
    private readonly int _batchIdOffset = -1;
    private readonly int _batchIdSize;
    private readonly long _batchLength;

    /// <inheritdoc />
    public override string Id { get; }

    /// <inheritdoc />
    public override string Name { get; }

    /// <inheritdoc />
    public override long PointCount { get; }

    /// <inheritdoc />
    public override bool HasColors => _colorFormat != ColorFormat.None;

    /// <inheritdoc />
    public override bool HasNormals => _normalFormat != NormalFormat.None;

    /// <inheritdoc />
    public override bool HasIntensities => _intensityProp != null;

    /// <summary>What opening the tile left out, such as a batch table channel of a type that is not read.</summary>
    internal IReadOnlyList<string> OpenWarnings { get; }

    /// <summary>Relative-to-center offset vector defined in the feature table, or null.</summary>
    public PclVector3? RtcCenter => _rtcCenter;

    /// <summary>True when position coordinates are stored as 16-bit quantised values.</summary>
    public bool IsQuantized => _isQuantized;

    private enum ColorFormat { None, Rgb, Rgba, Rgb565, ConstantRgba }
    private enum NormalFormat { None, Vec3Float, Oct16p }

    private sealed class BatchProperty
    {
        public required string Name { get; init; }
        public bool IsBinary { get; init; }
        public int ByteOffset { get; init; }
        public string? ComponentType { get; init; }
        // JSON values: an intensity per entry with NaN for null (JSON holds no NaN), or a class already rounded and clamped
        // to 0..255 with -1 for null
        public float[]? JsonIntensities { get; init; }
        public short[]? JsonClasses { get; init; }
    }

    private PntsScan(
        string filePath,
        string id,
        string name,
        long pointCount,
        PclTransform transform,
        PclBounds bounds,
        int ftJsonOffset, int ftJsonLen,
        int ftBinOffset, int ftBinLen,
        int btJsonOffset, int btJsonLen,
        int btBinOffset, int btBinLen,
        bool isQuantized, int posOffset, PclVector3 qOffset, PclVector3 qScale, PclVector3? rtcCenter,
        ColorFormat colorFormat, int colOffset, PclColor constantColor,
        NormalFormat normalFormat, int normOffset,
        BatchProperty? intensityProp, BatchProperty? classProp,
        int batchIdOffset, int batchIdSize, long batchLength, List<string> warnings)
    {
        OpenWarnings = warnings;
        _filePath = filePath;
        Id = id;
        Name = name;
        PointCount = pointCount;
        Transform = transform;
        Bounds = bounds;

        _ftJsonOffset = ftJsonOffset;
        _ftJsonLen = ftJsonLen;
        _ftBinOffset = ftBinOffset;
        _ftBinLen = ftBinLen;
        _btJsonOffset = btJsonOffset;
        _btJsonLen = btJsonLen;
        _btBinOffset = btBinOffset;
        _btBinLen = btBinLen;

        _isQuantized = isQuantized;
        _posOffset = posOffset;
        _qOffset = qOffset;
        _qScale = qScale;
        _rtcCenter = rtcCenter;

        _colorFormat = colorFormat;
        _colOffset = colOffset;
        _constantColor = constantColor;

        _normalFormat = normalFormat;
        _normOffset = normOffset;

        _intensityProp = intensityProp;
        _classProp = classProp;
        _batchIdOffset = batchIdOffset;
        _batchIdSize = batchIdSize;
        _batchLength = batchLength;

        _properties["Format"] = "3D Tiles Point Cloud (.pnts)";
        _properties["PointsLength"] = pointCount.ToString(CultureInfo.InvariantCulture);
        _properties["IsQuantized"] = isQuantized.ToString();
        if (rtcCenter.HasValue)
            _properties["RTC_CENTER"] = string.Create(CultureInfo.InvariantCulture, $"{rtcCenter.Value.X:F6}, {rtcCenter.Value.Y:F6}, {rtcCenter.Value.Z:F6}");
        if (colorFormat != ColorFormat.None)
            _properties["ColorFormat"] = colorFormat.ToString();
        if (normalFormat != NormalFormat.None)
            _properties["NormalFormat"] = normalFormat.ToString();
        if (intensityProp != null)
            _properties["HasIntensity"] = "True";
    }

    /// <summary>Creates a <see cref="PntsScan"/> by inspecting a .pnts tile file on disk.</summary>
    public static PntsScan FromFile(
        string filePath,
        string id,
        string name,
        PclTransform transform,
        PclBounds? declaredBounds = null)
    {
        using var stream = File.OpenRead(filePath);
        long fileLength = stream.Length;

        if (fileLength < PntsHeaderSize)
            throw FormatError.Truncated($"header of at least {PntsHeaderSize} bytes");

        Span<byte> header = stackalloc byte[PntsHeaderSize];
        stream.ReadExactly(header);

        if (header[0] != 0x70 || header[1] != 0x6E || header[2] != 0x74 || header[3] != 0x73) // "pnts"
            throw FormatError.Corrupted($"Invalid magic signature in '{filePath}'.");

        uint version = BinaryPrimitives.ReadUInt32LittleEndian(header[4..8]);
        if (version != 1)
            throw FormatError.Unsupported($"Unsupported .pnts version {version}; expected 1.");

        uint byteLength = BinaryPrimitives.ReadUInt32LittleEndian(header[8..12]);
        uint ftJsonLen = BinaryPrimitives.ReadUInt32LittleEndian(header[12..16]);
        uint ftBinLen = BinaryPrimitives.ReadUInt32LittleEndian(header[16..20]);
        uint btJsonLen = BinaryPrimitives.ReadUInt32LittleEndian(header[20..24]);
        uint btBinLen = BinaryPrimitives.ReadUInt32LittleEndian(header[24..28]);

        if (byteLength < PntsHeaderSize)
            throw FormatError.Corrupted($"Invalid tile byte length: {byteLength}");

        ulong calculatedSize = 28UL + ftJsonLen + ftBinLen + btJsonLen + btBinLen;
        if (calculatedSize != byteLength)
            throw FormatError.Corrupted($"Tile byteLength ({byteLength}) does not match sum of sections ({calculatedSize}).");

        if (fileLength < byteLength)
            throw FormatError.Truncated($"expected {byteLength} bytes but file has {fileLength} bytes");

        if (fileLength != byteLength && declaredBounds == null)
            throw FormatError.Corrupted($"File length ({fileLength}) does not match tile byte length ({byteLength}).");

        if (byteLength > MaxTileBytes)
            throw FormatError.Unsupported($"Tile size ({byteLength} bytes) exceeds safety limit of {MaxTileBytes} bytes.");

        int ftJsonOffset = 28;
        int ftBinOffset = ftJsonOffset + (int)ftJsonLen;
        int btJsonOffset = ftBinOffset + (int)ftBinLen;
        int btBinOffset = btJsonOffset + (int)btJsonLen;

        // Read Feature Table JSON
        byte[] ftJsonBytes = new byte[ftJsonLen];
        stream.Position = ftJsonOffset;
        stream.ReadExactly(ftJsonBytes);

        JsonDocument ftDoc;
        try
        {
            ftDoc = JsonDocument.Parse(ftJsonBytes);
        }
        catch (JsonException ex)
        {
            throw FormatError.Corrupted($"Malformed Feature Table JSON in '{filePath}': {ex.Message}");
        }

        long pointCount;
        bool isQuantized = false;
        int posOffset = -1;
        PclVector3 qOffset = PclVector3.Zero;
        PclVector3 qScale = PclVector3.One;
        PclVector3? rtcCenter = null;

        ColorFormat colorFormat = ColorFormat.None;
        int colOffset = -1;
        PclColor constantColor = new(255, 255, 255, 255);

        NormalFormat normalFormat = NormalFormat.None;
        int normOffset = -1;

        bool perBatch;
        int batchOffset = -1;
        string batchType = "UNSIGNED_SHORT";
        long batchLength;
        using (ftDoc)
        {
            // Inside the using, so a rejected table still returns the parser's buffer
            JsonValues.RequireValidNames(ftJsonBytes, "PNTS feature table");
            var ftRoot = ftDoc.RootElement;
            if (ftRoot.ValueKind != JsonValueKind.Object)
                throw FormatError.Corrupted("Feature table root must be a JSON object.");

            if (!ftRoot.TryGetProperty("POINTS_LENGTH", out var plElem))
                throw FormatError.Corrupted("Feature table is missing valid 'POINTS_LENGTH'.");
            pointCount = ReadGlobalCount(stream, ftBinOffset, ftBinLen, plElem, "POINTS_LENGTH");
            // With BATCH_ID the points are grouped into BATCH_LENGTH batches and the batch table holds a value per
            // batch; the descriptor, the count and the IDs' place in the binary are checked, so a damaged one is corrupt
            // A present BATCH_LENGTH is a valid count whether or not the tile is batched
            bool hasBatchLength = ftRoot.TryGetProperty("BATCH_LENGTH", out var batchLengthElem);
            batchLength = hasBatchLength ? ReadGlobalCount(stream, ftBinOffset, ftBinLen, batchLengthElem, "BATCH_LENGTH") : 0;
            perBatch = ftRoot.TryGetProperty("BATCH_ID", out var batchIdElem);
            if (perBatch)
            {
                var batchId = JsonValues.Object(batchIdElem, "PNTS BATCH_ID");
                if (!batchId.TryGetProperty("byteOffset", out var batchOffsetElem))
                    throw FormatError.Corrupted("PNTS BATCH_ID must have a byteOffset.");
                batchOffset = JsonValues.Int32(batchOffsetElem, "PNTS BATCH_ID byteOffset");
                if (batchOffset < 0)
                    throw FormatError.Corrupted("PNTS BATCH_ID byteOffset must be zero or more.");
                batchType = batchId.TryGetProperty("componentType", out var batchTypeElem)
                    ? JsonValues.Text(batchTypeElem, "PNTS BATCH_ID componentType")
                    : "UNSIGNED_SHORT";
                if (batchType is not ("UNSIGNED_BYTE" or "UNSIGNED_SHORT" or "UNSIGNED_INT"))
                    throw FormatError.Corrupted($"PNTS BATCH_ID componentType '{JsonValues.Preview(batchType)}' is not an unsigned integer type.");
                if (batchOffset + pointCount * (long)GetComponentTypeSize(batchType) > ftBinLen)
                    throw FormatError.Corrupted("PNTS BATCH_ID runs past the feature table binary.");
                // Points need at least one batch; a tile without points may declare none
                if (!hasBatchLength)
                    throw FormatError.Corrupted("PNTS BATCH_ID needs a BATCH_LENGTH.");
                if (batchLength == 0 && pointCount > 0)
                    throw FormatError.Corrupted("PNTS BATCH_ID needs a BATCH_LENGTH of one or more for a tile with points.");
            }

            if (pointCount > MaxPointsLimit)
                throw FormatError.Corrupted($"Point count ({pointCount}) exceeds maximum limit of {MaxPointsLimit}.");

            // RTC_CENTER
            if (ftRoot.TryGetProperty("RTC_CENTER", out var rtcElem))
                rtcCenter = ReadGlobalVector(stream, ftBinOffset, ftBinLen, rtcElem, "RTC_CENTER");

            // Positions: POSITION or POSITION_QUANTIZED
            if (JsonValues.TryObject(ftRoot, "POSITION", "PNTS POSITION", out var posElem))
            {
                if (!posElem.TryGetProperty("byteOffset", out var boElem) || !JsonValues.TryInt32(boElem, out posOffset) || posOffset < 0)
                    throw FormatError.Corrupted("POSITION byteOffset is invalid.");

                long requiredBytes = posOffset + pointCount * 12L;
                if (requiredBytes > ftBinLen)
                    throw FormatError.Corrupted($"POSITION buffer ({requiredBytes} bytes) exceeds feature table binary length ({ftBinLen}).");
            }
            else if (JsonValues.TryObject(ftRoot, "POSITION_QUANTIZED", "PNTS POSITION_QUANTIZED", out var pqElem))
            {
                isQuantized = true;
                if (!pqElem.TryGetProperty("byteOffset", out var boElem) || !JsonValues.TryInt32(boElem, out posOffset) || posOffset < 0)
                    throw FormatError.Corrupted("POSITION_QUANTIZED byteOffset is invalid.");

                long requiredBytes = posOffset + pointCount * 6L;
                if (requiredBytes > ftBinLen)
                    throw FormatError.Corrupted($"POSITION_QUANTIZED buffer ({requiredBytes} bytes) exceeds feature table binary length ({ftBinLen}).");

                if (!ftRoot.TryGetProperty("QUANTIZED_VOLUME_OFFSET", out var qvoElem) || !ftRoot.TryGetProperty("QUANTIZED_VOLUME_SCALE", out var qvsElem))
                    throw FormatError.Corrupted("POSITION_QUANTIZED requires QUANTIZED_VOLUME_OFFSET and QUANTIZED_VOLUME_SCALE.");
                qOffset = ReadGlobalVector(stream, ftBinOffset, ftBinLen, qvoElem, "QUANTIZED_VOLUME_OFFSET");
                qScale = ReadGlobalVector(stream, ftBinOffset, ftBinLen, qvsElem, "QUANTIZED_VOLUME_SCALE");
            }
            else if (pointCount > 0)
            {
                throw FormatError.Corrupted("Feature table must contain either POSITION or POSITION_QUANTIZED.");
            }

            // Colors: RGBA, RGB, RGB565, CONSTANT_RGBA
            if (JsonValues.TryObject(ftRoot, "RGBA", "PNTS RGBA", out var rgbaElem))
            {
                colorFormat = ColorFormat.Rgba;
                if (!rgbaElem.TryGetProperty("byteOffset", out var boElem) || !JsonValues.TryInt32(boElem, out colOffset) || colOffset < 0)
                    throw FormatError.Corrupted("RGBA byteOffset is invalid.");
                if (colOffset + pointCount * 4L > ftBinLen)
                    throw FormatError.Corrupted("RGBA buffer exceeds feature table binary length.");
            }
            else if (JsonValues.TryObject(ftRoot, "RGB", "PNTS RGB", out var rgbElem))
            {
                colorFormat = ColorFormat.Rgb;
                if (!rgbElem.TryGetProperty("byteOffset", out var boElem) || !JsonValues.TryInt32(boElem, out colOffset) || colOffset < 0)
                    throw FormatError.Corrupted("RGB byteOffset is invalid.");
                if (colOffset + pointCount * 3L > ftBinLen)
                    throw FormatError.Corrupted("RGB buffer exceeds feature table binary length.");
            }
            else if (JsonValues.TryObject(ftRoot, "RGB565", "PNTS RGB565", out var rgb565Elem))
            {
                colorFormat = ColorFormat.Rgb565;
                if (!rgb565Elem.TryGetProperty("byteOffset", out var boElem) || !JsonValues.TryInt32(boElem, out colOffset) || colOffset < 0)
                    throw FormatError.Corrupted("RGB565 byteOffset is invalid.");
                if (colOffset + pointCount * 2L > ftBinLen)
                    throw FormatError.Corrupted("RGB565 buffer exceeds feature table binary length.");
            }
            else if (ftRoot.TryGetProperty("CONSTANT_RGBA", out var crgbaElem))
            {
                byte[] rgba = new byte[4];
                if (crgbaElem.ValueKind == JsonValueKind.Object)
                {
                    // A reference into the feature table binary: four unsigned bytes
                    if (!crgbaElem.TryGetProperty("byteOffset", out var rgbaOffsetElem) || !JsonValues.TryInt32(rgbaOffsetElem, out int rgbaOffset) ||
                        rgbaOffset < 0 || rgbaOffset + 4L > ftBinLen)
                        throw FormatError.Corrupted("PNTS CONSTANT_RGBA byteOffset must leave 4 bytes in the feature table binary.");
                    ReadFeatureBinary(stream, ftBinOffset + rgbaOffset, rgba);
                }
                else
                {
                    if (crgbaElem.ValueKind != JsonValueKind.Array || crgbaElem.GetArrayLength() != 4)
                        throw FormatError.Corrupted("PNTS CONSTANT_RGBA must be an array of four integers from 0 to 255 or a reference into the feature table binary.");
                    int idx = 0;
                    foreach (var item in crgbaElem.EnumerateArray()) rgba[idx++] = JsonValues.Byte(item, "PNTS table");
                }

                colorFormat = ColorFormat.ConstantRgba;
                constantColor = new PclColor(rgba[0], rgba[1], rgba[2], rgba[3]);
            }

            // Normals: NORMAL, NORMAL_OCT16P
            if (JsonValues.TryObject(ftRoot, "NORMAL", "PNTS NORMAL", out var normElem))
            {
                normalFormat = NormalFormat.Vec3Float;
                if (!normElem.TryGetProperty("byteOffset", out var boElem) || !JsonValues.TryInt32(boElem, out normOffset) || normOffset < 0)
                    throw FormatError.Corrupted("NORMAL byteOffset is invalid.");
                if (normOffset + pointCount * 12L > ftBinLen)
                    throw FormatError.Corrupted("NORMAL buffer exceeds feature table binary length.");
            }
            else if (JsonValues.TryObject(ftRoot, "NORMAL_OCT16P", "PNTS NORMAL_OCT16P", out var octElem))
            {
                normalFormat = NormalFormat.Oct16p;
                if (!octElem.TryGetProperty("byteOffset", out var boElem) || !JsonValues.TryInt32(boElem, out normOffset) || normOffset < 0)
                    throw FormatError.Corrupted("NORMAL_OCT16P byteOffset is invalid.");
                if (normOffset + pointCount * 2L > ftBinLen)
                    throw FormatError.Corrupted("NORMAL_OCT16P buffer exceeds feature table binary length.");
            }
        }

        // Parse Batch Table if present
        BatchProperty? intensityProp = null;
        BatchProperty? classProp = null;
        var warnings = new List<string>();
        if (btJsonLen > 0)
        {
            byte[] btJsonBytes = new byte[btJsonLen];
            stream.Position = btJsonOffset;
            stream.ReadExactly(btJsonBytes);

            try
            {
                using var btDoc = JsonDocument.Parse(btJsonBytes);
                JsonValues.RequireValidNames(btJsonBytes, "PNTS batch table");
                // A batch table is an object; one of another kind would drop its channels unnoticed
                var btRoot = JsonValues.Object(btDoc.RootElement, "PNTS batch table");
                // A batched tile's table holds a value per batch, which each point's BATCH_ID picks
                long values = perBatch ? batchLength : pointCount;
                intensityProp = FindBatchProperty(btRoot, values, (int)btBinLen, ["Intensity", "intensity", "Intensity_"], isClass: false, warnings);
                classProp = FindBatchProperty(btRoot, values, (int)btBinLen, ["Classification", "classification"], isClass: true, warnings);
            }
            catch (JsonException ex)
            {
                throw FormatError.Corrupted($"Malformed Batch Table JSON in '{filePath}': {ex.Message}");
            }
        }

        // Combine RTC with transform
        PclTransform effectiveTransform = rtcCenter.HasValue
            ? Tiles3dDocument.CombineRtcWithTransform(transform, rtcCenter.Value)
            : transform;

        // Compute bounds
        PclBounds effectiveBounds = declaredBounds ?? PclBounds.Empty;
        if (effectiveBounds.IsEmpty && isQuantized)
        {
            effectiveBounds = new PclBounds(qOffset, new PclVector3(qOffset.X + qScale.X, qOffset.Y + qScale.Y, qOffset.Z + qScale.Z));
        }

        return new PntsScan(
            filePath,
            id,
            name,
            pointCount,
            effectiveTransform,
            effectiveBounds,
            ftJsonOffset, (int)ftJsonLen,
            ftBinOffset, (int)ftBinLen,
            btJsonOffset, (int)btJsonLen,
            btBinOffset, (int)btBinLen,
            isQuantized, posOffset, qOffset, qScale, rtcCenter,
            colorFormat, colOffset, constantColor,
            normalFormat, normOffset,
            intensityProp, classProp,
            perBatch ? batchOffset : -1, perBatch ? GetComponentTypeSize(batchType) : 0, batchLength, warnings);
    }

    private static BatchProperty? FindBatchProperty(JsonElement root, long count, int btBinLen, string[] candidateNames, bool isClass,
        List<string> warnings)
    {
        foreach (string name in candidateNames)
        {
            if (root.TryGetProperty(name, out var propElem))
            {
                if (propElem.ValueKind == JsonValueKind.Array)
                {
                    // One value per point, or per batch in a batched tile; a channel of another length would be dropped
                    // unnoticed
                    if (propElem.GetArrayLength() != count)
                        throw FormatError.Corrupted($"PNTS batch table '{name}' has {propElem.GetArrayLength()} values for {count} points or batches.");

                    // A null is a batch or point without a value; a finite double can still overflow the float an
                    // intensity is stored as
                    // Entries that are all arrays of the same length, 2 to 4 numbers each, are a vector stored inline: not read,
                    // and left out with a warning like a binary one
                    if (InlineVectorLength(propElem, name) is { } components)
                    {
                        warnings.Add($"PNTS batch table '{name}' of type VEC{components} was left out; only a SCALAR is read as a point channel.");
                        return null;
                    }

                    float[]? intensities = isClass ? null : new float[count];
                    short[]? classes = isClass ? new short[count] : null;
                    int i = 0;
                    foreach (var item in propElem.EnumerateArray())
                    {
                        double? value = item.ValueKind == JsonValueKind.Null ? null : JsonValues.Number(item, "PNTS table");
                        // An intensity is stored as a 32-bit float; a class is rounded and clamped from the number itself
                        if (!isClass && value is { } number && !float.IsFinite((float)number))
                            throw FormatError.Corrupted($"PNTS batch table '{name}' holds a value too large for a 32-bit float.");
                        if (classes is not null) classes[i++] = value is { } c ? (short)Math.Clamp(Math.Round(c), 0, 255) : (short)-1;
                        else intensities![i++] = value is { } v ? (float)v : float.NaN;
                    }
                    return new BatchProperty { Name = name, IsBinary = false, JsonIntensities = intensities, JsonClasses = classes };
                }

                // A property is a list of values or a reference into the binary body; any other kind would drop the
                // channel unnoticed
                if (propElem.ValueKind != JsonValueKind.Object)
                    throw FormatError.Corrupted($"PNTS batch table '{name}' must be an array or an object.");

                // A reference needs a byte offset of zero or more and a known component type, and must fit the batch table
                // binary; any other is corrupt, not a reason to drop the channel unnoticed
                {
                    if (!propElem.TryGetProperty("byteOffset", out var boElem))
                        throw FormatError.Corrupted($"PNTS batch table '{name}' has no byteOffset.");
                    int byteOffset = JsonValues.Int32(boElem, "PNTS batch table byteOffset");
                    if (byteOffset < 0)
                        throw FormatError.Corrupted($"PNTS batch table '{name}' has a negative byteOffset.");
                    if (!propElem.TryGetProperty("componentType", out var ctElem))
                        throw FormatError.Corrupted($"PNTS batch table '{name}' has no componentType.");
                    string compType = JsonValues.Text(ctElem, "PNTS batch table componentType");
                    int compBytes = GetComponentTypeSize(compType);
                    if (compBytes == 0)
                        throw FormatError.Corrupted($"PNTS batch table '{name}' has componentType '{JsonValues.Preview(compType)}', which is not a component type.");
                    // A present type says how many components each point holds; only a scalar is a channel read here, and
                    // a valid vector is left out with a warning, so the points and the other channels still open
                    if (propElem.TryGetProperty("type", out var typeElem))
                    {
                        string type = JsonValues.Text(typeElem, "PNTS batch table type");
                        if (type is "VEC2" or "VEC3" or "VEC4")
                        {
                            int components = type[3] - '0';
                            if (byteOffset + count * (long)compBytes * components > btBinLen)
                                throw FormatError.Corrupted($"PNTS batch table '{name}' of type {type} runs past the batch table binary.");
                            warnings.Add($"PNTS batch table '{name}' of type {type} was left out; only a SCALAR is read as a point channel.");
                            return null;
                        }

                        if (type != "SCALAR")
                            throw FormatError.Corrupted($"PNTS batch table '{name}' has type '{JsonValues.Preview(type)}', which is not a batch table type.");
                    }
                    if (byteOffset + count * (long)compBytes > btBinLen)
                        throw FormatError.Corrupted($"PNTS batch table '{name}' runs past the batch table binary.");
                    return new BatchProperty
                    {
                        Name = name,
                        IsBinary = true,
                        ByteOffset = byteOffset,
                        ComponentType = compType
                    };
                }
            }
        }
        return null;
    }

    // The component count of a JSON batch property whose entries are all arrays of 2 to 4 numbers of one length (nulls
    // aside), or null when its first entry is not an array; a mix, or arrays of another shape, is corrupt
    private static int? InlineVectorLength(JsonElement property, string name)
    {
        int? components = null;
        foreach (var item in property.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Null) continue;
            if (components is null)
            {
                if (item.ValueKind != JsonValueKind.Array) return null;
                components = item.GetArrayLength();
                if (components is < 2 or > 4)
                    throw FormatError.Corrupted($"PNTS batch table '{name}' holds an array of {components} values, which is not a vector.");
            }

            if (item.ValueKind != JsonValueKind.Array || item.GetArrayLength() != components)
                throw FormatError.Corrupted($"PNTS batch table '{name}' mixes vectors of {components} values with other entries.");
            foreach (var value in item.EnumerateArray()) JsonValues.Number(value, "PNTS table");
        }

        return components;
    }

    /// <summary>
    /// Reads a 3D Tiles global vector (RTC_CENTER, QUANTIZED_VOLUME_OFFSET, QUANTIZED_VOLUME_SCALE): an array of three
    /// numbers, or a reference to three float32 values, four-byte aligned, in the feature table binary.
    /// </summary>
    private static PclVector3 ReadGlobalVector(Stream stream, long ftBinOffset, long ftBinLen, JsonElement element, string name)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (!element.TryGetProperty("byteOffset", out var offsetElem) || !JsonValues.TryInt32(offsetElem, out int offset) ||
                offset < 0 || offset % 4 != 0 || offset + 12L > ftBinLen)
                throw FormatError.Corrupted($"PNTS {name} byteOffset must be a multiple of 4 that leaves 12 bytes in the feature table binary.");
            Span<byte> bytes = stackalloc byte[12];
            ReadFeatureBinary(stream, ftBinOffset + offset, bytes);
            float x = BinaryPrimitives.ReadSingleLittleEndian(bytes), y = BinaryPrimitives.ReadSingleLittleEndian(bytes[4..]),
                z = BinaryPrimitives.ReadSingleLittleEndian(bytes[8..]);
            if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
                throw FormatError.Corrupted($"PNTS {name} holds a value that is not a finite number.");
            return new PclVector3(x, y, z);
        }

        if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() != 3)
            throw FormatError.Corrupted($"PNTS {name} must be an array of 3 numbers or a reference into the feature table binary.");
        return new PclVector3(JsonValues.Number(element[0], "PNTS table"), JsonValues.Number(element[1], "PNTS table"),
            JsonValues.Number(element[2], "PNTS table"));
    }

    /// <summary>
    /// Reads a 3D Tiles global count (POINTS_LENGTH, BATCH_LENGTH): a number, an array of one number or a reference to
    /// a uint32 in the feature table binary, in every form a whole number from 0 to <see cref="uint.MaxValue"/>.
    /// </summary>
    private static long ReadGlobalCount(Stream stream, long ftBinOffset, long ftBinLen, JsonElement element, string name)
    {
        long count = -1;
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (!element.TryGetProperty("byteOffset", out var offsetElem) || !JsonValues.TryInt32(offsetElem, out int offset) ||
                offset < 0 || offset % 4 != 0 || offset + 4L > ftBinLen)
                throw FormatError.Corrupted($"PNTS {name} byteOffset must be a multiple of 4 that leaves 4 bytes in the feature table binary.");
            Span<byte> bytes = stackalloc byte[4];
            ReadFeatureBinary(stream, ftBinOffset + offset, bytes);
            return BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        }

        bool read = element.ValueKind == JsonValueKind.Array
            ? element.GetArrayLength() == 1 && JsonValues.TryInt64(element[0], out count)
            : JsonValues.TryInt64(element, out count);
        if (!read || count < 0 || count > uint.MaxValue)
            throw FormatError.Corrupted($"PNTS {name} must be a whole number from 0 to {uint.MaxValue}, an array of one, or a uint32 in the feature table binary.");
        return count;
    }

    // Bytes of the feature table binary at a position in the file, read without moving the stream
    private static void ReadFeatureBinary(Stream stream, long position, Span<byte> destination)
    {
        long saved = stream.Position;
        stream.Position = position;
        stream.ReadExactly(destination);
        stream.Position = saved;
    }

    private static int GetComponentTypeSize(string? componentType) => componentType switch
    {
        "BYTE" or "UNSIGNED_BYTE" => 1,
        "SHORT" or "UNSIGNED_SHORT" => 2,
        "INT" or "UNSIGNED_INT" or "FLOAT" => 4,
        "DOUBLE" => 8,
        _ => 0
    };

    /// <inheritdoc />
    public override IEnumerable<PclPoint> ReadPoints(PclReadOptions? options = null) =>
        PclReadOptions.ReadFiltered(options, ReadPointsCore);

    private IEnumerable<PclPoint> ReadPointsCore(PclReadOptions? options)
    {
        options ??= PclReadOptions.Default;
        long targetCount = options.MaxPoints ?? PointCount;
        if (targetCount <= 0 || PointCount == 0) yield break;
        targetCount = Math.Min(targetCount, PointCount);
        int step = Math.Max(1, options.SubsampleStep);

        using var fs = File.OpenRead(_filePath);

        // Read Feature Table Binary
        byte[] ftBin = new byte[_ftBinLen];
        if (_ftBinLen > 0)
        {
            fs.Position = _ftBinOffset;
            int got = fs.ReadAtLeast(ftBin, _ftBinLen, throwOnEndOfStream: false);
            if (got < _ftBinLen)
                throw FormatError.Truncated($"feature table binary data ({_ftBinLen} bytes expected, got {got})");
        }

        // Read Batch Table Binary
        byte[] btBin = new byte[_btBinLen];
        if (_btBinLen > 0)
        {
            fs.Position = _btBinOffset;
            int got = fs.ReadAtLeast(btBin, _btBinLen, throwOnEndOfStream: false);
            if (got < _btBinLen)
                throw FormatError.Truncated($"batch table binary data ({_btBinLen} bytes expected, got {got})");
        }

        bool applyTransform = options.ApplyTransform && !Transform.IsIdentity;
        var normalTransform = applyTransform && HasNormals ? TileNormalTransform.Create(Transform) : default;
        long yielded = 0;
        for (long i = 0; i < PointCount; i++)
        {
            if (i % step != 0) continue;

            if (!TryDecodePoint(i, ftBin, btBin, out PclPoint pt))
                continue;

            pt = pt with { Index = (ulong)yielded };
            if (applyTransform)
            {
                pt = pt with { Position = Transform.TransformPoint(pt.Position) };
                if (pt.Normal is { } n)
                    pt = pt with { Normal = normalTransform.Apply(n) };
            }

            yield return pt;
            yielded++;
            if (yielded >= targetCount) yield break;
        }
    }

    private bool TryDecodePoint(long index, ReadOnlySpan<byte> ftBin, ReadOnlySpan<byte> btBin, out PclPoint point)
    {
        point = default;

        // Position
        PclVector3 pos;
        if (_isQuantized)
        {
            int offset = _posOffset + (int)(index * 6);
            ushort qx = BinaryPrimitives.ReadUInt16LittleEndian(ftBin.Slice(offset, 2));
            ushort qy = BinaryPrimitives.ReadUInt16LittleEndian(ftBin.Slice(offset + 2, 2));
            ushort qz = BinaryPrimitives.ReadUInt16LittleEndian(ftBin.Slice(offset + 4, 2));

            double x = _qOffset.X + (qx / 65535.0) * _qScale.X;
            double y = _qOffset.Y + (qy / 65535.0) * _qScale.Y;
            double z = _qOffset.Z + (qz / 65535.0) * _qScale.Z;
            pos = new PclVector3(x, y, z);
        }
        else
        {
            int offset = _posOffset + (int)(index * 12);
            float x = BinaryPrimitives.ReadSingleLittleEndian(ftBin.Slice(offset, 4));
            float y = BinaryPrimitives.ReadSingleLittleEndian(ftBin.Slice(offset + 4, 4));
            float z = BinaryPrimitives.ReadSingleLittleEndian(ftBin.Slice(offset + 8, 4));

            if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
                return false;

            pos = new PclVector3(x, y, z);
        }

        // Color
        PclColor? color = null;
        switch (_colorFormat)
        {
            case ColorFormat.Rgba:
                {
                    int offset = _colOffset + (int)(index * 4);
                    color = new PclColor(ftBin[offset], ftBin[offset + 1], ftBin[offset + 2], ftBin[offset + 3]);
                    break;
                }
            case ColorFormat.Rgb:
                {
                    int offset = _colOffset + (int)(index * 3);
                    color = new PclColor(ftBin[offset], ftBin[offset + 1], ftBin[offset + 2], 255);
                    break;
                }
            case ColorFormat.Rgb565:
                {
                    int offset = _colOffset + (int)(index * 2);
                    ushort c = BinaryPrimitives.ReadUInt16LittleEndian(ftBin.Slice(offset, 2));
                    color = DecodeRgb565(c);
                    break;
                }
            case ColorFormat.ConstantRgba:
                color = _constantColor;
                break;
        }

        // Normal
        PclVector3? normal = null;
        switch (_normalFormat)
        {
            case NormalFormat.Vec3Float:
                {
                    int offset = _normOffset + (int)(index * 12);
                    float nx = BinaryPrimitives.ReadSingleLittleEndian(ftBin.Slice(offset, 4));
                    float ny = BinaryPrimitives.ReadSingleLittleEndian(ftBin.Slice(offset + 4, 4));
                    float nz = BinaryPrimitives.ReadSingleLittleEndian(ftBin.Slice(offset + 8, 4));
                    if (float.IsFinite(nx) && float.IsFinite(ny) && float.IsFinite(nz))
                    {
                        double len = Math.Sqrt(nx * nx + ny * ny + nz * nz);
                        normal = len > 0 ? new PclVector3(nx / len, ny / len, nz / len) : new PclVector3(nx, ny, nz);
                    }
                    break;
                }
            case NormalFormat.Oct16p:
                {
                    int offset = _normOffset + (int)(index * 2);
                    normal = DecodeOct16p(ftBin[offset], ftBin[offset + 1]);
                    break;
                }
        }

        // The batch table holds a value per point, or per batch, which the point's BATCH_ID picks
        long valueIndex = index;
        if (_batchIdOffset >= 0)
        {
            int idOffset = _batchIdOffset + (int)(index * _batchIdSize);
            valueIndex = _batchIdSize switch
            {
                1 => ftBin[idOffset],
                2 => BinaryPrimitives.ReadUInt16LittleEndian(ftBin.Slice(idOffset, 2)),
                _ => BinaryPrimitives.ReadUInt32LittleEndian(ftBin.Slice(idOffset, 4)),
            };
            if (valueIndex >= _batchLength)
                throw FormatError.Corrupted($"PNTS point {index} has BATCH_ID {valueIndex}, but the tile has {_batchLength} batches.");
        }

        // Intensity: NaN is a missing value, as a JSON null is; an infinity, or a value the 32-bit float it is stored as
        // cannot hold, is corrupt
        float? intensity = null;
        if (BatchValue(_intensityProp, btBin, valueIndex) is { } intensityValue && !double.IsNaN(intensityValue))
        {
            intensity = (float)intensityValue;
            if (!float.IsFinite(intensity.Value))
                throw FormatError.Corrupted($"PNTS batch table '{_intensityProp!.Name}' holds an intensity that is not a finite 32-bit float.");
        }

        // Classification: rounded and clamped to 0 to 255 before it is made an integer; NaN leaves the class unknown
        byte? classification = null;
        if (BatchValue(_classProp, btBin, valueIndex) is { } classValue && !double.IsNaN(classValue))
            classification = (byte)Math.Clamp(Math.Round(classValue), 0, 255);

        point = new PclPoint(pos, color, intensity, normal, classification);
        return true;
    }

    // A point's value of a batch table channel, without narrowing; null where the channel is absent or the value is null
    private static double? BatchValue(BatchProperty? prop, ReadOnlySpan<byte> btBin, long index)
    {
        if (prop is null) return null;
        if (prop.IsBinary) return ReadBatchScalar(prop, btBin, index);
        if (prop.JsonIntensities is { } intensities)
            return index < intensities.Length && !float.IsNaN(intensities[index]) ? intensities[index] : null;
        return prop.JsonClasses is { } classes && index < classes.Length && classes[index] >= 0 ? classes[index] : null;
    }

    private static double ReadBatchScalar(BatchProperty prop, ReadOnlySpan<byte> btBin, long index)
    {
        return prop.ComponentType switch
        {
            "BYTE" => (sbyte)btBin[prop.ByteOffset + (int)index],
            "UNSIGNED_BYTE" => btBin[prop.ByteOffset + (int)index],
            "SHORT" => BinaryPrimitives.ReadInt16LittleEndian(btBin.Slice(prop.ByteOffset + (int)(index * 2), 2)),
            "UNSIGNED_SHORT" => BinaryPrimitives.ReadUInt16LittleEndian(btBin.Slice(prop.ByteOffset + (int)(index * 2), 2)),
            "INT" => BinaryPrimitives.ReadInt32LittleEndian(btBin.Slice(prop.ByteOffset + (int)(index * 4), 4)),
            "UNSIGNED_INT" => BinaryPrimitives.ReadUInt32LittleEndian(btBin.Slice(prop.ByteOffset + (int)(index * 4), 4)),
            "FLOAT" => BinaryPrimitives.ReadSingleLittleEndian(btBin.Slice(prop.ByteOffset + (int)(index * 4), 4)),
            "DOUBLE" => BinaryPrimitives.ReadDoubleLittleEndian(btBin.Slice(prop.ByteOffset + (int)(index * 8), 8)),
            _ => 0
        };
    }

    internal static PclColor DecodeRgb565(ushort c)
    {
        byte r = (byte)(((c >> 11) & 0x1F) * 255 / 31);
        byte g = (byte)(((c >> 5) & 0x3F) * 255 / 63);
        byte b = (byte)((c & 0x1F) * 255 / 31);
        return new PclColor(r, g, b, 255);
    }

    internal static PclVector3 DecodeOct16p(byte b0, byte b1)
    {
        double x = (b0 / 255.0) * 2.0 - 1.0;
        double y = (b1 / 255.0) * 2.0 - 1.0;
        double z = 1.0 - Math.Abs(x) - Math.Abs(y);
        if (z < 0.0)
        {
            double oldX = x;
            double oldY = y;
            x = (1.0 - Math.Abs(oldY)) * (oldX >= 0.0 ? 1.0 : -1.0);
            y = (1.0 - Math.Abs(oldX)) * (oldY >= 0.0 ? 1.0 : -1.0);
        }
        double len = Math.Sqrt(x * x + y * y + z * z);
        return len > 0.0 ? new PclVector3(x / len, y / len, z / len) : new PclVector3(x, y, z);
    }
}
