using System.Xml.Linq;
using PclIO.Internal;

namespace PclIO.Formats.E57;

/// <summary>The prototype fields that the reader decodes, in the order of <see cref="E57PointLayout.Field"/>.</summary>
internal enum E57Slot
{
    CartesianX,
    CartesianY,
    CartesianZ,
    SphericalRange,
    SphericalAzimuth,
    SphericalElevation,
    ColorRed,
    ColorGreen,
    ColorBlue,
    Intensity,
    CartesianInvalidState,
    SphericalInvalidState,
    IsColorInvalid,
    IsIntensityInvalid,
    RowIndex,
    ColumnIndex,
    ReturnIndex,
    ReturnCount,
    TimeStamp,
    IsTimeStampInvalid,
}

/// <summary>
/// Which prototype field holds each decoded value and how it is stored, derived from the point prototype in the XML
/// section. Streams are numbered in prototype order; every field is stored by the bit-pack codec.
/// </summary>
internal sealed class E57PointLayout
{
    // Reader limit on the number of fields in a prototype: a data packet header holds at most 65535 streams.
    private const int MaxFields = 65535;

    private static readonly int SlotCount = Enum.GetValues<E57Slot>().Length;

    private static readonly Dictionary<string, E57Slot> SlotNames = new(StringComparer.Ordinal)
    {
        ["cartesianX"] = E57Slot.CartesianX,
        ["cartesianY"] = E57Slot.CartesianY,
        ["cartesianZ"] = E57Slot.CartesianZ,
        ["sphericalRange"] = E57Slot.SphericalRange,
        ["sphericalAzimuth"] = E57Slot.SphericalAzimuth,
        ["sphericalElevation"] = E57Slot.SphericalElevation,
        ["colorRed"] = E57Slot.ColorRed,
        ["colorGreen"] = E57Slot.ColorGreen,
        ["colorBlue"] = E57Slot.ColorBlue,
        ["intensity"] = E57Slot.Intensity,
        ["cartesianInvalidState"] = E57Slot.CartesianInvalidState,
        ["sphericalInvalidState"] = E57Slot.SphericalInvalidState,
        ["isColorInvalid"] = E57Slot.IsColorInvalid,
        ["isIntensityInvalid"] = E57Slot.IsIntensityInvalid,
        ["rowIndex"] = E57Slot.RowIndex,
        ["columnIndex"] = E57Slot.ColumnIndex,
        ["returnIndex"] = E57Slot.ReturnIndex,
        ["returnCount"] = E57Slot.ReturnCount,
        ["timeStamp"] = E57Slot.TimeStamp,
        ["isTimeStampInvalid"] = E57Slot.IsTimeStampInvalid,
    };

    private readonly int[] _field;
    private readonly E57FieldEncoding?[] _encoding;

    public int StreamCount { get; }

    /// <summary>True when the scan stores spherical coordinates (range, azimuth, elevation) instead of Cartesian ones.</summary>
    public bool IsSpherical { get; private set; }

    /// <summary>Lower and upper limit used to bring each colour channel to 0..255.</summary>
    public (double Low, double High)[] ColorRange { get; } = new (double, double)[3];

    /// <summary>True when intensity is an Integer field, decoded as its position between the field limits (0..1).</summary>
    public bool IntensityNormalized { get; private set; }

    public bool HasColor => Has(E57Slot.ColorRed);

    private E57PointLayout(int streamCount)
    {
        StreamCount = streamCount;
        _field = new int[SlotCount];
        Array.Fill(_field, -1);
        _encoding = new E57FieldEncoding?[SlotCount];
    }

    /// <summary>Prototype field (stream) index of a slot, or -1 when it is not decoded.</summary>
    public int Field(E57Slot slot) => _field[(int)slot];

    /// <summary>Encoding of a decoded slot.</summary>
    public E57FieldEncoding Encoding(E57Slot slot) => _encoding[(int)slot] ?? throw new InvalidOperationException($"{slot} is not decoded.");

    public bool Has(E57Slot slot) => _field[(int)slot] >= 0;

    /// <summary>
    /// Builds the layout, or returns null and a reason when the prototype uses an encoding that is not decoded.
    /// Coordinate fields with malformed limits fail the file; auxiliary fields of that kind stay unread.
    /// </summary>
    /// <param name="points">The points element of the scan.</param>
    /// <param name="ns">Namespace of the E57 XML.</param>
    /// <param name="colorLimits">Colour limits of the scan (red, green and blue low and high), or null.</param>
    /// <param name="unsupportedReason">Why the points cannot be decoded, when the result is null.</param>
    public static E57PointLayout? Create(XElement points, XNamespace ns, (double Low, double High)[]? colorLimits, out string? unsupportedReason)
    {
        unsupportedReason = null;
        if (points.Element(ns + "codecs") is { HasElements: true } codecs)
        {
            unsupportedReason = $"the scan uses compressed vector codecs other than plain bit-packing ({DescribeCodecs(codecs)})";
            return null;
        }

        var prototype = points.Element(ns + "prototype");
        if (prototype == null)
        {
            unsupportedReason = "the scan has no point prototype";
            return null;
        }

        var fields = prototype.Elements().ToList();
        if (fields.Count == 0 || fields.Count > MaxFields)
        {
            unsupportedReason = "the point prototype has no fields or more than 65535 fields";
            return null;
        }

        var layout = new E57PointLayout(fields.Count);
        for (int i = 0; i < fields.Count; i++)
        {
            var field = fields[i];
            if (field.Name.Namespace != ns || !SlotNames.TryGetValue(field.Name.LocalName, out var slot)) continue;
            if (layout.Has(slot))
            {
                if (slot <= E57Slot.SphericalElevation)
                {
                    unsupportedReason = $"the point prototype repeats {field.Name.LocalName}";
                    return null;
                }

                continue;
            }

            bool isCoordinate = slot <= E57Slot.SphericalElevation;
            E57FieldEncoding? encoding;
            try
            {
                encoding = E57FieldEncoding.Read(field);
            }
            catch (InvalidDataException) when (!isCoordinate)
            {
                continue;
            }

            if (encoding == null)
            {
                if (isCoordinate)
                {
                    unsupportedReason = $"the {field.Name.LocalName} field is not a Float, Integer or ScaledInteger";
                    return null;
                }

                continue;
            }

            // Indices and counts are whole numbers; a Float in those places stays unread. Some writers store
            // validity flags as Float, which is read as set when not zero.
            if (slot >= E57Slot.RowIndex && slot != E57Slot.TimeStamp && !encoding.IsInteger) continue;

            layout._field[(int)slot] = i;
            layout._encoding[(int)slot] = encoding;
        }

        bool hasCartesian = layout.Has(E57Slot.CartesianX) && layout.Has(E57Slot.CartesianY) && layout.Has(E57Slot.CartesianZ);
        bool hasSpherical = layout.Has(E57Slot.SphericalRange) && layout.Has(E57Slot.SphericalAzimuth) && layout.Has(E57Slot.SphericalElevation);
        if (hasCartesian && hasSpherical)
        {
            unsupportedReason = "the point prototype has both cartesian and spherical coordinates";
            return null;
        }

        if (!hasCartesian && !hasSpherical)
        {
            bool sawSpherical = layout.Has(E57Slot.SphericalRange) || layout.Has(E57Slot.SphericalAzimuth) || layout.Has(E57Slot.SphericalElevation);
            unsupportedReason = sawSpherical
                ? "the point prototype lacks sphericalRange, sphericalAzimuth or sphericalElevation"
                : "the point prototype lacks cartesianX, cartesianY or cartesianZ";
            return null;
        }

        layout.IsSpherical = hasSpherical;
        layout.ResolveColor(colorLimits);
        layout.ResolveIntensity();
        return layout;
    }

    // Colour is all-or-nothing. Each channel is brought to 0..255 between the scan's colour limits, or between the
    // limits of an Integer or ScaledInteger field when the scan states none. A Float channel needs colour limits.
    private void ResolveColor((double Low, double High)[]? colorLimits)
    {
        for (int c = 0; c < 3; c++)
        {
            var slot = E57Slot.ColorRed + c;
            if (!Has(slot))
            {
                ClearColor();
                return;
            }

            var encoding = Encoding(slot);
            (double low, double high) = colorLimits?[c] ?? (encoding.IsInteger ? (encoding.DecodedMinimum, encoding.DecodedMaximum) : (0, 0));
            if (!(high > low) || !double.IsFinite(high - low))
            {
                ClearColor();
                return;
            }

            ColorRange[c] = (low, high);
        }
    }

    private void ClearColor()
    {
        for (int c = 0; c < 3; c++)
        {
            _field[(int)(E57Slot.ColorRed + c)] = -1;
            _encoding[(int)(E57Slot.ColorRed + c)] = null;
        }
    }

    // Intensity is a Float used as-is, a ScaledInteger decoded with its scale and offset, or an Integer brought to
    // 0..1 between the field limits. An Integer whose limits are equal carries no intensity.
    private void ResolveIntensity()
    {
        if (!Has(E57Slot.Intensity)) return;
        var encoding = Encoding(E57Slot.Intensity);
        if (encoding.Type != E57FieldType.Integer) return;
        if (encoding.Maximum > encoding.Minimum)
        {
            IntensityNormalized = true;
            return;
        }

        _field[(int)E57Slot.Intensity] = -1;
        _encoding[(int)E57Slot.Intensity] = null;
    }

    // Names the codecs of a scan for the rejection message without assuming their shape: the distinct element
    // names inside the codecs vector, at most eight of them.
    private static string DescribeCodecs(XElement codecs) =>
        string.Join(", ", codecs.DescendantNodes().OfType<XElement>().Select(e => e.Name.LocalName).Distinct().Take(8));
}

/// <summary>
/// Turns data packets into records: the bytes of each decoded field are gathered into its own bit stream, and a record
/// is complete when every decoded stream holds it.
/// </summary>
internal sealed class E57RecordDecoder
{
    // Bytes held for records that are not complete yet; a file whose streams drift further apart is not decoded.
    private const long MaxBufferedBytes = 64L * 1024 * 1024;

    private readonly E57BitStream[] _streams;
    private readonly int[] _streamFields;
    private readonly int[] _slotStream;

    public E57RecordDecoder(E57PointLayout layout)
    {
        var fields = new List<int>();
        var slotCount = Enum.GetValues<E57Slot>().Length;
        _slotStream = new int[slotCount];
        Array.Fill(_slotStream, -1);
        for (int s = 0; s < slotCount; s++)
        {
            int field = layout.Field((E57Slot)s);
            if (field < 0) continue;
            int index = fields.IndexOf(field);
            if (index < 0)
            {
                index = fields.Count;
                fields.Add(field);
            }

            _slotStream[s] = index;
        }

        _streamFields = [.. fields];
        _streams = new E57BitStream[_streamFields.Length];
        for (int i = 0; i < _streams.Length; i++)
        {
            var slot = Array.IndexOf(_slotStream, i);
            _streams[i] = new E57BitStream(layout.Encoding((E57Slot)slot));
        }

        Stored = new ulong[_streams.Length];
    }

    /// <summary>Stored bits of the current record, per decoded stream.</summary>
    public ulong[] Stored { get; }

    /// <summary>Index into <see cref="Stored"/> of a slot.</summary>
    public int StreamOf(E57Slot slot) => _slotStream[(int)slot];

    /// <summary>Adds the decoded fields of a data packet; returns the number of bytes taken.</summary>
    public int Append(ReadOnlySpan<byte> packet, int[] starts, int[] lengths)
    {
        int taken = 0;
        long buffered = 0;
        for (int i = 0; i < _streams.Length; i++)
        {
            int field = _streamFields[i];
            _streams[i].Append(packet.Slice(starts[field], lengths[field]));
            taken += lengths[field];
            buffered += _streams[i].BufferedBytes;
        }

        if (buffered > MaxBufferedBytes)
            throw FormatError.Unsupported("E57 data packets whose fields are too far out of step to be decoded.");
        return taken;
    }

    /// <summary>Records that every decoded stream holds; unbounded when every decoded field is stored in no bits.</summary>
    public long Available
    {
        get
        {
            long available = long.MaxValue;
            foreach (var stream in _streams) available = Math.Min(available, stream.AvailableRecords);
            return available;
        }
    }

    /// <summary>Reads the next record into <see cref="Stored"/>.</summary>
    public void Next()
    {
        for (int i = 0; i < _streams.Length; i++) Stored[i] = _streams[i].ReadStored();
    }
}
