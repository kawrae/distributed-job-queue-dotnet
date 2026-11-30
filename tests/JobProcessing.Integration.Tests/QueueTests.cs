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
using Microsoft.Extensions.Configuration;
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

    private async Task ExecuteSql(string sql)
    {
        await using var command = database.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    [PostgresFact]
    public async Task OldClaimCannotMutateNewAttemptInSameWorkerProcess()
    {
        var id = await store.EnqueueAsync(Submission(), Token);
        var old = (await Claim("same-process"))!;
        await ExecuteSql("UPDATE jobs SET locked_until = now() - interval '1 second'");
        Assert.False(await store.RenewLeaseAsync(id, old.ClaimToken!.Value, TimeSpan.FromMinutes(1), Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CompleteAsync(id, old.ClaimToken.Value, Token));
        await store.RecoverExpiredAsync(Token);
        await ExecuteSql("UPDATE jobs SET scheduled_at = now()");
        var current = (await Claim("same-process"))!;
        Assert.NotEqual(old.ClaimToken, current.ClaimToken);
        Assert.False(await store.RenewLeaseAsync(id, old.ClaimToken.Value, TimeSpan.FromMinutes(1), Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CompleteAsync(id, old.ClaimToken.Value, Token, "stale"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.RetryOrFailAsync(id, old.ClaimToken.Value, "stale", TimeSpan.Zero, Token));
        await store.CompleteAsync(id, current.ClaimToken!.Value, Token, "current");
        Assert.Equal("current", await store.GetCsvAsync(id, Token));
    }

    [PostgresFact]
    public async Task ClaimsRespectPriorityAndScheduledTime()
    {
        var low = await store.EnqueueAsync(Submission() with { Priority = -1 }, Token);
        var high = await store.EnqueueAsync(Submission() with { Priority = 10 }, Token);
        await store.EnqueueAsync(Submission() with { Priority = 100, ScheduledAt = DateTimeOffset.UtcNow.AddHours(1) }, Token);
        Assert.Equal(high, (await Claim("worker"))!.Id);
        Assert.Equal(low, (await Claim("worker"))!.Id);
        Assert.Null(await Claim("worker"));
    }

    [PostgresFact]
    public async Task ExhaustedRetriesAndExpiredFinalLeaseBecomeFailed()
    {
        var id = await store.EnqueueAsync(Submission() with { MaxAttempts = 2 }, Token);
        var first = (await Claim("worker"))!;
        Assert.True(await store.RenewLeaseAsync(id, first.ClaimToken!.Value, TimeSpan.FromMinutes(1), Token));
        await store.RetryOrFailAsync(id, first.ClaimToken.Value, "first", TimeSpan.Zero, Token);
        var second = (await Claim("worker"))!;
        await store.RetryOrFailAsync(id, second.ClaimToken!.Value, "second", TimeSpan.Zero, Token);
        Assert.Equal(JobStatus.Failed, (await store.GetAsync(id, Token))!.Status);
        Assert.Null(await Claim("worker"));
        Assert.True(await store.RetryFailedAsync(id, Token));
        Assert.Equal(1, (await Claim("worker"))!.Attempts);
        await ExecuteSql("UPDATE jobs SET locked_until = now() - interval '1 second', attempts = max_attempts");
        await store.RecoverExpiredAsync(Token);
        Assert.Equal(JobStatus.Failed, (await store.GetAsync(id, Token))!.Status);
    }

    [PostgresFact]
    public async Task CapacityIsAtomicAndStillAllowsDuplicateReceipts()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(async i =>
        {
            try { return (Guid?)await store.EnqueueAsync(Submission($"key-{i}"), Token, capacity: 1); }
            catch (QueueCapacityException) { return null; }
        }));
        var id = Assert.Single(results.OfType<Guid>());
        Assert.Single(await store.ListRecentAsync(10, Token));
        // The existing key must still return its receipt even at capacity.
        await using var keyQuery = database.CreateCommand("SELECT idempotency_key FROM jobs");
        var key = (string)(await keyQuery.ExecuteScalarAsync())!;
        Assert.Equal(id, await store.EnqueueAsync(Submission(key), Token, capacity: 1));
    }

    [PostgresFact]
    public async Task RetentionDeletesOldTerminalResultsButPreservesPendingWork()
    {
        var done = await store.EnqueueAsync(Submission(), Token);
        var claim = (await Claim("worker"))!;
        await store.CompleteAsync(done, claim.ClaimToken!.Value, Token, "csv");
        var pending = await store.EnqueueAsync(Submission(), Token);
        await ExecuteSql("UPDATE jobs SET updated_at = now() - interval '2 days'");
        await store.CleanupAsync(TimeSpan.FromHours(24), Token);
        Assert.Null(await store.GetAsync(done, Token));
        Assert.Null(await store.GetCsvAsync(done, Token));
        Assert.NotNull(await store.GetAsync(pending, Token));
    }

    [PostgresFact]
    public async Task DemoRejectsUnsafeSubmissionsAndRateLimitsWrites()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.AddDemoProtection();
        builder.Services.AddSingleton<IJobStore>(store);
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton<IJobSignal>(new OfflineSignal());
        await using var app = builder.Build();
        app.UseRateLimiter();
        app.MapJobEndpoints();
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new HttpClient { BaseAddress = new Uri(address) };
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/jobs", new { type = "arbitrary", payload = new { } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/jobs", new { type = "echo", payload = new { }, maxAttempts = 6 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/jobs", new { type = "echo", payload = new { }, scheduledAt = DateTimeOffset.UtcNow.AddDays(2) })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/jobs", new { type = "csv-export", payload = new { rows = new[] { 123 } } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/jobs", new { type = "echo", payload = new string('x', JobLimits.PayloadBytes + 1) })).StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await client.PostAsJsonAsync("/jobs", new { type = "echo", payload = new string('x', JobLimits.RequestBytes + 1) })).StatusCode);
        Assert.Empty(await store.ListRecentAsync(10, Token));
        Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsJsonAsync("/jobs", new { type = "demo-failure", payload = new { } })).StatusCode);
        HttpResponseMessage? response = null;
        for (var i = 0; i < 30; i++)
        {
            response?.Dispose();
            response = await client.PostAsJsonAsync("/jobs", new { type = "echo", payload = new { } });
        }
        using (response)
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, response!.StatusCode);
            Assert.NotNull(response.Headers.RetryAfter);
        }
    }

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
        var replacement = (await Claim("replacement"))!;
        Assert.Equal(2, replacement.Attempts);
        await store.CompleteAsync(id, replacement.ClaimToken!.Value, Token);
        Assert.Equal(JobStatus.Succeeded, (await store.GetAsync(id, Token))!.Status);
    }

    private sealed class OfflineSignal : IJobSignal
    {
        public Task PublishAsync(CancellationToken token) => Task.FromException(new IOException("Redis offline"));
        public Task SubscribeAsync(CancellationToken token) => Task.CompletedTask;
        public Task WaitAsync(TimeSpan timeout, CancellationToken token) => Task.Delay(timeout, token);
    }

    private sealed class RecoveryLogger : ILogger<JobWorkerService>
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource QueryFailed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? error, Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, error);
            if (message.Contains("started.")) Started.TrySetResult();
            if (message.Contains("Worker operation failed")) QueryFailed.TrySetResult();
        }
    }

    [PostgresFact]
    public async Task WorkerResumesAfterDatabaseQueryFailure()
    {
        var logger = new RecoveryLogger();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Worker:Concurrency"] = "1" }).Build();
        using var worker = new JobWorkerService(store, new OfflineSignal(), [new CsvExportHandler()], config, logger);
        await worker.StartAsync(Token);
        var renamed = false;
        try
        {
            await logger.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await ExecuteSql("ALTER TABLE jobs RENAME TO unavailable_jobs");
            renamed = true;
            await logger.QueryFailed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await ExecuteSql("ALTER TABLE unavailable_jobs RENAME TO jobs");
            renamed = false;
            var id = await store.EnqueueAsync(Submission() with { Type = "csv-export", Payload = "{\"rows\":[[\"recovered\"]]}" }, Token);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while ((await store.GetAsync(id, deadline.Token))!.Status != JobStatus.Succeeded)
                await Task.Delay(50, deadline.Token);
            Assert.Equal("\"recovered\"\r\n", await store.GetCsvAsync(id, Token));
        }
        finally
        {
            if (renamed) await ExecuteSql("ALTER TABLE unavailable_jobs RENAME TO jobs");
            await worker.StopAsync(Token);
        }
    }

    [PostgresFact]
    public async Task RealRedisUnavailableAtStartupDoesNotPreventPolling()
    {
        // Keep an unused TCP port reserved without accepting Redis protocol requests.
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Postgres"] = database.ConnectionString,
                ["Redis:ConnectionString"] = $"127.0.0.1:{port}",
                ["Worker:Concurrency"] = "1"
            }).Build();
            var services = new ServiceCollection();
            services.AddJobInfrastructure(config);
            await using var provider = services.BuildServiceProvider();
            var signal = provider.GetRequiredService<IJobSignal>();
            var id = await store.EnqueueAsync(Submission() with { Type = "csv-export", Payload = "{\"rows\":[[\"ok\"]]}" }, Token);
            using var worker = new JobWorkerService(store, signal, [new CsvExportHandler()], config,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<JobWorkerService>.Instance);
            await worker.StartAsync(Token);
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                while ((await store.GetAsync(id, deadline.Token))!.Status != JobStatus.Succeeded)
                    await Task.Delay(50, deadline.Token);
            }
            finally { await worker.StopAsync(Token); }
            Assert.Equal("\"ok\"\r\n", await store.GetCsvAsync(id, Token));
        }
        finally { listener.Stop(); }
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
