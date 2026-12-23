using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using NMTools.App.Infrastructure;
using NMTools.App.Services;
using NMTools.Core;
using WpfBorder = System.Windows.Controls.Border;
using WpfButton = System.Windows.Controls.Button;
using WpfGrid = System.Windows.Controls.Grid;
using WpfTextBlock = System.Windows.Controls.TextBlock;

namespace NMTools.App.Views;

/// <summary>
/// Esc 取消时暂存在内存里的图片附件快照。只在当前进程内保留，不写磁盘、日志或诊断包。
/// </summary>
public sealed record InputImageDraft(
    string DataUri,
    string MimeType,
    int RawByteCount,
    string UserMessage,
    System.Windows.Media.Imaging.BitmapSource? Thumbnail);

public partial class InputWindow : Window
{
    private const double BubbleGap = 10;
    private const double ScreenEdgeMargin = 10;
    private const double WindowVisualMargin = 8;
    private const double MaxBubbleHeight = 420;
    private const int LogicalDpi = 96;
    // NX 剪贴板单次粘贴上限约 1 MiB 字符，多张图片合并提交会超过限制；
    // 暂时只允许一张图片，第二张明确拒绝，后续实现总预算分配后再放开。
    private const int MaxImageAttachments = 1;
    private const double AttachmentThumbnailSize = 56;
    private const int WmActivate = 0x0006;
    private const int WmSetFocus = 0x0007;
    private const int WmKillFocus = 0x0008;
    // rendered 后按优先级逐级投递探针，用来定位 UI 线程阻塞发生在哪个 Dispatcher 阶段。
    // input 之后插入最高优先级的 send 探针：若 send 也被延迟，说明 UI 线程处于同步阻塞；
    // 若 send 立即到达而 background 延迟，说明是更高优先级队列中的消息处理占住了线程。
    private static readonly (string Name, DispatcherPriority Priority)[] PostRenderProbes =
    [
        ("normal", DispatcherPriority.Normal),
        ("render", DispatcherPriority.Render),
        ("input", DispatcherPriority.Input),
        ("send", DispatcherPriority.Send),
        ("background", DispatcherPriority.Background),
        ("contextIdle", DispatcherPriority.ContextIdle),
        ("applicationIdle", DispatcherPriority.ApplicationIdle),
    ];
    private static readonly TimeSpan TipRotateInterval = TimeSpan.FromSeconds(12);
    private static readonly Duration TipFadeDuration = new(TimeSpan.FromMilliseconds(250));
    private static readonly Duration BubbleOpenFadeDuration = new(TimeSpan.FromMilliseconds(95));
    private static readonly System.Windows.Media.SolidColorBrush DefaultTipBrush =
        CreateFrozenBrush(148, 163, 184);
    private static readonly System.Windows.Media.SolidColorBrush RestoredDraftTipBrush =
        CreateFrozenBrush(37, 99, 235);
    private static readonly System.Windows.Media.SolidColorBrush ErrorBrush =
        CreateFrozenBrush(220, 38, 38);

    private readonly DispatcherTimer _tipTimer;
    private readonly IReadOnlyList<string> _tips = BubbleTips.CreateRotation();
    private readonly string _defaultPlaceholderText;
    private readonly System.Windows.Media.Brush _defaultPlaceholderBrush;
    private readonly ClipboardImageService _clipboardImageService;
    private int _tipIndex;
    private bool _showingRestoredDraftTip;
    private bool _showingStatusTip;
    private bool _placeholderNoticeActive;
    private bool _isSubmitting;
    private int _attachmentConversionsInProgress;
    private bool _isClosed;
    private readonly List<ImageAttachment> _attachments = [];
    private readonly ScreenPosition _bubbleAnchorPosition;
    private readonly PasteShortcutBindings _pasteBindings;
    private readonly int _maxInputLength;
    private readonly bool _enableAnimations;
    private readonly IDiagnosticLog? _log;
    private readonly long _triggerTimestamp;
    private readonly bool _isPrewarm;
    private long _renderedTimestamp;
    private long _lastProbeTimestamp;
    private HwndSource? _hwndSource;
    private bool _isPositioning;
    private bool _hasPositioned;
    private int _calculatedLeft;
    private bool _positionUpdatePending;
    private bool _isManuallyPositioned;

    public InputWindow(
        ScreenPosition bubbleAnchorPosition,
        PasteShortcutBindings? pasteBindings = null,
        int maxInputLength = InputBridgeOptions.DefaultMaxInputLength,
        string? initialText = null,
        bool enableAnimations = true,
        IDiagnosticLog? log = null,
        long triggerTimestamp = 0,
        bool isPrewarm = false,
        ClipboardImageService? clipboardImageService = null,
        IReadOnlyList<InputImageDraft>? initialImages = null)
    {
        _bubbleAnchorPosition = bubbleAnchorPosition;
        _pasteBindings = pasteBindings ?? new PasteShortcutBindings();
        _maxInputLength = Math.Clamp(maxInputLength, 1, ClipboardTextBudget.MaxCharacters);
        _enableAnimations = enableAnimations;
        _log = log;
        _triggerTimestamp = triggerTimestamp;
        _isPrewarm = isPrewarm;
        InitializeComponent();
        _clipboardImageService = clipboardImageService ?? new ClipboardImageService(_log);
        _defaultPlaceholderText = BuildPlaceholderText(_pasteBindings);
        _defaultPlaceholderBrush = PlaceholderText.Foreground;
        InputTextBox.MaxLength = _maxInputLength;
        PlaceholderText.Text = _defaultPlaceholderText;
        if (!string.IsNullOrEmpty(initialText))
        {
            InputTextBox.Text = initialText.Length > _maxInputLength
                ? initialText[.._maxInputLength]
                : initialText;
            _showingRestoredDraftTip = true;
            TipText.Text = "↺ 已保留上次未发送的内容（直接打字可覆盖）";
            TipText.Foreground = RestoredDraftTipBrush;
        }
        else
        {
            TipText.Text = _tips[_tipIndex];
            TipText.Foreground = DefaultTipBrush;
        }

        if (initialImages is { Count: > 0 })
        {
            RestoreImageDrafts(initialImages);
        }

        _tipTimer = new DispatcherTimer { Interval = TipRotateInterval };
        _tipTimer.Tick += OnTipTimerTick;
        SourceInitialized += OnBubbleSourceInitialized;
        ContentRendered += OnBubbleContentRendered;
        Loaded += OnLoaded;
        Activated += OnBubbleActivated;
        Deactivated += OnBubbleDeactivated;
        InputTextBox.GotKeyboardFocus += OnInputTextBoxGotKeyboardFocus;
        InputTextBox.LostKeyboardFocus += OnInputTextBoxLostKeyboardFocus;
        Closing += OnClosing;
        PreviewKeyDown += OnPreviewKeyDown;
        SizeChanged += OnSizeChanged;
        UpdateInputLengthConstraints();
    }

    private void LogBubbleStep(string step)
    {
        if (_log is null || _isPrewarm)
        {
            return;
        }

        var elapsedMilliseconds = _triggerTimestamp == 0
            ? 0
            : (long)Stopwatch.GetElapsedTime(_triggerTimestamp).TotalMilliseconds;
        _log.Info("bridge.bubble.step", $"step={step} elapsedMs={elapsedMilliseconds}");
    }

    private void OnBubbleSourceInitialized(object? sender, EventArgs e)
    {
        LogBubbleStep("sourceInitialized");
        if (_log is null || _isPrewarm)
        {
            return;
        }

        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        _hwndSource = HwndSource.FromHwnd(handle);
        _hwndSource?.AddHook(OnBubbleWndProc);
    }

    private void OnBubbleActivated(object? sender, EventArgs e)
    {
        LogBubbleEvent("bridge.bubble.event", "name=activated");
    }

    private void OnBubbleDeactivated(object? sender, EventArgs e)
    {
        LogBubbleEvent("bridge.bubble.event", "name=deactivated");
    }

    private void OnInputTextBoxGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        LogBubbleEvent("bridge.bubble.event", "name=textGotKeyboardFocus");
    }

    private void OnInputTextBoxLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        LogBubbleEvent("bridge.bubble.event", "name=textLostKeyboardFocus");
    }

    private IntPtr OnBubbleWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_log is null || _isPrewarm || _isClosed)
        {
            return IntPtr.Zero;
        }

        switch (msg)
        {
            case WmActivate:
                LogBubbleEvent(
                    "bridge.bubble.msg",
                    $"msg=WM_ACTIVATE state={DescribeActivationState(wParam)}");
                break;
            case WmSetFocus:
                LogBubbleEvent("bridge.bubble.msg", "msg=WM_SETFOCUS");
                break;
            case WmKillFocus:
                LogBubbleEvent("bridge.bubble.msg", "msg=WM_KILLFOCUS");
                break;
            default:
                var imeMessage = DescribeImeMessage(msg);
                if (imeMessage is not null)
                {
                    // IME 消息参数可能携带字符或组合文本，只记录消息名与时间。
                    LogBubbleEvent("bridge.bubble.msg", $"msg={imeMessage}");
                }
                break;
        }

        return IntPtr.Zero;
    }

    private static string DescribeActivationState(IntPtr wParam)
    {
        return ((long)wParam & 0xFFFF) switch
        {
            0 => "inactive",
            1 => "active",
            2 => "clickActive",
            _ => "other",
        };
    }

    private static string? DescribeImeMessage(int msg)
    {
        return msg switch
        {
            0x0281 => "WM_IME_SETCONTEXT",
            0x0282 => "WM_IME_NOTIFY",
            0x0283 => "WM_IME_CONTROL",
            0x0284 => "WM_IME_COMPOSITIONFULL",
            0x0285 => "WM_IME_SELECT",
            0x0286 => "WM_IME_CHAR",
            0x010D => "WM_IME_STARTCOMPOSITION",
            0x010E => "WM_IME_ENDCOMPOSITION",
            0x010F => "WM_IME_COMPOSITION",
            _ => null,
        };
    }

    private void LogBubbleEvent(string eventName, string detail)
    {
        if (_log is null || _isPrewarm || _isClosed)
        {
            return;
        }

        var elapsedMilliseconds = _triggerTimestamp == 0
            ? 0
            : (long)Stopwatch.GetElapsedTime(_triggerTimestamp).TotalMilliseconds;
        if (_renderedTimestamp == 0)
        {
            _log.Info(eventName, $"{detail} elapsedMs={elapsedMilliseconds}");
            return;
        }

        var sinceRenderedMilliseconds =
            (long)Stopwatch.GetElapsedTime(_renderedTimestamp).TotalMilliseconds;
        _log.Info(
            eventName,
            $"{detail} elapsedMs={elapsedMilliseconds} sinceRenderedMs={sinceRenderedMilliseconds}");
    }

    private void OnBubbleContentRendered(object? sender, EventArgs e)
    {
        LogBubbleStep("rendered");
        ContentRendered -= OnBubbleContentRendered;
        if (_log is null || _isPrewarm || _isClosed)
        {
            return;
        }

        _renderedTimestamp = Stopwatch.GetTimestamp();
        _lastProbeTimestamp = _renderedTimestamp;
        SchedulePostRenderProbe(0);
    }

    private void SchedulePostRenderProbe(int index)
    {
        if (index < 0 || index >= PostRenderProbes.Length || _isClosed)
        {
            return;
        }

        var probe = PostRenderProbes[index];
        Dispatcher.BeginInvoke(
            probe.Priority,
            new Action(() =>
            {
                if (_isClosed)
                {
                    return;
                }

                var now = Stopwatch.GetTimestamp();
                var elapsedMilliseconds = _triggerTimestamp == 0
                    ? 0
                    : (long)Stopwatch.GetElapsedTime(_triggerTimestamp, now).TotalMilliseconds;
                var sinceRenderedMilliseconds = _renderedTimestamp == 0
                    ? 0
                    : (long)Stopwatch.GetElapsedTime(_renderedTimestamp, now).TotalMilliseconds;
                var deltaMilliseconds = _lastProbeTimestamp == 0
                    ? sinceRenderedMilliseconds
                    : (long)Stopwatch.GetElapsedTime(_lastProbeTimestamp, now).TotalMilliseconds;
                _log?.Info(
                    "bridge.bubble.probe",
                    $"priority={probe.Name} elapsedMs={elapsedMilliseconds} "
                    + $"sinceRenderedMs={sinceRenderedMilliseconds} deltaMs={deltaMilliseconds}");
                _lastProbeTimestamp = now;
                if (index + 1 < PostRenderProbes.Length)
                {
                    SchedulePostRenderProbe(index + 1);
                }
            }));
    }

    public string EnteredText => InputTextBox.Text;

    /// <summary>
    /// 真正提交给远程的文本：用户输入 + 已添加图片的单行 Data URI。
    /// EnteredText 只返回输入框文字；取消时图片以独立的内存草稿由 RemainingImageDrafts 返回。
    /// </summary>
    public string SubmissionText { get; private set; } = string.Empty;

    /// <summary>
    /// 气泡关闭瞬间仍保留的图片附件快照，供调用方在 Esc 取消时暂存到内存。
    /// 成功提交时调用方应丢弃；不写磁盘、日志或诊断包。
    /// </summary>
    public IReadOnlyList<InputImageDraft> RemainingImageDrafts { get; private set; } = [];

    public bool WasSubmitted { get; private set; }

    public PasteShortcutAction? SelectedPasteAction { get; private set; }

    public void FocusInput(bool selectAll = false)
    {
        if (!IsVisible)
        {
            return;
        }

        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (handle != IntPtr.Zero)
        {
            NativeMethods.SetForegroundWindow(handle);
        }

        Activate();
        InputTextBox.Focus();
        Keyboard.Focus(InputTextBox);
        if (selectAll && !string.IsNullOrEmpty(InputTextBox.Text))
        {
            InputTextBox.SelectAll();
        }
        else
        {
            InputTextBox.CaretIndex = InputTextBox.Text.Length;
        }
    }

    private void OnTipTimerTick(object? sender, EventArgs e)
    {
        if (FooterRow.Visibility != Visibility.Visible)
        {
            return;
        }

        _showingStatusTip = false;
        if (!_enableAnimations)
        {
            _showingRestoredDraftTip = false;
            TipText.Foreground = DefaultTipBrush;
            _tipIndex = (_tipIndex + 1) % _tips.Count;
            TipText.Text = _tips[_tipIndex];
            return;
        }

        var fadeOut = new DoubleAnimation(0, TipFadeDuration);
        fadeOut.Completed += (_, _) =>
        {
            _showingRestoredDraftTip = false;
            TipText.Foreground = DefaultTipBrush;
            _tipIndex = (_tipIndex + 1) % _tips.Count;
            TipText.Text = _tips[_tipIndex];
            TipText.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TipFadeDuration));
        };
        TipText.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_isPrewarm)
        {
            // 预热只走一遍真实窗口的创建/布局/渲染路径，不启动提示轮换、不定位、不抢焦点。
            return;
        }

        LogBubbleStep("loaded");
        _tipTimer.Start();
        UpdatePlaceholder();
        Dispatcher.BeginInvoke(
            DispatcherPriority.Loaded,
            new Action(() =>
            {
                PositionBubble();
                LogBubbleStep("positioned");
                if (_enableAnimations)
                {
                    BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, BubbleOpenFadeDuration));
                }
                else
                {
                    Opacity = 1;
                }

                ActivateInput();
                LogBubbleStep("activated");
            }));
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _isClosed = true;
        _tipTimer.Stop();
        _tipTimer.Tick -= OnTipTimerTick;
        SourceInitialized -= OnBubbleSourceInitialized;
        ContentRendered -= OnBubbleContentRendered;
        Loaded -= OnLoaded;
        Activated -= OnBubbleActivated;
        Deactivated -= OnBubbleDeactivated;
        InputTextBox.GotKeyboardFocus -= OnInputTextBoxGotKeyboardFocus;
        InputTextBox.LostKeyboardFocus -= OnInputTextBoxLostKeyboardFocus;
        if (_hwndSource is not null)
        {
            _hwndSource.RemoveHook(OnBubbleWndProc);
            _hwndSource = null;
        }

        Closing -= OnClosing;
        PreviewKeyDown -= OnPreviewKeyDown;
        SizeChanged -= OnSizeChanged;
        RemainingImageDrafts = _attachments
            .Where(item => !item.IsRemoved && !string.IsNullOrEmpty(item.DataUri))
            .Select(item => new InputImageDraft(
                item.DataUri!,
                item.MimeType,
                item.RawByteCount,
                item.UserMessage,
                item.Thumbnail))
            .ToArray();
        foreach (var item in _attachments.ToArray())
        {
            DetachAttachmentEvents(item);
            item.CancelAndClear();
        }

        _attachments.Clear();
        AttachmentsPanel.Children.Clear();
    }

    private void OnPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.ImeProcessed)
        {
            return;
        }

        if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (_isSubmitting || e.IsRepeat)
            {
                e.Handled = true;
                return;
            }

            var capture = _clipboardImageService.CaptureForPaste();
            if (capture.Status == ClipboardImageCaptureStatus.NoImage)
            {
                // 文本剪贴板保持 WPF TextBox 原有粘贴行为。
                return;
            }

            e.Handled = true;
            if (capture.Status == ClipboardImageCaptureStatus.Failed)
            {
                ShowBubbleNotice(
                    capture.ErrorCode == "clipboardBusy" ? "剪贴板被占用，请稍后重试" : "读取剪贴板图片失败",
                    isError: true);
                return;
            }

            AddImageAttachment(capture);
            return;
        }

        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            e.Handled = true;
            return;
        }

        var shortcutAction = ResolveShortcutAction(e.Key, Keyboard.Modifiers);
        if (shortcutAction is not null)
        {
            e.Handled = true;
            _ = SubmitAsync(shortcutAction.Value);
        }
    }

    private void AddImageAttachment(ClipboardImageCapture capture)
    {
        if (_isClosed)
        {
            return;
        }

        if (_attachments.Count >= MaxImageAttachments)
        {
            ShowBubbleNotice("一次只能添加 1 张图片，请先移除当前图片", isError: true);
            return;
        }

        var imageBudget = ClipboardTextBudget.GetImageCharacterBudget(InputTextBox.Text.Length);
        if (imageBudget < 64)
        {
            ShowBubbleNotice("当前文字已接近 1 MiB 字符上限，无法再添加图片，请缩短文字", isError: true);
            return;
        }

        var item = new ImageAttachment
        {
            Capture = capture,
            EncodedCharacterBudget = imageBudget,
        };
        CreateAttachmentCard(item);
        _attachments.Add(item);
        AttachmentsPanel.Children.Add(item.Card);
        AttachmentsScrollViewer.Visibility = Visibility.Visible;
        ShowBubbleNotice("正在转换图片为 Base64…", isError: false);
        _attachmentConversionsInProgress++;
        UpdateInputLengthConstraints();
        RequestBubblePosition();
        Dispatcher.BeginInvoke(
            DispatcherPriority.Loaded,
            new Action(() => AttachmentsScrollViewer.ScrollToRightEnd()));
        item.ConversionTask = RunAttachmentConversionAsync(item, capture);
    }

    private async Task RunAttachmentConversionAsync(ImageAttachment item, ClipboardImageCapture capture)
    {
        try
        {
            var result = await _clipboardImageService.ConvertToDataUriAsync(
                capture,
                item.Cancellation.Token,
                item.EncodedCharacterBudget);
            if (item.IsRemoved || _isClosed)
            {
                return;
            }

            if (!result.Succeeded || string.IsNullOrEmpty(result.DataUri))
            {
                var failureMessage = result.ErrorCode == ImageDataUri.ErrorTooLarge
                    && item.EncodedCharacterBudget < ClipboardTextBudget.MaxCharacters
                        ? "当前文字较长，图片无法压缩到剩余 1 MiB 字符额度内，请缩短文字后重试"
                        : result.UserMessage;
                RemoveAttachment(item, resetPlaceholder: false);
                ShowBubbleNotice(failureMessage, isError: true);
                return;
            }

            item.DataUri = result.DataUri;
            item.MimeType = result.MimeType;
            item.RawByteCount = result.RawByteCount;
            ApplyAttachmentReady(item, result);
            var message = string.IsNullOrEmpty(InputTextBox.Text)
                ? $"{result.UserMessage}，按 Enter 发送"
                : result.UserMessage;
            ShowBubbleNotice(message, isError: false);
        }
        catch (OperationCanceledException)
        {
            // 用户点击 X 或关闭气泡时取消；不再更新界面。
        }
        catch (Exception exception)
        {
            if (item.IsRemoved || _isClosed)
            {
                return;
            }

            RemoveAttachment(item, resetPlaceholder: false);
            ShowBubbleNotice("图片处理失败", isError: true);
            _log?.Warn(
                "clipboard.image.failed",
                $"source=ui reason=attachFailed error={exception.GetType().Name} hr=0x{exception.HResult:X8}");
        }
        finally
        {
            item.Capture = null;
            item.DisposeCancellation();
            _attachmentConversionsInProgress = Math.Max(0, _attachmentConversionsInProgress - 1);
            if (!_isClosed)
            {
                UpdateInputLengthConstraints();
            }
        }
    }

    private void CreateAttachmentCard(ImageAttachment item)
    {
        var placeholder = new WpfTextBlock
        {
            Text = "图片",
            FontSize = 11,
            Foreground = DefaultTipBrush,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = System.Windows.VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        var statusText = new WpfTextBlock
        {
            Text = "转换中",
            FontSize = 10,
            Foreground = System.Windows.Media.Brushes.White,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = System.Windows.VerticalAlignment.Center,
        };
        var statusOverlay = new WpfBorder
        {
            Background = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromArgb(150, 15, 23, 42)),
            CornerRadius = new CornerRadius(10),
            Child = statusText,
            IsHitTestVisible = false,
        };
        var removeButton = new WpfButton
        {
            Content = "×",
            Style = (Style)FindResource("AttachmentRemoveButtonStyle"),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            VerticalAlignment = System.Windows.VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 2, 0),
            Visibility = Visibility.Collapsed,
            ToolTip = "移除图片",
            Tag = item,
        };
        removeButton.Click += OnRemoveAttachmentClick;

        var grid = new WpfGrid();
        grid.Children.Add(placeholder);
        grid.Children.Add(statusOverlay);
        grid.Children.Add(removeButton);

        var card = new WpfBorder
        {
            Width = AttachmentThumbnailSize,
            Height = AttachmentThumbnailSize,
            CornerRadius = new CornerRadius(10),
            Background = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(241, 245, 249)),
            BorderBrush = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(203, 213, 225)),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 6, 0),
            ClipToBounds = true,
            Child = grid,
            Tag = item,
        };
        card.MouseEnter += OnAttachmentMouseEnter;
        card.MouseLeave += OnAttachmentMouseLeave;

        item.Card = card;
        item.RemoveButton = removeButton;
        item.StatusOverlay = statusOverlay;
        item.PlaceholderText = placeholder;
    }

    private void ApplyAttachmentReady(ImageAttachment item, ClipboardImageConversionResult result)
    {
        item.Thumbnail = result.Thumbnail;
        item.UserMessage = result.UserMessage;
        ApplyAttachmentVisual(item);
    }

    private void ApplyAttachmentVisual(ImageAttachment item)
    {
        item.StatusOverlay.Visibility = Visibility.Collapsed;
        if (item.Thumbnail is not null)
        {
            var brush = new System.Windows.Media.ImageBrush(item.Thumbnail)
            {
                Stretch = System.Windows.Media.Stretch.UniformToFill,
            };
            brush.Freeze();
            item.Card.Background = brush;
            item.PlaceholderText.Visibility = Visibility.Collapsed;
        }
        else
        {
            var slash = item.MimeType.IndexOf('/');
            item.PlaceholderText.Text = slash >= 0 && slash < item.MimeType.Length - 1
                ? item.MimeType[(slash + 1)..].ToUpperInvariant()
                : "IMG";
        }

        item.Card.ToolTip = item.UserMessage;
    }

    private void RestoreImageDrafts(IReadOnlyList<InputImageDraft> drafts)
    {
        foreach (var draft in drafts.Take(MaxImageAttachments))
        {
            if (string.IsNullOrEmpty(draft.DataUri))
            {
                continue;
            }

            var item = new ImageAttachment
            {
                DataUri = draft.DataUri,
                MimeType = draft.MimeType,
                RawByteCount = draft.RawByteCount,
                UserMessage = draft.UserMessage,
                Thumbnail = draft.Thumbnail,
            };
            CreateAttachmentCard(item);
            ApplyAttachmentVisual(item);
            _attachments.Add(item);
            AttachmentsPanel.Children.Add(item.Card);
        }

        if (_attachments.Count == 0)
        {
            return;
        }

        AttachmentsScrollViewer.Visibility = Visibility.Visible;
        if (string.IsNullOrEmpty(InputTextBox.Text))
        {
            _placeholderNoticeActive = true;
            PlaceholderText.Text = $"↺ 已保留上次未发送的 {_attachments.Count} 张图片，可直接发送";
            PlaceholderText.Foreground = RestoredDraftTipBrush;
        }
        else
        {
            _showingRestoredDraftTip = true;
            TipText.Text = $"↺ 已保留上次未发送的内容（含 {_attachments.Count} 张图片）";
            TipText.Foreground = RestoredDraftTipBrush;
        }
    }

    private void OnAttachmentMouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (sender is WpfBorder { Tag: ImageAttachment item } && !item.IsRemoved)
        {
            item.RemoveButton.Visibility = Visibility.Visible;
        }
    }

    private void OnAttachmentMouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (sender is WpfBorder { Tag: ImageAttachment item })
        {
            item.RemoveButton.Visibility = Visibility.Collapsed;
        }
    }

    private void OnRemoveAttachmentClick(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton { Tag: ImageAttachment item })
        {
            RemoveAttachment(item, resetPlaceholder: true);
        }
    }

    private void RemoveAttachment(ImageAttachment item, bool resetPlaceholder)
    {
        if (!_attachments.Remove(item))
        {
            return;
        }

        DetachAttachmentEvents(item);
        item.Card.Background = null;
        item.Card.Child = null;
        item.CancelAndClear();
        AttachmentsPanel.Children.Remove(item.Card);
        if (AttachmentsPanel.Children.Count == 0)
        {
            AttachmentsScrollViewer.Visibility = Visibility.Collapsed;
        }

        if (resetPlaceholder)
        {
            if (string.IsNullOrEmpty(InputTextBox.Text))
            {
                ResetPlaceholderNotice();
            }

            if (_showingStatusTip)
            {
                _showingStatusTip = false;
                TipText.Foreground = DefaultTipBrush;
                TipText.Text = _tips[_tipIndex];
            }
        }

        _log?.Info("clipboard.image.removed", $"remaining={_attachments.Count}");
        UpdateInputLengthConstraints();
        RequestBubblePosition();
    }

    private void DetachAttachmentEvents(ImageAttachment item)
    {
        item.Card.MouseEnter -= OnAttachmentMouseEnter;
        item.Card.MouseLeave -= OnAttachmentMouseLeave;
        item.RemoveButton.Click -= OnRemoveAttachmentClick;
    }

    private void ResetPlaceholderNotice()
    {
        if (!_placeholderNoticeActive)
        {
            return;
        }

        _placeholderNoticeActive = false;
        PlaceholderText.Text = _defaultPlaceholderText;
        PlaceholderText.Foreground = _defaultPlaceholderBrush;
    }

    private void ShowBubbleNotice(string message, bool isError)
    {
        if (_isPrewarm)
        {
            return;
        }

        if (string.IsNullOrEmpty(InputTextBox.Text))
        {
            _placeholderNoticeActive = true;
            PlaceholderText.Text = message;
            PlaceholderText.Foreground = isError ? ErrorBrush : RestoredDraftTipBrush;
            return;
        }

        _showingStatusTip = true;
        TipText.Text = message;
        TipText.Foreground = isError ? ErrorBrush : RestoredDraftTipBrush;
    }

    private PasteShortcutAction? ResolveShortcutAction(Key key, ModifierKeys modifiers)
    {
        var virtualKey = KeyInterop.VirtualKeyFromKey(key);
        if (virtualKey <= 0)
        {
            return null;
        }

        return _pasteBindings.Resolve(
            new PasteShortcut(modifiers.ToHotkeyModifiers(), (uint)virtualKey));
    }

    private void OnTextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        ResetPlaceholderNotice();

        if (_showingStatusTip)
        {
            _showingStatusTip = false;
            TipText.Foreground = DefaultTipBrush;
            TipText.Text = _tips[_tipIndex];
        }

        if (_showingRestoredDraftTip)
        {
            _showingRestoredDraftTip = false;
            TipText.Foreground = DefaultTipBrush;
            TipText.Text = _tips[_tipIndex];
        }

        UpdatePlaceholder();
        if (!_isManuallyPositioned)
        {
            RequestBubblePosition();
        }
    }

    private void OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Alt)
        {
            return;
        }

        try
        {
            _isManuallyPositioned = true;
            DragMove();
            e.Handled = true;
        }
        catch (InvalidOperationException)
        {
            // 窗口关闭或鼠标状态变化时，DragMove 可能无法启动；不影响输入流程。
        }
    }

    private async Task SubmitAsync(PasteShortcutAction action)
    {
        if (_isSubmitting || _isClosed)
        {
            return;
        }

        if (string.IsNullOrEmpty(InputTextBox.Text) && _attachments.Count == 0)
        {
            return;
        }

        _isSubmitting = true;
        UpdateInputLengthConstraints();
        try
        {
            if (_attachments.Any(item => !item.IsRemoved && string.IsNullOrEmpty(item.DataUri)))
            {
                ShowBubbleNotice("正在转换图片为 Base64…", isError: false);
            }

            var tasks = _attachments
                .Select(item => item.ConversionTask)
                .Where(task => task is not null)
                .Cast<Task>()
                .ToArray();
            if (tasks.Length > 0)
            {
                await Task.WhenAll(tasks);
            }

            if (_isClosed)
            {
                return;
            }

            var dataUris = _attachments
                .Where(item => !item.IsRemoved && !string.IsNullOrEmpty(item.DataUri))
                .Select(item => item.DataUri!)
                .ToList();
            var text = InputTextBox.Text;
            if (string.IsNullOrEmpty(text) && dataUris.Count == 0)
            {
                return;
            }

            var submissionText = SubmissionTextComposer.Compose(text, dataUris);
            if (submissionText.Length > ClipboardTextBudget.MaxCharacters)
            {
                ShowBubbleNotice(
                    $"文字和图片合计超过 {ClipboardTextBudget.MaxCharacters} 字符上限，请缩短文字或移除图片",
                    isError: true);
                return;
            }

            SubmissionText = submissionText;
            SelectedPasteAction = action;
            WasSubmitted = true;
            DialogResult = true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            if (!_isClosed)
            {
                ShowBubbleNotice("提交失败，请重试", isError: true);
            }

            _log?.Warn(
                "clipboard.image.failed",
                $"source=submit reason=submitFailed error={exception.GetType().Name} hr=0x{exception.HResult:X8}");
        }
        finally
        {
            _isSubmitting = false;
            if (!_isClosed)
            {
                UpdateInputLengthConstraints();
            }
        }
    }

    private void UpdateInputLengthConstraints()
    {
        var readyImage = _attachments.FirstOrDefault(item => !item.IsRemoved && !string.IsNullOrEmpty(item.DataUri));
        if (readyImage is not null && !string.IsNullOrEmpty(readyImage.DataUri))
        {
            var capacity = Math.Min(
                _maxInputLength,
                ClipboardTextBudget.GetTextCapacityWithImage(readyImage.DataUri.Length));
            InputTextBox.MaxLength = Math.Max(1, capacity);
            InputTextBox.IsReadOnly = _isSubmitting || _attachmentConversionsInProgress > 0 || capacity <= 0;
            return;
        }

        InputTextBox.MaxLength = _maxInputLength;
        InputTextBox.IsReadOnly = _isSubmitting || _attachmentConversionsInProgress > 0;
    }

    private void ActivateInput()
    {
        FocusInput(selectAll: !string.IsNullOrEmpty(InputTextBox.Text));
    }

    private void UpdatePlaceholder()
    {
        var hasText = !string.IsNullOrEmpty(InputTextBox.Text);
        PlaceholderText.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;

        if (hasText)
        {
            var text = InputTextBox.Text;
            var lineCount = InputTextBox.LineCount;
            CharCountText.Text = lineCount > 1
                ? $"{text.Length} 字 · {lineCount} 行"
                : $"{text.Length} 字";
            FooterRow.Visibility = Visibility.Visible;
        }
        else
        {
            FooterRow.Visibility = Visibility.Collapsed;
        }
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_hasPositioned && !_isManuallyPositioned && (e.WidthChanged || e.HeightChanged))
        {
            RequestBubblePosition();
        }
    }

    private void RequestBubblePosition()
    {
        if (_positionUpdatePending)
        {
            return;
        }

        _positionUpdatePending = true;
        Dispatcher.BeginInvoke(
            DispatcherPriority.Loaded,
            new Action(() =>
            {
                _positionUpdatePending = false;
                PositionBubble();
            }));
    }

    private void PositionBubble()
    {
        if (!IsLoaded || _isPositioning || ActualWidth <= 0 || ActualHeight <= 0)
        {
            return;
        }

        _isPositioning = true;
        try
        {
            // Win32 鼠标/工作区坐标是屏幕像素，WPF 窗口位置是 DIP。
            var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (handle == IntPtr.Zero)
            {
                return;
            }

            // 应用启用 PerMonitorV2 后，Win32 屏幕坐标与当前 WPF HWND 的设备坐标一致，
            // SetWindowPos 可以直接使用屏幕像素；WPF 的尺寸仍以 DIP 表示。
            var dpi = NativeMethods.GetDpiForWindow(handle);
            var scale = (dpi is >= 96 and <= 768 ? dpi : LogicalDpi) / (double)LogicalDpi;
            var workArea = GetWorkArea(_bubbleAnchorPosition);

            MaxWidth = Math.Max(
                MinWidth,
                Math.Min(620, workArea.Width / scale - ScreenEdgeMargin * 2));
            MaxHeight = Math.Max(
                MinHeight,
                Math.Min(MaxBubbleHeight, workArea.Height / scale - ScreenEdgeMargin * 2));

            if (!NativeMethods.GetWindowRect(handle, out var windowRect))
            {
                return;
            }

            var windowWidth = windowRect.Right - windowRect.Left;
            var windowHeight = windowRect.Bottom - windowRect.Top;
            var attachmentOffset = GetAttachmentOffsetPixels(scale);
            var bubbleHeight = Math.Max(1, windowHeight - attachmentOffset);
            var edgeMargin = (int)Math.Round(ScreenEdgeMargin * scale);
            var visualMargin = (int)Math.Round(WindowVisualMargin * scale);
            var gap = (int)Math.Round(BubbleGap * scale);

            var workLeft = (int)Math.Round(workArea.Left);
            var workTop = (int)Math.Round(workArea.Top);
            var workRight = (int)Math.Round(workArea.Right);
            var workBottom = (int)Math.Round(workArea.Bottom);

            // 初次定位计算 X 轴位置，后续增高保持水平位置锁定，避免多显示器 DPI 舍入引起水平微小抖动
            if (!_hasPositioned)
            {
                var left = _bubbleAnchorPosition.X - visualMargin;
                _calculatedLeft = Math.Clamp(left, workLeft + edgeMargin, workRight - windowWidth - edgeMargin);
            }

            var belowTop = _bubbleAnchorPosition.Y + gap;
            var aboveTop = _bubbleAnchorPosition.Y - gap - bubbleHeight;
            var belowAvailable = workBottom - belowTop - edgeMargin;
            var aboveAvailable = _bubbleAnchorPosition.Y - workTop - gap - edgeMargin;
            var top = belowAvailable >= bubbleHeight || belowAvailable >= aboveAvailable
                ? belowTop
                : aboveTop;
            top = Math.Clamp(top, workTop + edgeMargin, workBottom - bubbleHeight - edgeMargin);

            // 图片附件在气泡上方：窗口整体向上多占 attachmentOffset，使气泡本体仍贴着原锚点。
            var windowTop = top - attachmentOffset;
            var maxWindowTop = Math.Max(workTop + edgeMargin, workBottom - windowHeight - edgeMargin);
            windowTop = Math.Clamp(windowTop, workTop + edgeMargin, maxWindowTop);

            NativeMethods.SetWindowPos(
                handle,
                IntPtr.Zero,
                _calculatedLeft,
                windowTop,
                0,
                0,
                NativeMethods.SetWindowPosNoSize
                    | NativeMethods.SetWindowPosNoActivate
                    | NativeMethods.SetWindowPosNoZOrder);
            _hasPositioned = true;
        }
        finally
        {
            _isPositioning = false;
        }
    }

    private void OnAttachmentsPreviewMouseWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
    {
        if (AttachmentsScrollViewer.ScrollableWidth <= 0)
        {
            return;
        }

        AttachmentsScrollViewer.ScrollToHorizontalOffset(
            AttachmentsScrollViewer.HorizontalOffset - e.Delta / 3.0);
        e.Handled = true;
    }

    private int GetAttachmentOffsetPixels(double scale)
    {
        if (AttachmentsScrollViewer.Visibility != Visibility.Visible
            || AttachmentsScrollViewer.ActualHeight <= 0)
        {
            return 0;
        }

        var offset = AttachmentsScrollViewer.ActualHeight
            + AttachmentsScrollViewer.Margin.Top
            + AttachmentsScrollViewer.Margin.Bottom;
        return (int)Math.Round(offset * scale);
    }

    private sealed class ImageAttachment
    {
        private bool _cancellationDisposed;

        public ClipboardImageCapture? Capture { get; set; }

        public CancellationTokenSource Cancellation { get; } = new();

        public Task? ConversionTask { get; set; }

        public string? DataUri { get; set; }

        public string MimeType { get; set; } = string.Empty;

        public int RawByteCount { get; set; }

        public int EncodedCharacterBudget { get; set; } = ClipboardTextBudget.MaxCharacters;

        public string UserMessage { get; set; } = string.Empty;

        public System.Windows.Media.Imaging.BitmapSource? Thumbnail { get; set; }

        public bool IsRemoved { get; private set; }

        public WpfBorder Card { get; set; } = null!;

        public WpfButton RemoveButton { get; set; } = null!;

        public WpfBorder StatusOverlay { get; set; } = null!;

        public WpfTextBlock PlaceholderText { get; set; } = null!;

        public void CancelAndClear()
        {
            IsRemoved = true;
            DataUri = null;
            Capture = null;
            MimeType = string.Empty;
            RawByteCount = 0;
            UserMessage = string.Empty;
            Thumbnail = null;
            if (!_cancellationDisposed)
            {
                try
                {
                    Cancellation.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            if (ConversionTask is null || ConversionTask.IsCompleted)
            {
                DisposeCancellation();
            }
        }

        public void DisposeCancellation()
        {
            if (_cancellationDisposed)
            {
                return;
            }

            _cancellationDisposed = true;
            Cancellation.Dispose();
        }
    }

    private static System.Windows.Media.SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static string BuildPlaceholderText(PasteShortcutBindings bindings)
    {
        var primary = bindings.Enter.Shortcut is not null && bindings.Enter.Method != PasteMethod.None
            ? $"{HotkeyFormatter.Format(bindings.Enter.Shortcut)} 发送"
            : "快捷键发送";
        return $"输入文字… {primary} · Shift+Enter换行 · Esc取消 · Alt+拖拽";
    }

    private static Rect GetWorkArea(ScreenPosition position)
    {
        var point = new System.Drawing.Point(position.X, position.Y);
        var screen = System.Windows.Forms.Screen.FromPoint(point);
        return new Rect(
            screen.WorkingArea.Left,
            screen.WorkingArea.Top,
            screen.WorkingArea.Width,
            screen.WorkingArea.Height);
    }

    private static class NativeMethods
    {
        public const uint SetWindowPosNoSize = 0x0001;
        public const uint SetWindowPosNoMove = 0x0002;
        public const uint SetWindowPosNoZOrder = 0x0004;
        public const uint SetWindowPosNoActivate = 0x0010;

        [DllImport("user32.dll")]
        public static extern uint GetDpiForWindow(IntPtr handle);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetForegroundWindow(IntPtr handle);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetWindowRect(IntPtr handle, out WindowRect rect);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetWindowPos(
            IntPtr handle,
            IntPtr insertAfter,
            int x,
            int y,
            int width,
            int height,
            uint flags);

        [StructLayout(LayoutKind.Sequential)]
        public struct WindowRect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }
    }
}
