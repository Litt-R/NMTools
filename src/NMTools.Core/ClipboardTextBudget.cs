namespace NMTools.Core;

/// <summary>
/// NX 剪贴板单次粘贴约 1 MiB 字符上限内的文本预算。
/// 留出约 4.6% 裕度，统一限制为 1,000,000 字符/字节；
/// 标准 Data URI 由 22 字符前缀加 4 的倍数个 Base64 字符组成，
/// 因此其中实际可达的最大 Data URI 长度为 999,998 字符。
/// </summary>
public static class ClipboardTextBudget
{
    public const int MaxCharacters = 1_000_000;
    public const int LegacyDefaultInputLength = 100_000;
    public const int ReservedTextCharactersForImage = 4096;
    public const int TextImageSeparatorCharacters = 2;

    /// <summary>
    /// 粘贴图片后，为了之后还能输入提示词，从总预算中预留少量文本空间。
    /// </summary>
    public static int GetImageCharacterBudget(int textLength)
    {
        var normalizedTextLength = Math.Max(0, textLength);
        var separator = normalizedTextLength > 0 ? TextImageSeparatorCharacters : 0;
        return MaxCharacters
            - normalizedTextLength
            - separator
            - ReservedTextCharactersForImage;
    }

    /// <summary>
    /// 已有图片 Data URI 时，输入框文字还能占用的最大字符数（预留组合时的空行分隔符）。
    /// </summary>
    public static int GetTextCapacityWithImage(int dataUriLength)
    {
        return Math.Max(0, MaxCharacters - Math.Max(0, dataUriLength) - TextImageSeparatorCharacters);
    }

    public static bool FitsSubmission(string? inputText, IReadOnlyList<string>? imageDataUris)
    {
        return SubmissionTextComposer.Compose(inputText, imageDataUris).Length <= MaxCharacters;
    }
}
