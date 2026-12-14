namespace PclIO.Formats.E57;

/// <summary>
/// One record of an E57 scan with the per-point fields that <see cref="PclPoint"/> does not carry.
/// </summary>
/// <param name="Point">The point, as <see cref="E57Scan.ReadPoints"/> returns it.</param>
/// <param name="RecordNumber">Zero-based number of the record in the scan's point data.</param>
/// <param name="Range">Distance from the scanner origin (the origin of the scan's own coordinate system) to the point.</param>
/// <param name="Row">The rowIndex field, or null when the scan has none.</param>
/// <param name="Column">The columnIndex field, or null when the scan has none.</param>
/// <param name="ReturnIndex">The returnIndex field (0 for the first return), or null.</param>
/// <param name="ReturnCount">The returnCount field, or null.</param>
/// <param name="TimeStamp">
/// The timeStamp field in seconds, or null when the scan has none or the record flags it invalid. The standard counts it
/// from the scan's <see cref="E57Scan.AcquisitionStart"/>; it is returned as stored.
/// </param>
public readonly record struct E57PointRecord(
    PclPoint Point,
    long RecordNumber,
    double Range,
    long? Row = null,
    long? Column = null,
    long? ReturnIndex = null,
    long? ReturnCount = null,
    double? TimeStamp = null);

/// <summary>The indexBounds of an E57 scan: the smallest and largest row, column and return index of its points.</summary>
/// <param name="RowMinimum">Smallest rowIndex.</param>
/// <param name="RowMaximum">Largest rowIndex.</param>
/// <param name="ColumnMinimum">Smallest columnIndex.</param>
/// <param name="ColumnMaximum">Largest columnIndex.</param>
/// <param name="ReturnMinimum">Smallest returnIndex.</param>
/// <param name="ReturnMaximum">Largest returnIndex.</param>
public readonly record struct E57IndexBounds(
    long RowMinimum,
    long RowMaximum,
    long ColumnMinimum,
    long ColumnMaximum,
    long ReturnMinimum,
    long ReturnMaximum);

/// <summary>
/// An E57 date and time: seconds of GPS time, counted from the GPS epoch (6 January 1980, 00:00:00 UTC) without leap
/// seconds, as the standard stores it.
/// </summary>
/// <param name="GpsSeconds">Seconds since the GPS epoch.</param>
/// <param name="IsAtomicClockReferenced">True when the file says the time came from an atomic clock reference.</param>
public readonly record struct E57DateTime(double GpsSeconds, bool IsAtomicClockReferenced = false)
{
    /// <summary>The GPS epoch, 6 January 1980, 00:00:00 UTC.</summary>
    public static DateTimeOffset GpsEpoch { get; } = new(1980, 1, 6, 0, 0, 0, TimeSpan.Zero);

    // The UTC days on which GPS time moved one more second ahead of UTC (IERS leap seconds since the GPS epoch).
    // A leap second announced after 1 January 2017 has to be added here.
    private static readonly DateTimeOffset[] LeapSeconds =
    [
        new(1981, 7, 1, 0, 0, 0, TimeSpan.Zero), new(1982, 7, 1, 0, 0, 0, TimeSpan.Zero), new(1983, 7, 1, 0, 0, 0, TimeSpan.Zero),
        new(1985, 7, 1, 0, 0, 0, TimeSpan.Zero), new(1988, 1, 1, 0, 0, 0, TimeSpan.Zero), new(1990, 1, 1, 0, 0, 0, TimeSpan.Zero),
        new(1991, 1, 1, 0, 0, 0, TimeSpan.Zero), new(1992, 7, 1, 0, 0, 0, TimeSpan.Zero), new(1993, 7, 1, 0, 0, 0, TimeSpan.Zero),
        new(1994, 7, 1, 0, 0, 0, TimeSpan.Zero), new(1996, 1, 1, 0, 0, 0, TimeSpan.Zero), new(1997, 7, 1, 0, 0, 0, TimeSpan.Zero),
        new(1999, 1, 1, 0, 0, 0, TimeSpan.Zero), new(2006, 1, 1, 0, 0, 0, TimeSpan.Zero), new(2009, 1, 1, 0, 0, 0, TimeSpan.Zero),
        new(2012, 7, 1, 0, 0, 0, TimeSpan.Zero), new(2015, 7, 1, 0, 0, 0, TimeSpan.Zero), new(2017, 1, 1, 0, 0, 0, TimeSpan.Zero),
    ];

    /// <summary>GPS time minus UTC, in whole seconds, at this time.</summary>
    public int LeapSecondOffset
    {
        get
        {
            int offset = 0;
            for (int i = 0; i < LeapSeconds.Length; i++)
            {
                // The day starts at this many GPS seconds, when GPS time is i + 1 seconds ahead of UTC.
                double start = (LeapSeconds[i] - GpsEpoch).TotalSeconds + i + 1;
                if (GpsSeconds >= start) offset = i + 1;
            }

            return offset;
        }
    }

    /// <summary>A time this many seconds later, for example a point's timeStamp added to the acquisition start.</summary>
    public E57DateTime AddSeconds(double seconds) => this with { GpsSeconds = GpsSeconds + seconds };

    /// <summary>The time in UTC: the GPS epoch plus the seconds, minus the leap seconds between GPS time and UTC.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The time lies outside the range of <see cref="DateTimeOffset"/>.</exception>
    public DateTimeOffset ToUtc()
    {
        if (!double.IsFinite(GpsSeconds)) throw new ArgumentOutOfRangeException(nameof(GpsSeconds), "The E57 time is not a finite number.");
        double ticks = (GpsSeconds - LeapSecondOffset) * TimeSpan.TicksPerSecond;
        double min = (DateTimeOffset.MinValue - GpsEpoch).Ticks;
        double max = (DateTimeOffset.MaxValue - GpsEpoch).Ticks;
        if (ticks < min || ticks > max) throw new ArgumentOutOfRangeException(nameof(GpsSeconds), "The E57 time is outside the supported date range.");
        return GpsEpoch.AddTicks((long)ticks);
    }
}
