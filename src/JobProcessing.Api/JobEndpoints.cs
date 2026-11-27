using System.Text.Json;
using JobProcessing.Core;
using JobProcessing.Infrastructure;
using Microsoft.AspNetCore.Http.HttpResults;

public static class JobEndpoints
{
    public static void MapJobEndpoints(this WebApplication app)
    {
        app.MapGet("/health/live", () => Results.Ok(new { status = "live" }));
        app.MapGet("/health/ready", async (IJobStore jobs, CancellationToken cancellationToken) =>
        {
            await jobs.GetActiveWorkersAsync(TimeSpan.FromMinutes(1), cancellationToken);
            return Results.Ok(new { status = "ready" });
        });

        app.MapGet("/jobs", async Task<Results<Ok<IReadOnlyList<JobRecord>>, BadRequest<string>>> (
            int? limit,
            IJobStore jobs,
            CancellationToken cancellationToken) =>
        {
            var pageSize = limit ?? 100;
            if (pageSize is < 1 or > 200)
            {
                return TypedResults.BadRequest("Limit must be between 1 and 200.");
            }

            return TypedResults.Ok(await jobs.ListRecentAsync(pageSize, cancellationToken));
        });

        app.MapPost("/jobs", async Task<Results<Accepted<JobReceipt>, BadRequest<string>>> (
            EnqueueRequest request,
            IJobStore jobs,
            IServiceProvider services,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(request.Type) || request.Type.Length > 200)
            {
                return TypedResults.BadRequest("Type must be between 1 and 200 characters.");
            }

            if (request.Payload.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            {
                return TypedResults.BadRequest("Payload must be a JSON value.");
            }

            if (request.MaxAttempts is < 1 or > 20)
            {
                return TypedResults.BadRequest("MaxAttempts must be between 1 and 20.");
            }

            if (request.IdempotencyKey is { Length: > 200 } || request.IdempotencyKey is not null && string.IsNullOrWhiteSpace(request.IdempotencyKey))
            {
                return TypedResults.BadRequest("IdempotencyKey must be non-empty and cannot exceed 200 characters.");
            }

            var id = Guid.NewGuid();
            var scheduledAt = request.ScheduledAt ?? DateTimeOffset.UtcNow;
            var job = new JobSubmission(
                id,
                request.Type,
                request.Payload.GetRawText(),
                request.Priority,
                scheduledAt,
                request.MaxAttempts,
                request.IdempotencyKey);

            var persistedId = await jobs.EnqueueAsync(job, cancellationToken);
            await JobNotification.TryPublishAsync(services, app.Logger, cancellationToken);
            return TypedResults.Accepted($"/jobs/{persistedId}", new JobReceipt(persistedId));
        });

        app.MapGet("/jobs/{id:guid}", async Task<Results<Ok<JobRecord>, NotFound>> (
            Guid id,
            IJobStore jobs,
            CancellationToken cancellationToken) =>
        {
            var job = await jobs.GetAsync(id, cancellationToken);
            return job is null ? TypedResults.NotFound() : TypedResults.Ok(job);
        });

        app.MapPost("/jobs/{id:guid}/retry", async Task<Results<Accepted<JobReceipt>, NotFound>> (
            Guid id,
            IJobStore jobs,
            IServiceProvider services,
            CancellationToken cancellationToken) =>
        {
            if (!await jobs.RetryFailedAsync(id, cancellationToken))
            {
                return TypedResults.NotFound();
            }

            await JobNotification.TryPublishAsync(services, app.Logger, cancellationToken);
            return TypedResults.Accepted($"/jobs/{id}", new JobReceipt(id));
        });

        app.MapGet("/jobs/{id:guid}/result", async (Guid id, PostgresJobStore jobs, CancellationToken token) =>
        {
            var csv = await jobs.GetCsvAsync(id, token);
            return csv is null ? Results.NotFound() : Results.File(System.Text.Encoding.UTF8.GetBytes(csv), "text/csv; charset=utf-8", $"export-{id}.csv");
        });

        app.MapGet("/workers", async (IJobStore jobs, CancellationToken cancellationToken) =>
            await jobs.GetActiveWorkersAsync(TimeSpan.FromSeconds(30), cancellationToken));
    }
}
