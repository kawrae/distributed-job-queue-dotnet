namespace JobProcessing.Worker;

public interface IJobHandler
{
    string Type { get; }
    Task<string?> HandleAsync(string payload, CancellationToken cancellationToken);
}
