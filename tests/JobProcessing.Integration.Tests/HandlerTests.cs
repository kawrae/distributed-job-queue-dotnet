using System.Text.Json;
using JobProcessing.Worker;
using Xunit;

public sealed class HandlerTests
{
    [Theory]
    [InlineData(" \tformula")]
    [InlineData(" \rformula")]
    [InlineData("\n=1+1")]
    public async Task CsvNeutralizesControlCharacters(string value)
    {
        var payload = JsonSerializer.Serialize(new { rows = new[] { new[] { value } } });
        Assert.Equal("\"'" + value + "\"\r\n", await new CsvExportHandler().HandleAsync(payload, CancellationToken.None));
    }

    [Fact]
    public async Task CsvEscapesQuotesCommasAndSpreadsheetFormulas()
    {
        var payload = JsonSerializer.Serialize(new { rows = new[] { new[] { "a,b", "a\"b", "=1+1", " @SUM(A1)", "\tformula" } } });
        var result = await new CsvExportHandler().HandleAsync(payload, CancellationToken.None);
        Assert.Equal("\"a,b\",\"a\"\"b\",\"'=1+1\",\"' @SUM(A1)\",\"'\tformula\"\r\n", result);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"rows\":[]}")]
    [InlineData("{\"rows\":[[123]]}")]
    public async Task CsvRejectsMalformedContracts(string payload) =>
        await Assert.ThrowsAsync<ArgumentException>(() => new CsvExportHandler().HandleAsync(payload, CancellationToken.None));

    [Fact]
    public async Task CsvRejectsOversizedPayloadsAndHonorsCancellation()
    {
        var handler = new CsvExportHandler();
        await Assert.ThrowsAsync<ArgumentException>(() => handler.HandleAsync(new string('x', 32769), CancellationToken.None));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => handler.HandleAsync("{\"rows\":[[\"a\"]]}", new CancellationToken(true)));
    }
}
