using System.Text;

namespace NMTools.Core;

/// <summary>
/// 图片转 Base64 Data URI 的纯逻辑结果。只描述格式、大小和错误分类，
/// 不携带图片内容，便于日志和界面只使用非敏感元数据。
/// </summary>
public sealed record ImageDataUriResult(
    bool Succeeded,
    string? DataUri,
    string MimeType,
    int RawByteCount,
    int EncodedCharacterCount,
    string? ErrorCode);

public static class ImageDataUri
{
    public const int MaxRawImageBytes = 5 * 1024 * 1024;

    /// <summary>
    /// NoMachine/NX 剪贴板对单次粘贴文本的上限约为 1 MiB 字符；标准 Data URI
    /// 由 22 字符前缀加 4 的倍数个 Base64 字符组成，因此 1 MiB 以内最大可取 1,048,574。
    /// </summary>
    public const int MaxEncodedCharacters = 1_048_574;
    public const string ErrorEmpty = "empty";
    public const string ErrorTooLarge = "tooLarge";
    public const string ErrorUnsupportedMime = "unsupportedMime";

    public static ImageDataUriResult TryCreate(string? mimeType, byte[]? imageBytes)
    {
        var normalizedMimeType = NormalizeMimeType(mimeType);
        var rawByteCount = imageBytes?.Length ?? 0;
        if (normalizedMimeType is null)
        {
            return Failure(ErrorUnsupportedMime, mimeType ?? string.Empty, rawByteCount);
        }

        if (imageBytes is null || imageBytes.Length == 0)
        {
            return Failure(ErrorEmpty, normalizedMimeType, 0);
        }

        if (imageBytes.Length > MaxRawImageBytes)
        {
            return Failure(ErrorTooLarge, normalizedMimeType, rawByteCount);
        }

        var prefixLength = 5 + normalizedMimeType.Length + 8; // "data:" + mime + ";base64,"
        var estimatedBase64Length = ((imageBytes.Length + 2) / 3) * 4;
        if (prefixLength + estimatedBase64Length > MaxEncodedCharacters)
        {
            return Failure(ErrorTooLarge, normalizedMimeType, rawByteCount);
        }

        var base64 = Convert.ToBase64String(imageBytes);
        var dataUri = $"data:{normalizedMimeType};base64,{base64}";

        return new ImageDataUriResult(
            Succeeded: true,
            DataUri: dataUri,
            MimeType: normalizedMimeType,
            RawByteCount: rawByteCount,
            EncodedCharacterCount: dataUri.Length,
            ErrorCode: null);
    }

    public static string? NormalizeMimeType(string? mimeType)
    {
        if (string.IsNullOrWhiteSpace(mimeType))
        {
            return null;
        }

        var normalized = mimeType.Trim().ToLowerInvariant();
        return normalized switch
        {
            "image/png" or "image/jpeg" or "image/gif" or "image/webp" or "image/bmp" => normalized,
            _ => null,
        };
    }

    public static bool IsSupportedImageFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" => true,
            _ => false,
        };
    }

    /// <summary>
    /// 根据文件头签名判断图片类型，避免把扩展名和真实内容不一致的数据写成错误的 Data URI。
    /// </summary>
    public static string? DetectMimeType(ReadOnlySpan<byte> imageBytes)
    {
        if (imageBytes.Length >= 8
            && imageBytes[0] == 0x89
            && imageBytes[1] == 0x50
            && imageBytes[2] == 0x4E
            && imageBytes[3] == 0x47
            && imageBytes[4] == 0x0D
            && imageBytes[5] == 0x0A
            && imageBytes[6] == 0x1A
            && imageBytes[7] == 0x0A)
        {
            return "image/png";
        }

        if (imageBytes.Length >= 3
            && imageBytes[0] == 0xFF
            && imageBytes[1] == 0xD8
            && imageBytes[2] == 0xFF)
        {
            return "image/jpeg";
        }

        if (imageBytes.Length >= 6)
        {
            var header = Encoding.ASCII.GetString(imageBytes[..6]);
            if (header is "GIF87a" or "GIF89a")
            {
                return "image/gif";
            }
        }

        if (imageBytes.Length >= 12
            && imageBytes[0] == 'R'
            && imageBytes[1] == 'I'
            && imageBytes[2] == 'F'
            && imageBytes[3] == 'F'
            && imageBytes[8] == 'W'
            && imageBytes[9] == 'E'
            && imageBytes[10] == 'B'
            && imageBytes[11] == 'P')
        {
            return "image/webp";
        }

        if (imageBytes.Length >= 2 && imageBytes[0] == 'B' && imageBytes[1] == 'M')
        {
            return "image/bmp";
        }

        return null;
    }

    private static ImageDataUriResult Failure(string errorCode, string mimeType, int rawByteCount)
    {
        return new ImageDataUriResult(
            Succeeded: false,
            DataUri: null,
            MimeType: mimeType,
            RawByteCount: rawByteCount,
            EncodedCharacterCount: 0,
            ErrorCode: errorCode);
    }
}

public static class SubmissionTextComposer
{
    /// <summary>
    /// 组合气泡提交文本：用户输入在前，图片 Data URI 追加在末尾，每张图片单行、以换行分隔。
    /// </summary>
    public static string Compose(string? inputText, IReadOnlyList<string>? imageDataUris)
    {
        if (imageDataUris is null || imageDataUris.Count == 0)
        {
            return inputText ?? string.Empty;
        }

        var attachmentText = string.Join("\n", imageDataUris);
        if (string.IsNullOrEmpty(inputText))
        {
            return attachmentText;
        }

        return $"{inputText}\n\n{attachmentText}";
    }
}
