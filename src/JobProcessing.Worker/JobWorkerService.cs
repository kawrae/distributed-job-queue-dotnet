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
        await store.InitializeAsync(stoppingToken);
        await signal.SubscribeAsync(stoppingToken);
        await store.RecoverExpiredAsync(stoppingToken);
        await store.HeartbeatAsync(_workerId, stoppingToken);
        logger.LogInformation("Worker {WorkerId} started.", _workerId);

        var configuredConcurrency = configuration.GetValue("Worker:Concurrency", 4);
        if (configuredConcurrency is < 1 or > 128)
        {
            throw new InvalidOperationException("Worker:Concurrency must be between 1 and 128.");
        }

        var loops = Enumerable.Range(0, configuredConcurrency)
            .Select(_ => RunWorkerLoopAsync(stoppingToken))
            .Append(RunHeartbeatLoopAsync(stoppingToken));

        try
        {
            await Task.WhenAll(loops);
        }
        finally
        {
            await store.StopWorkerAsync(_workerId, CancellationToken.None);
            logger.LogInformation("Worker {WorkerId} stopped.", _workerId);
        }
    }

    private async Task RunWorkerLoopAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var job = await store.ClaimNextAsync(_workerId, LeaseDuration, stoppingToken);
            if (job is null)
            {
                await signal.WaitAsync(TimeSpan.FromSeconds(1), stoppingToken);
                continue;
            }

            await ProcessJobAsync(job);
        }
    }

    private async Task ProcessJobAsync(JobRecord job)
    {
        if (!_handlers.TryGetValue(job.Type, out var handler))
        {
            await RecordFailureAsync(job, $"No handler is registered for job type '{job.Type}'.");
            return;
        }

        using var execution = new CancellationTokenSource();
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
            await store.CompleteAsync(job.Id, _workerId, CancellationToken.None, csvResult);
            logger.LogInformation("Job {JobId} completed.", job.Id);
            return;
        }

        await RecordFailureAsync(job, failure.ToString());
    }

    private async Task<bool> RenewLeaseAsync(JobRecord job, CancellationTokenSource execution)
    {
        try
        {
            while (!execution.IsCancellationRequested)
            {
                await Task.Delay(LeaseRenewalInterval, execution.Token);
                if (!await store.RenewLeaseAsync(job.Id, _workerId, LeaseDuration, execution.Token))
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

        return true;
    }

    private async Task RecordFailureAsync(JobRecord job, string error)
    {
        var retryDelay = RetryPolicy.GetDelay(job.Attempts, BaseRetryDelay, MaxRetryDelay);
        await store.RetryOrFailAsync(job.Id, _workerId, error, retryDelay, CancellationToken.None);
        logger.LogWarning(
            "Job {JobId} failed on attempt {Attempt}/{MaxAttempts}. Error: {Error}",
            job.Id,
            job.Attempts,
            job.MaxAttempts,
            error);
    }

    private async Task RunHeartbeatLoopAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await store.HeartbeatAsync(_workerId, stoppingToken);
            await store.RecoverExpiredAsync(stoppingToken);
        }
    }
}
