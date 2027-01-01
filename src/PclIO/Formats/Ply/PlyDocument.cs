using System.Globalization;
using PclIO.Internal;

namespace PclIO.Formats.Ply;

/// <summary>Represents a Stanford polygon file with point cloud data (.ply).</summary>
/// <remarks>
/// <para>
/// Supported: ASCII and binary little and big endian files whose header declares a vertex element; positions from
/// the x, y and z properties, intensity from an intensity property, and normals from nx, ny and nz, by those
/// conventional names in any numeric type. Colour is read from red, green and blue (with alpha when present)
/// only when they are 8-bit integers; a wider or float colour is left unread with a warning. Faces and all other
/// elements are ignored. Points whose coordinates are not finite are not returned.
/// </para>
/// <para>
/// Not read (reported with <see cref="NotSupportedException"/> when the file is opened): files without a vertex
/// element or without x, y and z properties, and vertex elements with list properties.
/// Lists preceding the vertices require integer counts, checked at open for binary files and during ASCII reads.
/// </para>
/// </remarks>
public sealed class PlyDocument : PclDocument
{
    // Bounds for data taken from an untrusted file.
    private const int MaxHeaderLines = 4096;
    private const int MaxLineLength = 1 << 20;
    private const int MaxElements = 1024;
    private const int MaxProperties = 1024;
    private const int MaxVertexStride = 1 << 20;

    /// <inheritdoc />
    public override PclFileKind Kind => PclFileKind.Ply;

    /// <summary>Version string from the format line.</summary>
    public string Version { get; }

    /// <summary>How the vertex data is stored: ascii, binary_little_endian or binary_big_endian.</summary>
    public string Data { get; }

    /// <inheritdoc />
    public override IReadOnlyList<PclScan> Scans => _scans;
    private readonly List<PclScan> _scans = [];

    private PlyDocument(string path, long fileSize, string version, string data)
        : base(path, fileSize)
    {
        Version = version;
        Data = data;
        _metadata["Format"] = "Stanford PLY";
        _metadata["Version"] = version;
        _metadata["Data"] = data;
    }

    /// <summary>Opens a PLY file and locates its vertices, scanning any preceding binary lists.</summary>
    /// <param name="path">Path of the .ply file.</param>
    /// <param name="options">Currently unused; accepted for symmetry with the other readers.</param>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="InvalidDataException">The header is damaged or truncated, or declares sizes outside the file.</exception>
    /// <exception cref="NotSupportedException">The file has no usable positions.</exception>
    public static PlyDocument Open(string path, PclReadOptions? options = null)
    {
        var fi = new FileInfo(path);
        if (!fi.Exists) throw new FileNotFoundException("PLY file not found.", path);

        using var fs = File.OpenRead(path);
        var header = ReadHeader(fs);

        int vertexIndex = Array.FindIndex(header.Elements, e => e.Name.Equals("vertex", StringComparison.Ordinal));
        if (vertexIndex < 0) throw FormatError.Unsupported("PLY file has no vertex element.");
        var vertex = header.Elements[vertexIndex];

        int x = Find(vertex, "x");
        int y = Find(vertex, "y");
        int z = Find(vertex, "z");
        if (x < 0 || y < 0 || z < 0)
            throw FormatError.Unsupported("PLY file has no x, y and z properties.");

        if (vertex.Properties.Any(p => p.IsList))
            throw FormatError.Unsupported("PLY vertex element has list properties.");

        // ASCII leading records are checked when read. Binary lists must be scanned to locate the vertices.
        long vertexDataOffset = header.DataStart;
        long vertexDataLimit = fs.Length;
        bool binary = header.Data != PlyData.Ascii;
        if (binary) vertexDataLimit = ReserveBinaryRecords(vertexDataLimit, vertex);
        bool reservedTrailingBytes = false;
        long leadingAsciiRows = 0;
        bool hasLeadingAsciiList = false;
        foreach (var element in header.Elements.AsSpan(0, vertexIndex))
        {
            if (element.Count == 0) continue;
            if (binary && element.Properties.Any(p => p.IsList))
            {
                if (!reservedTrailingBytes)
                {
                    // A corrupt list must not borrow space from the vertices or the declared suffix.
                    foreach (var trailing in header.Elements.AsSpan(vertexIndex + 1))
                        vertexDataLimit = ReserveBinaryRecords(vertexDataLimit, trailing);
                    reservedTrailingBytes = true;
                }
                if (vertexDataOffset > vertexDataLimit) throw FormatError.Truncated("PLY element before vertices");
                fs.Position = vertexDataOffset;
                SkipBinaryElement(fs, element, vertexDataLimit, header.Data == PlyData.LittleEndian);
                vertexDataOffset = fs.Position;
                continue;
            }
            try
            {
                checked
                {
                    if (!binary)
                    {
                        if (element.Properties.Length > 0) leadingAsciiRows += element.Count;
                        hasLeadingAsciiList |= element.Properties.Any(p => p.IsList);
                    }
                    else vertexDataOffset += element.Count * (long)element.Stride;
                }
            }
            catch (OverflowException)
            {
                throw FormatError.Corrupted("PLY element sizes before vertices overflow.");
            }
        }

        if (binary && vertexDataOffset > vertexDataLimit) throw FormatError.Truncated("vertex data");
        if (reservedTrailingBytes)
        {
            // A suffix can have room for its count prefixes but not for their payloads.
            fs.Position = vertexDataOffset + vertex.Count * vertex.Stride;
            foreach (var trailing in header.Elements.AsSpan(vertexIndex + 1))
            {
                if (trailing.Properties.Any(p => p.IsList))
                    SkipBinaryElement(fs, trailing, fs.Length, header.Data == PlyData.LittleEndian);
                else
                {
                    if (fs.Position > ReserveBinaryRecords(fs.Length, trailing))
                        throw FormatError.Truncated("PLY trailing records");
                    fs.Position += trailing.Count * trailing.Stride;
                }
            }
        }

        long requiredAsciiRows = 0;
        if (hasLeadingAsciiList && vertex.Count > 0)
        {
            try
            {
                foreach (var trailing in header.Elements.AsSpan(vertexIndex + 1))
                    if (trailing.Properties.Length > 0) requiredAsciiRows = checked(requiredAsciiRows + trailing.Count);
                if (requiredAsciiRows > 0)
                    requiredAsciiRows = checked(requiredAsciiRows + vertex.Count + leadingAsciiRows);
            }
            catch (OverflowException)
            {
                throw FormatError.Corrupted("PLY ASCII record counts overflow.");
            }
        }

        var document = new PlyDocument(path, fs.Length, header.Version, header.Data switch
        {
            PlyData.Ascii => "ascii",
            PlyData.LittleEndian => "binary_little_endian",
            _ => "binary_big_endian",
        });

        string name = Path.GetFileNameWithoutExtension(path);
        document._scans.Add(new PlyScan("0", name, vertex.Count, path, header, vertex, vertexDataOffset, requiredAsciiRows, document));
        return document;
    }

    private static long ReserveBinaryRecords(long limit, PlyElement element)
    {
        int minimumStride = element.Stride;
        foreach (var property in element.Properties)
            minimumStride += property.ListCount?.Size ?? 0;
        if (minimumStride == 0) return limit;
        if (element.Count > limit / minimumStride) throw FormatError.Truncated("PLY binary records");
        return limit - element.Count * minimumStride;
    }

    // Consume short fields through the stream buffer; seek over large lists without allocating their payload.
    private static void SkipBinaryElement(FileStream fs, PlyElement element, long limit, bool littleEndian)
    {
        Span<byte> scratch = stackalloc byte[256];
        for (long i = 0; i < element.Count; i++)
        {
            foreach (var property in element.Properties)
            {
                long count = 1;
                if (property.ListCount is { } prefix)
                {
                    if (prefix.IsFloat) throw FormatError.Unsupported("PLY list counts must be integers.");
                    if (limit - fs.Position < prefix.Size) throw FormatError.Truncated("PLY list count");
                    fs.ReadExactly(scratch[..prefix.Size]);
                    count = (long)PlyScan.ReadValue(scratch[..prefix.Size], prefix, littleEndian);
                    if (count < 0) throw FormatError.Corrupted("PLY list count is negative.");
                }

                long bytes = count * property.Size;
                if (bytes > limit - fs.Position) throw FormatError.Truncated("PLY binary element");
                if (bytes <= scratch.Length) fs.ReadExactly(scratch[..(int)bytes]);
                else fs.Position += bytes;
            }
        }
    }

    /// <summary>Adds a warning to the document, once per distinct message.</summary>
    internal void AddWarning(string message)
    {
        lock (_warnings)
        {
            if (!_warnings.Contains(message, StringComparer.Ordinal)) _warnings.Add(message);
        }
    }

    private static int Find(PlyElement element, string name)
    {
        for (int i = 0; i < element.Properties.Length; i++)
            if (element.Properties[i].Name.Equals(name, StringComparison.Ordinal)) return i;
        return -1;
    }

    /// <summary>How the vertex data is stored.</summary>
    internal enum PlyData
    {
        Ascii,
        LittleEndian,
        BigEndian,
    }

    /// <summary>One property: its name, size, kind, signedness, list shape and byte offset in a record.</summary>
    internal sealed record PlyProperty(string Name, int Size, bool IsFloat, bool IsSigned, PlyProperty? ListCount, int Offset = 0)
    {
        internal bool IsList => ListCount != null;
    }

    /// <summary>One element: its name, record count, properties and record stride.</summary>
    internal sealed record PlyElement(string Name, long Count, PlyProperty[] Properties, int Stride);

    /// <summary>The parsed header: everything a read needs.</summary>
    internal sealed record PlyHeader(string Version, PlyData Data, PlyElement[] Elements, long DataStart);

    // Reads the ASCII header up to end_header: ply first, then the format line, then elements, properties
    // and comments in any order. Returns the header and the offset where the data starts.
    private static PlyHeader ReadHeader(FileStream fs)
    {
        PlyData? data = null;
        var elements = new List<PlyElement>();
        PlyElementBuilder? current = null;
        int lines = 0;

        string first = ReadHeaderLine(fs);
        if (!first.Equals("ply", StringComparison.Ordinal)) throw FormatError.Corrupted("not a PLY file, signature mismatch.");

        while (true)
        {
            if (++lines > MaxHeaderLines) throw FormatError.Corrupted("PLY header has too many lines.");
            string line = ReadHeaderLine(fs);
            if (line.Length == 0 || line.StartsWith("comment", StringComparison.Ordinal)) continue;
            if (line.StartsWith("obj_info", StringComparison.Ordinal)) continue;

            if (line.Equals("end_header", StringComparison.Ordinal)) break;

            if (HasKeyword(line, "format"))
            {
                if (data != null) throw FormatError.Corrupted("PLY header names the format twice.");
                string[] parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length != 3) throw FormatError.Corrupted("PLY format line needs a value and a version.");
                if (!parts[2].Equals("1.0", StringComparison.Ordinal))
                    throw FormatError.Unsupported($"PLY version {parts[2]} is not supported; version 1.0 is read.");
                data = parts[1] switch
                {
                    "ascii" => PlyData.Ascii,
                    "binary_little_endian" => PlyData.LittleEndian,
                    "binary_big_endian" => PlyData.BigEndian,
                    _ => throw FormatError.Corrupted($"PLY data type '{parts[1]}' is not ascii or binary."),
                };

                continue;
            }

            if (HasKeyword(line, "element"))
            {
                if (data == null) throw FormatError.Corrupted("PLY element comes before the format line.");
                string[] parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length != 3) throw FormatError.Corrupted("PLY element line needs a name and a count.");
                if (elements.Count >= MaxElements) throw FormatError.Corrupted("PLY header declares too many elements.");
                if (!long.TryParse(parts[2], System.Globalization.NumberStyles.None,
                    CultureInfo.InvariantCulture, out long count) || count < 0)
                    throw FormatError.Corrupted($"PLY element count '{parts[2]}' is not a count.");
                current = new PlyElementBuilder(parts[1]);
                elements.Add(current.ToElement(count));
                continue;
            }

            if (HasKeyword(line, "property"))
            {
                if (current == null) throw FormatError.Corrupted("PLY property comes before any element.");
                current.Add(ParseProperty(line));
                elements[^1] = current.ToElement(elements[^1].Count);
                continue;
            }

            throw FormatError.Corrupted($"PLY header line '{line}' is not recognised.");
        }

        if (data == null) throw FormatError.Corrupted("PLY header misses the format line.");
        return new PlyHeader("1.0", data.Value, [.. elements], fs.Position);
    }

    // A header keyword followed by a space or a tab, as the words of a line are split
    internal static bool HasKeyword(string line, string keyword) =>
        line.Length > keyword.Length && line.StartsWith(keyword, StringComparison.Ordinal) && line[keyword.Length] is ' ' or '\t';

    // One property line: a scalar type and name, or a list with count and item types.
    private static PlyProperty ParseProperty(string line)
    {
        string[] parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (parts is ["property", "list", _, _, _])
        {
            int countSize = ScalarSize(parts[2]);
            int itemSize = ScalarSize(parts[3]);
            if (countSize == 0 || itemSize == 0)
                throw FormatError.Corrupted($"PLY list property '{line}' has an unknown type.");
            var count = new PlyProperty(parts[4], countSize, IsFloatType(parts[2]), IsSignedType(parts[2]), null);
            return new PlyProperty(parts[4], itemSize, IsFloatType(parts[3]), IsSignedType(parts[3]), count);
        }

        if (parts is ["property", _, _])
        {
            int size = ScalarSize(parts[1]);
            if (size == 0) throw FormatError.Corrupted($"PLY property type '{parts[1]}' is not supported.");
            return new PlyProperty(parts[2], size, IsFloatType(parts[1]), IsSignedType(parts[1]), null);
        }

        throw FormatError.Corrupted($"PLY property line '{line}' is not recognised.");
    }

    // The byte size of a scalar type, with the common fixed-width aliases; 0 for anything else.
    private static int ScalarSize(string type) => type switch
    {
        "char" or "int8" => 1,
        "uchar" or "uint8" => 1,
        "short" or "int16" => 2,
        "ushort" or "uint16" => 2,
        "int" or "int32" => 4,
        "uint" or "uint32" => 4,
        "float" or "float32" => 4,
        "double" or "float64" => 8,
        _ => 0,
    };

    private static bool IsFloatType(string type) => type is "float" or "float32" or "double" or "float64";

    private static bool IsSignedType(string type) => type is "char" or "int8" or "short" or "int16" or "int" or "int32";

    private sealed class PlyElementBuilder(string name)
    {
        private readonly List<PlyProperty> _properties = [];

        public void Add(PlyProperty property)
        {
            if (_properties.Count >= MaxProperties) throw FormatError.Corrupted("PLY element declares too many properties.");
            if (_properties.Any(p => p.Name.Equals(property.Name, StringComparison.Ordinal)))
                throw FormatError.Corrupted($"PLY property '{property.Name}' is declared twice.");
            _properties.Add(property);
        }

        public PlyElement ToElement(long count)
        {
            var properties = new PlyProperty[_properties.Count];
            int offset = 0;
            for (int i = 0; i < _properties.Count; i++)
            {
                var property = _properties[i];
                properties[i] = property with { Offset = offset };
                if (!property.IsList)
                {
                    offset += property.Size;
                    if (offset < 0 || offset > MaxVertexStride)
                        throw FormatError.Corrupted("PLY properties declare more bytes than can be counted.");
                }
            }

            return new PlyElement(name, count, properties, offset);
        }
    }

    // One ASCII header line without its line break; the file position ends after the break.
    private static string ReadHeaderLine(FileStream fs)
    {
        var bytes = new List<byte>(128);
        while (true)
        {
            int b = fs.ReadByte();
            if (b < 0) throw FormatError.Truncated("PLY header");
            if (b == '\n') break;
            if (b != '\r')
            {
                if (b > 127) throw FormatError.Corrupted("PLY header is not ASCII.");
                bytes.Add((byte)b);
                if (bytes.Count > MaxLineLength) throw FormatError.Corrupted("PLY header line is too long.");
            }
        }

        return System.Text.Encoding.ASCII.GetString(bytes.ToArray()).TrimEnd(' ', '\t');   // some writers leave blanks there
    }
}

/// <summary>The single scan of a PLY file: its vertex element.</summary>
public sealed class PlyScan : PclScan
{
    // Binary records stream in chunks of at most this many bytes; memory use does not depend on the point count.
    private const int MaxChunkBytes = 64 * 1024;

    /// <inheritdoc />
    public override string Id { get; }

    /// <inheritdoc />
    public override string Name { get; }

    /// <summary>Number of vertices the header declares.</summary>
    public override long PointCount { get; }

    /// <summary>Path of the PLY file.</summary>
    public string FilePath { get; }

    /// <inheritdoc />
    public override bool HasColors { get; }

    /// <inheritdoc />
    public override bool HasIntensities { get; }

    /// <inheritdoc />
    public override bool HasNormals { get; }

    private readonly PlyDocument.PlyHeader _header;
    private readonly PlyDocument.PlyElement _vertex;
    private readonly long _vertexDataOffset;
    private readonly long _requiredAsciiRows;
    private readonly int _x;
    private readonly int _y;
    private readonly int _z;
    private readonly int _red;
    private readonly int _green;
    private readonly int _blue;
    private readonly int _alpha;
    private readonly int _intensity;
    private readonly int _normalX;
    private readonly int _normalY;
    private readonly int _normalZ;

    internal PlyScan(string id, string name, long pointCount, string filePath,
        PlyDocument.PlyHeader header, PlyDocument.PlyElement vertex, long vertexDataOffset, long requiredAsciiRows,
        PlyDocument? document = null)
    {
        Id = id;
        Name = name;
        PointCount = pointCount;
        FilePath = filePath;
        _header = header;
        _vertex = vertex;
        _vertexDataOffset = vertexDataOffset;
        _requiredAsciiRows = requiredAsciiRows;
        _x = Find("x");
        _y = Find("y");
        _z = Find("z");
        _red = Find("red");
        _green = Find("green");
        _blue = Find("blue");
        _alpha = Find("alpha");
        _intensity = Find("intensity");
        _normalX = Find("nx");
        _normalY = Find("ny");
        _normalZ = Find("nz");

        var props = vertex.Properties;
        bool ByteChannel(int i) => i >= 0 && props[i].Size == 1 && !props[i].IsFloat;
        HasColors = _red >= 0 && _green >= 0 && _blue >= 0 && ByteChannel(_red) && ByteChannel(_green) && ByteChannel(_blue) &&
            (_alpha < 0 || ByteChannel(_alpha));
        HasIntensities = _intensity >= 0;
        HasNormals = _normalX >= 0 && _normalY >= 0 && _normalZ >= 0;

        // Colour is read only from 8-bit integer channels; a wider or float colour is left unread, and the drop
        // is reported so it is not silent.
        if ((_red >= 0 || _green >= 0 || _blue >= 0) && !HasColors)
            document?.AddWarning("PLY colour is not stored as 8-bit integers; colour is not read.");
    }

    private int Find(string name)
    {
        for (int i = 0; i < _vertex.Properties.Length; i++)
            if (_vertex.Properties[i].Name.Equals(name, StringComparison.Ordinal)) return i;
        return -1;
    }

    /// <summary>Streams the vertices of the file; faces and other elements are ignored.</summary>
    /// <remarks>
    /// Vertices whose coordinates are not finite are not returned.
    /// <see cref="PclReadOptions.Blocks"/> and <see cref="PclReadOptions.MaxDegreeOfParallelism"/> are ignored:
    /// the vertex stream has no independent blocks to select or decode in parallel.
    /// </remarks>
    /// <exception cref="InvalidDataException">The vertex data or a preceding ASCII record is truncated or malformed.</exception>
    /// <exception cref="NotSupportedException">A preceding ASCII list declares a non-integer count type.</exception>
    public override IEnumerable<PclPoint> ReadPoints(PclReadOptions? options = null) =>
        PclReadOptions.ReadFiltered(options, ReadPointsCore);

    private IEnumerable<PclPoint> ReadPointsCore(PclReadOptions? options)
    {
        options ??= PclReadOptions.Default;
        if (options.MaxPoints == 0) yield break;
        // Unlike binary lists, leading ASCII records have not yet been checked on an empty scan.
        if (PointCount == 0 && _header.Data != PlyDocument.PlyData.Ascii) yield break;
        long targetCount = Math.Min(options.MaxPoints ?? PointCount, PointCount);
        int step = Math.Max(1, options.SubsampleStep);

        using var fs = File.OpenRead(FilePath);
        long yielded = 0;
        var numbers = new double[_vertex.Properties.Length];

        if (_header.Data == PlyDocument.PlyData.Ascii)
        {
            fs.Position = _header.DataStart;
            if (_requiredAsciiRows > 0)
            {
                CheckAsciiRecordCount(fs, _requiredAsciiRows);
                fs.Position = _header.DataStart;
            }
            using var reader = new StreamReader(fs, System.Text.Encoding.ASCII, detectEncodingFromByteOrderMarks: false,
                bufferSize: 65536, leaveOpen: true);
            SkipAsciiLeadingRecords(reader);
            // The limit counts returned points, so a step or skipped vertices read past it.
            for (long i = 0; i < PointCount; i++)
            {
                string? line = reader.ReadLine();
                if (line == null) throw FormatError.Truncated("vertex data");
                if ((i % step) != 0) continue;

                var point = ParseAsciiVertex(line, numbers, out bool valid);
                if (!valid) continue;
                point = point with { Index = (ulong)yielded };
                if (options.ApplyTransform)
                    point = point with { Position = Transform.TransformPoint(point.Position) };

                yield return point;
                yielded++;
                if (yielded >= targetCount) yield break;
            }

            yield break;
        }

        bool littleEndian = _header.Data == PlyDocument.PlyData.LittleEndian;
        int stride = _vertex.Stride;
        int recordsPerChunk = Math.Max(1, MaxChunkBytes / Math.Max(1, stride));
        byte[] chunk = new byte[(long)recordsPerChunk * stride];

        // The open checked that every declared vertex fits the file, so the records past the limit can be read.
        for (long start = 0; start < PointCount; start += recordsPerChunk)
        {
            int want = (int)Math.Min(recordsPerChunk, PointCount - start);
            long byteOffset = _vertexDataOffset + (start * (long)stride);
            if (byteOffset < 0 || want > (fs.Length - byteOffset) / stride)
                throw FormatError.Truncated("vertex data");

            fs.Position = byteOffset;
            fs.ReadExactly(chunk, 0, want * stride);

            for (int i = 0; i < want; i++)
            {
                if ((start + i) % step != 0) continue;
                var point = ParseBinaryVertex(chunk.AsSpan(i * stride, stride), numbers, littleEndian, out bool valid);
                if (!valid) continue;
                point = point with { Index = (ulong)yielded };
                if (options.ApplyTransform)
                    point = point with { Position = Transform.TransformPoint(point.Position) };

                yield return point;
                yielded++;
                if (yielded >= targetCount) yield break;
            }
        }
    }

    // A vertex can match the leading record's schema. Before returning points, check that
    // all declared rows fit when there are records on both sides of the vertices.
    private static void CheckAsciiRecordCount(FileStream fs, long remaining)
    {
        if (remaining > fs.Length - fs.Position) throw FormatError.Truncated("PLY ASCII records");

        Span<byte> buffer = stackalloc byte[4096];
        bool hasValue = false;
        int read;
        while ((read = fs.Read(buffer)) != 0)
        {
            var data = buffer[..read];
            while (!data.IsEmpty)
            {
                int end = data.IndexOfAny((byte)'\r', (byte)'\n');
                var part = end < 0 ? data : data[..end];
                hasValue |= part.ContainsAnyExcept((byte)' ', (byte)'\t');
                if (end < 0) break;
                if (hasValue && --remaining == 0) return;
                hasValue = false;
                data = data[(end + 1)..];
            }
        }

        // CRLF contributes only one nonblank row, even across buffer boundaries.
        if (remaining != 1 || !hasValue) throw FormatError.Truncated("PLY ASCII records");
    }

    // Stay on the current record and consume through the reader's fixed buffer, not a row-sized string.
    private void SkipAsciiLeadingRecords(StreamReader reader)
    {
        Span<char> token = stackalloc char[4096];
        foreach (var element in _header.Elements)
        {
            if (element == _vertex) break;
            for (long row = 0; row < element.Count; row++)
            {
                if (reader.Peek() < 0) throw FormatError.Truncated("PLY element before vertices");
                foreach (var property in element.Properties)
                {
                    long count = property.ListCount is { } prefix ? ReadAsciiListCount(reader, prefix) : 1;
                    for (long i = 0; i < count; i++)
                    {
                        int next = SkipAsciiSeparators(reader);
                        if (IsAsciiRecordEnd(next)) throw WrongLeadingValueCount();
                        int length = 0;
                        do
                        {
                            if (length == token.Length)
                                throw FormatError.Corrupted("PLY value before vertices exceeds 4096 characters.");
                            token[length++] = (char)reader.Read();
                            next = reader.Peek();
                        }
                        while (next is not (' ' or '\t') && !IsAsciiRecordEnd(next));
                        _ = ParseNumber(token[..length], property);
                    }
                }

                int end = SkipAsciiSeparators(reader);
                if (!IsAsciiRecordEnd(end)) throw WrongLeadingValueCount();
                if (end >= 0) reader.Read();
                if (end == '\r' && reader.Peek() == '\n') reader.Read();
            }
        }
    }

    private static long ReadAsciiListCount(StreamReader reader, PlyDocument.PlyProperty prefix)
    {
        if (prefix.IsFloat) throw FormatError.Unsupported("PLY list counts must be integers.");
        int next = SkipAsciiSeparators(reader);
        bool negative = next == '-';
        if (next is '+' or '-')
        {
            reader.Read();
            next = reader.Peek();
        }
        if (next is < '0' or > '9') throw InvalidCount();

        long count = 0;
        long max = IntegerRange(prefix).Max; // PLY count types are at most 32 bits.
        do
        {
            count = count * 10 + (next - '0');
            if (count > max) throw InvalidCount();
            reader.Read();
            next = reader.Peek();
        }
        while (next is >= '0' and <= '9');

        if ((negative && count != 0) || (next is not (' ' or '\t') && !IsAsciiRecordEnd(next)))
            throw InvalidCount();
        return count;

        static InvalidDataException InvalidCount() =>
            FormatError.Corrupted("PLY list count is not a nonnegative integer in its declared range.");
    }

    private static int SkipAsciiSeparators(StreamReader reader)
    {
        int next;
        while ((next = reader.Peek()) is ' ' or '\t') reader.Read();
        return next;
    }

    private static bool IsAsciiRecordEnd(int next) => next is -1 or '\r' or '\n';

    private static InvalidDataException WrongLeadingValueCount() =>
        FormatError.Corrupted("PLY line before vertices holds the wrong number of values.");

    // Parses one ASCII vertex line with exactly one value per property.
    private PclPoint ParseAsciiVertex(ReadOnlySpan<char> line, double[] numbers, out bool valid)
    {
        int index = 0;
        foreach (var property in _vertex.Properties)
        {
            line = TrimSeparators(line);
            if (line.IsEmpty) throw WrongValueCount();

            int end = line.IndexOfAny(' ', '\t');
            if (end < 0) end = line.Length;
            numbers[index++] = ParseNumber(line[..end], property);
            line = line[end..];
        }

        if (!TrimSeparators(line).IsEmpty) throw WrongValueCount();
        return AssemblePoint(numbers, out valid);

        static ReadOnlySpan<char> TrimSeparators(ReadOnlySpan<char> text)
        {
            int start = 0;
            while (start < text.Length && text[start] is ' ' or '\t') start++;
            return text[start..];
        }

        static InvalidDataException WrongValueCount() =>
            FormatError.Corrupted("PLY vertex line holds the wrong number of values.");
    }

    private static double ParseNumber(ReadOnlySpan<char> token, PlyDocument.PlyProperty property)
    {
        if (property.IsFloat)
        {
            if (token.Equals("inf", StringComparison.OrdinalIgnoreCase)) return double.PositiveInfinity;
            if (token.Equals("+inf", StringComparison.OrdinalIgnoreCase)) return double.PositiveInfinity;
            if (token.Equals("-inf", StringComparison.OrdinalIgnoreCase)) return double.NegativeInfinity;
            // Honour the declared scalar width before widening to the point model, as binary reads do.
            if (property.Size == sizeof(float))
            {
                if (float.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out float single))
                    return single;
            }
            else if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
            {
                return value;
            }

            throw FormatError.Corrupted($"PLY value '{token.ToString()}' is not a number.");
        }

        if (!long.TryParse(token, NumberStyles.Integer,
            CultureInfo.InvariantCulture, out long integer))
            throw FormatError.Corrupted($"PLY value '{token.ToString()}' is not an integer.");

        (long min, long max) = IntegerRange(property);
        if (integer < min || integer > max) throw FormatError.Corrupted($"PLY value '{token.ToString()}' does not fit its property.");
        return integer;
    }

    // The value range of an integer property from its width and signedness.
    private static (long Min, long Max) IntegerRange(PlyDocument.PlyProperty property) =>
        (property.Size, property.IsSigned) switch
        {
            (1, true) => (sbyte.MinValue, sbyte.MaxValue),
            (2, true) => (short.MinValue, short.MaxValue),
            (4, true) => (int.MinValue, int.MaxValue),
            (8, true) => (long.MinValue, long.MaxValue),
            (1, false) => (byte.MinValue, byte.MaxValue),
            (2, false) => (ushort.MinValue, ushort.MaxValue),
            (4, false) => (uint.MinValue, uint.MaxValue),
            _ => (long.MinValue, long.MaxValue),
        };

    // Reads one binary vertex: every property in declared order.
    private PclPoint ParseBinaryVertex(ReadOnlySpan<byte> record, double[] numbers, bool littleEndian, out bool valid)
    {
        for (int i = 0; i < _vertex.Properties.Length; i++)
        {
            var property = _vertex.Properties[i];
            numbers[i] = ReadValue(record.Slice(property.Offset, property.Size), property, littleEndian);
        }

        return AssemblePoint(numbers, out valid);
    }

    internal static double ReadValue(ReadOnlySpan<byte> bytes, PlyDocument.PlyProperty property, bool littleEndian)
    {
        if (property.IsFloat)
        {
            if (property.Size == 4)
                return littleEndian ? Bytes.ReadSingleLE(bytes) : System.Buffers.Binary.BinaryPrimitives.ReadSingleBigEndian(bytes);
            return littleEndian ? Bytes.ReadDoubleLE(bytes) : System.Buffers.Binary.BinaryPrimitives.ReadDoubleBigEndian(bytes);
        }

        if (property.IsSigned)
        {
            return property.Size switch
            {
                1 => (sbyte)bytes[0],
                2 => littleEndian ? Bytes.ReadInt16LE(bytes) : System.Buffers.Binary.BinaryPrimitives.ReadInt16BigEndian(bytes),
                4 => littleEndian ? Bytes.ReadInt32LE(bytes) : System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(bytes),
                _ => littleEndian ? Bytes.ReadInt64LE(bytes) : System.Buffers.Binary.BinaryPrimitives.ReadInt64BigEndian(bytes),
            };
        }

        return property.Size switch
        {
            1 => bytes[0],
            2 => littleEndian ? Bytes.ReadUInt16LE(bytes) : System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(bytes),
            4 => littleEndian ? Bytes.ReadUInt32LE(bytes) : System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes),
            _ => (double)(littleEndian ? Bytes.ReadUInt64LE(bytes) : System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(bytes)),
        };
    }

    // Builds a point from the flat values: x, y and z decide validity, the rest fills the channels.
    private PclPoint AssemblePoint(double[] numbers, out bool valid)
    {
        valid = true;
        double x = numbers[_x];
        double y = numbers[_y];
        double z = numbers[_z];
        if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z))
        {
            valid = false;
            return default;
        }

        PclColor? color = null;
        if (HasColors)
        {
            byte alpha = _alpha >= 0 ? ClampByte(numbers[_alpha]) : (byte)255;
            color = new PclColor(ClampByte(numbers[_red]), ClampByte(numbers[_green]), ClampByte(numbers[_blue]), alpha);
        }

        float? intensity = _intensity >= 0 ? (float)numbers[_intensity] : null;

        PclVector3? normal = null;
        if (HasNormals)
        {
            var n = new PclVector3(numbers[_normalX], numbers[_normalY], numbers[_normalZ]);
            if (double.IsFinite(n.X) && double.IsFinite(n.Y) && double.IsFinite(n.Z)) normal = n;
        }

        return new PclPoint(new PclVector3(x, y, z), Color: color, Intensity: intensity, Normal: normal);
    }

    private static byte ClampByte(double value)
    {
        if (double.IsNaN(value)) return 0;
        if (value <= 0) return 0;
        if (value >= 255) return 255;
        return (byte)Math.Round(value);
    }
}
