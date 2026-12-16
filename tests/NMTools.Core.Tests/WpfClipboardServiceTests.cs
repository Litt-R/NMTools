using System.Runtime.InteropServices;
using NMTools.App.Services;

namespace NMTools.Core.Tests;

/// <summary>
/// 剪贴板被其他程序占用（CLIPBRD_E_CANT_OPEN）时的重试、失败提示与隐私边界测试。
/// 使用注入的写入/读取/序列号来源模拟占用，不触碰真实系统剪贴板。
/// </summary>
public sealed class WpfClipboardServiceTests
{
    private const int ClipboardCantOpen = unchecked((int)0x800401D0);

    [Fact]
    public async Task SetTextAsync_TransientLock_RetriesAndLogsRecovery()
    {
        var log = new FakeLog();
        var attempts = 0;
        var service = new WpfClipboardService(
            log,
            setText: _ =>
            {
                attempts++;
                if (attempts < 3)
                {
                    throw new COMException("clipboard busy", ClipboardCantOpen);
                }
            },
            getText: () => "new text",
            sequenceNumber: () => (uint)attempts);

        await service.SetTextAsync("new text");

        Assert.Equal(3, attempts);
        var failures = log.Entries.Where(e => e.Event == "clipboard.write.failed").ToArray();
        Assert.Equal(2, failures.Length);
        Assert.All(failures, entry =>
        {
            Assert.Equal("WARN", entry.Level);
            Assert.Contains("hr=0x800401D0", entry.Message);
            Assert.Contains("textLength=8", entry.Message);
        });
        Assert.Contains("attempt=1/4", failures[0].Message);
        Assert.Contains("attempt=2/4", failures[1].Message);
        var recovered = log.Single("clipboard.write.retrySucceeded");
        Assert.Contains("attempt=3/4", recovered);
        Assert.Contains("waitedMs=150", recovered);
    }

    [Fact]
    public async Task SetTextAsync_SustainedLock_ThrowsAfterBudgetWithoutLeakingText()
    {
        var log = new FakeLog();
        var attempts = 0;
        const string secret = "SECRET-PAYLOAD-12345";
        var service = new WpfClipboardService(
            log,
            setText: _ =>
            {
                attempts++;
                throw new COMException("clipboard busy", ClipboardCantOpen);
            },
            getText: () => null,
            sequenceNumber: () => 1);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.SetTextAsync(secret));

        Assert.Equal(ClipboardWriteRetrySchedule.MaxAttempts, attempts);
        Assert.Equal(
            ClipboardWriteRetrySchedule.MaxAttempts,
            log.Entries.Count(e => e.Event == "clipboard.write.failed"));
        var exhausted = log.Entries.Single(e => e.Event == "clipboard.write.exhausted");
        Assert.Equal("ERROR", exhausted.Level);
        Assert.Contains("attempts=4", exhausted.Message);
        Assert.Contains("HRESULT=0x800401D0", exception.Message);
        Assert.Contains($"本次文字长度 {secret.Length} 字", exception.Message);
        Assert.DoesNotContain(secret, exception.Message);
        Assert.All(log.Entries, entry =>
        {
            Assert.DoesNotContain(secret, entry.Message);
            Assert.DoesNotContain(secret, entry.Exception?.Message ?? string.Empty);
        });
    }

    [Fact]
    public async Task MatchesTextAsync_Mismatch_LogsOnlyLengths()
    {
        var log = new FakeLog();
        const string expected = "SECRET-NEW-TEXT";
        const string actual = "old";
        var service = new WpfClipboardService(
            log,
            setText: _ => { },
            getText: () => actual);

        var matches = await service.MatchesTextAsync(expected);

        Assert.False(matches);
        var mismatch = log.Single("clipboard.verify.mismatch");
        Assert.Contains($"expectedLength={expected.Length}", mismatch);
        Assert.Contains($"actualLength={actual.Length}", mismatch);
        Assert.DoesNotContain(expected, mismatch);
        Assert.DoesNotContain(actual, mismatch);
    }

    [Fact]
    public async Task MatchesTextAsync_LockedClipboard_ReturnsFalseAndLogsHResult()
    {
        var log = new FakeLog();
        var service = new WpfClipboardService(
            log,
            setText: _ => { },
            getText: () => throw new COMException("clipboard busy", ClipboardCantOpen));

        var matches = await service.MatchesTextAsync("new text");

        Assert.False(matches);
        var failure = log.Single("clipboard.verify.failed");
        Assert.Contains("hr=0x800401D0", failure);
        Assert.Contains("type=COMException", failure);
        Assert.DoesNotContain("new text", failure);
    }

    private sealed class FakeLog : IDiagnosticLog
    {
        public List<(string Level, string Event, string Message, Exception? Exception)> Entries { get; } = [];

        public bool IsEnabled => true;

        public void Info(string eventName, string message) =>
            Entries.Add(("INFO", eventName, message, null));

        public void Warn(string eventName, string message) =>
            Entries.Add(("WARN", eventName, message, null));

        public void Error(string eventName, string message, Exception? exception = null) =>
            Entries.Add(("ERROR", eventName, message, exception));

        public void Timing(string eventName, long elapsedMilliseconds)
        {
        }

        public void Flush()
        {
        }

        public string Single(string eventName) => Entries.Single(e => e.Event == eventName).Message;
    }
}
