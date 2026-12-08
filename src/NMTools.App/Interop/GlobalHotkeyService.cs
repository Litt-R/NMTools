using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using NMTools.App.Infrastructure;
using NMTools.Core;

namespace NMTools.App.Interop;

/// <summary>
/// 使用 Win32 RegisterHotKey 接收系统级快捷键。
/// </summary>
public sealed class GlobalHotkeyService : IHotkeyService
{
    private const int HotkeyId = 1;
    private const int RetryHotkeyId = 2;
    private const int WmHotkey = 0x0312;

    // MOD_NOREPEAT：按住热键时不重复发送 WM_HOTKEY。没有它时 Ctrl+V 这类常用键
    // 按住会按键盘重复率连续触发重试流程，表现为“一直停不下来”。
    private const uint ModNoRepeat = 0x4000;

    private readonly HwndSource _source;
    private readonly IDiagnosticLog? _log;
    private readonly IHotkeyRegistrar _registrar;
    private bool _registered;
    private bool _retryRegistered;
    private bool _disposed;

    public GlobalHotkeyService(
        HwndSource source,
        IDiagnosticLog? log = null,
        IHotkeyRegistrar? registrar = null)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _log = log;
        _registrar = registrar ?? Win32HotkeyRegistrar.Instance;
        _source.AddHook(WindowMessageHook);
    }

    public event EventHandler? HotkeyPressed;

    public event EventHandler? RetryHotkeyPressed;

    /// <summary>
    /// 主快捷键当前是否注册。设置窗口打开期间会临时注销热键，
    /// 关闭后据此判断是否还需要恢复。
    /// </summary>
    public bool IsMainHotkeyRegistered => _registered;

    public bool Register(InputBridgeOptions options) => Register(options, "runtime");

    /// <summary>
    /// 注册全局快捷键。<paramref name="stage"/> 标明这次注册发生在启动、设置保存还是回滚，
    /// 写进诊断日志用于区分“开机时就失败”和“改设置后才失败”。
    /// </summary>
    public bool Register(InputBridgeOptions options, string stage)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(options);

        if (_registered || _retryRegistered)
        {
            throw new InvalidOperationException(
                "快捷键已经注册，请先注销当前快捷键后再注册新的组合键。");
        }

        if (!HotkeyValidation.IsValidGlobalHotkey(options.HotkeyModifiers, options.HotkeyVirtualKey))
        {
            throw new InvalidOperationException(
                "快捷键必须包含至少一个修饰键，并且主按键必须是有效的 Windows 按键。");
        }

        if (!HotkeyValidation.IsValidOptionalGlobalHotkey(options.RetryHotkeyModifiers, options.RetryHotkeyVirtualKey))
        {
            throw new InvalidOperationException(
                "重试粘贴快捷键必须包含至少一个修饰键，并且主按键必须是有效的 Windows 按键。");
        }

        // 旧配置可能已经把 Ctrl+V 之类保存成全局热键。启动时必须拒绝主快捷键，
        // 否则每次系统粘贴都会被 NMTools 截获，甚至与粘贴动作形成死循环。
        if (HotkeySafety.TryDescribeUnsafe(
                options.HotkeyModifiers,
                options.HotkeyVirtualKey,
                out var unsafeMainMessage))
        {
            _log?.Error("hotkey.register.unsafe", $"stage={stage} kind=main");
            throw new InvalidOperationException(unsafeMainMessage);
        }

        if (options.HasRetryHotkey
            && options.HotkeyModifiers == options.RetryHotkeyModifiers
            && options.HotkeyVirtualKey == options.RetryHotkeyVirtualKey)
        {
            throw new InvalidOperationException(
                "重试粘贴快捷键不能与唤起气泡的触发快捷键相同。");
        }

        var modifiers = (uint)options.HotkeyModifiers;
        if (!_registrar.Register(_source.Handle, HotkeyId, modifiers | ModNoRepeat, options.HotkeyVirtualKey))
        {
            var error = new Win32Exception(Marshal.GetLastWin32Error());
            _log?.Error(
                "hotkey.register.failed",
                $"stage={stage} kind=main error={error.NativeErrorCode} "
                + $"modifiers={(int)options.HotkeyModifiers} vk=0x{options.HotkeyVirtualKey:X2}");
            throw new InvalidOperationException(
                $"无法注册全局快捷键 {HotkeyFormatter.Format(new PasteShortcut(options.HotkeyModifiers, options.HotkeyVirtualKey))}"
                + $"（错误 {error.NativeErrorCode}：{error.Message}）。请更换快捷键。",
                error);
        }

        _registered = true;

        if (options.HasRetryHotkey)
        {
            // 重试键同样不能在启动时接受旧配置里的 Ctrl+V。它是可选项，跳过注册
            // 并保留已经成功的主快捷键，由调用方提示用户更换或清空。
            if (HotkeySafety.TryDescribeUnsafe(
                    options.RetryHotkeyModifiers,
                    options.RetryHotkeyVirtualKey,
                    out _))
            {
                _log?.Warn("hotkey.register.unsafe", $"stage={stage} kind=retry");
                return false;
            }

            var retryModifiers = (uint)options.RetryHotkeyModifiers;
            if (!_registrar.Register(_source.Handle, RetryHotkeyId, retryModifiers | ModNoRepeat, options.RetryHotkeyVirtualKey))
            {
                var error = new Win32Exception(Marshal.GetLastWin32Error());
                _log?.Error(
                    "hotkey.register.failed",
                    $"stage={stage} kind=retry error={error.NativeErrorCode} "
                    + $"modifiers={(int)options.RetryHotkeyModifiers} vk=0x{options.RetryHotkeyVirtualKey:X2}");

                // 重试快捷键是可选功能：注册失败不能连带把已经注册成功的唤起快捷键
                // 一起注销。否则一个被 NoMachine 或其他工具占用的 Ctrl+Alt+V 会让
                // 整个程序看起来“启动即失效”。主快捷键保持可用，返回 false 让调用方
                // 提示用户更换或清空重试快捷键。
                return false;
            }

            _retryRegistered = true;
        }

        _log?.Info(
            "hotkey.register.ok",
            $"stage={stage} modifiers={(int)options.HotkeyModifiers} vk=0x{options.HotkeyVirtualKey:X2} "
            + $"retryEnabled={options.HasRetryHotkey} "
            + (options.HasRetryHotkey
                ? $"retryModifiers={(int)options.RetryHotkeyModifiers} retryVk=0x{options.RetryHotkeyVirtualKey:X2}"
                : string.Empty));

        return true;
    }

    public void Unregister()
    {
        if (_retryRegistered)
        {
            _registrar.Unregister(_source.Handle, RetryHotkeyId);
            _retryRegistered = false;
        }

        if (_registered)
        {
            _registrar.Unregister(_source.Handle, HotkeyId);
            _registered = false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        Unregister();
        _source.RemoveHook(WindowMessageHook);
        _disposed = true;
        GC.SuppressFinalize(this);
    }

    private IntPtr WindowMessageHook(
        IntPtr hwnd,
        int message,
        IntPtr wParam,
        IntPtr lParam,
        ref bool handled)
    {
        if (message == WmHotkey)
        {
            var id = wParam.ToInt32();
            if (id == HotkeyId)
            {
                HotkeyPressed?.Invoke(this, EventArgs.Empty);
                handled = true;
            }
            else if (id == RetryHotkeyId)
            {
                RetryHotkeyPressed?.Invoke(this, EventArgs.Empty);
                handled = true;
            }
        }

        return IntPtr.Zero;
    }
}
