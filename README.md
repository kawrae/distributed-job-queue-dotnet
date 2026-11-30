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

The **Task center** at <http://localhost:8080/tasks.html> provides an item-entry form for CSV reports, scheduling and priority controls, plain-language progress updates, downloads, and sample checks for completion and retries. The **Workspace** retains the JSON submission form and technical queue details.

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

Signed-in admins can manually requeue failed jobs from the dashboard. The retry API requires an admin session cookie and a valid antiforgery token.

`ScheduledAt` accepts an ISO-8601 timestamp. Higher `Priority` values are claimed first among due jobs. The included `echo` handler is a minimal example; add a handler implementing `IJobHandler` and register it in the worker's dependency injection setup.

## Demo mode

Demo mode is **enabled by default** (`Demo__Enabled=true` on the API). Jobs, payloads, and downloads are shared between visitors. Use sample data only. Manual retries and bulk deletion require an admin login. See [SECURITY.md](SECURITY.md) for the trust boundary and deployment requirements.

- Only `echo`, `csv-export`, and `demo-failure` submissions are accepted. The failure handler deliberately throws to demonstrate backoff and terminal failure.
- Each API process allows 30 write requests and 300 job/worker read requests per minute. These are shared budgets, not per-user limits. Excess requests receive HTTP 429 and a `Retry-After` header. A multi-replica deployment multiplies these request budgets.
- PostgreSQL enforces a 1,000 stored-job cap for demo submissions, including completed results. A transaction and advisory lock serialize the capacity check across API replicas. Existing idempotency keys still return their receipt at capacity. This cap applies only to submissions through APIs with demo mode enabled.
- Requests are limited to 64 KiB; JSON payloads to 32 KiB. CSV payloads allow 1–1,000 rows, 1–50 string cells per row, and at most 2,000 characters per cell. Workers independently validate CSV payloads and cap UTF-8 exports at 256 KiB.
- Demo jobs allow at most five attempts, priorities from -10 to 10, and scheduling up to 24 hours ahead.
- Workers delete succeeded/failed jobs and their results 24 hours after their last update, and remove heartbeats older than one day. Pending/running jobs are preserved. `Worker__RetentionHours` changes terminal retention (1–8,760 hours). Cleanup runs with worker maintenance, so it pauses when all workers are offline.

Deleting a job also deletes its idempotency key: duplicate-submission protection lasts only while that record is retained. Old result URLs return 404 after cleanup. A full demo returns 429 until cleanup frees space; it never evicts pending work to accept new submissions.

Setting `Demo__Enabled=false` requires an admin login for all job and worker endpoints. It permits custom handler submissions and disables the demo scheduling, attempt, priority, queue rate, and stored-job limits. Request, payload, CSV and login limits remain in effect. This is one trusted workspace; accounts with the Admin role can access all jobs. The former API-key gate has been replaced by Identity cookie authentication.

## Admin login

The API uses ASP.NET Core Identity with PostgreSQL, role authorization, protected session cookies and antiforgery tokens. There is no default password or public registration.

With the local Docker stack running, create your account from PowerShell:

```powershell
./scripts/Set-Admin.ps1 -Docker
```

The script prompts for your username and a unique passphrase of 14–128 characters without putting the password in command history. It creates the account and exits; it refuses to overwrite an existing account. Then open <http://localhost:8080/login.html> or choose **Admin sign in** in the navigation. Admins can retry failed jobs, clear finished jobs, change their password and sign out all sessions. Demo limits still apply to admins.

If running the API directly, configure `ConnectionStrings__Postgres` and use the script without `-Docker`. For operator recovery, add `-ResetPassword`; this resets the named admin's password, clears lockout and revokes existing sessions. Remove provisioning credentials from any external environment after use.

Sessions expire after 30 minutes. Five failed password attempts lock an account for 15 minutes, and each API process permits ten login/password-change requests per minute. Production requires HTTPS. The localhost-only Compose stack uses Development mode to allow local HTTP; do not use that environment setting for public hosting.

Identity tables have versioned EF Core migrations, applied on startup separately from the queue tables. The `api-keys` volume persists cookie-protection keys across container restarts. To generate future migrations: `dotnet tool restore`, then `dotnet ef migrations add <Name> --project src/JobProcessing.Api`.

### Retry example

Select **Retry / failure demo**, set **Max attempts** to 3, and submit. The job retries after about two and four seconds, then fails. Open **Details** to inspect the error. Signed-in admins can select **Retry** to reset the attempt budget.

## Failure recovery

Workers retry failed database operations with a delay. Startup/maintenance/subscription retries use capped exponential backoff. Redis connection/subscription failure does not block PostgreSQL polling, and the Redis client reconnects automatically. A lease-renewal error cancels the current handler; the expired claim can then be recovered. Shutdown also signals handler cancellation. Handlers must cooperate with cancellation and make external side effects idempotent: claim tokens protect queue state, not arbitrary external systems.

## Deployment

- `src/JobProcessing.Api/Dockerfile` builds the API, which also serves the dashboard from `wwwroot`.
- `src/JobProcessing.Worker/Dockerfile` builds the continuously running worker process.
- Both services connect to the same PostgreSQL database and Redis instance using the environment variables below.

Docker Compose defines the complete local stack, including PostgreSQL storage and service health checks.

## Configuration and development

Connection settings are configured with `ConnectionStrings__Postgres` and `Redis__ConnectionString`. `Worker__Concurrency` controls the number of job-processing loops per worker process (default `4`, maximum `128`).

Build and run focused tests:

```powershell
dotnet build distributed-job-queue-dotnet.slnx
dotnet test distributed-job-queue-dotnet.slnx
```

GitHub Actions runs the full suite against PostgreSQL 16 on pushes and pull requests. For a local integration run, point `QUEUE_TEST_POSTGRES` at a disposable PostgreSQL database before running `dotnet test`. The test account needs permission to create schemas. Each case uses its own schema and removes it afterwards. Without this variable, retry-policy and CSV-handler tests run and the PostgreSQL cases are skipped. Integration coverage includes stale claims within one process, lease expiry, priority/scheduling, exhausted retries, atomic capacity, retention, HTTP validation/rate limits, database-query recovery, and a real Redis client unable to connect at startup.

The API and worker create the database schema idempotently at startup.
