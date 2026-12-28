using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace PclIO.Export;

/// <summary>The encoding of a PCD 0.7 point stream.</summary>
public enum PclPcdEncoding
{
    /// <summary>Little-endian binary point records.</summary>
    BinaryLittleEndian,
    /// <summary>ASCII point records.</summary>
    Ascii,
}

/// <summary>Exports point clouds as PCD 0.7 points, in binary little endian or ASCII form.</summary>
/// <remarks>
/// The source is enumerated twice to determine the exact point count and the global property list,
/// then write the records; no seeking or buffering of the point cloud is needed. XYZ and normals use single precision
/// by default for viewer compatibility, with an option to write double precision. Intensity uses single precision
/// without normalisation. Colours use packed unsigned RGB by default, or packed unsigned RGBA when requested.
/// Non-finite positions are skipped. A channel is included if any retained point has a finite value
/// (for colours, any value); absent entries in that channel are filled with white, zero intensity,
/// or a zero normal respectively. PCD cannot distinguish those defaults from actual values.
/// Classification and scan boundaries are not stored; VIEWPOINT is identity because positions already use the selected coordinate system.
/// </remarks>
public static class PclPcdExporter
{
    /// <summary>Writes the points in binary little-endian PCD and returns the number of points.</summary>
    public static long Export(PclDocument doc, Stream output, PclReadOptions? options = null) =>
        Export(doc, output, options, out _);

    /// <summary>Writes binary little-endian PCD and reports the number of non-finite positions skipped.</summary>
    public static long Export(PclDocument doc, Stream output, PclReadOptions? options, out long skippedPoints) =>
        Export(doc, output, options, PclPcdEncoding.BinaryLittleEndian, out skippedPoints);

    /// <summary>Writes PCD in the chosen encoding and returns the number of points.</summary>
    public static long Export(PclDocument doc, Stream output, PclReadOptions? options, PclPcdEncoding encoding) =>
        Export(doc, output, options, encoding, out _);

    /// <summary>Writes PCD in the chosen encoding and coordinate precision and returns the number of points.</summary>
    /// <param name="doc">The source document.</param>
    /// <param name="output">The caller-owned destination stream.</param>
    /// <param name="options">The point reading options.</param>
    /// <param name="encoding">The point record encoding.</param>
    /// <param name="doublePrecision">Whether to write XYZ and normals as double precision.</param>
    public static long Export(PclDocument doc, Stream output, PclReadOptions? options, PclPcdEncoding encoding, bool doublePrecision) =>
        Export(doc, output, options, encoding, doublePrecision, out _);

    /// <summary>Writes PCD in the chosen encoding and reports the number of non-finite positions skipped.
    /// The caller owns the output stream, which need not be seekable.</summary>
    /// <exception cref="InvalidOperationException">The source count or property list changed between the two passes.</exception>
    /// <exception cref="NotSupportedException">A position or normal exceeds the range of single precision.</exception>
    public static long Export(PclDocument doc, Stream output, PclReadOptions? options, PclPcdEncoding encoding, out long skippedPoints) =>
        Export(doc, output, options, encoding, doublePrecision: false, out skippedPoints);

    /// <summary>Writes PCD in the chosen encoding and coordinate precision and reports the points skipped.</summary>
    /// <param name="doc">The source document.</param>
    /// <param name="output">The caller-owned destination stream, which need not be seekable.</param>
    /// <param name="options">The point reading options.</param>
    /// <param name="encoding">The point record encoding.</param>
    /// <param name="doublePrecision">Whether to write XYZ and normals as double precision.</param>
    /// <param name="skippedPoints">The number of points skipped because a position was non-finite.</param>
    /// <exception cref="InvalidOperationException">The source count or property list changed between the two passes.</exception>
    /// <exception cref="NotSupportedException">A position or normal exceeds the selected precision's finite range.</exception>
    public static long Export(PclDocument doc, Stream output, PclReadOptions? options, PclPcdEncoding encoding,
        bool doublePrecision, out long skippedPoints) =>
        Export(doc, output, options, encoding, doublePrecision, includeAlpha: false, out skippedPoints);

    /// <summary>Writes PCD with optional packed RGBA colours and reports the points skipped.</summary>
    /// <param name="doc">The source document.</param>
    /// <param name="output">The caller-owned destination stream, which need not be seekable.</param>
    /// <param name="options">The point reading options.</param>
    /// <param name="encoding">The point record encoding.</param>
    /// <param name="doublePrecision">Whether to write XYZ and normals as double precision.</param>
    /// <param name="includeAlpha">Whether to write packed RGBA instead of RGB when the cloud has colours.</param>
    /// <param name="skippedPoints">The number of points skipped because a position was non-finite.</param>
    /// <exception cref="InvalidOperationException">The source count or property list changed between the two passes.</exception>
    /// <exception cref="NotSupportedException">A position or normal exceeds the selected precision's finite range.</exception>
    public static long Export(PclDocument doc, Stream output, PclReadOptions? options, PclPcdEncoding encoding,
        bool doublePrecision, bool includeAlpha, out long skippedPoints)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(output);
        if (encoding is not (PclPcdEncoding.BinaryLittleEndian or PclPcdEncoding.Ascii))
            throw new ArgumentOutOfRangeException(nameof(encoding));
        options ??= PclReadOptions.Default;

        long count = 0;
        skippedPoints = 0;
        bool color = false, intensity = false, normals = false;
        foreach (PclPoint point in doc.ReadAllPoints(options))
        {
            if (!ExportValues.IsFinite(point.Position)) { skippedPoints++; continue; }
            _ = ToPrecision(point.Position, doublePrecision);
            if (FiniteNormal(point))
            {
                _ = ToPrecision(point.Normal!.Value, doublePrecision);
                normals = true;
            }
            count++;
            color |= point.Color.HasValue;
            intensity |= FiniteIntensity(point);
        }

        string vectorSizes = doublePrecision ? "8 8 8" : "4 4 4";
        int vectorSize = 3 * (doublePrecision ? sizeof(double) : sizeof(float));
        var fields = new StringBuilder("FIELDS x y z");
        var sizes = new StringBuilder("SIZE ").Append(vectorSizes);
        var types = new StringBuilder("TYPE F F F");
        var counts = new StringBuilder("COUNT 1 1 1");
        if (color) { fields.Append(includeAlpha ? " rgba" : " rgb"); sizes.Append(" 4"); types.Append(" U"); counts.Append(" 1"); }
        if (intensity) { fields.Append(" intensity"); sizes.Append(" 4"); types.Append(" F"); counts.Append(" 1"); }
        if (normals)
        {
            fields.Append(" normal_x normal_y normal_z");
            sizes.Append(' ').Append(vectorSizes);
            types.Append(" F F F");
            counts.Append(" 1 1 1");
        }

        string header = string.Create(CultureInfo.InvariantCulture,
            $"VERSION .7\n{fields}\n{sizes}\n{types}\n{counts}\nWIDTH {count}\nHEIGHT 1\nVIEWPOINT 0 0 0 1 0 0 0\nPOINTS {count}\nDATA {(encoding == PclPcdEncoding.Ascii ? "ascii" : "binary")}\n");

        output.Write(Encoding.ASCII.GetBytes(header));
        using StreamWriter? text = encoding == PclPcdEncoding.Ascii
            ? new StreamWriter(output, new UTF8Encoding(false), 4096, leaveOpen: true)
            : null;

        long written = 0, skippedAgain = 0;
        bool seenColor = false, seenIntensity = false, seenNormal = false;
        Span<byte> record = stackalloc byte[56];
        // Six round-trip doubles, one float, one uint and separators fit in a row.
        Span<char> row = stackalloc char[256];
        foreach (PclPoint point in doc.ReadAllPoints(options))
        {
            if (!ExportValues.IsFinite(point.Position)) { skippedAgain++; continue; }
            seenColor |= point.Color.HasValue;
            seenIntensity |= FiniteIntensity(point);
            seenNormal |= FiniteNormal(point);
            if (++written > count || seenColor && !color || seenIntensity && !intensity || seenNormal && !normals)
                throw ChangedSource();

            PclVector3 position = ToPrecision(point.Position, doublePrecision);
            PclColor c = point.Color ?? new PclColor(255, 255, 255);
            uint packedColor = (includeAlpha ? (uint)c.A << 24 : 0) | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;
            float i = FiniteIntensity(point) ? point.Intensity!.Value : 0f;
            PclVector3 n = FiniteNormal(point) ? ToPrecision(point.Normal!.Value, doublePrecision) : PclVector3.Zero;

            if (text != null)
            {
                int length = 0;
                AppendAsciiVector(row, ref length, position, doublePrecision);
                if (color) Append(row, ref length, packedColor);
                if (intensity) Append(row, ref length, i, "R");
                if (normals) AppendAsciiVector(row, ref length, n, doublePrecision);
                row[length++] = '\n';
                text.Write(row[..length]);
            }
            else
            {
                WriteVector(record, position, doublePrecision);
                int offset = vectorSize;
                if (color)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(record[offset..], packedColor);
                    offset += 4;
                }
                if (intensity)
                {
                    BinaryPrimitives.WriteSingleLittleEndian(record[offset..], i);
                    offset += 4;
                }
                if (normals)
                {
                    WriteVector(record[offset..], n, doublePrecision);
                    offset += vectorSize;
                }
                output.Write(record[..offset]);
            }
        }

        if (written != count || skippedAgain != skippedPoints || seenColor != color ||
            seenIntensity != intensity || seenNormal != normals)
            throw ChangedSource();
        return written;
    }

    private static bool FiniteIntensity(PclPoint point) => point.Intensity is float value && float.IsFinite(value);
    private static bool FiniteNormal(PclPoint point) => point.Normal is PclVector3 value && ExportValues.IsFinite(value);
    private static InvalidOperationException ChangedSource() =>
        new("The point source changed between the two export passes.");

    private static PclVector3 ToPrecision(PclVector3 value, bool doublePrecision)
    {
        if (doublePrecision) return value;
        var rounded = new PclVector3((float)value.X, (float)value.Y, (float)value.Z);
        if (!ExportValues.IsFinite(rounded))
            throw new NotSupportedException("A PCD position or normal exceeds the float32 range. Select double precision to export it.");
        return rounded;
    }

    private static void AppendAsciiVector(Span<char> row, ref int length, PclVector3 vector, bool doublePrecision)
    {
        // Format at the declared field width, not the widened in-memory width.
        if (doublePrecision)
        {
            Append(row, ref length, vector.X, "R");
            Append(row, ref length, vector.Y, "R");
            Append(row, ref length, vector.Z, "R");
        }
        else
        {
            Append(row, ref length, (float)vector.X, "R");
            Append(row, ref length, (float)vector.Y, "R");
            Append(row, ref length, (float)vector.Z, "R");
        }
    }

    private static void Append<T>(Span<char> row, ref int length, T value, ReadOnlySpan<char> format = default)
        where T : ISpanFormattable
    {
        if (length != 0) row[length++] = ' ';
        if (!value.TryFormat(row[length..], out int written, format, CultureInfo.InvariantCulture))
            throw new InvalidOperationException("The ASCII PCD point exceeds the formatting buffer.");
        length += written;
    }

    private static void WriteVector(Span<byte> record, PclVector3 value, bool doublePrecision)
    {
        if (doublePrecision)
        {
            BinaryPrimitives.WriteDoubleLittleEndian(record, value.X);
            BinaryPrimitives.WriteDoubleLittleEndian(record[8..], value.Y);
            BinaryPrimitives.WriteDoubleLittleEndian(record[16..], value.Z);
            return;
        }

        BinaryPrimitives.WriteSingleLittleEndian(record, (float)value.X);
        BinaryPrimitives.WriteSingleLittleEndian(record[4..], (float)value.Y);
        BinaryPrimitives.WriteSingleLittleEndian(record[8..], (float)value.Z);
    }
}
