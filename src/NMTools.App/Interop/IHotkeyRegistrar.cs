using System.Runtime.InteropServices;

namespace NMTools.App.Interop;

/// <summary>
/// 全局热键的 Win32 注册边界。抽出来是为了让“主键成功、重试键失败”这类降级逻辑
/// 能在不占用真实系统热键、不依赖桌面的情况下做单元测试。
/// </summary>
public interface IHotkeyRegistrar
{
    bool Register(IntPtr hwnd, int id, uint modifiers, uint virtualKey);

    void Unregister(IntPtr hwnd, int id);
}

/// <summary>
/// 默认实现：直接调用 user32 的 RegisterHotKey / UnregisterHotKey。
/// </summary>
public sealed class Win32HotkeyRegistrar : IHotkeyRegistrar
{
    public static Win32HotkeyRegistrar Instance { get; } = new();

    private Win32HotkeyRegistrar()
    {
    }

    public bool Register(IntPtr hwnd, int id, uint modifiers, uint virtualKey)
    {
        return NativeMethods.RegisterHotKey(hwnd, id, modifiers, virtualKey);
    }

    public void Unregister(IntPtr hwnd, int id)
    {
        NativeMethods.UnregisterHotKey(hwnd, id);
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
        public static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    }
}
