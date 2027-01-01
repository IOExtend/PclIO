using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using PclIO.Formats.Copc;
using PclIO.Formats.E57;
using PclIO.Formats.Las;
using PclIO.Formats.Laz;

namespace PclIO.Export;

/// <summary>
/// Exports point clouds to the ASPRS LAS binary format: version 1.2 with point format 2 (XYZ, intensity,
/// classification, RGB), or version 1.4 with point formats 6 to 8, selected by <see cref="PclLasOptions"/>.
/// </summary>
/// <remarks>
/// The header needs the point count and bounds before the first record, so the source is enumerated twice
/// (<see cref="PclDocument.ReadAllPoints"/> is re-enumerable): pass one computes count and bounds, pass two writes
/// the records. Memory use does not depend on the number of points. The output stream does not need to be seekable.
/// The export rejects scales and offsets that produce non-finite coordinates after quantization.
/// LAS 1.2 rejects classification codes above 31 and the Overlap flag; use LAS 1.4 to preserve them.
/// LAS 1.4 formats 6 to 8 require an OGC WKT1 coordinate system, written as a variable length record
/// with the WKT global encoding bit set. Export rejects missing, malformed or unsupported CRS text, including WKT2.
/// Points with non-finite coordinates are skipped. Intensity is clamped to 0..1 and stored as 16 bit;
/// a point without intensity is written with full intensity, a point without colour is written white
/// (the format has no "missing" value). Return number is always 1 of 1; normals are not exported.
/// </remarks>
public static class PclLasExporter
{
    private const int HeaderSize12 = 227;
    private const int HeaderSize14 = 375;

    /// <summary>Writes the document's points to <paramref name="output"/> and returns the number of points written.</summary>
    /// <param name="doc">Source document.</param>
    /// <param name="output">Destination stream.</param>
    /// <param name="options">Read options (limit, subsampling, transform); null for defaults.</param>
    /// <returns>Number of point records written.</returns>
    /// <exception cref="NotSupportedException">The point count or the coordinate extent does not fit the LAS limits, or LAS 1.4 cannot obtain a WKT coordinate system.</exception>
    /// <exception cref="InvalidOperationException">The source returned different points in the two passes.</exception>
    public static long Export(PclDocument doc, Stream output, PclReadOptions? options = null) =>
        Export(doc, output, options, out _);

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
        Write(doc, output, options, lasOptions, compressed: false, out skippedPoints);

    /// <summary>
    /// Writes LAS, or with <paramref name="compressed"/> the same records as LAZ: point format bit 7 set, the LASzip
    /// record after the other variable length records and the point data from <see cref="LaszipChunkWriter"/>.
    /// </summary>
    internal static long Write(PclDocument doc, Stream output, PclReadOptions? options, PclLasOptions? lasOptions, bool compressed, out long skippedPoints)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(output);
        options ??= PclReadOptions.Default;
        lasOptions ??= PclLasOptions.Default;

        bool is14 = lasOptions.Version == LasVersion.V14;
        int format = lasOptions.PointFormat;
        if (format == 2 && is14 || format is 6 or 7 or 8 && !is14)
            throw new NotSupportedException($"LAS point format {format} cannot be written with LAS {(is14 ? "1.4" : "1.2")}.");
        if (lasOptions.Version is not (LasVersion.V12 or LasVersion.V14))
            throw new NotSupportedException($"LAS version {lasOptions.Version:d} is not supported.");

        bool exact = lasOptions.Rounding switch
        {
            LasGridRounding.Historical => false,
            LasGridRounding.Exact => true,
            _ => throw new NotSupportedException($"LAS grid rounding mode {lasOptions.Rounding:d} is not supported."),
        };
        double scale = lasOptions.Scale;
        int headerSize = is14 ? HeaderSize14 : HeaderSize12;
        int recordSize = format switch { 2 => 26, 6 => 30, 7 => 36, _ => 38 };

        // Pass 1: count and bounds.
        long count = 0;
        skippedPoints = 0;
        PclBounds bounds = PclBounds.Empty;
        foreach (var pt in doc.ReadAllPoints(options))
        {
            if (!ExportValues.IsFinite(pt.Position))
            {
                skippedPoints++;
                continue;
            }
            if (!is14) _ = LegacyClassification(pt);
            if (!is14 && count >= uint.MaxValue)
                throw new NotSupportedException("LAS 1.2 cannot hold more than 4294967295 points.");
            count++;
            bounds = bounds.Encapsulate(pt.Position);
        }

        if (bounds.IsEmpty) bounds = new PclBounds(PclVector3.Zero, PclVector3.Zero);

        double offsetX = lasOptions.Offset?.X ?? bounds.Min.X;
        double offsetY = lasOptions.Offset?.Y ?? bounds.Min.Y;
        double offsetZ = lasOptions.Offset?.Z ?? bounds.Min.Z;

        // The rounding rule is chosen by the caller, never inferred from the scale or offset values.
        int GridIndex(double value, double offset) => Quantize(value, offset, scale, exact);

        // A coordinate is rounded by the same rule whatever other points are exported (see Quantize), so a point keeps its
        // index for a given scale and offset. LAS bounds describe the decoded point records, not the unquantized source
        // positions. Positive scale makes the rule monotonic, so only the six extrema need to be rounded.
        PclBounds encodedBounds = count == 0 ? bounds : new PclBounds(
            new PclVector3(Decode(GridIndex(bounds.Min.X, offsetX), offsetX, scale),
                Decode(GridIndex(bounds.Min.Y, offsetY), offsetY, scale),
                Decode(GridIndex(bounds.Min.Z, offsetZ), offsetZ, scale)),
            new PclVector3(Decode(GridIndex(bounds.Max.X, offsetX), offsetX, scale),
                Decode(GridIndex(bounds.Max.Y, offsetY), offsetY, scale),
                Decode(GridIndex(bounds.Max.Z, offsetZ), offsetZ, scale)));
        if (!ExportValues.IsFinite(encodedBounds.Min) || !ExportValues.IsFinite(encodedBounds.Max))
            throw new NotSupportedException("The quantized LAS coordinates are not finite with the configured scale and offset.");

        // The GeoTIFF record is the coordinate system carrier of LAS 1.2. LAS 1.4 formats 6 to 8 require the source's
        // WKT coordinate system, which is written as an OGC WKT record before any output is produced.
        // E57's declared CRS describes the file-level frame, not raw scanner-local positions.
        bool nativeE57 = doc is E57Document;
        string? coordinateSystem = nativeE57 && (!options.ApplyTransform || !is14) ? null : doc.CoordinateSystem;
        if (nativeE57 && is14 && coordinateSystem != null &&
            !LasWkt1.IsMetreCartesianCoordinateSystem(coordinateSystem.AsSpan().Trim()))
            throw new NotSupportedException("E57 to LAS/LAZ 1.4 requires a Cartesian WKT1 CRS in metres; coordinates are not reprojected or rescaled.");
        byte[] vlrs = is14
            ? WktVlr(coordinateSystem)
            : lasOptions.WriteCoordinateSystem ? CoordinateSystemVlr(coordinateSystem) : [];
        uint vlrCount = vlrs.Length > 0 ? 1u : 0u;
        if (compressed)
        {
            vlrs = [.. vlrs, .. LaszipVlr(format)];
            vlrCount++;
        }
        uint pointDataOffset = checked((uint)headerSize + (uint)vlrs.Length);
        bool legacyClassification = UsesLegacyClassification(doc);

        byte[] header = new byte[headerSize];
        "LASF"u8.CopyTo(header.AsSpan(0, 4));
        header[24] = 1; // version 1.x
        header[25] = (byte)lasOptions.Version;
        if (is14)
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(6, 2), 0x10); // WKT coordinate system
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(94, 2), (ushort)headerSize);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(96, 4), pointDataOffset); // offset to point data
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(100, 4), vlrCount); // variable length records
        header[104] = (byte)(compressed ? format | 0x80 : format); // point data format; bit 7 marks LASzip compression
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(105, 2), (ushort)recordSize);

        // LAS 1.4 keeps the legacy counts at zero when the point format is 6 or above, or when the count does not
        // fit 32 bits; the extended counts at the end of the header carry the number instead.
        uint legacyCount = (is14 && (format >= 6 || count > uint.MaxValue)) ? 0 : (uint)count;
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(107, 4), legacyCount);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(111, 4), legacyCount); // points of return 1

        BinaryPrimitives.WriteDoubleLittleEndian(header.AsSpan(131, 8), scale);
        BinaryPrimitives.WriteDoubleLittleEndian(header.AsSpan(139, 8), scale);
        BinaryPrimitives.WriteDoubleLittleEndian(header.AsSpan(147, 8), scale);

        BinaryPrimitives.WriteDoubleLittleEndian(header.AsSpan(155, 8), offsetX);
        BinaryPrimitives.WriteDoubleLittleEndian(header.AsSpan(163, 8), offsetY);
        BinaryPrimitives.WriteDoubleLittleEndian(header.AsSpan(171, 8), offsetZ);

        BinaryPrimitives.WriteDoubleLittleEndian(header.AsSpan(179, 8), encodedBounds.Max.X);
        BinaryPrimitives.WriteDoubleLittleEndian(header.AsSpan(187, 8), encodedBounds.Min.X);
        BinaryPrimitives.WriteDoubleLittleEndian(header.AsSpan(195, 8), encodedBounds.Max.Y);
        BinaryPrimitives.WriteDoubleLittleEndian(header.AsSpan(203, 8), encodedBounds.Min.Y);
        BinaryPrimitives.WriteDoubleLittleEndian(header.AsSpan(211, 8), encodedBounds.Max.Z);
        BinaryPrimitives.WriteDoubleLittleEndian(header.AsSpan(219, 8), encodedBounds.Min.Z);

        if (is14)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(247, 8), (ulong)count);
            BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(255, 8), (ulong)count); // points of return 1
        }

        output.Write(header, 0, header.Length);
        if (vlrs.Length > 0) output.Write(vlrs, 0, vlrs.Length);

        // Pass 2: records, written in chunks to avoid one small write per point, or handed to the LAZ compressor.
        var laz = compressed ? new LaszipChunkWriter(output, format, recordSize, pointDataOffset) : null;
        byte[] buf = new byte[recordSize * (compressed ? 1 : 2048)];
        int used = 0;
        long written = 0;
        foreach (var pt in doc.ReadAllPoints(options))
        {
            if (!ExportValues.IsFinite(pt.Position)) continue;
            if (++written > count)
                throw new InvalidOperationException("The point source changed between the two export passes.");

            var rec = buf.AsSpan(used, recordSize);
            BinaryPrimitives.WriteInt32LittleEndian(rec[..4], GridIndex(pt.Position.X, offsetX));
            BinaryPrimitives.WriteInt32LittleEndian(rec.Slice(4, 4), GridIndex(pt.Position.Y, offsetY));
            BinaryPrimitives.WriteInt32LittleEndian(rec.Slice(8, 4), GridIndex(pt.Position.Z, offsetZ));

            float intensity = ExportValues.Intensity01(pt.Intensity) ?? 1.0f;
            BinaryPrimitives.WriteUInt16LittleEndian(rec.Slice(12, 2), (ushort)MathF.Round(intensity * 65535f));

            if (format == 2)
            {
                rec[14] = 0x09; // return number 1 of 1
                rec[15] = LegacyClassification(pt); // upper bits are flags in LAS 1.2
                rec[16] = 0; // scan angle
                rec[17] = 0; // user data
                BinaryPrimitives.WriteUInt16LittleEndian(rec.Slice(18, 2), 0); // point source id

                // Scale 8-bit channels to the full 16-bit range (255 -> 65535).
                BinaryPrimitives.WriteUInt16LittleEndian(rec.Slice(20, 2), (ushort)((pt.Color?.R ?? 255) * 257));
                BinaryPrimitives.WriteUInt16LittleEndian(rec.Slice(22, 2), (ushort)((pt.Color?.G ?? 255) * 257));
                BinaryPrimitives.WriteUInt16LittleEndian(rec.Slice(24, 2), (ushort)((pt.Color?.B ?? 255) * 257));
            }
            else
            {
                byte classification = pt.Classification ?? 0;
                var classificationFlags = pt.ClassificationFlags;
                if (legacyClassification && classification is 8 or 12)
                {
                    // Formats 0 to 5 use the legacy classification table, where 8 is Model Key-Point and 12 is
                    // Overlap. Formats 6 to 10 reserve those codes and carry the meanings in the flags instead.
                    classificationFlags |= classification == 8 ? PclClassificationFlags.KeyPoint : PclClassificationFlags.Overlap;
                    classification = 0;
                }

                rec[14] = 0x11; // return number 1 of 1
                rec[15] = (byte)((byte)classificationFlags & 0x0F);
                rec[16] = classification;
                rec[17] = 0; // user data
                BinaryPrimitives.WriteInt16LittleEndian(rec.Slice(18, 2), 0); // scan angle
                BinaryPrimitives.WriteUInt16LittleEndian(rec.Slice(20, 2), 0); // point source id
                BinaryPrimitives.WriteDoubleLittleEndian(rec.Slice(22, 8), 0); // GPS time

                if (format >= 7)
                {
                    // Scale 8-bit channels to the full 16-bit range (255 -> 65535).
                    BinaryPrimitives.WriteUInt16LittleEndian(rec.Slice(30, 2), (ushort)((pt.Color?.R ?? 255) * 257));
                    BinaryPrimitives.WriteUInt16LittleEndian(rec.Slice(32, 2), (ushort)((pt.Color?.G ?? 255) * 257));
                    BinaryPrimitives.WriteUInt16LittleEndian(rec.Slice(34, 2), (ushort)((pt.Color?.B ?? 255) * 257));

                    if (format == 8)
                        BinaryPrimitives.WriteUInt16LittleEndian(rec.Slice(36, 2), 0); // near infrared
                }
            }

            if (laz != null)
            {
                laz.Add(rec);
                continue;
            }

            used += recordSize;
            if (used == buf.Length)
            {
                output.Write(buf, 0, used);
                used = 0;
            }
        }

        if (used > 0) output.Write(buf, 0, used);

        if (written != count)
            throw new InvalidOperationException("The point source changed between the two export passes.");

        laz?.Finish();
        return written;
    }

    // The LASzip configuration record that marks the point data as compressed and lists its items.
    private static byte[] LaszipVlr(int format)
    {
        byte[] payload = LaszipChunkWriter.LaszipRecord(format);
        byte[] vlr = new byte[54 + payload.Length];
        Encoding.ASCII.GetBytes("laszip encoded").CopyTo(vlr, 2);
        BinaryPrimitives.WriteUInt16LittleEndian(vlr.AsSpan(18, 2), 22204);
        BinaryPrimitives.WriteUInt16LittleEndian(vlr.AsSpan(20, 2), (ushort)payload.Length);
        Encoding.ASCII.GetBytes("PclIO LAZ writer").CopyTo(vlr, 22);
        payload.CopyTo(vlr, 54);
        return vlr;
    }

    private static byte LegacyClassification(PclPoint point)
    {
        byte? classification = point.Classification;
        if (classification is > 31)
            throw new NotSupportedException($"Classification {classification} does not fit LAS 1.2 (0–31); use LAS 1.4 point format 6, 7 or 8.");

        if ((point.ClassificationFlags & PclClassificationFlags.Overlap) != 0)
            throw new NotSupportedException("The Overlap classification flag does not fit LAS 1.2; use LAS 1.4 point format 6, 7 or 8.");
        return (byte)((classification ?? 0) | (((byte)point.ClassificationFlags & 0x07) << 5));
    }

    // After LAS 1.0, point formats 0 to 5 use the legacy meanings of codes 8 and 12.
    private static bool UsesLegacyClassification(PclDocument doc) => doc switch
    {
        LasDocument { PointFormat: < 6, Version: not "1.0" } => true,
        LazDocument { PointFormat: < 6, Version: not "1.0" } => true,
        CopcDocument { PointFormat: < 6 } => true,
        _ => false,
    };

    // A WKT coordinate system record (LASF_Projection, record 2112) is mandatory for LAS 1.4 formats 6 to 10.
    private static byte[] WktVlr(string? coordinateSystem)
    {
        var wkt = coordinateSystem.AsSpan().Trim();
        int dataLength = Encoding.UTF8.GetByteCount(wkt) + 1; // includes the trailing NUL
        if (dataLength > ushort.MaxValue)
            throw new NotSupportedException("The WKT coordinate system is too long for a LAS variable length record.");
        if (!LasWkt1.IsCoordinateSystem(wkt))
            throw new NotSupportedException("LAS 1.4 point formats 6 to 8 require a complete OGC WKT1 coordinate system; missing, malformed or unsupported CRS text (including WKT2) cannot be written.");

        byte[] vlr = new byte[54 + dataLength];
        Encoding.ASCII.GetBytes("LASF_Projection").CopyTo(vlr, 2);
        BinaryPrimitives.WriteUInt16LittleEndian(vlr.AsSpan(18, 2), 2112); // OGC WKT coordinate system
        BinaryPrimitives.WriteUInt16LittleEndian(vlr.AsSpan(20, 2), (ushort)dataLength);
        Encoding.ASCII.GetBytes("OGC Coordinate System WKT").CopyTo(vlr, 22);
        var payload = vlr.AsSpan(54, dataLength - 1);
        Encoding.UTF8.GetBytes(wkt, payload);
        LasWkt1.UseSquareBrackets(payload);
        return vlr;
    }

    private static int Quantize(double value, double offset, double scale, bool exact)
    {
        double rounded = exact ? RoundQuotient(value, offset, scale) : Math.Round((value - offset) / scale);
        if (!(rounded >= int.MinValue && rounded <= int.MaxValue))
            throw new NotSupportedException("The rounded coordinates do not fit int32 with the configured LAS scale and offset.");
        return (int)rounded;
    }

    // The double quotient is used only when it lies on the same side of every half-integer as the exact quotient. Its
    // error is at most about |quotient| * 2^-51 for a normal difference and scale, so a margin of (|quotient| + 1) * 2^-50
    // is safe. Inside the margin, or outside the range checked here, the exact quotient is rounded instead.
    private const double FastQuotientLimit = 1L << 40;
    private const double FastQuotientMargin = 1.0 / (1L << 50);

    // A near tie is resolved with three exact products and a short expansion sum, which needs k * scale and scale / 2
    // to stay normal and finite. Scales outside this range take the wide path.
    private static readonly double NearTieMinScale = Math.ScaleB(1.0, -900);
    private static readonly double NearTieMaxScale = Math.ScaleB(1.0, 900);

    private static double RoundQuotient(double value, double offset, double scale)
    {
        double difference = value - offset;
        double quotient = difference / scale;
        if (double.IsFinite(quotient) && Math.Abs(quotient) < FastQuotientLimit && double.IsNormal(scale)
            && (difference == 0 || double.IsNormal(difference)))
        {
            double tolerance = (Math.Abs(quotient) + 1) * FastQuotientMargin;
            double lower = Math.Floor(quotient);
            if (Math.Abs(quotient - lower - 0.5) > tolerance) return Math.Round(quotient);
            // Near a half step, the floor of the quotient is the floor of the exact quotient, so only the side
            // of the half step is open.
            if (scale >= NearTieMinScale && scale <= NearTieMaxScale) return RoundNearTie(value, offset, scale, lower);
        }
        return RoundExactly(value, offset, scale);
    }

    // Half to even of (value - offset) / scale, given that the exact quotient lies in [lower, lower + 1) and close to
    // lower + 0.5. The side is the sign of value - offset - (lower + 0.5) * scale, computed exactly from doubles.
    private static double RoundNearTie(double value, double offset, double scale, double lower)
    {
        // lower * scale = product + productError exactly (FMA error term; no underflow with the scale range above).
        double product = lower * scale;
        double productError = Math.FusedMultiplyAdd(lower, scale, -product);
        ReadOnlySpan<double> terms = [value, -offset, -product, -productError, -(scale / 2)];
        int side = SignOfSum(terms);
        if (side < 0) return lower;
        if (side > 0) return lower + 1;
        return lower % 2 == 0 ? lower : lower + 1;
    }

    // Sign of the exact sum of doubles, by Shewchuk's grow-expansion: the components stay non-overlapping in increasing
    // magnitude, so the sign of the sum is the sign of the largest one. A sum of n terms has at most n components.
    private static int SignOfSum(ReadOnlySpan<double> terms)
    {
        Span<double> expansion = stackalloc double[terms.Length];
        int length = 0;
        foreach (double term in terms)
        {
            double carry = term;
            int kept = 0;
            for (int i = 0; i < length; i++)
            {
                double sum = carry + expansion[i];
                double virtualPart = sum - carry;
                double roundingError = (carry - (sum - virtualPart)) + (expansion[i] - virtualPart);
                carry = sum;
                if (roundingError != 0) expansion[kept++] = roundingError;
            }
            if (carry != 0) expansion[kept++] = carry;
            length = kept;
        }
        return length == 0 ? 0 : Math.Sign(expansion[length - 1]);
    }

    // Wide path for the exact quotient: out-of-range or overflowing differences, subnormal values and extreme scales.
    // (value - offset) / scale rounded half to even: all three are whole numbers of the smallest power of two among them.
    private static double RoundExactly(double value, double offset, double scale)
    {
        var (v, ve) = Split(value);
        var (o, oe) = Split(offset);
        var (s, se) = Split(scale);
        // Zero can use any exponent. Do not shift ordinary values down to the subnormal
        // exponent just because the origin (or the coordinate) is zero.
        if (v == 0) ve = se;
        if (o == 0) oe = se;
        int unit = Math.Min(Math.Min(ve, oe), se);
        // 53 mantissa bits + 72 shift bits leave room for subtraction and twice the remainder.
        if (Math.Max(Math.Max(ve, oe), se) - unit <= 72)
        {
            Int128 delta = ((Int128)v << (ve - unit)) - ((Int128)o << (oe - unit));
            Int128 divisor = (Int128)s << (se - unit);
            var (index, remainder) = Int128.DivRem(Int128.Abs(delta), divisor);
            Int128 twice = remainder << 1;
            if (twice > divisor || (twice == divisor && Int128.IsOddInteger(index))) index++;
            return (double)(delta < 0 ? -index : index);
        }


        BigInteger difference = ((BigInteger)v << (ve - unit)) - ((BigInteger)o << (oe - unit));
        BigInteger step = (BigInteger)s << (se - unit);
        BigInteger steps = BigInteger.DivRem(BigInteger.Abs(difference), step, out BigInteger rest);
        int half = (rest << 1).CompareTo(step);
        if (half > 0 || (half == 0 && !steps.IsEven)) steps++;
        return (double)(difference.Sign < 0 ? -steps : steps);
    }

    // A finite double as mantissa * 2^exponent, with an exponent bias that cancels between operands.
    private static (long Mantissa, int Exponent) Split(double number)
    {
        long bits = BitConverter.DoubleToInt64Bits(number);
        int exponent = (int)(bits >> 52) & 0x7FF;
        long mantissa = bits & 0xF_FFFF_FFFF_FFFF;
        if (exponent == 0) exponent = 1; // subnormal
        else mantissa |= 1L << 52;
        return (bits < 0 ? -mantissa : mantissa, exponent);
    }

    private static double Decode(int value, double offset, double scale) => offset + value * scale;

    // A variable length record holds the whole GeoTIFF key directory, so its size is fixed.
    private const int VlrSize = 54 + 24;

    /// <summary>
    /// A GeoTIFF variable length record naming the projected EPSG code of the source, or empty when the source has
    /// none that fits in 16 bits. Only the <c>EPSG:NNNN</c> form is recognised; geographic codes and anything else
    /// are skipped without a record.
    /// </summary>
    private static byte[] CoordinateSystemVlr(string? coordinateSystem)
    {
        if (!TryParseEpsg(coordinateSystem, out ushort code)) return [];

        byte[] vlr = new byte[VlrSize];
        BinaryPrimitives.WriteUInt16LittleEndian(vlr.AsSpan(0, 2), 0); // reserved
        Encoding.ASCII.GetBytes("LASF_Projection").CopyTo(vlr, 2);
        BinaryPrimitives.WriteUInt16LittleEndian(vlr.AsSpan(18, 2), 34735); // GeoTIFF key directory
        BinaryPrimitives.WriteUInt32LittleEndian(vlr.AsSpan(20, 4), (uint)(VlrSize - 54)); // record length after header
        Encoding.ASCII.GetBytes("GeoTIFF").CopyTo(vlr, 24);

        Span<byte> keys = vlr.AsSpan(54);
        BinaryPrimitives.WriteUInt16LittleEndian(keys[..2], 1); // key directory version
        BinaryPrimitives.WriteUInt16LittleEndian(keys.Slice(2, 2), 1); // key revision
        BinaryPrimitives.WriteUInt16LittleEndian(keys.Slice(4, 2), 0); // minor revision
        BinaryPrimitives.WriteUInt16LittleEndian(keys.Slice(6, 2), 2); // number of keys

        // GTModelTypeGeoKey = ModelTypeProjected.
        BinaryPrimitives.WriteUInt16LittleEndian(keys.Slice(8, 2), 1024);
        BinaryPrimitives.WriteUInt16LittleEndian(keys.Slice(10, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(keys.Slice(12, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(keys.Slice(14, 2), 1);

        // ProjectedCSTypeGeoKey = the EPSG code.
        BinaryPrimitives.WriteUInt16LittleEndian(keys.Slice(16, 2), 3072);
        BinaryPrimitives.WriteUInt16LittleEndian(keys.Slice(18, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(keys.Slice(20, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(keys.Slice(22, 2), code);

        return vlr;
    }

    // Recognises a projected EPSG code. The record writes a projected reference, so a geographic code (the
    // 4000-4999 block) would name a CRS of the wrong kind and is skipped, as is the user-defined sentinel 32767.
    private static bool TryParseEpsg(string? coordinateSystem, out ushort code)
    {
        code = 0;
        if (coordinateSystem == null) return false;

        string text = coordinateSystem.Trim();
        const string prefix = "EPSG:";
        if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        if (!ulong.TryParse(text.AsSpan(prefix.Length), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out ulong value))
            return false;

        if (value is < 1 or > ushort.MaxValue) return false;
        if (value is >= 4000 and <= 4999) return false;
        if (value == 32767) return false;
        code = (ushort)value;
        return true;
    }
}
