namespace PclIO.Internal;

/// <summary>Inverse-transpose direction transform, prepared once for a scan or tile rather than once per point.</summary>
internal readonly record struct SurfaceNormalTransform(
    PclVector3 X, PclVector3 Y, PclVector3 Z, double ScaleX, double ScaleY, double ScaleZ, int Sign)
{
    internal static SurfaceNormalTransform Create(PclTransform transform)
    {
        PclVector3 a, b, c;
        if (transform.Matrix4x4 is { Length: 16 } m)
        {
            a = new(m[0], m[4], m[8]);
            b = new(m[1], m[5], m[9]);
            c = new(m[2], m[6], m[10]);
        }
        else
        {
            a = new(transform.Scale.X, 0, 0);
            b = new(0, transform.Scale.Y, 0);
            c = new(0, 0, transform.Scale.Z);
        }

        // Rescale each column independently before computing cofactors. Positive scaling
        // retains the determinant sign and avoids overflowing or underflowing its magnitude.
        double sx = MaxComponent(a), sy = MaxComponent(b), sz = MaxComponent(c);
        if (!UsableScale(sx) || !UsableScale(sy) || !UsableScale(sz)) return default;

        a = Divide(a, sx);
        b = Divide(b, sy);
        c = Divide(c, sz);
        PclVector3 x = Cross(b, c), y = Cross(c, a), z = Cross(a, b);
        double determinant = a.X * x.X + a.Y * x.Y + a.Z * x.Z;
        // The normalized columns have components bounded by one. A dependent set
        // can still have a nonzero determinant from roundoff; do not invent a sign.
        // Independent column scaling keeps even strongly anisotropic scales usable.
        if (Math.Abs(determinant) <= 1e-14 || !double.IsFinite(determinant)) return default;

        // Normalization cancels determinant magnitude but must retain its sign for reflections.
        return new(x, y, z, sx, sy, sz, Math.Sign(determinant));
    }

    internal PclVector3? Apply(PclVector3 normal)
    {
        if (Sign == 0) return null;
        double magnitude = MaxComponent(normal);
        // A zero or non-finite source normal has no direction to rotate; keep it as stored.
        if (!UsableScale(magnitude)) return normal;
        normal = Divide(normal, magnitude);

        // Only relative inverse column scales survive normalization. Use the smallest
        // participating scale so each weight remains bounded even for anisotropic matrices.
        double scale = Math.Min(normal.X == 0 ? double.PositiveInfinity : ScaleX,
            Math.Min(normal.Y == 0 ? double.PositiveInfinity : ScaleY,
                normal.Z == 0 ? double.PositiveInfinity : ScaleZ));
        double wx = normal.X == 0 ? 0 : normal.X * (scale / ScaleX);
        double wy = normal.Y == 0 ? 0 : normal.Y * (scale / ScaleY);
        double wz = normal.Z == 0 ? 0 : normal.Z * (scale / ScaleZ);
        var placed = X * wx + Y * wy + Z * wz;
        double largest = MaxComponent(placed);
        if (!UsableScale(largest)) return null;
        placed = Divide(placed, largest);
        double length = Math.Sqrt(placed.X * placed.X + placed.Y * placed.Y + placed.Z * placed.Z);
        return Divide(placed, length) * Sign;
    }

    private static bool UsableScale(double value) => double.IsFinite(value) && value > 0;

    private static double MaxComponent(PclVector3 v) =>
        Math.Max(Math.Abs(v.X), Math.Max(Math.Abs(v.Y), Math.Abs(v.Z)));

    private static PclVector3 Divide(PclVector3 v, double scale) =>
        new(v.X / scale, v.Y / scale, v.Z / scale);

    private static PclVector3 Cross(PclVector3 a, PclVector3 b) =>
        new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
}
