using System.Threading.Channels;
using JobProcessing.Core;
using StackExchange.Redis;

namespace JobProcessing.Infrastructure;

public sealed class RedisJobSignal(IConnectionMultiplexer redis) : IJobSignal
{
    private static readonly RedisChannel ChannelName = RedisChannel.Literal("jobs:available");
    private readonly Channel<bool> _signals = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    public Task PublishAsync(CancellationToken cancellationToken) =>
        redis.GetSubscriber().PublishAsync(ChannelName, "available");

    public async Task SubscribeAsync(CancellationToken cancellationToken)
    {
        await redis.GetSubscriber().SubscribeAsync(ChannelName, (_, _) => _signals.Writer.TryWrite(true));
    }

    public async Task WaitAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            await _signals.Reader.ReadAsync(timeoutSource.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }
    }
}
