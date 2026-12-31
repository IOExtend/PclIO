using System.Globalization;

namespace PclIO.Export;

// Validates the structure and required values of a CRS per OGC 01-009, sections 7.1–7.2.
// This is not a CRS registry: it does not resolve authority codes or projection methods.
internal ref struct LasWkt1(ReadOnlySpan<char> text)
{
    private ReadOnlySpan<char> _rest = text;
    private const int MaxDepth = 32;
    private enum AxisRole { Any, Horizontal, Vertical }
    private const int AxisNorthSouth = 1, AxisEastWest = 2, AxisUpDown = 4;
    private int _axisLine; // line of the AXIS direction read last; 0 when the direction has no known line
    private int _axisDirection; // bit unique to the AXIS direction word read last; 0 when the word is unknown
    private const int North = 1, South = 2; // values of _axisDirection
    private double _number; // number read last
    private double _unit; // factor of the UNIT read last
    private ReadOnlySpan<char> _projection; // name of the PROJECTION read last
    private double _latitude; // origin or centre latitude of that projection; NaN when absent

    public static bool IsCoordinateSystem(ReadOnlySpan<char> text)
    {
        var reader = new LasWkt1(text);
        return text.IndexOf('\0') < 0 && reader.Crs(0) && reader._rest.TrimStart().IsEmpty;
    }

    // E57 Cartesian coordinates are metres. Only a CRS with compatible Cartesian axes can
    // label an unchanged export; the geographic CRS nested inside PROJCS still uses angular units.
    public static bool IsMetreCartesianCoordinateSystem(ReadOnlySpan<char> text)
    {
        var reader = new LasWkt1(text);
        return text.IndexOf('\0') < 0 && reader.Crs(0, requireMetres: true) && reader._rest.TrimStart().IsEmpty;
    }

    // Some readers only accept the square-bracket form. Delimiters within quoted names are not syntax.
    public static void UseSquareBrackets(Span<byte> utf8)
    {
        bool quoted = false;
        foreach (ref byte c in utf8)
        {
            if (c == '"') quoted = !quoted; // doubled quotes are two toggles
            else if (!quoted && c == '(') c = (byte)'[';
            else if (!quoted && c == ')') c = (byte)']';
        }
    }

    private bool Crs(int depth, AxisRole role = AxisRole.Any, bool requireMetres = false)
    {
        if (depth == MaxDepth) return false;
        string kind = Word();
        if (role == AxisRole.Horizontal && kind is not ("GEOGCS" or "PROJCS" or "LOCAL_CS")) return false;
        if (requireMetres && kind is not ("PROJCS" or "GEOCCS" or "LOCAL_CS" or "COMPD_CS")
            && !(kind == "VERT_CS" && role == AxisRole.Vertical)) return false;
        if (!Open(out char end) || !Quoted()) return false;
        bool valid = kind switch
        {
            "GEOGCS" => Child("DATUM") && Child("PRIMEM") && Child("UNIT") && Axes(2, 2, role) && Authority(),
            "PROJCS" => Comma() && CrsNamed("GEOGCS", depth) && ProjectedBody(requireMetres),
            "GEOCCS" => Child("DATUM") && Child("PRIMEM") && Child("UNIT", requireMetres: requireMetres) && Axes(3, 3) && Authority(),
            "VERT_CS" => Child("VERT_DATUM") && Child("UNIT", requireMetres: requireMetres) && Axes(1, 1, role) && Authority(),
            "LOCAL_CS" => Child("LOCAL_DATUM") && Child("UNIT", requireMetres: requireMetres)
                && LocalAxes(2, role == AxisRole.Horizontal ? 2 : 3, role) && Authority(),
            // LAS XYZ fits a two-axis horizontal CRS followed by a one-axis vertical CRS.
            "COMPD_CS" => Comma() && Crs(depth + 1, AxisRole.Horizontal, requireMetres) && Comma()
                && CrsNamed("VERT_CS", depth, AxisRole.Vertical, requireMetres) && Authority(),
            "FITTED_CS" => Comma() && Transform(depth + 1) && Comma() && Crs(depth + 1),
            _ => false,
        };
        return valid && Take(end);
    }

    private bool CrsNamed(string kind, int depth, AxisRole role = AxisRole.Any, bool requireMetres = false)
    {
        var lookahead = this;
        return lookahead.Identifier().Equals(kind, StringComparison.OrdinalIgnoreCase) && Crs(depth + 1, role, requireMetres);
    }

    // The rest of a PROJCS after its base GEOGCS. Projected XY axes are always horizontal, even when the CRS
    // stands alone.
    private bool ProjectedBody(bool requireMetres)
    {
        double radiansPerUnit = _unit; // the base GEOGCS's UNIT, which angular parameters use
        return Child("PROJECTION") && Parameters() && Child("UNIT", requireMetres: requireMetres)
            && ProjectedAxes(AxisRole.Horizontal, PoleAxisDirection(radiansPerUnit)) && Authority();
    }

    // The direction both axes of a pole-centred projection may declare: away from the pole, so SOUTH around
    // the north pole and NORTH around the south pole. 0 for any other projection.
    private int PoleAxisDirection(double radiansPerUnit)
    {
        double latitude = _latitude * radiansPerUnit;
        bool centredOnPole = Math.Abs(Math.Abs(latitude) - Math.PI / 2) < 1e-9;
        return _projection.ToString().ToUpperInvariant() switch
        {
            // Its latitude of origin is the pole itself or a standard parallel in the same hemisphere.
            "POLAR_STEREOGRAPHIC" => latitude > 0 ? South : latitude < 0 ? North : 0,
            "STEREOGRAPHIC_NORTH_POLE" => South,
            "STEREOGRAPHIC_SOUTH_POLE" => North,
            "STEREOGRAPHIC" or "POLAR_STEREOGRAPHIC_VARIANT_A" or "LAMBERT_AZIMUTHAL_EQUAL_AREA" or "AZIMUTHAL_EQUIDISTANT"
                when centredOnPole => latitude > 0 ? South : North,
            _ => 0,
        };
    }

    private bool Transform(int depth)
    {
        if (depth == MaxDepth) return false;
        string kind = Word();
        if (!Open(out char end)) return false;
        switch (kind)
        {
            case "PARAM_MT":
                if (!Quoted() || !Parameters()) return false;
                break;
            case "CONCAT_MT":
                do { if (!Transform(depth + 1)) return false; } while (Comma());
                break;
            case "INVERSE_MT":
                if (!Transform(depth + 1)) return false;
                break;
            case "PASSTHROUGH_MT":
                if (!Number(out double ordinate) || ordinate < 0 || ordinate != Math.Truncate(ordinate)
                    || !Comma() || !Transform(depth + 1)) return false;
                break;
            default:
                return false;
        }
        return Take(end);
    }

    private bool Child(string kind, AxisRole role = AxisRole.Any, bool requireMetres = false)
    {
        if (!Comma() || !Identifier().Equals(kind, StringComparison.OrdinalIgnoreCase) || !Open(out char end)) return false;
        if (kind == "TOWGS84")
        {
            // WKT1 also commonly uses the three-parameter (translation-only) form.
            int count = 0;
            do
            {
                if (++count > 7 || !Number(out _)) return false;
            } while (Comma());
            return count is 3 or 7 && Take(end);
        }
        if (!Quoted(out var name)) return false;
        bool valid = kind switch
        {
            "DATUM" => Child("SPHEROID") && Optional("TOWGS84") && Authority(),
            "SPHEROID" => Comma() && Number(out double major) && major > 0
                && Comma() && Number(out double inverseFlattening) && (inverseFlattening == 0 || inverseFlattening > 1)
                && Authority(),
            "PROJECTION" => Authority(),
            "UNIT" => Comma() && Number(out double factor) && factor > 0 && (!requireMetres || factor == 1) && Authority(),
            "PRIMEM" or "VERT_DATUM" or "LOCAL_DATUM" => Comma() && Number(out _) && Authority(),
            "PARAMETER" => Comma() && Number(out _),
            "AUTHORITY" => Comma() && Quoted(),
            "AXIS" => Comma() && AxisDirection(role),
            _ => false,
        };
        // Keep what decides whether a projected CRS is centred on a pole.
        if (kind == "UNIT") _unit = _number;
        else if (kind == "PROJECTION") { _projection = name; _latitude = double.NaN; }
        else if (kind == "PARAMETER" && (name.Equals("latitude_of_origin", StringComparison.OrdinalIgnoreCase)
            || name.Equals("latitude_of_center", StringComparison.OrdinalIgnoreCase)
            || name.Equals("latitude of natural origin", StringComparison.OrdinalIgnoreCase))) _latitude = _number;
        return valid && Take(end);
    }

    private bool Parameters()
    {
        while (HasChild("PARAMETER"))
            if (!Child("PARAMETER")) return false;
        return true;
    }

    private bool AxisDirection(AxisRole role)
    {
        string direction = Word();
        // Opposite directions share a line; OTHER has no known line.
        _axisLine = direction switch
        {
            "NORTH" or "SOUTH" => AxisNorthSouth,
            "EAST" or "WEST" => AxisEastWest,
            "UP" or "DOWN" => AxisUpDown,
            _ => 0,
        };
        _axisDirection = direction switch
        {
            "NORTH" => North,
            "SOUTH" => South,
            "EAST" => 4,
            "WEST" => 8,
            "UP" => 16,
            "DOWN" => 32,
            _ => 0,
        };
        return direction switch
        {
            "NORTH" or "SOUTH" or "EAST" or "WEST" => role is AxisRole.Any or AxisRole.Horizontal,
            "UP" or "DOWN" => role is AxisRole.Any or AxisRole.Vertical,
            "OTHER" => role == AxisRole.Any,
            _ => false,
        };
    }

    private bool Axes(int minWhenPresent, int max, AxisRole role = AxisRole.Any)
    {
        int count = 0;
        while (HasChild("AXIS"))
            if (++count > max || !Child("AXIS", role)) return false;
        return count == 0 || count >= minWhenPresent;
    }

    // Projected XY axes must span the plane, so they may not share a line. A pole-centred projection is the
    // exception: its axes point away from the pole along different meridians, so WKT1 repeats one direction.
    private bool ProjectedAxes(AxisRole role, int poleDirection)
    {
        int count = 0;
        int line = 0, direction = 0;
        while (HasChild("AXIS"))
        {
            if (++count > 2 || !Child("AXIS", role)) return false;
            if (count == 1) (line, direction) = (_axisLine, _axisDirection);
            else if (_axisLine == line && (direction != poleDirection || _axisDirection != poleDirection)) return false;
        }
        return count == 0 || count == 2;
    }

    // A local basis must not repeat a line: two Up axes, or East with West, do not define Cartesian axes.
    private bool LocalAxes(int min, int max, AxisRole role)
    {
        int count = 0;
        int lines = 0;
        while (HasChild("AXIS"))
        {
            if (++count > max || !Child("AXIS", role)) return false;
            if ((lines & _axisLine) != 0) return false;
            lines |= _axisLine;
        }
        return count >= min;
    }

    private bool Authority() => Optional("AUTHORITY");
    private bool Optional(string kind) => !HasChild(kind) || Child(kind);

    private bool HasChild(string kind)
    {
        var lookahead = this;
        return lookahead.Comma() && lookahead.Identifier().Equals(kind, StringComparison.OrdinalIgnoreCase);
    }

    private string Word() => Identifier().ToString().ToUpperInvariant();

    private ReadOnlySpan<char> Identifier()
    {
        _rest = _rest.TrimStart();
        int i = 0;
        while (i < _rest.Length && (char.IsAsciiLetterOrDigit(_rest[i]) || _rest[i] == '_')) i++;
        var word = _rest[..i];
        _rest = _rest[i..];
        return word;
    }

    private bool Open(out char end)
    {
        if (Take('[')) { end = ']'; return true; }
        if (Take('(')) { end = ')'; return true; }
        end = default;
        return false;
    }

    private bool Comma() => Take(',');

    private bool Take(char token)
    {
        _rest = _rest.TrimStart();
        if (_rest.IsEmpty || _rest[0] != token) return false;
        _rest = _rest[1..];
        return true;
    }

    private bool Quoted() => Quoted(out _);

    // The content is returned as written: a doubled quote stays doubled.
    private bool Quoted(out ReadOnlySpan<char> content)
    {
        content = default;
        if (!Take('"')) return false;
        var start = _rest;
        bool hasText = false;
        while (true)
        {
            int quote = _rest.IndexOf('"');
            if (quote < 0) return false;
            hasText |= !_rest[..quote].Trim().IsEmpty;
            _rest = _rest[(quote + 1)..];
            if (_rest.IsEmpty || _rest[0] != '"')
            {
                content = start[..(start.Length - _rest.Length - 1)];
                return hasText;
            }
            hasText = true; // a doubled quote is literal text
            _rest = _rest[1..];
        }
    }

    private bool Number(out double value)
    {
        _rest = _rest.TrimStart();
        int i = 0;
        while (i < _rest.Length && (char.IsAsciiDigit(_rest[i]) || _rest[i] is '+' or '-' or '.' or 'e' or 'E')) i++;
        bool valid = double.TryParse(_rest[..i], NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            && double.IsFinite(value);
        _number = value;
        _rest = _rest[i..];
        return valid;
    }
}
