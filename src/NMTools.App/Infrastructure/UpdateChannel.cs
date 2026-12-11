using System.Reflection;
using NMTools.Core.Updates;

namespace NMTools.App.Infrastructure;

/// <summary>
/// 读取编译进程序集的默认更新渠道。元数据缺失或内容无法识别时一律按稳定版处理。
///
/// 默认渠道由构建时的 <c>DefaultUpdateChannel</c> 程序集元数据决定：
/// 正式包为 <c>Stable</c>，<c>publish-portable.ps1 -Beta</c> 发布时为 <c>Beta</c>。
/// 发布包不再携带 <c>update-channel.txt</c>，避免多一个可见文件。
/// </summary>
public static class UpdateChannelReader
{
    public const string MetadataKey = "DefaultUpdateChannel";

    public static UpdateChannel Read()
    {
        var value = typeof(UpdateChannelReader).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => string.Equals(attribute.Key, MetadataKey, StringComparison.Ordinal))
            ?.Value;

        return Parse(value);
    }

    /// <summary>
    /// 只识别 <c>beta</c>（不区分大小写，忽略首尾空白）；其他值都按稳定版处理。
    /// 单独暴露给测试，避免测试必须重新构建程序集才能覆盖各种元数据内容。
    /// </summary>
    public static UpdateChannel Parse(string? value)
    {
        return string.Equals(value?.Trim(), "beta", StringComparison.OrdinalIgnoreCase)
            ? UpdateChannel.Beta
            : UpdateChannel.Stable;
    }
}
