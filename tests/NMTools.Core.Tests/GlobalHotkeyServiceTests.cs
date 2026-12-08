using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using NMTools.App.Infrastructure;
using NMTools.App.Interop;
using NMTools.Core;

namespace NMTools.Core.Tests;

/// <summary>
/// 快捷键注册降级的回归测试。真实缺陷：主快捷键注册成功后，重试快捷键注册失败
/// 会注销主快捷键、导致整个程序没有任何全局热键；设置保存也随之回滚，用户换键
/// 怎么试都不生效。这里用可注入的注册器模拟 1409，不占用真实系统热键。
/// </summary>
public sealed class GlobalHotkeyServiceTests
{
    [Fact]
    public void Register_RetryFails_KeepsMainHotkeyRegistered()
    {
        RunOnSta(() =>
        {
            using var source = CreateSource();
            var registrar = new FakeHotkeyRegistrar { FailingVirtualKey = 0x56 };
            var log = new CapturingLog();
            using var service = new GlobalHotkeyService(source, log, registrar);

            var complete = service.Register(new InputBridgeOptions(), "test");

            Assert.False(complete);
            Assert.Contains(registrar.Registered, entry => entry.Id == 1);
            Assert.DoesNotContain(registrar.Registered, entry => entry.Id == 2);
            Assert.Contains(
                log.Entries,
                entry => entry.EventName == "hotkey.register.failed"
                    && entry.Message.Contains("kind=retry", StringComparison.Ordinal)
                    && entry.Message.Contains("stage=test", StringComparison.Ordinal));
            Assert.DoesNotContain(log.Entries, entry => entry.EventName == "hotkey.register.ok");

            service.Unregister();
            Assert.Empty(registrar.Registered);
        });
    }

    [Fact]
    public void Register_UnsafeMainHotkey_ThrowsWithoutRegistering()
    {
        RunOnSta(() =>
        {
            using var source = CreateSource();
            var registrar = new FakeHotkeyRegistrar();
            var log = new CapturingLog();
            using var service = new GlobalHotkeyService(source, log, registrar);
            var options = new InputBridgeOptions
            {
                HotkeyModifiers = HotkeyModifiers.Control,
                HotkeyVirtualKey = 0x56, // Ctrl + V
            };

            Assert.Throws<InvalidOperationException>(() => service.Register(options, "startup"));

            Assert.Empty(registrar.Registered);
            Assert.Contains(
                log.Entries,
                entry => entry.EventName == "hotkey.register.unsafe"
                    && entry.Message.Contains("kind=main", StringComparison.Ordinal));
        });
    }

    [Fact]
    public void Register_UnsafeRetryHotkey_SkipsRetryButKeepsMain()
    {
        RunOnSta(() =>
        {
            using var source = CreateSource();
            var registrar = new FakeHotkeyRegistrar();
            var log = new CapturingLog();
            using var service = new GlobalHotkeyService(source, log, registrar);
            var options = new InputBridgeOptions
            {
                RetryHotkeyModifiers = HotkeyModifiers.Control,
                RetryHotkeyVirtualKey = 0x56, // Ctrl + V：会拦截所有粘贴
            };

            var complete = service.Register(options, "startup");

            Assert.False(complete);
            Assert.Contains(registrar.Registered, entry => entry.Id == 1);
            Assert.DoesNotContain(registrar.Registered, entry => entry.Id == 2);
            Assert.Contains(
                log.Entries,
                entry => entry.EventName == "hotkey.register.unsafe"
                    && entry.Message.Contains("kind=retry", StringComparison.Ordinal));
        });
    }

    [Fact]
    public void Register_AddsNoRepeatFlag()
    {
        RunOnSta(() =>
        {
            using var source = CreateSource();
            var registrar = new FakeHotkeyRegistrar();
            using var service = new GlobalHotkeyService(source, null, registrar);

            Assert.True(service.Register(new InputBridgeOptions(), "test"));

            Assert.All(
                registrar.Registered,
                entry => Assert.True(
                    (entry.Modifiers & 0x4000) != 0,
                    "RegisterHotKey 必须带 MOD_NOREPEAT，否则按住快捷键会连续触发。"));
        });
    }

    [Fact]
    public void Register_RetryHotkeyOccupiedByAnotherThread_KeepsMainHotkeyRegistered()
    {
        // 真实系统级回归：用 RegisterHotKey 占住默认重试键 Ctrl + Alt + V，再让
        // GlobalHotkeyService 注册默认配置。旧实现会注销已经成功的主快捷键，
        // 新实现必须返回 false，但保留 Ctrl + Alt + Space 可用。
        const int occupierId = 0x6A12;
        const uint retryVirtualKey = 0x56; // V
        var modifiers = (uint)(HotkeyModifiers.Control | HotkeyModifiers.Alt);

        Assert.True(
            RegisterHotKey(IntPtr.Zero, occupierId, modifiers, retryVirtualKey),
            "Ctrl + Alt + V 已被其他程序占用，无法建立“重试键冲突”的测试场景；请关闭其他 NMTools 实例后重跑。");
        try
        {
            RunOnSta(() =>
            {
                using var source = CreateSource();
                using var service = new GlobalHotkeyService(source);

                var complete = service.Register(new InputBridgeOptions(), "integration");

                Assert.False(complete);
                Assert.True(service.IsMainHotkeyRegistered);
            });
        }
        finally
        {
            UnregisterHotKey(IntPtr.Zero, occupierId);
        }
    }

    [Fact]
    public void Register_MainOccupiedByAnotherThread_SelectsFallbackMain()
    {
        // 首次启动时默认气泡键被占用：自动改用备用主键，重试键保持可用。
        const int occupierId = 0x6A13;
        var modifiers = (uint)(HotkeyModifiers.Control | HotkeyModifiers.Alt);
        const uint mainVirtualKey = 0x20; // Space

        Assert.True(
            RegisterHotKey(IntPtr.Zero, occupierId, modifiers, mainVirtualKey),
            "Ctrl + Alt + Space 已被其他程序占用，无法建立“主键冲突”的测试场景；请关闭其他 NMTools 实例后重跑。");
        try
        {
            RunOnSta(() =>
            {
                using var source = CreateSource();
                using var service = new GlobalHotkeyService(source);

                var result = HotkeyFallbackRegistrar.Register(
                    service,
                    new InputBridgeOptions(),
                    "integration");

                Assert.True(result.Success);
                Assert.True(result.MainChanged);
                Assert.True(service.IsMainHotkeyRegistered);
                Assert.True(
                    result.Options.HotkeyModifiers.HasFlag(HotkeyModifiers.Shift),
                    "主键冲突时应改用带 Shift 的备用组合。");
            });
        }
        finally
        {
            UnregisterHotKey(IntPtr.Zero, occupierId);
        }
    }

    [Fact]
    public void Register_RetryOccupiedByAnotherThread_SelectsFallbackRetry()
    {
        // 重试键被占用：自动改用备用重试键，而不是停用或影响主键。
        const int occupierId = 0x6A14;
        var modifiers = (uint)(HotkeyModifiers.Control | HotkeyModifiers.Alt);
        const uint retryVirtualKey = 0x56; // V

        Assert.True(
            RegisterHotKey(IntPtr.Zero, occupierId, modifiers, retryVirtualKey),
            "Ctrl + Alt + V 已被其他程序占用，无法建立“重试键冲突”的测试场景；请关闭其他 NMTools 实例后重跑。");
        try
        {
            RunOnSta(() =>
            {
                using var source = CreateSource();
                using var service = new GlobalHotkeyService(source);

                var result = HotkeyFallbackRegistrar.Register(
                    service,
                    new InputBridgeOptions(),
                    "integration");

                Assert.True(result.Success);
                Assert.True(result.RetryChanged);
                Assert.False(result.RetryDisabled);
                Assert.True(result.Options.HasRetryHotkey);
                Assert.True(
                    result.Options.RetryHotkeyModifiers.HasFlag(HotkeyModifiers.Shift),
                    "重试键冲突时应改用带 Shift 的备用组合。");
                Assert.True(service.IsMainHotkeyRegistered);
            });
        }
        finally
        {
            UnregisterHotKey(IntPtr.Zero, occupierId);
        }
    }

    [Fact]
    public void Register_RetryDisabled_OnlyRegistersMainHotkey()
    {
        RunOnSta(() =>
        {
            using var source = CreateSource();
            var registrar = new FakeHotkeyRegistrar();
            var log = new CapturingLog();
            using var service = new GlobalHotkeyService(source, log, registrar);
            var options = new InputBridgeOptions
            {
                RetryHotkeyModifiers = HotkeyModifiers.None,
                RetryHotkeyVirtualKey = 0,
            };

            Assert.True(service.Register(options, "test"));
            var only = Assert.Single(registrar.Registered);
            Assert.Equal(1, only.Id);
            Assert.Contains(log.Entries, entry => entry.EventName == "hotkey.register.ok");
        });
    }

    [Fact]
    public void Register_MainFails_ThrowsAndLeavesNothingRegistered()
    {
        RunOnSta(() =>
        {
            using var source = CreateSource();
            var registrar = new FakeHotkeyRegistrar { FailingVirtualKey = 0x20 };
            var log = new CapturingLog();
            using var service = new GlobalHotkeyService(source, log, registrar);

            Assert.Throws<InvalidOperationException>(
                () => service.Register(new InputBridgeOptions(), "startup"));

            Assert.Empty(registrar.Registered);
            Assert.Contains(
                log.Entries,
                entry => entry.EventName == "hotkey.register.failed"
                    && entry.Message.Contains("kind=main", StringComparison.Ordinal)
                    && entry.Message.Contains("stage=startup", StringComparison.Ordinal));
        });
    }

    [Fact]
    public void Register_CalledAgainWithoutUnregister_Throws()
    {
        RunOnSta(() =>
        {
            using var source = CreateSource();
            using var service = new GlobalHotkeyService(source, null, new FakeHotkeyRegistrar());

            Assert.True(service.Register(new InputBridgeOptions(), "first"));
            Assert.Throws<InvalidOperationException>(
                () => service.Register(new InputBridgeOptions(), "second"));
        });
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private static HwndSource CreateSource()
    {
        return new HwndSource(new HwndSourceParameters("NMTools.GlobalHotkeyServiceTests")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0,
        });
    }

    private static void RunOnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
        {
            throw new Xunit.Sdk.XunitException($"STA 线程中的测试失败：{failure}");
        }
    }

    private sealed class FakeHotkeyRegistrar : IHotkeyRegistrar
    {
        public HashSet<(int Id, uint Modifiers, uint VirtualKey)> Registered { get; } = [];

        public uint? FailingVirtualKey { get; init; }

        public bool Register(IntPtr hwnd, int id, uint modifiers, uint virtualKey)
        {
            if (FailingVirtualKey == virtualKey)
            {
                return false;
            }

            return Registered.Add((id, modifiers, virtualKey));
        }

        public void Unregister(IntPtr hwnd, int id)
        {
            Registered.RemoveWhere(entry => entry.Id == id);
        }
    }

    private sealed class CapturingLog : IDiagnosticLog
    {
        public List<(string Level, string EventName, string Message)> Entries { get; } = [];

        public bool IsEnabled => true;

        public void Info(string eventName, string message) => Entries.Add(("INFO", eventName, message));

        public void Warn(string eventName, string message) => Entries.Add(("WARN", eventName, message));

        public void Error(string eventName, string message, Exception? exception = null) =>
            Entries.Add(("ERROR", eventName, message));

        public void Timing(string eventName, long elapsedMilliseconds) =>
            Entries.Add(("INFO", eventName, $"elapsedMs={elapsedMilliseconds}"));

        public void Flush()
        {
        }
    }
}
