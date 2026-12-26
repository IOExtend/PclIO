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
        value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double result) ? result : throw Wrong(value, source, "a number");

    public static int Int32(JsonElement value, string source) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int result) ? result : throw Wrong(value, source, "a 32-bit integer");

    public static long Int64(JsonElement value, string source) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long result) ? result : throw Wrong(value, source, "a 64-bit integer");

    public static byte Byte(JsonElement value, string source) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetByte(out byte result) ? result : throw Wrong(value, source, "an integer from 0 to 255");

    /// <summary>The string, or null for a JSON null.</summary>
    public static string? String(JsonElement value, string source) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Null => null,
        _ => throw Wrong(value, source, "a string"),
    };

    private static InvalidDataException Wrong(JsonElement value, string source, string expected)
    {
        string raw = value.GetRawText();
        if (raw.Length > 40) raw = raw[..40] + "...";
        return FormatError.Corrupted(string.Format(CultureInfo.InvariantCulture, "{0} holds {1} where {2} is expected.", source, raw, expected));
    }
}
