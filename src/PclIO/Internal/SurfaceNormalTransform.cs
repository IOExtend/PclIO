namespace PclIO.Internal;

/// <summary>Inverse-transpose direction transform, prepared once for a scan or tile rather than once per point.</summary>
internal readonly record struct SurfaceNormalTransform(
    PclVector3 A, PclVector3 B, PclVector3 C, double ScaleX, double ScaleY, double ScaleZ, int Sign)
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

        // Rescale each column independently before computing the determinant. Positive scaling
        // retains the determinant sign and avoids overflowing or underflowing its magnitude.
        double sx = MaxComponent(a), sy = MaxComponent(b), sz = MaxComponent(c);
        if (!UsableScale(sx) || !UsableScale(sy) || !UsableScale(sz)) return default;

        a = Divide(a, sx);
        b = Divide(b, sy);
        c = Divide(c, sz);
        double determinant = a.X * (b.Y * c.Z - b.Z * c.Y) +
            a.Y * (b.Z * c.X - b.X * c.Z) +
            a.Z * (b.X * c.Y - b.Y * c.X);
        // The normalized columns have components bounded by one. A dependent set
        // can still have a nonzero determinant from roundoff; do not invent a sign.
        // Independent column scaling keeps even strongly anisotropic scales usable.
        if (Math.Abs(determinant) <= 1e-14 || !double.IsFinite(determinant)) return default;

        // Solving with the scaled columns retains their conditioning without cofactor cancellation.
        return new(a, b, c, sx, sy, sz, Math.Sign(determinant));
    }

    internal PclVector3? Apply(PclVector3 normal)
    {
        if (Sign == 0) return null;
        double magnitude = MaxComponent(normal);
        // A zero or non-finite source normal has no direction to rotate; keep it as stored.
        if (!UsableScale(magnitude)) return normal;

        // The inverse-transpose right-hand side is the component quotient. Form the quotients
        // directly while they are ordinary doubles so a small component survives even when the
        // ratio of two scales would round it away.
        double qx = normal.X / ScaleX, qy = normal.Y / ScaleY, qz = normal.Z / ScaleZ;
        if (!UsableQuotient(qx, normal.X) || !UsableQuotient(qy, normal.Y) || !UsableQuotient(qz, normal.Z))
        {
            // Keep each quotient as a signed significand and a separate binary exponent so an
            // extreme scale difference still only needs the relative exponents.
            var (mx, ex) = Quotient(normal.X, ScaleX);
            var (my, ey) = Quotient(normal.Y, ScaleY);
            var (mz, ez) = Quotient(normal.Z, ScaleZ);
            int exponent = Math.Max(ex, Math.Max(ey, ez));
            if (exponent == int.MinValue) return null;
            qx = mx == 0 ? 0 : Math.ScaleB(mx, ex - exponent);
            qy = my == 0 ? 0 : Math.ScaleB(my, ey - exponent);
            qz = mz == 0 ? 0 : Math.ScaleB(mz, ez - exponent);
        }
        else
        {
            // A power-of-two scale keeps every quotient bit-exact, so a nearly dependent solve
            // retains the cancellations between its right-hand side components.
            double largestWeight = Math.Max(Math.Abs(qx), Math.Max(Math.Abs(qy), Math.Abs(qz)));
            if (!UsableScale(largestWeight)) return null;
            int exponent = Math.ILogB(largestWeight);
            qx = Math.ScaleB(qx, -exponent);
            qy = Math.ScaleB(qy, -exponent);
            qz = Math.ScaleB(qz, -exponent);
        }

        // Solve A'^T y = q with partial pivoting. The scaled rows are the three columns of the
        // placement matrix, whose inverse transpose is the surface-normal direction.
        Span<double> m = stackalloc double[12];
        m[0] = A.X; m[1] = A.Y; m[2] = A.Z; m[3] = qx;
        m[4] = B.X; m[5] = B.Y; m[6] = B.Z; m[7] = qy;
        m[8] = C.X; m[9] = C.Y; m[10] = C.Z; m[11] = qz;
        for (int col = 0; col < 3; col++)
        {
            int pivot = col;
            double best = Math.Abs(m[col * 4 + col]);
            for (int row = col + 1; row < 3; row++)
            {
                double value = Math.Abs(m[row * 4 + col]);
                if (value > best)
                {
                    best = value;
                    pivot = row;
                }
            }
            if (pivot != col)
            {
                for (int k = 0; k < 4; k++)
                    (m[col * 4 + k], m[pivot * 4 + k]) = (m[pivot * 4 + k], m[col * 4 + k]);
            }
            double diagonal = m[col * 4 + col];
            if (!UsableScale(Math.Abs(diagonal))) return null;
            for (int row = col + 1; row < 3; row++)
            {
                double factor = m[row * 4 + col] / diagonal;
                if (factor == 0) continue;
                for (int k = col; k < 4; k++)
                    m[row * 4 + k] -= factor * m[col * 4 + k];
            }
        }

        double yz = m[11] / m[10];
        double yy = (m[7] - m[6] * yz) / m[5];
        double yx = (m[3] - m[1] * yy - m[2] * yz) / m[0];
        var placed = new PclVector3(yx, yy, yz);
        double largest = MaxComponent(placed);
        if (!UsableScale(largest)) return null;
        placed = Divide(placed, largest);
        double length = Math.Sqrt(placed.X * placed.X + placed.Y * placed.Y + placed.Z * placed.Z);
        if (!UsableScale(length)) return null;
        return Divide(placed, length);
    }

    private static bool UsableScale(double value) => double.IsFinite(value) && value > 0;

    private static bool UsableQuotient(double value, double source) => source == 0 || double.IsNormal(value);

    private static (double Significand, int Exponent) Quotient(double component, double axisScale)
    {
        if (component == 0) return (0, int.MinValue);
        int ce = Math.ILogB(component), se = Math.ILogB(axisScale);
        return (Math.ScaleB(component, -ce) / Math.ScaleB(axisScale, -se), ce - se);
    }

    private static double MaxComponent(PclVector3 v) =>
        Math.Max(Math.Abs(v.X), Math.Max(Math.Abs(v.Y), Math.Abs(v.Z)));

    private static PclVector3 Divide(PclVector3 v, double scale) =>
        new(v.X / scale, v.Y / scale, v.Z / scale);
}
