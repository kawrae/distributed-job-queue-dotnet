namespace JobProcessing.Core;

public enum JobStatus
{
    Scheduled,
    Running,
    Succeeded,
    Failed
}

public sealed record JobSubmission(
    Guid Id,
    string Type,
    string Payload,
    int Priority,
    DateTimeOffset ScheduledAt,
    int MaxAttempts,
    string? IdempotencyKey);

public sealed record JobRecord(
    Guid Id,
    string Type,
    string Payload,
    JobStatus Status,
    int Priority,
    DateTimeOffset ScheduledAt,
    int Attempts,
    int MaxAttempts,
    string? WorkerId,
    string? LastError,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    [property: System.Text.Json.Serialization.JsonIgnore] Guid? ClaimToken = null);

public sealed record WorkerInfo(string WorkerId, DateTimeOffset LastSeenAt);

public interface IJobStore
{
    Task<int> ClearFinishedAsync(CancellationToken cancellationToken);
    Task<Guid> EnqueueAsync(JobSubmission job, CancellationToken cancellationToken, int? capacity = null);
    Task<IReadOnlyList<JobRecord>> ListRecentAsync(int limit, CancellationToken cancellationToken);
    Task<JobRecord?> GetAsync(Guid id, CancellationToken cancellationToken);
    Task<JobRecord?> ClaimNextAsync(string workerId, TimeSpan leaseDuration, CancellationToken cancellationToken);
    Task<bool> RenewLeaseAsync(Guid jobId, Guid claimToken, TimeSpan leaseDuration, CancellationToken cancellationToken);
    Task CompleteAsync(Guid jobId, Guid claimToken, CancellationToken cancellationToken, string? csvResult = null);
    Task RetryOrFailAsync(Guid jobId, Guid claimToken, string error, TimeSpan retryDelay, CancellationToken cancellationToken);
    Task<bool> RetryFailedAsync(Guid jobId, CancellationToken cancellationToken);
    Task RecoverExpiredAsync(CancellationToken cancellationToken);
    Task HeartbeatAsync(string workerId, CancellationToken cancellationToken);
    Task StopWorkerAsync(string workerId, CancellationToken cancellationToken);
    Task<IReadOnlyList<WorkerInfo>> GetActiveWorkersAsync(TimeSpan activeWithin, CancellationToken cancellationToken);
}

public interface IJobSignal
{
    Task PublishAsync(CancellationToken cancellationToken);
    Task SubscribeAsync(CancellationToken cancellationToken);
    Task WaitAsync(TimeSpan timeout, CancellationToken cancellationToken);
}

public static class RetryPolicy
{
    public static TimeSpan GetDelay(int attempt, TimeSpan baseDelay, TimeSpan maxDelay)
    {
        if (attempt < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(attempt));
        }

        if (baseDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(baseDelay));
        }

        if (maxDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDelay));
        }

        var multiplier = 1L << Math.Min(attempt - 1, 30);
        if (baseDelay.Ticks > maxDelay.Ticks / multiplier)
        {
            return maxDelay;
        }

        return TimeSpan.FromTicks(baseDelay.Ticks * multiplier);
    }
}
