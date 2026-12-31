namespace PclIO.Export;

/// <summary>LAS version written by <see cref="PclLasExporter"/>.</summary>
public enum LasVersion : byte
{
    /// <summary>ASPRS LAS 1.2.</summary>
    V12 = 2,

    /// <summary>ASPRS LAS 1.4.</summary>
    V14 = 4,
}

/// <summary>How a coordinate is rounded to its integer grid index.</summary>
public enum LasGridRounding : byte
{
    /// <summary>
    /// Rounds the double quotient <c>(value - offset) / scale</c> half to even, as the exporter always has for library
    /// callers. A quotient that is exactly 0.5 short of a whole number in double arithmetic can round up, although the
    /// stored scale and value are slightly off that tie. This is the default.
    /// </summary>
    Historical = 0,

    /// <summary>
    /// Rounds the exact quotient of the stored double values half to even, so a point's index follows the true position
    /// of its coordinate on the grid whatever the scale and offset. The CLI selects it with <c>--las-rounding exact</c>.
    /// </summary>
    Exact = 1,
}

/// <summary>Options selecting the LAS version, point format, scale, offset and coordinate system of <see cref="PclLasExporter"/>.</summary>
public sealed record PclLasOptions
{
    private int _pointFormat = 2;
    private double _scale = 0.001;
    private PclVector3? _offset;

    /// <summary>Default options: LAS 1.2, point format 2, scale of 0.001 coordinate units (1 mm for metre-based input), offset from the data, no coordinate system record.</summary>
    public static PclLasOptions Default { get; } = new();

    /// <summary>LAS version to write: 1.2 or 1.4.</summary>
    public LasVersion Version { get; init; } = LasVersion.V12;

    /// <summary>
    /// Point format to write: 2 with LAS 1.2; 6, 7 or 8 with LAS 1.4. Format 6 holds XYZ, intensity, classification and
    /// GPS time; format 7 adds RGB, format 8 adds near infrared (always zero, points carry none).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not 2, 6, 7 or 8.</exception>
    public int PointFormat
    {
        get => _pointFormat;
        init
        {
            if (value is not (2 or 6 or 7 or 8))
                throw new ArgumentOutOfRangeException(nameof(value), "The LAS point format must be 2, 6, 7 or 8.");
            _pointFormat = value;
        }
    }

    /// <summary>
    /// Coordinate units per stored integer step, applied to every axis. The units are those of the exported coordinates
    /// (metres for metre-based input); the value is not converted. The scale must be finite and above zero.
    /// Each rounded (coordinate - offset) / scale must fit a signed 32-bit integer. The default minimum offset
    /// uses only nonnegative indices; an offset inside the data range can use both signs.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not finite or not above zero.</exception>
    public double Scale
    {
        get => _scale;
        init
        {
            if (!double.IsFinite(value) || value <= 0)
                throw new ArgumentOutOfRangeException(nameof(value), "The LAS scale must be finite and above zero.");
            _scale = value;
        }
    }

    /// <summary>
    /// Coordinate offset subtracted before scaling, or null to use the minimum of the data on every axis. Every
    /// component must be finite.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">A component is not finite.</exception>
    public PclVector3? Offset
    {
        get => _offset;
        init
        {
            if (value is { } v && (!double.IsFinite(v.X) || !double.IsFinite(v.Y) || !double.IsFinite(v.Z)))
                throw new ArgumentOutOfRangeException(nameof(value), "The LAS offset must be finite on every axis.");
            _offset = value;
        }
    }

    /// <summary>
    /// How coordinates are rounded to grid indices. The rule depends only on this setting, never on whether the scale
    /// or offset is the default, so an explicit offset equal to the inferred one writes the same indices. The default is
    /// <see cref="LasGridRounding.Historical"/>, which matches earlier releases for library callers.
    /// </summary>
    public LasGridRounding Rounding { get; init; } = LasGridRounding.Historical;

    /// <summary>
    /// Whether to write the coordinate system of the source as a GeoTIFF variable length record for LAS 1.2 when it
    /// names a projected EPSG code that fits in 16 bits (the <c>EPSG:NNNN</c> form). Geographic codes and anything else
    /// are skipped without a record. LAS 1.4 point formats 6 to 8 always write the source's OGC WKT1 coordinate system
    /// and set the WKT global encoding bit; export rejects missing, malformed or unsupported CRS text. The default is false.
    /// </summary>
    public bool WriteCoordinateSystem { get; init; }
}
