using System.Net;
using System.Net.Http.Json;
using JobProcessing.Core;
using JobProcessing.Infrastructure;
using JobProcessing.Worker;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;

public sealed class PostgresFactAttribute : FactAttribute
{
    public PostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("QUEUE_TEST_POSTGRES")))
            Skip = "Set QUEUE_TEST_POSTGRES to run PostgreSQL integration tests.";
    }
}

public sealed class QueueTests : IAsyncLifetime
{
    private readonly string schema = "queue_test_" + Guid.NewGuid().ToString("N");
    private NpgsqlDataSource database = null!;
    private PostgresJobStore store = null!;
    private static readonly CancellationToken Token = CancellationToken.None;

    public async Task InitializeAsync()
    {
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("QUEUE_TEST_POSTGRES")) { SearchPath = schema };
        database = NpgsqlDataSource.Create(settings.ConnectionString);
        await using var create = database.CreateCommand($"CREATE SCHEMA {schema}");
        await create.ExecuteNonQueryAsync();
        store = new PostgresJobStore(database);
        await store.InitializeAsync(Token);
    }

    public async Task DisposeAsync()
    {
        await using var drop = database.CreateCommand($"DROP SCHEMA {schema} CASCADE");
        await drop.ExecuteNonQueryAsync();
        await database.DisposeAsync();
    }

    private static JobSubmission Submission(string? key = null) =>
        new(Guid.NewGuid(), "echo", "{}", 0, DateTimeOffset.UtcNow, 3, key);

    private Task<JobRecord?> Claim(string worker) => store.ClaimNextAsync(worker, TimeSpan.FromMinutes(1), Token);

    [PostgresFact]
    public async Task CompetingWorkersClaimOneJobOnce()
    {
        var id = await store.EnqueueAsync(Submission(), Token);
        var claims = await Task.WhenAll(Claim("a"), Claim("b"));
        Assert.Equal(id, Assert.Single(claims.OfType<JobRecord>()).Id);
        Assert.Equal(1, (await store.GetAsync(id, Token))!.Attempts);
    }

    [PostgresFact]
    public async Task ConcurrentDuplicateSubmissionsReturnOneRecord()
    {
        var ids = await Task.WhenAll(store.EnqueueAsync(Submission("key"), Token), store.EnqueueAsync(Submission("key"), Token));
        Assert.Equal(ids[0], ids[1]);
        Assert.Single(await store.ListRecentAsync(10, Token));
    }

    [PostgresFact]
    public async Task ReplacementWorkerFinishesAbandonedJob()
    {
        var id = await store.EnqueueAsync(Submission(), Token);
        await store.ClaimNextAsync("abandoned", TimeSpan.FromMilliseconds(-1), Token);
        await store.RecoverExpiredAsync(Token);
        var recovered = await store.GetAsync(id, Token);
        Assert.Equal(JobStatus.Scheduled, recovered!.Status);
        var wait = recovered.ScheduledAt - DateTimeOffset.UtcNow;
        if (wait > TimeSpan.Zero) await Task.Delay(wait + TimeSpan.FromMilliseconds(100));
        Assert.Equal(2, (await Claim("replacement"))!.Attempts);
        await store.CompleteAsync(id, "replacement", Token);
        Assert.Equal(JobStatus.Succeeded, (await store.GetAsync(id, Token))!.Status);
    }

    private sealed class OfflineSignal : IJobSignal
    {
        public Task PublishAsync(CancellationToken token) => Task.FromException(new IOException("Redis offline"));
        public Task SubscribeAsync(CancellationToken token) => Task.CompletedTask;
        public Task WaitAsync(TimeSpan timeout, CancellationToken token) => Task.Delay(timeout, token);
    }

    [PostgresFact]
    public async Task ExportAcceptedDuringRedisOutageAndResultDownloadsAfterCompletion()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton<IJobStore>(store);
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton<IJobSignal>(new OfflineSignal());
        await using var app = builder.Build();
        app.MapJobEndpoints();
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new HttpClient { BaseAddress = new Uri(address) };
        var response = await client.PostAsJsonAsync("/jobs", new { type = "csv-export", payload = new { rows = new[] { new[] { "a,b", "a\"b" } } } });
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var receipt = await response.Content.ReadFromJsonAsync<JobReceipt>();
        var path = $"/jobs/{receipt!.Id}/result";
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(path)).StatusCode);
        using var worker = new JobWorkerService(store, app.Services.GetRequiredService<IJobSignal>(),
            [new CsvExportHandler()], app.Configuration, app.Services.GetRequiredService<ILogger<JobWorkerService>>());
        await worker.StartAsync(Token);
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while ((await store.GetAsync(receipt.Id, deadline.Token))!.Status != JobStatus.Succeeded)
                await Task.Delay(50, deadline.Token);
        }
        finally
        {
            await worker.StopAsync(Token);
        }
        var result = await client.GetAsync(path);
        Assert.Equal("text/csv", result.Content.Headers.ContentType!.MediaType);
        Assert.Equal("\"a,b\",\"a\"\"b\"\r\n", await result.Content.ReadAsStringAsync());
    }
}
