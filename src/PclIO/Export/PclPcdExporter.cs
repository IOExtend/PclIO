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
/// then write the records; no seeking or buffering of the point cloud is needed. XYZ and normals
/// use double precision, intensity uses single precision without normalisation and colours use packed unsigned RGB (alpha is discarded).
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

    /// <summary>Writes PCD in the chosen encoding and reports the number of non-finite positions skipped.
    /// The caller owns the output stream, which need not be seekable.</summary>
    /// <exception cref="InvalidOperationException">The source count or property list changed between the two passes.</exception>
    public static long Export(PclDocument doc, Stream output, PclReadOptions? options, PclPcdEncoding encoding, out long skippedPoints)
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
            count++;
            color |= point.Color.HasValue;
            intensity |= FiniteIntensity(point);
            normals |= FiniteNormal(point);
        }

        var fields = new StringBuilder("FIELDS x y z");
        var sizes = new StringBuilder("SIZE 8 8 8");
        var types = new StringBuilder("TYPE F F F");
        var counts = new StringBuilder("COUNT 1 1 1");
        if (color) { fields.Append(" rgb"); sizes.Append(" 4"); types.Append(" U"); counts.Append(" 1"); }
        if (intensity) { fields.Append(" intensity"); sizes.Append(" 4"); types.Append(" F"); counts.Append(" 1"); }
        if (normals)
        {
            fields.Append(" normal_x normal_y normal_z");
            sizes.Append(" 8 8 8");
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
        foreach (PclPoint point in doc.ReadAllPoints(options))
        {
            if (!ExportValues.IsFinite(point.Position)) { skippedAgain++; continue; }
            seenColor |= point.Color.HasValue;
            seenIntensity |= FiniteIntensity(point);
            seenNormal |= FiniteNormal(point);
            if (++written > count || seenColor && !color || seenIntensity && !intensity || seenNormal && !normals)
                throw ChangedSource();

            PclColor c = point.Color ?? new PclColor(255, 255, 255);
            uint rgb = ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;
            float i = FiniteIntensity(point) ? point.Intensity!.Value : 0f;
            PclVector3 n = FiniteNormal(point) ? point.Normal!.Value : PclVector3.Zero;

            if (text != null)
            {
                text.Write(string.Create(CultureInfo.InvariantCulture, $"{point.X:R} {point.Y:R} {point.Z:R}"));
                if (color) text.Write(string.Create(CultureInfo.InvariantCulture, $" {rgb}"));
                if (intensity) text.Write(string.Create(CultureInfo.InvariantCulture, $" {i:R}"));
                if (normals) text.Write(string.Create(CultureInfo.InvariantCulture, $" {n.X:R} {n.Y:R} {n.Z:R}"));
                text.Write('\n');
            }
            else
            {
                WriteVector(record, point.Position);
                int offset = 24;
                if (color)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(record[offset..], rgb);
                    offset += 4;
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
