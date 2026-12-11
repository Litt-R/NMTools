using NMTools.Core;

namespace NMTools.Core.Tests;

public sealed class RetrySyncPolicyTests
{
    [Fact]
    public void FirstRetry_DoublesTheConfiguredDelay()
    {
        Assert.Equal(
            TimeSpan.FromMilliseconds(1300),
            RetrySyncPolicy.GetSettleDelay(TimeSpan.FromMilliseconds(650), 1));
    }

    [Fact]
    public void ConsecutiveRetries_DoubleUntilTheCap()
    {
        var global = TimeSpan.FromMilliseconds(650);

        Assert.Equal(TimeSpan.FromMilliseconds(1300), RetrySyncPolicy.GetSettleDelay(global, 1));
        Assert.Equal(TimeSpan.FromMilliseconds(2600), RetrySyncPolicy.GetSettleDelay(global, 2));
        Assert.Equal(TimeSpan.FromMilliseconds(5000), RetrySyncPolicy.GetSettleDelay(global, 3));
    }

    [Fact]
    public void DefaultDelay_StartsAtTheMinimum()
    {
        var global = TimeSpan.FromMilliseconds(400);

        Assert.Equal(TimeSpan.FromMilliseconds(800), RetrySyncPolicy.GetSettleDelay(global, 1));
        Assert.Equal(TimeSpan.FromMilliseconds(1600), RetrySyncPolicy.GetSettleDelay(global, 2));
        Assert.Equal(TimeSpan.FromMilliseconds(3200), RetrySyncPolicy.GetSettleDelay(global, 3));
        Assert.Equal(TimeSpan.FromMilliseconds(5000), RetrySyncPolicy.GetSettleDelay(global, 4));
    }

    [Fact]
    public void TinyDelay_IsRaisedToTheMinimum()
    {
        // 全局允许 50 ms；如果直接乘 2，重试只等 100 ms，等于没有等。
        Assert.Equal(
            TimeSpan.FromMilliseconds(800),
            RetrySyncPolicy.GetSettleDelay(TimeSpan.FromMilliseconds(50), 1));
    }

    [Fact]
    public void LargestConfiguredDelay_StaysAtTheCap()
    {
        Assert.Equal(
            TimeSpan.FromMilliseconds(5000),
            RetrySyncPolicy.GetSettleDelay(TimeSpan.FromMilliseconds(5000), 1));
        Assert.Equal(
            TimeSpan.FromMilliseconds(5000),
            RetrySyncPolicy.GetSettleDelay(TimeSpan.FromMilliseconds(5000), 20));
    }

    [Fact]
    public void LargeAttemptNumber_DoesNotOverflow()
    {
        Assert.Equal(
            TimeSpan.FromMilliseconds(5000),
            RetrySyncPolicy.GetSettleDelay(TimeSpan.FromMilliseconds(650), 1000));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void AttemptMustStartAtOne(int attempt)
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => RetrySyncPolicy.GetSettleDelay(TimeSpan.FromMilliseconds(650), attempt));
    }
}
