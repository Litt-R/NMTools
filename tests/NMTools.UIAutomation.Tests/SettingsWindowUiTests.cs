using System.Text.Json;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using NMTools.Core;
using Xunit;

namespace NMTools.UIAutomation.Tests;

public sealed class SettingsWindowUiTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private static readonly string[] OrderedOptionNames =
    [
        "Claude (Ctrl + V)",
        "通用终端 (Ctrl + Shift + V)",
        "OpenCode (Shift + 鼠标中键)",
        "Emacs (Ctrl + Y)",
        "gVim (",
        "Terminal (鼠标中键)",
        "仅复制到剪贴板",
        "不执行任何动作",
    ];

    [RequiresNmToolsAppFact]
    public void DefaultLayout_ShowsConfiguredShortcutsAndMethods()
    {
        using var env = new IsolatedAppEnvironment();
        using var session = env.LaunchSettings();

        Assert.Equal("Enter", session.Find("EnterShortcutButton").Name);
        Assert.Equal("Ctrl + Enter", session.Find("ControlShiftVShortcutButton").Name);
        Assert.Equal("Ctrl + O", session.Find("OpenCodeShortcutButton").Name);
        Assert.Equal("Ctrl + Y", session.Find("EmacsShortcutButton").Name);
        Assert.Equal("Ctrl + G", session.Find("GvimShortcutButton").Name);
        Assert.Equal("Ctrl + T", session.Find("GenericTerminalShortcutButton").Name);
        Assert.Equal("未设置", session.Find("CustomShortcutButton").Name);
        Assert.Equal("点击后按键或点鼠标", session.Find("CustomInputButton").Name);
        Assert.Equal("Ctrl + Alt + Space", session.Find("GlobalHotkeyButton").Name);
        Assert.Equal("Ctrl + Alt + V", session.Find("RetryHotkeyButton").Name);
        Assert.Equal("400", session.Find("ClipboardSettleDelayTextBox").AsTextBox().Text);
        Assert.NotNull(session.TryFind("SyncDelayHelpButton"));

        Assert.Contains("Claude (Ctrl + V)", session.SelectedName("EnterPasteMethodComboBox"));
        Assert.Contains("通用终端 (Ctrl + Shift + V)", session.SelectedName("ControlShiftVPasteMethodComboBox"));
        Assert.Contains("OpenCode (Shift + 鼠标中键)", session.SelectedName("OpenCodePasteMethodComboBox"));
        Assert.Contains("Emacs (Ctrl + Y)", session.SelectedName("EmacsPasteMethodComboBox"));
        Assert.Contains("gVim", session.SelectedName("GvimPasteMethodComboBox"));
        Assert.Contains("Terminal (鼠标中键)", session.SelectedName("GenericTerminalPasteMethodComboBox"));

        Assert.Equal(ToggleState.Off, session.Find("AutoStartCheckBox").AsCheckBox().ToggleState);
        Assert.Null(session.TryFind("CustomClearButton"));
    }

    [RequiresNmToolsAppFact]
    public void DropDownList_ListsOptionsInSettingsOrder()
    {
        using var env = new IsolatedAppEnvironment();
        using var session = env.LaunchSettings();

        var items = session.ExpandAndGetItems(session.Combo("EnterPasteMethodComboBox"));

        Assert.Equal(OrderedOptionNames.Length, items.Count);
        for (var i = 0; i < OrderedOptionNames.Length; i++)
        {
            Assert.Contains(OrderedOptionNames[i], items[i].Name);
        }
    }

    [RequiresNmToolsAppFact]
    public void DropDownPopup_IsAlignedWithComboBox()
    {
        using var env = new IsolatedAppEnvironment();
        using var session = env.LaunchSettings();

        foreach (var id in new[] { "EnterPasteMethodComboBox", "GenericTerminalPasteMethodComboBox" })
        {
            var combo = session.Combo(id);
            var comboRect = combo.BoundingRectangle;
            var items = session.ExpandAndGetItems(combo);

            foreach (var item in items)
            {
                var rect = item.BoundingRectangle;
                Assert.True(
                    rect.Left >= comboRect.Left && rect.Left - comboRect.Left <= 24,
                    $"{id}: popup item left edge {rect.Left} is not aligned with combo box left edge {comboRect.Left}.");
                Assert.True(
                    rect.Right <= comboRect.Right + 1 && comboRect.Right - rect.Right <= 24,
                    $"{id}: popup item right edge {rect.Right} is not aligned with combo box right edge {comboRect.Right}.");
            }

            combo.Collapse();
        }
    }

    [RequiresNmToolsAppFact]
    public void SelectingMethodAndSaving_PersistsChoice()
    {
        using var env = new IsolatedAppEnvironment();
        using (var session = env.LaunchSettings())
        {
            session.SelectOption("EnterPasteMethodComboBox", "通用终端 (Ctrl + Shift + V)");
            session.ClickSave();
        }

        using var saved = env.ReadSettings();
        Assert.Equal((int)PasteMethod.ControlShiftV, MethodOf(saved, "Enter"));
    }

    [RequiresNmToolsAppFact]
    public void FirstDropDownItem_CanBeSelected()
    {
        using var env = new IsolatedAppEnvironment();
        using (var session = env.LaunchSettings())
        {
            session.SelectOption("GenericTerminalPasteMethodComboBox", "Claude (Ctrl + V)");
            session.ClickSave();
        }

        using var saved = env.ReadSettings();
        Assert.Equal((int)PasteMethod.ControlV, MethodOf(saved, "GenericTerminal"));
    }

    [RequiresNmToolsAppFact]
    public void CustomRow_OneSidedSave_ShowsPromptAndDoesNotSave()
    {
        using var env = new IsolatedAppEnvironment();
        using var session = env.LaunchSettings();

        session.EnsureSettingsWindowIsForeground();
        session.Invoke("CustomShortcutButton");
        Assert.Equal("请按键…", session.Find("CustomShortcutButton").Name);
        Press(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_K);
        IsolatedAppEnvironment.WaitFor(() => session.Find("CustomShortcutButton").Name == "Ctrl + K", Timeout);

        session.ClickSaveExpectingPrompt();
        var prompt = session.WaitForDialog("NMTools - 自定义未设置完整");
        prompt.FindFirstDescendant(cf => cf.ByControlType(FlaUI.Core.Definitions.ControlType.Button))!
            .AsButton().Invoke();

        Assert.False(File.Exists(env.SettingsPath));
        Assert.False(session.HasExited);
        Assert.NotNull(session.TryFind("CustomClearButton"));
    }

    [RequiresNmToolsAppFact]
    public void CustomRow_ClearButton_ResetsBothSides()
    {
        using var env = new IsolatedAppEnvironment();
        env.SeedSettings(new PasteShortcutBindings()
            .SetShortcut(PasteShortcutAction.Custom, new PasteShortcut(HotkeyModifiers.Control, 0x4B))
            .SetCustomInput(new RemoteInput(HotkeyModifiers.Shift, 0, RemoteMouseButton.Middle)));
        using (var session = env.LaunchSettings())
        {
            Assert.Equal("Ctrl + K", session.Find("CustomShortcutButton").Name);
            Assert.Equal("Shift + 鼠标中键", session.Find("CustomInputButton").Name);

            session.Invoke("CustomClearButton");

            IsolatedAppEnvironment.WaitFor(() => session.Find("CustomShortcutButton").Name == "未设置", Timeout);
            Assert.Equal("点击后按键或点鼠标", session.Find("CustomInputButton").Name);
            IsolatedAppEnvironment.WaitFor(() => session.TryFind("CustomClearButton") is null, Timeout);

            session.ClickSave();
        }

        using var saved = env.ReadSettings();
        var custom = saved.RootElement.GetProperty("PasteBindings").GetProperty("Custom");
        Assert.Equal(JsonValueKind.Null, custom.GetProperty("Shortcut").ValueKind);
        Assert.Equal(JsonValueKind.Null, custom.GetProperty("CustomInput").ValueKind);
        Assert.Equal((int)PasteMethod.None, custom.GetProperty("Method").GetInt32());
    }

    [RequiresNmToolsAppFact]
    public void CustomRow_KeyboardRecording_BothSidesTakeEffect()
    {
        using var env = new IsolatedAppEnvironment();
        using (var session = env.LaunchSettings())
        {
            session.EnsureSettingsWindowIsForeground();

            session.Invoke("CustomShortcutButton");
            Press(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_K);
            IsolatedAppEnvironment.WaitFor(() => session.Find("CustomShortcutButton").Name == "Ctrl + K", Timeout);

            session.Invoke("CustomInputButton");
            Assert.Equal("请按键或点鼠标…", session.Find("CustomInputButton").Name);
            Press(VirtualKeyShort.CONTROL, VirtualKeyShort.ALT, VirtualKeyShort.KEY_P);
            IsolatedAppEnvironment.WaitFor(() => session.Find("CustomInputButton").Name == "Ctrl + Alt + P", Timeout);

            session.ClickSave();
        }

        using var saved = env.ReadSettings();
        var custom = saved.RootElement.GetProperty("PasteBindings").GetProperty("Custom");
        Assert.Equal((int)PasteMethod.CustomInput, custom.GetProperty("Method").GetInt32());
        Assert.Equal(0x4B, custom.GetProperty("Shortcut").GetProperty("VirtualKey").GetInt32());
        var input = custom.GetProperty("CustomInput");
        Assert.Equal(0x50, input.GetProperty("VirtualKey").GetInt32());
        Assert.Equal((int)(HotkeyModifiers.Control | HotkeyModifiers.Alt), input.GetProperty("Modifiers").GetInt32());
        Assert.Equal((int)RemoteMouseButton.None, input.GetProperty("MouseButton").GetInt32());
    }

    [RequiresNmToolsAppFact]
    public void CustomRow_ShiftMiddleClickRecording_IsStored()
    {
        using var env = new IsolatedAppEnvironment();
        using (var session = env.LaunchSettings())
        {
            session.EnsureSettingsWindowIsForeground();

            session.Invoke("CustomInputButton");
            var target = session.Find("CustomInputButton").GetClickablePoint();
            Keyboard.Press(VirtualKeyShort.SHIFT);
            try
            {
                Mouse.Click(target, MouseButton.Middle);
            }
            finally
            {
                Keyboard.Release(VirtualKeyShort.SHIFT);
            }

            IsolatedAppEnvironment.WaitFor(
                () => session.Find("CustomInputButton").Name == "Shift + 鼠标中键",
                Timeout,
                $"Middle-click was not recorded; button shows '{session.Find("CustomInputButton").Name}', target point {target}.");
            Assert.NotNull(session.TryFind("CustomClearButton"));

            session.EnsureSettingsWindowIsForeground();
            session.Invoke("CustomShortcutButton");
            IsolatedAppEnvironment.WaitFor(
                () => session.Find("CustomShortcutButton").Name == "请按键…",
                Timeout,
                "The left side did not enter recording mode.");
            Thread.Sleep(300);
            Press(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_K);
            IsolatedAppEnvironment.WaitFor(
                () => session.Find("CustomShortcutButton").Name == "Ctrl + K",
                Timeout,
                $"Left side shows '{session.Find("CustomShortcutButton").Name}' instead of 'Ctrl + K'.");

            session.ClickSave();
        }

        using var saved = env.ReadSettings();
        var input = saved.RootElement.GetProperty("PasteBindings").GetProperty("Custom").GetProperty("CustomInput");
        Assert.Equal((int)RemoteMouseButton.Middle, input.GetProperty("MouseButton").GetInt32());
        Assert.Equal((int)HotkeyModifiers.Shift, input.GetProperty("Modifiers").GetInt32());
        Assert.Equal(0, input.GetProperty("VirtualKey").GetInt32());
    }

    [RequiresNmToolsAppFact]
    public void CloseWithoutChanges_ClosesImmediately()
    {
        using var env = new IsolatedAppEnvironment();
        using var session = env.LaunchSettings();

        session.Invoke("SettingsCloseButton");

        IsolatedAppEnvironment.WaitFor(() => session.HasExited, Timeout, "The app did not exit after closing an unmodified settings window.");
        Assert.False(File.Exists(env.SettingsPath));
    }

    [RequiresNmToolsAppFact]
    public void CloseWithChanges_AsksAndDiscardsWhenDeclined()
    {
        using var env = new IsolatedAppEnvironment();
        using var session = env.LaunchSettings();

        session.SelectOption("EnterPasteMethodComboBox", "Emacs (Ctrl + Y)");
        session.Invoke("SettingsCloseButton");

        var dialog = session.WaitForDialog("NMTools - 保存设置");
        dialog.FindFirstDescendant(cf => cf.ByName("不保存"))!.AsButton().Invoke();

        IsolatedAppEnvironment.WaitFor(() => session.HasExited, Timeout);
        Assert.False(File.Exists(env.SettingsPath));
    }

    [RequiresNmToolsAppFact]
    public void AutoStart_IsDisabledWhenLauncherIsMissing()
    {
        using var env = new IsolatedAppEnvironment(withLauncher: false);
        using var session = env.LaunchSettings();

        var checkBox = session.Find("AutoStartCheckBox");
        Assert.False(checkBox.IsEnabled);
        Assert.Equal(ToggleState.Off, checkBox.AsCheckBox().ToggleState);
    }

    [RequiresNmToolsAppFact]
    public void AutoStart_EnableAndDisable_UpdatesStartupShortcutWithWindowlessCommand()
    {
        using var env = new IsolatedAppEnvironment(withLauncher: true);
        Assert.Null(env.ReadAutoStartShortcut());

        using (var session = env.LaunchSettings())
        {
            var checkBox = session.Find("AutoStartCheckBox");
            Assert.True(checkBox.IsEnabled);
            Assert.Equal(ToggleState.Off, checkBox.AsCheckBox().ToggleState);

            checkBox.AsCheckBox().IsChecked = true;
            session.ClickSave();
        }

        IsolatedAppEnvironment.WaitFor(() => env.ReadAutoStartShortcut() is not null, Timeout);
        var shortcut = env.ReadAutoStartShortcut();
        Assert.Equal("wscript.exe", Path.GetFileName(shortcut!.Value.Target), ignoreCase: true);
        // 末尾的 --tray 让开机自启动只驻留托盘、不弹主窗口。
        Assert.Equal($"//B //Nologo \"{env.LauncherPath}\" --tray", shortcut.Value.Arguments, ignoreCase: true);

        using (var session = env.LaunchSettings())
        {
            var checkBox = session.Find("AutoStartCheckBox").AsCheckBox();
            Assert.Equal(ToggleState.On, checkBox.ToggleState);

            checkBox.IsChecked = false;
            session.ClickSave();
        }

        IsolatedAppEnvironment.WaitFor(() => env.ReadAutoStartShortcut() is null, Timeout);
    }

    [RequiresNmToolsAppFact]
    public void AutoStart_ToggleThenDecline_DoesNotCreateStartupShortcut()
    {
        using var env = new IsolatedAppEnvironment(withLauncher: true);
        using var session = env.LaunchSettings();

        session.Find("AutoStartCheckBox").AsCheckBox().IsChecked = true;
        session.Invoke("SettingsCloseButton");
        var dialog = session.WaitForDialog("NMTools - 保存设置");
        dialog.FindFirstDescendant(cf => cf.ByName("不保存"))!.AsButton().Invoke();

        IsolatedAppEnvironment.WaitFor(() => session.HasExited, Timeout);
        Assert.Null(env.ReadAutoStartShortcut());
    }

    [RequiresNmToolsAppFact]
    public void SettingsWindow_KeepsAllRowsReachable()
    {
        using var env = new IsolatedAppEnvironment();
        using var session = env.LaunchSettings();

        // 设置窗口加了「自动更新」分组后会变高，必须确认没有把既有的行挤出屏幕或挤出可滚动区域，
        // 否则用户（和下面这些依赖真实键盘输入的测试）会点不到控件。
        var window = session.Window.BoundingRectangle;
        var screen = System.Windows.Forms.Screen.FromRectangle(
            new System.Drawing.Rectangle(
                (int)window.Left,
                (int)window.Top,
                (int)window.Width,
                (int)window.Height)).WorkingArea;

        Assert.True(window.Height <= screen.Height, $"设置窗口高 {window.Height}，超出屏幕可用高度 {screen.Height}。");
        Assert.True(window.Top >= screen.Top - 1, "设置窗口顶部超出屏幕工作区。");
        Assert.True(window.Bottom <= screen.Bottom + 1, "设置窗口底部超出屏幕工作区，保存按钮可能点不到。");
    }

    [RequiresNmToolsAppFact]
    public void SettingsWindow_HelpTextIsNotClippedByControls()
    {
        using var env = new IsolatedAppEnvironment();
        using var session = env.LaunchSettings();

        // 每一行都是「说明文字在左、控件在右」的两列布局。说明写长一点就会被右列压住，
        // 出现肉眼可见的文字截断。这里逐行断言两者的边界不相交。
        var rows = new (string TextId, string ControlId)[]
        {
            ("GlobalHotkeyHelpText", "GlobalHotkeyButton"),
            ("RetryHotkeyHelpText", "RetryHotkeyButton"),
        };

        foreach (var (textId, controlId) in rows)
        {
            var text = session.TryFind(textId)
                ?? throw new InvalidOperationException($"找不到说明文字 {textId}");
            var control = session.Find(controlId);

            var textRect = text.BoundingRectangle;
            var controlRect = control.BoundingRectangle;

            Assert.True(
                textRect.Right <= controlRect.Left + 1,
                $"{textId} 的右边界 {textRect.Right} 与 {controlId} 的左边界 {controlRect.Left} 重叠，文字会被遮挡。");
        }
    }

    [RequiresNmToolsAppFact]
    public void UpdateGroup_ShowsCurrentVersionAndDefaultsToUnchecked()
    {
        using var env = new IsolatedAppEnvironment();
        using var session = env.LaunchSettings();

        var versionText = session.Find("CurrentVersionText").Name;
        Assert.Matches(@"^当前 v\d+\.\d+", versionText);

        Assert.Contains("稳定版", session.SelectedName("UpdateChannelComboBox"));

        var checkBox = session.Find("CheckUpdatesOnStartupCheckBox").AsCheckBox();
        Assert.Equal(ToggleState.Off, checkBox.ToggleState);

        // UI 自动化环境不注入更新服务，按钮必须禁用：测试不得发起真实网络请求。
        var button = session.Find("CheckUpdateButton");
        Assert.False(button.IsEnabled);
    }

    [RequiresNmToolsAppFact]
    public void UpdateGroup_ChannelSelectionPersists()
    {
        using var env = new IsolatedAppEnvironment();
        using (var session = env.LaunchSettings())
        {
            Assert.Contains("稳定版", session.SelectedName("UpdateChannelComboBox"));
            session.SelectOption("UpdateChannelComboBox", "抢先体验版", "UpdateChannelOption");
            Assert.Contains(
                "抢先体验版",
                session.Find("UpdateChannelHintText").Name);
            session.ClickSave();
        }

        using var saved = env.ReadSettings();
        Assert.Equal(1, saved.RootElement.GetProperty("UpdateChannel").GetInt32());

        using var reopened = env.LaunchSettings();
        Assert.Contains("抢先体验版", reopened.SelectedName("UpdateChannelComboBox"));
    }

    [RequiresNmToolsAppFact]
    public void UpdateGroup_EnablingPersistsFlag()
    {
        using var env = new IsolatedAppEnvironment();
        using (var session = env.LaunchSettings())
        {
            session.Find("CheckUpdatesOnStartupCheckBox").AsCheckBox().IsChecked = true;
            session.ClickSave();
        }

        using var saved = env.ReadSettings();
        Assert.True(saved.RootElement.GetProperty("CheckUpdatesOnStartup").GetBoolean());

        // 重开设置窗口时勾选状态必须回读，否则用户会以为设置没保存。
        using var reopened = env.LaunchSettings();
        Assert.Equal(ToggleState.On, reopened.Find("CheckUpdatesOnStartupCheckBox").AsCheckBox().ToggleState);
    }

    [RequiresNmToolsAppFact]
    public void UpdateGroup_ToggleThenDecline_DoesNotPersist()
    {
        using var env = new IsolatedAppEnvironment();
        using var session = env.LaunchSettings();

        session.Find("CheckUpdatesOnStartupCheckBox").AsCheckBox().IsChecked = true;
        session.Invoke("SettingsCloseButton");
        var dialog = session.WaitForDialog("NMTools - 保存设置");
        dialog.FindFirstDescendant(cf => cf.ByName("不保存"))!.AsButton().Invoke();

        IsolatedAppEnvironment.WaitFor(() => session.HasExited, Timeout);
        Assert.False(File.Exists(env.SettingsPath));
    }

    [RequiresNmToolsAppFact]
    public void GlobalHotkey_CanRecordDefaultShortcut_Alone()
    {
        using var env = new IsolatedAppEnvironment();
        using var session = env.LaunchSettings();

        session.EnsureSettingsWindowIsForeground();
        session.Find("GlobalHotkeyButton").Click();
        IsolatedAppEnvironment.WaitFor(
            () => session.Find("GlobalHotkeyButton").Name == "请按键…",
            Timeout,
            "点击按钮没有进入录入状态。");

        PressWithModifiers(VirtualKeyShort.CONTROL, VirtualKeyShort.ALT, VirtualKeyShort.SPACE);
        IsolatedAppEnvironment.WaitFor(
            () => session.Find("GlobalHotkeyButton").Name == "Ctrl + Alt + Space",
            Timeout,
            $"单独录入 Ctrl + Alt + Space 失败，按钮显示 '{session.Find("GlobalHotkeyButton").Name}'。");
    }

    [RequiresNmToolsAppFact]
    public void GlobalHotkey_ChangeBackToDefault_AfterSettingAnotherShortcut()
    {
        using var env = new IsolatedAppEnvironment();
        using var session = env.LaunchSettings();

        session.EnsureSettingsWindowIsForeground();

        session.Find("GlobalHotkeyButton").Click();
        IsolatedAppEnvironment.WaitFor(
            () => session.Find("GlobalHotkeyButton").Name == "请按键…",
            Timeout,
            "第一次点击没有进入录入状态。");
        Press(VirtualKeyShort.CONTROL, VirtualKeyShort.ALT, VirtualKeyShort.KEY_K);
        IsolatedAppEnvironment.WaitFor(
            () => session.Find("GlobalHotkeyButton").Name == "Ctrl + Alt + K",
            Timeout,
            $"第一次录入没有生效，按钮显示 '{session.Find("GlobalHotkeyButton").Name}'。");

        session.Find("GlobalHotkeyButton").Click();
        IsolatedAppEnvironment.WaitFor(
            () => session.Find("GlobalHotkeyButton").Name == "请按键…",
            Timeout,
            "第二次点击没有进入录入状态。");
        PressWithModifiers(VirtualKeyShort.CONTROL, VirtualKeyShort.ALT, VirtualKeyShort.SPACE);
        IsolatedAppEnvironment.WaitFor(
            () => session.Find("GlobalHotkeyButton").Name == "Ctrl + Alt + Space",
            Timeout,
            $"改回默认快捷键失败，按钮显示 '{session.Find("GlobalHotkeyButton").Name}'。");
    }

    [RequiresNmToolsAppFact]
    public void GlobalHotkey_CanBeRecordedTwiceInARow()
    {
        using var env = new IsolatedAppEnvironment();
        using var session = env.LaunchSettings();

        session.EnsureSettingsWindowIsForeground();
        session.Find("GlobalHotkeyButton").Click();
        IsolatedAppEnvironment.WaitFor(
            () => session.Find("GlobalHotkeyButton").Name == "请按键…",
            Timeout,
            "第一次点击没有进入录入状态。");
        Press(VirtualKeyShort.CONTROL, VirtualKeyShort.ALT, VirtualKeyShort.KEY_B);
        IsolatedAppEnvironment.WaitFor(
            () => session.Find("GlobalHotkeyButton").Name == "Ctrl + Alt + B",
            Timeout,
            "第一次录入没有生效。");

        session.Find("GlobalHotkeyButton").Click();
        IsolatedAppEnvironment.WaitFor(
            () => session.Find("GlobalHotkeyButton").Name == "请按键…",
            Timeout,
            "第二次点击没有进入录入状态。");
        Press(VirtualKeyShort.CONTROL, VirtualKeyShort.ALT, VirtualKeyShort.KEY_K);
        IsolatedAppEnvironment.WaitFor(
            () => session.Find("GlobalHotkeyButton").Name == "Ctrl + Alt + K",
            Timeout,
            $"第二次录入没有生效，按钮显示 '{session.Find("GlobalHotkeyButton").Name}'。");
    }

    [RequiresNmToolsAppFact]
    public void GlobalHotkey_ThenRetryHotkey_BothCanBeRecorded()
    {
        using var env = new IsolatedAppEnvironment();
        using var session = env.LaunchSettings();

        session.EnsureSettingsWindowIsForeground();
        session.Find("GlobalHotkeyButton").Click();
        IsolatedAppEnvironment.WaitFor(
            () => session.Find("GlobalHotkeyButton").Name == "请按键…",
            Timeout,
            "点击全局快捷键按钮没有进入录入状态。");
        Press(VirtualKeyShort.CONTROL, VirtualKeyShort.ALT, VirtualKeyShort.KEY_K);
        IsolatedAppEnvironment.WaitFor(
            () => session.Find("GlobalHotkeyButton").Name == "Ctrl + Alt + K",
            Timeout,
            "全局快捷键录入没有生效。");

        session.Find("RetryHotkeyButton").Click();
        IsolatedAppEnvironment.WaitFor(
            () => session.Find("RetryHotkeyButton").Name == "请按键…",
            Timeout,
            "录入全局快捷键后点击重试按钮没有进入录入状态。");
        Press(VirtualKeyShort.CONTROL, VirtualKeyShort.ALT, VirtualKeyShort.KEY_W);
        IsolatedAppEnvironment.WaitFor(
            () => session.Find("RetryHotkeyButton").Name == "Ctrl + Alt + W",
            Timeout,
            $"重试快捷键录入没有生效，按钮显示 '{session.Find("RetryHotkeyButton").Name}'。");
    }

    [RequiresNmToolsAppFact]
    public void GlobalHotkey_ClickBlankThenRecordAgain_Works()
    {
        using var env = new IsolatedAppEnvironment();
        using var session = env.LaunchSettings();

        session.EnsureSettingsWindowIsForeground();
        session.Find("GlobalHotkeyButton").Click();
        IsolatedAppEnvironment.WaitFor(
            () => session.Find("GlobalHotkeyButton").Name == "请按键…",
            Timeout,
            "第一次点击没有进入录入状态。");
        Press(VirtualKeyShort.CONTROL, VirtualKeyShort.ALT, VirtualKeyShort.KEY_B);
        IsolatedAppEnvironment.WaitFor(
            () => session.Find("GlobalHotkeyButton").Name == "Ctrl + Alt + B",
            Timeout,
            "第一次录入没有生效。");

        var window = session.Window.BoundingRectangle;
        Mouse.Click(new System.Drawing.Point((int)window.Left + 40, (int)window.Top + 30));
        session.Find("GlobalHotkeyButton").Click();
        IsolatedAppEnvironment.WaitFor(
            () => session.Find("GlobalHotkeyButton").Name == "请按键…",
            Timeout,
            "点击空白后重新点击按钮没有进入录入状态。");
        Press(VirtualKeyShort.CONTROL, VirtualKeyShort.ALT, VirtualKeyShort.KEY_K);
        IsolatedAppEnvironment.WaitFor(
            () => session.Find("GlobalHotkeyButton").Name == "Ctrl + Alt + K",
            Timeout,
            $"第二次录入没有生效，按钮显示 '{session.Find("GlobalHotkeyButton").Name}'。");
    }

    [RequiresNmToolsAppFact]
    public void GlobalHotkey_ClickLeftEdgeAfterRecording_StillEntersRecording()
    {
        using var env = new IsolatedAppEnvironment();
        using var session = env.LaunchSettings();

        session.EnsureSettingsWindowIsForeground();
        var button = session.Find("GlobalHotkeyButton");
        var originalRect = button.BoundingRectangle;
        button.Click();
        IsolatedAppEnvironment.WaitFor(
            () => session.Find("GlobalHotkeyButton").Name == "请按键…",
            Timeout,
            "第一次点击没有进入录入状态。");
        Press(VirtualKeyShort.CONTROL, VirtualKeyShort.ALT, VirtualKeyShort.KEY_B);
        IsolatedAppEnvironment.WaitFor(
            () => session.Find("GlobalHotkeyButton").Name == "Ctrl + Alt + B",
            Timeout,
            "第一次录入没有生效。");

        // 录入后按钮变窄，用户再次点击原来按钮左侧的位置就可能落空。
        var leftEdge = new System.Drawing.Point(
            (int)originalRect.Left + 6,
            (int)(originalRect.Top + originalRect.Height / 2));
        Mouse.Click(leftEdge);

        var enteredRecording = session.Find("GlobalHotkeyButton").Name == "请按键…";
        Press(VirtualKeyShort.CONTROL, VirtualKeyShort.ALT, VirtualKeyShort.KEY_K);
        IsolatedAppEnvironment.WaitFor(
            () => session.Find("GlobalHotkeyButton").Name == "Ctrl + Alt + K",
            Timeout,
            $"点击原按钮左边缘没有进入录入状态（enteredRecording={enteredRecording}），"
            + $"按钮现在显示 '{session.Find("GlobalHotkeyButton").Name}'。");
    }

    [RequiresNmToolsAppFact]
    public void RetryHotkey_CanBeChangedAndSaved()
    {
        using var env = new IsolatedAppEnvironment();
        using (var session = env.LaunchSettings())
        {
            session.EnsureSettingsWindowIsForeground();
            session.Invoke("RetryHotkeyButton");
            IsolatedAppEnvironment.WaitFor(
                () => session.Find("RetryHotkeyButton").Name == "请按键…",
                Timeout,
                "点击重试快捷键按钮没有进入录入状态。");
            Press(VirtualKeyShort.CONTROL, VirtualKeyShort.ALT, VirtualKeyShort.KEY_W);
            IsolatedAppEnvironment.WaitFor(
                () => session.Find("RetryHotkeyButton").Name == "Ctrl + Alt + W",
                Timeout,
                $"重试快捷键录入没有生效，按钮显示 '{session.Find("RetryHotkeyButton").Name}'。");

            session.ClickSave();
        }

        using var saved = env.ReadSettings();
        Assert.Equal(
            (int)(HotkeyModifiers.Control | HotkeyModifiers.Alt),
            saved.RootElement.GetProperty("RetryHotkeyModifiers").GetInt32());
        Assert.Equal(0x57, saved.RootElement.GetProperty("RetryHotkeyVirtualKey").GetInt32());
    }

    [RequiresNmToolsAppFact]
    public void RetryHotkey_CanBeClearedAndSaved()
    {
        using var env = new IsolatedAppEnvironment();
        using (var session = env.LaunchSettings())
        {
            session.EnsureSettingsWindowIsForeground();
            session.Invoke("RetryHotkeyButton");
            IsolatedAppEnvironment.WaitFor(
                () => session.Find("RetryHotkeyButton").Name == "请按键…",
                Timeout,
                "点击重试快捷键按钮没有进入录入状态。");

            Press(VirtualKeyShort.DELETE);
            IsolatedAppEnvironment.WaitFor(
                () => session.Find("RetryHotkeyButton").Name == "未设置",
                Timeout,
                "按 Delete 没有清空重试快捷键。");

            session.ClickSave();
        }

        using var saved = env.ReadSettings();
        Assert.Equal(0, saved.RootElement.GetProperty("RetryHotkeyModifiers").GetInt32());
        Assert.Equal(0, saved.RootElement.GetProperty("RetryHotkeyVirtualKey").GetInt32());
    }

    [RequiresNmToolsAppFact]
    public void RetryHotkey_ClearSaveReopen_ShowsUnset()
    {
        using var env = new IsolatedAppEnvironment();
        using (var session = env.LaunchSettings())
        {
            session.EnsureSettingsWindowIsForeground();
            session.Invoke("RetryHotkeyButton");
            IsolatedAppEnvironment.WaitFor(
                () => session.Find("RetryHotkeyButton").Name == "请按键…",
                Timeout,
                "点击重试快捷键按钮没有进入录入状态。");
            Press(VirtualKeyShort.DELETE);
            IsolatedAppEnvironment.WaitFor(
                () => session.Find("RetryHotkeyButton").Name == "未设置",
                Timeout,
                "按 Delete 没有清空重试快捷键。");
            session.ClickSave();
        }

        using (var reopened = env.LaunchSettings())
        {
            Assert.Equal("未设置", reopened.Find("RetryHotkeyButton").Name);
        }
    }

    [RequiresNmToolsAppFact]
    public void GlobalHotkey_RecordedFiveTimesInARow_EachValueSticks()
    {
        using var env = new IsolatedAppEnvironment();
        using (var session = env.LaunchSettings())
        {
            session.EnsureSettingsWindowIsForeground();

            var entries = new (VirtualKeyShort Key, string Text)[]
            {
                (VirtualKeyShort.KEY_B, "Ctrl + Alt + B"),
                (VirtualKeyShort.KEY_C, "Ctrl + Alt + C"),
                (VirtualKeyShort.KEY_D, "Ctrl + Alt + D"),
                (VirtualKeyShort.KEY_E, "Ctrl + Alt + E"),
                (VirtualKeyShort.KEY_F, "Ctrl + Alt + F"),
            };

            foreach (var (key, text) in entries)
            {
                session.Find("GlobalHotkeyButton").Click();
                IsolatedAppEnvironment.WaitFor(
                    () => session.Find("GlobalHotkeyButton").Name == "请按键…",
                    Timeout,
                    $"录入 {text} 前点击没有进入录入状态。");
                Press(VirtualKeyShort.CONTROL, VirtualKeyShort.ALT, key);
                IsolatedAppEnvironment.WaitFor(
                    () => session.Find("GlobalHotkeyButton").Name == text,
                    Timeout,
                    $"连续录入 {text} 失败，按钮显示 '{session.Find("GlobalHotkeyButton").Name}'。");
            }

            session.ClickSave();
        }

        using var saved = env.ReadSettings();
        Assert.Equal(0x46, saved.RootElement.GetProperty("HotkeyVirtualKey").GetInt32());
    }

    [RequiresNmToolsAppFact]
    public void ShortcutRecording_ClickSameButtonWhileEditing_StaysInEditing()
    {
        using var env = new IsolatedAppEnvironment();
        using var session = env.LaunchSettings();

        session.EnsureSettingsWindowIsForeground();
        session.Find("GlobalHotkeyButton").Click();
        IsolatedAppEnvironment.WaitFor(
            () => session.Find("GlobalHotkeyButton").Name == "请按键…",
            Timeout,
            "第一次点击没有进入录入状态。");

        session.Find("GlobalHotkeyButton").Click();
        Assert.Equal("请按键…", session.Find("GlobalHotkeyButton").Name);
        Press(VirtualKeyShort.CONTROL, VirtualKeyShort.ALT, VirtualKeyShort.KEY_K);
        IsolatedAppEnvironment.WaitFor(
            () => session.Find("GlobalHotkeyButton").Name == "Ctrl + Alt + K",
            Timeout,
            $"重复点击后录入失败，按钮显示 '{session.Find("GlobalHotkeyButton").Name}'。");
    }

    [RequiresNmToolsAppFact]
    public void ShortcutRecording_ClickOtherButtonWhileEditing_SwitchesRecording()
    {
        using var env = new IsolatedAppEnvironment();
        using var session = env.LaunchSettings();

        session.EnsureSettingsWindowIsForeground();
        session.Find("GlobalHotkeyButton").Click();
        IsolatedAppEnvironment.WaitFor(
            () => session.Find("GlobalHotkeyButton").Name == "请按键…",
            Timeout,
            "点击全局快捷键按钮没有进入录入状态。");

        session.Find("RetryHotkeyButton").Click();
        IsolatedAppEnvironment.WaitFor(
            () => session.Find("RetryHotkeyButton").Name == "请按键…",
            Timeout,
            "切换到重试快捷键按钮失败。");
        Assert.Equal("Ctrl + Alt + Space", session.Find("GlobalHotkeyButton").Name);

        Press(VirtualKeyShort.CONTROL, VirtualKeyShort.ALT, VirtualKeyShort.KEY_W);
        IsolatedAppEnvironment.WaitFor(
            () => session.Find("RetryHotkeyButton").Name == "Ctrl + Alt + W",
            Timeout,
            $"切换后录入重试快捷键失败，按钮显示 '{session.Find("RetryHotkeyButton").Name}'。");
    }

    [RequiresNmToolsAppFact]
    public void SettingsCategories_SwitchPreservesUnsavedChangesAndSavesAll()
    {
        using var env = new IsolatedAppEnvironment();
        using (var session = env.LaunchSettings())
        {
            session.Find("ClipboardSettleDelayTextBox").AsTextBox().Text = "550";

            session.ShowCategory("SettingsNavPaste");
            session.SelectOption("EnterPasteMethodComboBox", "通用终端 (Ctrl + Shift + V)");

            session.ShowCategory("SettingsNavStartup");
            session.Find("VisualEffectsCheckBox").AsCheckBox().IsChecked = false;

            session.ShowCategory("SettingsNavUpdate");
            session.Find("CheckUpdatesOnStartupCheckBox").AsCheckBox().IsChecked = true;

            session.ShowCategory("SettingsNavHotkeys");
            Assert.Equal("550", session.Find("ClipboardSettleDelayTextBox").AsTextBox().Text);
            session.ClickSave();
        }

        using var saved = env.ReadSettings();
        Assert.Equal(550, saved.RootElement.GetProperty("ClipboardSettleDelayMilliseconds").GetInt32());
        Assert.Equal((int)PasteMethod.ControlShiftV, MethodOf(saved, "Enter"));
        Assert.False(saved.RootElement.GetProperty("EnableVisualEffects").GetBoolean());
        Assert.True(saved.RootElement.GetProperty("CheckUpdatesOnStartup").GetBoolean());
    }

    [RequiresNmToolsAppFact]
    public void ExtensionCategory_ShowsImagePasteGuidance()
    {
        using var env = new IsolatedAppEnvironment();
        using var session = env.LaunchSettings();

        session.ShowCategory("SettingsNavExtension");
        var guidance = session.Find("ExtensionImagePasteGuidance");

        Assert.Contains("b2img", guidance.Name);
        Assert.Contains("Claude", guidance.Name);
        Assert.Contains("OpenCode", guidance.Name);
    }

    [RequiresNmToolsAppFact]
    public void SettingsWindow_OpenAndSaveThreeTimes_PersistsLastValue()
    {
        using var env = new IsolatedAppEnvironment();

        for (var i = 0; i < 3; i++)
        {
            using var session = env.LaunchSettings();
            session.Find("ClipboardSettleDelayTextBox").AsTextBox().Text = (500 + i * 50).ToString();
            session.ClickSave();
        }

        using var saved = env.ReadSettings();
        Assert.Equal(600, saved.RootElement.GetProperty("ClipboardSettleDelayMilliseconds").GetInt32());
    }

    [RequiresNmToolsAppFact]
    public void SettingsWindow_ChangeMultipleFieldsRepeatedly_PersistsAll()
    {
        using var env = new IsolatedAppEnvironment();
        using (var session = env.LaunchSettings())
        {
            session.EnsureSettingsWindowIsForeground();

            foreach (var (key, text) in new (VirtualKeyShort Key, string Text)[]
                     {
                         (VirtualKeyShort.KEY_B, "Ctrl + Alt + B"),
                         (VirtualKeyShort.KEY_C, "Ctrl + Alt + C"),
                         (VirtualKeyShort.KEY_D, "Ctrl + Alt + D"),
                     })
            {
                session.Invoke("GlobalHotkeyButton");
                IsolatedAppEnvironment.WaitFor(
                    () => session.Find("GlobalHotkeyButton").Name == "请按键…",
                    Timeout,
                    "主快捷键没有进入录入状态。");
                Press(VirtualKeyShort.CONTROL, VirtualKeyShort.ALT, key);
                IsolatedAppEnvironment.WaitFor(
                    () => session.Find("GlobalHotkeyButton").Name == text,
                    Timeout,
                    $"主快捷键连续修改失败，按钮显示 '{session.Find("GlobalHotkeyButton").Name}'。");
            }

            foreach (var (key, text) in new (VirtualKeyShort Key, string Text)[]
                     {
                         (VirtualKeyShort.KEY_W, "Ctrl + Alt + W"),
                         (VirtualKeyShort.KEY_X, "Ctrl + Alt + X"),
                         (VirtualKeyShort.KEY_Y, "Ctrl + Alt + Y"),
                     })
            {
                session.Invoke("RetryHotkeyButton");
                IsolatedAppEnvironment.WaitFor(
                    () => session.Find("RetryHotkeyButton").Name == "请按键…",
                    Timeout,
                    "重试快捷键没有进入录入状态。");
                Press(VirtualKeyShort.CONTROL, VirtualKeyShort.ALT, key);
                IsolatedAppEnvironment.WaitFor(
                    () => session.Find("RetryHotkeyButton").Name == text,
                    Timeout,
                    $"重试快捷键连续修改失败，按钮显示 '{session.Find("RetryHotkeyButton").Name}'。");
            }

            foreach (var delay in new[] { "500", "600", "700" })
            {
                session.Find("ClipboardSettleDelayTextBox").AsTextBox().Text = delay;
            }

            session.SelectOption("EnterPasteMethodComboBox", "Emacs (Ctrl + Y)");
            session.SelectOption("EnterPasteMethodComboBox", "通用终端 (Ctrl + Shift + V)");
            session.SelectOption("ControlShiftVPasteMethodComboBox", "Claude (Ctrl + V)");

            session.ClickSave();
        }

        using var saved = env.ReadSettings();
        Assert.Equal(0x44, saved.RootElement.GetProperty("HotkeyVirtualKey").GetInt32());
        Assert.Equal(0x59, saved.RootElement.GetProperty("RetryHotkeyVirtualKey").GetInt32());
        Assert.Equal(700, saved.RootElement.GetProperty("ClipboardSettleDelayMilliseconds").GetInt32());
        Assert.Equal((int)PasteMethod.ControlShiftV, MethodOf(saved, "Enter"));
        Assert.Equal((int)PasteMethod.ControlV, MethodOf(saved, "ControlShiftV"));
    }

    [RequiresNmToolsAppFact]
    public void GlobalHotkey_CommonPasteShortcut_IsRejected()
    {
        using var env = new IsolatedAppEnvironment();
        using var session = env.LaunchSettings();

        session.EnsureSettingsWindowIsForeground();
        session.Invoke("GlobalHotkeyButton");
        IsolatedAppEnvironment.WaitFor(
            () => session.Find("GlobalHotkeyButton").Name == "请按键…",
            Timeout,
            "点击全局快捷键按钮没有进入录入状态。");

        Press(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_V);
        var dialog = session.WaitForDialog("NMTools - 快捷键冲突");
        dialog.FindFirstDescendant(cf => cf.ByControlType(ControlType.Button))!.AsButton().Invoke();

        Assert.Equal("请按键…", session.Find("GlobalHotkeyButton").Name);
        Press(VirtualKeyShort.CONTROL, VirtualKeyShort.ALT, VirtualKeyShort.KEY_K);
        IsolatedAppEnvironment.WaitFor(
            () => session.Find("GlobalHotkeyButton").Name == "Ctrl + Alt + K",
            Timeout,
            "拒绝常用快捷键后无法继续录入安全组合。");
    }

    [RequiresNmToolsAppFact]
    public void RetryHotkey_CommonPasteShortcut_IsRejected()
    {
        using var env = new IsolatedAppEnvironment();
        using var session = env.LaunchSettings();

        session.EnsureSettingsWindowIsForeground();
        session.Invoke("RetryHotkeyButton");
        IsolatedAppEnvironment.WaitFor(
            () => session.Find("RetryHotkeyButton").Name == "请按键…",
            Timeout,
            "点击重试快捷键按钮没有进入录入状态。");

        Press(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_V);
        var dialog = session.WaitForDialog("NMTools - 快捷键冲突");
        dialog.FindFirstDescendant(cf => cf.ByControlType(ControlType.Button))!.AsButton().Invoke();

        Assert.Equal("请按键…", session.Find("RetryHotkeyButton").Name);
        Press(VirtualKeyShort.DELETE);
        IsolatedAppEnvironment.WaitFor(
            () => session.Find("RetryHotkeyButton").Name == "未设置",
            Timeout,
            "拒绝 Ctrl + V 后无法按 Delete 清空重试快捷键。");
    }

    [RequiresNmToolsAppFact]
    public void SavedUnsafeRetryHotkey_IsRejectedOnSave()
    {
        using var env = new IsolatedAppEnvironment();
        env.SeedSettings(
            new PasteShortcutBindings(),
            HotkeyModifiers.Control,
            0x56); // 旧配置把重试键保存成了 Ctrl + V

        using var session = env.LaunchSettings();
        Assert.Equal("Ctrl + V", session.Find("RetryHotkeyButton").Name);

        session.ClickSaveExpectingPrompt();
        var dialog = session.WaitForDialog("NMTools - 快捷键冲突");
        dialog.FindFirstDescendant(cf => cf.ByControlType(ControlType.Button))!.AsButton().Invoke();
        Assert.False(session.HasExited);

        session.Invoke("RetryHotkeyButton");
        IsolatedAppEnvironment.WaitFor(
            () => session.Find("RetryHotkeyButton").Name == "请按键…",
            Timeout,
            "点击重试快捷键按钮没有进入录入状态。");
        Press(VirtualKeyShort.DELETE);
        IsolatedAppEnvironment.WaitFor(
            () => session.Find("RetryHotkeyButton").Name == "未设置",
            Timeout,
            "按 Delete 没有清空重试快捷键。");
        session.ClickSave();

        using var saved = env.ReadSettings();
        Assert.Equal(0, saved.RootElement.GetProperty("RetryHotkeyVirtualKey").GetInt32());
    }

    private static int MethodOf(JsonDocument document, string slot)
    {
        return document.RootElement
            .GetProperty("PasteBindings")
            .GetProperty(slot)
            .GetProperty("Method")
            .GetInt32();
    }

    private static void Press(params VirtualKeyShort[] keys)
    {
        Keyboard.TypeSimultaneously(keys);
    }

    /// <summary>
    /// 像真实用户一样先按住修饰键，再按主键。TypeSimultaneously 对 Ctrl+Alt+Space
    /// 这种系统菜单组合的时序不可靠，会得到和真实键盘不同的结果。
    /// </summary>
    private static void PressWithModifiers(
        VirtualKeyShort firstModifier,
        VirtualKeyShort secondModifier,
        VirtualKeyShort key)
    {
        Keyboard.Press(firstModifier);
        Keyboard.Press(secondModifier);
        try
        {
            Keyboard.Press(key);
            Keyboard.Release(key);
        }
        finally
        {
            Keyboard.Release(secondModifier);
            Keyboard.Release(firstModifier);
        }
    }
}
