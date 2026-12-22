using System.Diagnostics;
using System.Windows.Threading;

namespace NMTools.App.Infrastructure;

/// <summary>
/// 用 UI 线程上的 DispatcherTimer 心跳检测界面卡顿：UI 线程被阻塞时定时器无法按时触发，
/// 恢复后的下一次 tick 会把真实的间隔写进日志，用于区分“窗口没响应”与普通业务事件空白。
/// 另有一个独立后台线程心跳：用来区分“仅 UI 线程阻塞”和“整个进程被挂起/调度饥饿”。
/// 只记录间隔毫秒数、GC 暂停和处理时间，不采集任何窗口内容或用户输入。
/// </summary>
public sealed class UiStallWatchdog : IDisposable
{
    private static readonly TimeSpan DefaultInterval = TimeSpan.FromMilliseconds(250);
    private const long DefaultThresholdMilliseconds = 500;
    private const long SuspendGapMilliseconds = 60_000;

    private readonly IDiagnosticLog? _log;
    private readonly DispatcherTimer _timer;
    private readonly TimeSpan _interval;
    private readonly long _thresholdMilliseconds;
    private readonly long _suspendGapMilliseconds;
    private readonly ManualResetEventSlim _stopSignal = new(false);
    private long _lastTickTimestamp;
    private long _lastBackgroundTickTimestamp;
    private long _lastGcPauseTicks;
    private Thread? _backgroundThread;
    private bool _started;
    private volatile bool _disposed;

    /// <summary>
    /// UI 线程心跳跨过长时间间隔（通常是系统睡眠/休眠恢复）时触发，参数为实际间隔毫秒数。
    /// 该事件在 UI 线程上触发，调用方可以直接调度恢复后的预热逻辑。
    /// </summary>
    public event Action<long>? Resumed;

    public UiStallWatchdog(
        IDiagnosticLog? log,
        TimeSpan? interval = null,
        long thresholdMilliseconds = DefaultThresholdMilliseconds,
        long suspendGapMilliseconds = SuspendGapMilliseconds)
    {
        _log = log;
        _interval = interval ?? DefaultInterval;
        _thresholdMilliseconds = Math.Max(1, thresholdMilliseconds);
        _suspendGapMilliseconds = Math.Max(1, suspendGapMilliseconds);
        _timer = new DispatcherTimer(
            DispatcherPriority.Background,
            Dispatcher.CurrentDispatcher)
        {
            Interval = _interval,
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
        _lastBackgroundTickTimestamp = _lastTickTimestamp;
        _lastGcPauseTicks = GC.GetTotalPauseDuration().Ticks;
        _timer.Start();
        _backgroundThread = new Thread(BackgroundLoop)
        {
            IsBackground = true,
            Name = "NMTools.Watchdog",
        };
        _backgroundThread.Start();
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
        _stopSignal.Set();
        try
        {
            _backgroundThread?.Join(TimeSpan.FromSeconds(1));
        }
        catch
        {
            // 后台诊断线程退出失败不应阻止进程退出。
        }

        _stopSignal.Dispose();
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
        var gcPauseMilliseconds = ConsumeGcPauseMilliseconds();
        if (gapMilliseconds >= _suspendGapMilliseconds)
        {
            // 系统休眠/锁屏恢复后 Stopwatch 会跨过很长时间，不能当作界面卡顿。
            _log?.Info("ui.watchdog.resumed", $"gapMs={gapMilliseconds}");
            NotifyResumed(gapMilliseconds);
            return;
        }

        if (gapMilliseconds >= _thresholdMilliseconds)
        {
            var lastBackgroundTick = Volatile.Read(ref _lastBackgroundTickTimestamp);
            var backgroundGapMilliseconds = lastBackgroundTick == 0
                ? -1
                : (long)Stopwatch.GetElapsedTime(lastBackgroundTick, now).TotalMilliseconds;
            _log?.Warn(
                "ui.stall",
                $"gapMs={gapMilliseconds} thresholdMs={_thresholdMilliseconds} "
                + $"backgroundGapMs={backgroundGapMilliseconds} gcPauseMs={gcPauseMilliseconds} "
                + ProcessDiagnostics.Describe());
        }
    }

    private void BackgroundLoop()
    {
        while (!_disposed)
        {
            try
            {
                if (_stopSignal.Wait(_interval))
                {
                    return;
                }
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            var now = Stopwatch.GetTimestamp();
            var previous = Interlocked.Exchange(ref _lastBackgroundTickTimestamp, now);
            if (previous == 0)
            {
                continue;
            }

            var gapMilliseconds = (long)Stopwatch.GetElapsedTime(previous, now).TotalMilliseconds;
            if (gapMilliseconds >= _suspendGapMilliseconds)
            {
                _log?.Info("ui.watchdog.backgroundResumed", $"gapMs={gapMilliseconds}");
                continue;
            }

            if (gapMilliseconds >= _thresholdMilliseconds)
            {
                var gcPauseMilliseconds = ConsumeGcPauseMilliseconds();
                _log?.Warn(
                    "ui.watchdog.backgroundGap",
                    $"gapMs={gapMilliseconds} thresholdMs={_thresholdMilliseconds} "
                    + $"gcPauseMs={gcPauseMilliseconds} {ProcessDiagnostics.Describe()}");
            }
        }
    }

    private long ConsumeGcPauseMilliseconds()
    {
        var currentTicks = GC.GetTotalPauseDuration().Ticks;
        var previousTicks = Interlocked.Exchange(ref _lastGcPauseTicks, currentTicks);
        var deltaTicks = currentTicks - previousTicks;
        return deltaTicks <= 0
            ? 0
            : (long)TimeSpan.FromTicks(deltaTicks).TotalMilliseconds;
    }

    private void NotifyResumed(long gapMilliseconds)
    {
        var handler = Resumed;
        if (handler is null)
        {
            return;
        }

        try
        {
            handler(gapMilliseconds);
        }
        catch (Exception exception)
        {
            _log?.Warn("ui.watchdog.resumeHandlerFailed", $"error={exception.GetType().Name}");
        }
    }
}
