using System.Text.Json;
using System.Text.Json.Serialization;
using JobProcessing.Infrastructure;

var builder = WebApplication.CreateBuilder(args);
builder.AddDemoProtection();
builder.Services.AddJobInfrastructure(builder.Configuration);
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase)));

var app = builder.Build();
var store = app.Services.GetRequiredService<PostgresJobStore>();
await store.InitializeAsync(app.Lifetime.ApplicationStopping);

app.UseDefaultFiles();
app.UseStaticFiles();
app.UseRateLimiter();

app.MapJobEndpoints();
app.Run();

public sealed record EnqueueRequest(
    string Type,
    JsonElement Payload,
    int Priority = 0,
    DateTimeOffset? ScheduledAt = null,
    int MaxAttempts = 5,
    string? IdempotencyKey = null);

public sealed record JobReceipt(Guid Id);

