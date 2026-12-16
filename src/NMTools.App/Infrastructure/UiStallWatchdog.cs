using System.Diagnostics;
using System.Windows.Threading;

namespace NMTools.App.Infrastructure;

/// <summary>
/// 用 UI 线程上的 DispatcherTimer 心跳检测界面卡顿：UI 线程被阻塞时定时器无法按时触发，
/// 恢复后的下一次 tick 会把真实的间隔写进日志，用于区分“窗口没响应”与普通业务事件空白。
/// 只记录间隔毫秒数，不采集任何窗口内容或用户输入。
/// </summary>
public sealed class UiStallWatchdog : IDisposable
{
    private static readonly TimeSpan DefaultInterval = TimeSpan.FromMilliseconds(250);
    private const long DefaultThresholdMilliseconds = 500;
    private const long SuspendGapMilliseconds = 60_000;

    private readonly IDiagnosticLog? _log;
    private readonly DispatcherTimer _timer;
    private readonly long _thresholdMilliseconds;
    private long _lastTickTimestamp;
    private bool _started;
    private bool _disposed;

    public UiStallWatchdog(
        IDiagnosticLog? log,
        TimeSpan? interval = null,
        long thresholdMilliseconds = DefaultThresholdMilliseconds)
    {
        _log = log;
        _thresholdMilliseconds = Math.Max(1, thresholdMilliseconds);
        _timer = new DispatcherTimer(
            DispatcherPriority.Background,
            Dispatcher.CurrentDispatcher)
        {
            Interval = interval ?? DefaultInterval,
        };
        _timer.Tick += OnTick;
    }

    public void Start()
    {
        if (_started || _disposed)
        {
            return;
        }

        _started = true;
        _lastTickTimestamp = Stopwatch.GetTimestamp();
        _timer.Start();
        _log?.Info(
            "ui.watchdog.start",
            $"intervalMs={(int)_timer.Interval.TotalMilliseconds} thresholdMs={_thresholdMilliseconds}");
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _timer.Stop();
        _timer.Tick -= OnTick;
    }

    private void OnTick(object? sender, EventArgs e)
    {
        var now = Stopwatch.GetTimestamp();
        var previous = _lastTickTimestamp;
        _lastTickTimestamp = now;
        if (previous == 0)
        {
            return;
        }

        var gapMilliseconds = (long)Stopwatch.GetElapsedTime(previous, now).TotalMilliseconds;
        if (gapMilliseconds >= SuspendGapMilliseconds)
        {
            // 系统休眠/锁屏恢复后 Stopwatch 会跨过很长时间，不能当作界面卡顿。
            _log?.Info("ui.watchdog.resumed", $"gapMs={gapMilliseconds}");
            return;
        }

        if (gapMilliseconds >= _thresholdMilliseconds)
        {
            _log?.Warn(
                "ui.stall",
                $"gapMs={gapMilliseconds} thresholdMs={_thresholdMilliseconds}");
        }
    }
}
