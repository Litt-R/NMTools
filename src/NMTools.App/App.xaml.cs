using System.Diagnostics;
using System.IO;
using System.Windows;
using NMTools.App.Infrastructure;
using NMTools.App.Services;
using NMTools.Core;
using NMTools.Core.Updates;

namespace NMTools.App;

public partial class App : System.Windows.Application
{
    private SingleInstanceService? _singleInstanceService;
    private TrayIconService? _trayIconService;
    private MainWindow? _mainWindow;
    private DiagnosticLog? _diagnosticLog;
    private UiStallWatchdog? _uiStallWatchdog;
    private string? _exitReason;
    private int _lastErrorWritten;
    private static readonly TimeSpan ResumePrewarmDedupWindow = TimeSpan.FromSeconds(5);
    private readonly object _resumeGate = new();
    private long _lastResumeHandledTimestamp;

    internal IDiagnosticLog? Logger => _diagnosticLog;

    internal bool IsUiAutomationMode { get; private set; }

    private bool IsUiAutomationSettingsMode { get; set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        base.OnStartup(e);
        IsUiAutomationMode = string.Equals(
                Environment.GetEnvironmentVariable("NMTOOLS_UI_AUTOMATION"),
                "1",
                StringComparison.Ordinal)
            && IsRunningFromUiAutomationDirectory();
        IsUiAutomationSettingsMode = IsUiAutomationMode
            && e.Args.Contains("--ui-test-settings", StringComparer.OrdinalIgnoreCase);

        // UI 自动化测试不能往用户的真实日志目录里写诊断内容。
        // 日志要早于排期更新初始化：升级流程本身也需要留下记录。
        _diagnosticLog = IsUiAutomationMode ? null : DiagnosticLog.CreateForAppDirectory();
        _diagnosticLog?.Info(
            "app.start",
            $"version={typeof(App).Assembly.GetName().Version} session={System.Diagnostics.Process.GetCurrentProcess().SessionId} "
            + $"os={Environment.OSVersion.VersionString} is64BitProcess={Environment.Is64BitProcess}");
        if (_diagnosticLog?.IsDebugEnabled == true)
        {
            _diagnosticLog.Debug("log.level", "debug logging enabled");
        }

        AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        if (!IsUiAutomationMode)
        {
            Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
        }

        if (!IsUiAutomationMode)
        {
            // 必须在单实例检查和热键注册之前处理排期更新：如果本次启动要升级，
            // 我们马上就会退出，没必要先占用互斥体和全局热键。
            if (TryApplyScheduledUpdate())
            {
                _exitReason = "scheduledUpdate";
                Shutdown();
                return;
            }

            _singleInstanceService = SingleInstanceService.TryCreate();
            if (_singleInstanceService is null)
            {
                // 这是用户最常误解为“闪退”的路径：新进程只负责唤醒已有实例。
                // 没有这条 reason，日志会只剩 app.start 紧接着 app.exit，无法判断原因。
                _exitReason = "anotherInstanceRunning";
                Shutdown();
                return;
            }

            AutoStartService.CreateDefault().RefreshPathIfEnabled();
            _singleInstanceService.ShowMainWindowRequested += OnShowMainWindowRequested;
            _trayIconService = new TrayIconService(
                OnRequestShow,
                OnRequestSettings,
                OnRequestOpenLogs,
                OnRequestExportDiagnostics,
                OnRequestExit);
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;

        var appDirectory = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);

        // 走到这里说明本次启动没有被排期更新接管，启动本身是成功的。
        // 清掉可能残留的待办标记：更新若已由更新器完成，这里就是收尾；
        // 若标记还在但暂存目录已被清理，也在此一并清掉，避免下次启动反复尝试。
        PendingUpdateStore.Clear(appDirectory);

        // 如果刚被更新器替换过，现在能启动到这里就证明新版本可用，
        // 可以安全删除旧版本备份与暂存目录了。没有标记时该调用立即返回，无副作用。
        if (!IsUiAutomationMode)
        {
            var outcome = UpdateCleanup.RunIfUpdateCompleted(
                appDirectory,
                message => _diagnosticLog?.Info("update.cleanup", message));
            _diagnosticLog?.Info("update.cleanup.outcome", $"result={outcome}");
        }

        _mainWindow = new MainWindow(_diagnosticLog);
        if (!IsUiAutomationMode)
        {
            _uiStallWatchdog = new UiStallWatchdog(_diagnosticLog);
            _uiStallWatchdog.Resumed += OnWatchdogResumed;
            _uiStallWatchdog.Start();
            _diagnosticLog?.Info("power.process", $"reason=startup {ProcessDiagnostics.Describe()}");
        }

        if (_trayIconService is not null)
        {
            _trayIconService.UpdateToolTip(_mainWindow.CurrentOptions);
            _mainWindow.OptionsChanged += (_, updated) => _trayIconService.UpdateToolTip(updated);
        }

        // UI 自动化使用独立配置目录，并禁用托盘和全局热键，不触碰用户正在运行的实例。
        // 普通启动则在显示主窗口时注册全局热键。
        if (IsUiAutomationSettingsMode)
        {
            _mainWindow.ShowSettings();
            _exitReason = "uiAutomation";
            Shutdown();
            return;
        }

        if (!IsUiAutomationMode && e.Args.Contains(AutoStartService.TrayArgument, StringComparer.OrdinalIgnoreCase))
        {
            // PrepareHidden 只创建窗口句柄（用于注册全局热键），主窗口保持不可见，只驻留托盘。
            _mainWindow.PrepareHidden();
            // 窗口不显示就不会触发 Loaded，所以自动检查必须在这里单独发起；
            // 否则开机自启动的用户永远等不到检查。检查本身异步且失败静默，不会让窗口冒出来。
            _mainWindow.StartStartupUpdateCheckIfEnabled();
            _mainWindow.PrewarmMainWindowOnIdle();
            _mainWindow.PrewarmInputBubbleOnIdle();
            _mainWindow.PrewarmComboPopupOnIdle();
            return;
        }

        _mainWindow.Show();
        _mainWindow.StartStartupUpdateCheckIfEnabled();
        if (!IsUiAutomationMode)
        {
            _mainWindow.PrewarmInputBubbleOnIdle();
            _mainWindow.PrewarmComboPopupOnIdle();
        }
    }

    /// <summary>
    /// 如果上次选择了「下次启动时更新」，在启动早期把控制权交给更新器并返回 true，
    /// 调用方应立刻退出。
    ///
    /// 待办里记录了更新包的解压目录；只要它还在就直接应用。目录已被清理时清掉待办，
    /// 按普通启动继续——宁可这次不升级，也不能让程序无法启动。
    /// </summary>
    private bool TryApplyScheduledUpdate()
    {
        var appDirectory = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);

        // 更新器替换成功后会写下 .update-verify。此时本次启动已经是新版本，
        // 旧版本留下的 .update-pending 必须清掉，否则会再次启动更新器并撞上
        // 已存在的 program.old，报 StaleBackup 后无法正常启动。
        if (UpdateCleanup.HasCompletedUpdateMarker(appDirectory))
        {
            PendingUpdateStore.Clear(appDirectory);
            _diagnosticLog?.Info(
                "update.scheduled.ignoredCompleted",
                "verify marker exists; cleared stale pending marker");
            return false;
        }

        PendingUpdate? pending;
        try
        {
            pending = PendingUpdateStore.Load(appDirectory);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            PendingUpdateStore.Clear(appDirectory);
            return false;
        }

        if (pending is null)
        {
            return false;
        }

        if (!Directory.Exists(pending.ContentDirectory))
        {
            // 暂存目录没了（用户清理过或磁盘被清），排期失效。
            _diagnosticLog?.Warn("update.scheduled.missingStaging", "staged content is gone, clearing marker");
            PendingUpdateStore.Clear(appDirectory);
            return false;
        }

        var installer = new UpdateInstaller(_diagnosticLog);
        var updaterPid = installer.LaunchUpdater(appDirectory, pending.ContentDirectory);
        installer.Dispose();

        if (updaterPid is null)
        {
            _diagnosticLog?.Warn("update.scheduled.updaterStartFailed", "could not start updater");
            PendingUpdateStore.Clear(appDirectory);
            return false;
        }

        _diagnosticLog?.Info("update.scheduled.applying", $"version={pending.Version} pid={updaterPid}");
        return true;
    }

    private static bool IsRunningFromUiAutomationDirectory()
    {
        var directory = new DirectoryInfo(Path.GetFullPath(AppContext.BaseDirectory));
        var runDirectory = directory.Parent;
        var automationDirectory = runDirectory?.Parent;
        var tempRoot = Path.GetFullPath(Path.GetTempPath());

        return directory.Name.Equals("program", StringComparison.OrdinalIgnoreCase)
            && runDirectory is not null
            && automationDirectory is not null
            && automationDirectory.Name.Equals("NMTools.UiAutomation", StringComparison.OrdinalIgnoreCase)
            && Guid.TryParse(runDirectory.Name, out _)
            && automationDirectory.FullName.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        AppDomain.CurrentDomain.UnhandledException -= OnAppDomainUnhandledException;
        TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;
        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        if (_singleInstanceService is not null)
        {
            _singleInstanceService.ShowMainWindowRequested -= OnShowMainWindowRequested;
        }

        if (_uiStallWatchdog is not null)
        {
            _uiStallWatchdog.Resumed -= OnWatchdogResumed;
            _uiStallWatchdog.Dispose();
            _uiStallWatchdog = null;
        }
        _mainWindow?.DisposeResources();
        _trayIconService?.Dispose();
        _singleInstanceService?.Dispose();
        // 退出前把队列里的记录落盘，否则最后几行关键信息会随进程一起消失。
        _diagnosticLog?.Info("app.exit", $"shutdown requested reason={_exitReason ?? "unspecified"}");
        _diagnosticLog?.Dispose();
        _diagnosticLog = null;
        base.OnExit(e);
    }

    private void OnShowMainWindowRequested(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(new Action(() => _mainWindow?.ShowFromTray("secondInstance")));
    }

    private void OnDispatcherUnhandledException(
        object? sender,
        System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
    {
        // 托盘菜单和设置入口不得因 UI 异常直接结束进程；记录最小诊断信息并提示用户。
        ReportUnhandledException(
            "ui.unhandledException",
            "dispatcher unhandled exception",
            e.Exception,
            source: "dispatcher");
        try
        {
            System.Windows.MessageBox.Show(
                $"NMTools 遇到界面错误：{e.Exception.Message}",
                "NMTools - 界面错误",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        catch
        {
            // 异常提示失败也不能让异常处理器再次抛出。
        }

        e.Handled = true;
    }

    private void OnAppDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        try
        {
            var exception = e.ExceptionObject as Exception;
            var typeName = e.ExceptionObject?.GetType().Name ?? "unknown";
            ReportUnhandledException(
                "appdomain.unhandledException",
                $"isTerminating={e.IsTerminating} thread={Environment.CurrentManagedThreadId} type={typeName}",
                exception,
                source: "appDomain",
                rawExceptionObject: e.ExceptionObject);
        }
        catch
        {
            // 进程正在终止，异常处理器本身不得再抛出。
        }
    }

    private void OnPowerModeChanged(object? sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        try
        {
            switch (e.Mode)
            {
                case Microsoft.Win32.PowerModes.Suspend:
                    _diagnosticLog?.Info("power.suspend", "mode=Suspend");
                    break;
                case Microsoft.Win32.PowerModes.Resume:
                    HandleSystemResume("power", watchdogGapMilliseconds: null);
                    break;
                case Microsoft.Win32.PowerModes.StatusChange:
                    _diagnosticLog?.Info("power.statusChange", "mode=StatusChange");
                    break;
            }
        }
        catch (Exception exception)
        {
            try
            {
                _diagnosticLog?.Warn("power.logFailed", $"ex={exception.GetType().Name}");
            }
            catch
            {
            }
        }
    }

    private void OnWatchdogResumed(long gapMilliseconds)
    {
        HandleSystemResume("watchdog", gapMilliseconds);
    }

    /// <summary>
    /// 处理系统从睡眠/休眠恢复。Windows 在不同电源模式下可能只发送 StatusChange 而不发送
    /// PowerModes.Resume；UiStallWatchdog 检测到 UI 心跳长时间中断后也会调用这里，确保两条路径
    /// 中任意一条先到都能触发恢复预热。正常睡眠通常会同时命中两条路径，因此用短时间去重。
    /// </summary>
    private void HandleSystemResume(string source, long? watchdogGapMilliseconds)
    {
        var now = Stopwatch.GetTimestamp();
        lock (_resumeGate)
        {
            if (_lastResumeHandledTimestamp != 0
                && Stopwatch.GetElapsedTime(_lastResumeHandledTimestamp, now) < ResumePrewarmDedupWindow)
            {
                _diagnosticLog?.Info("power.resume.ignored", $"source={source} reason=recentResume");
                return;
            }

            _lastResumeHandledTimestamp = now;
        }

        var gapSuffix = watchdogGapMilliseconds is { } gap ? $" gapMs={gap}" : string.Empty;
        _diagnosticLog?.Info("power.resume", $"mode=Resume source={source}{gapSuffix}");
        _diagnosticLog?.Info("power.process", $"reason=resume source={source} {ProcessDiagnostics.Describe()}");
        var mainWindow = _mainWindow;
        if (mainWindow is not null)
        {
            mainWindow.Dispatcher.BeginInvoke(
                System.Windows.Threading.DispatcherPriority.ApplicationIdle,
                new Action(() => mainWindow.PrewarmAfterResume()));
        }
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        try
        {
            ReportUnhandledException(
                "task.unobservedException",
                $"thread={Environment.CurrentManagedThreadId} type={e.Exception.GetType().Name}",
                e.Exception,
                source: "unobservedTask");
        }
        catch
        {
            // 记录失败不能升级成新的异常。
        }
        finally
        {
            try
            {
                // 已记录即视为已观察，避免同一异常被反复上报。
                e.SetObserved();
            }
            catch
            {
            }
        }
    }

    private void ReportUnhandledException(
        string eventName,
        string message,
        Exception? exception,
        string source,
        object? rawExceptionObject = null)
    {
        try
        {
            _diagnosticLog?.Error(eventName, message, exception);
        }
        catch
        {
        }

        // last-error.txt 只保留本进程第一条未处理异常，避免重复异常反复覆盖和刷盘。
        try
        {
            if (Interlocked.Exchange(ref _lastErrorWritten, 1) == 0)
            {
                var dataDirectory = Path.Combine(AppContext.BaseDirectory, "data");
                LastErrorReport.TryWrite(dataDirectory, source, exception, rawExceptionObject);
            }
        }
        catch
        {
        }
    }

    private void OnRequestShow()
    {
        if (_mainWindow is null)
        {
            return;
        }

        _mainWindow.ShowFromTray("tray");
    }

    private void OnRequestSettings()
    {
        _mainWindow?.ShowSettings();
    }

    /// <summary>
    /// 打开日志目录供用户直接取走日志文件反馈问题。目录不存在时先创建，
    /// 创建失败则提示具体路径，避免"点了没反应"式的静默失败。
    /// </summary>
    private void OnRequestOpenLogs()
    {
        var directory = DiagnosticLog.ResolveLogDirectory();
        try
        {
            Directory.CreateDirectory(directory);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = directory,
                UseShellExecute = true,
            });
            _diagnosticLog?.Info("logs.opened", "user opened the log directory");
        }
        catch (Exception exception)
        {
            _diagnosticLog?.Error("logs.openFailed", $"directory={directory}", exception);
            System.Windows.MessageBox.Show(
                $"无法打开日志文件夹：{directory}\n{exception.Message}",
                "NMTools - 打开日志失败",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void OnRequestExportDiagnostics()
    {
        try
        {
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "导出诊断信息",
                Filter = "ZIP 压缩包 (*.zip)|*.zip",
                DefaultExt = ".zip",
                AddExtension = true,
                OverwritePrompt = true,
                FileName = $"NMTools-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.zip",
            };
            if (dialog.ShowDialog() != true)
            {
                _diagnosticLog?.Info("diagnostics.export.canceled", "user canceled export");
                return;
            }

            var options = _mainWindow?.CurrentOptions
                ?? new InputBridgeOptions { UpdateChannel = UpdateChannelReader.Read() };
            var result = DiagnosticPackageBuilder.Build(new DiagnosticPackageRequest(
                DiagnosticLog.ResolveLogDirectory(),
                Path.Combine(AppContext.BaseDirectory, "data"),
                dialog.FileName,
                NMTools.App.MainWindow.AssemblyVersion,
                options));
            _diagnosticLog?.Info(
                "diagnostics.exported",
                $"files={result.Entries.Count} bytes={result.SizeBytes}");
            System.Windows.MessageBox.Show(
                $"诊断信息已导出到：\n{result.OutputPath}\n\n"
                + "压缩包只包含最近的诊断日志和设置摘要，不包含输入正文、剪贴板内容或窗口标题。",
                "NMTools - 导出诊断信息",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception exception)
        {
            _diagnosticLog?.Error(
                "diagnostics.exportFailed",
                $"ex={exception.GetType().Name} hr=0x{exception.HResult:X8}");
            System.Windows.MessageBox.Show(
                $"无法导出诊断信息：{exception.Message}",
                "NMTools - 导出失败",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void OnRequestExit()
    {
        _exitReason = "trayMenu";
        Shutdown();
    }
}
