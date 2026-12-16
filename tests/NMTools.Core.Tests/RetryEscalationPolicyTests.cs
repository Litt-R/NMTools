using NMTools.Core;

namespace NMTools.Core.Tests;

public sealed class RetryEscalationPolicyTests
{
    [Fact]
    public void FirstRetry_DoesNotRefreshFocus()
    {
        // 第一次重试仍然直接补发，不做额外焦点切换。
        Assert.False(
            RetryEscalationPolicy.ShouldRefreshTargetFocus(
                completedRetryAttempts: 0,
                sinceLastRetry: TimeSpan.Zero));
    }

    [Fact]
    public void SecondRetryWithinWindow_RefreshesFocus()
    {
        Assert.True(
            RetryEscalationPolicy.ShouldRefreshTargetFocus(
                completedRetryAttempts: 1,
                sinceLastRetry: TimeSpan.FromSeconds(3)));
        Assert.True(
            RetryEscalationPolicy.ShouldRefreshTargetFocus(
                completedRetryAttempts: 3,
                sinceLastRetry: TimeSpan.FromSeconds(59)));
    }

    [Fact]
    public void RetryAfterResetWindow_StartsFreshWithoutRefresh()
    {
        Assert.False(
            RetryEscalationPolicy.ShouldRefreshTargetFocus(
                completedRetryAttempts: 2,
                sinceLastRetry: RetryEscalationPolicy.RetryResetWindow));
    }

    [Fact]
    public void NegativeElapsedTime_DoesNotRefresh()
    {
        Assert.False(
            RetryEscalationPolicy.ShouldRefreshTargetFocus(
                completedRetryAttempts: 1,
                sinceLastRetry: TimeSpan.FromMilliseconds(-1)));
    }
}
