using NMTools.App.Interop;
using NMTools.Core;

namespace NMTools.Core.Tests;

/// <summary>
/// 发送粘贴动作前的外部干扰测试：重试快捷键的物理修饰键还没松开、
/// 目标窗口失去前台、SendInput 被 UIPI/锁屏拦截。
/// 通过 IInputNativeOperations 注入平台结果，不向真实桌面发送任何输入。
/// </summary>
public sealed class SendInputTextInjectionServiceTests
{
    private const ushort ScanCodeLeftControl = 0x1D;
    private const ushort ScanCodeLeftAlt = 0x38;
    private const ushort ScanCodeV = 0x2F;
    private const int VkControl = 0x11;
    private const int VkMenu = 0x12;

    [Fact]
    public async Task RetryHotkey_ModifiersHeldBriefly_WaitsThenSendsCleanChord()
    {
        var log = new CapturingLog();
        var ctrlHeldPolls = 2;
        var native = new FakeNativeOperations
        {
            // 每次轮询先查 Ctrl；前两次视为用户手指还没松开。
            IsKeyDownHandler = key => key == VkControl && ctrlHeldPolls-- > 0,
        };
        var targetService = new FakeTargetWindowService();
        var service = new SendInputTextInjectionService(targetService, log, native);

        await service.PasteAsync(CreateTarget(), new ScreenPosition(100, 200), PasteMethod.ControlV);

        Assert.Equal(
            [
                "ctrl:down",
                "v:down",
                "v:up",
                "ctrl:up",
            ],
            native.InputEvents);
        var checkedEntry = log.Single("input.modifiers.checked");
        Assert.Contains("forcedRelease=none", checkedEntry);
        Assert.DoesNotContain("waitedMs=0", checkedEntry);
        Assert.DoesNotContain(log.Entries, e => e.Event == "input.sendInput.failed");
    }

    [Fact]
    public async Task RetryHotkey_ModifiersNeverReleased_ForcesKeyUpAndLogs()
    {
        var log = new CapturingLog();
        var native = new FakeNativeOperations
        {
            IsKeyDownHandler = key => key is VkControl or VkMenu,
        };
        var service = new SendInputTextInjectionService(new FakeTargetWindowService(), log, native);

        await service.PasteAsync(CreateTarget(), new ScreenPosition(100, 200), PasteMethod.ControlV);

        var checkedEntry = log.Single("input.modifiers.checked");
        Assert.Contains("waitedMs=600", checkedEntry);
        Assert.Contains("maxWaitMs=600", checkedEntry);
        Assert.Contains("forcedRelease=ctrl,alt", checkedEntry);
        // 强制释放先发 Ctrl/Alt 的 KeyUp，再发送干净的 Ctrl+V。
        Assert.Contains("ctrl:up", native.InputEvents);
        Assert.Contains("ctrl:up-ext", native.InputEvents);
        Assert.Contains("alt:up", native.InputEvents);
        Assert.Contains("alt:up-ext", native.InputEvents);
        Assert.Equal("ctrl:down", native.InputEvents[^4]);
        Assert.Equal("v:down", native.InputEvents[^3]);
    }

    [Fact]
    public async Task SendInput_BlockedByUipi_LogsWin32ErrorAndAbortsWithoutChord()
    {
        var log = new CapturingLog();
        var native = new FakeNativeOperations
        {
            FailAtCall = 1,
            FailureErrorCode = 5,
            IsKeyDownHandler = _ => false,
        };
        var service = new SendInputTextInjectionService(new FakeTargetWindowService(), log, native);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.PasteAsync(CreateTarget(), new ScreenPosition(100, 200), PasteMethod.ControlV));

        Assert.Contains("5", exception.Message);
        var failure = log.Single("input.sendInput.failed");
        Assert.Contains("win32=5", failure);
        Assert.Contains("reason=access-denied", failure);
        Assert.Contains("isElevated=", failure);
        // 第一个 Ctrl Down 就失败，后续 V 键不能继续发送。
        Assert.DoesNotContain(native.InputEvents, e => e.StartsWith("v:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ForegroundLostBeforePaste_AbortsWithoutSendingInput()
    {
        var log = new CapturingLog();
        var native = new FakeNativeOperations();
        var targetService = new FakeTargetWindowService { IsForeground = false };
        var service = new SendInputTextInjectionService(targetService, log, native);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.PasteAsync(CreateTarget(), new ScreenPosition(100, 200), PasteMethod.ControlV));

        Assert.Contains("前台窗口", exception.Message);
        Assert.Empty(native.InputEvents);
        Assert.DoesNotContain(log.Entries, e => e.Event == "input.modifiers.checked");
    }

    [Fact]
    public async Task ModifiersAlreadyReleased_DoesNotLogModifierCheck()
    {
        var log = new CapturingLog();
        var native = new FakeNativeOperations { IsKeyDownHandler = _ => false };
        var service = new SendInputTextInjectionService(new FakeTargetWindowService(), log, native);

        await service.PasteAsync(CreateTarget(), new ScreenPosition(100, 200), PasteMethod.ControlV);

        Assert.Equal(["ctrl:down", "v:down", "v:up", "ctrl:up"], native.InputEvents);
        Assert.DoesNotContain(log.Entries, e => e.Event == "input.modifiers.checked");
    }

    private static TargetWindow CreateTarget()
    {
        return new TargetWindow(
            new nint(1),
            100,
            200,
            "nxplayer",
            "NoMachine",
            true,
            new WindowRelativePosition(10, 20),
            new ScreenPosition(100, 200));
    }

    private sealed class FakeTargetWindowService : ITargetWindowService
    {
        public bool IsForeground { get; set; } = true;

        public TargetWindow? CaptureForegroundWindow() => CreateTarget();

        public bool IsValidTarget(TargetWindow target, InputBridgeOptions options) => true;

        public bool IsForegroundTarget(TargetWindow target) => IsForeground;

        public Task<bool> TryActivateAsync(TargetWindow target, CancellationToken cancellationToken = default) =>
            Task.FromResult(IsForeground);

        public bool TryGetCursorScreenPosition(TargetWindow target, out ScreenPosition screenPosition)
        {
            screenPosition = new ScreenPosition(100, 200);
            return true;
        }
    }

    private sealed class FakeNativeOperations : IInputNativeOperations
    {
        public Func<int, bool> IsKeyDownHandler { get; init; } = _ => false;

        public int FailAtCall { get; init; }

        public int FailureErrorCode { get; init; }

        public List<string> InputEvents { get; } = [];

        private int _calls;

        public bool IsKeyDown(int virtualKey) => IsKeyDownHandler(virtualKey);

        public bool GetCursorPosition(out ScreenPosition position)
        {
            position = new ScreenPosition(1000, 800);
            return true;
        }

        public bool SetCursorPosition(ScreenPosition position) => true;

        public bool SendKeyboardInput(ushort scanCode, bool keyUp, bool extended, out int errorCode)
        {
            var call = ++_calls;
            if (FailAtCall > 0 && call == FailAtCall)
            {
                errorCode = FailureErrorCode;
                return false;
            }

            errorCode = 0;
            var name = scanCode switch
            {
                ScanCodeLeftControl => "ctrl",
                ScanCodeLeftAlt => "alt",
                ScanCodeV => "v",
                _ => $"sc{scanCode}",
            };
            InputEvents.Add($"{name}:{(keyUp ? "up" : "down")}{(extended ? "-ext" : string.Empty)}");
            return true;
        }

        public bool SendMouseInput(uint mouseFlags, out int errorCode)
        {
            errorCode = 0;
            InputEvents.Add($"mouse:{mouseFlags}");
            return true;
        }
    }

    private sealed class CapturingLog : IDiagnosticLog
    {
        public List<(string Level, string Event, string Message)> Entries { get; } = [];

        public bool IsEnabled => true;

        public void Info(string eventName, string message) => Entries.Add(("INFO", eventName, message));

        public void Warn(string eventName, string message) => Entries.Add(("WARN", eventName, message));

        public void Error(string eventName, string message, Exception? exception = null) =>
            Entries.Add(("ERROR", eventName, message));

        public void Timing(string eventName, long elapsedMilliseconds)
        {
        }

        public void Flush()
        {
        }

        public string Single(string eventName) => Entries.Single(e => e.Event == eventName).Message;
    }
}
