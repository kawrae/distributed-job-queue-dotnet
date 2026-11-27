using JobProcessing.Core;

namespace JobProcessing.Worker;

public sealed class EchoJobHandler(ILogger<EchoJobHandler> logger) : IJobHandler
{
    public string Type => "echo";

    public Task<string?> HandleAsync(string payload, CancellationToken cancellationToken)
    {
        logger.LogInformation("Processed echo job payload: {Payload}", payload);
        return Task.FromResult<string?>(null);
    }
}
