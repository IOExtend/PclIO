using System.Globalization;

namespace PclIO.Export;

/// <summary>
/// Exports point clouds to the ASCII PTS format: a first line with the point count, then one
/// <c>X Y Z Intensity R G B</c> line per point.
/// </summary>
/// <remarks>
/// Output is culture independent (invariant, '.' decimal separator) and every line ends with '\n'.
/// The header must state the exact number of lines that follow, so the source is enumerated twice
/// (<see cref="PclDocument.ReadAllPoints"/> is re-enumerable): pass one counts, pass two writes.
/// Memory use does not depend on the number of points. Coordinates have 4 decimals. Points with
/// non-finite coordinates are skipped and are not counted in the header. By default, intensity is
/// clamped to 0..1 and written as an integer 0..2047. Callers with signed PTS samples can opt into
/// preserving integers from -2048 to 2047. A point without intensity gets 2047, and a point without
/// colour gets 255 255 255 (every line has all seven columns). Normals are not exported.
/// </remarks>
public static class PclPtsExporter
{
    /// <summary>Writes the document's points to <paramref name="writer"/> and returns the number of points written.</summary>
    /// <param name="doc">Source document.</param>
    /// <param name="writer">Destination text writer; the caller owns it and must flush or dispose it.</param>
    /// <param name="options">Read options (limit, subsampling, transform); null for defaults.</param>
    /// <returns>Number of point lines written.</returns>
    /// <exception cref="InvalidOperationException">The source returned different points in the two passes.</exception>
    public static long Export(PclDocument doc, TextWriter writer, PclReadOptions? options = null) =>
        Export(doc, writer, options, out _);

    /// <summary>Writes the document's points and also reports how many points were skipped.</summary>
    /// <param name="doc">Source document.</param>
    /// <param name="writer">Destination text writer; the caller owns it and must flush or dispose it.</param>
    /// <param name="options">Read options (limit, subsampling, transform); null for defaults.</param>
    /// <param name="skippedPoints">Number of points skipped because a coordinate was NaN or infinite.</param>
    /// <returns>Number of point lines written.</returns>
    /// <exception cref="InvalidOperationException">The source returned different points in the two passes.</exception>
    public static long Export(PclDocument doc, TextWriter writer, PclReadOptions? options, out long skippedPoints) =>
        Export(doc, writer, options, preserveSignedIntensity: false, out skippedPoints);

    /// <summary>Writes the document's points with optional preservation of signed PTS intensity.</summary>
    /// <param name="doc">Source document.</param>
    /// <param name="writer">Destination text writer; the caller owns it and must flush or dispose it.</param>
    /// <param name="options">Read options (limit, subsampling, transform); null for defaults.</param>
    /// <param name="preserveSignedIntensity">Write source integers in -2048..2047 without rescaling.</param>
    /// <param name="skippedPoints">Number of points skipped because a coordinate was NaN or infinite.</param>
    /// <returns>Number of point lines written.</returns>
    /// <exception cref="InvalidDataException">Signed intensity was requested but a point's intensity cannot be represented.</exception>
    /// <exception cref="InvalidOperationException">The source returned a different number of points in the two passes.</exception>
    public static long Export(PclDocument doc, TextWriter writer, PclReadOptions? options, bool preserveSignedIntensity,
        out long skippedPoints)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(writer);
        options ??= PclReadOptions.Default;

        // Pass 1: the header must hold the real number of points.
        long count = 0;
        skippedPoints = 0;
        foreach (var pt in doc.ReadAllPoints(options))
        {
            if (!ExportValues.IsFinite(pt.Position))
            {
                skippedPoints++;
                continue;
            }

            if (preserveSignedIntensity) _ = SignedIntensity(pt.Intensity);
            count++;
        }

        writer.Write(count.ToString(CultureInfo.InvariantCulture));
        writer.Write('\n');

        // Pass 2: points.
        Span<char> row = stackalloc char[ExportValues.FixedCoordinateRowCapacity];
        bool writeSpan = ExportValues.SupportsSpanRows(writer);
        long written = 0;
        foreach (var pt in doc.ReadAllPoints(options))
        {
            if (!ExportValues.IsFinite(pt.Position)) continue;
            if (++written > count)
                throw new InvalidOperationException("The point source changed between the two export passes.");

            int intensity = preserveSignedIntensity
                ? SignedIntensity(pt.Intensity)
                : (int)((ExportValues.Intensity01(pt.Intensity) ?? 1.0f) * 2047.0f);
            byte r = pt.Color?.R ?? 255;
            byte g = pt.Color?.G ?? 255;
            byte b = pt.Color?.B ?? 255;

            if (!row.TryWrite(CultureInfo.InvariantCulture,
                $"{pt.Position.X:F4} {pt.Position.Y:F4} {pt.Position.Z:F4} {intensity} {r} {g} {b}\n", out int length))
                throw new InvalidOperationException("PTS row exceeds formatting buffer.");
            ExportValues.WriteRow(writer, row[..length], writeSpan);
        }

        if (written != count)
            throw new InvalidOperationException("The point source changed between the two export passes.");

        return written;
    }

    private static int SignedIntensity(float? value)
    {
        if (value is not { } intensity) return 2047;

        if (!float.IsFinite(intensity) || intensity < -2048 || intensity > 2047 || intensity != MathF.Truncate(intensity))
            throw new InvalidDataException("Preserving signed PTS intensity requires integers in -2048..2047.");

        return (int)intensity;
    }
}
