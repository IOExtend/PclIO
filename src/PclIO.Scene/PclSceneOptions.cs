namespace PclIO.Scene;

/// <summary>Options for <see cref="PclSceneReader"/>.</summary>
public sealed record PclSceneOptions
{
    /// <summary>Default options: the file name as model key, at most 1,000,000 points, every point, coordinates taken as metres.</summary>
    public static PclSceneOptions Default { get; } = new();

    /// <summary>
    /// The key of the scene model (<c>SceneModel.Key</c>), which with each scan's <c>SourceId</c> forms the identity that may
    /// be stored outside the scene. Null uses the file name with its extension, for example <c>Site.e57</c>, or the dataset
    /// folder name for a path input (the document file name if the folder is a filesystem root). A document without a file
    /// name needs it. An empty key is invalid, and <see cref="PclSceneReader"/> throws <see cref="ArgumentException"/> for it.
    /// </summary>
    public string? ModelKey { get; init; }

    private readonly long? _maxPoints = 1_000_000;

    /// <summary>
    /// Maximum number of points in the scene across all scans. Null removes the limit. The default caps the scene at
    /// 1,000,000 points. Zero keeps scan metadata without reading points. With filters, <c>points-capped</c> is reported
    /// only for a positive limit and after finding an extra matching point. Must not be negative.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public long? MaxPoints
    {
        get => _maxPoints;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value ?? 0, nameof(value));
            _maxPoints = value;
        }
    }

    /// <summary>Inclusive crop in the transformed source coordinates, before <see cref="MetresPerUnit"/> is applied.
    /// Null disables cropping.</summary>
    public PclBounds? Bounds { get; init; }

    /// <summary>Keep only points with this classification code. Null disables filtering; a code excludes unclassified points.</summary>
    public byte? Classification { get; init; }

    private readonly int _subsampleStep = 1;

    /// <summary>
    /// Subsampling step passed to the engine: 1 keeps every point, N keeps one point in N. Readers apply the step inside
    /// their own internal blocks, so the spacing is approximate and depends on the format's block layout. Must be at least 1.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than 1.</exception>
    public int SubsampleStep
    {
        get => _subsampleStep;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1, nameof(value));
            _subsampleStep = value;
        }
    }

    /// <summary>Receives each retained point in scene order with the id of its geometry, before the scene discards point attributes.</summary>
    public Action<int, PclPoint>? PointObserver { get; init; }

    private readonly int _maxDegreeOfParallelism = 1;

    /// <summary>Maximum degree of parallelism for the source point reader. Formats that do not support it read sequentially.</summary>
    public int MaxDegreeOfParallelism
    {
        get => _maxDegreeOfParallelism;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1, nameof(value));
            _maxDegreeOfParallelism = value;
        }
    }

    private readonly double _metresPerUnit = 1.0;

    /// <summary>
    /// Metres in one unit of the source coordinates, applied to every point position. The scene is in metres; most
    /// scanner formats store metres, so the default is 1. Set it when the source uses another unit, for example 0.3048
    /// for a LAS file in feet. Must be finite and above zero.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not finite or not above zero.</exception>
    public double MetresPerUnit
    {
        get => _metresPerUnit;
        init
        {
            if (!double.IsFinite(value) || value <= 0)
                throw new ArgumentOutOfRangeException(nameof(value), "The metres-per-unit factor must be finite and above zero.");
            _metresPerUnit = value;
        }
    }
}
