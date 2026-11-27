using JobProcessing.Core;

namespace JobProcessing.Core.Tests;

public sealed class RetryPolicyTests
{
    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 4)]
    [InlineData(3, 8)]
    public void GetDelay_DoublesForEachAttempt(int attempt, int expectedSeconds)
    {
        var delay = RetryPolicy.GetDelay(attempt, TimeSpan.FromSeconds(2), TimeSpan.FromMinutes(1));

        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), delay);
    }

    [Fact]
    public void GetDelay_DoesNotExceedMaximum()
    {
        var delay = RetryPolicy.GetDelay(10, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(30));

        Assert.Equal(TimeSpan.FromSeconds(30), delay);
    }

    [Fact]
    public void GetDelay_CapsBaseDelayWhenItExceedsMaximum()
    {
        var delay = RetryPolicy.GetDelay(1, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(3));

        Assert.Equal(TimeSpan.FromSeconds(3), delay);
    }

    [Fact]
    public void GetDelay_RejectsZeroAttempt()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => RetryPolicy.GetDelay(0, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1)));
    }
}
