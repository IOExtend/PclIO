using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using PclIO.Internal;

namespace PclIO.Formats.Potree;

/// <summary>Represents a Potree octree point cloud dataset (Potree 1.x cloud.js or Potree 2.x metadata.json).</summary>
/// <remarks>
/// <para>
/// Supported:
/// <list type="bullet">
/// <item><description>Potree 1.x datasets with cloud.js manifest, reading bounding boxes, coordinate scale/offset,
/// point attributes (POSITION_CARTESIAN, COLOR_PACKED, RGB, INTENSITY, CLASSIFICATION, NORMAL_SPHEREMAPPED, NORMAL_OCT16, NORMAL_FLOATS),
/// and node binary files (.bin) guided by hierarchy (.hrc) or data node enumeration.</description></item>
/// <item><description>Potree 2.x datasets with metadata.json, uncompressed or Brotli octree.bin point streams and hierarchy.bin node ranges.</description></item>
/// <item><description>Opening from cloud.js, metadata.json, a .hrc hierarchy file, a .bin node file (with companion manifest),
/// or a dataset directory.</description></item>
/// </list>
/// </para>
/// <para>
/// Not supported (reported with <see cref="InvalidDataException"/> or <see cref="NotSupportedException"/>):
/// malformed JSON manifests, missing or invalid bounding boxes, unsupported attribute encodings, truncated binary nodes,
/// or declared sizes exceeding physical file limits.
/// </para>
/// </remarks>
public sealed class PotreeDocument : PclDocument
{
    private const int MaxManifestBytes = KindDetector.MaxPotreeManifestBytes;
    private const int HierarchyRecordSize = 22;
    private const int MaxHierarchyRecords = 1_000_000;

    /// <inheritdoc />
    public override PclFileKind Kind => PclFileKind.Potree;

    /// <summary>Potree format version (e.g. "1.7", "2.0").</summary>
    public string PotreeVersion { get; }

    /// <summary>Total point count declared in the dataset manifest or summed across nodes.</summary>
    public long TotalPoints => TotalPointCount;

    /// <summary>Coordinate scale factor applied to raw integer coordinates.</summary>
    public PclVector3 Scale { get; }

    /// <summary>Coordinate offset added to scaled coordinates.</summary>
    public PclVector3 Offset { get; }

    /// <summary>Spacing parameter declared in the manifest, or null when not stated.</summary>
    public double? Spacing { get; }

    /// <inheritdoc />
    public override IReadOnlyList<PclScan> Scans => _scans;
    private readonly List<PclScan> _scans = [];

    private PotreeDocument(
        string path,
        long fileSize,
        string version,
        PclVector3 scale,
        PclVector3 offset,
        double? spacing,
        IEnumerable<PclScan> scans,
        PclBounds bounds,
        string? projection,
        IEnumerable<string>? warnings = null)
        : base(path, fileSize)
    {
        PotreeVersion = version;
        Scale = scale;
        Offset = offset;
        Spacing = spacing;
        CoordinateSystem = projection;
        if (projection is not null)
            _metadata["CoordinateSystem"] = projection;

        _metadata["Format"] = version.StartsWith("2.") ? "Potree 2.x (metadata.json)" : "Potree 1.x (cloud.js)";
        _metadata["PotreeVersion"] = version;
        _metadata["Scale"] = string.Create(CultureInfo.InvariantCulture, $"{scale.X:G6}, {scale.Y:G6}, {scale.Z:G6}");
        _metadata["Offset"] = string.Create(CultureInfo.InvariantCulture, $"{offset.X:G6}, {offset.Y:G6}, {offset.Z:G6}");
        if (spacing.HasValue)
            _metadata["Spacing"] = spacing.Value.ToString(CultureInfo.InvariantCulture);

        _scans.AddRange(scans);
        _metadata["ScanCount"] = _scans.Count.ToString(CultureInfo.InvariantCulture);
        _metadata["TotalPoints"] = TotalPointCount.ToString(CultureInfo.InvariantCulture);

        if (warnings != null)
        {
            foreach (string warning in warnings)
                _warnings.Add(warning);
        }
    }

    /// <inheritdoc />
    public override IEnumerable<PclPoint> ReadAllPoints(PclReadOptions? options = null) =>
        options is { Bounds: not null } ? _scans[0].ReadPoints(options) : base.ReadAllPoints(options);

    /// <summary>Opens a Potree dataset from a directory, a cloud.js file, a metadata.json file, a .hrc file, or a .bin file.</summary>
    /// <param name="path">Path of the dataset folder or manifest file.</param>
    /// <param name="options">Read options (currently unused during open; accepted for symmetry).</param>
    /// <exception cref="FileNotFoundException">The path or its manifest cannot be found.</exception>
    /// <exception cref="InvalidDataException">The manifest or binary data is malformed or truncated.</exception>
    /// <exception cref="NotSupportedException">The format features are not supported.</exception>
    public static PotreeDocument Open(string path, PclReadOptions? options = null)
    {
        if (Directory.Exists(path))
        {
            string cloudJs = Path.Combine(path, "cloud.js");
            if (File.Exists(cloudJs))
                return OpenPotree1x(cloudJs);

            string metadataJson = Path.Combine(path, "metadata.json");
            if (File.Exists(metadataJson))
                return OpenPotree2x(metadataJson);

            throw new FileNotFoundException($"Potree directory does not contain 'cloud.js' or 'metadata.json': '{path}'.", cloudJs);
        }

        if (!File.Exists(path))
            throw new FileNotFoundException($"Potree file not found: '{path}'.", path);

        string filename = Path.GetFileName(path);
        string ext = Path.GetExtension(path).ToLowerInvariant();

        if (string.Equals(filename, "cloud.js", StringComparison.OrdinalIgnoreCase))
            return OpenPotree1x(path);

        if (string.Equals(filename, "metadata.json", StringComparison.OrdinalIgnoreCase))
            return OpenPotree2x(path);

        if (ext is ".js" or ".json")
        {
            // Inspect content to distinguish 1.x vs 2.x
            if (IsPotree2xFile(path))
                return OpenPotree2x(path);
            return OpenPotree1x(path);
        }

        if (ext is ".hrc" or ".bin")
        {
            // Search ancestor directories for cloud.js or metadata.json, in the detector's order: a recognized manifest at
            // any level first, and only then, from the dataset's own data file, a manifest whose version is malformed
            foreach (string dir in AncestorDirectories(path))
            {
                string cjs = Path.Join(dir, "cloud.js");
                if (KindDetector.IsPotreeManifest(cjs))
                    return OpenPotree1x(cjs);

                string mjs = Path.Join(dir, "metadata.json");
                if (KindDetector.IsPotreeManifest(mjs))
                    return OpenPotree2x(mjs);
            }

            if (KindDetector.IsPotree2DataFile(path))
            {
                foreach (string mjs in AncestorDirectories(path).Select(dir => Path.Join(dir, "metadata.json")))
                {
                    if (KindDetector.HasPotree2ManifestLayout(mjs))
                        return OpenPotree2x(mjs);
                }
            }

            throw new FileNotFoundException($"Could not find companion 'cloud.js' or 'metadata.json' for '{path}'.", path);
        }

        throw FormatError.Corrupted($"Unrecognized Potree file: '{path}'.");
    }

    /// <summary>The folder of a data file and up to four folders above it, nearest first.</summary>
    private static IEnumerable<string> AncestorDirectories(string path)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
        for (int depth = 0; depth < 5 && dir != null; depth++)
        {
            yield return dir;
            string? parent = Path.GetDirectoryName(dir);
            if (parent == dir) break;
            dir = parent;
        }
    }

    private static bool IsPotree2xFile(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            byte[] buf = new byte[Math.Min(4096, fs.Length)];
            fs.ReadExactly(buf);
            using var doc = JsonDocument.Parse(buf);
            return doc.RootElement.TryGetProperty("version", out var ver) &&
                   JsonValues.String(ver, "Potree metadata") is { } v && v.StartsWith("2.");
        }
        catch { return false; }
    }

    private static PotreeDocument OpenPotree1x(string cloudJsPath)
    {
        var fi = new FileInfo(cloudJsPath);
        if (fi.Length > MaxManifestBytes)
            throw FormatError.Unsupported($"Potree manifest ({fi.Length} bytes) exceeds safety limit of {MaxManifestBytes} bytes.");

        byte[] jsonBytes = File.ReadAllBytes(cloudJsPath);
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(jsonBytes);
        }
        catch (JsonException ex)
        {
            throw FormatError.Corrupted($"Invalid JSON in Potree manifest '{cloudJsPath}': {ex.Message}");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw FormatError.Corrupted("Potree manifest root must be a JSON object.");
            // Every name is decoded before any lookup, so one that is not valid text is corrupt wherever it stands
            JsonValues.RequireValidNames(jsonBytes, "Potree manifest");

            string version = root.TryGetProperty("version", out var vElem) ? JsonValues.Text(vElem, "Potree metadata version") : "1.0";
            string octreeDir = root.TryGetProperty("octreeDir", out var odElem) ? JsonValues.Text(odElem, "Potree metadata octreeDir") : "data";

            double? spacing = null;
            if (root.TryGetProperty("spacing", out var spElem) && JsonValues.Number(spElem, "cloud.js spacing") is double spVal)
                spacing = spVal;

            // An absent scale takes its default; a present one is one number or three, and anything else is corrupt
            PclVector3 scale = PclVector3.One;
            if (root.TryGetProperty("scale", out var scElem))
            {
                if (scElem.ValueKind == JsonValueKind.Number)
                {
                    double s = JsonValues.Number(scElem, "cloud.js scale");
                    scale = new PclVector3(s, s, s);
                }
                else
                {
                    double[] s = JsonValues.Vector3(root, "scale", "cloud.js scale")!;
                    scale = new PclVector3(s[0], s[1], s[2]);
                }
            }

            // Bounding box
            PclVector3 min = PclVector3.Zero;
            PclVector3 max = PclVector3.Zero;
            bool hasBoundingBox = false;

            if (JsonValues.TryObject(root, "boundingBox", "Potree boundingBox", out var bbElem))
            {
                double lx = bbElem.TryGetProperty("lx", out var lxElem) ? JsonValues.Number(lxElem, "Potree metadata") : 0;
                double ly = bbElem.TryGetProperty("ly", out var lyElem) ? JsonValues.Number(lyElem, "Potree metadata") : 0;
                double lz = bbElem.TryGetProperty("lz", out var lzElem) ? JsonValues.Number(lzElem, "Potree metadata") : 0;
                double ux = bbElem.TryGetProperty("ux", out var uxElem) ? JsonValues.Number(uxElem, "Potree metadata") : 0;
                double uy = bbElem.TryGetProperty("uy", out var uyElem) ? JsonValues.Number(uyElem, "Potree metadata") : 0;
                double uz = bbElem.TryGetProperty("uz", out var uzElem) ? JsonValues.Number(uzElem, "Potree metadata") : 0;
                min = new PclVector3(lx, ly, lz);
                max = new PclVector3(ux, uy, uz);
                hasBoundingBox = true;
            }

            PclBounds bounds = hasBoundingBox ? new PclBounds(min, max) : PclBounds.Empty;
            PclVector3 offset = min;

            // Tight bounding box overrides bounds if available
            if (JsonValues.TryObject(root, "tightBoundingBox", "Potree tightBoundingBox", out var tbbElem))
            {
                double lx = tbbElem.TryGetProperty("lx", out var lxElem) ? JsonValues.Number(lxElem, "Potree metadata") : min.X;
                double ly = tbbElem.TryGetProperty("ly", out var lyElem) ? JsonValues.Number(lyElem, "Potree metadata") : min.Y;
                double lz = tbbElem.TryGetProperty("lz", out var lzElem) ? JsonValues.Number(lzElem, "Potree metadata") : min.Z;
                double ux = tbbElem.TryGetProperty("ux", out var uxElem) ? JsonValues.Number(uxElem, "Potree metadata") : max.X;
                double uy = tbbElem.TryGetProperty("uy", out var uyElem) ? JsonValues.Number(uyElem, "Potree metadata") : max.Y;
                double uz = tbbElem.TryGetProperty("uz", out var uzElem) ? JsonValues.Number(uzElem, "Potree metadata") : max.Z;
                bounds = new PclBounds(new PclVector3(lx, ly, lz), new PclVector3(ux, uy, uz));
            }

            // Parse point attributes
            if (!root.TryGetProperty("pointAttributes", out var paElem) || paElem.ValueKind != JsonValueKind.Array)
                throw FormatError.Corrupted("Potree manifest is missing 'pointAttributes' array.");

            if (!double.IsFinite(scale.X) || !double.IsFinite(scale.Y) || !double.IsFinite(scale.Z) ||
                scale.X == 0 || scale.Y == 0 || scale.Z == 0)
                throw FormatError.Corrupted("Potree scale factors must be finite and non-zero.");

            if (hasBoundingBox && (!double.IsFinite(min.X) || !double.IsFinite(min.Y) || !double.IsFinite(min.Z) ||
                                   !double.IsFinite(max.X) || !double.IsFinite(max.Y) || !double.IsFinite(max.Z)))
                throw FormatError.Corrupted("Potree boundingBox coordinates must be finite.");

            PotreeLayout layout = PotreeLayout.Parse1x(paElem, scale, offset);
            if (layout.RecordSize <= 0)
                throw FormatError.Corrupted("Potree pointAttributes resulted in an invalid record size of 0.");

            string baseDir = Path.GetDirectoryName(Path.GetFullPath(cloudJsPath)) ?? "";
            // The octree is read only from the dataset folder and below it.
            string dataDir = SafePath.CombineDirectory(baseDir, octreeDir);

            // From Potree 1.4, integer positions are relative to each octree
            // node, not the root. Use the original bounding box, not the tight bounds.
            PclBounds? nodeRoot = hasBoundingBox && layout.PosIsInt32
                && Version.TryParse(version, out var fileVersion)
                && fileVersion.Major == 1 && fileVersion.Minor >= 4
                ? new PclBounds(min, max) : null;
            List<PotreeNode> nodes = CollectNodes1x(dataDir, layout.RecordSize, nodeRoot);
            if (nodes.Count == 0)
                throw FormatError.Corrupted($"No Potree data files (.bin) found in '{dataDir}'.");

            long totalPoints = nodes.Sum(n => n.PointCount);
            string scanName = Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(cloudJsPath)) ?? "Potree");
            var scan = new PotreeScan("0", scanName, totalPoints, bounds, layout, nodes);
            var warnings = new List<string>();

            return new PotreeDocument(
                cloudJsPath,
                fi.Length,
                version,
                scale,
                offset,
                spacing,
                [scan],
                bounds,
                ReadProjection(root, warnings),
                warnings);
        }
    }

    private static PotreeDocument OpenPotree2x(string metadataJsonPath)
    {
        var fi = new FileInfo(metadataJsonPath);
        if (fi.Length > MaxManifestBytes)
            throw FormatError.Unsupported($"Potree manifest ({fi.Length} bytes) exceeds safety limit of {MaxManifestBytes} bytes.");

        byte[] jsonBytes = File.ReadAllBytes(metadataJsonPath);
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(jsonBytes);
        }
        catch (JsonException ex)
        {
            throw FormatError.Corrupted($"Invalid JSON in Potree metadata '{metadataJsonPath}': {ex.Message}");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw FormatError.Corrupted("Potree metadata root must be a JSON object.");
            // Every name is decoded before any lookup, so one that is not valid text is corrupt wherever it stands
            JsonValues.RequireValidNames(jsonBytes, "Potree metadata");

            // An absent version is taken for 2.0; a present one must be a 2.x string, and a null is corrupt
            string version = "2.0";
            if (root.TryGetProperty("version", out var vElem))
            {
                version = JsonValues.String(vElem, "Potree metadata version") ??
                    throw FormatError.Corrupted("Potree metadata version is null where a string is expected.");
                if (!version.StartsWith("2.", StringComparison.Ordinal))
                    throw FormatError.Unsupported($"Potree metadata version '{JsonValues.Preview(version)}' is not a 2.x version.");
            }
            long declaredPoints = root.TryGetProperty("points", out var pElem) ? JsonValues.Int64(pElem, "Potree metadata") : 0;
            bool useBrotli = false;
            if (root.TryGetProperty("encoding", out var encodingElement))
            {
                if (encodingElement.ValueKind != JsonValueKind.String)
                    throw FormatError.Corrupted("Potree 2.x 'encoding' must be a string.");

                string? encoding = JsonValues.String(encodingElement, "Potree metadata");
                useBrotli = encoding == "BROTLI";
                if (!useBrotli && encoding is not ("DEFAULT" or "UNCOMPRESSED"))
                    throw FormatError.Unsupported($"Potree 2.x point encoding '{JsonValues.Preview(encoding ?? "")}' is not supported.");
            }

            // An absent scale or offset takes its default; a present one of another shape is corrupt
            PclVector3 scale = JsonValues.Vector3(root, "scale", "Potree metadata scale") is { } s
                ? new PclVector3(s[0], s[1], s[2])
                : PclVector3.One;
            PclVector3 offset = JsonValues.Vector3(root, "offset", "Potree metadata offset") is { } o
                ? new PclVector3(o[0], o[1], o[2])
                : PclVector3.Zero;

            PclBounds bounds = PclBounds.Empty;
            if (JsonValues.TryObject(root, "boundingBox", "Potree boundingBox", out var bbElem))
            {
                double[]? min = JsonValues.Vector3(bbElem, "min", "Potree boundingBox min");
                double[]? max = JsonValues.Vector3(bbElem, "max", "Potree boundingBox max");
                if (min is not null && max is not null)
                {
                    bounds = new PclBounds(new PclVector3(min[0], min[1], min[2]), new PclVector3(max[0], max[1], max[2]));
                }
            }

            if (!double.IsFinite(scale.X) || !double.IsFinite(scale.Y) || !double.IsFinite(scale.Z) ||
                scale.X == 0 || scale.Y == 0 || scale.Z == 0)
                throw FormatError.Corrupted("Potree scale factors must be finite and non-zero.");

            if (!bounds.IsEmpty && (!double.IsFinite(bounds.Min.X) || !double.IsFinite(bounds.Min.Y) || !double.IsFinite(bounds.Min.Z) ||
                                    !double.IsFinite(bounds.Max.X) || !double.IsFinite(bounds.Max.Y) || !double.IsFinite(bounds.Max.Z)))
                throw FormatError.Corrupted("Potree boundingBox coordinates must be finite.");

            if (!root.TryGetProperty("attributes", out var attrsElem) || attrsElem.ValueKind != JsonValueKind.Array)
                throw FormatError.Corrupted("Potree 2.x metadata is missing 'attributes' array.");

            var brotliLayout = useBrotli ? new PotreeBrotliLayout(attrsElem) : null;
            PotreeLayout layout = PotreeLayout.Parse2x(attrsElem, scale, offset);
            if (layout.RecordSize <= 0)
                throw FormatError.Corrupted("Potree point record size is 0 or invalid.");

            string baseDir = Path.GetDirectoryName(Path.GetFullPath(metadataJsonPath)) ?? "";
            string octreeBinPath = Path.Combine(baseDir, "octree.bin");

            if (!File.Exists(octreeBinPath))
                throw new FileNotFoundException($"Potree 2.x data file 'octree.bin' not found in '{baseDir}'.", octreeBinPath);

            long binLength = new FileInfo(octreeBinPath).Length;
            string hierarchyPath = Path.Combine(baseDir, "hierarchy.bin");
            IReadOnlyList<PotreeNode> nodes;
            long pointCount;
            var warnings = new List<string>();
            if (root.TryGetProperty("hierarchy", out var hierarchy))
            {
                if (hierarchy.ValueKind != JsonValueKind.Object
                    || !hierarchy.TryGetProperty("firstChunkSize", out var firstChunk)
                    || firstChunk.ValueKind != JsonValueKind.Number
                    || !firstChunk.TryGetInt64(out long firstChunkSize))
                    throw FormatError.Corrupted("Potree 2.x hierarchy must declare 'firstChunkSize'.");

                if (!File.Exists(hierarchyPath))
                    throw FormatError.Truncated("Potree 2.x dataset is missing hierarchy.bin.");

                // Spatial selection is only available for the explicitly declared integer
                // coordinate layout and a finite, non-degenerate root voxel.
                var positions = attrsElem.EnumerateArray().Where(IsPositionAttribute).ToArray();
                bool spatial = positions.Length == 1
                    && positions[0].TryGetProperty("type", out var t) && JsonValues.String(t, "Potree metadata") == "int32"
                    && positions[0].TryGetProperty("size", out var size) && size.TryGetInt32(out int bytes) && bytes == 12
                    && layout.PosIsInt32 && scale.X > 0 && scale.Y > 0 && scale.Z > 0
                    && bounds.Size.X > 0 && bounds.Size.Y > 0 && bounds.Size.Z > 0
                    && double.IsFinite(bounds.Size.X) && double.IsFinite(bounds.Size.Y) && double.IsFinite(bounds.Size.Z);
                nodes = ReadHierarchy2x(hierarchyPath, firstChunkSize, octreeBinPath, binLength, layout.RecordSize, useBrotli,
                    spatial ? bounds : null);
                pointCount = nodes.Sum(node => node.PointCount);
                if (root.TryGetProperty("points", out _) && pointCount != declaredPoints)
                    warnings.Add($"Potree 2.x hierarchy stores {pointCount} points, but the metadata declares {declaredPoints}.");
            }
            else
            {
                if (useBrotli)
                    throw FormatError.Corrupted("Potree Brotli requires a hierarchy description.");
                // Older flat inputs can lack a hierarchy entirely.
                if (File.Exists(hierarchyPath))
                    throw FormatError.Corrupted("Potree 2.x manifest is missing the hierarchy description.");
                if (binLength % layout.RecordSize != 0)
                    throw FormatError.Truncated($"Potree 2.x 'octree.bin' has size {binLength} bytes which is not a multiple of point record size {layout.RecordSize} bytes.");

                pointCount = binLength / layout.RecordSize;
                nodes = [new PotreeNode(octreeBinPath, 0, binLength, pointCount)];
            }

            string scanName = root.TryGetProperty("name", out var nameElem) ? (JsonValues.String(nameElem, "Potree metadata") ?? "Potree") : "Potree";
            var scan = new PotreeScan("0", scanName, pointCount, bounds, layout, nodes, sharedNodeFile: octreeBinPath, brotliLayout: brotliLayout);

            return new PotreeDocument(
                metadataJsonPath,
                fi.Length,
                version,
                scale,
                offset,
                null,
                [scan],
                bounds,
                ReadProjection(root, warnings),
                warnings);
        }
    }

    private static bool IsPositionAttribute(JsonElement attribute) =>
        attribute.ValueKind == JsonValueKind.Object && attribute.TryGetProperty("name", out var name)
        && (string.Equals(JsonValues.String(name, "Potree metadata"), "position", StringComparison.OrdinalIgnoreCase)
            || string.Equals(JsonValues.String(name, "Potree metadata"), "position_cartesian", StringComparison.OrdinalIgnoreCase));

    private static string? ReadProjection(JsonElement manifest, List<string> warnings)
    {
        if (!manifest.TryGetProperty("projection", out var value) || value.ValueKind != JsonValueKind.String)
            return null;

        string? projection;
        try
        {
            projection = JsonValues.String(value, "Potree metadata");
        }
        catch (InvalidDataException)
        {
            // The projection is optional metadata; a non-UTF-8 value must not
            // prevent the point data from being read.
            warnings.Add("Potree manifest 'projection' is not valid UTF-8 and was ignored.");
            return null;
        }

        return string.IsNullOrWhiteSpace(projection) ? null : projection;
    }

    private static List<PotreeNode> ReadHierarchy2x(
        string hierarchyPath, long firstChunkSize, string octreePath, long octreeLength, int recordSize, bool compressed, PclBounds? rootBounds)
    {
        using var hierarchy = File.OpenRead(hierarchyPath);
        var ranges = new HashSet<long>();
        var chunks = new Queue<(long Offset, long Length, PclBounds? Bounds)>();
        var nodes = new List<PotreeNode>();
        long totalRecords = 0;

        void AddChunk(long offset, long length, PclBounds? bounds)
        {
            if (offset < 0 || length <= 0 || offset % HierarchyRecordSize != 0
                || length % HierarchyRecordSize != 0 || length > hierarchy.Length || offset > hierarchy.Length - length)
                throw FormatError.Corrupted("Potree 2.x hierarchy chunk is outside hierarchy.bin or is not aligned.");

            if (!ranges.Add(offset))
                throw FormatError.Corrupted("Potree 2.x hierarchy references the same chunk more than once.");
            totalRecords += length / HierarchyRecordSize;
            if (totalRecords > MaxHierarchyRecords)
                throw FormatError.Unsupported($"Potree 2.x hierarchy exceeds the {MaxHierarchyRecords:N0}-record limit.");
            chunks.Enqueue((offset, length, bounds));
        }

        AddChunk(0, firstChunkSize, rootBounds);
        Span<byte> entry = stackalloc byte[HierarchyRecordSize];
        var pages = new List<(long Offset, long Length)>();
        while (chunks.TryDequeue(out var chunk))
        {
            pages.Add((chunk.Offset, chunk.Length));
            hierarchy.Position = chunk.Offset;
            // Records are stored breadth-first: the first record is the chunk root and
            // each child slot must be filled by a following record in the same chunk.
            long slots = 1;
            var voxels = new Queue<PclBounds>();
            if (chunk.Bounds is { } root) voxels.Enqueue(root);
            for (long left = chunk.Length; left > 0; left -= entry.Length)
            {
                if (hierarchy.ReadAtLeast(entry, entry.Length, throwOnEndOfStream: false) != entry.Length)
                    throw FormatError.Truncated("Potree 2.x hierarchy ended inside a node record.");

                if (slots == 0)
                    throw FormatError.Corrupted("Potree 2.x hierarchy chunk contains an unreachable node record.");
                slots--;
                PclBounds? voxel = voxels.TryDequeue(out var box) ? box : null;

                byte kind = entry[0];
                byte children = entry[1];
                long count = BinaryPrimitives.ReadUInt32LittleEndian(entry[2..]);
                long offset = BinaryPrimitives.ReadInt64LittleEndian(entry[6..]);
                long length = BinaryPrimitives.ReadInt64LittleEndian(entry[14..]);
                if (kind == 2)
                {
                    // This entry names another hierarchy chunk, not point data.
                    AddChunk(offset, length, voxel);
                    continue;
                }

                if (kind is not (0 or 1))
                    throw FormatError.Corrupted("Potree 2.x hierarchy contains an unknown node type.");
                if (offset < 0 || length < 0 || length > octreeLength || offset > octreeLength - length
                    || (compressed ? (count == 0) != (length == 0) : length != count * recordSize))
                    throw FormatError.Corrupted("Potree 2.x node range or point count does not match octree.bin.");
                if (count != 0)
                    nodes.Add(new PotreeNode(octreePath, offset, length, count, SpatialBounds: voxel));
                // Both point record types can reference children in this chunk.
                slots += BitOperations.PopCount(children);
                // Every outstanding slot must be filled by a record still left in the
                // chunk; reject early so the voxel queue stays bounded by the chunk size.
                if (slots > left / entry.Length - 1)
                    throw FormatError.Corrupted("Potree 2.x hierarchy chunk is missing referenced child records.");
                if (voxel is { } parent)
                    for (int octant = 0; octant < 8; octant++)
                        if ((children & (1 << octant)) != 0) voxels.Enqueue(ChildBounds(parent, octant));
            }
            if (slots != 0)
                throw FormatError.Corrupted("Potree 2.x hierarchy chunk is missing referenced child records.");
        }

        pages.Sort((a, b) => a.Offset.CompareTo(b.Offset));
        long end = 0;
        foreach (var page in pages)
        {
            if (page.Offset < end)
                throw FormatError.Corrupted("Potree 2.x hierarchy chunks overlap.");
            end = page.Offset + page.Length;
        }

        // Keep the previous file order for point limits and subsampling.
        nodes.Sort((a, b) => a.ByteOffset.CompareTo(b.ByteOffset));
        end = 0;
        foreach (var node in nodes)
        {
            if (node.ByteOffset < end)
                throw FormatError.Corrupted("Potree 2.x point node ranges overlap.");
            end = node.ByteOffset + node.ByteLength;
        }

        return nodes;
    }

    private static List<PotreeNode> CollectNodes1x(string dataDir, int recordSize, PclBounds? nodeRoot)
    {
        var nodes = new List<PotreeNode>();
        if (!Directory.Exists(dataDir)) return nodes;

        // Enumerate all .bin files inside dataDir (e.g. data/r/r.bin, data/r/r0.bin, etc.)
        var binFiles = Directory.EnumerateFiles(dataDir, "*.bin", SearchOption.AllDirectories).Order(StringComparer.Ordinal);
        foreach (string binFile in binFiles)
        {
            var fi = new FileInfo(binFile);
            long length = fi.Length;
            if (recordSize <= 0) continue;
            if (length % recordSize != 0)
                throw FormatError.Truncated($"Potree binary file '{binFile}' has size {length} bytes which is not a multiple of point record size {recordSize} bytes.");
            long count = length / recordSize;
            PclVector3? origin = nodeRoot is { } root
                ? GetNodeOrigin1x(Path.GetFileNameWithoutExtension(binFile), root) : null;
            nodes.Add(new PotreeNode(binFile, 0, length, count, origin));
        }

        return nodes;
    }

    private static PclVector3? GetNodeOrigin1x(string name, PclBounds root)
    {
        // Only canonical r[0-7]* names identify a spatial node. Preserve the
        // existing root-offset fallback for nonstandard file names.
        if (name.Length == 0 || name[0] != 'r')
            return null;

        foreach (char digit in name.AsSpan(1))
        {
            int octant = digit - '0';
            if (octant is < 0 or > 7)
                return null;
            root = ChildBounds(root, octant);
        }

        return root.Min;
    }

    private static PclBounds ChildBounds(PclBounds parent, int octant)
    {
        // Bits 2, 1 and 0 choose the high half of X, Y and Z respectively.
        var lower = parent.Min;
        var upper = parent.Max;
        var middle = lower * 0.5 + upper * 0.5;
        return new PclBounds(
            new((octant & 4) != 0 ? middle.X : lower.X, (octant & 2) != 0 ? middle.Y : lower.Y,
                (octant & 1) != 0 ? middle.Z : lower.Z),
            new((octant & 4) == 0 ? middle.X : upper.X, (octant & 2) == 0 ? middle.Y : upper.Y,
                (octant & 1) == 0 ? middle.Z : upper.Z));
    }

}
