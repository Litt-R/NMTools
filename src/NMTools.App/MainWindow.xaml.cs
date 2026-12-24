using System.Diagnostics;
using System.Windows;
using System.Windows.Interop;
using NMTools.App.Infrastructure;
using NMTools.App.Interop;
using NMTools.App.Services;
using NMTools.App.Views;
using NMTools.Core;

namespace NMTools.App;

public partial class MainWindow : Window
{
    private InputBridgeOptions _options;
    private readonly IDiagnosticLog? _log;
    private readonly AppSettingsStore _appSettingsStore = new();
    private readonly NoMachineWindowService _targetWindowService = new();
    private readonly WpfClipboardService _clipboardService;
    private readonly SendInputTextInjectionService _textInjectionService;
    private readonly WindowSettingsStore _windowSettingsStore = new();
    private readonly UpdateService _updateService;
    private GlobalHotkeyService? _hotkeyService;
    private InputWindow? _activeInputWindow;
    private TargetWindow? _lastSubmittedTarget;
    private string? _lastSubmittedText;
    private PasteShortcutAction? _lastSubmittedPasteAction;
    private string? _unsentDraftText;
    private IReadOnlyList<InputImageDraft> _unsentDraftImages = [];
    private int _inputFlowActive;
    private int _retryQueued;
    private int _retryAttempt;
    private long _lastRetryTimestamp;
    private bool _settingsOpen;
    private bool _allowClose;
    private bool _resourcesDisposed;
    private long _lastSubmitTimestamp;
    private int _showSequence;
    private bool _mainWindowPrewarmStarted;
    private bool _bubblePrewarmStarted;
    private bool _comboPrewarmStarted;
    private readonly object _windowSettingsSaveLock = new();
    private Task _pendingWindowSettingsSave = Task.CompletedTask;

    public event EventHandler<InputBridgeOptions>? OptionsChanged;

    public InputBridgeOptions CurrentOptions => _options;

    /// <summary>
    /// 当前程序集版本。主窗口徽标、设置窗口和更新检查都从这里取，保证三处显示一致。
    /// </summary>
    public static Version AssemblyVersion => typeof(MainWindow).Assembly.GetName().Version ?? new Version(0, 0, 0, 0);

    public MainWindow(IDiagnosticLog? log = null)
    {
        _log = log;
        _options = _appSettingsStore.Load()
            ?? new InputBridgeOptions { UpdateChannel = UpdateChannelReader.Read() };
        _clipboardService = new WpfClipboardService(_log);
        _textInjectionService = new SendInputTextInjectionService(_targetWindowService, _log);
        _updateService = new UpdateService(
            AssemblyVersion,
            () => this,
            _log,
            appDirectory: AppContext.BaseDirectory,
            channelAccessor: () => _options.UpdateChannel);
        _updateService.UpdateReadyToApply += OnUpdateReadyToApply;
        InitializeComponent();
        VersionText.Text = VersionLabel.Format(AssemblyVersion);
        ApplyInitialPlacement();
        UpdateShortcutDescription();
        SourceInitialized += OnSourceInitialized;
        Closing += OnClosing;
        Loaded += OnLoaded;
    }

    public void ShowFromTray(string trigger = "tray")
    {
        var showSequence = Interlocked.Increment(ref _showSequence);
        var showStopwatch = Stopwatch.StartNew();
        var stepStopwatch = Stopwatch.StartNew();
        _log?.Info(
            "ui.window.show.start",
            $"seq={showSequence} trigger={trigger} visible={IsVisible} state={WindowState} {ProcessDiagnostics.Describe()}");

        void LogStep(string step)
        {
            _log?.Info(
                "ui.window.showStep",
                $"seq={showSequence} step={step} elapsedMs={stepStopwatch.ElapsedMilliseconds}");
            stepStopwatch.Restart();
        }

        ShowInTaskbar = true;
        ShowActivated = true;
        LogStep("configure");

        if (!IsVisible)
        {
            // 仅 EnsureHandle 创建过句柄的窗口必须经由 Show() 才能被 Activate。
            Show();
        }

        LogStep("show");

        var wasMinimized = WindowState == WindowState.Minimized;
        if (wasMinimized)
        {
            WindowState = WindowState.Normal;
        }

        var handle = new WindowInteropHelper(this).Handle;
        if (handle != IntPtr.Zero)
        {
            if (wasMinimized)
            {
                NativeMethods.ShowWindow(handle, NativeMethods.SwRestore);
            }

            NativeMethods.SetForegroundWindow(handle);
        }

        LogStep("foreground");

        Activate();
        LogStep("activate");

        // 之前点击关闭按钮隐藏窗口时，WPF 可能没收到 MouseLeave，重新显示后
        // 关闭按钮会一直保留红色悬停外观；同时清理可能残留的鼠标捕获。
        ResetStalePointerState();
        LogStep("pointer");

        _log?.Info(
            "ui.window.show.end",
            $"seq={showSequence} elapsedMs={showStopwatch.ElapsedMilliseconds} state={WindowState}");

        // 若显示之后 UI 线程被渲染或其他工作卡住，这条 ApplicationIdle 回调的时间差能直接反映出来。
        Dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.ApplicationIdle,
            new Action(() => _log?.Info(
                "ui.window.idleReached",
                $"seq={showSequence} elapsedMs={showStopwatch.ElapsedMilliseconds}")));
    }

    private static void ResetStalePointerState()
    {
        try
        {
            System.Windows.Input.Mouse.Capture(null);
            System.Windows.Input.Mouse.Synchronize();
        }
        catch
        {
            // 指针状态清理只影响悬停外观，失败不能影响窗口显示。
        }
    }

    public void PrepareHidden()
    {
        // 只创建窗口句柄、不显示窗口，使 SourceInitialized 里的全局热键注册照常执行。
        _ = new WindowInteropHelper(this).EnsureHandle();
    }

    /// <summary>
    /// 托盘启动时只调用 EnsureHandle 不会初始化首次 Show() 的布局/渲染路径；用户第一次双击托盘
    /// 时 Show() 可能阻塞数秒。启动后空闲时在屏幕外以透明、不激活的方式真实 Show 一次再 Hide，
    /// 把这部分一次性耗时提前吸收，并恢复窗口位置和显示属性。
    /// </summary>
    public void PrewarmMainWindowOnIdle()
    {
        if (_mainWindowPrewarmStarted)
        {
            return;
        }

        _mainWindowPrewarmStarted = true;
        Dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.ApplicationIdle,
            new Action(() =>
            {
                if (IsVisible || IsUiAutomation)
                {
                    return;
                }

                var stopwatch = Stopwatch.StartNew();
                var originalLeft = Left;
                var originalTop = Top;
                var originalOpacity = Opacity;
                var originalShowInTaskbar = ShowInTaskbar;
                var originalShowActivated = ShowActivated;
                var originalStartupLocation = WindowStartupLocation;
                var originalWindowState = WindowState;
                try
                {
                    ShowInTaskbar = false;
                    ShowActivated = false;
                    WindowStartupLocation = WindowStartupLocation.Manual;
                    WindowState = WindowState.Normal;
                    Left = -32000;
                    Top = -32000;
                    // 屏幕外 1% 透明度，肉眼不可见但让 WPF 真正走一遍首帧布局/渲染。
                    Opacity = 0.01;
                    var showStopwatch = Stopwatch.StartNew();
                    Show();
                    var showMilliseconds = showStopwatch.ElapsedMilliseconds;
                    Hide();
                    _log?.Info(
                        "ui.window.prewarm",
                        $"showMs={showMilliseconds} elapsedMs={stopwatch.ElapsedMilliseconds} "
                        + ProcessDiagnostics.Describe());
                }
                catch (Exception exception)
                {
                    try
                    {
                        Hide();
                    }
                    catch
                    {
                        // 预热清理失败不能覆盖真正的异常记录。
                    }

                    _log?.Warn(
                        "ui.window.prewarmFailed",
                        $"error={exception.GetType().Name} hr=0x{exception.HResult:X8}");
                }
                finally
                {
                    WindowState = originalWindowState;
                    Left = originalLeft;
                    Top = originalTop;
                    Opacity = originalOpacity;
                    ShowInTaskbar = originalShowInTaskbar;
                    ShowActivated = originalShowActivated;
                    WindowStartupLocation = originalStartupLocation;
                }
            }));
    }

    /// <summary>
    /// 系统休眠恢复后 WPF/DWM 资源和窗口页面可能需要重新预热；重新执行一次主窗口和输入气泡的
    /// 屏幕外预热，避免恢复后第一次双击托盘或打开气泡时出现数秒 UI 线程阻塞。
    /// </summary>
    public void PrewarmAfterResume()
    {
        _mainWindowPrewarmStarted = false;
        _bubblePrewarmStarted = false;
        _comboPrewarmStarted = false;
        PrewarmMainWindowOnIdle();
        PrewarmInputBubbleOnIdle();
        PrewarmComboPopupOnIdle();
    }

    /// <summary>
    /// 输入气泡第一次构造、创建窗口句柄、布局和首帧渲染都可能耗时数秒；启动后空闲时
    /// 在屏幕外以完全透明、不激活的方式真实显示一次再关闭，让用户第一次按快捷键时
    /// 直接命中已经初始化过的 WPF 资源与窗口/渲染路径。
    /// </summary>
    public void PrewarmInputBubbleOnIdle()
    {
        if (_bubblePrewarmStarted)
        {
            return;
        }

        _bubblePrewarmStarted = true;
        Dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.ApplicationIdle,
            new Action(() =>
            {
                var stopwatch = Stopwatch.StartNew();
                InputWindow? warmup = null;
                try
                {
                    long? renderedMilliseconds = null;
                    var window = new InputWindow(
                        new ScreenPosition(0, 0),
                        _options.PasteBindings,
                        _options.MaxInputLength,
                        initialText: null,
                        _options.EnableVisualEffects,
                        _log,
                        triggerTimestamp: 0,
                        isPrewarm: true)
                    {
                        ShowInTaskbar = false,
                        ShowActivated = false,
                        Topmost = false,
                        WindowStartupLocation = WindowStartupLocation.Manual,
                        Left = -32000,
                        Top = -32000,
                        // 屏幕外 1% 透明度：肉眼不可见，但让 WPF 真正走一遍首帧渲染。
                        Opacity = 0.01,
                    };
                    warmup = window;
                    var constructMilliseconds = stopwatch.ElapsedMilliseconds;
                    window.ContentRendered += (_, _) =>
                        renderedMilliseconds = stopwatch.ElapsedMilliseconds;

                    var showStopwatch = Stopwatch.StartNew();
                    window.Show();
                    var showMilliseconds = showStopwatch.ElapsedMilliseconds;

                    Dispatcher.BeginInvoke(
                        System.Windows.Threading.DispatcherPriority.ApplicationIdle,
                        new Action(() =>
                        {
                            try
                            {
                                window.Close();
                            }
                            catch
                            {
                                // 预热窗口关闭失败不影响主流程。
                            }

                            _log?.Info(
                                "bridge.bubble.prewarm",
                                $"constructMs={constructMilliseconds} showMs={showMilliseconds} "
                                + $"renderedMs={renderedMilliseconds?.ToString() ?? "none"} "
                                + $"elapsedMs={stopwatch.ElapsedMilliseconds} {ProcessDiagnostics.Describe()}");
                        }));
                }
                catch (Exception exception)
                {
                    try
                    {
                        warmup?.Close();
                    }
                    catch
                    {
                        // 预热清理失败不能覆盖真正的异常记录。
                    }

                    _log?.Warn(
                        "bridge.bubble.prewarmFailed",
                        $"error={exception.GetType().Name} hr=0x{exception.HResult:X8}");
                }
            }));
    }

    /// <summary>
    /// 设置页的下拉框第一次展开时会创建透明 Popup、阴影特效并渲染列表，可能一次性耗时数秒。
    /// 启动/恢复后空闲时在屏幕外创建同款下拉框并展开一次再关闭，把首次初始化提前消化。
    /// </summary>
    public void PrewarmComboPopupOnIdle()
    {
        if (_comboPrewarmStarted)
        {
            return;
        }

        _comboPrewarmStarted = true;
        Dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.ApplicationIdle,
            new Action(() =>
            {
                var stopwatch = Stopwatch.StartNew();
                Window? warmupWindow = null;
                try
                {
                    var combo = new System.Windows.Controls.ComboBox
                    {
                        Width = 160,
                        Height = 32,
                        Style = (Style)FindResource("ModernComboBoxStyle"),
                        ItemsSource = new[] { "稳定版", "抢先体验版" },
                        SelectedIndex = 0,
                    };
                    var window = new Window
                    {
                        ShowInTaskbar = false,
                        ShowActivated = false,
                        WindowStyle = WindowStyle.None,
                        ResizeMode = ResizeMode.NoResize,
                        WindowStartupLocation = WindowStartupLocation.Manual,
                        Left = -32000,
                        Top = -32000,
                        Width = 220,
                        Height = 100,
                        AllowsTransparency = true,
                        Background = System.Windows.Media.Brushes.Transparent,
                        Opacity = 0.01,
                        Content = new System.Windows.Controls.Grid
                        {
                            Children = { combo },
                        },
                    };
                    warmupWindow = window;
                    window.Show();
                    combo.ApplyTemplate();
                    if (combo.Template.FindName("PART_Popup", combo)
                        is System.Windows.Controls.Primitives.Popup { Child: UIElement popupChild })
                    {
                        popupChild.Opacity = 0.01;
                    }

                    var openStopwatch = Stopwatch.StartNew();
                    combo.IsDropDownOpen = true;
                    var openMilliseconds = openStopwatch.ElapsedMilliseconds;
                    Dispatcher.BeginInvoke(
                        System.Windows.Threading.DispatcherPriority.ApplicationIdle,
                        new Action(() =>
                        {
                            try
                            {
                                combo.IsDropDownOpen = false;
                                window.Close();
                            }
                            catch
                            {
                                // 预热窗口关闭失败不影响主流程。
                            }

                            _log?.Info(
                                "ui.combo.prewarm",
                                $"openMs={openMilliseconds} elapsedMs={stopwatch.ElapsedMilliseconds} "
                                + ProcessDiagnostics.Describe());
                        }));
                }
                catch (Exception exception)
                {
                    try
                    {
                        warmupWindow?.Close();
                    }
                    catch
                    {
                        // 预热清理失败不能覆盖真正的异常记录。
                    }

                    _log?.Warn(
                        "ui.combo.prewarmFailed",
                        $"error={exception.GetType().Name} hr=0x{exception.HResult:X8}");
                }
            }));
    }

    public void ShowSettings()
    {
        if (_settingsOpen)
        {
            return;
        }

        _settingsOpen = true;
        // 设置窗口要能录入当前已经注册的组合键。全局热键会截获按键，
        // 如果不注销，用户按“原先的 Ctrl + Alt + Space”只会触发主程序热键，
        // 设置窗口收不到，表现就是“改回默认值不成功”。
        var suspendHotkeys = _hotkeyService is { IsMainHotkeyRegistered: true };
        _log?.Info("hotkey.settings.opened", $"suspendHotkeys={suspendHotkeys}");
        if (suspendHotkeys)
        {
            _hotkeyService!.Unregister();
            _log?.Info("hotkey.settings.suspended", "global hotkeys unregistered while settings is open");
        }

        try
        {
            // UI 自动化模式不注入更新服务：设置窗口里的「检查更新」按钮会被禁用，
            // 测试不会发起真实网络请求，也不会因为 GitHub 速率限制而随机失败。
            var createStopwatch = Stopwatch.StartNew();
            var settingsWindow = new SettingsWindow(
                _options,
                IsUiAutomation ? null : _updateService,
                _log);
            _log?.Info("ui.settings.created", $"elapsedMs={createStopwatch.ElapsedMilliseconds}");
            // 启动时主窗口保持隐藏，隐藏窗口不能作为 WPF 对话框 Owner。
            // 设置入口来自托盘，因此主窗口隐藏时让设置窗口独立显示。
            if (IsVisible)
            {
                settingsWindow.Owner = this;
            }

            settingsWindow.ShowDialog();
            if (settingsWindow.DialogResult != true || settingsWindow.UpdatedOptions is null)
            {
                return;
            }

            ApplyOptions(settingsWindow.UpdatedOptions);
        }
        catch (Exception exception)
        {
            _log?.Error("ui.settings.openFailed", "could not open settings window", exception);
            System.Windows.MessageBox.Show(
                $"无法打开设置窗口：{exception.Message}",
                "NMTools - 设置失败",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        finally
        {
            _settingsOpen = false;
            _log?.Info("hotkey.settings.closed", $"suspendHotkeys={suspendHotkeys}");
            RestoreHotkeysAfterSettings(suspendHotkeys);
        }
    }

    /// <summary>
    /// 设置窗口关闭后恢复热键。保存成功时 <see cref="ApplyOptions"/> 已经注册了新配置，
    /// 这里只在确实没有注册时才恢复当前内存配置，避免重复注册。
    /// </summary>
    private void RestoreHotkeysAfterSettings(bool suspendHotkeys)
    {
        if (!suspendHotkeys || _hotkeyService is null || _hotkeyService.IsMainHotkeyRegistered)
        {
            return;
        }

        try
        {
            var complete = _hotkeyService.Register(_options, "settingsClose");
            if (!complete)
            {
                ShowRetryHotkeyUnavailable(_options);
            }
        }
        catch (InvalidOperationException exception)
        {
            _log?.Error(
                "hotkey.register.failed",
                "stage=settingsClose; global hotkeys could not be restored",
                exception);
            System.Windows.MessageBox.Show(
                $"无法恢复全局快捷键：{exception.Message}\n请在设置中重新选择快捷键。",
                "NMTools - 快捷键注册失败",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    public void DisposeResources()
    {
        if (_resourcesDisposed)
        {
            return;
        }

        _resourcesDisposed = true;
        _allowClose = true;
        WaitForPendingWindowSettingsSave();
        SaveWindowSettings();
        DisposeHotkey();
        _updateService.Dispose();
    }

    protected override void OnClosed(EventArgs e)
    {
        DisposeResources();
        SourceInitialized -= OnSourceInitialized;
        Closing -= OnClosing;
        Loaded -= OnLoaded;
        base.OnClosed(e);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        UpdateShortcutDescription();
    }

    /// <summary>
    /// 用户选择「立即重启更新」：保存状态、释放资源、退出，让更新器替换文件。
    ///
    /// 更新器会等待本进程真正结束才开始改文件，因此这里只需要正常退出，
    /// 不需要自己等待或轮询。
    /// </summary>
    private void OnUpdateReadyToApply(object? sender, int updaterPid)
    {
        _log?.Info("update.apply.exit", $"updaterPid={updaterPid}");
        try
        {
            DisposeResources();
        }
        finally
        {
            // 用 Shutdown 而不是 Close：后者会被 OnClosing 拦截成"隐藏到托盘"。
            System.Windows.Application.Current?.Shutdown();
        }
    }

    /// <summary>
    /// 启动时自动检查更新。由 <see cref="App"/> 在启动流程末尾调用一次，覆盖两条启动路径：
    /// 手动双击（窗口显示）和开机自启动（窗口隐藏、只驻留托盘）。
    ///
    /// 不能挂在 <c>Loaded</c> 上：托盘启动只创建窗口句柄、从不显示窗口，该事件不会触发。
    /// 本方法不改变窗口可见性，也不 await、不阻塞；检查失败完全静默，
    /// 成功且确实有新版本时才会弹窗。
    /// </summary>
    public void StartStartupUpdateCheckIfEnabled()
    {
        if (!_options.CheckUpdatesOnStartup || IsUiAutomation)
        {
            return;
        }

        // 只查一次，不轮询。失败由 UpdateService 内部吞掉，这里不需要额外处理。
        _ = CheckForUpdatesAtStartupAsync();
    }

    private async Task CheckForUpdatesAtStartupAsync()
    {
        try
        {
            // 排到 ApplicationIdle：启动消息（显示窗口、注册热键、托盘图标）先处理完，
            // 网络再慢也不会拖慢启动过程本身。
            await System.Windows.Threading.Dispatcher.Yield(
                System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            await _updateService.CheckAsync(interactive: false);
        }
        catch
        {
            // 自动检查绝不能影响主程序：任何异常都在这里终止，不冒泡到 UI 线程。
        }
    }

    /// <summary>
    /// UI 自动化模式下不发起任何真实网络请求，避免测试依赖网络或被速率限制影响。
    /// </summary>
    private bool IsUiAutomation =>
        (System.Windows.Application.Current as App)?.IsUiAutomationMode == true;

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            HideToTray("windowClosing");
            return;
        }

        SaveWindowSettings();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        if ((System.Windows.Application.Current as App)?.IsUiAutomationMode == true)
        {
            return;
        }

        // EnsureHandle 期间 PresentationSource.FromVisual 尚不可用，改用句柄取 HwndSource。
        var source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)
            ?? throw new InvalidOperationException("无法取得 NMTools 主窗口句柄。");

        _hotkeyService = new GlobalHotkeyService(source, _log);
        _hotkeyService.HotkeyPressed += OnHotkeyPressed;
        _hotkeyService.RetryHotkeyPressed += OnRetryHotkeyPressed;

        var fallback = HotkeyFallbackRegistrar.Register(_hotkeyService, _options, "startup", _log);
        if (!fallback.Success)
        {
            System.Windows.MessageBox.Show(
                "默认快捷键和备用组合都被其他程序占用，无法注册气泡快捷键。\n"
                + "请打开设置更换快捷键。",
                "NMTools - 快捷键注册失败",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        if (fallback.MainChanged || fallback.RetryChanged || fallback.RetryDisabled)
        {
            _options = fallback.Options;
            if (!_appSettingsStore.Save(_options))
            {
                _log?.Warn("settings.save.failed", "auto-adjusted hotkeys were not persisted");
            }

            UpdateShortcutDescription();
            OptionsChanged?.Invoke(this, _options);
            ShowFallbackNotice(fallback);
        }
    }

    private void ShowFallbackNotice(HotkeyFallbackResult result)
    {
        var lines = new List<string>();
        if (result.MainChanged)
        {
            lines.Add($"气泡快捷键已自动改用 {HotkeyFormatter.Format(_options)}。");
        }

        if (result.RetryChanged && !result.RetryDisabled)
        {
            lines.Add($"重试快捷键已自动改用 {HotkeyFormatter.FormatRetry(_options)}。");
        }

        if (result.RetryDisabled)
        {
            lines.Add("重试快捷键被其他程序占用，已暂时停用。");
        }

        if (lines.Count == 0)
        {
            return;
        }

        System.Windows.MessageBox.Show(
            string.Join("\n", lines) + "\n\n可在设置中修改。",
            "NMTools - 快捷键已自动调整",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    /// <summary>
    /// 重试快捷键是可选功能，注册失败不应影响已经生效的主快捷键。
    /// 提示里必须点名具体组合，否则用户会一直去改主快捷键。
    /// </summary>
    private void ShowRetryHotkeyUnavailable(InputBridgeOptions options)
    {
        var retry = HotkeyFormatter.FormatRetry(options);
        System.Windows.MessageBox.Show(
            $"主快捷键已生效，但重试粘贴快捷键 {retry} 被其他程序占用，或与常用快捷键冲突，"
            + "暂时无法使用。\n\n"
            + "请打开设置，点击“重试粘贴全局快捷键”后重新录入一个组合，"
            + "或直接按 Delete 清空它。",
            "NMTools - 重试快捷键不可用",
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
    }

    private void ApplyOptions(InputBridgeOptions updatedOptions)
    {
        if (_hotkeyService is null)
        {
            _options = updatedOptions;
            _appSettingsStore.Save(_options);
            OptionsChanged?.Invoke(this, _options);
            return;
        }

        try
        {
            _hotkeyService.Unregister();
            var retryRegistered = _hotkeyService.Register(updatedOptions, "settings");
            _options = updatedOptions;
            if (!_appSettingsStore.Save(_options))
            {
                _log?.Warn("settings.save.failed", "hotkey settings were not persisted");
                ConfirmDialog.ShowAlert(
                    this,
                    "快捷键已在本次运行中生效，但设置文件无法写入。请检查程序目录下 data 文件夹的写入权限。",
                    "NMTools - 设置未持久化",
                    isWarning: true);
            }

            UpdateShortcutDescription();
            OptionsChanged?.Invoke(this, _options);

            if (!retryRegistered)
            {
                ShowRetryHotkeyUnavailable(_options);
            }
        }
        catch (InvalidOperationException exception)
        {
            try
            {
                _hotkeyService.Register(_options, "rollback");
            }
            catch (InvalidOperationException rollbackException)
            {
                // 原快捷键恢复失败时仍保留内存中的旧配置，并提示用户重新启动应用。
                // 这是真正的“热键全部失效”状态，必须在日志里留下记录。
                _log?.Error(
                    "hotkey.register.rollbackFailed",
                    "the previous hotkey could not be registered again; global hotkeys are inactive",
                    rollbackException);
            }

            ConfirmDialog.ShowAlert(
                this,
                exception.Message,
                "NMTools - 快捷键保存失败",
                isWarning: true);
        }
    }

    private void OnWindowPreviewMouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ChangedButton != System.Windows.Input.MouseButton.Left
            || e.ButtonState != System.Windows.Input.MouseButtonState.Pressed)
        {
            return;
        }

        var button = FindVisualParent<System.Windows.Controls.Primitives.ButtonBase>(e.OriginalSource as DependencyObject);
        if (button is not null)
        {
            if (ReferenceEquals(button, CloseButton))
            {
                // 鼠标按下到 Click 之间如果被渲染或外部 hook 阻塞，这条与 ui.window.hide 的时间差能看出来。
                _log?.Info("ui.window.closePressed", "source=closeButton");
            }

            return;
        }

        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        e.Handled = true;
        NativeMethods.ReleaseCapture();
        NativeMethods.SendMessage(
            handle,
            NativeMethods.WmNcLButtonDown,
            new IntPtr(NativeMethods.HtCaption),
            IntPtr.Zero);
    }

    private void OnCloseButtonClick(object sender, RoutedEventArgs e)
    {
        HideToTray("closeButton");
    }

    private void HideToTray(string reason)
    {
        var stopwatch = Stopwatch.StartNew();
        _log?.Info("ui.window.hide", $"reason={reason}");
        try
        {
            // 在窗口隐藏前主动释放鼠标捕获，避免点击关闭按钮后捕获状态残留在按钮上。
            System.Windows.Input.Mouse.Capture(null);
        }
        catch
        {
            // 释放捕获失败不能阻止窗口隐藏。
        }

        var captureMilliseconds = stopwatch.ElapsedMilliseconds;
        Hide();
        var hideMilliseconds = stopwatch.ElapsedMilliseconds;
        QueueWindowSettingsSave();
        _log?.Info(
            "ui.window.hide.end",
            $"reason={reason} captureMs={captureMilliseconds} hideMs={hideMilliseconds} "
            + $"elapsedMs={stopwatch.ElapsedMilliseconds}");
    }

    private static T? FindVisualParent<T>(DependencyObject? source)
        where T : DependencyObject
    {
        while (source is not null)
        {
            if (source is T result)
            {
                return result;
            }

            if (source is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D)
            {
                source = System.Windows.Media.VisualTreeHelper.GetParent(source);
            }
            else
            {
                source = LogicalTreeHelper.GetParent(source);
            }
        }

        return null;
    }

    private void OnOpenSettingsClick(object sender, RoutedEventArgs e)
    {
        _log?.Info("ui.settings.clicked", $"windowVisible={IsVisible}");
        ShowSettings();
    }

    private void OnMinimizeToTrayClick(object sender, RoutedEventArgs e)
    {
        HideToTray("minimizeButton");
    }

    private void UpdateShortcutDescription()
    {
        RenderKeyCaps(KeyCapContainer, HotkeyFormatter.FormatParts(_options));
        var retryParts = HotkeyFormatter.FormatRetryParts(_options);
        if (retryParts.Count > 0)
        {
            RenderKeyCaps(RetryKeyCapContainer, retryParts);
        }
        else
        {
            RetryKeyCapContainer.Children.Clear();
            RetryKeyCapContainer.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = "未设置（可在设置中配置）",
                FontSize = 12,
                Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(148, 163, 184)),
                VerticalAlignment = VerticalAlignment.Center,
            });
        }

        var delayMs = (int)Math.Round(_options.PostActivationClipboardSettleDelay.TotalMilliseconds);
        SyncDelayBadgeText.Text = $"同步等待 {delayMs} ms";

        var retryHint = _options.HasRetryHotkey
            ? $"若遇 NoMachine 剪贴板同步延迟未粘上，按 {HotkeyFormatter.FormatRetry(_options)} 直接补发一次。"
            : "可在设置中开启重试粘贴快捷键与调整同步等待延迟。";
        ShortcutDescription.Text =
            $"在 NoMachine 远程窗口中点击目标输入框，按下 {HotkeyFormatter.Format(_options)} 唤起输入气泡。\n{retryHint}";
    }

    private void RenderKeyCaps(System.Windows.Controls.Panel container, IReadOnlyList<string> parts)
    {
        container.Children.Clear();
        for (var i = 0; i < parts.Count; i++)
        {
            if (i > 0)
            {
                var plusText = new System.Windows.Controls.TextBlock
                {
                    Text = "+",
                    FontSize = 13,
                    FontWeight = FontWeights.Bold,
                    Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(148, 163, 184)),
                    Margin = new Thickness(4, 0, 4, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                container.Children.Add(plusText);
            }

            var border = new System.Windows.Controls.Border
            {
                Style = (Style)FindResource("KeyCapBorderStyle"),
            };
            var text = new System.Windows.Controls.TextBlock
            {
                Text = parts[i],
                Style = (Style)FindResource("KeyCapTextStyle"),
            };
            border.Child = text;
            container.Children.Add(border);
        }
    }

    private async void OnHotkeyPressed(object? sender, EventArgs e)
    {
        if (_settingsOpen)
        {
            _log?.Info("bridge.hotkey.ignored", "reason=settingsOpen");
            return;
        }

        if (_activeInputWindow is { IsVisible: true } openBubble)
        {
            openBubble.FocusInput();
            return;
        }

        if (Interlocked.CompareExchange(ref _inputFlowActive, 1, 0) != 0)
        {
            // 上一次提交还在激活、重写剪贴板或等待同步，此时再唤起会被直接吞掉，用户看到的就是"快捷键没反应"。
            _log?.Info("bridge.hotkey.ignored", "reason=previousFlowStillRunning");
            return;
        }

        string? failureMessage = null;
        try
        {
            var triggerTimestamp = Stopwatch.GetTimestamp();
            var hotkeyStopwatch = Stopwatch.StartNew();
            var target = _targetWindowService.CaptureForegroundWindow();
            var captureMilliseconds = hotkeyStopwatch.ElapsedMilliseconds;
            if (target is null || !_targetWindowService.IsValidTarget(target, _options))
            {
                // 不记录前台进程名：用户在别的软件里误按快捷键时，那是与本程序无关的信息。
                _log?.Info(
                    "bridge.hotkey.ignored",
                    target is null ? "reason=noForegroundWindow" : "reason=notNoMachine");
                ShowTransientHintToast("当前不在 NoMachine 窗口内");
                return;
            }

            failureMessage = await RunBubbleSubmitFlowAsync(
                target,
                _unsentDraftText,
                triggerTimestamp,
                captureMilliseconds);
        }
        catch (Exception exception)
        {
            failureMessage = $"无法打开输入窗口：{exception.Message}";
        }
        finally
        {
            Volatile.Write(ref _inputFlowActive, 0);
        }

        if (!string.IsNullOrEmpty(failureMessage))
        {
            OnOperationFailed(this, failureMessage);
        }
    }

    /// <summary>
    /// 显示输入气泡并在用户提交后执行完整提交；调用方必须已持有 _inputFlowActive。
    /// </summary>
    private async Task<string?> RunBubbleSubmitFlowAsync(
        TargetWindow target,
        string? initialText,
        long triggerTimestamp = 0,
        long captureMilliseconds = 0)
    {
        string? failureMessage = null;

        // 输入气泡不能以主窗口为 Owner：主窗口可见时，WPF 激活 Owner
        // 会把主窗口一并带到前台。气泡使用独立的 Topmost 窗口即可。
        var createStopwatch = Stopwatch.StartNew();
        var inputWindow = new InputWindow(
            target.BubbleAnchorPosition,
            _options.PasteBindings,
            _options.MaxInputLength,
            initialText,
            _options.EnableVisualEffects,
            _log,
            triggerTimestamp,
            initialImages: _unsentDraftImages)
        {
            ShowActivated = true,
        };
        var totalElapsedMilliseconds = triggerTimestamp == 0
            ? 0
            : (long)Stopwatch.GetElapsedTime(triggerTimestamp).TotalMilliseconds;
        _log?.Info(
            "bridge.bubble.created",
            $"captureMs={captureMilliseconds} constructMs={createStopwatch.ElapsedMilliseconds} "
            + $"elapsedMs={totalElapsedMilliseconds} {ProcessDiagnostics.Describe()}");

        _activeInputWindow = inputWindow;
        bool? result;
        var bubbleStopwatch = Stopwatch.StartNew();
        try
        {
            result = inputWindow.ShowDialog();
        }
        finally
        {
            _activeInputWindow = null;
        }

        // 气泡打开时长和距上一次提交的间隔，用于验证"闲置一段时间后首次提交更容易没粘上"。
        _log?.Info(
            "bridge.bubble.closed",
            $"submitted={result == true} openMs={bubbleStopwatch.ElapsedMilliseconds} "
            + $"sinceLastSubmitMs={DescribeSinceLastSubmit()}");

        if (result != true || string.IsNullOrEmpty(inputWindow.SubmissionText))
        {
            // 用户按 Esc 取消时，输入框文字和仍保留的图片附件暂存于内存，下次唤起气泡自动恢复；
            // 两者都为空时草稿为空。图片草稿只在当前进程内保留，不写磁盘、日志或诊断包。
            _unsentDraftText = string.IsNullOrEmpty(inputWindow.EnteredText)
                ? null
                : inputWindow.EnteredText;
            _unsentDraftImages = inputWindow.RemainingImageDrafts;
            return null;
        }

        _unsentDraftText = null;
        _unsentDraftImages = [];
        var submittedText = inputWindow.SubmissionText;
        var selectedAction = inputWindow.SelectedPasteAction ?? PasteShortcutAction.Enter;
        _lastSubmittedTarget = target;
        _lastSubmittedText = submittedText;
        _lastSubmittedPasteAction = selectedAction;
        _lastSubmitTimestamp = Stopwatch.GetTimestamp();

        // 新的提交会重新走完整流程，重试计数和长等待都从头开始。
        _retryAttempt = 0;
        _lastRetryTimestamp = 0;

        Interlocked.Exchange(ref _retryQueued, 0);
        var toast = ShowStatusToast(target.BubbleAnchorPosition, "正在同步剪贴板并粘贴…");
        try
        {
            var coordinator = new InputBridgeCoordinator(
                _targetWindowService,
                _clipboardService,
                _textInjectionService,
                _options,
                () => submittedText,
                selectedAction,
                _log);
            coordinator.OperationFailed += (_, msg) => failureMessage = msg;
            await coordinator.RunAsync(target);

            while (Interlocked.Exchange(ref _retryQueued, 0) != 0)
            {
                failureMessage = await ExecuteRetryCoreAsync();
            }
        }
        finally
        {
            toast?.DismissSafely();
        }

        return failureMessage;
    }

    private async void OnRetryHotkeyPressed(object? sender, EventArgs e)
    {
        if (_settingsOpen || _activeInputWindow is { IsVisible: true })
        {
            _log?.Info(
                "bridge.retry.ignored",
                _settingsOpen ? "reason=settingsOpen" : "reason=bubbleOpen");
            return;
        }

        if (Interlocked.CompareExchange(ref _inputFlowActive, 1, 0) != 0)
        {
            // 如果首次粘贴还在等待同步延迟期间，用户就按下了重试快捷键，记录排队并在当前轮结束后立即补发。
            Interlocked.Exchange(ref _retryQueued, 1);
            _log?.Info(
                "bridge.retry.queued",
                $"sinceLastSubmitMs={DescribeSinceLastSubmit()} hasLastText={!string.IsNullOrEmpty(_lastSubmittedText)}");
            return;
        }

        string? failureMessage = null;
        try
        {
            do
            {
                Interlocked.Exchange(ref _retryQueued, 0);
                failureMessage = await ExecuteRetryCoreAsync();
            }
            while (Interlocked.Exchange(ref _retryQueued, 0) != 0);
        }
        catch (Exception exception)
        {
            failureMessage = $"无法重试粘贴：{exception.Message}";
        }
        finally
        {
            Volatile.Write(ref _inputFlowActive, 0);
        }

        if (!string.IsNullOrEmpty(failureMessage))
        {
            OnOperationFailed(this, failureMessage);
        }
    }

    private TimeSpan GetElapsedSinceLastRetry()
    {
        return _lastRetryTimestamp == 0
            ? TimeSpan.MaxValue
            : Stopwatch.GetElapsedTime(_lastRetryTimestamp);
    }

    private string DescribeSinceLastSubmit()
    {
        return _lastSubmitTimestamp == 0
            ? "none"
            : ((long)Stopwatch.GetElapsedTime(_lastSubmitTimestamp).TotalMilliseconds).ToString();
    }

    private async Task<string?> ExecuteRetryCoreAsync()
    {
        var sinceLastRetry = GetElapsedSinceLastRetry();
        var shouldRefreshFocus = RetryEscalationPolicy.ShouldRefreshTargetFocus(
            _retryAttempt,
            sinceLastRetry);

        // 距上一次重试已经很久时，上一次同步早已结束；重新从第一次重试的短等待开始，
        // 避免用户隔几分钟后按一次却要等满上限。
        if (_lastRetryTimestamp != 0
            && sinceLastRetry >= RetryEscalationPolicy.RetryResetWindow)
        {
            _retryAttempt = 0;
        }

        _retryAttempt++;
        _lastRetryTimestamp = Stopwatch.GetTimestamp();

        // 短间隔内按重试，几乎等同于"刚才那次没粘上"，是日志里最接近"失败"的信号；应用自身无法确认远端结果。
        _log?.Info(
            "bridge.retry.requested",
            $"attempt={_retryAttempt} sinceLastSubmitMs={DescribeSinceLastSubmit()} "
            + $"hasLastText={!string.IsNullOrEmpty(_lastSubmittedText)} "
            + $"lastTextLength={_lastSubmittedText?.Length ?? 0}");

        var target = _lastSubmittedTarget;
        var current = _targetWindowService.CaptureForegroundWindow();
        if (current is not null && _targetWindowService.IsValidTarget(current, _options))
        {
            // 重试时前台仍是 NoMachine：刷新目标快照，让鼠标位置等字段跟随当前状态，
            // 而不是沿用很久以前提交时的旧坐标。
            target = current;
        }
        else if (target is null || !_targetWindowService.IsValidTarget(target, _options))
        {
            ShowTransientHintToast("当前不在 NoMachine 窗口内");
            return null;
        }

        if (shouldRefreshFocus)
        {
            await RefreshTargetFocusAsync(target);
        }

        // 如果上次在这回运行中提交过文字，完整复刻上一次提交的全流程（重新激活聚焦、重写剪贴板并等待同步、按上次槽位动作发送）；
        // 如果刚启动还没用气泡提交过文字，则直接对当前 NoMachine 窗口执行粘贴动作。
        string? failureMessage = null;
        var lastText = _lastSubmittedText;
        var action = _lastSubmittedPasteAction ?? PasteShortcutAction.Enter;
        var toast = ShowStatusToast(target.BubbleAnchorPosition, "正在重试粘贴…");
        try
        {
            var coordinator = new InputBridgeCoordinator(
                _targetWindowService,
                _clipboardService,
                _textInjectionService,
                _options,
                () => lastText,
                action,
                _log)
            {
                Trigger = "retry",
                RetryAttempt = _retryAttempt,
            };
            coordinator.OperationFailed += (_, msg) => failureMessage = msg;
            if (!string.IsNullOrEmpty(lastText))
            {
                await coordinator.RunAsync(target);
            }
            else
            {
                await coordinator.RetryPasteAsync(target);
            }
        }
        finally
        {
            toast?.DismissSafely();
        }

        return failureMessage;
    }

    /// <summary>
    /// 用 1x1 全透明、无任务栏图标的临时窗口短暂取得前台再关闭，然后重新激活目标窗口。
    /// 目的是让 NoMachine 经历一次失焦/重新聚焦，唤醒卡住的剪贴板同步；
    /// 用户看不到任何窗口或界面变化。失败不影响后续重试流程。
    /// </summary>
    private async Task RefreshTargetFocusAsync(TargetWindow target)
    {
        var stopwatch = Stopwatch.StartNew();
        var activated = false;
        try
        {
            var bounce = new Window
            {
                Width = 1,
                Height = 1,
                Left = SystemParameters.VirtualScreenLeft,
                Top = SystemParameters.VirtualScreenTop,
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = System.Windows.Media.Brushes.Transparent,
                Opacity = 0,
                ShowInTaskbar = false,
                ShowActivated = true,
                Topmost = true,
                ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Focusable = false,
            };

            try
            {
                bounce.Show();
                bounce.Activate();
                var handle = new WindowInteropHelper(bounce).Handle;
                activated = handle != IntPtr.Zero && NativeMethods.GetForegroundWindow() == handle;
                await Task.Delay(70);
            }
            finally
            {
                bounce.Close();
            }
        }
        catch (Exception exception)
        {
            _log?.Warn(
                "bridge.retry.focusRefreshFailed",
                $"error={exception.GetType().Name} hr=0x{exception.HResult:X8}");
        }

        var restored = false;
        try
        {
            restored = await _targetWindowService.TryActivateAsync(target);
        }
        catch
        {
            // 恢复前台失败会由随后的桥接流程再次校验并处理。
        }

        _log?.Info(
            "bridge.retry.focusRefresh",
            $"activated={activated} restored={restored} elapsedMs={stopwatch.ElapsedMilliseconds}");
    }

    private StatusToastWindow? ShowStatusToast(
        ScreenPosition anchorPosition,
        string message,
        bool alwaysShow = false)
    {
        if (!alwaysShow && !_options.EnableVisualEffects)
        {
            return null;
        }

        try
        {
            var toast = new StatusToastWindow(anchorPosition, message);
            toast.Show();
            return toast;
        }
        catch
        {
            return null;
        }
    }

    private void ShowTransientHintToast(string message)
    {
        var cursor = System.Windows.Forms.Cursor.Position;
        var toast = ShowStatusToast(new ScreenPosition(cursor.X, cursor.Y), message, alwaysShow: true);
        if (toast is null)
        {
            return;
        }

        _ = DismissAfterDelayAsync(toast, TimeSpan.FromMilliseconds(1200));
    }

    private static async Task DismissAfterDelayAsync(StatusToastWindow toast, TimeSpan delay)
    {
        try
        {
            await Task.Delay(delay);
        }
        finally
        {
            toast.DismissSafely();
        }
    }

    private void OnOperationFailed(object? sender, string message)
    {
        ConfirmDialog.ShowAlert(
            this,
            message,
            "NMTools - 输入桥接失败",
            isWarning: true);
    }

    private void ApplyInitialPlacement()
    {
        // 必须在窗口句柄创建之前设置：托盘启动时句柄先于显示创建，
        // 此后再交给 CenterScreen 或 Loaded 处理，窗口会先出现在默认位置再跳动。
        var virtualScreen = new Rect(
            SystemParameters.VirtualScreenLeft,
            SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth,
            SystemParameters.VirtualScreenHeight);
        var savedSettings = _windowSettingsStore.Load();
        if (savedSettings is not null)
        {
            savedSettings = savedSettings with
            {
                Left = savedSettings.Left - 12,
                Top = savedSettings.Top - 12,
                Width = savedSettings.Width + 24,
                Height = savedSettings.Height + 24,
            };
        }

        var position = WindowPlacement.Resolve(
            savedSettings,
            new System.Windows.Size(Width, Height),
            SystemParameters.WorkArea,
            virtualScreen);
        Left = position.X;
        Top = position.Y;
    }

    private void SaveWindowSettings()
    {
        var settings = CaptureWindowSettings();
        if (settings is not null)
        {
            _windowSettingsStore.Save(settings);
        }
    }

    private void QueueWindowSettingsSave()
    {
        var settings = CaptureWindowSettings();
        if (settings is null)
        {
            return;
        }

        lock (_windowSettingsSaveLock)
        {
            var previousSave = _pendingWindowSettingsSave;
            _pendingWindowSettingsSave = Task.Run(async () =>
            {
                try
                {
                    await previousSave.ConfigureAwait(false);
                }
                catch
                {
                    // 上一次位置保存失败时，仍继续尝试保存最新位置。
                }

                try
                {
                    _windowSettingsStore.Save(settings);
                }
                catch
                {
                    // 位置记忆不是核心功能，后台保存失败不能影响窗口隐藏。
                }
            });
        }
    }

    private void WaitForPendingWindowSettingsSave()
    {
        Task pendingSave;
        lock (_windowSettingsSaveLock)
        {
            pendingSave = _pendingWindowSettingsSave;
        }

        try
        {
            pendingSave.GetAwaiter().GetResult();
        }
        catch
        {
            // 退出时仍会同步保存一次最新位置。
        }
    }

    private WindowSettings? CaptureWindowSettings()
    {
        if (!IsLoaded || WindowState == WindowState.Minimized)
        {
            return null;
        }

        return new WindowSettings
        {
            Left = Left + 12,
            Top = Top + 12,
            Width = Width - 24,
            Height = Height - 24,
        };
    }

    private void DisposeHotkey()
    {
        if (_hotkeyService is null)
        {
            return;
        }

        _hotkeyService.HotkeyPressed -= OnHotkeyPressed;
        _hotkeyService.RetryHotkeyPressed -= OnRetryHotkeyPressed;
        _hotkeyService.Dispose();
        _hotkeyService = null;
    }

    private static class NativeMethods
    {
        public const int SwRestore = 9;
        public const int WmNcLButtonDown = 0x00A1;
        public const int HtCaption = 2;

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern bool ReleaseCapture();

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern IntPtr SendMessage(IntPtr handle, int message, IntPtr wParam, IntPtr lParam);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();
    }
}
