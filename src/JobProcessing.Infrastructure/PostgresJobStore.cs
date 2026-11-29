using JobProcessing.Core;
using Npgsql;
using NpgsqlTypes;

namespace JobProcessing.Infrastructure;

public sealed class PostgresJobStore(NpgsqlDataSource dataSource) : IJobStore
{
    public async Task<int> ClearFinishedAsync(CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            "DELETE FROM jobs WHERE status IN ('succeeded', 'failed')");
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private const string SelectColumns = """
        id, type, payload, status, priority, scheduled_at, attempts, max_attempts,
        locked_by, last_error, created_at, updated_at, claim_token
        """;

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        const string sql = """
            CREATE TABLE IF NOT EXISTS jobs (
                id uuid PRIMARY KEY,
                type text NOT NULL,
                payload jsonb NOT NULL,
                status text NOT NULL CHECK (status IN ('scheduled', 'running', 'succeeded', 'failed')),
                priority integer NOT NULL DEFAULT 0,
                scheduled_at timestamptz NOT NULL,
                attempts integer NOT NULL DEFAULT 0,
                max_attempts integer NOT NULL CHECK (max_attempts > 0),
                locked_by text NULL,
                locked_until timestamptz NULL,
                last_error text NULL,
                idempotency_key text NULL UNIQUE,
                created_at timestamptz NOT NULL DEFAULT now(),
                updated_at timestamptz NOT NULL DEFAULT now()
            );
            ALTER TABLE jobs ADD COLUMN IF NOT EXISTS csv_result text;
            ALTER TABLE jobs ADD COLUMN IF NOT EXISTS claim_token uuid;
            CREATE INDEX IF NOT EXISTS ix_jobs_claim
                ON jobs (priority DESC, scheduled_at, created_at)
                WHERE status = 'scheduled';
            CREATE INDEX IF NOT EXISTS ix_jobs_expired_lease
                ON jobs (locked_until)
                WHERE status = 'running';
            CREATE TABLE IF NOT EXISTS worker_instances (
                worker_id text PRIMARY KEY,
                last_seen_at timestamptz NOT NULL DEFAULT now()
            );
            """;

        await using var command = dataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<Guid> EnqueueAsync(JobSubmission job, CancellationToken cancellationToken, int? capacity = null)
    {
        // Serialize bounded submissions across API replicas. Unbounded local submissions
        // deliberately opt out; all public replicas must use the same demo configuration.
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (capacity is not null)
        {
            await using var gate = new NpgsqlCommand("SELECT pg_advisory_xact_lock(742918631)", connection, transaction);
            await gate.ExecuteNonQueryAsync(cancellationToken);
            if (job.IdempotencyKey is not null)
            {
                await using var existing = new NpgsqlCommand("SELECT id FROM jobs WHERE idempotency_key = @key", connection, transaction);
                existing.Parameters.AddWithValue("key", job.IdempotencyKey);
                if (await existing.ExecuteScalarAsync(cancellationToken) is Guid existingId)
                {
                    await transaction.CommitAsync(cancellationToken);
                    return existingId;
                }
            }
            await using var count = new NpgsqlCommand("SELECT count(*) FROM jobs", connection, transaction);
            if ((long)(await count.ExecuteScalarAsync(cancellationToken))! >= capacity.Value)
                throw new QueueCapacityException();
        }
        const string sql = """
            INSERT INTO jobs (id, type, payload, status, priority, scheduled_at, max_attempts, idempotency_key)
            VALUES (@id, @type, @payload, 'scheduled', @priority, @scheduled_at, @max_attempts, @idempotency_key)
            ON CONFLICT (idempotency_key) DO UPDATE SET idempotency_key = EXCLUDED.idempotency_key
            RETURNING id
            """;

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("id", job.Id);
        command.Parameters.AddWithValue("type", job.Type);
        command.Parameters.AddWithValue("payload", NpgsqlDbType.Jsonb, job.Payload);
        command.Parameters.AddWithValue("priority", job.Priority);
        command.Parameters.AddWithValue("scheduled_at", job.ScheduledAt.ToUniversalTime());
        command.Parameters.AddWithValue("max_attempts", job.MaxAttempts);
        command.Parameters.AddWithValue("idempotency_key", (object?)job.IdempotencyKey ?? DBNull.Value);
        var id = (Guid)(await command.ExecuteScalarAsync(cancellationToken)
            ?? throw new InvalidOperationException("The job insert did not return an ID."));
        await transaction.CommitAsync(cancellationToken);
        return id;
    }

    public async Task<JobRecord?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand($"SELECT {SelectColumns} FROM jobs WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadJob(reader) : null;
    }

    public async Task<IReadOnlyList<JobRecord>> ListRecentAsync(int limit, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            $"SELECT {SelectColumns} FROM jobs ORDER BY created_at DESC LIMIT @limit");
        command.Parameters.AddWithValue("limit", limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var jobs = new List<JobRecord>();
        while (await reader.ReadAsync(cancellationToken))
        {
            jobs.Add(ReadJob(reader));
        }

        return jobs;
    }

    public async Task<JobRecord?> ClaimNextAsync(
        string workerId,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        const string sql = """
            WITH candidate AS (
                SELECT id FROM jobs
                WHERE status = 'scheduled' AND scheduled_at <= now()
                ORDER BY priority DESC, scheduled_at, created_at
                FOR UPDATE SKIP LOCKED
                LIMIT 1
            )
            UPDATE jobs AS job
            SET status = 'running',
                attempts = attempts + 1,
                locked_by = @worker_id,
                claim_token = @claim_token,
                locked_until = now() + @lease,
                last_error = NULL,
                updated_at = now()
            FROM candidate
            WHERE job.id = candidate.id
            RETURNING job.id, job.type, job.payload::text, job.status, job.priority,
                job.scheduled_at, job.attempts, job.max_attempts, job.locked_by,
                job.last_error, job.created_at, job.updated_at, job.claim_token
            """;

        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("worker_id", workerId);
        command.Parameters.AddWithValue("claim_token", Guid.NewGuid());
        command.Parameters.AddWithValue("lease", leaseDuration);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadJob(reader) : null;
    }

    public async Task<bool> RenewLeaseAsync(
        Guid jobId,
        Guid claimToken,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE jobs SET locked_until = now() + @lease, updated_at = now()
            WHERE id = @id AND status = 'running' AND claim_token = @claim_token AND locked_until > now()
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("id", jobId);
        command.Parameters.AddWithValue("claim_token", claimToken);
        command.Parameters.AddWithValue("lease", leaseDuration);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task CompleteAsync(Guid jobId, Guid claimToken, CancellationToken cancellationToken, string? csvResult = null)
    {
        const string sql = """
            UPDATE jobs SET status = 'succeeded', csv_result = @result, locked_by = NULL, claim_token = NULL, locked_until = NULL, updated_at = now()
            WHERE id = @id AND status = 'running' AND claim_token = @claim_token AND locked_until > now()
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("id", jobId);
        command.Parameters.AddWithValue("claim_token", claimToken);
        command.Parameters.AddWithValue("result", NpgsqlDbType.Text, (object?)csvResult ?? DBNull.Value);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException($"Claim '{claimToken}' no longer owns job {jobId}.");
        }
    }

    public async Task RetryOrFailAsync(
        Guid jobId,
        Guid claimToken,
        string error,
        TimeSpan retryDelay,
        CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE jobs
            SET status = CASE WHEN attempts >= max_attempts THEN 'failed' ELSE 'scheduled' END,
                scheduled_at = CASE WHEN attempts >= max_attempts THEN scheduled_at ELSE now() + @retry_delay END,
                locked_by = NULL, claim_token = NULL,
                locked_until = NULL,
                last_error = @error,
                updated_at = now()
            WHERE id = @id AND status = 'running' AND claim_token = @claim_token AND locked_until > now()
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("id", jobId);
        command.Parameters.AddWithValue("claim_token", claimToken);
        command.Parameters.AddWithValue("error", error);
        command.Parameters.AddWithValue("retry_delay", retryDelay);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException($"Claim '{claimToken}' no longer owns job {jobId}.");
        }
    }

    public async Task<string?> GetCsvAsync(Guid id, CancellationToken token)
    {
        await using var command = dataSource.CreateCommand("SELECT csv_result FROM jobs WHERE id = @id AND status = 'succeeded'");
        command.Parameters.AddWithValue("id", id);
        return await command.ExecuteScalarAsync(token) as string;
    }

    public async Task<bool> RetryFailedAsync(Guid jobId, CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE jobs
            SET status = 'scheduled', attempts = 0, scheduled_at = now(), last_error = NULL,
                locked_by = NULL, claim_token = NULL, locked_until = NULL, updated_at = now()
            WHERE id = @id AND status = 'failed'
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("id", jobId);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task RecoverExpiredAsync(CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE jobs
            SET status = CASE WHEN attempts >= max_attempts THEN 'failed' ELSE 'scheduled' END,
                scheduled_at = CASE
                    WHEN attempts >= max_attempts THEN scheduled_at
                    ELSE now() + LEAST(interval '2 seconds' * power(2, LEAST(attempts - 1, 8)), interval '5 minutes')
                END,
                locked_by = NULL, claim_token = NULL,
                locked_until = NULL,
                last_error = 'Worker lease expired.',
                updated_at = now()
            WHERE status = 'running' AND locked_until < now()
            """;
        await using var command = dataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task HeartbeatAsync(string workerId, CancellationToken cancellationToken)
    {
        const string sql = """
            INSERT INTO worker_instances (worker_id, last_seen_at) VALUES (@worker_id, now())
            ON CONFLICT (worker_id) DO UPDATE SET last_seen_at = now()
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("worker_id", workerId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task CleanupAsync(TimeSpan retention, CancellationToken cancellationToken)
    {
        if (retention < TimeSpan.FromHours(1))
            throw new ArgumentOutOfRangeException(nameof(retention), "Retention must be at least one hour.");
        const string sql = """
            DELETE FROM jobs WHERE status IN ('succeeded', 'failed') AND updated_at < now() - @retention;
            DELETE FROM worker_instances WHERE last_seen_at < now() - interval '1 day';
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("retention", retention);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task StopWorkerAsync(string workerId, CancellationToken cancellationToken)
    {
        const string sql = "DELETE FROM worker_instances WHERE worker_id = @worker_id";
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("worker_id", workerId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<WorkerInfo>> GetActiveWorkersAsync(
        TimeSpan activeWithin,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT worker_id, last_seen_at FROM worker_instances
            WHERE last_seen_at >= now() - @active_within ORDER BY worker_id
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("active_within", activeWithin);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var workers = new List<WorkerInfo>();
        while (await reader.ReadAsync(cancellationToken))
        {
            workers.Add(new WorkerInfo(reader.GetString(0), reader.GetFieldValue<DateTimeOffset>(1)));
        }
        return workers;
    }

    private static JobRecord ReadJob(NpgsqlDataReader reader)
    {
        var status = reader.GetString(3) switch
        {
            "scheduled" => JobStatus.Scheduled,
            "running" => JobStatus.Running,
            "succeeded" => JobStatus.Succeeded,
            "failed" => JobStatus.Failed,
            var value => throw new InvalidOperationException($"Unknown job status '{value}'.")
        };

        return new JobRecord(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetString(2),
            status,
            reader.GetInt32(4),
            reader.GetFieldValue<DateTimeOffset>(5),
            reader.GetInt32(6),
            reader.GetInt32(7),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.IsDBNull(9) ? null : reader.GetString(9),
            reader.GetFieldValue<DateTimeOffset>(10),
            reader.GetFieldValue<DateTimeOffset>(11),
            reader.IsDBNull(12) ? null : reader.GetGuid(12));
    }
}
