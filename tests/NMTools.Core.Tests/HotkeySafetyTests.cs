using NMTools.Core;

namespace NMTools.Core.Tests;

/// <summary>
/// 常用快捷键保护规则。真实缺陷：把重试快捷键设为 Ctrl+V 后，所有应用的粘贴都会
/// 触发重试，且重试发送的 Ctrl+V 会再次触发自己，形成停不下来的循环。
/// </summary>
public sealed class HotkeySafetyTests
{
    [Theory]
    [InlineData(HotkeyModifiers.Control, 0x41)] // Ctrl + A
    [InlineData(HotkeyModifiers.Control, 0x43)] // Ctrl + C
    [InlineData(HotkeyModifiers.Control, 0x56)] // Ctrl + V
    [InlineData(HotkeyModifiers.Control, 0x58)] // Ctrl + X
    [InlineData(HotkeyModifiers.Control, 0x5A)] // Ctrl + Z
    [InlineData(HotkeyModifiers.Control, 0x53)] // Ctrl + S
    [InlineData(HotkeyModifiers.Control, 0x20)] // Ctrl + Space
    [InlineData(HotkeyModifiers.Shift, 0x20)] // Shift + Space
    [InlineData(HotkeyModifiers.Control | HotkeyModifiers.Shift, 0x56)] // Ctrl + Shift + V
    [InlineData(HotkeyModifiers.Control | HotkeyModifiers.Shift, 0x54)] // Ctrl + Shift + T
    [InlineData(HotkeyModifiers.Alt, 0x73)] // Alt + F4
    [InlineData(HotkeyModifiers.Alt, 0x09)] // Alt + Tab
    public void CommonShortcuts_AreRejected(HotkeyModifiers modifiers, uint virtualKey)
    {
        Assert.True(HotkeySafety.TryDescribeUnsafe(modifiers, virtualKey, out var description));
        Assert.Contains("常用快捷键", description);
    }

    [Theory]
    [InlineData(HotkeyModifiers.Control | HotkeyModifiers.Alt, 0x20)] // 默认主快捷键
    [InlineData(HotkeyModifiers.Control | HotkeyModifiers.Alt, 0x56)] // 默认重试快捷键
    [InlineData(HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift, 0x57)]
    [InlineData(HotkeyModifiers.Control | HotkeyModifiers.Alt, 0x87)] // F24
    public void DefaultAndRareCombinations_AreAllowed(HotkeyModifiers modifiers, uint virtualKey)
    {
        Assert.False(HotkeySafety.TryDescribeUnsafe(modifiers, virtualKey, out var description));
        Assert.Null(description);
    }
}
