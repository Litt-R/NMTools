using NMTools.App.Infrastructure;
using NMTools.Core.Updates;

namespace NMTools.Core.Tests;

/// <summary>
/// 默认更新渠道来自程序集元数据，不再是发布包里的文件。
/// 正式构建默认 Stable；-Beta 发布通过 DefaultUpdateChannel=Beta 覆盖。
/// </summary>
public sealed class UpdateChannelReaderTests
{
    [Fact]
    public void Read_DefaultTestBuild_IsStable()
    {
        // 测试构建不传 DefaultUpdateChannel，因此 App 项目使用默认值 Stable。
        Assert.Equal(UpdateChannel.Stable, UpdateChannelReader.Read());
    }

    [Theory]
    [InlineData("beta", UpdateChannel.Beta)]
    [InlineData("BETA", UpdateChannel.Beta)]
    [InlineData(" beta ", UpdateChannel.Beta)]
    [InlineData("stable", UpdateChannel.Stable)]
    [InlineData("", UpdateChannel.Stable)]
    [InlineData(null, UpdateChannel.Stable)]
    [InlineData("unknown", UpdateChannel.Stable)]
    public void Parse_RecognizesOnlyBeta(string? value, UpdateChannel expected)
    {
        Assert.Equal(expected, UpdateChannelReader.Parse(value));
    }
}
