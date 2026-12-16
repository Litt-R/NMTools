using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using NMTools.App.Services;

namespace NMTools.Core.Tests;

/// <summary>
/// 真实系统剪贴板竞争实验（默认跳过）。设置 NMTOOLS_RUN_CLIPBOARD_INTEGRATION=1 后运行：
/// 在后台线程用 OpenClipboard 占用剪贴板，验证占用期间 WpfClipboardService 的重试预算和失败提示。
/// 注意：恢复用例会覆盖当前系统剪贴板内容，请只在方便时运行。
/// </summary>
public sealed class ClipboardContentionIntegrationTests
{
    private const int ClipboardCantOpen = unchecked((int)0x800401D0);

    private static bool Enabled =>
        string.Equals(
            Environment.GetEnvironmentVariable("NMTOOLS_RUN_CLIPBOARD_INTEGRATION"),
            "1",
            StringComparison.Ordinal);

    [Fact]
    public Task ClipboardHeldOpenBeyondRetryBudget_FailsWithBusyErrorAndDoesNotLeakText()
    {
        if (!Enabled)
        {
            return Task.CompletedTask;
        }

        const string marker = "NMTools clipboard contention probe - must not appear in logs";
        var log = new CapturingLog();
        using var holder = ClipboardHolder.Start(TimeSpan.FromSeconds(20));
        Assert.True(holder.OpenedSuccessfully, "无法用 OpenClipboard 占用剪贴板。");

        Exception? thrown = null;
        var stopwatch = Stopwatch.StartNew();
        RunOnSta(async () =>
        {
            try
            {
                await new WpfClipboardService(log).SetTextAsync(marker);
            }
            catch (Exception exception)
            {
                thrown = exception;
            }
        });
        stopwatch.Stop();

        Assert.IsType<InvalidOperationException>(thrown);
        Assert.Contains($"HRESULT=0x{ClipboardCantOpen:X8}", thrown!.Message);
        Assert.Contains($"本次文字长度 {marker.Length} 字", thrown.Message);
        Assert.DoesNotContain(marker, thrown.Message);
        Assert.InRange(stopwatch.ElapsedMilliseconds, 2500, 9000);
        Assert.Equal(4, log.Entries.Count(e => e.Event == "clipboard.write.failed"));
        var exhausted = log.Entries.Single(e => e.Event == "clipboard.write.exhausted");
        Assert.Contains("attempts=4", exhausted.Message);
        Assert.All(log.Entries, entry => Assert.DoesNotContain(marker, entry.Message));
        return Task.CompletedTask;
    }

    [Fact]
    public async Task ClipboardHeldBriefly_RetriesAndSucceedsAfterRelease()
    {
        if (!Enabled)
        {
            return;
        }

        var marker = "NMTools clipboard contention recovery " + Guid.NewGuid().ToString("N");
        var log = new CapturingLog();
        // 占用 1500ms：第一次尝试（内部约 1 秒）应失败，外部退避后第二次尝试在释放后恢复。
        using var holder = ClipboardHolder.Start(TimeSpan.FromMilliseconds(1500));
        Assert.True(holder.OpenedSuccessfully, "无法用 OpenClipboard 占用剪贴板。");

        await RunOnStaAsync(() => new WpfClipboardService(log).SetTextAsync(marker));

        Assert.Contains(log.Entries, entry => entry.Event == "clipboard.write.failed");
        Assert.Contains(log.Entries, entry => entry.Event == "clipboard.write.retrySucceeded");
        Assert.DoesNotContain(log.Entries, entry => entry.Event == "clipboard.write.exhausted");
        Assert.True(await new WpfClipboardService(log).MatchesTextAsync(marker));
    }

    private static void RunOnSta(Func<Task> action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            async void Start()
            {
                try
                {
                    await action();
                }
                catch (Exception exception)
                {
                    failure = exception;
                }
                finally
                {
                    dispatcher.InvokeShutdown();
                }
            }

            dispatcher.BeginInvoke(new Action(Start));
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(20)), "STA 剪贴板测试线程超时。");
        if (failure is not null)
        {
            throw new Xunit.Sdk.XunitException($"STA 剪贴板测试失败：{failure}");
        }
    }

    private static Task RunOnStaAsync(Func<Task> action)
    {
        RunOnSta(action);
        return Task.CompletedTask;
    }

    private sealed class ClipboardHolder : IDisposable
    {
        private readonly ManualResetEventSlim _opened = new(false);
        private readonly ManualResetEventSlim _release = new(false);
        private readonly Thread _thread;

        private ClipboardHolder()
        {
            _thread = new Thread(() =>
            {
                if (!OpenClipboard(IntPtr.Zero))
                {
                    OpenedSuccessfully = false;
                    _opened.Set();
                    return;
                }

                OpenedSuccessfully = true;
                _opened.Set();
                try
                {
                    _release.Wait(TimeSpan.FromSeconds(15));
                }
                finally
                {
                    CloseClipboard();
                }
            })
            {
                IsBackground = true,
                Name = "NMTools.ClipboardContentionHolder",
            };
            _thread.Start();
        }

        public bool OpenedSuccessfully { get; private set; }

        public static ClipboardHolder Start(TimeSpan holdDuration)
        {
            var holder = new ClipboardHolder();
            holder._opened.Wait(TimeSpan.FromSeconds(3));
            if (holder.OpenedSuccessfully)
            {
                Task.Run(async () =>
                {
                    await Task.Delay(holdDuration);
                    holder._release.Set();
                });
            }

            return holder;
        }

        public void Dispose()
        {
            _release.Set();
            _thread.Join(TimeSpan.FromSeconds(3));
            _release.Dispose();
            _opened.Dispose();
        }

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool OpenClipboard(IntPtr newOwner);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseClipboard();
    }

    private sealed class CapturingLog : IDiagnosticLog
    {
        public List<(string Level, string Event, string Message)> Entries { get; } = [];

        public bool IsEnabled => true;

        public void Info(string eventName, string message) => Entries.Add(("INFO", eventName, message));

        public void Warn(string eventName, string message) => Entries.Add(("WARN", eventName, message));

        public void Error(string eventName, string message, Exception? exception = null) =>
            Entries.Add(("ERROR", eventName, message));

        public void Timing(string eventName, long elapsedMilliseconds)
        {
        }

        public void Flush()
        {
        }
    }
}
