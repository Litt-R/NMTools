using System.IO.Compression;
using System.Text.Json;
using NMTools.App.Infrastructure;
using NMTools.App.Services;
using NMTools.Core;
using NMTools.Core.Updates;

namespace NMTools.Core.Tests;

public sealed class DiagnosticPackageBuilderTests : IDisposable
{
    private readonly string _root;

    public DiagnosticPackageBuilderTests()
    {
        _root = Path.Combine(
            Path.GetTempPath(),
            "NMTools_DiagPackageTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
            // 测试目录清理失败不影响结论。
        }
    }

    [Fact]
    public void Build_IncludesRecentLogsUpdaterLogLastErrorAndWhitelistedSummary()
    {
        var now = new DateTimeOffset(2026, 12, 18, 15, 0, 0, TimeSpan.FromHours(8));
        var logs = Path.Combine(_root, "logs");
        var data = Path.Combine(_root, "data");
        Directory.CreateDirectory(logs);
        Directory.CreateDirectory(data);

        var today = DateOnly.FromDateTime(now.DateTime);
        var todayLog = Path.Combine(logs, $"NMTools-{today:yyyyMMdd}.log");
        var yesterdayLog = Path.Combine(logs, $"NMTools-{today.AddDays(-1):yyyyMMdd}.log");
        var recentLog = Path.Combine(logs, $"NMTools-{today.AddDays(-2):yyyyMMdd}.log");
        var oldLog = Path.Combine(logs, $"NMTools-{today.AddDays(-5):yyyyMMdd}.log");
        var updaterLog = Path.Combine(logs, PortableLayout.UpdaterLogFileName);
        var logContent = "[INFO] test.event | ok";
        File.WriteAllText(todayLog, logContent);
        File.WriteAllText(yesterdayLog, logContent);
        File.WriteAllText(recentLog, logContent);
        File.WriteAllText(oldLog, "old");
        File.WriteAllText(updaterLog, "updater log");

        File.WriteAllText(
            Path.Combine(data, LastErrorReport.FileName),
            "source=unobservedTask\ntype=InvalidOperationException\nboom");
        // 这些用户数据文件不应被打进诊断包。
        const string secretSentinel = "SECRET-DRAFT-SHOULD-NOT-BE-IN-PACKAGE";
        File.WriteAllText(Path.Combine(data, "input-bridge-settings.json"), secretSentinel);
        File.WriteAllText(Path.Combine(data, "draft.txt"), secretSentinel);
        File.WriteAllText(Path.Combine(logs, "notes.txt"), secretSentinel);

        var options = new InputBridgeOptions
        {
            UpdateChannel = UpdateChannel.Beta,
            PostActivationClipboardSettleDelay = TimeSpan.FromMilliseconds(850),
            MaxInputLength = 12345,
        };
        var output = Path.Combine(_root, "export", "diagnostics.zip");

        var result = DiagnosticPackageBuilder.Build(new DiagnosticPackageRequest(
            logs,
            data,
            output,
            new Version(0, 7, 8),
            options,
            now));

        Assert.True(File.Exists(output));
        Assert.True(result.SizeBytes > 0);
        using var archive = ZipFile.OpenRead(output);
        var names = archive.Entries.Select(e => e.FullName).ToArray();
        Assert.Contains($"logs/NMTools-{today:yyyyMMdd}.log", names);
        Assert.Contains($"logs/NMTools-{today.AddDays(-1):yyyyMMdd}.log", names);
        Assert.Contains($"logs/NMTools-{today.AddDays(-2):yyyyMMdd}.log", names);
        Assert.Contains("logs/NMTools-updater.log", names);
        Assert.Contains("last-error.txt", names);
        Assert.Contains("summary.json", names);
        Assert.DoesNotContain($"logs/NMTools-{today.AddDays(-5):yyyyMMdd}.log", names);
        Assert.DoesNotContain("logs/notes.txt", names);

        string? allText = null;
        foreach (var entry in archive.Entries)
        {
            using var reader = new StreamReader(entry.Open());
            var content = reader.ReadToEnd();
            allText = (allText ?? string.Empty) + content;
            Assert.DoesNotContain(secretSentinel, content);
        }

        Assert.NotNull(allText);
        Assert.DoesNotContain(_root, allText);

        var summaryEntry = archive.GetEntry("summary.json");
        Assert.NotNull(summaryEntry);
        using var summaryReader = new StreamReader(summaryEntry!.Open());
        using var document = JsonDocument.Parse(summaryReader.ReadToEnd());
        var root = document.RootElement;
        Assert.Equal("0.7.8", root.GetProperty("appVersion").GetString());
        Assert.Equal("Beta", root.GetProperty("updateChannel").GetString());
        var settings = root.GetProperty("settings");
        Assert.Equal(850, settings.GetProperty("clipboardSettleDelayMs").GetInt32());
        Assert.Equal(12345, settings.GetProperty("maxInputLength").GetInt32());
        Assert.Equal(SettingsSchema.CurrentVersion, settings.GetProperty("schemaVersion").GetInt32());
        Assert.DoesNotContain(secretSentinel, root.ToString());
    }

    [Fact]
    public void Build_MissingLogsDirectory_StillCreatesSummaryOnlyArchive()
    {
        var logs = Path.Combine(_root, "missing-logs");
        var data = Path.Combine(_root, "missing-data");
        var output = Path.Combine(_root, "summary-only.zip");

        var result = DiagnosticPackageBuilder.Build(new DiagnosticPackageRequest(
            logs,
            data,
            output,
            new Version(1, 2, 3),
            new InputBridgeOptions()));

        Assert.Single(result.Entries);
        Assert.Equal(DiagnosticPackageBuilder.SummaryEntryName, result.Entries[0]);
        Assert.True(File.Exists(output));
    }

    [Fact]
    public void LastErrorReport_WriteContainsSourceTypeAndMessage()
    {
        var data = Path.Combine(_root, "data-error");
        var exception = new InvalidOperationException("boom");

        Assert.True(LastErrorReport.TryWrite(data, "unobservedTask", exception));

        var content = File.ReadAllText(Path.Combine(data, LastErrorReport.FileName));
        Assert.Contains("source=unobservedTask", content);
        Assert.Contains("type=InvalidOperationException", content);
        Assert.Contains("boom", content);
    }
}
