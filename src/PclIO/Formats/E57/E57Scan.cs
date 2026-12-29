using PclIO.Internal;

namespace PclIO.Formats.E57;

/// <summary>An individual scan inside an ASTM E57 file.</summary>
public sealed class E57Scan : PclScan
{
    private const int SectionHeaderSize = 32;
    private const int MaxIdlePackets = 4096;

    private readonly ulong _pageSize;
    private readonly string _filePath;
    private readonly E57PointLayout? _layout;
    private readonly string? _unsupportedReason;

    /// <inheritdoc />
    public override string Id { get; }

    /// <inheritdoc />
    public override string Name { get; }

    /// <summary>Number of points declared by the file; the count is not checked against the point data until it is read.</summary>
    public override long PointCount { get; }

    /// <summary>Physical file offset of the compressed-vector section that holds the points, or 0 when there is none.</summary>
    public ulong FileOffset { get; }

    /// <summary>True when the prototype has red, green and blue fields with a supported encoding.</summary>
    public override bool HasColors => _layout?.HasColor == true;

    /// <summary>True when the prototype has an intensity field with a supported encoding.</summary>
    public override bool HasIntensities => _layout?.Has(E57Slot.Intensity) == true;

    /// <summary>True when every point carries a rowIndex and a columnIndex, so the scan can be read as a grid.</summary>
    public bool HasGridIndices => _layout is { } layout && layout.Has(E57Slot.RowIndex) && layout.Has(E57Slot.ColumnIndex);

    /// <summary>True when the points carry a timeStamp.</summary>
    public bool HasTimeStamps => _layout?.Has(E57Slot.TimeStamp) == true;

    /// <summary>True when the points carry a returnIndex.</summary>
    public bool HasReturnIndices => _layout?.Has(E57Slot.ReturnIndex) == true;

    // Use a byte per grid cell only when every value the encoded field can represent fits without truncation.
    internal bool ReturnIndexFitsByte => _layout is { } layout && layout.Has(E57Slot.ReturnIndex)
        && layout.Encoding(E57Slot.ReturnIndex) is { Bits: <= 8, Minimum: >= 0 } encoding
        && encoding.Minimum <= byte.MaxValue - ((1 << encoding.Bits) - 1);

    /// <summary>True when the scan stores spherical coordinates (range, azimuth, elevation).</summary>
    public bool IsSpherical => _layout?.IsSpherical == true;

    /// <summary>
    /// The indexBounds of the scan, or null when the file has no such element. Missing row and column bounds use
    /// the corresponding prototype limits when available.
    /// </summary>
    public E57IndexBounds? IndexBounds { get; }

    /// <summary>When the scan started, or null when the file does not say.</summary>
    public E57DateTime? AcquisitionStart { get; }

    /// <summary>When the scan ended, or null when the file does not say.</summary>
    public E57DateTime? AcquisitionEnd { get; }

    internal E57RigidPose? Pose { get; }

    internal E57Scan(E57ScanInfo info, string filePath, ulong pageSize, E57PointLayout? layout, string? unsupportedReason)
    {
        Id = info.Id;
        Name = info.Name;
        PointCount = info.PointCount;
        FileOffset = info.FileOffset;
        Bounds = info.Bounds;
        Transform = info.Transform;
        Pose = info.Pose;
        IndexBounds = info.IndexBounds;
        AcquisitionStart = info.AcquisitionStart;
        AcquisitionEnd = info.AcquisitionEnd;
        _pageSize = pageSize;
        _filePath = filePath;
        _layout = layout;
        _unsupportedReason = unsupportedReason;
        foreach (var (key, value) in info.Properties) _properties[key] = value;
    }

    /// <summary>
    /// Streams the points of this scan. Points flagged invalid by the validity fields of the standard are skipped;
    /// a flagged colour or intensity leaves the point without that channel. An Integer intensity is brought to 0..1
    /// between the limits of its field; Float and ScaledInteger intensities are the decoded values.
    /// <see cref="PclReadOptions.SubsampleStep"/> is applied to the record index across the whole scan.
    /// </summary>
    /// <param name="options">Read options, or null for <see cref="PclReadOptions.Default"/>.</param>
    /// <exception cref="NotSupportedException">The point encoding is not decoded (see <see cref="E57Document"/>).</exception>
    /// <exception cref="InvalidDataException">A page checksum, packet or section header is invalid, or the data ends early.</exception>
    public override IEnumerable<PclPoint> ReadPoints(PclReadOptions? options = null) =>
        PclReadOptions.ReadFiltered(options, o => ReadRecordsCore(o).Select(r => r.Point));

    /// <summary>
    /// Streams the records of this scan with their row and column index, return index and count, time stamp and range.
    /// Points are skipped and filtered as <see cref="ReadPoints"/> does, and the options apply the same way.
    /// </summary>
    /// <param name="options">Read options, or null for <see cref="PclReadOptions.Default"/>.</param>
    /// <exception cref="NotSupportedException">The point encoding is not decoded (see <see cref="E57Document"/>).</exception>
    /// <exception cref="InvalidDataException">A page checksum, packet or section header is invalid, or the data ends early.</exception>
    public IEnumerable<E57PointRecord> ReadRecords(PclReadOptions? options = null)
    {
        options ??= PclReadOptions.Default;
        return options.Bounds is null && options.Classification is null ? ReadRecordsCore(options) : FilterRecords(options);
    }

    /// <summary>
    /// Reads a structured scan into a grid of its rows and columns, the panorama that the scanner recorded. See
    /// <see cref="E57ScanGrid"/>. The whole grid is held in memory, so it is limited to <paramref name="maxCells"/>;
    /// a <paramref name="decimation"/> above 1 keeps one record for each square of that many rows and columns.
    /// </summary>
    /// <param name="decimation">Rows and columns merged into one cell; 1 keeps the scan's own resolution.</param>
    /// <param name="maxCells">Largest grid, in cells, that may be allocated.</param>
    /// <exception cref="NotSupportedException">The scan has no row and column indices, or the grid would be larger than <paramref name="maxCells"/>.</exception>
    /// <exception cref="InvalidDataException">The point data is invalid.</exception>
    public E57ScanGrid ReadGrid(int decimation = 1, long maxCells = E57ScanGrid.DefaultMaxCells) =>
        E57ScanGrid.Read(this, decimation, maxCells);

    /// <summary>Smallest and largest rowIndex and columnIndex allowed by the prototype, for scans without indexBounds.</summary>
    internal (long RowMin, long RowMax, long ColumnMin, long ColumnMax)? PrototypeIndexLimits =>
        _layout is { } layout && HasGridIndices
            ? (layout.Encoding(E57Slot.RowIndex).Minimum, layout.Encoding(E57Slot.RowIndex).Maximum,
                layout.Encoding(E57Slot.ColumnIndex).Minimum, layout.Encoding(E57Slot.ColumnIndex).Maximum)
            : null;

    private IEnumerable<E57PointRecord> FilterRecords(PclReadOptions options)
    {
        if (options.MaxPoints == 0 || options.Bounds is { IsEmpty: true }) yield break;
        long count = 0;
        var raw = options with { MaxPoints = null, Bounds = null, Classification = null };
        foreach (var record in ReadRecordsCore(raw))
        {
            if (options.Bounds is { } bounds && !bounds.Contains(record.Point.Position)) continue;
            if (options.Classification is { } code && record.Point.Classification != code) continue;
            yield return record with { Point = record.Point with { Index = (ulong)count++ } };
            if (count == options.MaxPoints) yield break;
        }
    }

    private IEnumerable<E57PointRecord> ReadRecordsCore(PclReadOptions options)
    {
        if (PointCount == 0 || FileOffset == 0) yield break;
        if (_layout is null) throw FormatError.Unsupported($"E57 points cannot be decoded: {_unsupportedReason}.");

        long limit = options.MaxPoints ?? long.MaxValue;
        if (limit == 0) yield break;
        int step = Math.Max(1, options.SubsampleStep);
        bool applyTransform = options.ApplyTransform;
        var layout = _layout;
        var decoder = new E57RecordDecoder(layout);
        var fields = new RecordFields(layout, decoder);

        using var reader = new E57StreamReader(_filePath, _pageSize);
        byte[] secHdr = reader.ReadLogical(reader.ToLogicalOffset(FileOffset), SectionHeaderSize);
        if (secHdr[0] != 1) throw FormatError.Corrupted("E57 compressed vector section header expected.");

        ulong dataOffset = Bytes.ReadUInt64LE(secHdr.AsSpan(16, 8));
        if (dataOffset == 0) throw FormatError.Corrupted("E57 compressed vector section has no data packets.");
        ulong position = reader.ToLogicalOffset(dataOffset);

        var starts = new int[layout.StreamCount];
        var lengths = new int[layout.StreamCount];
        long consumed = 0;
        long yielded = 0;
        int idlePackets = 0;
        byte[] packet = [];

        while (consumed < PointCount && yielded < limit)
        {
            // Each packet advances the position by at least its 4-byte header, and reads past the end of the file throw,
            // so this loop always ends; the idle counter additionally bounds runs of packets that carry no points.
            reader.ReadPacket(position, 4, ref packet);
            int packetLength = Bytes.ReadUInt16LE(packet.AsSpan(2, 2)) + 1;
            if (packetLength < 4) throw FormatError.Corrupted("E57 packet is shorter than its header.");
            if (packet[0] > 2) throw FormatError.Corrupted("E57 packet has an unknown type.");

            if (packet[0] != 1)
            {
                // Index and empty packets carry no points.
                if (++idlePackets > MaxIdlePackets) throw FormatError.Corrupted("E57 data has too many consecutive packets without points.");
                position += (ulong)packetLength;
                continue;
            }

            if (packetLength < 6) throw FormatError.Corrupted("E57 data packet is shorter than its header.");
            reader.ReadPacket(position, packetLength, ref packet);
            position += (ulong)packetLength;

            int streamCount = Bytes.ReadUInt16LE(packet.AsSpan(4, 2));
            if (streamCount != layout.StreamCount)
                throw FormatError.Corrupted("E57 data packet stream count does not match the point prototype.");

            int offset = 6 + streamCount * 2;
            if (offset > packetLength) throw FormatError.Corrupted("E57 data packet header exceeds the packet length.");
            for (int s = 0; s < streamCount; s++)
            {
                lengths[s] = Bytes.ReadUInt16LE(packet.AsSpan(6 + s * 2, 2));
                starts[s] = offset;
                offset += lengths[s];
                if (offset > packetLength) throw FormatError.Corrupted("E57 data packet streams exceed the packet length.");
            }

            int taken = decoder.Append(packet.AsSpan(0, packetLength), starts, lengths);
            long take = Math.Min(decoder.Available, PointCount - consumed);
            if (take == 0 && taken == 0 && ++idlePackets > MaxIdlePackets)
                throw FormatError.Corrupted("E57 data has too many consecutive packets without points.");
            if (take > 0 || taken > 0) idlePackets = 0;

            for (long i = 0; i < take; i++)
            {
                decoder.Next();
                long recordNumber = consumed + i;
                if (recordNumber % step != 0) continue;
                if (!fields.TryBuild(recordNumber, (ulong)yielded, out var record)) continue;
                if (applyTransform) record = record with { Point = record.Point with { Position = Transform.TransformPoint(record.Point.Position) } };

                yield return record;
                yielded++;
                if (yielded >= limit) yield break;
            }

            consumed += take;
        }
    }

    /// <summary>Decodes the values of one record from the stored bits the decoder holds.</summary>
    private sealed class RecordFields(E57PointLayout layout, E57RecordDecoder decoder)
    {
        private readonly int[] _stream = [.. Enum.GetValues<E57Slot>().Select(decoder.StreamOf)];

        private bool Has(E57Slot slot) => _stream[(int)slot] >= 0;

        private ulong Stored(E57Slot slot) => decoder.Stored[_stream[(int)slot]];

        private double Value(E57Slot slot) => layout.Encoding(slot).Value(Stored(slot));

        private long Integer(E57Slot slot) => layout.Encoding(slot).IntegerValue(Stored(slot));

        // A validity flag is set when its value is not zero.
        private bool Flagged(E57Slot slot) => Has(slot) && Value(slot) != 0;

        private long? Optional(E57Slot slot) => Has(slot) ? Integer(slot) : null;

        public bool TryBuild(long recordNumber, ulong index, out E57PointRecord record)
        {
            record = default;
            if (Flagged(layout.IsSpherical ? E57Slot.SphericalInvalidState : E57Slot.CartesianInvalidState)) return false;

            PclVector3 position;
            double range;
            if (layout.IsSpherical)
            {
                // Spherical coordinates as the E57 standard defines them: range in the file's unit, azimuth and
                // elevation in radians. The azimuth is the counterclockwise rotation of the positive X axis about the
                // positive Z axis, and the elevation is measured up from the XY plane.
                range = Value(E57Slot.SphericalRange);
                double azimuth = Value(E57Slot.SphericalAzimuth);
                double elevation = Value(E57Slot.SphericalElevation);
                double cosElevation = Math.Cos(elevation);
                position = new PclVector3(
                    range * cosElevation * Math.Cos(azimuth),
                    range * cosElevation * Math.Sin(azimuth),
                    range * Math.Sin(elevation));
                range = Math.Abs(range);
            }
            else
            {
                position = new PclVector3(Value(E57Slot.CartesianX), Value(E57Slot.CartesianY), Value(E57Slot.CartesianZ));
                range = Math.Sqrt((position.X * position.X) + (position.Y * position.Y) + (position.Z * position.Z));
            }

            PclColor? color = null;
            if (layout.HasColor && !Flagged(E57Slot.IsColorInvalid))
                color = new PclColor(Channel(0), Channel(1), Channel(2));

            float? intensity = null;
            if (Has(E57Slot.Intensity) && !Flagged(E57Slot.IsIntensityInvalid))
            {
                var encoding = layout.Encoding(E57Slot.Intensity);
                intensity = layout.IntensityNormalized
                    ? (float)((double)(ulong)Stored(E57Slot.Intensity) / unchecked((ulong)encoding.Maximum - (ulong)encoding.Minimum))
                    : (float)encoding.Value(Stored(E57Slot.Intensity));
            }

            double? timeStamp = Has(E57Slot.TimeStamp) && !Flagged(E57Slot.IsTimeStampInvalid) ? Value(E57Slot.TimeStamp) : null;

            record = new E57PointRecord(
                new PclPoint(position, Color: color, Intensity: intensity, Index: index),
                recordNumber,
                range,
                Optional(E57Slot.RowIndex),
                Optional(E57Slot.ColumnIndex),
                Optional(E57Slot.ReturnIndex),
                Optional(E57Slot.ReturnCount),
                timeStamp);
            return true;
        }

        // Brings a colour channel to 0..255 between its limits, clamping values outside them.
        private byte Channel(int c)
        {
            var slot = E57Slot.ColorRed + c;
            (double low, double high) = layout.ColorRange[c];
            double value = Value(slot);
            double scaled = (value - low) * 255.0 / (high - low);
            return (byte)Math.Round(Math.Clamp(scaled, 0, 255));
        }
    }
}

/// <summary>What the document reads about a scan from the XML section.</summary>
internal sealed record E57ScanInfo(
    string Id,
    string Name,
    long PointCount,
    ulong FileOffset,
    PclBounds Bounds,
    PclTransform Transform,
    E57RigidPose? Pose,
    E57IndexBounds? IndexBounds,
    E57DateTime? AcquisitionStart,
    E57DateTime? AcquisitionEnd,
    IReadOnlyDictionary<string, string> Properties);

internal readonly record struct E57RigidPose(double W, double X, double Y, double Z, PclVector3 Translation);
