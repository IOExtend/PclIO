using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace PclIO.Export;

/// <summary>The encoding of a PLY 1.0 vertex stream.</summary>
public enum PclPlyEncoding
{
    /// <summary>Little-endian binary vertex records.</summary>
    BinaryLittleEndian,
    /// <summary>ASCII vertex records.</summary>
    Ascii,
}

/// <summary>Exports point clouds as PLY 1.0 vertices, in binary little endian or ASCII form.</summary>
/// <remarks>
/// The source is enumerated twice to determine the exact vertex count and the global property list,
/// then write the records; no seeking or buffering of the point cloud is needed. XYZ and normals
/// use double precision, intensity uses single precision without normalisation and colours use RGBA bytes.
/// Non-finite positions are skipped. A channel is included if any retained point has a finite value
/// (for colours, any value); absent entries in that channel are filled with opaque white, zero intensity,
/// or a zero normal respectively. PLY cannot distinguish those defaults from actual values.
/// Classification, scan boundaries and poses are not stored separately.
/// </remarks>
public static class PclPlyExporter
{
    /// <summary>Writes the points in binary little-endian PLY and returns the number of vertices.</summary>
    public static long Export(PclDocument doc, Stream output, PclReadOptions? options = null) =>
        Export(doc, output, options, out _);

    /// <summary>Writes binary little-endian PLY and reports the number of non-finite positions skipped.</summary>
    public static long Export(PclDocument doc, Stream output, PclReadOptions? options, out long skippedPoints) =>
        Export(doc, output, options, PclPlyEncoding.BinaryLittleEndian, out skippedPoints);

    /// <summary>Writes PLY in the chosen encoding and returns the number of vertices.</summary>
    public static long Export(PclDocument doc, Stream output, PclReadOptions? options, PclPlyEncoding encoding) =>
        Export(doc, output, options, encoding, out _);

    /// <summary>Writes PLY in the chosen encoding and reports the number of non-finite positions skipped.
    /// The caller owns the output stream, which need not be seekable.</summary>
    /// <exception cref="InvalidOperationException">The source count or property list changed between the two passes.</exception>
    public static long Export(PclDocument doc, Stream output, PclReadOptions? options, PclPlyEncoding encoding, out long skippedPoints)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(output);
        if (encoding is not (PclPlyEncoding.BinaryLittleEndian or PclPlyEncoding.Ascii))
            throw new ArgumentOutOfRangeException(nameof(encoding));
        options ??= PclReadOptions.Default;

        long count = 0;
        skippedPoints = 0;
        bool color = false, intensity = false, normals = false;
        foreach (PclPoint point in doc.ReadAllPoints(options))
        {
            if (!ExportValues.IsFinite(point.Position)) { skippedPoints++; continue; }
            count++;
            color |= point.Color.HasValue;
            intensity |= FiniteIntensity(point);
            normals |= FiniteNormal(point);
        }

        var header = new StringBuilder("ply\n");
        header.Append(encoding == PclPlyEncoding.Ascii ? "format ascii 1.0\n" : "format binary_little_endian 1.0\n");
        header.Append("element vertex ").Append(count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        header.Append("property double x\nproperty double y\nproperty double z\n");
        if (color) header.Append("property uchar red\nproperty uchar green\nproperty uchar blue\nproperty uchar alpha\n");
        if (intensity) header.Append("property float intensity\n");
        if (normals) header.Append("property double nx\nproperty double ny\nproperty double nz\n");
        header.Append("end_header\n");

        output.Write(Encoding.ASCII.GetBytes(header.ToString()));
        using StreamWriter? text = encoding == PclPlyEncoding.Ascii
            ? new StreamWriter(output, new UTF8Encoding(false), 4096, leaveOpen: true)
            : null;

        long written = 0, skippedAgain = 0;
        bool seenColor = false, seenIntensity = false, seenNormal = false;
        Span<byte> record = stackalloc byte[56];
        // Enough for six round-trip doubles, one float, four byte fields and separators.
        Span<char> row = stackalloc char[256];
        foreach (PclPoint point in doc.ReadAllPoints(options))
        {
            if (!ExportValues.IsFinite(point.Position)) { skippedAgain++; continue; }
            seenColor |= point.Color.HasValue;
            seenIntensity |= FiniteIntensity(point);
            seenNormal |= FiniteNormal(point);
            if (++written > count || seenColor && !color || seenIntensity && !intensity || seenNormal && !normals)
                throw ChangedSource();

            PclColor c = point.Color ?? new PclColor(255, 255, 255);
            float i = FiniteIntensity(point) ? point.Intensity!.Value : 0f;
            PclVector3 n = FiniteNormal(point) ? point.Normal!.Value : PclVector3.Zero;

            if (text != null)
            {
                int length = 0;
                Append(row, ref length, point.X, "R");
                Append(row, ref length, point.Y, "R");
                Append(row, ref length, point.Z, "R");
                if (color)
                {
                    Append(row, ref length, c.R);
                    Append(row, ref length, c.G);
                    Append(row, ref length, c.B);
                    Append(row, ref length, c.A);
                }
                if (intensity)
                {
                    Append(row, ref length, i, "R");
                }
                if (normals)
                {
                    Append(row, ref length, n.X, "R");
                    Append(row, ref length, n.Y, "R");
                    Append(row, ref length, n.Z, "R");
                }
                row[length++] = '\n';
                text.Write(row[..length]);
            }
            else
            {
                WriteVector(record, point.Position);
                int offset = 24;
                if (color)
                {
                    record[offset++] = c.R; record[offset++] = c.G;
                    record[offset++] = c.B; record[offset++] = c.A;
                }
                if (intensity)
                {
                    BinaryPrimitives.WriteSingleLittleEndian(record[offset..], i);
                    offset += 4;
                }
                if (normals)
                {
                    WriteVector(record[offset..], n);
                    offset += 24;
                }
                output.Write(record[..offset]);
            }
        }

        if (written != count || skippedAgain != skippedPoints || seenColor != color ||
            seenIntensity != intensity || seenNormal != normals)
            throw ChangedSource();
        return written;
    }

    private static void Append<T>(Span<char> row, ref int length, T value, ReadOnlySpan<char> format = default)
        where T : ISpanFormattable
    {
        if (length != 0)
        {
            row[length++] = ' ';
        }

        if (!value.TryFormat(row[length..], out int written, format, CultureInfo.InvariantCulture))
        {
            throw new InvalidOperationException("The ASCII PLY vertex exceeds the formatting buffer.");
        }

        length += written;
    }

    private static bool FiniteIntensity(PclPoint point) => point.Intensity is float value && float.IsFinite(value);
    private static bool FiniteNormal(PclPoint point) => point.Normal is PclVector3 value && ExportValues.IsFinite(value);
    private static InvalidOperationException ChangedSource() =>
        new("The point source changed between the two export passes.");

    private static void WriteVector(Span<byte> record, PclVector3 value)
    {
        BinaryPrimitives.WriteDoubleLittleEndian(record, value.X);
        BinaryPrimitives.WriteDoubleLittleEndian(record[8..], value.Y);
        BinaryPrimitives.WriteDoubleLittleEndian(record[16..], value.Z);
    }
}
