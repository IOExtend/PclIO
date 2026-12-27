using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using PclIO.Internal;

namespace PclIO.Formats.Tiles3d;

/// <summary>Represents a point cloud scan stored in a glTF 2.0 binary (.glb) file.</summary>
public sealed class GlbScan : PclScan
{
    private const int GlbHeaderSize = 12;
    private const int MaxGlbBytes = 512 * 1024 * 1024;
    private const int MaxPointsLimit = 500_000_000;

    private readonly string _filePath;
    private readonly int _binChunkOffset;
    private readonly int _binChunkLength;

    // Attribute accessor descriptors
    private readonly AccessorDesc _posDesc;
    private readonly AccessorDesc? _colDesc;
    private readonly AccessorDesc? _normDesc;
    private readonly AccessorDesc? _intDesc;

    /// <inheritdoc />
    public override string Id { get; }

    /// <inheritdoc />
    public override string Name { get; }

    /// <inheritdoc />
    public override long PointCount => _posDesc.Count;

    /// <inheritdoc />
    public override bool HasColors => _colDesc != null;

    /// <inheritdoc />
    public override bool HasNormals => _normDesc != null;

    /// <inheritdoc />
    public override bool HasIntensities => _intDesc != null;

    internal sealed class AccessorDesc
    {
        public int Offset { get; init; }
        public int Stride { get; init; }
        public int Count { get; init; }
        public int ComponentType { get; init; }
        public string Type { get; init; } = "SCALAR";
        public bool Normalized { get; init; }
    }

    private GlbScan(
        string filePath,
        string id,
        string name,
        PclTransform transform,
        PclBounds bounds,
        int binChunkOffset,
        int binChunkLength,
        AccessorDesc posDesc,
        AccessorDesc? colDesc,
        AccessorDesc? normDesc,
        AccessorDesc? intDesc)
    {
        _filePath = filePath;
        Id = id;
        Name = name;
        Transform = transform;
        Bounds = bounds;
        _binChunkOffset = binChunkOffset;
        _binChunkLength = binChunkLength;

        _posDesc = posDesc;
        _colDesc = colDesc;
        _normDesc = normDesc;
        _intDesc = intDesc;

        _properties["Format"] = "glTF 2.0 Binary Point Cloud (.glb)";
        _properties["PointsLength"] = posDesc.Count.ToString(CultureInfo.InvariantCulture);
        if (colDesc != null)
            _properties["HasColors"] = "True";
        if (normDesc != null)
            _properties["HasNormals"] = "True";
        if (intDesc != null)
            _properties["HasIntensity"] = "True";
    }

    /// <summary>Parses a .glb file and creates scans for each mesh primitive with mode 0 (POINTS).</summary>
    public static List<GlbScan> FromFile(string filePath, PclTransform? parentTransform = null, string? scanIdPrefix = null)
    {
        using var stream = File.OpenRead(filePath);
        long fileLength = stream.Length;

        if (fileLength < GlbHeaderSize)
            throw FormatError.Truncated($"glTF header of at least {GlbHeaderSize} bytes");

        Span<byte> header = stackalloc byte[GlbHeaderSize];
        stream.ReadExactly(header);

        if (header[0] != 0x67 || header[1] != 0x6C || header[2] != 0x54 || header[3] != 0x46) // "glTF"
            throw FormatError.Corrupted($"Invalid glTF magic signature in '{filePath}'.");

        uint version = BinaryPrimitives.ReadUInt32LittleEndian(header[4..8]);
        if (version != 2)
            throw FormatError.Unsupported($"Unsupported glTF version {version}; expected 2.");

        uint totalLength = BinaryPrimitives.ReadUInt32LittleEndian(header[8..12]);
        if (fileLength < totalLength)
            throw FormatError.Truncated($"expected glTF length {totalLength} bytes but file has {fileLength} bytes");

        if (totalLength > MaxGlbBytes)
            throw FormatError.Unsupported($"glTF size ({totalLength} bytes) exceeds safety limit of {MaxGlbBytes} bytes.");

        if (totalLength < GlbHeaderSize + 8)
            throw FormatError.Corrupted($"glTF length {totalLength} is shorter than its header and first chunk header.");

        // The declared length is the whole asset, and a .glb file is one asset, so bytes after it are not skipped unread
        if (fileLength > totalLength)
            throw FormatError.Corrupted($"glTF declares {totalLength} bytes but the file has {fileLength - totalLength} more after them.");

        // Read Chunk 0 (JSON)
        Span<byte> chunk0Header = stackalloc byte[8];
        stream.ReadExactly(chunk0Header);
        uint jsonChunkLen = BinaryPrimitives.ReadUInt32LittleEndian(chunk0Header[0..4]);
        uint jsonChunkType = BinaryPrimitives.ReadUInt32LittleEndian(chunk0Header[4..8]);

        if (jsonChunkType != 0x4E4F534A) // "JSON"
            throw FormatError.Corrupted("First glTF chunk must be of type JSON.");

        if (jsonChunkLen == 0 || jsonChunkLen > totalLength - GlbHeaderSize - 8 || jsonChunkLen % 4 != 0)
            throw FormatError.Corrupted($"Invalid JSON chunk length: {jsonChunkLen}");

        byte[] jsonBytes = new byte[jsonChunkLen];
        stream.ReadExactly(jsonBytes);

        // The chunks after JSON, up to the declared length: each header and payload must fit it, and the BIN chunk, if
        // any, comes right after JSON; a complete chunk of another type is skipped
        int binChunkOffset = 0;
        int binChunkLen = 0;
        long chunkAt = 12 + 8 + (long)jsonChunkLen;
        bool second = true;
        Span<byte> chunkHeader = stackalloc byte[8];
        while (chunkAt < totalLength)
        {
            if (totalLength - chunkAt < 8)
                throw FormatError.Corrupted($"glTF declares {totalLength - chunkAt} more bytes after its last chunk, too few for a chunk header.");
            stream.Position = chunkAt;
            stream.ReadExactly(chunkHeader);
            uint chunkLen = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader[0..4]);
            uint chunkType = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader[4..8]);
            long payloadAt = chunkAt + 8;
            if (chunkLen > totalLength - payloadAt)
                throw FormatError.Corrupted($"glTF chunk length {chunkLen} exceeds the {totalLength - payloadAt} bytes left in the file.");
            // Every chunk is padded to four bytes, so the next chunk header starts on a four-byte boundary
            if (chunkLen % 4 != 0)
                throw FormatError.Corrupted($"glTF chunk length {chunkLen} is not a multiple of four.");
            // A GLB holds one JSON chunk, first, and at most one BIN chunk, right after it
            if (chunkType == 0x4E4F534A || (!second && chunkType == 0x004E4942))
                throw FormatError.Corrupted("glTF has a JSON or BIN chunk out of its place.");
            if (second && chunkType == 0x004E4942) // "BIN\0"
            {
                binChunkOffset = (int)payloadAt;
                binChunkLen = (int)chunkLen;
            }

            chunkAt = payloadAt + chunkLen;
            second = false;
        }

        // The last bytes of the BIN chunk, where the padding after the buffer can be
        byte[] binTail = new byte[Math.Min(3, binChunkLen)];
        if (binTail.Length > 0)
        {
            stream.Position = binChunkOffset + binChunkLen - binTail.Length;
            stream.ReadExactly(binTail);
        }

        // The JSON chunk must be UTF-8 throughout, also in strings the reader never decodes
        if (!System.Text.Unicode.Utf8.IsValid(jsonBytes))
            throw FormatError.Corrupted($"The JSON chunk of glTF '{filePath}' is not valid UTF-8.");

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(jsonBytes);
        }
        catch (JsonException ex)
        {
            throw FormatError.Corrupted($"Invalid JSON in glTF '{filePath}': {ex.Message}");
        }

        using (doc)
        {
            try
            {
                // Every name is decoded first, so one that is not valid text is refused wherever it stands, not only
                // where a lookup happens to decode it
                RequireValidNames(jsonBytes);
                return ReadScans(doc.RootElement, filePath, binChunkOffset, binChunkLen, binTail, parentTransform, scanIdPrefix);
            }
            catch (InvalidOperationException)
            {
                // A property name or string escape that is not valid text, met anywhere in the walk
                throw FormatError.Corrupted($"glTF JSON in '{filePath}' holds a name or string that is not valid text.");
            }
        }
    }

    // Decodes every escaped property name of a JSON chunk whose UTF-8 is already checked; one that is not valid text, such
    // as a lone surrogate escape, throws InvalidOperationException. A name with no escape is valid as it stands, so it is
    // not decoded, and the token walk allocates nothing per name or per value
    private static void RequireValidNames(ReadOnlySpan<byte> json)
    {
        if (json.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) json = json[3..];
        var reader = new Utf8JsonReader(json);
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.PropertyName && reader.ValueIsEscaped) _ = reader.GetString();
        }
    }

    // The members of a JSON object by name, of repeated names the last, as glTF reads them
    private static Dictionary<string, JsonElement> LastMembers(JsonElement obj)
    {
        var members = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var member in obj.EnumerateObject()) members[member.Name] = member.Value;
        return members;
    }

    // The bufferViews that two or more distinct vertex accessors read, which glTF requires to state their byteStride:
    // the accessors that the attributes of any mesh primitive name, as far as the names are well formed
    private static HashSet<int> SharedVertexViews(JsonElement meshes, JsonElement[] accessors)
    {
        var readers = new Dictionary<int, HashSet<int>>();
        // Indices are read with the same integer rule as the accessors themselves, so "1e0" names accessor 1 here too
        void Count(JsonElement attributes)
        {
            // Each semantic names the accessor of its last value, so a repeated name counts once
            foreach (var attribute in LastMembers(attributes))
            {
                if (attribute.Value.ValueKind != JsonValueKind.Number || !TryGetIntegral(attribute.Value, out int index) ||
                    index < 0 || index >= accessors.Length || accessors[index].ValueKind != JsonValueKind.Object ||
                    !accessors[index].TryGetProperty("bufferView", out var view) || view.ValueKind != JsonValueKind.Number ||
                    !TryGetIntegral(view, out int viewIndex)) continue;
                if (!readers.TryGetValue(viewIndex, out var set)) readers[viewIndex] = set = [];
                set.Add(index);
            }
        }

        foreach (var mesh in meshes.EnumerateArray())
        {
            if (mesh.ValueKind != JsonValueKind.Object || !mesh.TryGetProperty("primitives", out var primitives) ||
                primitives.ValueKind != JsonValueKind.Array) continue;
            foreach (var primitive in primitives.EnumerateArray())
            {
                if (primitive.ValueKind != JsonValueKind.Object || !primitive.TryGetProperty("attributes", out var attributes) ||
                    attributes.ValueKind != JsonValueKind.Object) continue;
                Count(attributes);
                // A morph target's attributes are vertex accessors too
                if (primitive.TryGetProperty("targets", out var targets) && targets.ValueKind == JsonValueKind.Array)
                {
                    foreach (var target in targets.EnumerateArray().Where(target => target.ValueKind == JsonValueKind.Object))
                        Count(target);
                }
            }
        }

        return readers.Where(pair => pair.Value.Count > 1).Select(pair => pair.Key).ToHashSet();
    }

    private static List<GlbScan> ReadScans(JsonElement rootElement, string filePath, int binChunkOffset, int binChunkLen,
        byte[] binTail, PclTransform? parentTransform, string? scanIdPrefix)
    {
        {
            var root = RequireObject(rootElement, "glTF root");
            // No meshes is a file with no points; meshes of the wrong kind would lose them unnoticed
            if (!root.TryGetProperty("meshes", out var meshesElem))
                return [];
            if (meshesElem.ValueKind != JsonValueKind.Array)
                throw FormatError.Corrupted("glTF 'meshes' must be an array.");

            if (!root.TryGetProperty("accessors", out var accessorsElem) || accessorsElem.ValueKind != JsonValueKind.Array)
                throw FormatError.Corrupted("glTF is missing 'accessors' array.");

            if (!root.TryGetProperty("bufferViews", out var bufferViewsElem) || bufferViewsElem.ValueKind != JsonValueKind.Array)
                throw FormatError.Corrupted("glTF is missing 'bufferViews' array.");

            var accessors = accessorsElem.EnumerateArray().ToArray();
            var bufferViews = bufferViewsElem.EnumerateArray().ToArray();
            var sharedViews = SharedVertexViews(meshesElem, accessors);
            // Buffer 0 is checked only when a point attribute reads it, so a mesh of another kind with an external
            // buffer is skipped as before
            int? binBufferLength = null;
            int BinLength(JsonElement gltf) => binBufferLength ??= BinBufferLength(gltf, binChunkLen, binTail);
            int BufferCount(JsonElement gltf) =>
                gltf.TryGetProperty("buffers", out var buffers) && buffers.ValueKind == JsonValueKind.Array ? buffers.GetArrayLength() : 0;

            // Build node transform mapping: meshIndex -> PclTransform
            var meshTransforms = new Dictionary<int, PclTransform>();
            var targetCounts = meshesElem.EnumerateArray().Select(TargetCount).ToArray();
            // For each mesh: whether a node that names it states nonzero weights of its own, and whether one uses the mesh's
            var meshWeightUse = new Dictionary<int, (bool NodeWeighted, bool MeshWeightsUsed)>();
            if (root.TryGetProperty("nodes", out var nodesElem))
            {
                if (nodesElem.ValueKind != JsonValueKind.Array)
                    throw FormatError.Corrupted("glTF 'nodes' must be an array.");
                // The nodes and the meshes' target counts are read into arrays once, so a lookup by index walks nothing
                var nodes = nodesElem.EnumerateArray().ToArray();
                // Where the file has scenes, only a node one of them reaches places its mesh and gives its weights; an
                // unreached node places a mesh only that no reached node names
                var reachable = ReachableNodes(root, nodes);
                var unreachedTransforms = new Dictionary<int, PclTransform>();
                for (int nodeIndex = 0; nodeIndex < nodes.Length; nodeIndex++)
                {
                    var node = nodes[nodeIndex];
                    // Every node's transform is checked, also a node with no mesh of its own, such as a parent
                    var t = ParseNodeTransform(RequireObject(node, "glTF node"));
                    if (!TryIndex(node, "mesh", meshesElem.GetArrayLength(), "node mesh", out int mIdx))
                    {
                        // Weights are a mesh's morph weights, so a node without a mesh has none
                        if (node.TryGetProperty("weights", out _))
                            throw FormatError.Corrupted("glTF node has 'weights' but no mesh.");
                        continue;
                    }

                    bool weighted = HasNonZeroWeight(node, targetCounts[mIdx]);
                    if (reachable is not null && !reachable.Contains(nodeIndex))
                    {
                        unreachedTransforms[mIdx] = t;
                        continue;
                    }

                    meshTransforms[mIdx] = t;
                    // A node's weights take the place of its mesh's; a node with none uses the mesh's own
                    var use = meshWeightUse.GetValueOrDefault(mIdx);
                    meshWeightUse[mIdx] = node.TryGetProperty("weights", out _)
                        ? use with { NodeWeighted = use.NodeWeighted || weighted }
                        : use with { MeshWeightsUsed = true };
                }

                foreach (var (mIdx, t) in unreachedTransforms) meshTransforms.TryAdd(mIdx, t);
            }

            var scans = new List<GlbScan>();
            int meshIndex = 0;

            foreach (var meshEntry in meshesElem.EnumerateArray())
            {
                var mesh = RequireObject(meshEntry, "glTF mesh");
                string meshName = JsonString(mesh, "name") ?? $"mesh_{meshIndex}";

                // A mesh's primitives are required and not empty, so a mesh without them is no mesh rather than one to skip
                if (!mesh.TryGetProperty("primitives", out var primsElem))
                    throw FormatError.Corrupted("glTF mesh has no 'primitives' array.");
                {
                    if (primsElem.ValueKind != JsonValueKind.Array || primsElem.GetArrayLength() == 0)
                        throw FormatError.Corrupted("glTF mesh 'primitives' must be a non-empty array.");
                    int primIndex = 0;
                    foreach (var primEntry in primsElem.EnumerateArray())
                    {
                        var prim = RequireObject(primEntry, "glTF primitive");
                        // Primitive mode: 0 = POINTS. Default is 4 (TRIANGLES).
                        int mode = JsonInt(prim, "mode", 4);
                        if (mode is < 0 or > 6)
                            throw FormatError.Corrupted($"glTF primitive mode {mode} is not one of 0 to 6.");
                        if (mode != 0)
                        {
                            primIndex++;
                            continue;
                        }

                        if (!prim.TryGetProperty("attributes", out var attrs) || attrs.ValueKind != JsonValueKind.Object)
                            throw FormatError.Corrupted("Point primitive has no attributes object.");

                        // Indices pick and order the points; reading every vertex instead would return the wrong set
                        if (TryIndex(prim, "indices", accessors.Length, "primitive indices accessor", out _))
                            throw FormatError.Unsupported("glTF point primitives with indices are not supported.");

                        if (!TryIndex(attrs, "POSITION", accessors.Length, "POSITION accessor", out int posAccIdx))
                            throw FormatError.Corrupted("Point primitive is missing valid POSITION accessor.");

                        AccessorDesc posDesc = ParseAccessor(accessors[posAccIdx], bufferViews, BufferCount(root), BinLength(root), sharedViews);
                        if (posDesc.ComponentType != 5126 || posDesc.Type != "VEC3")
                            throw FormatError.Unsupported("glTF POSITION accessor must have componentType FLOAT (5126) and type VEC3.");

                        if (posDesc.Count > MaxPointsLimit)
                            throw FormatError.Corrupted($"Point count ({posDesc.Count}) exceeds maximum limit.");

                        // Bounds from accessor min/max
                        PclBounds bounds = PclBounds.Empty;
                        var posAcc = accessors[posAccIdx];
                        double[]? min = JsonVector(posAcc, "min", 3, "POSITION accessor min");
                        double[]? max = JsonVector(posAcc, "max", 3, "POSITION accessor max");
                        // glTF requires both bounds of POSITION, each no greater than the other's matching component
                        if (min is null || max is null)
                            throw FormatError.Corrupted("glTF POSITION accessor must have both min and max.");
                        if (min[0] > max[0] || min[1] > max[1] || min[2] > max[2])
                            throw FormatError.Corrupted("glTF POSITION accessor min is greater than its max.");
                        bounds = new PclBounds(new PclVector3(min[0], min[1], min[2]), new PclVector3(max[0], max[1], max[2]));

                        // Optional COLOR_0
                        AccessorDesc? colDesc = null;
                        if (TryIndex(attrs, "COLOR_0", accessors.Length, "COLOR_0 accessor", out int colAccIdx))
                        {
                            colDesc = ParseAccessor(accessors[colAccIdx], bufferViews, BufferCount(root), BinLength(root), sharedViews);
                            // A colour reads three or four components of its element
                            if (colDesc.Type is not ("VEC3" or "VEC4"))
                                throw FormatError.Unsupported("glTF COLOR_0 accessor must have type VEC3 or VEC4.");
                            // glTF colours are floats or normalized unsigned bytes or shorts; any other encoding is refused, not guessed
                            if (colDesc.ComponentType is not (5121 or 5123 or 5126))
                                throw FormatError.Unsupported($"glTF COLOR_0 accessor componentType {colDesc.ComponentType} is not supported; it must be FLOAT, UNSIGNED_BYTE or UNSIGNED_SHORT.");
                            // An integer colour is normalized, so its values map to 0..1; one that is not is malformed
                            if (colDesc.ComponentType is 5121 or 5123 && !colDesc.Normalized)
                                throw FormatError.Corrupted("glTF COLOR_0 accessor of UNSIGNED_BYTE or UNSIGNED_SHORT must be normalized.");
                            RequireCount(colDesc, posDesc, "COLOR_0");
                        }

                        // Optional NORMAL
                        AccessorDesc? normDesc = null;
                        if (TryIndex(attrs, "NORMAL", accessors.Length, "NORMAL accessor", out int normAccIdx))
                        {
                            normDesc = ParseAccessor(accessors[normAccIdx], bufferViews, BufferCount(root), BinLength(root), sharedViews);
                            if (normDesc.Type != "VEC3" || normDesc.ComponentType != 5126)
                                throw FormatError.Unsupported("glTF NORMAL accessor must have componentType FLOAT (5126) and type VEC3.");
                            RequireCount(normDesc, posDesc, "NORMAL");
                        }

                        // Optional INTENSITY
                        AccessorDesc? intDesc = null;
                        if (TryIndex(attrs, attrs.TryGetProperty("_INTENSITY", out _) ? "_INTENSITY" : "INTENSITY", accessors.Length, "intensity accessor", out int intAccIdx))
                        {
                            intDesc = ParseAccessor(accessors[intAccIdx], bufferViews, BufferCount(root), BinLength(root), sharedViews);
                            // Only a scalar of the encodings the reader decodes; any other would read as no intensity or a part
                            if (intDesc.Type != "SCALAR" || intDesc.ComponentType is not (5121 or 5123 or 5126))
                                throw FormatError.Unsupported("glTF intensity accessor must be a SCALAR of FLOAT, UNSIGNED_BYTE or UNSIGNED_SHORT.");
                            RequireCount(intDesc, posDesc, "intensity");
                        }

                        // Every other declared attribute, and each morph target's, has one element per point too; their data
                        // is not read, so only the accessor and its count are checked
                        string intensityName = attrs.TryGetProperty("_INTENSITY", out _) ? "_INTENSITY" : "INTENSITY";
                        var counted = new List<(string Name, JsonElement Value)>();
                        foreach (var (name, value) in LastMembers(attrs))
                        {
                            if (name is not ("POSITION" or "COLOR_0" or "NORMAL") && name != intensityName) counted.Add((name, value));
                        }

                        bool hasTargets = false;
                        if (prim.TryGetProperty("targets", out var targets))
                        {
                            if (targets.ValueKind != JsonValueKind.Array)
                                throw FormatError.Corrupted("glTF primitive 'targets' must be an array.");
                            foreach (var target in targets.EnumerateArray())
                            {
                                hasTargets = true;
                                foreach (var (name, value) in LastMembers(RequireObject(target, "glTF morph target")))
                                    counted.Add(("morph target " + name, value));
                            }
                        }

                        foreach (var (name, value) in counted)
                        {
                            if (!TryGetIntegral(value, out int index) || index < 0 || index >= accessors.Length)
                                throw FormatError.Corrupted($"glTF {name} accessor index is not an accessor.");
                            var accessor = RequireObject(accessors[index], "glTF accessor");
                            if (JsonInt(accessor, "count", -1) != posDesc.Count)
                                throw FormatError.Corrupted($"glTF {name} accessor does not have one element for each of the {posDesc.Count} positions.");
                        }

                        // Morph targets move the points by their weights; only the base shape is read, so a shape whose
                        // stored weights move it is refused rather than read unmoved
                        bool meshWeighted = HasNonZeroWeight(mesh, targetCounts[meshIndex]);
                        bool weightedMorph = meshWeightUse.TryGetValue(meshIndex, out var weightUse)
                            ? weightUse.NodeWeighted || (weightUse.MeshWeightsUsed && meshWeighted)
                            : meshWeighted;
                        if (hasTargets && weightedMorph)
                            throw FormatError.Unsupported("glTF point primitives with weighted morph targets are not supported.");

                        // Transform
                        PclTransform scanTransform = PclTransform.Identity;
                        if (meshTransforms.TryGetValue(meshIndex, out var nodeTransform))
                            scanTransform = nodeTransform;

                        if (parentTransform != null)
                        {
                            scanTransform = CombineTransforms(parentTransform, scanTransform);
                        }

                        string scanId = scanIdPrefix != null ? $"{scanIdPrefix}_{scans.Count}" : scans.Count.ToString(CultureInfo.InvariantCulture);
                        string scanName = primsElem.GetArrayLength() > 1 ? $"{meshName}_primitive_{primIndex}" : meshName;

                        scans.Add(new GlbScan(
                            filePath,
                            scanId,
                            scanName,
                            scanTransform,
                            bounds,
                            binChunkOffset,
                            binChunkLen,
                            posDesc,
                            colDesc,
                            normDesc,
                            intDesc));

                        primIndex++;
                    }
                }
                meshIndex++;
            }

            return scans;
        }
    }

    private static AccessorDesc ParseAccessor(JsonElement accessorEntry, JsonElement[] bufferViews, int bufferCount, int binBufferLength, HashSet<int> sharedViews)
    {
        var accessorElem = RequireObject(accessorEntry, "glTF accessor");
        // Sparse values replace elements of the dense view; reading only the dense view would return wrong points
        if (accessorElem.TryGetProperty("sparse", out _))
            throw FormatError.Unsupported("glTF sparse accessors are not supported.");
        if (!TryIndex(accessorElem, "bufferView", bufferViews.Length, "accessor bufferView", out int bvIdx))
            throw FormatError.Corrupted("Accessor bufferView index out of range.");

        var bv = RequireObject(bufferViews[bvIdx], "glTF bufferView");
        // Only the buffer the BIN chunk holds is read; a view of another buffer is refused, not read from it
        if (!TryIndex(bv, "buffer", bufferCount, "bufferView buffer", out int bufferIdx))
            throw FormatError.Corrupted("glTF bufferView has no buffer.");
        if (bufferIdx != 0)
            throw FormatError.Unsupported($"glTF bufferView reads buffer {bufferIdx}; only the binary chunk's buffer 0 is supported.");
        int bvOffset = JsonInt(bv, "byteOffset", 0);
        int bvStride = JsonInt(bv, "byteStride", 0);
        if (!bv.TryGetProperty("byteLength", out _))
            throw FormatError.Corrupted("glTF bufferView has no byteLength.");
        int bvLength = JsonInt(bv, "byteLength", 0);
        if (bvLength <= 0)
            throw FormatError.Corrupted("glTF bufferView byteLength must be positive.");

        int accOffset = JsonInt(accessorElem, "byteOffset", 0);
        int compType = JsonInt(accessorElem, "componentType", 0);
        if (compType is not (5120 or 5121 or 5122 or 5123 or 5125 or 5126))
            throw FormatError.Corrupted($"glTF accessor componentType {compType} is not a glTF component type.");
        if (!accessorElem.TryGetProperty("count", out _))
            throw FormatError.Corrupted("glTF accessor has no count.");
        int count = JsonInt(accessorElem, "count", 0);
        if (count < 1)
            throw FormatError.Corrupted("glTF accessor count must be at least 1.");
        // type is required; a missing, null or unknown one is corrupt rather than taken for a scalar
        string type = JsonString(accessorElem, "type") ?? throw FormatError.Corrupted("glTF accessor has no type.");
        if (type is not ("SCALAR" or "VEC2" or "VEC3" or "VEC4" or "MAT2" or "MAT3" or "MAT4"))
            throw FormatError.Corrupted($"glTF accessor type '{type}' is not a glTF accessor type.");
        bool normalized = JsonBool(accessorElem, "normalized");
        if (bvOffset < 0 || bvStride < 0 || accOffset < 0 || count < 0)
            throw FormatError.Corrupted("glTF accessor or bufferView has a negative offset, stride or count.");

        int elementSize = GetTypeComponentCount(type) * GetComponentSize(compType);
        // A vertex stride is a multiple of 4 from 4 to 252 and holds a whole element
        if (bv.TryGetProperty("byteStride", out _) && (bvStride < 4 || bvStride > 252 || bvStride % 4 != 0 || bvStride < elementSize))
            throw FormatError.Corrupted($"glTF bufferView byteStride {bvStride} is not a multiple of 4 from 4 to 252 that holds a {elementSize}-byte element.");
        // A stride is never larger than its view, even where a single element would fit
        if (bvStride > bvLength)
            throw FormatError.Corrupted($"glTF bufferView byteStride {bvStride} is larger than its byteLength {bvLength}.");
        // Two vertex accessors in one view are interleaved, so the stride between elements is not the element size
        if (bvStride == 0 && sharedViews.Contains(bvIdx))
            throw FormatError.Corrupted($"glTF bufferView {bvIdx} is read by more than one vertex accessor and states no byteStride.");
        int stride = bvStride > 0 ? bvStride : elementSize;

        if ((long)bvOffset + bvLength > binBufferLength)
            throw FormatError.Corrupted("glTF bufferView extends beyond the binary buffer.");

        long totalOffset = (long)bvOffset + accOffset;
        // Each component starts on a multiple of its size, within the view and within the buffer
        int componentSize = GetComponentSize(compType);
        if (accOffset % componentSize != 0 || totalOffset % componentSize != 0)
            throw FormatError.Corrupted($"glTF accessor data starts at byte {totalOffset}, which is not a multiple of its {componentSize}-byte component.");
        // glTF forbids normalized for FLOAT and UNSIGNED_INT, which have no range to map to 0..1
        if (normalized && compType is 5126 or 5125)
            throw FormatError.Corrupted($"glTF accessor of componentType {compType} must not be normalized.");
        // Every accessor read here is a vertex attribute, whose elements start on multiples of 4 bytes within its view: its
        // offset in the view and its stride, given or implied by tight packing, are multiples of 4 (the view itself may
        // start anywhere its components fit)
        if (accOffset % 4 != 0 || stride % 4 != 0)
            throw FormatError.Corrupted($"glTF vertex attribute at byte {accOffset} of its view with a {stride}-byte stride is not aligned to 4 bytes.");
        if (count > 0 && accOffset + (count - 1) * (long)stride + elementSize > bvLength)
            throw FormatError.Corrupted("Accessor data range extends beyond its bufferView.");

        return new AccessorDesc
        {
            Offset = (int)totalOffset,
            Stride = stride,
            Count = count,
            ComponentType = compType,
            Type = type,
            Normalized = normalized
        };
    }

    private static JsonElement RequireObject(JsonElement value, string what) =>
        value.ValueKind == JsonValueKind.Object ? value : throw FormatError.Corrupted($"{what} must be a JSON object.");

    /// <summary>The bytes of buffer 0, which the BIN chunk holds: its declared byteLength, which must fit the chunk;
    /// the chunk's padding after it is not part of the buffer. A buffer 0 with a uri is not the BIN chunk.</summary>
    private static int BinBufferLength(JsonElement root, int binChunkLen, byte[] binTail)
    {
        if (!root.TryGetProperty("buffers", out var buffers)) return 0;
        if (buffers.ValueKind != JsonValueKind.Array)
            throw FormatError.Corrupted("glTF 'buffers' must be an array.");
        if (buffers.GetArrayLength() == 0) return 0;
        var buffer = RequireObject(buffers[0], "glTF buffer");
        if (buffer.TryGetProperty("uri", out _))
            throw FormatError.Unsupported("glTF buffer 0 has a uri; only a buffer stored in the binary chunk is supported.");
        if (!buffer.TryGetProperty("byteLength", out _))
            throw FormatError.Corrupted("glTF buffer has no byteLength.");
        int length = JsonInt(buffer, "byteLength", 0);
        // The chunk pads the buffer to a multiple of four bytes, so it holds at most three bytes more
        if (length < 0 || length > binChunkLen || binChunkLen - length > 3)
            throw FormatError.Corrupted($"glTF buffer 0 declares {length} bytes, but the binary chunk holds {binChunkLen}.");
        // The padding is zeros
        if (binTail.AsSpan(binTail.Length - (binChunkLen - length)).ContainsAnyExcept((byte)0))
            throw FormatError.Corrupted("glTF binary chunk is padded with bytes other than zero after buffer 0.");
        return length;
    }

    private static void RequireCount(AccessorDesc attribute, AccessorDesc position, string name)
    {
        if (attribute.Count != position.Count)
            throw FormatError.Corrupted($"glTF {name} accessor has {attribute.Count} elements for {position.Count} positions.");
    }

    /// <summary>A JSON number that is a whole value in the range of int, however it is spelled (2, 2.0, 2e0, 0.2e1);
    /// false for a fraction, a value out of range or another JSON type.</summary>
    internal static bool TryGetIntegral(JsonElement value, out int result)
    {
        result = 0;
        if (value.ValueKind != JsonValueKind.Number) return false;
        if (value.TryGetInt32(out result)) return true;
        return TryParseIntegral(value.GetRawText(), out result);
    }

    /// <summary>A JSON number token that is exactly an integer within the int range, judged from its digits and
    /// exponent so that no rounding hides a fraction or an excess (1.0e1 is 10; 1.000...01 and 1e-30 are not integers).</summary>
    private static bool TryParseIntegral(string token, out int result)
    {
        result = 0;
        int e = token.IndexOfAny(['e', 'E']);
        string mantissa = e < 0 ? token : token[..e];
        bool negative = mantissa.StartsWith('-');
        if (negative) mantissa = mantissa[1..];
        int dot = mantissa.IndexOf('.');
        string whole = dot < 0 ? mantissa : mantissa[..dot];
        string fraction = dot < 0 ? "" : mantissa[(dot + 1)..];
        string digits = (whole + fraction).TrimStart('0');
        if (digits.Length == 0) return true; // zero, whatever its exponent
        int trailing = digits.Length - digits.TrimEnd('0').Length;
        digits = digits[..^trailing];
        if (!long.TryParse(e < 0 ? "0" : token[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long exponent))
            return false; // an exponent this large makes a nonzero value a fraction or out of range
        // Past these bounds a nonzero value is a fraction or out of range, and the arithmetic below cannot overflow
        const long ExponentBound = 1L << 40;
        if (exponent < -ExponentBound || exponent > ExponentBound) return false;
        long scale = exponent - fraction.Length + trailing;
        if (scale < 0 || scale > 10 - digits.Length) return false;
        long magnitude = long.Parse(digits, CultureInfo.InvariantCulture);
        for (long i = 0; i < scale; i++) magnitude *= 10;
        long signed = negative ? -magnitude : magnitude;
        if (signed < int.MinValue || signed > int.MaxValue) return false;
        result = (int)signed;
        return true;
    }

    // glTF values of the wrong JSON type are corrupt data, not a reason for InvalidOperationException
    private static int JsonInt(JsonElement obj, string name, int fallback)
    {
        if (!obj.TryGetProperty(name, out var value)) return fallback;
        if (!TryGetIntegral(value, out int result))
            throw FormatError.Corrupted($"glTF '{name}' must be a 32-bit integer.");
        return result;
    }

    private static string? JsonString(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.String)
            throw FormatError.Corrupted($"glTF '{name}' must be a string.");
        try
        {
            return value.GetString();
        }
        catch (InvalidOperationException)
        {
            // Invalid UTF-8 or a lone surrogate in an escape is still a string token until it is decoded
            throw FormatError.Corrupted($"glTF '{name}' is not valid UTF-8 text.");
        }
    }

    private static bool JsonBool(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var value)) return false;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw FormatError.Corrupted($"glTF '{name}' must be true or false."),
        };
    }

    private static double JsonNumber(JsonElement value, string what) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double result) && double.IsFinite(result)
            ? result
            : throw FormatError.Corrupted($"glTF {what} must hold finite numbers.");

    /// <summary>A present property must be an array of <paramref name="length"/> finite numbers; null when absent.</summary>
    private static double[]? JsonVector(JsonElement obj, string name, int length, string what)
    {
        if (!obj.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != length)
            throw FormatError.Corrupted($"glTF {what} must be an array of {length} numbers.");
        return value.EnumerateArray().Select(e => JsonNumber(e, what)).ToArray();
    }

    /// <summary>A present index must be an integer from 0 below <paramref name="count"/>; false when absent.</summary>
    private static bool TryIndex(JsonElement obj, string name, int count, string what, out int index)
    {
        index = -1;
        if (!obj.TryGetProperty(name, out var value)) return false;
        if (!TryGetIntegral(value, out index) || index < 0 || index >= count)
            throw FormatError.Corrupted($"glTF {what} index must be an integer from 0 to {count - 1}.");
        return true;
    }

    private static int GetComponentSize(int componentType) => componentType switch
    {
        5120 or 5121 => 1, // BYTE, UNSIGNED_BYTE
        5122 or 5123 => 2, // SHORT, UNSIGNED_SHORT
        5125 or 5126 => 4, // UNSIGNED_INT, FLOAT
        _ => 1
    };

    private static int GetTypeComponentCount(string type) => type switch
    {
        "SCALAR" => 1,
        "VEC2" => 2,
        "VEC3" => 3,
        "VEC4" => 4,
        "MAT2" => 4,
        "MAT3" => 9,
        "MAT4" => 16,
        _ => 1
    };

    // Whether a mesh or node states a morph weight other than zero; weights that are not an array of finite numbers, one
    // for each morph target of the mesh, are corrupt
    private static bool HasNonZeroWeight(JsonElement owner, int targets)
    {
        if (!owner.TryGetProperty("weights", out var weights)) return false;
        if (weights.ValueKind != JsonValueKind.Array)
            throw FormatError.Corrupted("glTF 'weights' must be an array of numbers.");
        if (weights.GetArrayLength() != targets)
            throw FormatError.Corrupted($"glTF 'weights' has {weights.GetArrayLength()} values for {targets} morph targets.");
        bool nonZero = false;
        foreach (var weight in weights.EnumerateArray())
            nonZero |= JsonNumber(weight, "weights") != 0;
        return nonZero;
    }

    // The number of morph targets of a mesh, which every primitive shares: in a mesh with a point primitive, primitives
    // that disagree are corrupt; elsewhere the first primitive's count is taken, as the mesh is not read
    private static int TargetCount(JsonElement mesh)
    {
        if (mesh.ValueKind != JsonValueKind.Object || !mesh.TryGetProperty("primitives", out var primitives) ||
            primitives.ValueKind != JsonValueKind.Array) return 0;
        int? first = null;
        bool disagree = false, points = false;
        foreach (var primitive in primitives.EnumerateArray())
        {
            if (primitive.ValueKind != JsonValueKind.Object) continue;
            int count = primitive.TryGetProperty("targets", out var targets) && targets.ValueKind == JsonValueKind.Array ? targets.GetArrayLength() : 0;
            first ??= count;
            disagree |= count != first;
            points |= primitive.TryGetProperty("mode", out var mode) && TryGetIntegral(mode, out int m) && m == 0;
        }

        if (disagree && points)
            throw FormatError.Corrupted("glTF mesh primitives have different numbers of morph targets.");
        return first ?? 0;
    }

    // The nodes the file's scenes reach through their children, or null where it has no scenes, so that every node counts.
    // A scene or a reached node whose node list is not an array of node indices is corrupt, since it would hide a node
    private static HashSet<int>? ReachableNodes(JsonElement root, JsonElement[] nodes)
    {
        if (!root.TryGetProperty("scenes", out var scenes)) return null;
        if (scenes.ValueKind != JsonValueKind.Array)
            throw FormatError.Corrupted("glTF 'scenes' must be an array.");
        var reached = new HashSet<int>();
        var pending = new Stack<int>();
        void Visit(JsonElement indices, string what)
        {
            if (indices.ValueKind != JsonValueKind.Array)
                throw FormatError.Corrupted($"glTF {what} must be an array of node indices.");
            foreach (var index in indices.EnumerateArray())
            {
                if (!TryGetIntegral(index, out int i) || i < 0 || i >= nodes.Length)
                    throw FormatError.Corrupted($"glTF {what} holds an index that is not a node.");
                if (reached.Add(i)) pending.Push(i);
            }
        }

        foreach (var scene in scenes.EnumerateArray())
        {
            if (RequireObject(scene, "glTF scene").TryGetProperty("nodes", out var sceneNodes)) Visit(sceneNodes, "scene 'nodes'");
        }

        while (pending.TryPop(out int i))
        {
            if (nodes[i].ValueKind == JsonValueKind.Object && nodes[i].TryGetProperty("children", out var children)) Visit(children, "node 'children'");
        }

        return reached;
    }

    private static PclTransform ParseNodeTransform(JsonElement node)
    {
        if (JsonVector(node, "matrix", 16, "node matrix") is { } colMajor)
        {
            // A node holds a matrix or local translation, rotation and scale, not both
            if (node.TryGetProperty("translation", out _) || node.TryGetProperty("rotation", out _) || node.TryGetProperty("scale", out _))
                throw FormatError.Corrupted("glTF node has both a matrix and a translation, rotation or scale.");
            // A node matrix is affine: its last row, the fourth element of each column, is (0, 0, 0, 1); a perspective term
            // would be dropped
            if (colMajor[3] != 0 || colMajor[7] != 0 || colMajor[11] != 0 || colMajor[15] != 1)
                throw FormatError.Corrupted("glTF node matrix is not affine: its last row must be (0, 0, 0, 1).");
            double[] rowMajor = Tiles3dDocument.ColumnMajorToRowMajor(colMajor);
            return new PclTransform { Matrix4x4 = rowMajor };
        }

        PclVector3 translation = PclVector3.Zero;
        PclVector3 scale = PclVector3.One;

        if (JsonVector(node, "translation", 3, "node translation") is { } t)
        {
            translation = new PclVector3(t[0], t[1], t[2]);
        }

        if (JsonVector(node, "scale", 3, "node scale") is { } sc)
        {
            scale = new PclVector3(sc[0], sc[1], sc[2]);
        }

        if (JsonVector(node, "rotation", 4, "node rotation") is { } q)
        {
            // glTF uses a unit quaternion (X,Y,Z,W) and applies scale, rotation, then translation.
            double norm = Math.Sqrt(q[0] * q[0] + q[1] * q[1] + q[2] * q[2] + q[3] * q[3]);
            // A stored rotation is a unit quaternion; a small difference from rounding is normalized, a larger one is corrupt
            if (!double.IsFinite(norm) || Math.Abs(norm - 1) > 1e-3)
                throw FormatError.Corrupted("glTF node rotation must be a unit quaternion.");
            double x = q[0] / norm, y = q[1] / norm, z = q[2] / norm, w = q[3] / norm;

            if (x == 0 && y == 0 && z == 0)
                return new PclTransform { Translation = translation, Scale = scale };

            // PclTransform applies matrices in row-major order. Scale the rotation's columns
            // so both standalone scans and accumulated tile matrices use the same T*R*S.
            return new PclTransform
            {
                Translation = translation,
                Scale = scale,
                Matrix4x4 =
                [
                    (1 - 2 * (y * y + z * z)) * scale.X, 2 * (x * y - z * w) * scale.Y, 2 * (x * z + y * w) * scale.Z, translation.X,
                    2 * (x * y + z * w) * scale.X, (1 - 2 * (x * x + z * z)) * scale.Y, 2 * (y * z - x * w) * scale.Z, translation.Y,
                    2 * (x * z - y * w) * scale.X, 2 * (y * z + x * w) * scale.Y, (1 - 2 * (x * x + y * y)) * scale.Z, translation.Z,
                    0, 0, 0, 1
                ],
            };
        }

        return new PclTransform { Translation = translation, Scale = scale };
    }

    private static PclTransform CombineTransforms(PclTransform parent, PclTransform child)
    {
        if (parent.Matrix4x4 is { Length: 16 } pm)
        {
            double[] cm = child.Matrix4x4 ?? [
                child.Scale.X, 0, 0, child.Translation.X,
                0, child.Scale.Y, 0, child.Translation.Y,
                0, 0, child.Scale.Z, child.Translation.Z,
                0, 0, 0, 1
            ];

            double[] result = new double[16];
            for (int r = 0; r < 4; r++)
            {
                for (int c = 0; c < 4; c++)
                {
                    double sum = 0;
                    for (int k = 0; k < 4; k++)
                        sum += pm[r * 4 + k] * cm[k * 4 + c];
                    result[r * 4 + c] = sum;
                }
            }
            return new PclTransform { Matrix4x4 = result };
        }

        return child;
    }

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
        fs.Position = _binChunkOffset;

        byte[] binData = new byte[_binChunkLength];
        int got = fs.ReadAtLeast(binData, _binChunkLength, throwOnEndOfStream: false);
        if (got < _binChunkLength)
            throw FormatError.Truncated($"glTF binary chunk ({_binChunkLength} bytes expected, got {got})");

        bool applyTransform = options.ApplyTransform && !Transform.IsIdentity;
        var normalTransform = applyTransform && HasNormals ? TileNormalTransform.Create(Transform) : default;
        long yielded = 0;
        for (long i = 0; i < PointCount; i++)
        {
            if (i % step != 0) continue;

            if (!TryDecodePoint(i, binData, out PclPoint pt))
                continue;

            pt = pt with { Index = (ulong)yielded };
            if (applyTransform)
            {
                pt = pt with { Position = Transform.TransformPoint(pt.Position) };
                // A placement can take a finite point past the range of a coordinate; that point has no place to report
                if (!double.IsFinite(pt.Position.X) || !double.IsFinite(pt.Position.Y) || !double.IsFinite(pt.Position.Z))
                    throw FormatError.Corrupted($"glTF point {i} is placed outside the range of a coordinate by its node transform.");
                if (pt.Normal is { } n)
                    pt = pt with { Normal = normalTransform.Apply(n) };
            }

            yield return pt;
            yielded++;
            if (yielded >= targetCount) yield break;
        }
    }

    private bool TryDecodePoint(long index, ReadOnlySpan<byte> bin, out PclPoint point)
    {
        point = default;

        // Position: float vec3
        int posOffset = _posDesc.Offset + (int)(index * _posDesc.Stride);
        float x = BinaryPrimitives.ReadSingleLittleEndian(bin.Slice(posOffset, 4));
        float y = BinaryPrimitives.ReadSingleLittleEndian(bin.Slice(posOffset + 4, 4));
        float z = BinaryPrimitives.ReadSingleLittleEndian(bin.Slice(posOffset + 8, 4));

        if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
            return false;

        var pos = new PclVector3(x, y, z);

        // Color
        PclColor? color = null;
        if (_colDesc != null)
        {
            int colOffset = _colDesc.Offset + (int)(index * _colDesc.Stride);
            color = DecodeColor(bin.Slice(colOffset), _colDesc);
        }

        // Normal
        PclVector3? normal = null;
        if (_normDesc != null)
        {
            int normOffset = _normDesc.Offset + (int)(index * _normDesc.Stride);
            float nx = BinaryPrimitives.ReadSingleLittleEndian(bin.Slice(normOffset, 4));
            float ny = BinaryPrimitives.ReadSingleLittleEndian(bin.Slice(normOffset + 4, 4));
            float nz = BinaryPrimitives.ReadSingleLittleEndian(bin.Slice(normOffset + 8, 4));
            if (float.IsFinite(nx) && float.IsFinite(ny) && float.IsFinite(nz))
            {
                double len = Math.Sqrt(nx * nx + ny * ny + nz * nz);
                normal = len > 0 ? new PclVector3(nx / len, ny / len, nz / len) : new PclVector3(nx, ny, nz);
            }
        }

        // Intensity
        float? intensity = null;
        if (_intDesc != null)
        {
            int intOffset = _intDesc.Offset + (int)(index * _intDesc.Stride);
            intensity = _intDesc.ComponentType switch
            {
                5121 => bin[intOffset],
                5123 => BinaryPrimitives.ReadUInt16LittleEndian(bin.Slice(intOffset, 2)),
                5126 => BinaryPrimitives.ReadSingleLittleEndian(bin.Slice(intOffset, 4)),
                _ => null
            };
        }

        point = new PclPoint(pos, color, intensity, normal);
        return true;
    }

    private static PclColor DecodeColor(ReadOnlySpan<byte> span, AccessorDesc desc)
    {
        bool hasAlpha = desc.Type == "VEC4";
        switch (desc.ComponentType)
        {
            case 5121: // UNSIGNED_BYTE
                {
                    byte r = span[0];
                    byte g = span[1];
                    byte b = span[2];
                    byte a = hasAlpha ? span[3] : (byte)255;
                    return new PclColor(r, g, b, a);
                }
            case 5123: // UNSIGNED_SHORT
                {
                    ushort r16 = BinaryPrimitives.ReadUInt16LittleEndian(span);
                    ushort g16 = BinaryPrimitives.ReadUInt16LittleEndian(span[2..]);
                    ushort b16 = BinaryPrimitives.ReadUInt16LittleEndian(span[4..]);
                    ushort a16 = hasAlpha ? BinaryPrimitives.ReadUInt16LittleEndian(span[6..]) : (ushort)65535;
                    return new PclColor((byte)(r16 * 255 / 65535), (byte)(g16 * 255 / 65535), (byte)(b16 * 255 / 65535), (byte)(a16 * 255 / 65535));
                }
            case 5126: // FLOAT
                {
                    float rf = BinaryPrimitives.ReadSingleLittleEndian(span);
                    float gf = BinaryPrimitives.ReadSingleLittleEndian(span[4..]);
                    float bf = BinaryPrimitives.ReadSingleLittleEndian(span[8..]);
                    float af = hasAlpha ? BinaryPrimitives.ReadSingleLittleEndian(span[12..]) : 1.0f;
                    return new PclColor(
                        (byte)Math.Clamp((int)Math.Round(rf * 255.0f), 0, 255),
                        (byte)Math.Clamp((int)Math.Round(gf * 255.0f), 0, 255),
                        (byte)Math.Clamp((int)Math.Round(bf * 255.0f), 0, 255),
                        (byte)Math.Clamp((int)Math.Round(af * 255.0f), 0, 255));
                }
            default:
                return new PclColor(255, 255, 255, 255);
        }
    }
}
