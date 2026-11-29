namespace JobProcessing.Worker;

// A bounded, intentional failure lets public visitors explore retries without
// exposing arbitrary handler names or external side effects.
public sealed class DemoFailureHandler : IJobHandler
{
    public string Type => "demo-failure";
    public Task<string?> HandleAsync(string payload, CancellationToken cancellationToken) =>
        Task.FromException<string?>(new InvalidOperationException("Demo failure: watch automatic retries, then inspect the failed job."));
}
