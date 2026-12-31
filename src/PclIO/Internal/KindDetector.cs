using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using PclIO.Formats.Leica;

namespace PclIO.Internal;

/// <summary>
/// Format detection limited to the signatures, extensions and directory layouts that the readers in this library accept.
/// Anything else is reported as <see cref="PclFileKind.Unknown"/>.
/// </summary>
internal static class KindDetector
{
    internal const int MaxPotreeManifestBytes = 16 * 1024 * 1024;

    private static readonly byte[] E57Magic = "ASTM-E57"u8.ToArray();
    // Container signatures at the start of the files the readers accept.
    private static readonly byte[] LeicaMagic = "wild::geosystems"u8.ToArray();
    private static readonly byte[] RcsMagic = "ADOCT"u8.ToArray();
    private static readonly byte[] ZipMagic = [0x50, 0x4B, 0x03, 0x04];
    // Leading bytes of the EdgeWise text database.
    private static readonly byte[] EdgeWiseTextMagic = "2\r\n _Tr"u8.ToArray();
    private static readonly byte[] EdgeWiseTreeMagic = "_Tree"u8.ToArray();
    // First bytes of an ASPRS LAS file. LAZ files share the signature but need their own reader, so the .laz
    // extension below stays unknown until that reader exists.
    private static readonly byte[] LasMagic = "LASF"u8.ToArray();
    // 3D Tiles point cloud (.pnts) and glTF binary (.glb) signatures.
    private static readonly byte[] PntsMagic = "pnts"u8.ToArray();
    private static readonly byte[] GlbMagic = "glTF"u8.ToArray();
    // Leica PTG binary scan signature and magic number.
    private static readonly byte[] PtgTag = [0x50, 0x54, 0x47, 0x00];
    private const uint PtgMagicNumber = 0x928FA3C7;
    // CC BIN entity file signature (CCB2).
    private static readonly byte[] CcBinMagic = "CCB2"u8.ToArray();

    public static PclFileKind Detect(string path)
    {
        if (Directory.Exists(path))
        {
            // Layouts the FARO and PinPoint readers open.
            if (File.Exists(Path.Combine(path, "Scans", "1", "Params")))
                return PclFileKind.FaroFls;

            if (File.Exists(Path.Combine(path, "ScanProject.json")) ||
                Directory.EnumerateFiles(path, "*.smf").Any() ||
                Directory.EnumerateFiles(path, "*.srf").Any())
            {
                return PclFileKind.PinPoint;
            }

            if (File.Exists(Path.Combine(path, "tileset.json")))
            {
                return PclFileKind.Tiles3d;
            }

            if (File.Exists(Path.Combine(path, "cloud.js")) ||
                File.Exists(Path.Combine(path, "metadata.json")))
            {
                return PclFileKind.Potree;
            }

            string eptPath = Path.Combine(path, "ept.json");
            if (File.Exists(eptPath))
            {
                using var s = File.OpenRead(eptPath);
                // Members past the 64 KiB the probe reads are found in the whole document
                if (IsEptJsonHeader(s, 0, "ept.json") || HasEptManifestLayout(eptPath, canonical: true))
                    return PclFileKind.Ept;
            }

            return PclFileKind.Unknown;
        }

        if (!File.Exists(path))
            throw new FileNotFoundException($"Point cloud file not found: {path}", path);

        string filename = Path.GetFileName(path).ToLowerInvariant();
        if (filename == "ept.json")
        {
            using var s = File.OpenRead(path);
            return IsEptJsonHeader(s, 0, "ept.json") || HasEptManifestLayout(path, canonical: true) ? PclFileKind.Ept : PclFileKind.Unknown;
        }

        string ext = path.EndsWith(".copc.laz", StringComparison.OrdinalIgnoreCase)
            ? ".copc.laz"
            : Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".bin")
        {
            string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
            for (int depth = 0; depth < 5 && dir != null; depth++)
            {
                if (IsPotreeManifest(Path.Join(dir, "cloud.js")) || IsPotreeManifest(Path.Join(dir, "metadata.json")))
                    return PclFileKind.Potree;
                string? parent = Path.GetDirectoryName(dir);
                if (parent == dir) break;
                dir = parent;
            }
        }

        using var stream = File.OpenRead(path);
        var kind = Detect(stream, ext);

        // A Potree 2.x manifest whose version is malformed still has the 2.x layout; let its reader report the version.
        // Every other detector comes first, so a file with a signature of its own, or a manifest of another format,
        // keeps its kind, and only the dataset's own data files lead to such a manifest.
        // An EPT manifest whose members come after the 64 KiB the probe reads is told by the whole document
        if (kind == PclFileKind.Unknown && ext == ".json" && HasEptManifestLayout(path))
            return PclFileKind.Ept;
        if (kind == PclFileKind.Unknown && filename == "metadata.json" && HasPotree2ManifestLayout(path))
            return PclFileKind.Potree;
        if (kind == PclFileKind.Unknown && IsPotree2DataFile(path))
        {
            string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
            for (int depth = 0; depth < 5 && dir != null; depth++)
            {
                if (HasPotree2ManifestLayout(Path.Join(dir, "metadata.json")))
                    return PclFileKind.Potree;
                string? parent = Path.GetDirectoryName(dir);
                if (parent == dir) break;
                dir = parent;
            }
        }

        return kind;
    }

    public static PclFileKind Detect(Stream stream, string? extension = null)
    {
        if (!string.IsNullOrEmpty(extension))
        {
            if (extension.EndsWith(".copc.laz", StringComparison.OrdinalIgnoreCase))
                extension = ".copc.laz";
            else
            {
                if (extension.Contains('/') || extension.Contains('\\') || (extension.Contains('.') && !extension.StartsWith('.')))
                    extension = Path.GetExtension(extension);
                extension = extension.ToLowerInvariant();
            }
        }

        if (!stream.CanSeek)
            throw new NotSupportedException("Detection requires a seekable stream.");

        long origin = stream.Position;
        Span<byte> buffer = stackalloc byte[32];
        int read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        stream.Position = origin;

        // The extension rule for the cluster file below needs no content, so it also applies to a very short file.
        if (read < 4)
        {
            if (extension is ".c3db" or ".c3ptx") return PclFileKind.EdgeWise;
            // A .pts file of counts alone, such as "0" or "0\n0", is shorter than any signature
            return extension == ".pts" && IsPtsHeader(stream, origin, extension) ? PclFileKind.Pts : PclFileKind.Unknown;
        }
        ReadOnlySpan<byte> head = buffer[..read];

        if (head.StartsWith(CcBinMagic) && IsCcBinStructure(head))
            return PclFileKind.CcBin;

        if (head.Length >= 8 && head.StartsWith(PtgTag) && BinaryPrimitives.ReadUInt32LittleEndian(head[4..8]) == PtgMagicNumber)
            return PclFileKind.LeicaPtg;

        if (extension == ".ptg")
            return IsPtgIndexHeader(stream, origin) ? PclFileKind.LeicaPtg : PclFileKind.Unknown;

        if (head.StartsWith(E57Magic))
            return PclFileKind.E57;

        if (head.StartsWith(LeicaMagic))
            return LgsxDocument.DetectFooterKind(stream) ?? (extension == ".lgs" ? PclFileKind.LeicaLgs : PclFileKind.LeicaLgsx);

        if (head.StartsWith(RcsMagic))
            return PclFileKind.RecapScan;

        // A generic compound file is not enough: the reader only opens .fls scans.
        if (head.StartsWith(Ole2Storage.Ole2Magic))
            return extension == ".fls" ? PclFileKind.FaroFls : PclFileKind.Unknown;

        // The project reader takes any archive that holds an XML manifest, so the extension decides.
        if (head.StartsWith(ZipMagic))
            return extension == ".rcp" ? PclFileKind.RecapProject : PclFileKind.Unknown;

        if (head[0] == (byte)'{' && extension is ".smf" or ".srf")
            return PclFileKind.PinPoint;

        // The cluster file has no signature, so the extension decides; the reader checks the sizes inside the file.
        if (extension is ".c3db" or ".c3ptx")
            return PclFileKind.EdgeWise;

        if (head.StartsWith(EdgeWiseTextMagic) || head.StartsWith(EdgeWiseTreeMagic))
            return PclFileKind.EdgeWise;

        // LAS, LAZ and COPC files share the LASF signature; COPC files declare a copc VLR; .laz with valid LAZ headers are Laz, others Las.
        if (head.StartsWith(LasMagic))
        {
            if (IsCopcHeader(stream, origin))
                return PclFileKind.Copc;

            if (extension == ".copc.laz")
                return PclFileKind.Unknown;

            if (extension == ".laz")
                return IsLazHeader(stream, origin) ? PclFileKind.Laz : PclFileKind.Unknown;
            return PclFileKind.Las;
        }

        // PCD files have no signature; a strict header structure in any extension decides.
        if (IsPcdHeader(stream, origin))
            return PclFileKind.Pcd;

        // PLY files start with the magic word; the header structure decides, like PCD.
        if (IsPlyHeader(stream, origin))
            return PclFileKind.Ply;

        // PTX files start with grid dimensions, scanner pose and transformation matrix.
        if (IsPtxHeader(stream, origin, extension))
            return PclFileKind.Ptx;

        // PTS files start with an integer point count, or coordinate lines in a .pts file.
        if (IsPtsHeader(stream, origin, extension))
            return PclFileKind.Pts;

        // SBF files (.sbf text header or .sbf.data binary stream).
        if (IsSbfHeader(stream, origin, extension))
            return PclFileKind.Sbf;

        // XYZ / delimited text files (.xyz, .asc, .txt, .csv) with numeric coordinates or an XYZ header.
        if (IsXyzHeader(stream, origin, extension))
            return PclFileKind.Xyz;

        // 3D Tiles point cloud tiles (.pnts).
        if (head.StartsWith(PntsMagic))
            return IsPntsHeader(stream, origin) ? PclFileKind.Tiles3d : PclFileKind.Unknown;

        // glTF binary point clouds (.glb).
        if (head.StartsWith(GlbMagic))
            return IsGlbPointHeader(stream, origin) ? PclFileKind.Tiles3d : PclFileKind.Unknown;

        // 3D Tiles tileset manifest (tileset.json).
        if (IsTilesetJsonHeader(stream, origin, extension))
            return PclFileKind.Tiles3d;

        // Potree octree point clouds (cloud.js or metadata.json).
        if (IsPotreeJsonHeader(stream, origin, extension))
            return PclFileKind.Potree;

        // Potree hierarchy file (.hrc).
        if (IsPotreeHrcHeader(stream, origin, extension))
            return PclFileKind.Potree;

        // Entwine Point Tile dataset manifest (ept.json).
        if (IsEptJsonHeader(stream, origin, extension))
            return PclFileKind.Ept;

        return PclFileKind.Unknown;
    }

    // True when a LAS 1.4 stream contains a COPC info VLR (user "copc", record 1, length 160).
    private static bool IsCopcHeader(Stream stream, long origin)
    {
        try
        {
            if (stream.Length - origin < 375) return false;
            stream.Position = origin;
            Span<byte> header = stackalloc byte[375];
            stream.ReadExactly(header);

            if (!header[..4].SequenceEqual(LasMagic)) return false;
            int major = header[24];
            int minor = header[25];
            if (major != 1 || minor < 4) return false;

            ushort headerSize = Bytes.ReadUInt16LE(header.Slice(94, 2));
            uint pointDataOffset = Bytes.ReadUInt32LE(header.Slice(96, 4));
            uint vlrCount = Bytes.ReadUInt32LE(header.Slice(100, 4));

            if (headerSize < 375 || headerSize > pointDataOffset || pointDataOffset > stream.Length) return false;
            if (vlrCount is 0 or > 4096) return false;

            stream.Position = origin + headerSize;
            long pos = origin + headerSize;
            byte[] vlrHeader = new byte[54];
            for (uint i = 0; i < vlrCount && i < 64; i++)
            {
                if (pos + 54 > origin + pointDataOffset) break;
                stream.ReadExactly(vlrHeader);
                pos += 54;
                string userId = System.Text.Encoding.ASCII.GetString(vlrHeader.AsSpan(2, 16)).TrimEnd('\0');
                ushort recordId = Bytes.ReadUInt16LE(vlrHeader.AsSpan(18, 2));
                ushort dataLen = Bytes.ReadUInt16LE(vlrHeader.AsSpan(20, 2));
                if (userId.Equals("copc", StringComparison.Ordinal) && recordId == 1 && dataLen == 160)
                    return true;
                pos += dataLen;
                if (pos > origin + pointDataOffset) break;
                stream.Position = pos;
            }

            return false;
        }
        catch
        {
            return false;
        }
        finally
        {
            stream.Position = origin;
        }
    }

    // True when a LAS stream contains compressed point records (LAZ): point format flag or LASzip VLR (22204).
    private static bool IsLazHeader(Stream stream, long origin)
    {
        try
        {
            if (stream.Length - origin < 105) return false;
            stream.Position = origin;
            Span<byte> header = stackalloc byte[105];
            stream.ReadExactly(header);

            // Point format record at offset 104; bit 7 is set for LASzip compressed formats.
            byte pointFormat = header[104];
            if ((pointFormat & 0x80) != 0) return true;

            // Check VLRs if pointFormat high bit was not set.
            ushort headerSize = Bytes.ReadUInt16LE(header.Slice(94, 2));
            uint pointDataOffset = Bytes.ReadUInt32LE(header.Slice(96, 4));
            uint vlrCount = Bytes.ReadUInt32LE(header.Slice(100, 4));
            if (headerSize < 227 || headerSize > pointDataOffset || pointDataOffset > stream.Length) return false;
            if (vlrCount is 0 or > 4096) return false;

            stream.Position = origin + headerSize;
            long pos = origin + headerSize;
            byte[] vlrHeader = new byte[54];
            for (uint i = 0; i < vlrCount && i < 64; i++)
            {
                if (pos + 54 > origin + pointDataOffset) break;
                stream.ReadExactly(vlrHeader);
                pos += 54;
                string userId = System.Text.Encoding.ASCII.GetString(vlrHeader.AsSpan(2, 16)).TrimEnd('\0');
                ushort recordId = Bytes.ReadUInt16LE(vlrHeader.AsSpan(18, 2));
                ushort dataLen = Bytes.ReadUInt16LE(vlrHeader.AsSpan(20, 2));
                if (userId.Equals("laszip encoded", StringComparison.Ordinal) && (recordId == 22204 || recordId == 22205))
                    return true;
                pos += dataLen;
                if (pos > origin + pointDataOffset) break;
                stream.Position = pos;
            }

            return false;
        }
        catch
        {
            return false;
        }
        finally
        {
            stream.Position = origin;
        }
    }

    // True when the stream starts with a PCD header: the documented entries in order, with or without COUNT.
    // At most the first 256 KiB are inspected; the position is restored.
    private static bool IsPcdHeader(Stream stream, long origin)
    {
        const int maxProbeBytes = 256 * 1024;
        const int maxLineLength = 1 << 20;
        string[] ordered = ["FIELDS", "SIZE", "TYPE", "COUNT", "POINTS"];

        long length = stream.CanSeek ? stream.Length : long.MaxValue;
        int toRead = (int)Math.Min(maxProbeBytes, Math.Max(0, length - origin));
        if (toRead < 7) return false;

        byte[] buffer = new byte[toRead];
        stream.Position = origin;
        try
        {
            int got = 0;
            while (got < toRead)
            {
                int n = stream.Read(buffer, got, toRead - got);
                if (n == 0) break;
                got += n;
            }

            int lastOrdered = -1;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            int position = 0;
            int lines = 0;
            while (position < got)
            {
                int end = Array.IndexOf(buffer, (byte)'\n', position, got - position);
                if (end < 0) return false;
                int lineLength = end - position;
                if (lineLength > 0 && buffer[end - 1] == (byte)'\r') lineLength--;
                if (lineLength > maxLineLength) return false;

                bool comment = lineLength > 0 && buffer[position] == (byte)'#';
                if (!comment && lineLength > 0)
                {
                    int space = -1;
                    for (int i = position; i < position + lineLength; i++)
                    {
                        if (buffer[i] is (byte)' ' or (byte)'\t')
                        {
                            space = i;
                            break;
                        }
                    }

                    if (space < 0) return false;
                    string keyword = System.Text.Encoding.ASCII.GetString(buffer, position, space - position);

                    if (!seen.Add(keyword)) return false;
                    int orderIndex = Array.IndexOf(ordered, keyword);
                    if (orderIndex >= 0)
                    {
                        if (orderIndex <= lastOrdered) return false;
                        lastOrdered = orderIndex;
                    }
                    if (keyword == "DATA") return true;
                }

                position = end + 1;
                if (++lines > 4096) return false;
            }

            return false;
        }
        finally
        {
            stream.Position = origin;
        }
    }

    // True when the stream starts with a PLY header: the magic word, a format line and end_header in order.
    // At most the first 256 KiB are inspected; the position is restored.
    private static bool IsPlyHeader(Stream stream, long origin)
    {
        const int maxProbeBytes = 256 * 1024;

        long length = stream.CanSeek ? stream.Length : long.MaxValue;
        int toRead = (int)Math.Min(maxProbeBytes, Math.Max(0, length - origin));
        if (toRead < 7) return false;

        byte[] buffer = new byte[toRead];
        stream.Position = origin;
        try
        {
            int got = 0;
            while (got < toRead)
            {
                int n = stream.Read(buffer, got, toRead - got);
                if (n == 0) break;
                got += n;
            }

            int position = 0;
            int lines = 0;
            bool first = true;
            bool format = false;
            while (position < got)
            {
                int end = Array.IndexOf(buffer, (byte)'\n', position, got - position);
                if (end < 0) return false;
                int lineLength = end - position;
                if (lineLength > 0 && buffer[end - 1] == (byte)'\r') lineLength--;
                if (lineLength > 4096) return false;

                string line = System.Text.Encoding.ASCII.GetString(buffer, position, lineLength).TrimEnd(' ', '\t');
                if (first)
                {
                    if (!line.Equals("ply", StringComparison.Ordinal)) return false;
                    first = false;
                }
                else if (line.Length != 0 && !line.StartsWith("comment", StringComparison.Ordinal) &&
                    !line.StartsWith("obj_info", StringComparison.Ordinal))
                {
                    if (!format)
                    {
                        if (!IsPlyFormatLine(line)) return false;
                        format = true;
                    }
                    else if (line.Equals("end_header", StringComparison.Ordinal))
                    {
                        return true;
                    }
                    else if (!IsPlyHeaderLine(line))
                    {
                        return false;
                    }
                }

                position = end + 1;
                if (++lines > 4096) return false;
            }

            return false;
        }
        finally
        {
            stream.Position = origin;
        }
    }

    private static bool IsPlyFormatLine(string line)
    {
        string[] parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        return parts is ["format", "ascii" or "binary_little_endian" or "binary_big_endian", _];
    }

    private static bool IsPlyHeaderLine(string line) =>
        PclIO.Formats.Ply.PlyDocument.HasKeyword(line, "element") || PclIO.Formats.Ply.PlyDocument.HasKeyword(line, "property");

    // True when the stream starts with a PTS layout: an integer count line followed by coordinate lines,
    // or coordinate lines when the extension is .pts.
    // At most the first 64 KiB are inspected; the position is restored.
    private static bool IsPtsHeader(Stream stream, long origin, string? extension)
    {
        const int maxProbeBytes = 64 * 1024;
        long length = stream.CanSeek ? stream.Length : long.MaxValue;
        int toRead = (int)Math.Min(maxProbeBytes, Math.Max(0, length - origin));
        // A .pts file of counts alone, such as "0", can be shorter than a point row
        int minimum = extension == ".pts" ? 1 : 5;
        if (toRead < minimum) return false;

        byte[] buffer = new byte[toRead];
        stream.Position = origin;
        try
        {
            int got = 0;
            while (got < toRead)
            {
                int n = stream.Read(buffer, got, toRead - got);
                if (n == 0) break;
                got += n;
            }

            if (got < minimum) return false;

            // The probe reached the end of the stream, so a last line without a newline is complete
            bool atEnd = got < toRead || (stream.CanSeek && origin + got >= length);

            // The reader takes UTF-8, or UTF-16 or UTF-32 named by a byte order mark; the probe is decoded the same way
            ReadOnlySpan<byte> head = buffer.AsSpan(0, got);
            (System.Text.Encoding encoding, int unit, int bom) =
                head.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE, 0, 0]) ? (new System.Text.UTF32Encoding(false, false), 4, 4) :
                head.StartsWith((ReadOnlySpan<byte>)[0, 0, 0xFE, 0xFF]) ? (new System.Text.UTF32Encoding(true, false), 4, 4) :
                head.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]) ? (new System.Text.UnicodeEncoding(false, false), 2, 2) :
                head.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]) ? (new System.Text.UnicodeEncoding(true, false), 2, 2) :
                head.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? ((System.Text.Encoding)System.Text.Encoding.UTF8, 1, 3) :
                (System.Text.Encoding.UTF8, 1, 0);
            head = head[bom..];
            head = head[..(head.Length / unit * unit)];

            // Reject files containing NUL in the probe region (binary files)
            if (unit == 1 && head.Contains((byte)0)) return false;

            char[] chars = System.Buffers.ArrayPool<char>.Shared.Rent(encoding.GetMaxCharCount(head.Length));
            try
            {
                int charCount = encoding.GetChars(head, chars);
                var text = chars.AsSpan(0, charCount);
                if (unit > 1 && text.Contains('\0')) return false;
                return IsPtsText(new ProbeLines(text, atEnd), extension);
            }
            finally
            {
                System.Buffers.ArrayPool<char>.Shared.Return(chars);
            }
        }
        finally
        {
            stream.Position = origin;
        }
    }

    // The PTS layout decision over the probe's nonblank lines, taken one at a time: a count line starts one or more
    // sections. Empty sections ("0") may come first; the first point row after them decides, and the rows after it
    // are left to the reader. Without a point row, only a .pts file, or a lone zero count, is PTS; a .pts count
    // prefix also leaves a line too long for the probe, or a tail after empty sections, to the reader. Without a
    // count line only a .pts file of point rows is PTS.
    private static bool IsPtsText(ProbeLines lines, string? extension)
    {
        if (!lines.Next(out var first, out bool tooLong) || tooLong) return false;

        if (IsPtsCountToken(first))
        {
            long open = 0;
            int seen = 0;
            var line = first;
            do
            {
                seen++;
                if (tooLong) return extension == ".pts";
                if (IsPtsCountToken(line))
                {
                    // A count while the section before it still expects points is no PTS
                    if (open != 0) return false;
                    if (!long.TryParse(line, NumberStyles.Integer, CultureInfo.InvariantCulture, out open) || open < 0)
                        return extension == ".pts"; // a count the reader reports
                    continue;
                }

                if (open == 0)
                {
                    // The tail the reader warns about. Point rows right after a lone zero count were taken for PTS
                    // whatever the extension, so the reader can still report them
                    if (extension == ".pts") return true;
                    if (seen != 2 || !IsNumericPtsLine(line, out int tailColumns)) return false;
                    if (!lines.Next(out var third, out bool thirdTooLong) || !lines.LastEndedWithLineFeed) return true;
                    return !thirdTooLong && IsNumericPtsLine(third, out int thirdColumns) && thirdColumns == tailColumns;
                }

                return IsNumericPtsLine(line, out _);
            }
            while (lines.Next(out line, out tooLong));

            if (seen == 1)
            {
                // The first point row of a .pts file may lie past the probe
                return (extension == ".pts" && !lines.AtEnd) ||
                    (long.TryParse(first, NumberStyles.Integer, CultureInfo.InvariantCulture, out long only) && only == 0);
            }
            return extension == ".pts";
        }

        // No count header: can only be detected as PTS if extension is .pts
        if (extension != ".pts" || !IsNumericPtsLine(first, out int cols1)) return false;
        if (!lines.Next(out var second, out tooLong)) return true;
        // The reader takes an alpha that does not parse as opaque, so only the other fields of a later row must be numbers.
        // A row longer than the probe looks at, or a last row without a line end, is the reader's to judge: a limited
        // read may stop before it, and the reader skips a point without finite coordinates
        if (tooLong || !lines.LastEndedWithLineFeed) return true;
        return IsNumericPtsLine(second, out int cols2, optionalAt: cols1 == 8 ? 7 : -1) && cols2 == cols1;
    }

    /// <summary>The nonblank lines of the probe's text, trimmed, ended at LF, CRLF or CR as the PTS reader ends them.
    /// A line longer than the probe looks at is reported once and ends the lines; so does a last line without a
    /// terminator unless the probe reached the end of the stream.</summary>
    private ref struct ProbeLines(ReadOnlySpan<char> text, bool atEnd)
    {
        private readonly ReadOnlySpan<char> _text = text;
        private int _pos;
        private bool _done;

        public readonly bool AtEnd => atEnd;

        /// <summary>Whether the line <see cref="Next"/> gave last ended with LF or CRLF, the line ends a row needs before
        /// it may keep a file from being taken for PTS; a bare CR or the end of the stream leaves the row to the reader.</summary>
        public bool LastEndedWithLineFeed { get; private set; }

        public bool Next(out ReadOnlySpan<char> line, out bool tooLong)
        {
            line = default;
            tooLong = false;
            while (!_done && _pos < _text.Length)
            {
                var rest = _text[_pos..];
                int end = rest.IndexOfAny('\n', '\r');
                int next;
                if (end < 0)
                {
                    if (!atEnd) break;
                    end = rest.Length;
                    next = _text.Length;
                    LastEndedWithLineFeed = false;
                }
                else
                {
                    bool crlf = rest[end] == '\r' && end + 1 < rest.Length && rest[end + 1] == '\n';
                    LastEndedWithLineFeed = rest[end] == '\n' || crlf;
                    next = _pos + end + (crlf ? 2 : 1);
                }

                if (end > 4096)
                {
                    _done = true;
                    tooLong = true;
                    return true;
                }

                line = rest[..end].Trim();
                _pos = next;
                if (!line.IsEmpty) return true;
            }

            _done = true;
            return false;
        }
    }

    // A count line as the PTS reader takes it: one integer, signed or not; whether it fits is the reader's to say
    private static bool IsPtsCountToken(ReadOnlySpan<char> line)
    {
        ReadOnlySpan<char> digits = line;
        if (digits.Length > 0 && digits[0] is '+' or '-') digits = digits[1..];
        return digits.Length > 0 && !digits.ContainsAnyExceptInRange('0', '9');
    }

    private static bool IsNumericPtsLine(ReadOnlySpan<char> line, out int tokenCount, int optionalAt = -1)
    {
        tokenCount = 0;
        bool numeric = true;
        var rest = line;
        while (true)
        {
            int start = rest.IndexOfAnyExcept(' ', '\t');
            if (start < 0) break;
            rest = rest[start..];
            int end = rest.IndexOfAny(' ', '\t');
            var part = end < 0 ? rest : rest[..end];
            numeric &= tokenCount == optionalAt || double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out _);
            tokenCount++;
            if (end < 0) break;
            rest = rest[end..];
        }
        return numeric && tokenCount is 3 or 4 or 6 or 7 or 8 or 9 or 10;
    }

    // True when the stream starts with a PTX layout: grid dimensions (cols, rows), scanner origin and axes,
    // and a 4x4 transformation matrix (10 lines total), optionally followed by point lines.
    // At most the first 64 KiB are inspected; the position is restored.
    private static bool IsPtxHeader(Stream stream, long origin, string? extension)
    {
        const int maxProbeBytes = 64 * 1024;
        long length = stream.CanSeek ? stream.Length : long.MaxValue;
        int toRead = (int)Math.Min(maxProbeBytes, Math.Max(0, length - origin));
        if (toRead < 20) return false;

        byte[] buffer = new byte[toRead];
        stream.Position = origin;
        try
        {
            int got = 0;
            while (got < toRead)
            {
                int n = stream.Read(buffer, got, toRead - got);
                if (n == 0) break;
                got += n;
            }

            if (got < 20) return false;

            // Reject files containing NUL bytes in the probe region (binary files)
            ReadOnlySpan<byte> headSpan = buffer.AsSpan(0, got);
            if (headSpan.Contains((byte)0)) return false;

            var lines = new List<string>(11);
            int pos = 0;
            while (pos < got && lines.Count < 11)
            {
                int end = Array.IndexOf(buffer, (byte)'\n', pos, got - pos);
                if (end < 0) break;

                int lineLen = end - pos;
                if (lineLen > 0 && buffer[end - 1] == (byte)'\r') lineLen--;
                if (lineLen > 4096) return false;

                if (lineLen > 0)
                {
                    string line = System.Text.Encoding.ASCII.GetString(buffer, pos, lineLen).Trim();
                    if (line.Length > 0)
                    {
                        lines.Add(line);
                    }
                }

                pos = end + 1;
            }

            if (lines.Count < 10) return false;

            // Lines 0 and 1: Columns and Rows (integers >= 0)
            if (!int.TryParse(lines[0], NumberStyles.None, CultureInfo.InvariantCulture, out int cols) || cols < 0)
                return false;
            if (!int.TryParse(lines[1], NumberStyles.None, CultureInfo.InvariantCulture, out int rows) || rows < 0)
                return false;

            // Lines 2..5: 3 floats each (scanner position and orientation axes)
            for (int i = 2; i <= 5; i++)
            {
                if (!IsFloatTokens(lines[i], 3)) return false;
            }

            // Lines 6..9: 4 floats each (transformation matrix)
            for (int i = 6; i <= 9; i++)
            {
                if (!IsFloatTokens(lines[i], 4)) return false;
            }

            // Line 10 (if present): first point line (must have 3, 4, 6 or 7 numeric tokens)
            if (lines.Count > 10)
            {
                if (!IsFloatTokens(lines[10], out int ptCols) || ptCols is not (3 or 4 or 6 or 7))
                    return false;
            }

            return true;
        }
        finally
        {
            stream.Position = origin;
        }
    }

    private static bool IsFloatTokens(string line, int expectedCount)
    {
        string[] parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != expectedCount) return false;
        foreach (var p in parts)
        {
            if (!double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                return false;
        }
        return true;
    }

    private static bool IsFloatTokens(string line, out int count)
    {
        string[] parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        count = parts.Length;
        if (count == 0) return false;
        foreach (var p in parts)
        {
            if (!double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                return false;
        }
        return true;
    }

    // True when the stream starts with an XYZ / delimited text layout:
    // Files with extension .xyz, .asc, .txt, .csv holding numeric coordinate lines or a header containing XYZ columns,
    // or an explicit XYZ column header in any extension.
    // At most the first 64 KiB are inspected; the position is restored.
    private static bool IsXyzHeader(Stream stream, long origin, string? extension)
    {
        const int maxProbeBytes = 64 * 1024;
        long length = stream.CanSeek ? stream.Length : long.MaxValue;
        int toRead = (int)Math.Min(maxProbeBytes, Math.Max(0, length - origin));
        if (toRead < 5) return false;

        byte[] buffer = new byte[toRead];
        stream.Position = origin;
        try
        {
            int got = 0;
            while (got < toRead)
            {
                int n = stream.Read(buffer, got, toRead - got);
                if (n == 0) break;
                got += n;
            }

            if (got < 5) return false;

            // Reject binary files (files containing NUL bytes in the probe region)
            ReadOnlySpan<byte> headSpan = buffer.AsSpan(0, got);
            if (headSpan.Contains((byte)0)) return false;

            var lines = new List<string>(5);
            int pos = 0;
            if (headSpan.StartsWith([(byte)0xEF, (byte)0xBB, (byte)0xBF]))
                pos = 3;

            while (pos < got && lines.Count < 5)
            {
                int end = Array.IndexOf(buffer, (byte)'\n', pos, got - pos);
                if (end < 0) break;

                int lineLen = end - pos;
                if (lineLen > 0 && buffer[end - 1] == (byte)'\r') lineLen--;
                if (lineLen > 4096) return false;

                if (lineLen > 0)
                {
                    string line = System.Text.Encoding.UTF8.GetString(buffer, pos, lineLen).Trim();
                    if (line.Length > 0)
                    {
                        if (line.StartsWith('#') || line.StartsWith("//", StringComparison.Ordinal))
                        {
                            string stripped = line.TrimStart('#', '/', ' ');
                            if (stripped.Length > 0 && lines.Count == 0)
                            {
                                char delim = DetectXyzDelimiter(stripped);
                                string[] candTokens = SplitXyzLine(stripped, delim);
                                if (IsXyzHeaderTokens(candTokens, out _, out _, out _))
                                {
                                    lines.Add(stripped);
                                }
                            }
                        }
                        else
                        {
                            lines.Add(line);
                        }
                    }
                }

                pos = end + 1;
            }

            if (lines.Count == 0) return false;

            bool isKnownExt = extension is ".xyz" or ".asc" or ".txt" or ".csv";

            // Check if line 0 is a header line containing X, Y, Z columns
            char delim0 = DetectXyzDelimiter(lines[0]);
            string[] tokens0 = SplitXyzLine(lines[0], delim0);

            if (IsXyzHeaderTokens(tokens0, out int xIdx, out int yIdx, out int zIdx))
            {
                // Explicit header found! If there is a next line, verify coordinate tokens parse as numbers
                if (lines.Count > 1)
                {
                    char delim1 = delim0;
                    string[] tokens1 = SplitXyzLine(lines[1], delim1);
                    if (tokens1.Length < tokens0.Length) return false;
                    if (!double.TryParse(tokens1[xIdx], NumberStyles.Float, CultureInfo.InvariantCulture, out _) ||
                        !double.TryParse(tokens1[yIdx], NumberStyles.Float, CultureInfo.InvariantCulture, out _) ||
                        !double.TryParse(tokens1[zIdx], NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                    {
                        return false;
                    }
                }
                return true;
            }

            // No header line: requires a recognised extension (.xyz, .asc, .txt, .csv)
            if (!isKnownExt) return false;

            // Line 0 must be purely numeric coordinates with at least 3 values
            if (tokens0.Length < 3) return false;
            foreach (var tok in tokens0)
            {
                if (!double.TryParse(tok, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                    return false;
            }

            // If there are subsequent lines in the probe buffer, verify they also parse as numbers with matching column count
            for (int i = 1; i < lines.Count; i++)
            {
                string[] tokensI = SplitXyzLine(lines[i], delim0);
                if (tokensI.Length != tokens0.Length) return false;
                foreach (var tok in tokensI)
                {
                    if (!double.TryParse(tok, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                        return false;
                }
            }

            return true;
        }
        finally
        {
            stream.Position = origin;
        }
    }

    private static char DetectXyzDelimiter(string line)
    {
        int commas = 0, semicolons = 0, tabs = 0;
        foreach (char c in line)
        {
            if (c == ',') commas++;
            else if (c == ';') semicolons++;
            else if (c == '\t') tabs++;
        }
        if (commas >= 2 && commas >= semicolons && commas >= tabs) return ',';
        if (semicolons >= 2 && semicolons >= commas && semicolons >= tabs) return ';';
        if (tabs >= 2 && tabs >= commas && tabs >= semicolons) return '\t';
        if (commas == 1 && semicolons == 0 && tabs == 0) return ',';
        if (semicolons == 1 && commas == 0 && tabs == 0) return ';';
        if (tabs == 1 && commas == 0 && semicolons == 0) return '\t';
        return ' ';
    }

    private static string[] SplitXyzLine(string line, char delimiter)
    {
        if (delimiter == ' ')
        {
            string[] parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
                parts[i] = parts[i].Trim().Trim('\"', '\'');
            return parts;
        }

        string[] tokens = line.Split(delimiter);
        for (int i = 0; i < tokens.Length; i++)
            tokens[i] = tokens[i].Trim().Trim('\"', '\'');
        return tokens;
    }

    private static bool IsXyzHeaderTokens(string[] tokens, out int xIdx, out int yIdx, out int zIdx)
    {
        xIdx = -1;
        yIdx = -1;
        zIdx = -1;
        if (tokens.Length < 3) return false;

        for (int i = 0; i < tokens.Length; i++)
        {
            string t = tokens[i].Trim('\"', '\'').ToLowerInvariant();
            if (t is "x" or "coord_x" or "coordx" or "pos_x" or "posx" or "easting" or "x_coord") xIdx = i;
            else if (t is "y" or "coord_y" or "coordy" or "pos_y" or "posy" or "northing" or "y_coord") yIdx = i;
            else if (t is "z" or "coord_z" or "coordz" or "pos_z" or "posz" or "elevation" or "height" or "altitude" or "depth" or "z_coord") zIdx = i;
        }

        return xIdx >= 0 && yIdx >= 0 && zIdx >= 0;
    }

    // True when the stream starts with an SBF layout:
    // A companion text header starting with "[SBF]", or a binary stream starting with magic 0x2A, 0x2A ('**')
    // followed by a 64-byte header matching the point record size formula.
    private static bool IsSbfHeader(Stream stream, long origin, string? extension)
    {
        long length = stream.CanSeek ? stream.Length : long.MaxValue;
        if (length - origin < 5) return false;

        Span<byte> head = stackalloc byte[64];
        stream.Position = origin;
        try
        {
            int got = stream.ReadAtLeast(head, Math.Min(64, (int)Math.Min(64, length - origin)), throwOnEndOfStream: false);
            if (got < 5) return false;

            // Check for companion / text header "[SBF]"
            if (head[..got].StartsWith("[SBF]"u8))
                return true;

            // Check for binary data file starting with magic bytes 0x2A, 0x2A ('**')
            if (got >= 12 && head[0] == 0x2A && head[1] == 0x2A)
            {
                // Try Big-Endian
                ulong countBE = System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(head[2..10]);
                ushort sfBE = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(head[10..12]);

                if (sfBE <= 1024)
                {
                    long recSizeBE = 12L + 4L * sfBE;
                    if (countBE <= (ulong)((long.MaxValue - 64) / recSizeBE))
                    {
                        long expectedSizeBE = 64L + (long)countBE * recSizeBE;
                        if (stream.CanSeek && length - origin == expectedSizeBE)
                            return true;
                    }
                }

                // Try Little-Endian
                ulong countLE = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(head[2..10]);
                ushort sfLE = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(head[10..12]);

                if (sfLE <= 1024)
                {
                    long recSizeLE = 12L + 4L * sfLE;
                    if (countLE <= (ulong)((long.MaxValue - 64) / recSizeLE))
                    {
                        long expectedSizeLE = 64L + (long)countLE * recSizeLE;
                        if (stream.CanSeek && length - origin == expectedSizeLE)
                            return true;
                    }
                }

                // If extension is .data or .sbf and counts are plausible
                if (extension is ".data" or ".sbf")
                {
                    if (sfBE <= 1024 && (countBE == 0 || (length - origin >= 64)))
                        return true;
                }
            }

            return false;
        }
        finally
        {
            stream.Position = origin;
        }
    }

    // 3D Tiles point cloud (.pnts): 28-byte header starting with "pnts", version 1, and consistent byte lengths.
    private static bool IsPntsHeader(Stream stream, long origin)
    {
        long length = stream.CanSeek ? stream.Length : long.MaxValue;
        if (length - origin < 28) return false;

        Span<byte> header = stackalloc byte[28];
        stream.Position = origin;
        try
        {
            int got = stream.ReadAtLeast(header, 28, throwOnEndOfStream: false);
            if (got < 28) return false;

            if (!header[..4].SequenceEqual(PntsMagic)) return false;

            uint version = BinaryPrimitives.ReadUInt32LittleEndian(header[4..8]);
            if (version != 1) return false;

            uint byteLength = BinaryPrimitives.ReadUInt32LittleEndian(header[8..12]);
            uint ftJsonLen = BinaryPrimitives.ReadUInt32LittleEndian(header[12..16]);
            uint ftBinLen = BinaryPrimitives.ReadUInt32LittleEndian(header[16..20]);
            uint btJsonLen = BinaryPrimitives.ReadUInt32LittleEndian(header[20..24]);
            uint btBinLen = BinaryPrimitives.ReadUInt32LittleEndian(header[24..28]);

            if (byteLength < 28) return false;

            ulong totalCalculated = 28UL + ftJsonLen + ftBinLen + btJsonLen + btBinLen;
            if (totalCalculated != byteLength) return false;

            if (stream.CanSeek && (ulong)(length - origin) < byteLength) return false;

            return true;
        }
        finally
        {
            stream.Position = origin;
        }
    }

    // glTF 2.0 binary (.glb) containing point primitives (mesh primitive mode 0).
    private static bool IsGlbPointHeader(Stream stream, long origin)
    {
        long length = stream.CanSeek ? stream.Length : long.MaxValue;
        if (length - origin < 20) return false;

        Span<byte> header = stackalloc byte[12];
        stream.Position = origin;
        try
        {
            int got = stream.ReadAtLeast(header, 12, throwOnEndOfStream: false);
            if (got < 12) return false;

            if (!header[..4].SequenceEqual(GlbMagic)) return false;

            uint version = BinaryPrimitives.ReadUInt32LittleEndian(header[4..8]);
            if (version != 2) return false;

            // The declared length is the reader's to check: a file cut short after its JSON chunk, or whose declared
            // length is damaged, is still a point GLB, and the reader reports it

            Span<byte> chunkHeader = stackalloc byte[8];
            got = stream.ReadAtLeast(chunkHeader, 8, throwOnEndOfStream: false);
            if (got < 8) return false;

            uint chunkLength = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader[0..4]);
            uint chunkType = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader[4..8]);
            // 0x4E4F534A is "JSON" in ASCII
            if (chunkType != 0x4E4F534A) return false;
            if (chunkLength == 0 || chunkLength > 64 * 1024 * 1024) return false;
            if (stream.CanSeek && chunkLength > length - origin - 20) return false;

            int toRead = (int)chunkLength;
            byte[] jsonBytes = new byte[toRead];
            got = stream.ReadAtLeast(jsonBytes, toRead, throwOnEndOfStream: false);
            if (got < toRead) return false;

            using var doc = JsonDocument.Parse(jsonBytes);
            var root = doc.RootElement;
            // A property name that is not valid text in one entry does not stop the search either
            static bool TryProperty(JsonElement element, string name, out JsonElement value)
            {
                value = default;
                if (element.ValueKind != JsonValueKind.Object) return false;
                try
                {
                    return element.TryGetProperty(name, out value);
                }
                catch (InvalidOperationException)
                {
                    // Another name of the object could not be decoded: look at each name on its own, passing over those,
                    // and keep the last match, as the lookup does
                    bool found = false;
                    foreach (var property in element.EnumerateObject())
                    {
                        try
                        {
                            if (!property.NameEquals(name)) continue;
                        }
                        catch (InvalidOperationException)
                        {
                            continue;
                        }

                        value = property.Value;
                        found = true;
                    }

                    return found;
                }
            }

            if (!TryProperty(root, "meshes", out var meshes) || meshes.ValueKind != JsonValueKind.Array)
                return false;

            // An explicit POINTS mode is the evidence; entries of the wrong JSON type are passed over, so a malformed
            // sibling does not hide a point primitive, and the reader reports damaged attributes
            foreach (var mesh in meshes.EnumerateArray())
            {
                if (TryProperty(mesh, "primitives", out var prims) && prims.ValueKind == JsonValueKind.Array)
                {
                    foreach (var prim in prims.EnumerateArray())
                    {
                        if (TryProperty(prim, "mode", out var modeElem) &&
                            PclIO.Formats.Tiles3d.GlbScan.TryGetIntegral(modeElem, out int mode) && mode == 0)
                        {
                            return true;
                        }
                    }
                }
            }

            return false;
        }
        catch
        {
            return false;
        }
        finally
        {
            stream.Position = origin;
        }
    }

    // 3D Tiles tileset manifest (JSON containing asset and root objects).
    private static bool IsTilesetJsonHeader(Stream stream, long origin, string? extension)
    {
        if (extension != null && extension != ".json") return false;

        long length = stream.CanSeek ? stream.Length : long.MaxValue;
        if (length - origin < 10) return false;

        int toRead = (int)Math.Min(8192, length - origin);
        byte[] buf = new byte[toRead];
        stream.Position = origin;
        try
        {
            int got = stream.ReadAtLeast(buf, toRead, throwOnEndOfStream: false);
            if (got < 10) return false;

            int start = 0;
            if (got >= 3 && buf[0] == 0xEF && buf[1] == 0xBB && buf[2] == 0xBF)
                start = 3;
            while (start < got && char.IsWhiteSpace((char)buf[start]))
                start++;

            if (start >= got || buf[start] != (byte)'{')
                return false;

            using var doc = JsonDocument.Parse(buf.AsMemory(start, got - start));
            var root = doc.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                   TryGetMember(root, "asset", out _) &&
                   TryGetMember(root, "root", out _);
        }
        catch
        {
            return false;
        }
        finally
        {
            stream.Position = origin;
        }
    }

    internal static bool IsPotreeManifest(string path)
    {
        if (!File.Exists(path)) return false;
        using var stream = File.OpenRead(path);
        return stream.Length <= MaxPotreeManifestBytes &&
            IsPotreeJsonHeader(stream, 0, Path.GetExtension(path), MaxPotreeManifestBytes);
    }

    private static string? DecodeOrNull(JsonElement value)
    {
        try
        {
            return value.GetString();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Whether a file is one of the data files of a Potree 2.x dataset, octree.bin or hierarchy.bin. Only these
    /// lead to a metadata.json whose version is malformed, so another .bin beside such a manifest keeps its own kind.</summary>
    internal static bool IsPotree2DataFile(string path) =>
        Path.GetFileName(path).ToLowerInvariant() is "octree.bin" or "hierarchy.bin";

    /// <summary>A metadata.json with the Potree 2.x layout whatever its version says: a version, a numeric point count, an
    /// array of attributes, and no octreeDir, that no detector takes for another format. Its reader then reports a
    /// version that is not a 2.x string.</summary>
    internal static bool HasPotree2ManifestLayout(string path)
    {
        if (!File.Exists(path)) return false;
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length > MaxPotreeManifestBytes) return false;
            if (Detect(stream, ".json") is not (PclFileKind.Unknown or PclFileKind.Potree)) return false;
            stream.Position = 0;
            using var doc = JsonDocument.Parse(stream);
            var root = doc.RootElement;
            // A tileset or an EPT manifest that carries the same members, but whose prefix the probe could not judge, is
            // still a manifest of its own format
            return root.ValueKind == JsonValueKind.Object &&
                !(TryGetMember(root, "asset", out _) && TryGetMember(root, "root", out _)) &&
                !(TryGetMember(root, "bounds", out _) && TryGetMember(root, "schema", out _) && TryGetMember(root, "dataType", out _)) &&
                TryGetMember(root, "version", out _) &&
                TryGetMember(root, "points", out var points) && points.ValueKind == JsonValueKind.Number &&
                TryGetMember(root, "attributes", out var attributes) && attributes.ValueKind == JsonValueKind.Array &&
                !TryGetMember(root, "octreeDir", out _);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>A JSON file whose whole document is an EPT manifest by its members, bounds of six elements, a schema array
    /// and a data type the reader reads, where no detector took it for another format. A file named ept.json
    /// (<paramref name="canonical"/>) is the manifest when it has all three members and two of them have their shape, so
    /// the reader reports one damaged member, as the probe of its first 64 KiB does.</summary>
    internal static bool HasEptManifestLayout(string path, bool canonical = false)
    {
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length > MaxPotreeManifestBytes) return false;
            if (!canonical && Detect(stream, ".json") != PclFileKind.Unknown) return false;
            stream.Position = 0;
            using var doc = JsonDocument.Parse(stream);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            bool hasBounds = TryGetMember(root, "bounds", out var bounds);
            bool hasSchema = TryGetMember(root, "schema", out var schema);
            bool hasDataType = TryGetMember(root, "dataType", out var dataType);
            bool boundsShaped = hasBounds && bounds.ValueKind == JsonValueKind.Array && bounds.GetArrayLength() == 6;
            bool schemaShaped = hasSchema && schema.ValueKind == JsonValueKind.Array;
            bool dataTypeShaped = hasDataType && dataType.ValueKind == JsonValueKind.String;
            if (!canonical)
                return boundsShaped && schemaShaped && dataTypeShaped && DecodeOrNull(dataType) is "laszip" or "binary" or "zstandard";
            int shaped = (boundsShaped ? 1 : 0) + (schemaShaped ? 1 : 0) + (dataTypeShaped ? 1 : 0);
            return hasBounds && hasSchema && hasDataType && shaped >= 2;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>A member of a JSON object looked up past names that are not valid text, which a detector cannot read and
    /// which are never the names it looks for; of repeated members the last counts, as with
    /// <see cref="JsonElement.TryGetProperty(string, out JsonElement)"/>. The format's reader reports such a name.</summary>
    private static bool TryGetMember(JsonElement obj, string name, out JsonElement value)
    {
        value = default;
        bool found = false;
        foreach (var property in obj.EnumerateObject())
        {
            bool match;
            try
            {
                match = property.NameEquals(name);
            }
            catch (InvalidOperationException)
            {
                continue;
            }

            if (match)
            {
                value = property.Value;
                found = true;
            }
        }

        return found;
    }

    // Potree manifest: cloud.js (1.x) or metadata.json (2.x)
    private static bool IsPotreeJsonHeader(Stream stream, long origin, string? extension, int maxProbeBytes = 8192)
    {
        if (extension != null && extension != ".js" && extension != ".json")
            return false;

        long length = stream.CanSeek ? stream.Length : long.MaxValue;
        if (length - origin < 10) return false;

        int toRead = (int)Math.Min(maxProbeBytes, length - origin);
        byte[] buf = new byte[toRead];
        stream.Position = origin;
        try
        {
            int got = stream.ReadAtLeast(buf, toRead, throwOnEndOfStream: false);
            if (got < 10) return false;

            int start = 0;
            if (got >= 3 && buf[0] == 0xEF && buf[1] == 0xBB && buf[2] == 0xBF)
                start = 3;
            while (start < got && char.IsWhiteSpace((char)buf[start]))
                start++;

            if (start >= got || buf[start] != (byte)'{')
                return false;

            using var doc = JsonDocument.Parse(buf.AsMemory(start, got - start));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;

            // Potree 1.x (cloud.js). Members are looked up past a name that is not valid text, which the reader reports
            if (TryGetMember(root, "octreeDir", out _) &&
                (TryGetMember(root, "pointAttributes", out _) || TryGetMember(root, "hierarchyStepSize", out _) || TryGetMember(root, "spacing", out _)))
            {
                return true;
            }

            // Potree 2.x (metadata.json). A version that is not valid text is no evidence; such a manifest is found
            // only from itself or its own data files, through its layout
            if (TryGetMember(root, "version", out var verElem) && verElem.ValueKind == JsonValueKind.String &&
                DecodeOrNull(verElem) is { } v && v.StartsWith("2.") &&
                TryGetMember(root, "points", out _) &&
                (TryGetMember(root, "hierarchy", out _) || TryGetMember(root, "attributes", out _)))
            {
                return true;
            }

            return false;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return false;
        }
        finally
        {
            stream.Position = origin;
        }
    }

    // Potree hierarchy file (.hrc): entries of 5 bytes (1 byte mask + 4 bytes point count)
    private static bool IsPotreeHrcHeader(Stream stream, long origin, string? extension)
    {
        if (extension != ".hrc") return false;

        long length = stream.CanSeek ? stream.Length : long.MaxValue;
        if (length - origin < 5 || (length - origin) % 5 != 0) return false;

        int toRead = (int)Math.Min(100, length - origin);
        Span<byte> buf = stackalloc byte[toRead];
        stream.Position = origin;
        try
        {
            int got = stream.ReadAtLeast(buf, toRead, throwOnEndOfStream: false);
            if (got < 5 || got % 5 != 0) return false;

            for (int i = 0; i < got; i += 5)
            {
                uint count = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(i + 1, 4));
                if (count > 500_000_000) return false;
            }

            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            stream.Position = origin;
        }
    }

    // Entwine Point Tile manifest (ept.json).
    private static bool IsEptJsonHeader(Stream stream, long origin, string? extension)
    {
        if (extension != null && extension != ".json" && !extension.EndsWith("ept.json", StringComparison.OrdinalIgnoreCase))
            return false;

        bool canonical = extension != null && extension.EndsWith("ept.json", StringComparison.OrdinalIgnoreCase);
        long length = stream.CanSeek ? stream.Length : long.MaxValue;
        if (length - origin < 10) return false;

        int toRead = (int)Math.Min(65536, length - origin);
        byte[] buf = new byte[toRead];
        stream.Position = origin;
        try
        {
            int got = stream.ReadAtLeast(buf, toRead, throwOnEndOfStream: false);
            if (got < 10) return false;

            int start = 0;
            if (got >= 3 && buf[0] == 0xEF && buf[1] == 0xBB && buf[2] == 0xBF)
                start = 3;
            while (start < got && char.IsWhiteSpace((char)buf[start]))
                start++;

            if (start >= got || buf[start] != (byte)'{')
                return false;

            // The manifest's top-level members, read from the whole file or from its first 64 KiB, so text inside a value is
            // never taken for a member
            var members = EptMembers(buf.AsSpan(start, got - start), isFinalBlock: length - origin <= toRead, keepOnError: canonical);
            bool boundsShaped = members.BoundsElements is 6 || (members.BoundsElements is null && members.BoundsIsArray);
            bool supported = members.DataType is "laszip" or "binary" or "zstandard";
            if (!canonical) return boundsShaped && members.SchemaIsArray && supported;

            // A file named ept.json is the manifest when it has all three members and at least two of them have their
            // shape, so one damaged member, or an unknown data type, is left to the reader to report
            int shaped = (boundsShaped ? 1 : 0) + (members.SchemaIsArray ? 1 : 0) + (members.DataTypeIsString ? 1 : 0);
            return members.HasBounds && members.HasSchema && members.HasDataType && shaped >= 2;
        }
        catch
        {
            return false;
        }
        finally
        {
            stream.Position = origin;
        }
    }

    private sealed record EptManifestMembers(
        bool HasBounds, bool BoundsIsArray, int? BoundsElements, bool HasSchema, bool SchemaIsArray, bool HasDataType,
        bool DataTypeIsString, string? DataType);

    /// <summary>What the top-level members bounds, schema and dataType of a JSON object are, as far as the bytes go: the
    /// number of bounds elements only once its array has ended. With <paramref name="keepOnError"/>, a syntax error ends
    /// the reading with the members seen before it, so the reader can report the error; otherwise it throws.</summary>
    private static EptManifestMembers EptMembers(ReadOnlySpan<byte> json, bool isFinalBlock, bool keepOnError)
    {
        var reader = new Utf8JsonReader(json, isFinalBlock, default);
        bool hasBounds = false, boundsArray = false, hasSchema = false, schemaArray = false, hasDataType = false, dataTypeString = false;
        int? boundsElements = null;
        string? dataType = null;
        string? member = null;
        int counted = -1;
        while (Next(ref reader))
        {
            if (counted >= 0)
            {
                // Inside the bounds array: its elements are the tokens one level down, and it ends one level up
                if (reader.CurrentDepth == 1 && reader.TokenType == JsonTokenType.EndArray) { boundsElements = counted; counted = -1; }
                else if (reader.CurrentDepth == 2 && reader.TokenType is not (JsonTokenType.EndArray or JsonTokenType.EndObject)) counted++;
                continue;
            }

            if (reader.CurrentDepth == 1 && reader.TokenType == JsonTokenType.PropertyName)
            {
                try
                {
                    member = reader.ValueTextEquals("bounds") ? "bounds" : reader.ValueTextEquals("schema") ? "schema"
                        : reader.ValueTextEquals("dataType") ? "dataType" : null;
                }
                catch (InvalidOperationException)
                {
                    // A name that is not valid text is none of these; the members around it are still read
                    member = null;
                }

                continue;
            }

            if (reader.CurrentDepth != 1 || member is null)
            {
                member = reader.CurrentDepth == 1 ? null : member;
                continue;
            }

            switch (member)
            {
                case "bounds":
                    hasBounds = true;
                    boundsArray = reader.TokenType == JsonTokenType.StartArray;
                    if (boundsArray) counted = 0;
                    break;
                case "schema":
                    hasSchema = true;
                    schemaArray = reader.TokenType == JsonTokenType.StartArray;
                    break;
                case "dataType":
                    hasDataType = true;
                    dataTypeString = reader.TokenType == JsonTokenType.String;
                    if (dataTypeString)
                    {
                        try
                        {
                            dataType = reader.GetString();
                        }
                        catch (InvalidOperationException)
                        {
                            // Not valid text: still a string, which the reader reports
                        }
                    }
                    break;
            }

            member = null;
        }

        return new EptManifestMembers(hasBounds, boundsArray, boundsElements, hasSchema, schemaArray, hasDataType, dataTypeString, dataType);

        bool Next(ref Utf8JsonReader r)
        {
            try
            {
                return r.Read();
            }
            catch (JsonException) when (keepOnError)
            {
                return false;
            }
        }
    }

    // True when a stream with .ptg extension is an ASCII PTG index file.
    private static bool IsPtgIndexHeader(Stream stream, long origin)
    {
        const int maxProbeBytes = 4096;
        long length = stream.CanSeek ? stream.Length : long.MaxValue;
        int toRead = (int)Math.Min(maxProbeBytes, Math.Max(0, length - origin));
        if (toRead < 4) return false;

        byte[] buffer = new byte[toRead];
        stream.Position = origin;
        try
        {
            int got = 0;
            while (got < toRead)
            {
                int n = stream.Read(buffer, got, toRead - got);
                if (n == 0) break;
                got += n;
            }

            if (got < 4) return false;

            // Reject binary files (containing NUL bytes)
            ReadOnlySpan<byte> headSpan = buffer.AsSpan(0, got);
            if (headSpan.Contains((byte)0)) return false;

            using var reader = new StreamReader(new MemoryStream(buffer, 0, got), Encoding.UTF8);
            string? line;
            int lineCount = 0;
            bool hasValidIndicator = false;

            while ((line = reader.ReadLine()) != null && lineCount < 32)
            {
                lineCount++;
                line = line.Trim();
                if (line.Length == 0) continue;

                if (line.StartsWith("PTG index", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (line.StartsWith("---") || line.StartsWith("#") || line.StartsWith("//"))
                    continue;

                if (line.EndsWith(".ptg", StringComparison.OrdinalIgnoreCase))
                {
                    hasValidIndicator = true;
                }
                else
                {
                    return false;
                }
            }

            return hasValidIndicator;
        }
        catch
        {
            return false;
        }
        finally
        {
            stream.Position = origin;
        }
    }

    private static bool IsCcBinStructure(ReadOnlySpan<byte> head)
    {
        if (head.Length < 24 || !head.StartsWith(CcBinMagic))
            return false;

        uint version = BinaryPrimitives.ReadUInt32LittleEndian(head[4..8]);
        if (version is < 1 or > 100)
            return false;

        uint entityType = BinaryPrimitives.ReadUInt32LittleEndian(head[8..12]);
        if (entityType is not (1 or 257 or 33 or 34 or 65))
            return false;

        uint f2 = BinaryPrimitives.ReadUInt32LittleEndian(head[12..16]);
        if (f2 != 0)
            return false;

        uint nameLen = BinaryPrimitives.ReadUInt32BigEndian(head[20..24]);
        if (nameLen != 0xFFFF_FFFF && (nameLen > 2048 || (nameLen % 2) != 0))
            return false;

        return true;
    }
}
