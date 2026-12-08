using System.ComponentModel;
using System.Runtime.InteropServices;
using NMTools.Core;

namespace NMTools.App.Interop;

/// <summary>
/// 用真实的 <c>RegisterHotKey</c> 探测组合键是否已被其他程序占用。
///
/// 设置窗口只能检查软件自己的槽位是否重复；系统级占用（错误 1409）只有在注册时
/// 才会暴露。把探测放在用户录入之后、保存之前，可以让冲突当场提示，而不是等
/// 保存后重新注册失败。探测注册到当前线程并立即注销，不占用主窗口的句柄，
/// 也不会改变正在生效的快捷键。
/// </summary>
public static class HotkeyProbe
{
    // 探测用的临时 id，与 GlobalHotkeyService 的 1/2 错开，避免同线程 id 冲突。
    private const int ProbeHotkeyId = 0x4E4D;
    private const int ErrorHotkeyAlreadyRegistered = 1409;

    /// <summary>
    /// 探测组合键能否注册。返回 false 时 <paramref name="message"/> 是可直接展示给用户的说明。
    /// 调用方必须先排除本程序当前正在使用的组合，否则会把自己的注册误判成外部占用。
    /// </summary>
    public static bool TryCheck(HotkeyModifiers modifiers, uint virtualKey, out string? message)
    {
        message = null;
        if (!HotkeyValidation.IsValidGlobalHotkey(modifiers, virtualKey))
        {
            return true;
        }

        if (NativeMethods.RegisterHotKey(
                IntPtr.Zero,
                ProbeHotkeyId,
                (uint)modifiers,
                virtualKey))
        {
            NativeMethods.UnregisterHotKey(IntPtr.Zero, ProbeHotkeyId);
            return true;
        }

        var error = new Win32Exception(Marshal.GetLastWin32Error());
        message = error.NativeErrorCode == ErrorHotkeyAlreadyRegistered
            ? "这个组合键已经被其他程序占用，请换一个组合键。"
            : $"无法注册这个组合键（错误 {error.NativeErrorCode}：{error.Message}），请换一个组合键。";
        return false;
    }

    private static class NativeMethods
    {
        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool RegisterHotKey(
            IntPtr hWnd,
            int id,
            uint fsModifiers,
            uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    }
}
