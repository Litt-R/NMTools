using NMTools.Core;

namespace NMTools.Core.Tests;

public sealed class InputBridgeCoordinatorTests
{
    [Fact]
    public async Task InvalidTargetKeepsTextButDoesNotPaste()
    {
        var targetService = new FakeTargetWindowService { IsValid = false };
        var clipboard = new FakeClipboardService();
        var injector = new FakeTextInjectionService();
        var coordinator = CreateCoordinator(targetService, clipboard, injector);

        await coordinator.RunAsync(CreateTarget());

        Assert.Equal(1, clipboard.SetTextCount);
        Assert.Equal(0, injector.PasteCount);
    }

    [Fact]
    public async Task ActivationFailureKeepsNewTextOnClipboard()
    {
        var targetService = new FakeTargetWindowService { CanActivate = false };
        var clipboard = new FakeClipboardService();
        var injector = new FakeTextInjectionService();
        var coordinator = CreateCoordinator(targetService, clipboard, injector);

        await coordinator.RunAsync(CreateTarget());

        Assert.True(clipboard.SetTextCount >= 1);
        Assert.Equal("new text", clipboard.LastText);
        Assert.Equal(0, injector.PasteCount);
    }

    [Fact]
    public async Task PasteFailureKeepsNewTextOnClipboard()
    {
        var targetService = new FakeTargetWindowService();
        var clipboard = new FakeClipboardService();
        var injector = new FakeTextInjectionService { Failure = new InvalidOperationException("paste failed") };
        var coordinator = CreateCoordinator(targetService, clipboard, injector);

        await coordinator.RunAsync(CreateTarget());

        Assert.Equal(3, clipboard.SetTextCount);
        Assert.Equal("new text", clipboard.LastText);
        Assert.Equal(1, injector.PasteCount);
    }

    [Fact]
    public async Task ClipboardOnlyActionDoesNotActivateOrPaste()
    {
        var targetService = new FakeTargetWindowService();
        var clipboard = new FakeClipboardService();
        var injector = new FakeTextInjectionService();
        var coordinator = new InputBridgeCoordinator(
            targetService,
            clipboard,
            injector,
            new InputBridgeOptions
            {
                PreActivationClipboardDelay = TimeSpan.Zero,
                PostActivationClipboardRewriteDelay = TimeSpan.Zero,
                PostActivationClipboardSettleDelay = TimeSpan.Zero,
                PasteDelay = TimeSpan.Zero,
                PasteBindings = new PasteShortcutBindings
                {
                    Custom = new PasteShortcutBinding(null, PasteMethod.ClipboardOnly),
                },
            },
            () => "new text",
            PasteShortcutAction.Custom);

        await coordinator.RunAsync(CreateTarget());

        Assert.Equal(0, targetService.ActivateCount);
        Assert.Equal(1, clipboard.SetTextCount);
        Assert.Equal(0, injector.PasteCount);
    }

    [Fact]
    public async Task CustomSlotPassesConfiguredInputToInjector()
    {
        var targetService = new FakeTargetWindowService();
        var clipboard = new FakeClipboardService();
        var injector = new FakeTextInjectionService();
        var input = new RemoteInput(HotkeyModifiers.Control | HotkeyModifiers.Alt, 0x50, RemoteMouseButton.None);
        var bindings = new PasteShortcutBindings()
            .SetShortcut(PasteShortcutAction.Custom, new PasteShortcut(HotkeyModifiers.Control, 0x4B))
            .SetCustomInput(input);
        var coordinator = new InputBridgeCoordinator(
            targetService,
            clipboard,
            injector,
            new InputBridgeOptions
            {
                PreActivationClipboardDelay = TimeSpan.Zero,
                PostActivationClipboardRewriteDelay = TimeSpan.Zero,
                PostActivationClipboardSettleDelay = TimeSpan.Zero,
                PasteDelay = TimeSpan.Zero,
                PasteBindings = bindings,
            },
            () => "new text",
            PasteShortcutAction.Custom);

        await coordinator.RunAsync(CreateTarget());

        Assert.Equal(1, injector.PasteCount);
        Assert.Equal(PasteMethod.CustomInput, injector.LastMethod);
        Assert.Equal(input, injector.LastCustomInput);
    }

    [Fact]
    public async Task MiddleClickMethodIsPassedToInjector()
    {
        var targetService = new FakeTargetWindowService();
        var clipboard = new FakeClipboardService();
        var injector = new FakeTextInjectionService();
        var coordinator = new InputBridgeCoordinator(
            targetService,
            clipboard,
            injector,
            new InputBridgeOptions
            {
                PreActivationClipboardDelay = TimeSpan.Zero,
                PostActivationClipboardRewriteDelay = TimeSpan.Zero,
                PostActivationClipboardSettleDelay = TimeSpan.Zero,
                PasteDelay = TimeSpan.Zero,
                PasteBindings = new PasteShortcutBindings
                {
                    Enter = new PasteShortcutBinding(new PasteShortcut(HotkeyModifiers.None, 0x0D), PasteMethod.MiddleClick),
                },
            },
            () => "new text");

        await coordinator.RunAsync(CreateTarget());

        Assert.Equal(PasteMethod.MiddleClick, injector.LastMethod);
    }

    [Fact]
    public async Task ClipboardVerificationFailureDoesNotSendPaste()
    {
        var targetService = new FakeTargetWindowService();
        var clipboard = new FakeClipboardService();
        clipboard.MatchResults.Enqueue(false);
        clipboard.MatchResults.Enqueue(false);
        clipboard.MatchResults.Enqueue(false);
        clipboard.MatchResults.Enqueue(false);
        clipboard.MatchResults.Enqueue(false);
        clipboard.MatchResults.Enqueue(false);
        var injector = new FakeTextInjectionService();
        var coordinator = CreateCoordinator(targetService, clipboard, injector);

        await coordinator.RunAsync(CreateTarget());

        Assert.Equal(3, clipboard.SetTextCount);
        Assert.Equal(0, injector.PasteCount);
    }

    [Fact]
    public async Task InitialClipboardVerificationRetriesBeforeSendingPaste()
    {
        var targetService = new FakeTargetWindowService();
        var clipboard = new FakeClipboardService();
        clipboard.MatchResults.Enqueue(false);
        clipboard.MatchResults.Enqueue(true);
        var injector = new FakeTextInjectionService();
        var coordinator = CreateCoordinator(targetService, clipboard, injector);

        await coordinator.RunAsync(CreateTarget());

        Assert.Equal(4, clipboard.SetTextCount);
        Assert.Equal(2, clipboard.MatchTextCount);
        Assert.Equal(1, injector.PasteCount);
    }

    [Fact]
    public void DefaultOptionsUseConfiguredClipboardDelays()
    {
        var options = new InputBridgeOptions();

        Assert.Equal(TimeSpan.FromMilliseconds(50), options.PasteDelay);
        Assert.Equal(TimeSpan.FromMilliseconds(50), options.PreActivationClipboardDelay);
        Assert.Equal(TimeSpan.FromMilliseconds(200), options.PostActivationClipboardRewriteDelay);
        Assert.Equal(TimeSpan.FromMilliseconds(400), options.PostActivationClipboardSettleDelay);
    }

    [Fact]
    public async Task DefaultConfigurationKeepsNewTextAfterSuccessfulPaste()
    {
        var targetService = new FakeTargetWindowService();
        var clipboard = new FakeClipboardService();
        var injector = new FakeTextInjectionService();
        var coordinator = CreateCoordinator(targetService, clipboard, injector);

        await coordinator.RunAsync(CreateTarget());

        Assert.Equal(3, clipboard.SetTextCount);
        Assert.Equal(1, clipboard.MatchTextCount);
        Assert.Equal(1, injector.PasteCount);
    }

    [Fact]
    public async Task RetryPasteAsync_SkipsClipboardWritesAndDirectlyPastesToTarget()
    {
        var targetService = new FakeTargetWindowService();
        var clipboard = new FakeClipboardService();
        var injector = new FakeTextInjectionService();
        var coordinator = new InputBridgeCoordinator(
            targetService,
            clipboard,
            injector,
            new InputBridgeOptions
            {
                PasteDelay = TimeSpan.Zero,
                PasteBindings = new PasteShortcutBindings
                {
                    OpenCode = new PasteShortcutBinding(
                        new PasteShortcut(HotkeyModifiers.Control, 0x4F),
                        PasteMethod.ShiftMiddleClick),
                },
            },
            () => null,
            PasteShortcutAction.OpenCode);

        await coordinator.RetryPasteAsync(CreateTarget());

        Assert.Equal(0, clipboard.SetTextCount);
        Assert.Equal(1, targetService.ActivateCount);
        Assert.Equal(1, injector.PasteCount);
        Assert.Equal(PasteMethod.ShiftMiddleClick, injector.LastMethod);
    }

    [Fact]
    public async Task RetryPasteAsync_LogsPasteSentAndStaysRemoteUnconfirmed()
    {
        var log = new FakeLog();
        var clipboard = new FakeClipboardService();
        var injector = new FakeTextInjectionService();
        var coordinator = new InputBridgeCoordinator(
            new FakeTargetWindowService(),
            clipboard,
            injector,
            new InputBridgeOptions { PasteDelay = TimeSpan.Zero },
            () => null,
            PasteShortcutAction.Enter,
            log);

        await coordinator.RetryPasteAsync(CreateTarget());

        Assert.Equal(1, injector.PasteCount);
        Assert.Equal(0, clipboard.SetTextCount);
        Assert.Contains("trigger=retry", log.Single("bridge.retry.start"));
        Assert.Contains("remoteConfirmed=false", log.Single("bridge.retry.completed"));
        Assert.DoesNotContain(log.Entries, e => e.Event == "bridge.retry.targetInvalid");
    }

    [Fact]
    public async Task RetryPasteAsync_TargetInvalidIsLoggedInsteadOfFailingSilently()
    {
        var log = new FakeLog();
        var injector = new FakeTextInjectionService();
        var coordinator = new InputBridgeCoordinator(
            new FakeTargetWindowService { IsValid = false },
            new FakeClipboardService(),
            injector,
            new InputBridgeOptions { PasteDelay = TimeSpan.Zero },
            () => null,
            PasteShortcutAction.Enter,
            log);

        await coordinator.RetryPasteAsync(CreateTarget());

        Assert.Equal(0, injector.PasteCount);
        Assert.Contains("run=", log.Single("bridge.retry.targetInvalid"));
    }

    [Fact]
    public async Task RetryPasteAsync_ClipboardOnlyActionDoesNotActivateOrPaste()
    {
        var targetService = new FakeTargetWindowService();
        var clipboard = new FakeClipboardService();
        var injector = new FakeTextInjectionService();
        var coordinator = new InputBridgeCoordinator(
            targetService,
            clipboard,
            injector,
            new InputBridgeOptions
            {
                PasteDelay = TimeSpan.Zero,
                PasteBindings = new PasteShortcutBindings
                {
                    Enter = new PasteShortcutBinding(
                        new PasteShortcut(HotkeyModifiers.None, 0x0D),
                        PasteMethod.ClipboardOnly),
                },
            },
            () => null,
            PasteShortcutAction.Enter);

        await coordinator.RetryPasteAsync(CreateTarget());

        Assert.Equal(0, targetService.ActivateCount);
        Assert.Equal(0, clipboard.SetTextCount);
        Assert.Equal(0, injector.PasteCount);
    }

    [Fact]
    public async Task UnchangedClipboardSequenceLogsNoChangeAndMarksRemoteUnconfirmed()
    {
        var log = new FakeLog();
        var injector = new FakeTextInjectionService();
        var coordinator = CreateLoggedCoordinator(log, injector, sequence: Sequence(7));

        await coordinator.RunAsync(CreateTarget());

        Assert.Equal(1, injector.PasteCount);
        Assert.DoesNotContain(log.Entries, e => e.Event == "bridge.run.clipboardChanged");
        Assert.Contains("clipboardChangedStages=none", log.Single("bridge.run.prePaste"));
        Assert.Contains("remoteConfirmed=false", log.Single("bridge.run.completed"));
    }

    [Fact]
    public async Task ClipboardChangedAfterOurWriteIsLoggedWithStageButStillPastes()
    {
        var log = new FakeLog();
        var injector = new FakeTextInjectionService();

        // 调用顺序：基线、beforeRewrite1 检查、写入后基线、beforeRewrite2 检查、写入后基线、beforePaste 检查。
        // 第 4 次读到 3，说明第一次重写之后有别人改写了剪贴板。
        var coordinator = CreateLoggedCoordinator(
            log,
            injector,
            sequence: Sequence(1, 1, 2, 3, 3, 3),
            contentOwner: () => "contentOwnerProcess=nxplayer");

        await coordinator.RunAsync(CreateTarget());

        var warn = log.Single("bridge.run.clipboardChanged");
        Assert.Contains("stage=beforeRewrite2", warn);
        Assert.Contains("contentOwnerProcess=nxplayer", warn);
        Assert.Contains("clipboardChangedStages=beforeRewrite2", log.Single("bridge.run.prePaste"));
        Assert.Equal(1, injector.PasteCount);
    }

    [Fact]
    public async Task ClipboardChangedDuringSettleWindowIsLoggedAsBeforePaste()
    {
        var log = new FakeLog();
        var coordinator = CreateLoggedCoordinator(
            log,
            new FakeTextInjectionService(),
            sequence: Sequence(1, 1, 2, 2, 3, 4));

        await coordinator.RunAsync(CreateTarget());

        Assert.Contains("stage=beforePaste", log.Single("bridge.run.clipboardChanged"));
    }

    [Fact]
    public async Task RetryTriggerIsLoggedOnRunStart()
    {
        var log = new FakeLog();
        var coordinator = CreateLoggedCoordinator(
            log,
            new FakeTextInjectionService(),
            sequence: Sequence(7),
            trigger: "retry");

        await coordinator.RunAsync(CreateTarget());

        Assert.Contains("trigger=retry", log.Single("bridge.run.start"));
    }

    [Fact]
    public async Task EachRunGetsItsOwnRunIdSharedByItsLogLines()
    {
        var log = new FakeLog();
        var first = CreateLoggedCoordinator(log, new FakeTextInjectionService(), Sequence(7));
        var second = CreateLoggedCoordinator(log, new FakeTextInjectionService(), Sequence(7));

        await first.RunAsync(CreateTarget());
        await second.RunAsync(CreateTarget());

        var starts = log.Entries.Where(e => e.Event == "bridge.run.start").ToArray();
        var completes = log.Entries.Where(e => e.Event == "bridge.run.completed").ToArray();
        Assert.Equal(2, starts.Length);
        Assert.NotEqual(RunIdOf(starts[0].Message), RunIdOf(starts[1].Message));
        Assert.Equal(RunIdOf(starts[0].Message), RunIdOf(completes[0].Message));
        Assert.Equal(RunIdOf(starts[1].Message), RunIdOf(completes[1].Message));
    }

    [Fact]
    public async Task LogsNeverContainSubmittedText()
    {
        var log = new FakeLog();
        var coordinator = CreateLoggedCoordinator(
            log,
            new FakeTextInjectionService(),
            sequence: Sequence(1, 1, 2, 3, 3, 3),
            text: "SECRET-PAYLOAD-123");

        await coordinator.RunAsync(CreateTarget());

        Assert.NotEmpty(log.Entries);
        Assert.All(log.Entries, e => Assert.DoesNotContain("SECRET-PAYLOAD-123", e.Message));
    }

    [Fact]
    public async Task ForegroundStolenAfterActivation_AbortsPasteAndKeepsNewText()
    {
        var log = new FakeLog();
        var targetService = new FakeTargetWindowService { LoseForegroundAfterActivate = true };
        var clipboard = new FakeClipboardService();
        var injector = new FakeTextInjectionService();
        var coordinator = CreateLoggedCoordinator(
            log,
            injector,
            sequence: Sequence(7),
            targetService: targetService,
            clipboard: clipboard);

        await coordinator.RunAsync(CreateTarget());

        Assert.Equal(1, targetService.ActivateCount);
        Assert.Equal(0, injector.PasteCount);
        Assert.Equal("new text", clipboard.LastText);
        Assert.Contains("after activation", log.Single("bridge.run.lostForeground"));
    }

    [Fact]
    public async Task RetryPaste_ForegroundStolenAfterActivation_AbortsRetryAndKeepsNewText()
    {
        var log = new FakeLog();
        var targetService = new FakeTargetWindowService { LoseForegroundAfterActivate = true };
        var clipboard = new FakeClipboardService();
        var injector = new FakeTextInjectionService();
        var coordinator = new InputBridgeCoordinator(
            targetService,
            clipboard,
            injector,
            new InputBridgeOptions
            {
                PreActivationClipboardDelay = TimeSpan.Zero,
                PostActivationClipboardRewriteDelay = TimeSpan.Zero,
                PostActivationClipboardSettleDelay = TimeSpan.Zero,
                PasteDelay = TimeSpan.Zero,
            },
            () => "new text",
            pasteAction: null,
            log: log);

        await coordinator.RetryPasteAsync(CreateTarget());

        Assert.Equal(1, targetService.ActivateCount);
        Assert.Equal(0, injector.PasteCount);
        Assert.Contains("process=nxplayer", log.Single("bridge.retry.lostForeground"));
    }

    private static string RunIdOf(string message)
    {
        var start = message.IndexOf("run=", StringComparison.Ordinal) + 4;
        var end = message.IndexOf(' ', start);
        return message[start..end];
    }

    private static Func<uint> Sequence(params uint[] values)
    {
        var index = 0;
        return () => values[Math.Min(index++, values.Length - 1)];
    }

    private static InputBridgeCoordinator CreateLoggedCoordinator(
        FakeLog log,
        FakeTextInjectionService injector,
        Func<uint> sequence,
        Func<string?>? contentOwner = null,
        string trigger = "submit",
        string text = "new text",
        FakeTargetWindowService? targetService = null,
        FakeClipboardService? clipboard = null)
    {
        return new InputBridgeCoordinator(
            targetService ?? new FakeTargetWindowService(),
            clipboard ?? new FakeClipboardService(),
            injector,
            new InputBridgeOptions
            {
                PreActivationClipboardDelay = TimeSpan.Zero,
                PostActivationClipboardRewriteDelay = TimeSpan.Zero,
                PostActivationClipboardSettleDelay = TimeSpan.Zero,
                PasteDelay = TimeSpan.Zero,
            },
            () => text,
            pasteAction: null,
            log: log,
            clipboardSequence: sequence,
            clipboardContentOwner: contentOwner ?? (() => null))
        {
            Trigger = trigger,
        };
    }

    private sealed class FakeLog : IDiagnosticLog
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

    private static InputBridgeCoordinator CreateCoordinator(
        FakeTargetWindowService targetService,
        FakeClipboardService clipboard,
        FakeTextInjectionService injector)
    {
        return new InputBridgeCoordinator(
            targetService,
            clipboard,
            injector,
            new InputBridgeOptions
            {
                PreActivationClipboardDelay = TimeSpan.Zero,
                PostActivationClipboardRewriteDelay = TimeSpan.Zero,
                PostActivationClipboardSettleDelay = TimeSpan.Zero,
                PasteDelay = TimeSpan.Zero,
            },
            () => "new text");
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
        public bool IsValid { get; init; } = true;

        public bool CanActivate { get; init; } = true;

        public bool IsForeground { get; set; } = true;

        public bool LoseForegroundAfterActivate { get; init; }

        public int ActivateCount { get; private set; }

        public TargetWindow? CaptureForegroundWindow() => CreateTarget();

        public bool IsValidTarget(TargetWindow target, InputBridgeOptions options) => IsValid;

        public bool IsForegroundTarget(TargetWindow target) => IsValid && CanActivate && IsForeground;

        public Task<bool> TryActivateAsync(TargetWindow target, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ActivateCount++;
            if (LoseForegroundAfterActivate)
            {
                IsForeground = false;
            }

            return Task.FromResult(IsValid && CanActivate);
        }

        public bool TryGetCursorScreenPosition(TargetWindow target, out ScreenPosition screenPosition)
        {
            screenPosition = new ScreenPosition(100, 200);
            return IsValid && CanActivate;
        }
    }

    private sealed class FakeClipboardService : IClipboardService
    {
        public int SetTextCount { get; private set; }

        public int MatchTextCount { get; private set; }

        public string? LastText { get; private set; }

        public TimeSpan SetTextDelay { get; init; }

        public Queue<bool> MatchResults { get; } = new();

        public async Task SetTextAsync(string text, CancellationToken cancellationToken = default)
        {
            await Task.Delay(SetTextDelay, cancellationToken);
            SetTextCount++;
            LastText = text;
        }

        public Task<bool> MatchesTextAsync(string expectedText, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            MatchTextCount++;
            return Task.FromResult(MatchResults.Count == 0 || MatchResults.Dequeue());
        }

    }

    private sealed class FakeTextInjectionService : ITextInjectionService
    {
        public int PasteCount { get; private set; }

        public Exception? Failure { get; init; }

        public PasteMethod? LastMethod { get; private set; }

        public RemoteInput? LastCustomInput { get; private set; }

        public Task PasteAsync(
            TargetWindow target,
            ScreenPosition screenPosition,
            PasteMethod method,
            RemoteInput? customInput = null,
            CancellationToken cancellationToken = default)
        {
            PasteCount++;
            LastMethod = method;
            LastCustomInput = customInput;
            if (Failure is not null)
            {
                throw Failure;
            }

            return Task.CompletedTask;
        }
    }

}
