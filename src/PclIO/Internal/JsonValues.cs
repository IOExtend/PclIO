using System.Globalization;
using System.Text.Json;

namespace PclIO.Internal;

/// <summary>
/// Reads values from a JSON manifest. A value of the wrong JSON type, or a number that does not fit, is corrupt data:
/// these throw <see cref="InvalidDataException"/> where <see cref="JsonElement"/>'s own getters throw
/// <see cref="InvalidOperationException"/> or <see cref="FormatException"/>.
/// </summary>
internal static class JsonValues
{
    public static double Number(JsonElement value, string source) =>
        TryNumber(value, out double result) ? result : throw Wrong(value, source, "a finite number");

    /// <summary>A finite number; false for any other JSON value or a number that overflows a double.</summary>
    public static bool TryNumber(JsonElement value, out double result)
    {
        result = 0;
        return value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out result) && double.IsFinite(result);
    }

    public static bool TryInt32(JsonElement value, out int result)
    {
        result = 0;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out result);
    }

    public static bool TryInt64(JsonElement value, out long result)
    {
        result = 0;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out result);
    }

    /// <summary>A present property must be an array of three finite numbers; null when the property is absent.</summary>
    public static double[]? Vector3(JsonElement obj, string name, string source)
    {
        if (!obj.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 3)
            throw Wrong(value, source, "an array of three numbers");
        return value.EnumerateArray().Select(e => Number(e, source)).ToArray();
    }

    /// <summary>Whether an object has a property, which must then be a JSON object.</summary>
    public static bool TryObject(JsonElement obj, string name, string source, out JsonElement value)
    {
        if (!obj.TryGetProperty(name, out value)) return false;
        if (value.ValueKind != JsonValueKind.Object) throw Wrong(value, source, "an object");
        return true;
    }

    /// <summary>The value itself, which must be a JSON object.</summary>
    public static JsonElement Object(JsonElement value, string source) =>
        value.ValueKind == JsonValueKind.Object ? value : throw Wrong(value, source, "an object");

    public static int Int32(JsonElement value, string source) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int result) ? result : throw Wrong(value, source, "a 32-bit integer");

    public static long Int64(JsonElement value, string source) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long result) ? result : throw Wrong(value, source, "a 64-bit integer");

    public static byte Byte(JsonElement value, string source) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetByte(out byte result) ? result : throw Wrong(value, source, "an integer from 0 to 255");

    /// <summary>The string, or null for a JSON null.</summary>
    public static string? String(JsonElement value, string source) => value.ValueKind switch
    {
        JsonValueKind.String => Decode(value, source),
        JsonValueKind.Null => null,
        _ => throw Wrong(value, source, "a string"),
    };

    /// <summary>The string, which must not be null: a present value that says how to read data has no default.</summary>
    public static string Text(JsonElement value, string source) =>
        value.ValueKind == JsonValueKind.String ? Decode(value, source) : throw Wrong(value, source, "a string");

    /// <summary>Requires every property name in a JSON value, at any depth, to be valid text, since a lookup in an object
    /// with an undecodable name throws <see cref="InvalidOperationException"/>.</summary>
    public static void RequireValidNames(JsonElement value, string source)
    {
        // One element at a time, depth first: the walk holds no more than the nesting depth, which the parser bounds
        if (value.ValueKind == JsonValueKind.Array)
        {
            // The kind is checked inside the loop: a Where would allocate an iterator for every array on the way
            foreach (var item in value.EnumerateArray())
            {
                if (item.ValueKind is JsonValueKind.Array or JsonValueKind.Object) RequireValidNames(item, source);
            }
            return;
        }

        if (value.ValueKind != JsonValueKind.Object) return;
        foreach (var property in value.EnumerateObject())
        {
            try
            {
                _ = property.Name;
            }
            catch (InvalidOperationException)
            {
                throw FormatError.Corrupted($"{source} has a property name that is not valid text.");
            }

            if (property.Value.ValueKind is JsonValueKind.Array or JsonValueKind.Object) RequireValidNames(property.Value, source);
        }
    }

    /// <summary>A rejected text value as it may stand in a message: its first characters only, so a message does not grow
    /// with the value.</summary>
    public static string Preview(string value) => value.Length <= 32 ? value : value[..32] + "…";

    private static string Decode(JsonElement value, string source)
    {
        try
        {
            return value.GetString()!;
        }
        catch (InvalidOperationException)
        {
            // An escape that is not valid UTF-16, such as a lone surrogate
            throw FormatError.Corrupted(string.Format(CultureInfo.InvariantCulture, "{0} holds a string that is not valid text.", source));
        }
    }

    // Names the JSON kind only, so the message does not grow with the rejected value.
    private static InvalidDataException Wrong(JsonElement value, string source, string expected)
    {
        string found = value.ValueKind switch
        {
            JsonValueKind.Object => "an object",
            JsonValueKind.Array => "an array",
            JsonValueKind.String => "a string",
            JsonValueKind.Number => "a number out of range",
            JsonValueKind.True or JsonValueKind.False => "a boolean",
            JsonValueKind.Null => "null",
            _ => "a value",
        };
        return FormatError.Corrupted(string.Format(CultureInfo.InvariantCulture, "{0} holds {1} where {2} is expected.", source, found, expected));
    }
}
