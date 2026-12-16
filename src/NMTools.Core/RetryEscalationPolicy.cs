namespace NMTools.Core;

/// <summary>
/// 连续重试仍失败时的恢复策略。
///
/// 日志与人工观察发现：NoMachine 的剪贴板同步偶尔会卡住，此时反复按重试快捷键
/// 都无效；重新打开输入气泡并重新提交（窗口焦点离开再回到 NoMachine）才恢复。
/// 因此第一次重试保持原样；如果已经完成过一次重试、用户在 60 秒内再次按重试，
/// 在重试前做一次不可见的焦点刷新（1x1 透明窗口短暂获得焦点再关闭、重新激活目标），
/// 模拟气泡开合带来的焦点切换，用户看到的仍然只是原来的静默重试。
/// </summary>
public static class RetryEscalationPolicy
{
    public static readonly TimeSpan RetryResetWindow = TimeSpan.FromSeconds(60);

    /// <summary>
    /// 当前这次重试是否应附带一次不可见的焦点刷新。
    /// </summary>
    /// <param name="completedRetryAttempts">上一次连续重试已进行的次数（0 表示尚未重试过）。</param>
    /// <param name="sinceLastRetry">距上一次重试开始的时间。</param>
    public static bool ShouldRefreshTargetFocus(
        int completedRetryAttempts,
        TimeSpan sinceLastRetry)
    {
        return completedRetryAttempts >= 1
            && sinceLastRetry >= TimeSpan.Zero
            && sinceLastRetry < RetryResetWindow;
    }
}
