using NMTools.App.Infrastructure;

namespace NMTools.Core.Tests;

/// <summary>
/// 发布包内的更新渠道标记。正式包不带文件、默认稳定渠道；测试版包带 beta 文件，
/// 且文件随更新包替换，所以测试版用户升级后仍留在测试渠道。
/// </summary>
public sealed class UpdateChannelReaderTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        "NMTools.UpdateChannelTests",
        Guid.NewGuid().ToString("N"));

    public UpdateChannelReaderTests()
    {
        Directory.CreateDirectory(_directory);
    }

    [Fact]
    public void MissingFile_IsStable()
    {
        Assert.Equal(UpdateChannel.Stable, UpdateChannelReader.Read(_directory));
    }

    [Fact]
    public void BetaFile_IsBeta()
    {
        File.WriteAllText(
            Path.Combine(_directory, UpdateChannelReader.FileName),
            "beta\n");

        Assert.Equal(UpdateChannel.Beta, UpdateChannelReader.Read(_directory));
    }

    [Theory]
    [InlineData("")]
    [InlineData("stable")]
    [InlineData("unknown")]
    public void OtherContent_IsStable(string content)
    {
        File.WriteAllText(
            Path.Combine(_directory, UpdateChannelReader.FileName),
            content);

        Assert.Equal(UpdateChannel.Stable, UpdateChannelReader.Read(_directory));
    }

    [Fact]
    public void MissingDirectory_IsStable()
    {
        Assert.Equal(UpdateChannel.Stable, UpdateChannelReader.Read(Path.Combine(_directory, "missing")));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
