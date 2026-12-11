namespace NMTools.Core;

/// <summary>
/// 连续重试时的剪贴板同步等待策略。
///
/// 重试会重新写入剪贴板。如果上一次同步尚未完成就再次写入，NoMachine 的同步
/// 会从头开始；只等固定的全局延迟时，粘贴动作仍可能赶在同步完成之前发出。
/// 第一次重试按全局延迟的 2 倍等待，之后每多按一次翻倍，并设上限，使正常
/// 网络下的第一次重试保持轻量，网络变慢时用后续重试覆盖更长的同步窗口。
/// </summary>
public static class RetrySyncPolicy
{
    public const int MinimumSettleDelayMilliseconds = 800;
    public const int MaximumSettleDelayMilliseconds = 5000;

    // 2^8 已经足以把任何允许的全局延迟推到上限，同时避免指数无限增长。
    private const int MaximumExponent = 8;

    public static TimeSpan GetSettleDelay(TimeSpan globalSettleDelay, int attempt)
    {
        if (attempt < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(attempt),
                attempt,
                "重试次数必须从 1 开始。");
        }

        var exponent = Math.Min(attempt, MaximumExponent);
        var milliseconds = globalSettleDelay.TotalMilliseconds * Math.Pow(2, exponent);
        return TimeSpan.FromMilliseconds(
            Math.Clamp(
                milliseconds,
                MinimumSettleDelayMilliseconds,
                MaximumSettleDelayMilliseconds));
    }
}
