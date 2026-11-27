using JobProcessing.Core;

public static class JobNotification
{
    public static async Task TryPublishAsync(IServiceProvider services, ILogger logger, CancellationToken token)
    {
        try
        {
            await services.GetRequiredService<IJobSignal>().PublishAsync(token);
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            logger.LogWarning(error, "Job persisted but worker notification failed. Workers will poll for work.");
        }
    }
}
