using System.Text.Json;
using System.Text.Json.Serialization;
using JobProcessing.Infrastructure;

var builder = WebApplication.CreateBuilder(args);
builder.AddDemoProtection();
builder.AddAdminAuthentication();
builder.Services.AddJobInfrastructure(builder.Configuration);
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase)));

var app = builder.Build();
await app.InitializeAdminAsync(args.Contains("--create-admin"), args.Contains("--reset-admin-password"));
if (args.Contains("--create-admin") || args.Contains("--reset-admin-password")) return;
app.UseForwardedHeaders();
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.UseApiSecurity();
var store = app.Services.GetRequiredService<PostgresJobStore>();
await store.InitializeAsync(app.Lifetime.ApplicationStopping);

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapJobEndpoints();
app.MapAdminEndpoints();
app.Run();

public sealed record EnqueueRequest(
    string Type,
    JsonElement Payload,
    int Priority = 0,
    DateTimeOffset? ScheduledAt = null,
    int MaxAttempts = 5,
    string? IdempotencyKey = null);

public sealed record JobReceipt(Guid Id);

