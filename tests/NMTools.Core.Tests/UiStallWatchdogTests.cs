using System.Windows.Threading;
using NMTools.App.Infrastructure;

namespace NMTools.Core.Tests;

/// <summary>
/// UI 线程心跳检测测试：确认界面被阻塞超过阈值后能在恢复时留下 ui.stall，
/// 空闲状态下不误报。用真实 DispatcherTimer 在独立 STA 线程上运行。
/// </summary>
public sealed class UiStallWatchdogTests
{
    [Fact]
    public void BlockingUiThreadBeyondThreshold_LogsStallWithGap()
    {
        var log = new CapturingLog();

        RunOnSta(dispatcher =>
        {
            using var watchdog = new UiStallWatchdog(
                log,
                TimeSpan.FromMilliseconds(25),
                thresholdMilliseconds: 300);
            watchdog.Start();
            Assert.Contains(log.Entries, e => e.EventName == "ui.watchdog.start");

            var blocker = new DispatcherTimer(DispatcherPriority.Normal, dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(40),
            };
            blocker.Tick += (_, _) =>
            {
                blocker.Stop();
                Thread.Sleep(500);
            };
            blocker.Start();

            var shutdown = new DispatcherTimer(DispatcherPriority.Normal, dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(750),
            };
            shutdown.Tick += (_, _) =>
            {
                shutdown.Stop();
                dispatcher.InvokeShutdown();
            };
            shutdown.Start();
            Dispatcher.Run();
        });

        var stall = Assert.Single(log.Entries, e => e.EventName == "ui.stall");
        Assert.Equal("WARN", stall.Level);
        var gap = ParseGapMilliseconds(stall.Message);
        Assert.True(gap >= 300, $"Expected ui.stall gapMs >= 300, got: {stall.Message}");
        Assert.Contains("backgroundGapMs=", stall.Message);
        Assert.Contains("gcPauseMs=", stall.Message);
        Assert.Contains("priorityClass=", stall.Message);
    }

    [Fact]
    public void LongUiGap_LogsResumeAndRaisesResumedEvent()
    {
        var log = new CapturingLog();
        var resumedGaps = new List<long>();

        RunOnSta(dispatcher =>
        {
            using var watchdog = new UiStallWatchdog(
                log,
                TimeSpan.FromMilliseconds(25),
                thresholdMilliseconds: 300,
                suspendGapMilliseconds: 300);
            watchdog.Resumed += gap => resumedGaps.Add(gap);
            watchdog.Start();

            var blocker = new DispatcherTimer(DispatcherPriority.Normal, dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(40),
            };
            blocker.Tick += (_, _) =>
            {
                blocker.Stop();
                Thread.Sleep(500);
            };
            blocker.Start();

            var shutdown = new DispatcherTimer(DispatcherPriority.Normal, dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(750),
            };
            shutdown.Tick += (_, _) =>
            {
                shutdown.Stop();
                dispatcher.InvokeShutdown();
            };
            shutdown.Start();
            Dispatcher.Run();
        });

        var resumed = Assert.Single(log.Entries, e => e.EventName == "ui.watchdog.resumed");
        Assert.True(ParseGapMilliseconds(resumed.Message) >= 300);
        Assert.Single(resumedGaps);
        Assert.True(resumedGaps[0] >= 300);
        Assert.DoesNotContain(log.Entries, e => e.EventName == "ui.stall");
    }

    [Fact]
    public void ResponsiveUiThread_DoesNotLogStall()
    {
        var log = new CapturingLog();

        RunOnSta(dispatcher =>
        {
            using var watchdog = new UiStallWatchdog(
                log,
                TimeSpan.FromMilliseconds(25),
                thresholdMilliseconds: 300);
            watchdog.Start();

            var shutdown = new DispatcherTimer(DispatcherPriority.Normal, dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(320),
            };
            shutdown.Tick += (_, _) =>
            {
                shutdown.Stop();
                dispatcher.InvokeShutdown();
            };
            shutdown.Start();
            Dispatcher.Run();
        });

        Assert.DoesNotContain(log.Entries, e => e.EventName == "ui.stall");
    }

    private static long ParseGapMilliseconds(string message)
    {
        const string prefix = "gapMs=";
        var start = message.IndexOf(prefix, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Missing gapMs in message: {message}");
        var valueStart = start + prefix.Length;
        var valueEnd = valueStart;
        while (valueEnd < message.Length && char.IsDigit(message[valueEnd]))
        {
            valueEnd++;
        }

        return long.Parse(message[valueStart..valueEnd]);
    }

    private static void RunOnSta(Action<Dispatcher> action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action(Dispatcher.CurrentDispatcher);
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)), "STA test thread did not finish.");

        if (failure is not null)
        {
            throw new Xunit.Sdk.XunitException($"STA 线程中的测试失败：{failure}");
        }
    }

    private sealed class CapturingLog : IDiagnosticLog
    {
        public List<(string Level, string EventName, string Message)> Entries { get; } = [];

        public bool IsEnabled => true;

        public void Info(string eventName, string message) => Entries.Add(("INFO", eventName, message));

        public void Warn(string eventName, string message) => Entries.Add(("WARN", eventName, message));

        public void Error(string eventName, string message, Exception? exception = null) =>
            Entries.Add(("ERROR", eventName, message));

        public void Timing(string eventName, long elapsedMilliseconds) =>
            Entries.Add(("INFO", eventName, $"elapsedMs={elapsedMilliseconds}"));

        public void Flush()
        {
        }
    }
}
