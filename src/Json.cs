using System.Globalization;
using System.Text.Json;

namespace ShiroBot.Adapter.Kook;

internal static class Json
{
    internal static JsonElement Field(this JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field) ? field : default;

    internal static string Text(this JsonElement value, string name, string fallback = "")
    {
        var field = value.Field(name);
        return field.ValueKind switch
        {
            JsonValueKind.String => field.GetString() ?? fallback,
            JsonValueKind.Number => field.GetRawText(),
            _ => fallback
        };
    }

    internal static long Number(this JsonElement value, string name, long fallback = 0) =>
        long.TryParse(value.Text(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) ? result : fallback;

    internal static bool Flag(this JsonElement value, string name) =>
        value.Field(name).ValueKind == JsonValueKind.True || value.Number(name) == 1;

    internal static IEnumerable<JsonElement> Items(this JsonElement value) =>
        value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [];

    internal static DateTimeOffset Time(long milliseconds) =>
        milliseconds > 0 && milliseconds <= 253402300799999
            ? DateTimeOffset.FromUnixTimeMilliseconds(milliseconds) : DateTimeOffset.UtcNow;

    internal static void RequireId(string value) => ArgumentException.ThrowIfNullOrWhiteSpace(value);
}
