using System.Text;
using System.Text.Json;

namespace JobProcessing.Worker;

public sealed class CsvExportHandler : IJobHandler
{
    public string Type => "csv-export";

    public Task<string?> HandleAsync(string payload, CancellationToken cancellationToken)
    {
        using var document = JsonDocument.Parse(payload);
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
        }
        return Task.FromResult<string?>(csv.ToString());
    }
}
