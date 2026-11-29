using System.Text;
using System.Text.Json;
using JobProcessing.Core;

namespace JobProcessing.Worker;

public sealed class CsvExportHandler : IJobHandler
{
    public string Type => "csv-export";

    public Task<string?> HandleAsync(string payload, CancellationToken cancellationToken)
    {
        JobLimits.ValidatePayload(payload);
        using var document = JsonDocument.Parse(payload);
        if (JobLimits.ValidateCsv(document.RootElement) is { } error)
            throw new ArgumentException(error);
        var rows = document.RootElement.GetProperty("rows");
        var csv = new StringBuilder();
        foreach (var row in rows.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fields = row.EnumerateArray().Select(cell =>
            {
                var value = cell.GetString() ?? "";
                if (value.TrimStart().FirstOrDefault() is '=' or '+' or '-' or '@' || value.StartsWith('\t') || value.StartsWith('\r'))
                    value = "'" + value;
                return "\"" + value.Replace("\"", "\"\"") + "\"";
            });
            csv.AppendJoin(',', fields).Append("\r\n");
            if (csv.Length > JobLimits.ExportBytes)
                throw new ArgumentException("CSV export exceeds 256 KiB.");
        }
        var result = csv.ToString();
        if (Encoding.UTF8.GetByteCount(result) > JobLimits.ExportBytes)
            throw new ArgumentException("CSV export exceeds 256 KiB.");
        return Task.FromResult<string?>(result);
    }
}
