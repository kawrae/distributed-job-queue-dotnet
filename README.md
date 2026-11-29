# distributed-job-queue-dotnet

A small distributed background-job system built with .NET, PostgreSQL, Redis, and Docker Compose.

## Architecture

- **API** accepts jobs and exposes their state and active workers.
- **Workers** can be run as multiple processes; each process also runs configurable concurrent handlers.
- **PostgreSQL** is the durable source of truth. Workers atomically claim work with `FOR UPDATE SKIP LOCKED`.
- **Redis Pub/Sub** wakes idle workers quickly. Workers still poll PostgreSQL, so a missed notification cannot lose a job.
- **Leases** allow abandoned jobs to be recovered after a worker crash. Retries use capped exponential backoff.
- **Idempotency keys** prevent duplicate submissions from creating multiple job records.
- **Claim tokens** fence database updates to one specific attempt, even if the same worker process reclaims an expired job.

Execution is **at least once**, not exactly once. A worker can finish a side effect and crash before recording completion, so production handlers must make their side effects idempotent. Lease expiry and duplicate handling reduce common failure modes but cannot make arbitrary external effects atomic with PostgreSQL.

## Run locally

Start the API, PostgreSQL, Redis, and one worker:

```powershell
docker compose up --build
```

Open the dashboard at <http://localhost:8080/> to submit jobs, browse recent job status, retry failures, and see active workers.

### Try a CSV export

Submit the prefilled `csv-export` job in the dashboard. When its status changes to **Succeeded**, select **Download CSV**. The sample produces a product and quantity table. To export your own data, supply a `rows` array of string arrays, including any header row. Workers save the result and mark the job successful in one database update. The file is available at `GET /jobs/{id}/result`.

The API acknowledges submissions after PostgreSQL accepts them even if the Redis notification fails. Running workers also poll for due work.

Scale out worker processes:

```powershell
docker compose up --build --scale worker=3
```

Create a job:

```powershell
curl.exe -X POST http://localhost:8080/jobs `
  -H "Content-Type: application/json" `
  -d '{"type":"echo","payload":{"message":"hello"},"priority":10,"maxAttempts":4,"idempotencyKey":"demo-1"}'
```

The response contains the job ID and a `Location` header. Check its state and active workers:

```powershell
curl.exe http://localhost:8080/jobs/<job-id>
curl.exe http://localhost:8080/workers
```

Failed jobs can be manually requeued:

```powershell
curl.exe -X POST http://localhost:8080/jobs/<job-id>/retry
```

`ScheduledAt` accepts an ISO-8601 timestamp. Higher `Priority` values are claimed first among due jobs. The included `echo` handler is a minimal example; add a handler implementing `IJobHandler` and register it in the worker's dependency injection setup.

## Public demo boundaries

Demo mode is **enabled by default** (`Demo__Enabled=true` on the API). This is a shared, anonymous sandbox: every visitor can view submitted payloads, download results, and retry failed demo jobs. Use sample data only; this is not a private job service.

- Only `echo`, `csv-export`, and `demo-failure` submissions are accepted. The failure handler deliberately throws so visitors can observe backoff and terminal failure without installing custom code.
- Each API process allows 30 write requests and 300 job/worker read requests per minute. These are shared budgets, not per-user limits. Excess requests receive HTTP 429 and a `Retry-After` header. A multi-replica deployment multiplies these request budgets.
- PostgreSQL enforces a 1,000 stored-job cap for demo submissions, including completed results. A transaction and advisory lock serialize the capacity check across API replicas. Existing idempotency keys still return their receipt at capacity. All public API replicas must use demo mode.
- Requests are limited to 64 KiB; JSON payloads to 32 KiB. CSV payloads allow 1–1,000 rows, 1–50 string cells per row, and at most 2,000 characters per cell. Workers independently validate CSV payloads and cap UTF-8 exports at 256 KiB.
- Demo jobs allow at most five attempts, priorities from -10 to 10, and scheduling up to 24 hours ahead.
- Workers delete succeeded/failed jobs and their results 24 hours after their last update, and remove heartbeats older than one day. Pending/running jobs are preserved. `Worker__RetentionHours` changes terminal retention (1–8,760 hours). Cleanup runs with worker maintenance, so it pauses when all workers are offline.

Deleting a job also deletes its idempotency key: duplicate-submission protection lasts only while that record is retained. Old result URLs return 404 after cleanup. A full demo returns 429 until cleanup frees space; it never evicts pending work to accept new submissions.

Set `Demo__Enabled=false` only for trusted local/private use when developing custom handlers. This disables the handler allowlist, demo scheduling/attempt/priority limits, rate limits, and stored-job cap; request/payload/CSV limits remain. It does **not** enable authentication. Private or multi-user production use still needs authentication and authorization.

### Demonstrate retries and recovery

1. Select **Retry / failure demo**, set **Max attempts** to 3, and submit. The job retries after about two and four seconds, then fails. Open Details and select Retry to repeat the cycle.
2. Submit a CSV export and download the completed result.
3. Scale workers with `docker compose up --build --scale worker=3`. Competing claims and crash recovery are also exercised deterministically by the integration tests.

Workers retry failed database operations with a delay. Startup/maintenance/subscription retries use capped exponential backoff. Redis connection/subscription failure does not block PostgreSQL polling, and the Redis client reconnects automatically. A lease-renewal error cancels the current handler; the expired claim can then be recovered. Shutdown also signals handler cancellation. Handlers must cooperate with cancellation and make external side effects idempotent: claim tokens protect queue state, not arbitrary external systems.

## Hosting

The simplest deployment keeps the dashboard and API together using `src/JobProcessing.Api/Dockerfile`, runs `src/JobProcessing.Worker/Dockerfile` as a separate continuously running worker, and provides PostgreSQL and Redis services. Set the connection variables below, use HTTPS at your host's ingress, and keep databases off the public internet. Use a dedicated demo database; the local Compose credentials are development examples.

For a Vercel frontend, publish `src/JobProcessing.Api/wwwroot` as static assets and use external rewrites for `/jobs`, `/jobs/:path*`, `/workers`, `/health/:path*`, and `/demo` to the separately hosted API. Keep dynamic API responses uncached. The current .NET API and continuous worker need a container/service host; uploading the repository to Vercel alone will not run the queue.

When upgrading from worker-ID ownership to claim tokens, stop old workers before starting new ones. Startup adds the nullable `claim_token` column automatically. Old abandoned claims recover through lease expiry. Mixing old and new worker binaries would leave the old ownership checks active.

## Configuration and development

Connection settings are configured with `ConnectionStrings__Postgres` and `Redis__ConnectionString`. `Worker__Concurrency` controls the number of job-processing loops per worker process (default `4`, maximum `128`).

Build and run focused tests:

```powershell
dotnet build distributed-job-queue-dotnet.slnx
dotnet test distributed-job-queue-dotnet.slnx
```

GitHub Actions runs the full suite against PostgreSQL 16 on pushes and pull requests. For a local integration run, point `QUEUE_TEST_POSTGRES` at a disposable PostgreSQL database before running `dotnet test`. The test account needs permission to create schemas. Each case uses its own schema and removes it afterwards. Without this variable, retry-policy and CSV-handler tests run and the PostgreSQL cases are skipped. Integration coverage includes stale claims within one process, lease expiry, priority/scheduling, exhausted retries, atomic capacity, retention, HTTP validation/rate limits, database-query recovery, and a real Redis client unable to connect at startup.

The database schema is created idempotently at application/worker startup. This is a bounded portfolio demo, not a complete production platform. A private production service still needs authentication/authorization, versioned handler contracts, metrics/tracing, operational migrations, and deployment-specific resource budgets. The demo limits bound ordinary use; they do not replace host-level abuse protection.
