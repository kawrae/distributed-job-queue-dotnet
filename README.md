# distributed-job-queue-dotnet

A small distributed background-job system built with .NET, PostgreSQL, Redis, and Docker Compose.

## Architecture

- **API** accepts jobs and exposes their state and active workers.
- **Workers** can be run as multiple processes; each process also runs configurable concurrent handlers.
- **PostgreSQL** is the durable source of truth. Workers atomically claim work with `FOR UPDATE SKIP LOCKED`.
- **Redis Pub/Sub** wakes idle workers quickly. Workers still poll PostgreSQL, so a missed notification cannot lose a job.
- **Leases** allow abandoned jobs to be recovered after a worker crash. Retries use capped exponential backoff.
- **Idempotency keys** prevent duplicate submissions from creating multiple job records.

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

## Configuration and development

Connection settings are configured with `ConnectionStrings__Postgres` and `Redis__ConnectionString`. `Worker__Concurrency` controls the number of job-processing loops per worker process (default `4`, maximum `128`).

Build and run focused tests:

```powershell
dotnet build distributed-job-queue-dotnet.slnx
dotnet test distributed-job-queue-dotnet.slnx
```

GitHub Actions runs the full suite against PostgreSQL 16 on pushes and pull requests. For a local integration run, point `QUEUE_TEST_POSTGRES` at a disposable PostgreSQL database before running `dotnet test`. The test account needs permission to create schemas. Each case uses its own schema and removes it afterwards. Without this variable, the six retry tests run and the PostgreSQL cases are skipped.

The database schema is created idempotently at application/worker startup. This is a learning foundation, not a complete production platform: add authentication, authorization, payload/version contracts, metrics/tracing, retention policies, and operational migrations before exposing it to untrusted clients.
