using System.Globalization;
using System.Xml.Linq;
using PclIO.Internal;

namespace PclIO.Formats.E57;

/// <summary>The three numeric field types of an E57 point prototype.</summary>
internal enum E57FieldType
{
    Float,
    Integer,
    ScaledInteger,
}

/// <summary>
/// How one prototype field is stored by the E57 bit-pack codec. Floats take 32 or 64 bits. Integer and ScaledInteger
/// values are stored as the value minus the minimum of the field, in the fewest bits that hold the maximum minus the
/// minimum (no bits when the two are equal). Records follow each other without padding, least significant bit first,
/// and a record may continue in the next data packet.
/// </summary>
internal sealed class E57FieldEncoding
{
    public E57FieldType Type { get; private init; }

    /// <summary>Bits per record: 32 or 64 for floats, 0 to 64 for integers.</summary>
    public int Bits { get; private init; }

    /// <summary>Smallest integer value of the field; the stored value is the value minus this.</summary>
    public long Minimum { get; private init; }

    /// <summary>Largest integer value of the field.</summary>
    public long Maximum { get; private init; }

    /// <summary>Scale of a ScaledInteger (value = integer times scale plus offset); 1 otherwise.</summary>
    public double Scale { get; private init; } = 1;

    /// <summary>Offset of a ScaledInteger; 0 otherwise.</summary>
    public double Offset { get; private init; }

    public bool IsInteger => Type != E57FieldType.Float;

    /// <summary>Smallest decoded value an Integer or ScaledInteger field can hold.</summary>
    public double DecodedMinimum => Type == E57FieldType.ScaledInteger ? Math.Min(Minimum * Scale + Offset, Maximum * Scale + Offset) : Minimum;

    /// <summary>Largest decoded value an Integer or ScaledInteger field can hold.</summary>
    public double DecodedMaximum => Type == E57FieldType.ScaledInteger ? Math.Max(Minimum * Scale + Offset, Maximum * Scale + Offset) : Maximum;

    /// <summary>
    /// Reads the encoding of a numeric prototype field. Returns null for other element types (strings, structures),
    /// which hold no numeric stream that the reader decodes. Integer limits default to the full signed 64-bit range,
    /// precision to double, scale to 1 and offset to 0.
    /// </summary>
    /// <exception cref="InvalidDataException">A limit, scale, offset or precision of a numeric field is malformed.</exception>
    public static E57FieldEncoding? Read(XElement field)
    {
        string? type = (string?)field.Attribute("type");
        switch (type)
        {
            case "Float":
                {
                    int bits = (string?)field.Attribute("precision") switch
                    {
                        "single" => 32,
                        null or "double" => 64,
                        _ => throw FormatError.Corrupted($"E57 field '{field.Name.LocalName}' has an unknown float precision."),
                    };
                    return new E57FieldEncoding { Type = E57FieldType.Float, Bits = bits };
                }

            case "Integer":
            case "ScaledInteger":
                {
                    long min = ParseLimit(field, "minimum", long.MinValue);
                    long max = ParseLimit(field, "maximum", long.MaxValue);
                    if (min > max) throw FormatError.Corrupted($"E57 field '{field.Name.LocalName}' has a minimum above its maximum.");

                    double scale = 1, offset = 0;
                    if (type == "ScaledInteger")
                    {
                        scale = ParseReal(field, "scale", 1);
                        offset = ParseReal(field, "offset", 0);
                        if (scale == 0) throw FormatError.Corrupted($"E57 field '{field.Name.LocalName}' has a zero scale.");
                    }

                    ulong span = unchecked((ulong)max - (ulong)min);
                    int bits = 64 - System.Numerics.BitOperations.LeadingZeroCount(span);
                    return new E57FieldEncoding
                    {
                        Type = type == "Integer" ? E57FieldType.Integer : E57FieldType.ScaledInteger,
                        Bits = bits,
                        Minimum = min,
                        Maximum = max,
                        Scale = scale,
                        Offset = offset,
                    };
                }

            default:
                return null;
        }
    }

    /// <summary>The integer value of a stored record: the stored bits plus the minimum.</summary>
    public long IntegerValue(ulong stored) => unchecked((long)((ulong)Minimum + stored));

    /// <summary>The decoded value of a stored record: a float, an integer, or an integer times scale plus offset.</summary>
    public double Value(ulong stored) => Type switch
    {
        E57FieldType.Float => Bits == 32 ? BitConverter.Int32BitsToSingle(unchecked((int)(uint)stored)) : BitConverter.Int64BitsToDouble(unchecked((long)stored)),
        E57FieldType.Integer => IntegerValue(stored),
        _ => IntegerValue(stored) * Scale + Offset,
    };

    private static long ParseLimit(XElement field, string name, long fallback)
    {
        string? text = (string?)field.Attribute(name);
        if (string.IsNullOrWhiteSpace(text)) return fallback;
        if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long value))
            throw FormatError.Corrupted($"E57 field '{field.Name.LocalName}' has a {name} that is not a valid integer.");
        return value;
    }

    private static double ParseReal(XElement field, string name, double fallback)
    {
        string? text = (string?)field.Attribute(name);
        if (string.IsNullOrWhiteSpace(text)) return fallback;
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) || !double.IsFinite(value))
            throw FormatError.Corrupted($"E57 field '{field.Name.LocalName}' has a {name} that is not a finite number.");
        return value;
    }
}

/// <summary>
/// The bytes of one prototype field, gathered from consecutive data packets, read as a little-endian bit stream.
/// Bytes that hold whole records already read are dropped as new packets arrive.
/// </summary>
internal sealed class E57BitStream
{
    private byte[] _buffer = new byte[256];
    private int _start;      // first byte still in use
    private int _end;        // one past the last buffered byte
    private int _bitOffset;  // bits of _buffer[_start] already read

    public E57BitStream(E57FieldEncoding encoding) => Encoding = encoding;

    public E57FieldEncoding Encoding { get; }

    /// <summary>Bytes held for records that have not been read yet.</summary>
    public int BufferedBytes => _end - _start;

    /// <summary>Whole records that can be read from the buffered bytes; unbounded for fields stored in no bits.</summary>
    public long AvailableRecords =>
        Encoding.Bits == 0 ? long.MaxValue : (((long)(_end - _start) * 8) - _bitOffset) / Encoding.Bits;

    public void Append(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return;
        if (_end + bytes.Length > _buffer.Length)
        {
            int used = _end - _start;
            if (used + bytes.Length > _buffer.Length)
            {
                var grown = new byte[Math.Max(_buffer.Length * 2, used + bytes.Length)];
                _buffer.AsSpan(_start, used).CopyTo(grown);
                _buffer = grown;
            }
            else
            {
                _buffer.AsSpan(_start, used).CopyTo(_buffer);
            }

            _start = 0;
            _end = used;
        }

        bytes.CopyTo(_buffer.AsSpan(_end));
        _end += bytes.Length;
    }

    /// <summary>Reads the stored bits of the next record. The caller checks <see cref="AvailableRecords"/> first.</summary>
    public ulong ReadStored()
    {
        int bits = Encoding.Bits;
        if (bits == 0) return 0;

        // Byte-aligned whole-byte records are the common case for floats, colours and 8/16/32/64-bit integers.
        if (_bitOffset == 0 && (bits & 7) == 0)
        {
            int bytes = bits >> 3;
            ulong aligned = 0;
            for (int i = bytes - 1; i >= 0; i--) aligned = (aligned << 8) | _buffer[_start + i];
            _start += bytes;
            return aligned;
        }

        ulong value = 0;
        int done = 0;
        while (done < bits)
        {
            int take = Math.Min(8 - _bitOffset, bits - done);
            ulong part = (ulong)((_buffer[_start] >> _bitOffset) & ((1 << take) - 1));
            value |= part << done;
            done += take;
            _bitOffset += take;
            if (_bitOffset == 8)
            {
                _bitOffset = 0;
                _start++;
            }
        }

        return value;
    }
}
