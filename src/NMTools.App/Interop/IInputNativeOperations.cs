using NMTools.Core;

namespace NMTools.App.Interop;

/// <summary>
/// SendInput 流程的平台操作边界，便于单元测试模拟修饰键残留、UIPI 拦截和光标位置失败。
/// 默认实现直接调用 user32.dll。
/// </summary>
public interface IInputNativeOperations
{
    bool IsKeyDown(int virtualKey);

    bool GetCursorPosition(out ScreenPosition position);

    bool SetCursorPosition(ScreenPosition position);

    bool SendKeyboardInput(ushort scanCode, bool keyUp, bool extended, out int errorCode);

    bool SendMouseInput(uint mouseFlags, out int errorCode);
}
