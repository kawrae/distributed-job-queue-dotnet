using System.Text;
using System.Text.Json;

namespace JobProcessing.Core;

public static class JobLimits
{
    public const int RequestBytes = 64 * 1024;
    public const int PayloadBytes = 32 * 1024;
    public const int ExportBytes = 256 * 1024;

    public static string? ValidateCsv(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty("rows", out var rows)
            || rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() is < 1 or > 1000)
            return "CSV payload must contain 1–1000 rows.";
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() is < 1 or > 50)
                return "Each CSV row must contain 1–50 string cells.";
            foreach (var cell in row.EnumerateArray())
                if (cell.ValueKind != JsonValueKind.String || cell.GetString()!.Length > 2000)
                    return "CSV cells must be strings of at most 2000 characters.";
        }
        return null;
    }

    public static void ValidatePayload(string payload)
    {
        if (Encoding.UTF8.GetByteCount(payload) > PayloadBytes)
            throw new ArgumentException("Payload exceeds 32 KiB.");
    }
}

public sealed class QueueCapacityException() : Exception("The demo queue is full. Try again after old jobs expire.");
