namespace NMTools.Core.Updates;

/// <summary>
/// 更新渠道。稳定版只接受正式发布；抢先体验版（内部仍称 Beta）同时接受
/// GitHub 上的 prerelease，且只升不降。
/// </summary>
public enum UpdateChannel
{
    Stable = 0,
    Beta = 1,
}
