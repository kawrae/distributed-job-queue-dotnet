using JobProcessing.Core;
using JobProcessing.Infrastructure;

namespace JobProcessing.Worker;

public sealed class JobWorkerService(
    PostgresJobStore store,
    IJobSignal signal,
    IEnumerable<IJobHandler> handlers,
    IConfiguration configuration,
    ILogger<JobWorkerService> logger) : BackgroundService
{
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan LeaseRenewalInterval = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan BaseRetryDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMinutes(5);
    private readonly Dictionary<string, IJobHandler> _handlers = handlers.ToDictionary(
        handler => handler.Type,
        StringComparer.OrdinalIgnoreCase);
    private readonly string _workerId = $"{Environment.MachineName}-{Guid.NewGuid():N}";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RetryInfrastructureAsync(() => store.InitializeAsync(stoppingToken), stoppingToken);
        logger.LogInformation("Worker {WorkerId} started.", _workerId);

        var configuredConcurrency = configuration.GetValue("Worker:Concurrency", 4);
        if (configuredConcurrency is < 1 or > 128)
        {
            throw new InvalidOperationException("Worker:Concurrency must be between 1 and 128.");
        }
        var retentionHours = configuration.GetValue("Worker:RetentionHours", 24);
        if (retentionHours is < 1 or > 8760)
            throw new InvalidOperationException("Worker:RetentionHours must be between 1 and 8760.");

        var loops = Enumerable.Range(0, configuredConcurrency)
            .Select(_ => RunWorkerLoopAsync(stoppingToken))
            .Append(RunHeartbeatLoopAsync(stoppingToken))
            .Append(SubscribeAsync(stoppingToken));

        try
        {
            await Task.WhenAll(loops);
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await store.StopWorkerAsync(_workerId, cleanup.Token); }
            catch (Exception error) { logger.LogWarning(error, "Could not remove worker heartbeat; it will expire."); }
            logger.LogInformation("Worker {WorkerId} stopped.", _workerId);
        }
    }

    private async Task RunWorkerLoopAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var job = await store.ClaimNextAsync(_workerId, LeaseDuration, stoppingToken);
                if (job is null)
                    await signal.WaitAsync(TimeSpan.FromSeconds(1), stoppingToken);
                else
                    await ProcessJobAsync(job, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error)
            {
                logger.LogWarning(error, "Worker operation failed; retrying after a delay. Any abandoned claim will expire.");
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
        }
    }

    private async Task ProcessJobAsync(JobRecord job, CancellationToken stoppingToken)
    {
        if (!_handlers.TryGetValue(job.Type, out var handler))
        {
            await RecordFailureAsync(job, $"No handler is registered for job type '{job.Type}'.");
            return;
        }

        using var execution = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var renewal = RenewLeaseAsync(job, execution);
        string? csvResult = null;
        Exception? failure = null;
        var leaseOwned = true;

        try
        {
            csvResult = await handler.HandleAsync(job.Payload, execution.Token);
        }
        catch (OperationCanceledException) when (execution.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        finally
        {
            execution.Cancel();
            try
            {
                leaseOwned = await renewal;
            }
            catch (OperationCanceledException)
            {
            }
        }

        if (!leaseOwned)
        {
            return;
        }

        if (failure is null)
        {
            await store.CompleteAsync(job.Id, job.ClaimToken!.Value, stoppingToken, csvResult);
            logger.LogInformation("Job {JobId} completed.", job.Id);
            return;
        }

        logger.LogWarning(failure, "Handler failed for job {JobId}.", job.Id);
        await RecordFailureAsync(job, failure.Message);
    }

    private async Task<bool> RenewLeaseAsync(JobRecord job, CancellationTokenSource execution)
    {
        try
        {
            while (!execution.IsCancellationRequested)
            {
                await Task.Delay(LeaseRenewalInterval, execution.Token);
                if (!await store.RenewLeaseAsync(job.Id, job.ClaimToken!.Value, LeaseDuration, execution.Token))
                {
                    logger.LogWarning("Lease ownership was lost for job {JobId}.", job.Id);
                    execution.Cancel();
                    return false;
                }
            }
        }
        catch (OperationCanceledException) when (execution.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            logger.LogWarning(error, "Lease renewal failed for {JobId}; cancelling execution.", job.Id);
            execution.Cancel();
            return false;
        }

        return true;
    }

    private async Task RecordFailureAsync(JobRecord job, string error)
    {
        var retryDelay = RetryPolicy.GetDelay(job.Attempts, BaseRetryDelay, MaxRetryDelay);
        await store.RetryOrFailAsync(job.Id, job.ClaimToken!.Value, error[..Math.Min(error.Length, 4000)], retryDelay, CancellationToken.None);
        logger.LogWarning(
            "Job {JobId} failed on attempt {Attempt}/{MaxAttempts}. Error: {Error}",
            job.Id,
            job.Attempts,
            job.MaxAttempts,
            error);
    }

    private async Task RunHeartbeatLoopAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await RetryInfrastructureAsync(async () =>
            {
                await store.HeartbeatAsync(_workerId, stoppingToken);
                await store.RecoverExpiredAsync(stoppingToken);
                await store.CleanupAsync(TimeSpan.FromHours(configuration.GetValue("Worker:RetentionHours", 24)), stoppingToken);
            }, stoppingToken);
            await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
        }
    }

    private Task SubscribeAsync(CancellationToken token) =>
        RetryInfrastructureAsync(() => signal.SubscribeAsync(token), token);

    private async Task RetryInfrastructureAsync(Func<Task> action, CancellationToken token)
    {
        var attempt = 0;
        while (!token.IsCancellationRequested)
        {
            try { await action(); return; }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                var delay = RetryPolicy.GetDelay(++attempt, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30));
                logger.LogWarning(error, "Infrastructure unavailable; retrying in {Delay}.", delay);
                await Task.Delay(delay, token);
            }
        }
    }
}
