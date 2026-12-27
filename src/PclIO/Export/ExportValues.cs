namespace PclIO.Export;

/// <summary>Value checks and normalisation shared by the exporters.</summary>
internal static class ExportValues
{
    // F4 on a finite double needs at most 315 characters (sign, 309 integer digits, dot and four decimals).
    // Three coordinates plus spaces, signed intensity, RGB and LF fit in this reusable buffer.
    public const int FixedCoordinateRowCapacity = 1024;

    // Preserve the Write(string) contract for custom TextWriter implementations and subclasses.
    public static bool SupportsSpanRows(TextWriter writer) =>
        writer.GetType() == typeof(StreamWriter) || writer.GetType() == typeof(StringWriter);

    public static void WriteRow(TextWriter writer, ReadOnlySpan<char> row, bool writeSpan)
    {
        if (writeSpan) writer.Write(row);
        else writer.Write(row.ToString());
    }

    /// <summary>True when all three coordinates are finite (not NaN or infinity).</summary>
    public static bool IsFinite(PclVector3 p) => double.IsFinite(p.X) && double.IsFinite(p.Y) && double.IsFinite(p.Z);

    /// <summary>Clamps a normalised intensity to 0..1; null and NaN mean "no intensity".</summary>
    public static float? Intensity01(float? value) =>
        value is { } f && !float.IsNaN(f) ? Math.Clamp(f, 0f, 1f) : null;
}
