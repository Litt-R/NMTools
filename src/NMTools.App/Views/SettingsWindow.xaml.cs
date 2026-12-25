using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using NMTools.App.Infrastructure;
using NMTools.App.Interop;
using NMTools.App.Services;
using NMTools.Core;
using NMTools.Core.Updates;

namespace NMTools.App.Views;

public partial class SettingsWindow : Window
{
    private readonly InputBridgeOptions _currentOptions;
    private PasteShortcutBindings _pasteBindings;
    private HotkeyModifiers _globalHotkeyModifiers;
    private uint _globalHotkeyVirtualKey;
    private HotkeyModifiers _retryHotkeyModifiers;
    private uint _retryHotkeyVirtualKey;
    private const string CustomInputSlot = "CustomInput";
    private const string GlobalHotkeySlot = "GlobalHotkey";
    private const string RetryHotkeySlot = "RetryHotkey";

    private readonly AutoStartService _autoStart = AutoStartService.CreateDefault();
    private bool _autoStartInitial;

    private readonly UpdateService? _updateService;
    private readonly IDiagnosticLog? _log;
    private string? _editingSlot;
    private System.Windows.Controls.Button? _editingButton;
    private string _activeCategory = string.Empty;
    private static readonly System.Windows.Media.SolidColorBrush NavActiveBackground =
        CreateFrozenBrush(0xEF, 0xF6, 0xFF);
    private static readonly System.Windows.Media.SolidColorBrush NavActiveForeground =
        CreateFrozenBrush(0x25, 0x63, 0xEB);
    private static readonly System.Windows.Media.SolidColorBrush NavInactiveForeground =
        CreateFrozenBrush(0x47, 0x55, 0x69);

    public SettingsWindow(
        InputBridgeOptions currentOptions,
        UpdateService? updateService = null,
        IDiagnosticLog? log = null)
    {
        ArgumentNullException.ThrowIfNull(currentOptions);
        _currentOptions = currentOptions;
        _updateService = updateService;
        _log = log;
        _pasteBindings = currentOptions.PasteBindings;
        _globalHotkeyModifiers = currentOptions.HotkeyModifiers;
        _globalHotkeyVirtualKey = currentOptions.HotkeyVirtualKey;
        _retryHotkeyModifiers = currentOptions.RetryHotkeyModifiers;
        _retryHotkeyVirtualKey = currentOptions.RetryHotkeyVirtualKey;
        InitializeComponent();
        Loaded += OnLoaded;
        Closing += OnClosing;
        PreviewKeyDown += OnPreviewKeyDown;
        SourceInitialized += OnSourceInitialized;
        // 鼠标点击按钮时在 Preview 阶段就进入录入，而不是等 Click（MouseUp 后）。
        // 否则按钮在鼠标按下后被 Window 的取消逻辑改掉内容/宽度，这次点击会落空。
        WireShortcutButtonPreviewMouseDown();
        var methods = CreatePasteMethodOptions();
        foreach (var comboBox in GetPasteMethodComboBoxes())
        {
            comboBox.ItemsSource = methods;
            ConfigureComboBoxSelection(comboBox);
        }

        UpdateChannelComboBox.ItemsSource = CreateUpdateChannelOptions();

        LoadCurrentOptions();
        SelectCategory("Hotkeys", logChange: false);
    }

    private static System.Windows.Media.SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private void OnCategoryNavClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: string category })
        {
            SelectCategory(category, logChange: true);
        }
    }

    private void SelectCategory(string category, bool logChange)
    {
        if (category is not ("Hotkeys" or "Paste" or "Startup" or "Update" or "Extension"))
        {
            category = "Hotkeys";
        }

        if (_activeCategory.Length > 0 && _activeCategory != category)
        {
            CancelShortcutEditing();
            CloseOpenDropDowns();
        }

        _activeCategory = category;
        HotkeysPanel.Visibility = category == "Hotkeys" ? Visibility.Visible : Visibility.Collapsed;
        PastePanel.Visibility = category == "Paste" ? Visibility.Visible : Visibility.Collapsed;
        StartupPanel.Visibility = category == "Startup" ? Visibility.Visible : Visibility.Collapsed;
        UpdatePanel.Visibility = category == "Update" ? Visibility.Visible : Visibility.Collapsed;
        ExtensionPanel.Visibility = category == "Extension" ? Visibility.Visible : Visibility.Collapsed;

        SetNavButtonState(HotkeysNavButton, category == "Hotkeys");
        SetNavButtonState(PasteNavButton, category == "Paste");
        SetNavButtonState(StartupNavButton, category == "Startup");
        SetNavButtonState(UpdateNavButton, category == "Update");
        SetNavButtonState(ExtensionNavButton, category == "Extension");

        if (logChange && IsLoaded)
        {
            _log?.Info("ui.settings.category", $"category={category}");
        }
    }

    private static void SetNavButtonState(System.Windows.Controls.Button button, bool active)
    {
        button.Background = active ? NavActiveBackground : System.Windows.Media.Brushes.Transparent;
        button.Foreground = active ? NavActiveForeground : NavInactiveForeground;
        button.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
    }

    /// <summary>
    /// 六个预置槽位及其粘贴方式下拉框的唯一对应表。新增槽位时只需要在这里加一行（并在 XAML 里加控件）。
    /// 顺序与界面从上到下一致。
    /// </summary>
    private IReadOnlyList<(PasteShortcutAction Action, System.Windows.Controls.ComboBox ComboBox)> GetPasteSlots()
    {
        return
        [
            (PasteShortcutAction.Enter, EnterPasteMethodComboBox),
            (PasteShortcutAction.ControlShiftV, ControlShiftVPasteMethodComboBox),
            (PasteShortcutAction.OpenCode, OpenCodePasteMethodComboBox),
            (PasteShortcutAction.Emacs, EmacsPasteMethodComboBox),
            (PasteShortcutAction.Gvim, GvimPasteMethodComboBox),
            (PasteShortcutAction.GenericTerminal, GenericTerminalPasteMethodComboBox),
        ];
    }

    private IEnumerable<System.Windows.Controls.ComboBox> GetPasteMethodComboBoxes()
    {
        return GetPasteSlots().Select(slot => slot.ComboBox);
    }

    /// <summary>
    /// 以界面当前选择为准，生成每个预置槽位的粘贴方式；某个下拉框没有选择时沿用已有值。
    /// 自定义槽位的方式由两侧是否都设置决定，不在这里改动。
    /// </summary>
    private PasteShortcutBindings ApplySelectedMethods(PasteShortcutBindings bindings)
    {
        foreach (var (action, comboBox) in GetPasteSlots())
        {
            if (comboBox.SelectedItem is PasteMethodOption option)
            {
                bindings = bindings.SetMethod(action, option.Method);
            }
        }

        return bindings;
    }

    public InputBridgeOptions? UpdatedOptions { get; private set; }

    private void OnCloseButtonClick(object sender, RoutedEventArgs e)
    {
        CloseWithConfirmation();
        e.Handled = true;
    }

    private void OnCancelButtonClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        e.Handled = true;
    }

    private void CloseWithConfirmation()
    {
        if (!HasUnsavedChanges())
        {
            DialogResult = false;
            return;
        }

        var result = ConfirmDialog.Show(this);
        if (result == ConfirmDialog.CustomDialogResult.Yes)
        {
            SaveChanges();
        }
        else if (result == ConfirmDialog.CustomDialogResult.No)
        {
            DialogResult = false;
        }
    }

    private PasteShortcutBindings GetCurrentUiBindings()
    {
        return ApplySelectedMethods(_pasteBindings);
    }

    private bool HasUnsavedChanges()
    {
        var currentDelayText = ((int)Math.Round(_currentOptions.PostActivationClipboardSettleDelay.TotalMilliseconds)).ToString();
        return _currentOptions.HotkeyModifiers != GetSelectedModifiers()
            || _currentOptions.HotkeyVirtualKey != GetSelectedVirtualKey()
            || _currentOptions.RetryHotkeyModifiers != _retryHotkeyModifiers
            || _currentOptions.RetryHotkeyVirtualKey != _retryHotkeyVirtualKey
            || !string.Equals(ClipboardSettleDelayTextBox.Text.Trim(), currentDelayText, StringComparison.Ordinal)
            || _currentOptions.EnableVisualEffects != (VisualEffectsCheckBox.IsChecked == true)
            || _currentOptions.CheckUpdatesOnStartup != (CheckUpdatesOnStartupCheckBox.IsChecked == true)
            || _currentOptions.UpdateChannel != GetSelectedUpdateChannel()
            || _currentOptions.PasteBindings != GetCurrentUiBindings()
            || (AutoStartCheckBox.IsChecked == true) != _autoStartInitial;
    }

    private HotkeyModifiers GetSelectedModifiers()
    {
        return _globalHotkeyModifiers;
    }

    private uint GetSelectedVirtualKey()
    {
        return _globalHotkeyVirtualKey;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Activate();
        GlobalHotkeyButton.Focus();
    }

    private static void ConfigureComboBoxSelection(System.Windows.Controls.ComboBox comboBox)
    {
        comboBox.AddHandler(
            UIElement.PreviewMouseLeftButtonDownEvent,
            new MouseButtonEventHandler(OnComboBoxPreviewMouseLeftButtonDown));
    }

    private static void OnComboBoxPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source
            || FindVisualParent<ComboBoxItem>(source) is not ComboBoxItem item
            || item.DataContext is not object value
            || sender is not System.Windows.Controls.ComboBox comboBox)
        {
            return;
        }

        comboBox.SelectedItem = value;
        comboBox.IsDropDownOpen = false;
        e.Handled = true;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var handle = new WindowInteropHelper(this).Handle;
        var source = HwndSource.FromHwnd(handle);
        if (source is not null)
        {
            source.AddHook(WindowMessageHook);
        }

        // 设置窗口不需要文本输入法（延迟只输入数字）。中文输入法会把
        // Ctrl + Alt + Space 标记成 ImeProcessed，导致默认快捷键无法录入。
        InputMethod.SetIsInputMethodEnabled(this, false);
        ImmAssociateContext(handle, IntPtr.Zero);
    }

    [System.Runtime.InteropServices.DllImport("imm32.dll")]
    private static extern IntPtr ImmAssociateContext(IntPtr hWnd, IntPtr hIMC);

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        // 关闭设置窗口后回到已保存的渠道；未保存的临时选择不能影响后续检查。
        _updateService?.SetChannelOverride(null);
        Loaded -= OnLoaded;
        Closing -= OnClosing;
        PreviewKeyDown -= OnPreviewKeyDown;
        SourceInitialized -= OnSourceInitialized;
    }

    private const int WmSysKeyDown = 0x0104;
    private const int VkSpace = 0x20;

    /// <summary>
    /// Alt + Space 是 Windows 的系统菜单组合键，部分情况下 WPF 不会把它路由到
    /// PreviewKeyDown（或 SystemKey 为 None），导致 Ctrl + Alt + Space 无法录入。
    /// 在消息层截住 WM_SYSKEYDOWN 并按 Space 走一遍录入逻辑，同时阻止系统菜单。
    /// </summary>
    private IntPtr WindowMessageHook(
        IntPtr hwnd,
        int message,
        IntPtr wParam,
        IntPtr lParam,
        ref bool handled)
    {
        if (message != WmSysKeyDown
            || wParam.ToInt32() != VkSpace
            || _editingSlot is null)
        {
            return IntPtr.Zero;
        }

        var source = PresentationSource.FromVisual(this);
        if (source is null)
        {
            return IntPtr.Zero;
        }

        var args = new System.Windows.Input.KeyEventArgs(
            Keyboard.PrimaryDevice,
            source,
            Environment.TickCount,
            Key.Space)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent,
        };
        OnPreviewKeyDown(this, args);
        handled = true;
        return IntPtr.Zero;
    }

    private void OnOuterFramePreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var source = e.OriginalSource as DependencyObject;
        if (FindVisualParent<System.Windows.Controls.Primitives.ButtonBase>(source) is not null
            || FindVisualParent<System.Windows.Controls.Primitives.Selector>(source) is not null
            || FindVisualParent<System.Windows.Controls.ComboBoxItem>(source) is not null
            || FindVisualParent<System.Windows.Controls.Primitives.TextBoxBase>(source) is not null
            || FindVisualParent<System.Windows.Controls.Primitives.ScrollBar>(source) is not null
            || FindVisualParent<System.Windows.Controls.Primitives.Popup>(source) is not null)
        {
            return;
        }

        OnDragAreaMouseLeftButtonDown(sender, e);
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

    private void OnDragAreaMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        e.Handled = true;
        CancelShortcutEditing();
        CloseOpenDropDowns();

        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        // 无标题栏窗口不依赖 WPF DragMove 的鼠标捕获状态，改用标准 HTCAPTION 拖动消息，
        // 避免下拉 Popup 关闭后残留捕获导致连续拖动失效。
        NativeMethods.ReleaseCapture();
        NativeMethods.SendMessage(
            handle,
            NativeMethods.WmNcLButtonDown,
            new IntPtr(NativeMethods.HtCaption),
            IntPtr.Zero);
    }

    private void CloseOpenDropDowns()
    {
        SyncDelayHelpPopup.IsOpen = false;
        UpdateChannelComboBox.IsDropDownOpen = false;
        foreach (var comboBox in GetPasteMethodComboBoxes())
        {
            comboBox.IsDropDownOpen = false;
        }
    }

    private void OnClearCustomClick(object sender, RoutedEventArgs e)
    {
        _pasteBindings = _pasteBindings
            .ClearShortcut(PasteShortcutAction.Custom)
            .SetCustomInput(null);
        _log?.Info("hotkey.settings.customCleared", "custom shortcut row cleared");
        CancelShortcutEditing();
        e.Handled = true;
    }

    private void OnSyncDelayHelpClick(object sender, RoutedEventArgs e)
    {
        CancelShortcutEditing();
        SyncDelayHelpPopup.IsOpen = !SyncDelayHelpPopup.IsOpen;
        e.Handled = true;
    }

    private void OnDelayPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: string presetValue })
        {
            ClipboardSettleDelayTextBox.Text = presetValue;
            SyncDelayHelpPopup.IsOpen = false;
        }

        e.Handled = true;
    }

    private void OnDelayTextBoxPreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        e.Handled = string.IsNullOrEmpty(e.Text) || !e.Text.All(char.IsAsciiDigit);
    }

    private void OnDelayTextBoxPasting(object sender, DataObjectPastingEventArgs e)
    {
        if (!e.DataObject.GetDataPresent(typeof(string))
            || e.DataObject.GetData(typeof(string)) is not string text
            || string.IsNullOrEmpty(text)
            || !text.Trim().All(char.IsAsciiDigit))
        {
            e.CancelCommand();
        }
    }

    private void OnDelayTextBoxPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        const int step = 50;
        var current = int.TryParse(ClipboardSettleDelayTextBox.Text.Trim(), out var parsed)
            ? parsed
            : InputBridgeOptions.DefaultClipboardSettleDelayMilliseconds;
        var delta = e.Delta > 0 ? step : -step;
        var next = Math.Clamp(
            (int)Math.Round((current + delta) / (double)step) * step,
            InputBridgeOptions.MinClipboardSettleDelayMilliseconds,
            InputBridgeOptions.MaxClipboardSettleDelayMilliseconds);
        ClipboardSettleDelayTextBox.Text = next.ToString();
        ClipboardSettleDelayTextBox.CaretIndex = ClipboardSettleDelayTextBox.Text.Length;
        e.Handled = true;
    }

    private void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_editingSlot != CustomInputSlot
            || e.ChangedButton is not (MouseButton.Middle or MouseButton.Right))
        {
            return;
        }

        var modifiers = GetCurrentModifiers();
        if (modifiers.HasFlag(HotkeyModifiers.Windows))
        {
            ShowInfo("自定义输入不支持 Win 修饰键，请使用 Ctrl、Alt 或 Shift。", "NMTools - 输入无效");
            e.Handled = true;
            return;
        }

        var button = e.ChangedButton == MouseButton.Middle
            ? RemoteMouseButton.Middle
            : RemoteMouseButton.Right;
        _pasteBindings = _pasteBindings.SetCustomInput(new RemoteInput(modifiers, 0, button));
        _log?.Info(
            "hotkey.settings.recorded",
            $"slot=customInput kind=mouse button={button} modifiers={(int)modifiers}");
        CompleteShortcutEditing();
        e.Handled = true;
    }

    private void HandleCustomInputKey(Key key, System.Windows.Input.KeyEventArgs e)
    {
        e.Handled = true;
        if (key == Key.Escape)
        {
            CancelShortcutEditing();
            return;
        }

        if (key is Key.Delete or Key.Back)
        {
            _pasteBindings = _pasteBindings.SetCustomInput(null);
            CancelShortcutEditing();
            return;
        }

        if (IsModifierKey(key) || key is Key.None or Key.ImeProcessed or Key.DeadCharProcessed)
        {
            return;
        }

        var modifiers = GetCurrentModifiers();
        if (modifiers.HasFlag(HotkeyModifiers.Windows))
        {
            ShowInfo("自定义输入不支持 Win 修饰键，请使用 Ctrl、Alt 或 Shift。", "NMTools - 输入无效");
            return;
        }

        var input = new RemoteInput(modifiers, (uint)KeyInterop.VirtualKeyFromKey(key), RemoteMouseButton.None);
        if (!input.IsValid())
        {
            ShowInfo("这个按键无法作为自定义输入，请换一个按键。", "NMTools - 输入无效");
            return;
        }

        _pasteBindings = _pasteBindings.SetCustomInput(input);
        _log?.Info(
            "hotkey.settings.recorded",
            $"slot=customInput kind=keyboard modifiers={(int)input.Modifiers} vk=0x{input.VirtualKey:X2}");
        CompleteShortcutEditing();
    }

    private void OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_editingSlot is null)
        {
            return;
        }

        // 点击按钮（尤其是快捷键按钮）时不在这里取消：按钮自己的 Preview 处理器会
        // 切换/重新进入录入。先取消会刷新按钮内容并改变宽度，可能让本次点击落空，
        // 表现为“再点一下想重设，结果按键没反应”。
        if (e.OriginalSource is DependencyObject source
            && FindVisualParent<System.Windows.Controls.Primitives.ButtonBase>(source) is not null)
        {
            return;
        }

        CancelShortcutEditing();
    }

    private void CancelShortcutEditing()
    {
        _editingSlot = null;
        _editingButton = null;
        SaveButton.IsDefault = true;
        UpdateShortcutButtons();
    }

    private static bool IsUiAutomationMode =>
        (System.Windows.Application.Current as App)?.IsUiAutomationMode == true;

    /// <summary>
    /// 用 RegisterHotKey 即时探测系统级占用，把冲突从“保存后重新注册失败”提前到录入当场。
    /// 当前运行实例仍占用的组合不能拿来探测，否则会把自己的注册误判成外部冲突。
    /// </summary>
    private bool HasExternalHotkeyConflict(HotkeyModifiers modifiers, uint virtualKey, out string? message)
    {
        message = null;
        if (HotkeySafety.TryDescribeUnsafe(modifiers, virtualKey, out message))
        {
            _log?.Warn(
                "hotkey.settings.conflict",
                $"reason=unsafe slot={_editingSlot} modifiers={(int)modifiers} vk=0x{virtualKey:X2}");
            return true;
        }

        if (IsUiAutomationMode || IsCurrentlyRegisteredHotkey(modifiers, virtualKey))
        {
            return false;
        }

        if (!HotkeyProbe.TryCheck(modifiers, virtualKey, out message))
        {
            _log?.Warn(
                "hotkey.settings.conflict",
                $"reason=systemOccupied slot={_editingSlot} modifiers={(int)modifiers} vk=0x{virtualKey:X2}");
            return true;
        }

        return false;
    }

    private bool IsCurrentlyRegisteredHotkey(HotkeyModifiers modifiers, uint virtualKey)
    {
        // 主窗口仍注册着打开设置时的组合。保存时会先注销它们，所以这些值可安全复用；
        // 如果拿它们去 RegisterHotKey 探测，会返回 1409 被误报成“被其他程序占用”。
        return (modifiers == _currentOptions.HotkeyModifiers
                && virtualKey == _currentOptions.HotkeyVirtualKey)
            || (_currentOptions.HasRetryHotkey
                && modifiers == _currentOptions.RetryHotkeyModifiers
                && virtualKey == _currentOptions.RetryHotkeyVirtualKey);
    }

    private void LoadCurrentOptions()
    {
        ClipboardSettleDelayTextBox.Text =
            ((int)Math.Round(_currentOptions.PostActivationClipboardSettleDelay.TotalMilliseconds)).ToString();
        VisualEffectsCheckBox.IsChecked = _currentOptions.EnableVisualEffects;
        foreach (var (action, comboBox) in GetPasteSlots())
        {
            comboBox.SelectedValue = _pasteBindings.GetBinding(action).Method;
        }

        _autoStartInitial = _autoStart.IsEnabled();
        AutoStartCheckBox.IsChecked = _autoStartInitial;
        AutoStartCheckBox.IsEnabled = _autoStart.IsAvailable || _autoStartInitial;
        if (!_autoStart.IsAvailable)
        {
            AutoStartCheckBox.ToolTip = $"未找到 {AutoStartService.LauncherFileName}，请使用发布包运行后再设置";
        }

        UpdateShortcutButtons();
        CheckUpdatesOnStartupCheckBox.IsChecked = _currentOptions.CheckUpdatesOnStartup;
        UpdateChannelComboBox.SelectedValue = _currentOptions.UpdateChannel;
        UpdateChannelHintText.Text = BuildUpdateChannelHint(_currentOptions.UpdateChannel);
        CurrentVersionText.Text =
            $"当前 {UpdateDisplay.FormatVersion(AssemblyVersion)} · {FormatChannelLabel(UpdateChannelReader.Read())}";
        if (_updateService is null)
        {
            // UI 自动化或测试环境没有注入服务时禁用按钮，避免误发起真实网络请求。
            CheckUpdateButton.IsEnabled = false;
            CheckUpdateButton.ToolTip = "当前环境不可用";
        }
    }

    /// <summary>
    /// 当前程序集版本。与主窗口的 VersionLabel 同源，避免两处显示不一致。
    /// </summary>
    internal static Version AssemblyVersion =>
        typeof(SettingsWindow).Assembly.GetName().Version ?? new Version(0, 0, 0, 0);

    private async void OnCheckUpdateClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        var updateService = _updateService;
        if (updateService is null)
        {
            _log?.Info("update.check.clicked", "result=ignored reason=serviceUnavailable");
            return;
        }

        if (updateService.IsBusy)
        {
            _log?.Info("update.check.clicked", "result=ignored reason=busy");
            return;
        }

        _log?.Info(
            "update.check.clicked",
            $"channel={GetSelectedUpdateChannel()} savedChannel={_currentOptions.UpdateChannel}");

        // 用按钮自身显示进度，不额外占用一行文字；
        // 窗口可能在等待期间被关闭，因此结果回写前先确认控件仍可用。
        CheckUpdateButton.IsEnabled = false;
        CheckUpdateButton.Content = "检查中…";
        try
        {
            // 以设置窗口为 Owner：它是模态对话框，用主窗口做 Owner 的弹窗会被压在它后面。
            await updateService.CheckAsync(interactive: true, owner: this);
        }
        finally
        {
            if (IsLoaded)
            {
                CheckUpdateButton.Content = "检查更新";
                CheckUpdateButton.IsEnabled = true;
            }
        }
    }

    private UpdateChannel GetSelectedUpdateChannel()
    {
        return UpdateChannelComboBox.SelectedItem is UpdateChannelOption option
            ? option.Channel
            : UpdateChannel.Stable;
    }

    private void OnUpdateChannelChanged(object sender, SelectionChangedEventArgs e)
    {
        var selected = GetSelectedUpdateChannel();
        if (UpdateChannelHintText is not null)
        {
            UpdateChannelHintText.Text = BuildUpdateChannelHint(selected);
        }

        // 构造窗口时初始化下拉框也会触发一次；那不是用户点击，不记录也不设置临时覆盖。
        if (!IsLoaded)
        {
            return;
        }

        _updateService?.SetChannelOverride(selected);
        _log?.Info(
            "update.channel.selected",
            $"from={_currentOptions.UpdateChannel} to={selected}");
    }

    private static string FormatChannelLabel(UpdateChannel channel)
    {
        return channel == UpdateChannel.Beta ? "抢先体验版" : "稳定版";
    }

    private static string BuildUpdateChannelHint(UpdateChannel selected)
    {
        if (selected == UpdateChannel.Beta)
        {
            return "抢先体验版会先收到尚未经过大量用户验证的版本，可能包含未完全稳定的改动。";
        }

        return UpdateChannelReader.Read() == UpdateChannel.Beta
            ? "当前安装的是抢先体验版。切回稳定版不会自动降级，要等下一个更高的正式版发布后才会更新。"
            : "只接收正式发布，更新频率较低。";
    }

    /// <summary>
    /// 所有支持快捷键录入的按钮。鼠标左键按下时先在 Preview 阶段进入录入，
    /// Click 仍保留给 UI Automation 的 Invoke（它只触发 Click，不产生 PreviewMouseDown）。
    /// </summary>
    private void WireShortcutButtonPreviewMouseDown()
    {
        var buttons = new System.Windows.Controls.Button[]
        {
            GlobalHotkeyButton,
            RetryHotkeyButton,
            EnterShortcutButton,
            ControlShiftVShortcutButton,
            OpenCodeShortcutButton,
            EmacsShortcutButton,
            GvimShortcutButton,
            GenericTerminalShortcutButton,
            CustomShortcutButton,
            CustomInputButton,
        };

        foreach (var button in buttons)
        {
            button.AddHandler(
                UIElement.PreviewMouseLeftButtonDownEvent,
                new MouseButtonEventHandler(OnShortcutButtonPreviewMouseLeftButtonDown));
        }
    }

    private void OnShortcutButtonPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left
            || sender is not System.Windows.Controls.Button button
            || button.Tag is not string slot)
        {
            return;
        }

        BeginShortcutEditing(button, slot);
    }

    private void OnShortcutButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button button || button.Tag is not string slot)
        {
            return;
        }

        BeginShortcutEditing(button, slot);
        e.Handled = true;
    }

    private void BeginShortcutEditing(System.Windows.Controls.Button button, string slot)
    {
        _editingSlot = slot;
        _editingButton = button;
        // 先把所有按钮恢复成实际值：从 A 按钮切换到 B 按钮录入时，A 上残留的
        // “请按键…”必须清掉，否则界面会同时显示两个录入状态。
        UpdateShortcutButtons();
        button.Content = slot == CustomInputSlot ? "请按键或点鼠标…" : "请按键…";

        // Space 在按钮上会激活按钮；录入完成后按钮又收到 Click，会被重新拉回
        // “请按键…”，看起来像第二次设置没有生效。关闭默认按钮并让隐藏的
        // 焦点接收点拿键盘焦点，避免 Space/Enter 落到按钮上。
        SaveButton.IsDefault = false;
        if (!ShortcutRecordingSink.Focus())
        {
            button.Focus();
        }
    }

    /// <summary>
    /// 成功录入后结束编辑，并把焦点还给原按钮。延迟到 Input 优先级，
    /// 是为了让本次按键的 KeyUp 先结束，避免 Space 的 KeyUp 触发按钮 Click。
    /// </summary>
    private void CompleteShortcutEditing()
    {
        var target = _editingButton;
        _editingSlot = null;
        _editingButton = null;
        SaveButton.IsDefault = true;
        UpdateShortcutButtons();

        if (target is not null)
        {
            Dispatcher.BeginInvoke(
                new Action(() =>
                {
                    if (target.IsVisible)
                    {
                        target.Focus();
                    }
                }),
                System.Windows.Threading.DispatcherPriority.Input);
        }
    }

    private void OnPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (_editingSlot is null)
        {
            return;
        }

        // Alt + Space 会被 Windows/WPF 当作系统菜单键，部分情况下 SystemKey 是 None。
        // 录入 Space 组合键时必须把它当作 Space，否则用户设置 Ctrl + Alt + Space 会失败。
        var key = e.Key == Key.System
            ? (e.SystemKey == Key.None && Keyboard.IsKeyDown(Key.Space) ? Key.Space : e.SystemKey)
            : e.Key;
        // 中文输入法会把 Ctrl + Alt + Space 标记成 ImeProcessed；Space 仍然是按下的，
        // 这里按物理键状态把它恢复成 Space，否则默认快捷键无法录入。
        if (key is Key.ImeProcessed or Key.None && Keyboard.IsKeyDown(Key.Space))
        {
            key = Key.Space;
        }

        if (_editingSlot == CustomInputSlot)
        {
            HandleCustomInputKey(key, e);
            return;
        }

        if (_editingSlot == GlobalHotkeySlot)
        {
            HandleGlobalHotkeyKey(key, e);
            return;
        }

        if (_editingSlot == RetryHotkeySlot)
        {
            HandleRetryHotkeyKey(key, e);
            return;
        }

        if (key == Key.Escape)
        {
            CancelShortcutEditing();
            e.Handled = true;
            return;
        }

        if (key is Key.Delete or Key.Back)
        {
            var action = ToAction(_editingSlot);
            if (action is not null)
            {
                _pasteBindings = _pasteBindings.ClearShortcut(action.Value);
            }

            CancelShortcutEditing();
            e.Handled = true;
            return;
        }

        if (IsModifierKey(key))
        {
            e.Handled = true;
            return;
        }

        var virtualKey = KeyInterop.VirtualKeyFromKey(key);
        if (virtualKey <= 0 || !HotkeyValidation.IsVirtualKeyInRange((uint)virtualKey))
        {
            return;
        }

        var shortcut = new PasteShortcut(GetCurrentModifiers(), (uint)virtualKey);
        if (shortcut.Modifiers == HotkeyModifiers.None && key != Key.Enter)
        {
            ShowInfo("快捷键必须包含修饰键；只有 Enter 可以不带修饰键。", "NMTools - 快捷键无效");
            e.Handled = true;
            return;
        }

        if (shortcut.Modifiers == HotkeyModifiers.Shift && key == Key.Enter)
        {
            ShowInfo("Shift + Enter 保留用于输入框换行，请选择其他快捷键。", "NMTools - 快捷键无效");
            e.Handled = true;
            return;
        }

        var actionToEdit = ToAction(_editingSlot);
        if (actionToEdit is null || _pasteBindings.HasConflict(shortcut, actionToEdit))
        {
            _log?.Warn("hotkey.settings.conflict", $"reason=duplicate slot={_editingSlot}");
            ShowInfo("这个快捷键已经被其他功能占用，请选择其他组合键。", "NMTools - 快捷键冲突");
            e.Handled = true;
            return;
        }

        _pasteBindings = _pasteBindings.SetShortcut(actionToEdit.Value, shortcut);
        _log?.Info(
            "hotkey.settings.recorded",
            $"slot={_editingSlot} modifiers={(int)shortcut.Modifiers} vk=0x{shortcut.VirtualKey:X2}");
        CompleteShortcutEditing();
        e.Handled = true;
    }

    private void HandleGlobalHotkeyKey(Key key, System.Windows.Input.KeyEventArgs e)
    {
        e.Handled = true;
        if (key is Key.Escape or Key.Delete or Key.Back)
        {
            CancelShortcutEditing();
            return;
        }

        if (IsModifierKey(key) || key is Key.None or Key.ImeProcessed or Key.DeadCharProcessed)
        {
            return;
        }

        var virtualKey = KeyInterop.VirtualKeyFromKey(key);
        if (virtualKey <= 0 || !HotkeyValidation.IsVirtualKeyInRange((uint)virtualKey))
        {
            return;
        }

        var modifiers = GetCurrentModifiers();
        if (!HotkeyValidation.IsValidGlobalHotkey(modifiers, (uint)virtualKey))
        {
            ShowInfo("唤起气泡全局快捷键必须包含至少一个修饰键（Ctrl、Alt、Shift 或 Win）。", "NMTools - 快捷键无效");
            return;
        }

        if (_retryHotkeyVirtualKey != 0
            && modifiers == _retryHotkeyModifiers
            && (uint)virtualKey == _retryHotkeyVirtualKey)
        {
            _log?.Warn("hotkey.settings.conflict", "reason=mainRetrySame slot=main");
            ShowInfo("唤起气泡快捷键不能与重试粘贴快捷键相同。", "NMTools - 快捷键冲突");
            return;
        }

        if (HasExternalHotkeyConflict(modifiers, (uint)virtualKey, out var conflictMessage))
        {
            ShowInfo(conflictMessage!, "NMTools - 快捷键冲突");
            return;
        }

        _globalHotkeyModifiers = modifiers;
        _globalHotkeyVirtualKey = (uint)virtualKey;
        _log?.Info(
            "hotkey.settings.recorded",
            $"slot=main modifiers={(int)modifiers} vk=0x{(uint)virtualKey:X2}");
        CompleteShortcutEditing();
    }

    private void HandleRetryHotkeyKey(Key key, System.Windows.Input.KeyEventArgs e)
    {
        e.Handled = true;
        if (key == Key.Escape)
        {
            CancelShortcutEditing();
            return;
        }

        // 重试快捷键是可选项：按 Delete / Backspace 清空，不再强制必须设置。
        // 错误提示里一直说“或清空”，但旧版界面没有实现这个入口。
        if (key is Key.Delete or Key.Back)
        {
            _retryHotkeyModifiers = HotkeyModifiers.None;
            _retryHotkeyVirtualKey = 0;
            _log?.Info("hotkey.settings.retryCleared", "retry hotkey cleared by Delete/Backspace");
            CompleteShortcutEditing();
            return;
        }

        if (IsModifierKey(key) || key is Key.None or Key.ImeProcessed or Key.DeadCharProcessed)
        {
            return;
        }

        var virtualKey = KeyInterop.VirtualKeyFromKey(key);
        if (virtualKey <= 0 || !HotkeyValidation.IsVirtualKeyInRange((uint)virtualKey))
        {
            return;
        }

        var modifiers = GetCurrentModifiers();
        if (!HotkeyValidation.IsValidGlobalHotkey(modifiers, (uint)virtualKey))
        {
            ShowInfo("重试粘贴全局快捷键必须包含至少一个修饰键（Ctrl、Alt、Shift 或 Win）。", "NMTools - 快捷键无效");
            return;
        }

        if (modifiers == GetSelectedModifiers() && (uint)virtualKey == GetSelectedVirtualKey())
        {
            _log?.Warn("hotkey.settings.conflict", "reason=retryMainSame slot=retry");
            ShowInfo("重试粘贴快捷键不能与唤起气泡的触发快捷键相同。", "NMTools - 快捷键冲突");
            return;
        }

        if (HasExternalHotkeyConflict(modifiers, (uint)virtualKey, out var conflictMessage))
        {
            ShowInfo(conflictMessage!, "NMTools - 快捷键冲突");
            return;
        }

        _retryHotkeyModifiers = modifiers;
        _retryHotkeyVirtualKey = (uint)virtualKey;
        _log?.Info(
            "hotkey.settings.recorded",
            $"slot=retry modifiers={(int)modifiers} vk=0x{(uint)virtualKey:X2}");
        CompleteShortcutEditing();
    }

    private void ShowInfo(string message, string title)
    {
        ConfirmDialog.ShowAlert(this, message, title);
    }

    private static PasteShortcutAction? ToAction(string slot)
    {
        return PasteShortcutActionParser.TryParse(slot);
    }

    private static bool IsModifierKey(Key key)
    {
        return key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin;
    }

    private static HotkeyModifiers GetCurrentModifiers()
    {
        return Keyboard.Modifiers.ToHotkeyModifiers();
    }

    private void UpdateShortcutButtons()
    {
        GlobalHotkeyButton.Content = HotkeyValidation.IsValidGlobalHotkey(_globalHotkeyModifiers, _globalHotkeyVirtualKey)
            ? HotkeyFormatter.Format(new PasteShortcut(_globalHotkeyModifiers, _globalHotkeyVirtualKey))
            : "Ctrl + Alt + Space";
        GenericTerminalShortcutButton.Content = FormatShortcut(_pasteBindings.GenericTerminal.Shortcut, "未设置");
        EnterShortcutButton.Content = FormatShortcut(_pasteBindings.Enter.Shortcut, "Enter");
        ControlShiftVShortcutButton.Content = FormatShortcut(_pasteBindings.ControlShiftV.Shortcut, "Ctrl + Enter");
        OpenCodeShortcutButton.Content = FormatShortcut(_pasteBindings.OpenCode.Shortcut, "Ctrl + O");
        EmacsShortcutButton.Content = FormatShortcut(_pasteBindings.Emacs.Shortcut, "Ctrl + Y");
        GvimShortcutButton.Content = FormatShortcut(_pasteBindings.Gvim.Shortcut, "Ctrl + G");
        CustomShortcutButton.Content = _pasteBindings.Custom.Shortcut is null
            ? "未设置"
            : HotkeyFormatter.Format(_pasteBindings.Custom.Shortcut);
        CustomInputButton.Content = _pasteBindings.Custom.CustomInput is null
            ? "点击后按键或点鼠标"
            : HotkeyFormatter.Format(_pasteBindings.Custom.CustomInput);
        CustomClearButton.Visibility = _pasteBindings.Custom.Shortcut is null && _pasteBindings.Custom.CustomInput is null
            ? Visibility.Collapsed
            : Visibility.Visible;
        RetryHotkeyButton.Content = _retryHotkeyModifiers == HotkeyModifiers.None && _retryHotkeyVirtualKey == 0
            ? "未设置"
            : HotkeyValidation.IsValidGlobalHotkey(_retryHotkeyModifiers, _retryHotkeyVirtualKey)
                ? HotkeyFormatter.Format(new PasteShortcut(_retryHotkeyModifiers, _retryHotkeyVirtualKey))
                : "未设置";
    }

    private static string FormatShortcut(PasteShortcut? shortcut, string fallback)
    {
        return shortcut is null ? fallback : HotkeyFormatter.Format(shortcut);
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        SaveChanges();
    }

    private void SaveChanges()
    {
        var modifiers = GetSelectedModifiers();
        var virtualKey = GetSelectedVirtualKey();
        if (!HotkeyValidation.IsValidGlobalHotkey(modifiers, virtualKey))
        {
            _log?.Warn("hotkey.settings.invalid", "reason=mainIncomplete");
            ShowInfo("请完整设置全局快捷键。", "NMTools - 设置无效");
            return;
        }

        // 旧配置可能已经把 Ctrl+V 之类保存成全局热键。即使本次没有修改，
        // 保存也必须拦住，否则下次启动会再次注册这个会拦截所有粘贴的组合。
        if (HotkeySafety.TryDescribeUnsafe(modifiers, virtualKey, out var unsafeMainMessage))
        {
            _log?.Warn("hotkey.settings.invalid", "reason=mainUnsafe");
            ShowInfo(unsafeMainMessage!, "NMTools - 快捷键冲突");
            return;
        }

        if (_editingSlot is not null)
        {
            CancelShortcutEditing();
        }

        // 重试快捷键允许完全留空（None + 0），但半成品（只有一侧）不允许保存。
        var hasRetryHotkey = _retryHotkeyModifiers != HotkeyModifiers.None || _retryHotkeyVirtualKey != 0;
        if (hasRetryHotkey
            && !HotkeyValidation.IsValidGlobalHotkey(_retryHotkeyModifiers, _retryHotkeyVirtualKey))
        {
            _log?.Warn("hotkey.settings.invalid", "reason=retryIncomplete");
            ShowInfo(
                "重试粘贴快捷键不完整，请重新录入，或按 Delete 清空后再保存。",
                "NMTools - 设置无效");
            return;
        }

        if (hasRetryHotkey
            && HotkeySafety.TryDescribeUnsafe(
                _retryHotkeyModifiers,
                _retryHotkeyVirtualKey,
                out var unsafeRetryMessage))
        {
            _log?.Warn("hotkey.settings.invalid", "reason=retryUnsafe");
            ShowInfo(unsafeRetryMessage!, "NMTools - 快捷键冲突");
            return;
        }

        if (hasRetryHotkey
            && _retryHotkeyModifiers == modifiers
            && _retryHotkeyVirtualKey == virtualKey)
        {
            _log?.Warn("hotkey.settings.invalid", "reason=mainRetrySame");
            ShowInfo("重试粘贴快捷键不能与唤起气泡的触发快捷键相同。", "NMTools - 快捷键冲突");
            return;
        }

        // 保存前再探测一次：录入时检查过，但等待用户改其他设置的时间里组合键
        // 仍可能被别的程序抢走。只探测本次真正变化的组合。
        if ((modifiers != _currentOptions.HotkeyModifiers
                || virtualKey != _currentOptions.HotkeyVirtualKey)
            && HasExternalHotkeyConflict(modifiers, virtualKey, out var hotkeyConflict))
        {
            ShowInfo(hotkeyConflict!, "NMTools - 快捷键冲突");
            return;
        }

        if ((_retryHotkeyModifiers != _currentOptions.RetryHotkeyModifiers
                || _retryHotkeyVirtualKey != _currentOptions.RetryHotkeyVirtualKey)
            && hasRetryHotkey
            && HasExternalHotkeyConflict(_retryHotkeyModifiers, _retryHotkeyVirtualKey, out var retryConflict))
        {
            ShowInfo(retryConflict!, "NMTools - 快捷键冲突");
            return;
        }

        if (!int.TryParse(ClipboardSettleDelayTextBox.Text.Trim(), out var settleDelayMs)
            || !InputBridgeOptions.IsValidClipboardSettleDelayMilliseconds(settleDelayMs))
        {
            _log?.Warn("hotkey.settings.invalid", "reason=settleDelay");
            ShowInfo(
                $"剪贴板同步等待延迟请输入 {InputBridgeOptions.MinClipboardSettleDelayMilliseconds} 到 {InputBridgeOptions.MaxClipboardSettleDelayMilliseconds} 之间的整数（毫秒）。",
                "NMTools - 设置无效");
            return;
        }

        var custom = _pasteBindings.Custom;
        if ((custom.Shortcut is null) != (custom.CustomInput is null))
        {
            _log?.Warn("hotkey.settings.invalid", "reason=customIncomplete");
            ShowInfo(
                "自定义行只设置了一侧：左侧快捷键和右侧按键需要同时设置才会生效。\n请补全另一侧，或点击右侧的 ✕ 清空该行后再保存。",
                "NMTools - 自定义未设置完整");
            return;
        }

        if (GetPasteSlots().Any(slot => slot.ComboBox.SelectedItem is not PasteMethodOption))
        {
            _log?.Warn("hotkey.settings.invalid", "reason=pasteMethodMissing");
            ShowInfo("请选择每个快捷键对应的粘贴行为。", "NMTools - 设置无效");
            return;
        }

        _pasteBindings = ApplySelectedMethods(_pasteBindings);

        if (!_pasteBindings.IsValid())
        {
            _log?.Warn("hotkey.settings.invalid", "reason=bindingsInvalid");
            ShowInfo("快捷键配置无效：快捷键不能重复；自定义槽位需要左右两侧都设置才会生效。", "NMTools - 设置无效");
            return;
        }

        if (!ApplyAutoStart())
        {
            _log?.Warn("hotkey.settings.invalid", "reason=autoStart");
            return;
        }

        var updateChannel = GetSelectedUpdateChannel();
        if (updateChannel != _currentOptions.UpdateChannel)
        {
            _log?.Info(
                "update.channel.saved",
                $"from={_currentOptions.UpdateChannel} to={updateChannel}");
        }

        UpdatedOptions = _currentOptions with
        {
            HotkeyModifiers = modifiers,
            HotkeyVirtualKey = virtualKey,
            RetryHotkeyModifiers = _retryHotkeyModifiers,
            RetryHotkeyVirtualKey = _retryHotkeyVirtualKey,
            PostActivationClipboardSettleDelay = TimeSpan.FromMilliseconds(settleDelayMs),
            EnableVisualEffects = VisualEffectsCheckBox.IsChecked == true,
            CheckUpdatesOnStartup = CheckUpdatesOnStartupCheckBox.IsChecked == true,
            UpdateChannel = updateChannel,
            PasteBindings = _pasteBindings,
        };
        _log?.Info(
            "hotkey.settings.saved",
            $"mainModifiers={(int)modifiers} mainVk=0x{(uint)virtualKey:X2} "
            + $"retryModifiers={(int)_retryHotkeyModifiers} retryVk=0x{_retryHotkeyVirtualKey:X2} "
            + $"hasRetry={hasRetryHotkey} updateChannel={updateChannel}");
        DialogResult = true;
    }

    private bool ApplyAutoStart()
    {
        var wanted = AutoStartCheckBox.IsChecked == true;
        if (wanted == _autoStartInitial)
        {
            return true;
        }

        try
        {
            _autoStart.SetEnabled(wanted);
            _autoStartInitial = wanted;
            return true;
        }
        catch (Exception exception) when (
            exception is InvalidOperationException or UnauthorizedAccessException
                or System.Security.SecurityException or System.IO.IOException)
        {
            ShowInfo($"开机自启动设置失败：{exception.Message}", "NMTools - 开机自启动");
            return false;
        }
    }

    private static IReadOnlyList<PasteMethodOption> CreatePasteMethodOptions()
    {
        return new[]
        {
            new PasteMethodOption(PasteMethod.ControlV, "Claude (Ctrl + V)"),
            new PasteMethodOption(PasteMethod.ControlShiftV, "通用终端 (Ctrl + Shift + V)"),
            new PasteMethodOption(PasteMethod.ShiftMiddleClick, "OpenCode (Shift + 鼠标中键)"),
            new PasteMethodOption(PasteMethod.EmacsYank, "Emacs (Ctrl + Y)"),
            new PasteMethodOption(PasteMethod.GvimRegisterPaste, "gVim (\"+p)"),
            new PasteMethodOption(PasteMethod.MiddleClick, "Terminal (鼠标中键)"),
            new PasteMethodOption(PasteMethod.ClipboardOnly, "仅复制到剪贴板"),
            new PasteMethodOption(PasteMethod.None, "不执行任何动作"),
        };
    }

    private static IReadOnlyList<UpdateChannelOption> CreateUpdateChannelOptions()
    {
        return new[]
        {
            new UpdateChannelOption(UpdateChannel.Stable, "稳定版"),
            new UpdateChannelOption(UpdateChannel.Beta, "抢先体验版"),
        };
    }

    private sealed record PasteMethodOption(PasteMethod Method, string DisplayName);

    private sealed record UpdateChannelOption(UpdateChannel Channel, string DisplayName);

    private static class NativeMethods
    {
        public const int WmNcLButtonDown = 0x00A1;
        public const int HtCaption = 2;

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern bool ReleaseCapture();

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern IntPtr SendMessage(IntPtr handle, int message, IntPtr wParam, IntPtr lParam);
    }
}
