using System.Globalization;
using PclIO.Internal;

namespace PclIO.Formats.Pts;

/// <summary>Represents a Leica Cyclone point cloud exchange file (.pts).</summary>
/// <remarks>
/// <para>
/// Supported: ASCII text point clouds with or without an initial point count line. Point records are
/// whitespace-separated numbers: 3 columns (XYZ), 4 columns (XYZ and intensity), 6 columns (XYZ and RGB colour,
/// or XYZ and unit normals), 7 columns (XYZ, intensity and RGB colour, or XYZ, intensity and unit normals),
/// 8 columns (XYZ, intensity, RGB and alpha), 9 columns (XYZ, RGB and normals) or 10 columns (XYZ, intensity,
/// RGB and normals). Points whose coordinates are not finite are skipped. A file of several sections, each a count
/// line followed by its points (as Cyclone writes one section per scan), is read as one scan per section.
/// </para>
/// <para>
/// Not read (reported with <see cref="InvalidDataException"/>): files with malformed or negative counts,
/// lines with unsupported column counts or mismatched column counts, non-numeric values, or files that end
/// before the declared point count is satisfied.
/// </para>
/// </remarks>
public sealed class PtsDocument : PclDocument
{
    internal const int MaxLineLength = 1 << 20;

    /// <summary>The most sections a file may have; each becomes a scan, an empty one too.</summary>
    internal const int MaxSections = 10_000;

    /// <inheritdoc />
    public override PclFileKind Kind => PclFileKind.Pts;

    /// <summary>
    /// Number of columns per point line of the first section (the <c>Columns</c> metadata entry says the same). In a
    /// file of several sections, each scan's <c>Properties["Columns"]</c> entry gives the layout of its own section.
    /// </summary>
    public int Columns => _header.Columns;

    /// <summary>True when the file begins with an explicit point count line.</summary>
    public bool HasCountHeader => _header.HasCountHeader;

    /// <summary>The declared point count from the count lines of all sections, or -1 when the count line is absent.</summary>
    public long DeclaredPointCount { get; }

    /// <inheritdoc />
    public override IReadOnlyList<PclScan> Scans => _scans;
    private readonly List<PclScan> _scans = [];

    private readonly PtsHeader _header;

    private PtsDocument(string path, long fileSize, List<PtsHeader> sections, List<string> warnings)
        : base(path, fileSize)
    {
        var header = sections[0];
        _header = header;
        DeclaredPointCount = header.HasCountHeader ? sections.Sum(section => section.DeclaredPointCount) : -1;
        _metadata["Format"] = "Leica PTS";
        _metadata["Columns"] = header.Columns.ToString(CultureInfo.InvariantCulture);
        if (header.HasCountHeader)
            _metadata["DeclaredPoints"] = DeclaredPointCount.ToString(CultureInfo.InvariantCulture);
        _warnings.AddRange(warnings);

        string name = Path.GetFileNameWithoutExtension(path);
        for (int i = 0; i < sections.Count; i++)
        {
            string scanName = sections.Count == 1 ? name : $"{name} ({i + 1})";
            _scans.Add(new PtsScan(i.ToString(CultureInfo.InvariantCulture), scanName, sections[i].EffectivePointCount,
                path, sections[i], this));
        }
    }

    /// <summary>Opens a PTS point cloud file and inspects its structure.</summary>
    /// <param name="path">Path of the .pts file.</param>
    /// <param name="options">Read options; with <see cref="PclReadOptions.Strict"/>, lines after the declared points that start no section fail the open instead of adding a warning.</param>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="InvalidDataException">The file is malformed, truncated or declares an impossible count.</exception>
    /// <exception cref="NotSupportedException">The point layout is not supported.</exception>
    public static PtsDocument Open(string path, PclReadOptions? options = null)
    {
        var fi = new FileInfo(path);
        if (!fi.Exists) throw new FileNotFoundException("PTS file not found.", path);

        using var fs = OpenUnbuffered(path);
        var warnings = new List<string>();
        using var lines = PtsLineSource.Open(fs, 0);
        var sections = ReadSections(lines, fi.Length, options?.Strict ?? false, warnings);
        return new PtsDocument(path, fi.Length, sections, warnings);
    }

    // PtsLineSource buffers and stops at a section's end; a buffer in the file stream would read ahead past it
    internal static FileStream OpenUnbuffered(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1);

    private static List<PtsHeader> ReadSections(PtsLineSource reader, long fileLength, bool strict, List<string> warnings)
    {
        long lineIndex = 0;
        string? firstNonEmpty = NextNonEmptyLine(reader, ref lineIndex);
        if (firstNonEmpty == null)
            throw FormatError.Truncated("PTS header");

        Span<Range> ranges = stackalloc Range[16];
        if (!TryParseCountLine(firstNonEmpty, ranges, lineIndex, out long count))
        {
            // Headerless PTS: count all non-empty lines to find the point count.
            var layout = ReadLayout(firstNonEmpty, ranges, (int)lineIndex, hasCount: false, declaredCount: -1, countLine: 0);
            long countLines = 1 + reader.CountNonEmptyLines(ref lineIndex);
            return [layout with { EffectivePointCount = countLines }];
        }

        // One or more sections, each a count line and its points. A point record has at least three numbers, so a
        // line with one integer after the declared points of a section starts the next section.
        var sections = new List<PtsHeader>();
        long declaredTotal = 0;
        long countLine = lineIndex;
        long pointsOffset = reader.Offset;
        while (true)
        {
            if (count < 0)
                throw FormatError.Corrupted("PTS point count cannot be negative.");

            // A point record requires at least 5 bytes (e.g. "0 0 0\n"); compared before adding, so it cannot wrap.
            if (count > fileLength / 5 - declaredTotal)
                throw FormatError.Corrupted("Declared PTS point count exceeds the physical capacity of the file.");
            declaredTotal += count;

            // Each section becomes a scan, an empty one too, so their number is bounded apart from the points
            if (sections.Count == MaxSections)
                throw FormatError.Unsupported($"PTS file has more than {MaxSections} sections.");

            if (count == 0)
            {
                // An empty section has no row to take a layout from; it gets the layout of an empty file
                sections.Add(new PtsHeader(
                    HasCountHeader: true,
                    DeclaredPointCount: 0,
                    EffectivePointCount: 0,
                    Columns: 7,
                    HasColors: false,
                    HasIntensities: false,
                    HasNormals: false,
                    NormalsAt: -1,
                    IntensityAt: -1,
                    ColorAt: -1,
                    AlphaAt: -1,
                    CountLine: countLine,
                    PointsOffset: pointsOffset,
                    PointsEnd: pointsOffset));
            }
            else
            {
                string? firstPointLine = NextNonEmptyLine(reader, ref lineIndex)
                    ?? throw FormatError.Truncated("PTS points");
                var layout = ReadLayout(firstPointLine, ranges, (int)lineIndex, hasCount: true, declaredCount: count, countLine);
                sections.Add(layout with { PointsOffset = pointsOffset });

                // The rows are only weighed here, in the buffer; the point reader parses the ones it is asked for. A
                // lone integer before the declared points are all there is the next section's count, so this
                // section's count is too large; any other bad row is left to the point reader.
                long seen = 1 + reader.SkipPointLines(count - 1, ref lineIndex, out bool countShaped);
                if (countShaped)
                    throw FormatError.Corrupted(
                        $"PTS line {lineIndex + 1} holds a single number inside the section that line {countLine} declares to have {count} points.");
                if (seen < count)
                    break; // truncated; reported when the section is read

                // A scan reads its own lines and no further
                sections[^1] = sections[^1] with { PointsEnd = reader.Offset };
            }

            // No point read comes to a row past the declared points, so it is weighed like the rows before it, without
            // the length limit; only a count line is read
            long extra = reader.SkipPointLines(1, ref lineIndex, out bool countFollows);
            if (!countFollows)
            {
                if (extra == 0)
                    break;
                // Strict reads fail where a default read would warn and leave data out
                if (strict)
                    throw FormatError.Corrupted($"PTS line {lineIndex} follows the declared points and starts no section.");
                warnings.Add($"PTS lines from line {lineIndex} on follow the declared points and are not read.");
                break;
            }
            TryParseCountLine(NextNonEmptyLine(reader, ref lineIndex)!, ranges, lineIndex, out count);
            countLine = lineIndex;
            pointsOffset = reader.Offset;
        }

        return sections;
    }

    internal static string? NextNonEmptyLine(PtsLineSource reader, ref long lineIndex)
    {
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            lineIndex++;
            if (line.Length > MaxLineLength)
                throw FormatError.Corrupted($"PTS line {lineIndex} exceeds maximum length.");
            if (!string.IsNullOrWhiteSpace(line))
                return line.Trim();
        }
        return null;
    }

    // A count line holds one integer. An integer too large for a count is an error, not a line of some other kind.
    private static bool TryParseCountLine(string line, Span<Range> ranges, long lineIndex, out long count)
    {
        count = 0;
        if (SplitTokens(line.AsSpan(), ranges) != 1) return false;
        if (long.TryParse(line.AsSpan(), NumberStyles.Integer, CultureInfo.InvariantCulture, out count)) return true;

        ReadOnlySpan<char> digits = line.AsSpan();
        if (digits.Length > 0 && digits[0] is '+' or '-') digits = digits[1..];
        if (digits.Length > 0 && !digits.ContainsAnyExceptInRange('0', '9'))
            throw FormatError.Corrupted($"PTS point count on line {lineIndex} is out of range.");
        return false;
    }

    private static PtsHeader ReadLayout(string firstPointLine, Span<Range> ranges, int pointLineIndex, bool hasCount,
        long declaredCount, long countLine)
    {
        int columns = SplitTokens(firstPointLine.AsSpan(), ranges);
        if (columns is not (3 or 4 or 6 or 7 or 8 or 9 or 10))
            throw FormatError.Unsupported($"PTS column count {columns} is not supported; expected 3, 4, 6, 7, 8, 9 or 10 columns.");

        DetermineLayout(firstPointLine.AsSpan(), ranges, columns, pointLineIndex,
            out bool hasColors, out bool hasIntensities, out bool hasNormals,
            out int intensityAt, out int colorAt, out int alphaAt, out int normalsAt);

        return new PtsHeader(
            HasCountHeader: hasCount,
            DeclaredPointCount: declaredCount,
            EffectivePointCount: declaredCount,
            Columns: columns,
            HasColors: hasColors,
            HasIntensities: hasIntensities,
            HasNormals: hasNormals,
            NormalsAt: normalsAt,
            IntensityAt: intensityAt,
            ColorAt: colorAt,
            AlphaAt: alphaAt,
            CountLine: countLine,
            PointsOffset: -1);
    }

    private static void DetermineLayout(ReadOnlySpan<char> span, ReadOnlySpan<Range> ranges, int columns, int lineNumber,
        out bool hasColors, out bool hasIntensities, out bool hasNormals,
        out int intensityAt, out int colorAt, out int alphaAt, out int normalsAt)
    {
        hasColors = false;
        hasIntensities = false;
        hasNormals = false;
        intensityAt = -1;
        colorAt = -1;
        alphaAt = -1;
        normalsAt = -1;

        // Verify that X, Y, Z coordinates parse as valid numbers.
        if (!double.TryParse(span[ranges[0]], NumberStyles.Float, CultureInfo.InvariantCulture, out _) ||
            !double.TryParse(span[ranges[1]], NumberStyles.Float, CultureInfo.InvariantCulture, out _) ||
            !double.TryParse(span[ranges[2]], NumberStyles.Float, CultureInfo.InvariantCulture, out _))
        {
            throw FormatError.Corrupted($"Invalid coordinate values on PTS line {lineNumber}.");
        }

        switch (columns)
        {
            case 3:
                // X Y Z
                break;

            case 4:
                // X Y Z Intensity
                if (!float.TryParse(span[ranges[3]], NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                    throw FormatError.Corrupted($"Invalid intensity value on PTS line {lineNumber}.");
                hasIntensities = true;
                intensityAt = 3;
                break;

            case 6:
                // Either X Y Z R G B or X Y Z Nx Ny Nz.
                // If any of the remaining 3 tokens is negative, they are normals, not RGB colours.
                if (!double.TryParse(span[ranges[3]], NumberStyles.Float, CultureInfo.InvariantCulture, out double c3) ||
                    !double.TryParse(span[ranges[4]], NumberStyles.Float, CultureInfo.InvariantCulture, out double c4) ||
                    !double.TryParse(span[ranges[5]], NumberStyles.Float, CultureInfo.InvariantCulture, out double c5))
                {
                    throw FormatError.Corrupted($"Invalid values on PTS line {lineNumber}.");
                }

                if (c3 < 0 || c4 < 0 || c5 < 0)
                {
                    hasNormals = true;
                    normalsAt = 3;
                }
                else
                {
                    hasColors = true;
                    colorAt = 3;
                }
                break;

            case 7:
                // Standard Leica Cyclone PTS: X Y Z Intensity R G B
                if (!float.TryParse(span[ranges[3]], NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                    throw FormatError.Corrupted($"Invalid intensity value on PTS line {lineNumber}.");
                if (!double.TryParse(span[ranges[4]], NumberStyles.Float, CultureInfo.InvariantCulture, out double c4_7) ||
                    !double.TryParse(span[ranges[5]], NumberStyles.Float, CultureInfo.InvariantCulture, out double c5_7) ||
                    !double.TryParse(span[ranges[6]], NumberStyles.Float, CultureInfo.InvariantCulture, out double c6_7))
                {
                    throw FormatError.Corrupted($"Invalid values on PTS line {lineNumber}.");
                }

                hasIntensities = true;
                intensityAt = 3;
                if (c4_7 < 0 || c5_7 < 0 || c6_7 < 0)
                {
                    hasNormals = true;
                    normalsAt = 4;
                }
                else
                {
                    hasColors = true;
                    colorAt = 4;
                }
                break;

            case 8:
                // X Y Z Intensity R G B Alpha
                if (!float.TryParse(span[ranges[3]], NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                    throw FormatError.Corrupted($"Invalid intensity value on PTS line {lineNumber}.");
                if (!double.TryParse(span[ranges[4]], NumberStyles.Float, CultureInfo.InvariantCulture, out _) ||
                    !double.TryParse(span[ranges[5]], NumberStyles.Float, CultureInfo.InvariantCulture, out _) ||
                    !double.TryParse(span[ranges[6]], NumberStyles.Float, CultureInfo.InvariantCulture, out _) ||
                    !double.TryParse(span[ranges[7]], NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                {
                    throw FormatError.Corrupted($"Invalid color values on PTS line {lineNumber}.");
                }

                hasIntensities = true;
                intensityAt = 3;
                hasColors = true;
                colorAt = 4;
                alphaAt = 7;
                break;

            case 9:
                // X Y Z R G B Nx Ny Nz
                if (!double.TryParse(span[ranges[3]], NumberStyles.Float, CultureInfo.InvariantCulture, out _) ||
                    !double.TryParse(span[ranges[4]], NumberStyles.Float, CultureInfo.InvariantCulture, out _) ||
                    !double.TryParse(span[ranges[5]], NumberStyles.Float, CultureInfo.InvariantCulture, out _) ||
                    !double.TryParse(span[ranges[6]], NumberStyles.Float, CultureInfo.InvariantCulture, out _) ||
                    !double.TryParse(span[ranges[7]], NumberStyles.Float, CultureInfo.InvariantCulture, out _) ||
                    !double.TryParse(span[ranges[8]], NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                {
                    throw FormatError.Corrupted($"Invalid values on PTS line {lineNumber}.");
                }

                hasColors = true;
                colorAt = 3;
                hasNormals = true;
                normalsAt = 6;
                break;

            case 10:
                // X Y Z Intensity R G B Nx Ny Nz
                if (!float.TryParse(span[ranges[3]], NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                    throw FormatError.Corrupted($"Invalid intensity value on PTS line {lineNumber}.");
                if (!double.TryParse(span[ranges[4]], NumberStyles.Float, CultureInfo.InvariantCulture, out _) ||
                    !double.TryParse(span[ranges[5]], NumberStyles.Float, CultureInfo.InvariantCulture, out _) ||
                    !double.TryParse(span[ranges[6]], NumberStyles.Float, CultureInfo.InvariantCulture, out _) ||
                    !double.TryParse(span[ranges[7]], NumberStyles.Float, CultureInfo.InvariantCulture, out _) ||
                    !double.TryParse(span[ranges[8]], NumberStyles.Float, CultureInfo.InvariantCulture, out _) ||
                    !double.TryParse(span[ranges[9]], NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                {
                    throw FormatError.Corrupted($"Invalid values on PTS line {lineNumber}.");
                }

                hasIntensities = true;
                intensityAt = 3;
                hasColors = true;
                colorAt = 4;
                hasNormals = true;
                normalsAt = 7;
                break;
        }
    }

    internal static int SplitTokens(ReadOnlySpan<char> line, Span<Range> ranges)
    {
        int count = 0;
        int length = line.Length;
        int i = 0;
        while (i < length)
        {
            while (i < length && (line[i] == ' ' || line[i] == '\t')) i++;
            if (i >= length) break;
            int start = i;
            while (i < length && line[i] != ' ' && line[i] != '\t') i++;
            if (count < ranges.Length)
            {
                ranges[count] = start..i;
            }
            count++;
        }
        return count;
    }

    internal static byte ClampByte(double value)
    {
        if (double.IsNaN(value) || value <= 0) return 0;
        if (value >= 255) return 255;
        return (byte)Math.Round(value);
    }

    internal sealed record PtsHeader(
        bool HasCountHeader,
        long DeclaredPointCount,
        long EffectivePointCount,
        int Columns,
        bool HasColors,
        bool HasIntensities,
        bool HasNormals,
        int NormalsAt,
        int IntensityAt,
        int ColorAt,
        int AlphaAt,
        long CountLine,
        long PointsOffset,
        long PointsEnd = -1);
}

/// <summary>
/// Lines of a PTS file with the byte offset after each, so that a section can be read from where it starts. The
/// encoding is UTF-8 unless a byte order mark names UTF-16 or UTF-32, in either byte order, as StreamReader takes
/// them; lines end at LF, CRLF or CR.
/// </summary>
internal sealed class PtsLineSource : IDisposable
{
    private readonly Stream _stream;
    private readonly System.Text.Encoding _encoding;
    private readonly int _unit;
    private readonly bool _bigEndian;
    private readonly long _end;
    private byte[] _buffer;
    private int _length;
    private int _position;
    private long _bufferStart;
    private byte[] _line;

    private PtsLineSource(Stream stream, long offset, long end, System.Text.Encoding encoding, int unit, bool bigEndian)
    {
        _stream = stream;
        _encoding = encoding;
        _unit = unit;
        _bigEndian = bigEndian;
        _bufferStart = offset;
        _end = Math.Max(offset, end);
        // A short section needs only a small buffer; a pooled one is shared between scans
        _buffer = System.Buffers.ArrayPool<byte>.Shared.Rent((int)Math.Clamp(_end - offset, 256, 65536));
        _line = System.Buffers.ArrayPool<byte>.Shared.Rent(256);
        stream.Position = offset;
    }

    /// <summary>The byte offset just after the last line returned.</summary>
    public long Offset => _bufferStart + _position;

    /// <summary>
    /// Opens the file at <paramref name="offset"/>, which is 0 or an <see cref="Offset"/> this type gave, and reads no
    /// further than <paramref name="end"/>, an <see cref="Offset"/> too, or to the end of the stream when it is null.
    /// </summary>
    public static PtsLineSource Open(Stream stream, long offset, long? end = null)
    {
        stream.Position = 0;
        Span<byte> bom = stackalloc byte[4];
        int got = stream.ReadAtLeast(bom, 4, throwOnEndOfStream: false);
        bom = bom[..got];

        (System.Text.Encoding encoding, int unit, bool bigEndian, int bomLength) =
            bom.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE, 0, 0]) ? (new System.Text.UTF32Encoding(false, false), 4, false, 4) :
            bom.StartsWith((ReadOnlySpan<byte>)[0, 0, 0xFE, 0xFF]) ? (new System.Text.UTF32Encoding(true, false), 4, true, 4) :
            bom.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]) ? (new System.Text.UnicodeEncoding(false, false), 2, false, 2) :
            bom.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]) ? (new System.Text.UnicodeEncoding(true, false), 2, true, 2) :
            bom.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? ((System.Text.Encoding)new System.Text.UTF8Encoding(false), 1, false, 3) :
            (new System.Text.UTF8Encoding(false), 1, false, 0);

        long start = Math.Max(offset, bomLength);
        return new PtsLineSource(stream, start, end ?? stream.Length, encoding, unit, bigEndian);
    }

    /// <summary>
    /// The next line without its terminator, or null at the end. Bytes at the end that do not make a whole code
    /// unit are decoded as a replacement character, as StreamReader does, so that the line fails to parse.
    /// </summary>
    public string? ReadLine()
    {
        int lineLength = 0;
        bool sawAny = false;
        while (true)
        {
            if (_length - _position < _unit && !Fill())
            {
                int left = _length - _position;
                if (left > 0)
                {
                    Append(_position, left, ref lineLength);
                    _position = _length;
                    return Finish(lineLength);
                }
                return lineLength == 0 && !sawAny ? null : Finish(lineLength);
            }

            sawAny = true;
            int start = _position;
            int stop = FindTerminator(start, out int terminator);
            if (stop < 0)
            {
                // No terminator in what is buffered: keep the whole code units and read on
                int whole = (_length - start) / _unit * _unit;
                Append(start, whole, ref lineLength);
                _position = start + whole;
                continue;
            }

            // The common case, a line wholly in the buffer, is decoded from it without a copy
            string line = lineLength == 0
                ? Decode(_buffer, start, stop - start)
                : FinishWith(start, stop - start, ref lineLength);
            _position = stop + _unit;
            if (terminator == '\r' && (_length - _position >= _unit || Fill()) && _length - _position >= _unit &&
                CodeUnit(_position) == '\n')
            {
                _position += _unit;
            }
            return line;
        }
    }

    /// <summary>
    /// Counts the lines left that are not blank, checking their length as <see cref="PtsDocument.NextNonEmptyLine"/>
    /// does. A line inside the buffer is weighed there, code unit by code unit, without being decoded.
    /// </summary>
    public long CountNonEmptyLines(ref long lineIndex)
    {
        long count = 0;
        while (true)
        {
            if (_length - _position < _unit && !Fill())
            {
                // What is left is less than a code unit, read as a line of its own
                if (PtsDocument.NextNonEmptyLine(this, ref lineIndex) != null) count++;
                return count;
            }

            int stop = FindTerminator(_position, out int terminator);
            if (stop < 0 || (stop - _position) / _unit > PtsDocument.MaxLineLength / 2)
            {
                // A line across the buffer's end, or a long one, is read as a whole
                if (PtsDocument.NextNonEmptyLine(this, ref lineIndex) == null) return count;
                count++;
                continue;
            }

            lineIndex++;
            if (!IsBlank(_position, stop)) count++;

            _position = stop + _unit;
            if (terminator == '\r' && (_length - _position >= _unit || Fill()) && _length - _position >= _unit &&
                CodeUnit(_position) == '\n')
            {
                _position += _unit;
            }
        }
    }

    /// <summary>
    /// Skips up to <paramref name="count"/> lines that are not blank and returns how many it skipped. Each line is
    /// weighed as it passes through the buffer, a long one piece by piece, without being kept or decoded into a
    /// string, so a line longer than the point reader takes is left for that reader to report if it reaches it. It
    /// stops early before a line that holds one integer, with <paramref name="countShaped"/> set;
    /// <paramref name="lineIndex"/> and <see cref="Offset"/> then still stand before that line.
    /// </summary>
    public long SkipPointLines(long count, ref long lineIndex, out bool countShaped)
    {
        countShaped = false;
        long seen = 0;
        while (seen < count)
        {
            if (_length - _position < _unit) Fill();
            int left = _length - _position;
            if (left == 0) return seen;

            long lineStart = Offset;
            lineIndex++;
            var shape = new LineShape();
            if (left < _unit)
            {
                // Bytes at the end that do not make a whole code unit decode as a replacement character
                shape.Add('\uFFFD');
                _position = _length;
            }
            else
            {
                ResetDecoder();
                while (true)
                {
                    int stop = FindTerminator(_position, out int terminator);
                    int end = stop >= 0 ? stop : _position + (_length - _position) / _unit * _unit;
                    Weigh(ref shape, _position, end, flush: stop >= 0);
                    _position = end;
                    if (stop >= 0)
                    {
                        _position = stop + _unit;
                        if (terminator == '\r' && (_length - _position >= _unit || Fill()) && _length - _position >= _unit &&
                            CodeUnit(_position) == '\n')
                        {
                            _position += _unit;
                        }
                        break;
                    }

                    // No terminator in what is buffered: read on, keeping nothing of the line
                    if (!Fill())
                    {
                        if (_length - _position > 0) shape.Add('\uFFFD');
                        _position = _length;
                        Weigh(ref shape, _position, _position, flush: true);
                        break;
                    }
                }
            }

            if (shape.Blank) continue;
            if (shape.CountShaped)
            {
                countShaped = true;
                lineIndex--;
                Rewind(lineStart);
                return seen;
            }
            seen++;
        }
        return seen;
    }

    // Back to an offset already passed, reading again only if it has left the buffer
    private void Rewind(long offset)
    {
        if (offset >= _bufferStart)
        {
            _position = (int)(offset - _bufferStart);
            return;
        }
        _stream.Position = offset;
        _bufferStart = offset;
        _position = _length = 0;
    }

    /// <summary>What a line looks like so far: blank, one integer with white space around it, or anything else.</summary>
    private struct LineShape
    {
        // 0 leading white space, 1 sign, 2 digits, 3 trailing white space, 4 anything else
        private int _state;

        public readonly bool Blank => _state == 0;
        public readonly bool CountShaped => _state is 2 or 3;
        public readonly bool Settled => _state == 4;

        public void Add(char c)
        {
            bool space = char.IsWhiteSpace(c);
            bool digit = c is >= '0' and <= '9';
            _state = _state switch
            {
                0 => space ? 0 : digit ? 2 : c is '+' or '-' ? 1 : 4,
                1 => digit ? 2 : 4,
                2 => digit ? 2 : space ? 3 : 4,
                3 => space ? 3 : 4,
                _ => 4,
            };
        }
    }

    private System.Text.Decoder? _decoder;

    private void ResetDecoder()
    {
        _decoder?.Reset();
        _pending = false;
    }

    // Adds the code units from start to end to the line's shape: ASCII bytes as they are, anything else through a
    // decoder kept for the line, so a character split between two reads is still read whole
    private void Weigh(ref LineShape shape, int start, int end, bool flush)
    {
        if (shape.Settled) return;
        if (_unit > 1)
        {
            // Code units of UTF-16 and UTF-32 are weighed as they are: no white space or digit is a surrogate or lies
            // past the BMP, so such a unit only makes the line something else
            for (int at = start; at < end; at += _unit)
            {
                int c = CodeUnit(at);
                shape.Add(c > char.MaxValue ? '\uFFFD' : (char)c);
                if (shape.Settled) return;
            }
            return;
        }

        if (_decoder is null || !_pending)
        {
            ReadOnlySpan<byte> bytes = _buffer.AsSpan(start, end - start);
            int other = System.Text.Ascii.IsValid(bytes) ? -1 : bytes.IndexOfAnyInRange((byte)0x80, (byte)0xFF);
            if (other < 0)
            {
                foreach (byte b in bytes)
                {
                    shape.Add((char)b);
                    if (shape.Settled) return;
                }
                return;
            }

            foreach (byte b in bytes[..other]) shape.Add((char)b);
            if (shape.Settled) return;
            start += other;
        }

        _decoder ??= _encoding.GetDecoder();
        Span<char> chars = stackalloc char[256];
        ReadOnlySpan<byte> rest = _buffer.AsSpan(start, end - start);
        bool completed = false;
        while (!completed)
        {
            _decoder.Convert(rest, chars, flush, out int used, out int produced, out completed);
            foreach (char c in chars[..produced])
            {
                shape.Add(c);
                if (shape.Settled) break;
            }
            rest = rest[used..];
            if (shape.Settled) break;
        }
        _pending = !flush && !shape.Settled;
    }

    private bool _pending;

    // Whether the code units from start to stop are all white space, as string.IsNullOrWhiteSpace takes them
    private bool IsBlank(int start, int stop)
    {
        var shape = new LineShape();
        ResetDecoder();
        Weigh(ref shape, start, stop, flush: true);
        return shape.Blank;
    }

    // The byte index of the next LF or CR code unit from start in the buffer, or -1
    private int FindTerminator(int start, out int terminator)
    {
        terminator = 0;
        if (_unit == 1)
        {
            int i = _buffer.AsSpan(start, _length - start).IndexOfAny((byte)'\n', (byte)'\r');
            if (i < 0) return -1;
            terminator = _buffer[start + i];
            return start + i;
        }

        // Whole code units are searched in bulk, for the terminators as they are stored in this byte order
        int units = (_length - start) / _unit;
        var bytes = _buffer.AsSpan(start, units * _unit);
        bool swap = _bigEndian == BitConverter.IsLittleEndian;
        int found;
        if (_unit == 2)
        {
            ushort lf = swap ? System.Buffers.Binary.BinaryPrimitives.ReverseEndianness((ushort)'\n') : '\n';
            ushort cr = swap ? System.Buffers.Binary.BinaryPrimitives.ReverseEndianness((ushort)'\r') : '\r';
            found = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ushort>(bytes).IndexOfAny(lf, cr);
        }
        else
        {
            uint lf = swap ? System.Buffers.Binary.BinaryPrimitives.ReverseEndianness((uint)'\n') : '\n';
            uint cr = swap ? System.Buffers.Binary.BinaryPrimitives.ReverseEndianness((uint)'\r') : '\r';
            found = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(bytes).IndexOfAny(lf, cr);
        }

        if (found < 0) return -1;
        int at = start + found * _unit;
        terminator = CodeUnit(at);
        return at;
    }

    private string Decode(byte[] bytes, int start, int count)
    {
        // A character takes at most four bytes, so a longer run cannot be a line the reader accepts
        if (count > 4 * PtsDocument.MaxLineLength)
            throw FormatError.Corrupted("PTS line exceeds maximum length.");
        return _encoding.GetString(bytes, start, count);
    }

    private void Append(int start, int count, ref int lineLength)
    {
        if (lineLength + count > 4 * PtsDocument.MaxLineLength)
            throw FormatError.Corrupted("PTS line exceeds maximum length.");
        if (lineLength + count > _line.Length)
        {
            var larger = System.Buffers.ArrayPool<byte>.Shared.Rent(Math.Max(_line.Length * 2, lineLength + count));
            _line.AsSpan(0, lineLength).CopyTo(larger);
            System.Buffers.ArrayPool<byte>.Shared.Return(_line);
            _line = larger;
        }
        _buffer.AsSpan(start, count).CopyTo(_line.AsSpan(lineLength));
        lineLength += count;
    }

    private string FinishWith(int start, int count, ref int lineLength)
    {
        Append(start, count, ref lineLength);
        return Finish(lineLength);
    }

    private string Finish(int lineLength) => Decode(_line, 0, lineLength);

    private int CodeUnit(int at) => _unit switch
    {
        1 => _buffer[at],
        2 => _bigEndian ? System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(_buffer.AsSpan(at))
                        : System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(_buffer.AsSpan(at)),
        _ => (int)Math.Min(int.MaxValue, _bigEndian ? System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(_buffer.AsSpan(at))
                                                     : System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(_buffer.AsSpan(at))),
    };

    // Keeps a partial code unit at the end of the buffer and reads after it, never past the end offset
    private bool Fill()
    {
        int left = _length - _position;
        if (left > 0) _buffer.AsSpan(_position, left).CopyTo(_buffer);
        _bufferStart += _position;
        _position = 0;
        long room = _end - (_bufferStart + left);
        int read = room <= 0 ? 0 : _stream.Read(_buffer, left, (int)Math.Min(_buffer.Length - left, room));
        _length = left + read;
        return read > 0 && _length >= _unit;
    }

    public void Dispose()
    {
        System.Buffers.ArrayPool<byte>.Shared.Return(_buffer);
        System.Buffers.ArrayPool<byte>.Shared.Return(_line);
        _buffer = [];
        _line = [];
    }
}

/// <summary>Represents a point scan inside a Leica PTS file.</summary>
public sealed class PtsScan : PclScan
{
    private readonly string _filePath;
    private readonly PtsDocument.PtsHeader _header;
    private readonly PtsDocument _document;

    /// <inheritdoc />
    public override string Id { get; }

    /// <inheritdoc />
    public override string Name { get; }

    /// <inheritdoc />
    public override long PointCount => _header.EffectivePointCount;

    /// <inheritdoc />
    public override bool HasColors => _header.HasColors;

    /// <inheritdoc />
    public override bool HasIntensities => _header.HasIntensities;

    /// <inheritdoc />
    public override bool HasNormals => _header.HasNormals;

    internal PtsScan(string id, string name, long pointCount, string filePath,
        PtsDocument.PtsHeader header, PtsDocument document)
    {
        Id = id;
        Name = name;
        _filePath = filePath;
        _header = header;
        _document = document;
        _properties["Columns"] = header.Columns.ToString(CultureInfo.InvariantCulture);
        _properties["HasCountHeader"] = header.HasCountHeader.ToString();
    }

    /// <inheritdoc />
    public override IEnumerable<PclPoint> ReadPoints(PclReadOptions? options = null) =>
        PclReadOptions.ReadFiltered(options, ReadPointsCore);

    private IEnumerable<PclPoint> ReadPointsCore(PclReadOptions? options)
    {
        options ??= PclReadOptions.Default;
        // Clamped before the check, so that an empty scan reads nothing whatever the limit
        long targetCount = Math.Min(options.MaxPoints ?? PointCount, PointCount);
        if (targetCount <= 0) yield break;
        int step = Math.Max(1, options.SubsampleStep);

        using var fs = PtsDocument.OpenUnbuffered(_filePath);
        string? line;
        long lineIndex = 0;
        // Start at this scan's section, found when the file was opened, without rereading the sections before it
        using var reader = _header.HasCountHeader
            ? PtsLineSource.Open(fs, _header.PointsOffset, _header.PointsEnd >= 0 ? _header.PointsEnd : null)
            : PtsLineSource.Open(fs, 0);
        if (_header.HasCountHeader) lineIndex = _header.CountLine;

        long yielded = 0;
        long pointIndex = 0;

        while ((line = reader.ReadLine()) != null)
        {
            lineIndex++;
            if (line.Length > PtsDocument.MaxLineLength)
                throw FormatError.Corrupted($"PTS line {lineIndex} exceeds maximum length.");

            if (string.IsNullOrWhiteSpace(line)) continue;

            pointIndex++;

            if ((pointIndex - 1) % step != 0)
            {
                if (_header.HasCountHeader && pointIndex == _header.DeclaredPointCount) break;
                continue;
            }

            if (!TryParsePointLine(line, _header, lineIndex, out PclPoint pt))
            {
                if (_header.HasCountHeader && pointIndex == _header.DeclaredPointCount) break;
                continue;
            }

            pt = pt with { Index = (ulong)yielded };
            if (options.ApplyTransform && !Transform.IsIdentity)
                pt = pt with { Position = Transform.TransformPoint(pt.Position) };

            yield return pt;
            yielded++;
            if (yielded >= targetCount) yield break;

            if (_header.HasCountHeader && pointIndex == _header.DeclaredPointCount) break;
        }

        if (_header.HasCountHeader && pointIndex < _header.DeclaredPointCount)
            throw FormatError.Truncated("PTS points");
    }

    private static bool TryParsePointLine(string line, PtsDocument.PtsHeader header, long lineIndex, out PclPoint point)
    {
        point = default;
        Span<Range> ranges = stackalloc Range[16];
        int count = PtsDocument.SplitTokens(line.AsSpan(), ranges);
        if (count != header.Columns)
            throw FormatError.Corrupted($"PTS line {lineIndex} has {count} columns; expected {header.Columns}.");

        ReadOnlySpan<char> span = line.AsSpan();

        if (!double.TryParse(span[ranges[0]], NumberStyles.Float, CultureInfo.InvariantCulture, out double x) ||
            !double.TryParse(span[ranges[1]], NumberStyles.Float, CultureInfo.InvariantCulture, out double y) ||
            !double.TryParse(span[ranges[2]], NumberStyles.Float, CultureInfo.InvariantCulture, out double z))
        {
            throw FormatError.Corrupted($"Invalid coordinate values on PTS line {lineIndex}.");
        }

        // Skip points with non-finite coordinates
        if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z))
            return false;

        float? intensity = null;
        if (header.HasIntensities)
        {
            if (!float.TryParse(span[ranges[header.IntensityAt]], NumberStyles.Float, CultureInfo.InvariantCulture, out float val))
                throw FormatError.Corrupted($"Invalid intensity value on PTS line {lineIndex}.");
            intensity = val;
        }

        PclColor? color = null;
        if (header.HasColors)
        {
            if (!double.TryParse(span[ranges[header.ColorAt]], NumberStyles.Float, CultureInfo.InvariantCulture, out double r) ||
                !double.TryParse(span[ranges[header.ColorAt + 1]], NumberStyles.Float, CultureInfo.InvariantCulture, out double g) ||
                !double.TryParse(span[ranges[header.ColorAt + 2]], NumberStyles.Float, CultureInfo.InvariantCulture, out double b))
            {
                throw FormatError.Corrupted($"Invalid color values on PTS line {lineIndex}.");
            }

            byte alpha = 255;
            if (header.AlphaAt >= 0 && double.TryParse(span[ranges[header.AlphaAt]], NumberStyles.Float, CultureInfo.InvariantCulture, out double a))
            {
                alpha = PtsDocument.ClampByte(a);
            }

            color = new PclColor(PtsDocument.ClampByte(r), PtsDocument.ClampByte(g), PtsDocument.ClampByte(b), alpha);
        }

        PclVector3? normal = null;
        if (header.HasNormals)
        {
            if (!double.TryParse(span[ranges[header.NormalsAt]], NumberStyles.Float, CultureInfo.InvariantCulture, out double nx) ||
                !double.TryParse(span[ranges[header.NormalsAt + 1]], NumberStyles.Float, CultureInfo.InvariantCulture, out double ny) ||
                !double.TryParse(span[ranges[header.NormalsAt + 2]], NumberStyles.Float, CultureInfo.InvariantCulture, out double nz))
            {
                throw FormatError.Corrupted($"Invalid normal values on PTS line {lineIndex}.");
            }

            if (double.IsFinite(nx) && double.IsFinite(ny) && double.IsFinite(nz))
                normal = new PclVector3(nx, ny, nz);
        }

        point = new PclPoint(new PclVector3(x, y, z), Color: color, Intensity: intensity, Normal: normal);
        return true;
    }
}
