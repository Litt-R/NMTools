using System.IO;

namespace NMTools.App.Infrastructure;

/// <summary>
/// 更新渠道。稳定版只通过 <c>releases/latest</c> 接受正式发布；测试版额外接受
/// GitHub 上标记为 prerelease 的版本。渠道由发布包里的 <c>update-channel.txt</c>
/// 决定，不写入用户设置，避免用户无意中切到未验证的版本。
/// </summary>
public enum UpdateChannel
{
    Stable = 0,
    Beta = 1,
}

/// <summary>
/// 读取发布包内的渠道标记。文件缺失、不可读或内容无法识别时一律按稳定版处理：
/// 正式包不需要携带任何额外文件，只有测试版发布会写入 <c>beta</c>。
/// </summary>
public static class UpdateChannelReader
{
    public const string FileName = "update-channel.txt";

    public static UpdateChannel Read(string appDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appDirectory);

        try
        {
            var path = Path.Combine(appDirectory, FileName);
            if (!File.Exists(path))
            {
                return UpdateChannel.Stable;
            }

            var text = File.ReadAllText(path).Trim();
            return string.Equals(text, "beta", StringComparison.OrdinalIgnoreCase)
                ? UpdateChannel.Beta
                : UpdateChannel.Stable;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return UpdateChannel.Stable;
        }
    }
}
