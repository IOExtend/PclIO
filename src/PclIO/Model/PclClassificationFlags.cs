namespace PclIO;

/// <summary>Point classification flags, independent of the LAS class code.</summary>
[Flags]
public enum PclClassificationFlags : byte
{
    /// <summary>No classification flags are set.</summary>
    None = 0,
    /// <summary>The point was generated rather than measured.</summary>
    Synthetic = 1,
    /// <summary>The point is a model key-point.</summary>
    KeyPoint = 2,
    /// <summary>The point is withheld from processing.</summary>
    Withheld = 4,
    /// <summary>The point is in an overlap region.</summary>
    Overlap = 8,
}
