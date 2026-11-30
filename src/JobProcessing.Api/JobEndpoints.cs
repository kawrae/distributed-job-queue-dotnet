using System.Text.Json;
using JobProcessing.Core;
using JobProcessing.Infrastructure;
using Microsoft.AspNetCore.Http.HttpResults;

public static class JobEndpoints
{
    public static void MapJobEndpoints(this WebApplication app)
    {
        var queue = app.MapGroup("");
        if (!DemoProtection.Enabled(app.Configuration)) queue.RequireAuthorization(AdminAuthentication.AdminPolicy);
        queue.MapDelete("/jobs/finished", async (IJobStore jobs, CancellationToken token) =>
            Results.Ok(new { deleted = await jobs.ClearFinishedAsync(token) }))
            .RequireAuthorization(AdminAuthentication.AdminPolicy);

        app.MapGet("/demo", () => Results.Ok(new { enabled = DemoProtection.Enabled(app.Configuration) }));
        app.MapGet("/health/live", () => Results.Ok(new { status = "live" }));
        app.MapGet("/health/ready", async (IJobStore jobs, CancellationToken cancellationToken) =>
        {
            await jobs.GetActiveWorkersAsync(TimeSpan.FromMinutes(1), cancellationToken);
            return Results.Ok(new { status = "ready" });
        });

        queue.MapGet("/jobs", async Task<Results<Ok<IReadOnlyList<JobRecord>>, BadRequest<string>>> (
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

        queue.MapPost("/jobs", async Task<IResult> (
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

            if (System.Text.Encoding.UTF8.GetByteCount(request.Payload.GetRawText()) > JobLimits.PayloadBytes)
                return Results.BadRequest("Payload exceeds 32 KiB.");
            if (request.Type.Equals("csv-export", StringComparison.OrdinalIgnoreCase)
                && JobLimits.ValidateCsv(request.Payload) is { } csvError)
                return Results.BadRequest(csvError);

            if (DemoProtection.Enabled(app.Configuration))
            {
                if (!DemoProtection.AllowedType(request.Type))
                    return Results.BadRequest("Public demo supports echo, csv-export, and demo-failure only.");
                if (request.MaxAttempts > 5)
                    return Results.BadRequest("Public demo permits at most 5 attempts.");
                if (request.Priority is < -10 or > 10)
                    return Results.BadRequest("Public demo priority must be between -10 and 10.");
                if (request.ScheduledAt > DateTimeOffset.UtcNow.AddHours(24))
                    return Results.BadRequest("Public demo jobs must be scheduled within 24 hours.");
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

            Guid persistedId;
            try
            {
                persistedId = await jobs.EnqueueAsync(job, cancellationToken,
                    DemoProtection.Enabled(app.Configuration) ? 1000 : null);
            }
            catch (QueueCapacityException error)
            {
                return Results.Problem(error.Message, statusCode: StatusCodes.Status429TooManyRequests);
            }
            await JobNotification.TryPublishAsync(services, app.Logger, cancellationToken);
            return TypedResults.Accepted($"/jobs/{persistedId}", new JobReceipt(persistedId));
        });

        queue.MapGet("/jobs/{id:guid}", async Task<Results<Ok<JobRecord>, NotFound>> (
            Guid id,
            IJobStore jobs,
            CancellationToken cancellationToken) =>
        {
            var job = await jobs.GetAsync(id, cancellationToken);
            return job is null ? TypedResults.NotFound() : TypedResults.Ok(job);
        });

        queue.MapPost("/jobs/{id:guid}/retry", async Task<IResult> (
            Guid id,
            IJobStore jobs,
            IServiceProvider services,
            CancellationToken cancellationToken) =>
        {
            if (DemoProtection.Enabled(app.Configuration))
            {
                var existing = await jobs.GetAsync(id, cancellationToken);
                if (existing is not null && (!DemoProtection.AllowedType(existing.Type) || existing.MaxAttempts > 5))
                    return Results.BadRequest("This job cannot be retried in public demo mode.");
            }
            if (!await jobs.RetryFailedAsync(id, cancellationToken))
            {
                return TypedResults.NotFound();
            }

            await JobNotification.TryPublishAsync(services, app.Logger, cancellationToken);
            return TypedResults.Accepted($"/jobs/{id}", new JobReceipt(id));
        }).RequireAuthorization(AdminAuthentication.AdminPolicy);

        queue.MapGet("/jobs/{id:guid}/result", async (Guid id, PostgresJobStore jobs, CancellationToken token) =>
        {
            var csv = await jobs.GetCsvAsync(id, token);
            return csv is null ? Results.NotFound() : Results.File(System.Text.Encoding.UTF8.GetBytes(csv), "text/csv; charset=utf-8", $"export-{id}.csv");
        });

        queue.MapGet("/workers", async (IJobStore jobs, CancellationToken cancellationToken) =>
            await jobs.GetActiveWorkersAsync(TimeSpan.FromSeconds(30), cancellationToken));
    }
}
