namespace PclIO.Internal;

/// <summary>Inverse-transpose direction transform, prepared once for a scan or tile rather than once per point.</summary>
internal readonly struct SurfaceNormalTransform
{
    // A scaled placement whose determinant is below this cannot support a reliable direction.
    private const double MinimumDet = 1e-14;
    // Above this determinant the prepared double inverse is accurate enough for the direct path.
    private const double DirectDet = 1e-2;

    private readonly Prepared? _prepared;

    private SurfaceNormalTransform(Prepared prepared) => _prepared = prepared;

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

        // Rescale each row of the transpose (a column of the placement matrix) independently.
        // Positive scaling retains the determinant sign and avoids overflowing or underflowing it.
        double sx = MaxComponent(a), sy = MaxComponent(b), sz = MaxComponent(c);
        if (!UsableScale(sx) || !UsableScale(sy) || !UsableScale(sz)) return default;

        // Keep the scaled rows in double-double precision: a nearly dependent placement has a
        // determinant that is the cancellation of terms near one, so rounding them to double
        // before dividing would dominate the direction it determines.
        Dd ax = Dd.FromDouble(a.X) / Dd.FromDouble(sx);
        Dd ay = Dd.FromDouble(a.Y) / Dd.FromDouble(sx);
        Dd az = Dd.FromDouble(a.Z) / Dd.FromDouble(sx);
        Dd bx = Dd.FromDouble(b.X) / Dd.FromDouble(sy);
        Dd by = Dd.FromDouble(b.Y) / Dd.FromDouble(sy);
        Dd bz = Dd.FromDouble(b.Z) / Dd.FromDouble(sy);
        Dd cx = Dd.FromDouble(c.X) / Dd.FromDouble(sz);
        Dd cy = Dd.FromDouble(c.Y) / Dd.FromDouble(sz);
        Dd cz = Dd.FromDouble(c.Z) / Dd.FromDouble(sz);

        Dd c00 = by * cz - bz * cy;
        Dd c01 = bz * cx - bx * cz;
        Dd c02 = bx * cy - by * cx;
        Dd c10 = az * cy - ay * cz;
        Dd c11 = ax * cz - az * cx;
        Dd c12 = ay * cx - ax * cy;
        Dd c20 = ay * bz - az * by;
        Dd c21 = az * bx - ax * bz;
        Dd c22 = ax * by - ay * bx;

        // The normalized rows have components bounded by one. A dependent set
        // can still have a nonzero determinant from roundoff; do not invent a sign.
        Dd determinant = ax * c00 + ay * c01 + az * c02;
        double determinantValue = determinant.ToDouble();
        if (!double.IsFinite(determinantValue) || Math.Abs(determinantValue) <= MinimumDet) return default;

        // Invert the fixed scaled matrix once; each point only applies the prepared inverse.
        Dd i00 = c00 / determinant, i01 = c10 / determinant, i02 = c20 / determinant;
        Dd i10 = c01 / determinant, i11 = c11 / determinant, i12 = c21 / determinant;
        Dd i20 = c02 / determinant, i21 = c12 / determinant, i22 = c22 / determinant;
        Dd[] inverse = [i00, i01, i02, i10, i11, i12, i20, i21, i22];
        double[] direct = [
            i00.ToDouble(), i01.ToDouble(), i02.ToDouble(),
            i10.ToDouble(), i11.ToDouble(), i12.ToDouble(),
            i20.ToDouble(), i21.ToDouble(), i22.ToDouble(),
        ];
        return new SurfaceNormalTransform(new Prepared(sx, sy, sz, Math.Abs(determinantValue) >= DirectDet, inverse, direct));
    }

    internal readonly PclVector3? Apply(PclVector3 normal)
    {
        Prepared? prepared = _prepared;
        if (prepared is null) return null;
        double magnitude = MaxComponent(normal);
        // A zero or non-finite source normal has no direction to rotate; keep it as stored.
        if (!UsableScale(magnitude)) return normal;

        if (prepared.Direct)
        {
            // The inverse-transpose right-hand side is the component quotient.
            double qx = normal.X / prepared.ScaleX;
            double qy = normal.Y / prepared.ScaleY;
            double qz = normal.Z / prepared.ScaleZ;
            if (UsableQuotient(qx, normal.X) && UsableQuotient(qy, normal.Y) && UsableQuotient(qz, normal.Z))
            {
                double[] d = prepared.DirectInverse;
                var direct = new PclVector3(
                    d[0] * qx + d[1] * qy + d[2] * qz,
                    d[3] * qx + d[4] * qy + d[5] * qz,
                    d[6] * qx + d[7] * qy + d[8] * qz);
                return Normalize(direct);
            }
        }

        return ApplyPrecise(prepared, normal);
    }

    private static PclVector3? ApplyPrecise(Prepared prepared, PclVector3 normal)
    {
        Weight qx = Quotient(normal.X, prepared.ScaleX);
        Weight qy = Quotient(normal.Y, prepared.ScaleY);
        Weight qz = Quotient(normal.Z, prepared.ScaleZ);
        Dd[] inverse = prepared.Inverse;
        Weight yx = Row(inverse, 0, qx, qy, qz);
        Weight yy = Row(inverse, 3, qx, qy, qz);
        Weight yz = Row(inverse, 6, qx, qy, qz);

        int exponent = int.MinValue;
        if (yx.Nonzero) exponent = Math.Max(exponent, yx.LeadingExponent);
        if (yy.Nonzero) exponent = Math.Max(exponent, yy.LeadingExponent);
        if (yz.Nonzero) exponent = Math.Max(exponent, yz.LeadingExponent);
        if (exponent == int.MinValue) return null;

        // Scale the direction to its largest component for the length, then divide each
        // component's significand before a single final scale so a representable tiny component
        // is rounded only once.
        double x = yx.ToDouble(exponent), y = yy.ToDouble(exponent), z = yz.ToDouble(exponent);
        double length = Math.Sqrt(x * x + y * y + z * z);
        if (!UsableScale(length)) return null;
        var placed = new PclVector3(
            yx.Place(exponent, length),
            yy.Place(exponent, length),
            yz.Place(exponent, length));
        if (!double.IsFinite(placed.X) || !double.IsFinite(placed.Y) || !double.IsFinite(placed.Z)) return null;
        return placed;
    }

    private static Weight Quotient(double component, double axisScale)
    {
        if (component == 0) return default;
        int ce = Math.ILogB(component), se = Math.ILogB(axisScale);
        Dd significand = Dd.FromDouble(Math.ScaleB(component, -ce)) / Dd.FromDouble(Math.ScaleB(axisScale, -se));
        return new Weight(significand, ce - se);
    }

    private static Weight Row(Dd[] inverse, int row, Weight qx, Weight qy, Weight qz)
    {
        Dd tx = default, ty = default, tz = default;
        int exponent = int.MinValue;
        if (qx.Nonzero)
        {
            tx = inverse[row] * qx.Value;
            if (!tx.IsZero) exponent = Math.Max(exponent, qx.Exponent);
        }
        if (qy.Nonzero)
        {
            ty = inverse[row + 1] * qy.Value;
            if (!ty.IsZero) exponent = Math.Max(exponent, qy.Exponent);
        }
        if (qz.Nonzero)
        {
            tz = inverse[row + 2] * qz.Value;
            if (!tz.IsZero) exponent = Math.Max(exponent, qz.Exponent);
        }
        if (exponent == int.MinValue) return default;

        // Each term is scaled to the row's largest exponent before it is added.
        Dd sum = default;
        if (!tx.IsZero) sum += tx.Scale(qx.Exponent - exponent);
        if (!ty.IsZero) sum += ty.Scale(qy.Exponent - exponent);
        if (!tz.IsZero) sum += tz.Scale(qz.Exponent - exponent);
        return sum.IsZero ? default : new Weight(sum, exponent);
    }

    private static PclVector3? Normalize(PclVector3 placed)
    {
        double largest = MaxComponent(placed);
        if (!UsableScale(largest)) return null;
        placed = Divide(placed, largest);
        double length = Math.Sqrt(placed.X * placed.X + placed.Y * placed.Y + placed.Z * placed.Z);
        if (!UsableScale(length)) return null;
        return Divide(placed, length);
    }

    private static bool UsableScale(double value) => double.IsFinite(value) && value > 0;

    private static bool UsableQuotient(double value, double source) => source == 0 || double.IsNormal(value);

    private static double MaxComponent(PclVector3 v) =>
        Math.Max(Math.Abs(v.X), Math.Max(Math.Abs(v.Y), Math.Abs(v.Z)));

    private static PclVector3 Divide(PclVector3 v, double scale) =>
        new(v.X / scale, v.Y / scale, v.Z / scale);

    private sealed class Prepared(
        double scaleX, double scaleY, double scaleZ, bool direct, Dd[] inverse, double[] directInverse)
    {
        internal double ScaleX { get; } = scaleX;
        internal double ScaleY { get; } = scaleY;
        internal double ScaleZ { get; } = scaleZ;
        internal bool Direct { get; } = direct;
        internal Dd[] Inverse { get; } = inverse;
        internal double[] DirectInverse { get; } = directInverse;
    }

    /// <summary>A double-double value whose value is <see cref="Value"/> times 2^<see cref="Exponent"/>.</summary>
    private readonly struct Weight(Dd value, int exponent)
    {
        internal Dd Value { get; } = value;
        internal int Exponent { get; } = exponent;
        internal bool Nonzero => Value.Lo != 0 || Value.Hi != 0;

        internal int LeadingExponent =>
            (Value.Hi != 0 ? Math.ILogB(Math.Abs(Value.Hi)) : Math.ILogB(Math.Abs(Value.Lo))) + Exponent;

        internal double ToDouble(int scaleExponent)
        {
            int shift = Exponent - scaleExponent;
            return Math.ScaleB(Value.Hi, shift) + Math.ScaleB(Value.Lo, shift);
        }

        internal double Place(int scaleExponent, double length)
        {
            int shift = Exponent - scaleExponent;
            return Math.ScaleB(Value.Hi / length, shift) + Math.ScaleB(Value.Lo / length, shift);
        }
    }

    /// <summary>Double-double arithmetic with about 106 bits of precision.</summary>
    private readonly struct Dd(double hi, double lo)
    {
        internal double Hi { get; } = hi;
        internal double Lo { get; } = lo;
        internal bool IsZero => Hi == 0 && Lo == 0;

        internal static Dd FromDouble(double value) => new(value, 0);

        internal double ToDouble() => Hi + Lo;

        internal Dd Scale(int exponent) => new(Math.ScaleB(Hi, exponent), Math.ScaleB(Lo, exponent));

        public static Dd operator -(Dd value) => new(-value.Hi, -value.Lo);

        public static Dd operator +(Dd a, Dd b)
        {
            double s = a.Hi + b.Hi;
            double v = s - a.Hi;
            double e = (a.Hi - (s - v)) + (b.Hi - v) + a.Lo + b.Lo;
            double hi = s + e;
            return new(hi, e - (hi - s));
        }

        public static Dd operator -(Dd a, Dd b) => a + -b;

        public static Dd operator *(Dd a, Dd b)
        {
            double p = a.Hi * b.Hi;
            double e = Math.FusedMultiplyAdd(a.Hi, b.Hi, -p) + a.Hi * b.Lo + a.Lo * b.Hi;
            double hi = p + e;
            return new(hi, e - (hi - p));
        }

        public static Dd operator /(Dd a, Dd b)
        {
            double q1 = a.Hi / b.Hi;
            Dd r = a - FromDouble(q1) * b;
            double q2 = r.Hi / b.Hi;
            double hi = q1 + q2;
            return new(hi, q2 - (hi - q1));
        }
    }
}
