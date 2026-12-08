namespace NMTools.Core;

/// <summary>
/// 常用系统/编辑快捷键的保护规则。
///
/// 全局热键会拦截当前 Windows 会话里所有应用的该组合：把 Ctrl+V 注册成全局热键后，
/// 用户在浏览器、编辑器和 NoMachine 里的每次粘贴都会被 NMTools 截获。若该组合又
/// 恰好等于程序发送的粘贴动作（例如 Ctrl+V），发送动作还会再次触发自己，形成死循环。
/// 因此这些组合必须在录入和启动注册两个入口都被拒绝，而不能等到用户发现“按了会卡死”。
/// </summary>
public static class HotkeySafety
{
    private static readonly (HotkeyModifiers Modifiers, uint VirtualKey, string Description)[] UnsafeShortcuts =
    [
        (HotkeyModifiers.Control, 0x41, "Ctrl + A（全选）"),
        (HotkeyModifiers.Control, 0x43, "Ctrl + C（复制）"),
        (HotkeyModifiers.Control, 0x46, "Ctrl + F（查找）"),
        (HotkeyModifiers.Control, 0x47, "Ctrl + G（查找下一个）"),
        (HotkeyModifiers.Control, 0x4E, "Ctrl + N（新建）"),
        (HotkeyModifiers.Control, 0x4F, "Ctrl + O（打开）"),
        (HotkeyModifiers.Control, 0x50, "Ctrl + P（打印）"),
        (HotkeyModifiers.Control, 0x53, "Ctrl + S（保存）"),
        (HotkeyModifiers.Control, 0x54, "Ctrl + T（新建标签页）"),
        (HotkeyModifiers.Control, 0x56, "Ctrl + V（粘贴）"),
        (HotkeyModifiers.Control, 0x57, "Ctrl + W（关闭标签页）"),
        (HotkeyModifiers.Control, 0x58, "Ctrl + X（剪切）"),
        (HotkeyModifiers.Control, 0x59, "Ctrl + Y（重做）"),
        (HotkeyModifiers.Control, 0x5A, "Ctrl + Z（撤销）"),
        (HotkeyModifiers.Control, 0x20, "Ctrl + Space（输入法切换）"),
        (HotkeyModifiers.Shift, 0x20, "Shift + Space（输入法全半角切换）"),
        (HotkeyModifiers.Control | HotkeyModifiers.Shift, 0x4E, "Ctrl + Shift + N"),
        (HotkeyModifiers.Control | HotkeyModifiers.Shift, 0x54, "Ctrl + Shift + T（恢复标签页）"),
        (HotkeyModifiers.Control | HotkeyModifiers.Shift, 0x56, "Ctrl + Shift + V（粘贴）"),
        (HotkeyModifiers.Control | HotkeyModifiers.Shift, 0x57, "Ctrl + Shift + W（关闭窗口）"),
        (HotkeyModifiers.Control | HotkeyModifiers.Shift, 0x5A, "Ctrl + Shift + Z（重做）"),
        (HotkeyModifiers.Alt, 0x09, "Alt + Tab（切换窗口）"),
        (HotkeyModifiers.Alt, 0x73, "Alt + F4（关闭窗口）"),
    ];

    /// <summary>
    /// 判断组合是否是会被全系统拦截、或会与粘贴动作形成循环的常用快捷键。
    /// </summary>
    public static bool IsUnsafeGlobalHotkey(HotkeyModifiers modifiers, uint virtualKey)
    {
        return TryDescribeUnsafe(modifiers, virtualKey, out _);
    }

    /// <summary>
    /// 返回可直接展示给用户的说明；安全组合返回 false 并给出 null。
    /// </summary>
    public static bool TryDescribeUnsafe(
        HotkeyModifiers modifiers,
        uint virtualKey,
        out string? description)
    {
        foreach (var (unsafeModifiers, unsafeVirtualKey, unsafeDescription) in UnsafeShortcuts)
        {
            if (modifiers == unsafeModifiers && virtualKey == unsafeVirtualKey)
            {
                description =
                    $"{unsafeDescription} 是常用快捷键，注册为全局热键会拦截其他所有应用的同一操作，"
                    + "还可能与粘贴动作互相触发。请改用带 Ctrl + Alt 或其他不常用修饰键的组合。";
                return true;
            }
        }

        description = null;
        return false;
    }
}
