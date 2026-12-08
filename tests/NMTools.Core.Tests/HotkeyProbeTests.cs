using System.Runtime.InteropServices;
using NMTools.App.Interop;
using NMTools.Core;

namespace NMTools.Core.Tests;

/// <summary>
/// 系统级冲突预检的回归测试。设置窗口在录入快捷键时调用真实 RegisterHotKey 探测，
/// 必须能区分“组合可用”和“已被其他线程/程序占用”，并在探测后不留下注册。
/// </summary>
public sealed class HotkeyProbeTests
{
    private const int OccupierHotkeyId = 0x6A11;
    private const uint UnusedVirtualKey = 0x86; // F23
    private const uint OccupiedVirtualKey = 0x87; // F24
    private static readonly HotkeyModifiers ProbeModifiers =
        HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift;

    [Fact]
    public void TryCheck_UnusedCombination_ReturnsTrue()
    {
        var available = HotkeyProbe.TryCheck(ProbeModifiers, UnusedVirtualKey, out var message);

        Assert.True(available, message);
    }

    [Fact]
    public void TryCheck_CombinationHeldByAnotherThread_ReturnsFalse()
    {
        Assert.True(RegisterHotKey(
            IntPtr.Zero,
            OccupierHotkeyId,
            (uint)ProbeModifiers,
            OccupiedVirtualKey));

        try
        {
            var available = true;
            string? message = null;
            var probeThread = new Thread(() =>
            {
                available = HotkeyProbe.TryCheck(ProbeModifiers, OccupiedVirtualKey, out message);
            })
            {
                IsBackground = true,
                Name = "NMTools.HotkeyProbeTest",
            };
            probeThread.SetApartmentState(ApartmentState.MTA);
            probeThread.Start();
            probeThread.Join();

            Assert.False(available);
            Assert.Contains("占用", message);
        }
        finally
        {
            UnregisterHotKey(IntPtr.Zero, OccupierHotkeyId);
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
