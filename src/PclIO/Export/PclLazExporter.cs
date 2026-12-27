namespace PclIO.Export;

/// <summary>
/// Exports point clouds to LASzip compressed LAS (LAZ) with an encoder of its own: the records of
/// <see cref="PclLasExporter"/>, LAS 1.2 point format 2 or LAS 1.4 point formats 6 to 8, compressed in chunks of
/// 50,000 points. Format 2 uses the pointwise chunked compressor with POINT10 and RGB12 items, formats 6 to 8 the layered
/// chunked compressor with Point14, RGB14 and RGBNIR14 items (LAZ specification 1.4).
/// </summary>
/// <remarks>
/// The values written, the options and the limits are those of <see cref="PclLasExporter"/>: the source is enumerated
/// twice. One compressed chunk of points is held at a time, a fixed buffer for 50,000 points. On top of it, the size of
/// each chunk is kept and the encoded chunk table is buffered when the file is finished, which adds a few bytes per
/// chunk, so that part grows with the number of chunks (one per 50,000 points). The output stream does not need to be
/// seekable; when it is not, the offset of the chunk table is stored in the last 8 bytes of the file, as LASzip does.
/// </remarks>
public static class PclLazExporter
{
    /// <summary>Writes the document's points to <paramref name="output"/> and returns the number of points written.</summary>
    /// <param name="doc">Source document.</param>
    /// <param name="output">Destination stream.</param>
    /// <param name="options">Read options (limit, subsampling, transform); null for defaults.</param>
    /// <returns>Number of point records written.</returns>
    /// <exception cref="NotSupportedException">The point count or the coordinate extent does not fit the LAS limits, or LAS 1.4 cannot obtain a WKT coordinate system.</exception>
    /// <exception cref="InvalidOperationException">The source returned different points in the two passes.</exception>
    public static long Export(PclDocument doc, Stream output, PclReadOptions? options = null) =>
        Export(doc, output, options, null, out _);

    /// <summary>Writes the document's points and also reports how many points were skipped.</summary>
    /// <param name="doc">Source document.</param>
    /// <param name="output">Destination stream.</param>
    /// <param name="options">Read options (limit, subsampling, transform); null for defaults.</param>
    /// <param name="skippedPoints">Number of points skipped because a coordinate was NaN or infinite.</param>
    /// <returns>Number of point records written.</returns>
    /// <exception cref="NotSupportedException">The point count or the coordinate extent does not fit the LAS limits, or LAS 1.4 cannot obtain a WKT coordinate system.</exception>
    /// <exception cref="InvalidOperationException">The source returned different points in the two passes.</exception>
    public static long Export(PclDocument doc, Stream output, PclReadOptions? options, out long skippedPoints) =>
        Export(doc, output, options, null, out skippedPoints);

    /// <summary>Writes the document's points with the given LAS options and returns the number of points written.</summary>
    /// <param name="doc">Source document.</param>
    /// <param name="output">Destination stream.</param>
    /// <param name="options">Read options (limit, subsampling, transform); null for defaults.</param>
    /// <param name="lasOptions">LAS version, point format, scale, offset and coordinate system; null for defaults.</param>
    /// <returns>Number of point records written.</returns>
    /// <exception cref="NotSupportedException">The version and point format do not match, the point count or the
    /// coordinate extent does not fit the LAS limits, or LAS 1.4 cannot obtain a WKT coordinate system.</exception>
    /// <exception cref="InvalidOperationException">The source returned different points in the two passes.</exception>
    public static long Export(PclDocument doc, Stream output, PclReadOptions? options, PclLasOptions? lasOptions) =>
        Export(doc, output, options, lasOptions, out _);

    /// <summary>Writes the document's points with the given LAS options and also reports how many points were skipped.</summary>
    /// <param name="doc">Source document.</param>
    /// <param name="output">Destination stream.</param>
    /// <param name="options">Read options (limit, subsampling, transform); null for defaults.</param>
    /// <param name="lasOptions">LAS version, point format, scale, offset and coordinate system; null for defaults.</param>
    /// <param name="skippedPoints">Number of points skipped because a coordinate was NaN or infinite.</param>
    /// <returns>Number of point records written.</returns>
    /// <exception cref="NotSupportedException">The version and point format do not match, the point count or the
    /// coordinate extent does not fit the LAS limits, or LAS 1.4 cannot obtain a WKT coordinate system.</exception>
    /// <exception cref="InvalidOperationException">The source returned different points in the two passes.</exception>
    public static long Export(PclDocument doc, Stream output, PclReadOptions? options, PclLasOptions? lasOptions, out long skippedPoints) =>
        PclLasExporter.Write(doc, output, options, lasOptions, compressed: true, out skippedPoints);
}
