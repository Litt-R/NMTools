using NMTools.App.Infrastructure;
using NMTools.Core;

namespace NMTools.App.Interop;

/// <summary>
/// 启动时自动避开被占用的快捷键。用户第一次打开软件时，默认组合可能已经
/// 被 NoMachine、输入法或其他工具占用；直接失败会让程序看起来“没有热键”。
///
/// 顺序：先试原配置；主键失败则依次尝试备用主键，重试键失败则依次尝试备用
/// 重试键；重试键全部失败时只注册主键并禁用它，保证气泡唤醒仍可用。
/// 这里只负责注册和返回实际使用的配置，是否保存/提示由调用方决定。
/// </summary>
public static class HotkeyFallbackRegistrar
{
    private static readonly (HotkeyModifiers Modifiers, uint VirtualKey)[] MainFallbacks =
    [
        (HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift, 0x20), // Ctrl+Alt+Shift+Space
        (HotkeyModifiers.Control | HotkeyModifiers.Shift, 0x20),                       // Ctrl+Shift+Space
        (HotkeyModifiers.Control | HotkeyModifiers.Alt, 0x7B),                        // Ctrl+Alt+F12
        (HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift, 0x7B), // Ctrl+Alt+Shift+F12
    ];

    private static readonly (HotkeyModifiers Modifiers, uint VirtualKey)[] RetryFallbacks =
    [
        (HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift, 0x56), // Ctrl+Alt+Shift+V
        (HotkeyModifiers.Control | HotkeyModifiers.Alt, 0x7A),                         // Ctrl+Alt+F11
        (HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift, 0x7A), // Ctrl+Alt+Shift+F11
        (HotkeyModifiers.Control | HotkeyModifiers.Alt, 0x79),                         // Ctrl+Alt+F10
    ];

    public static HotkeyFallbackResult Register(
        GlobalHotkeyService service,
        InputBridgeOptions options,
        string stage,
        IDiagnosticLog? log = null)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(options);

        var originalMain = (options.HotkeyModifiers, options.HotkeyVirtualKey);
        var originalRetry = (options.RetryHotkeyModifiers, options.RetryHotkeyVirtualKey);

        foreach (var main in EnumerateCandidates(
                     (options.HotkeyModifiers, options.HotkeyVirtualKey),
                     MainFallbacks,
                     options.HotkeyModifiers,
                     options.HotkeyVirtualKey))
        {
            var withMain = options with
            {
                HotkeyModifiers = main.Modifiers,
                HotkeyVirtualKey = main.VirtualKey,
            };
            var mainChanged = (main.Modifiers, main.VirtualKey) != originalMain;

            // 先试完整配置（保留原重试键）。
            if (TryRegister(service, withMain, stage, out var mainFailed))
            {
                return Success(withMain, mainChanged, retryChanged: false, retryDisabled: false, stage, log);
            }

            service.Unregister();
            if (mainFailed)
            {
                continue;
            }

            // 主键可用、重试键失败：尝试备用重试键。
            foreach (var retry in EnumerateCandidates(
                         (withMain.RetryHotkeyModifiers, withMain.RetryHotkeyVirtualKey),
                         RetryFallbacks,
                         withMain.HotkeyModifiers,
                         withMain.HotkeyVirtualKey))
            {
                if (retry.Modifiers == withMain.RetryHotkeyModifiers
                    && retry.VirtualKey == withMain.RetryHotkeyVirtualKey)
                {
                    // 已经试过原重试键。
                    continue;
                }

                if (retry.Modifiers == withMain.HotkeyModifiers
                    && retry.VirtualKey == withMain.HotkeyVirtualKey)
                {
                    continue;
                }

                var withRetry = withMain with
                {
                    RetryHotkeyModifiers = retry.Modifiers,
                    RetryHotkeyVirtualKey = retry.VirtualKey,
                };

                if (TryRegister(service, withRetry, stage, out mainFailed))
                {
                    return Success(withRetry, mainChanged, retryChanged: true, retryDisabled: false, stage, log);
                }

                service.Unregister();
                if (mainFailed)
                {
                    break;
                }
            }

            if (mainFailed)
            {
                continue;
            }

            // 所有重试候选都被占用：只保留主键，禁用重试。
            service.Unregister();
            var mainOnly = withMain with
            {
                RetryHotkeyModifiers = HotkeyModifiers.None,
                RetryHotkeyVirtualKey = 0,
            };
            if (TryRegister(service, mainOnly, stage, out _))
            {
                var retryChanged = (originalRetry != (HotkeyModifiers.None, 0u));
                return Success(mainOnly, mainChanged, retryChanged, retryDisabled: true, stage, log);
            }

            service.Unregister();
        }

        log?.Error(
            "hotkey.fallback.failed",
            $"stage={stage}; no main hotkey candidate could be registered");
        return new HotkeyFallbackResult(
            Success: false,
            Options: options,
            MainChanged: false,
            RetryChanged: false,
            RetryDisabled: false);
    }

    private static HotkeyFallbackResult Success(
        InputBridgeOptions options,
        bool mainChanged,
        bool retryChanged,
        bool retryDisabled,
        string stage,
        IDiagnosticLog? log)
    {
        if (mainChanged || retryChanged || retryDisabled)
        {
            log?.Warn(
                "hotkey.fallback.applied",
                $"stage={stage} mainChanged={mainChanged} retryChanged={retryChanged} "
                + $"retryDisabled={retryDisabled} mainModifiers={(int)options.HotkeyModifiers} "
                + $"mainVk=0x{options.HotkeyVirtualKey:X2} retryModifiers={(int)options.RetryHotkeyModifiers} "
                + $"retryVk=0x{options.RetryHotkeyVirtualKey:X2}");
        }

        return new HotkeyFallbackResult(true, options, mainChanged, retryChanged, retryDisabled);
    }

    private static bool TryRegister(
        GlobalHotkeyService service,
        InputBridgeOptions options,
        string stage,
        out bool mainFailed)
    {
        try
        {
            mainFailed = false;
            return service.Register(options, stage);
        }
        catch (InvalidOperationException)
        {
            mainFailed = true;
            return false;
        }
    }

    private static IEnumerable<(HotkeyModifiers Modifiers, uint VirtualKey)> EnumerateCandidates(
        (HotkeyModifiers Modifiers, uint VirtualKey) current,
        IReadOnlyList<(HotkeyModifiers Modifiers, uint VirtualKey)> fallbacks,
        HotkeyModifiers excludeModifiers,
        uint excludeVirtualKey)
    {
        var seen = new HashSet<(HotkeyModifiers Modifiers, uint VirtualKey)>();
        if (seen.Add(current))
        {
            yield return current;
        }

        foreach (var candidate in fallbacks)
        {
            if (candidate.Modifiers == excludeModifiers && candidate.VirtualKey == excludeVirtualKey)
            {
                continue;
            }

            if (HotkeySafety.IsUnsafeGlobalHotkey(candidate.Modifiers, candidate.VirtualKey))
            {
                continue;
            }

            if (seen.Add(candidate))
            {
                yield return candidate;
            }
        }
    }
}

public sealed record HotkeyFallbackResult(
    bool Success,
    InputBridgeOptions Options,
    bool MainChanged,
    bool RetryChanged,
    bool RetryDisabled);
