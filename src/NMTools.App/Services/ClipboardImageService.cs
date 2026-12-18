using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media.Imaging;
using NMTools.App.Infrastructure;
using NMTools.Core;

namespace NMTools.App.Services;

public enum ClipboardImageCaptureStatus
{
    NoImage,
    Ready,
    Failed,
}

public enum ClipboardImageSourceKind
{
    Bytes,
    File,
    Bitmap,
}

public sealed record ClipboardImageCapture(
    ClipboardImageCaptureStatus Status,
    ClipboardImageSourceKind SourceKind = ClipboardImageSourceKind.Bytes,
    byte[]? Bytes = null,
    string? FilePath = null,
    BitmapSource? Bitmap = null,
    string? ErrorCode = null)
{
    public static ClipboardImageCapture NoImage { get; } =
        new(ClipboardImageCaptureStatus.NoImage);

    public static ClipboardImageCapture Failed(string errorCode) =>
        new(ClipboardImageCaptureStatus.Failed, ErrorCode: errorCode);
}

public sealed record ClipboardImageConversionResult(
    bool Succeeded,
    string? DataUri,
    string MimeType,
    int RawByteCount,
    int EncodedCharacterCount,
    string? ErrorCode,
    string UserMessage,
    long ElapsedMilliseconds,
    BitmapSource? Thumbnail);

/// <summary>
/// 读取 Windows 剪贴板图片并转换为单行 Base64 Data URI。
/// 剪贴板读取必须在 STA/UI 线程执行；PNG 编码、文件读取和 Base64 转换放到后台线程。
/// 日志只记录格式、字节数、字符数和耗时，绝不记录图片或 Base64 内容。
/// </summary>
public sealed class ClipboardImageService
{
    private readonly IDiagnosticLog? _log;
    private readonly Func<ClipboardImageCapture> _captureClipboard;

    public ClipboardImageService(IDiagnosticLog? log = null)
        : this(log, ReadSystemClipboard)
    {
    }

    /// <summary>
    /// 测试专用构造：注入剪贴板读取结果，避免占用真实系统剪贴板或读写用户内容。
    /// </summary>
    public ClipboardImageService(IDiagnosticLog? log, Func<ClipboardImageCapture> captureClipboard)
    {
        ArgumentNullException.ThrowIfNull(captureClipboard);
        _log = log;
        _captureClipboard = captureClipboard;
    }

    public ClipboardImageCapture CaptureForPaste()
    {
        try
        {
            return _captureClipboard();
        }
        catch (Exception exception) when (IsClipboardException(exception))
        {
            _log?.Warn(
                "clipboard.image.readFailed",
                $"reason=clipboardBusy error={exception.GetType().Name} hr=0x{exception.HResult:X8}");
            return ClipboardImageCapture.Failed("clipboardBusy");
        }
        catch (Exception exception)
        {
            _log?.Warn(
                "clipboard.image.readFailed",
                $"reason=clipboardReadFailed error={exception.GetType().Name} hr=0x{exception.HResult:X8}");
            return ClipboardImageCapture.Failed("clipboardReadFailed");
        }
    }

    public async Task<ClipboardImageConversionResult> ConvertToDataUriAsync(
        ClipboardImageCapture capture,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(capture);
        var stopwatch = Stopwatch.StartNew();
        var source = SourceLabel(capture);

        if (capture.Status == ClipboardImageCaptureStatus.Failed)
        {
            var errorCode = capture.ErrorCode ?? "clipboardReadFailed";
            var failed = BuildFailure(errorCode, 0, 0, stopwatch.ElapsedMilliseconds);
            _log?.Warn(
                "clipboard.image.failed",
                $"source={source} reason={errorCode} rawBytes=0 elapsedMs={failed.ElapsedMilliseconds}");
            return failed;
        }

        if (capture.Status != ClipboardImageCaptureStatus.Ready)
        {
            return BuildFailure("unsupportedImage", 0, 0, stopwatch.ElapsedMilliseconds);
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (capture.Bitmap is { IsFrozen: false } bitmap)
            {
                bitmap.Freeze();
            }

            var outcome = await Task.Run(
                () => BuildDataUri(capture),
                cancellationToken).ConfigureAwait(false);
            var result = outcome.Result;
            var elapsed = stopwatch.ElapsedMilliseconds;
            if (!result.Succeeded)
            {
                var errorCode = result.ErrorCode ?? "encodeFailed";
                _log?.Warn(
                    "clipboard.image.failed",
                    $"source={source} reason={errorCode} rawBytes={result.RawByteCount} elapsedMs={elapsed}");
                return BuildFailure(errorCode, result.RawByteCount, 0, elapsed);
            }

            _log?.Info(
                "clipboard.image.converted",
                $"source={source} mime={result.MimeType} rawBytes={result.RawByteCount} "
                + $"encodedChars={result.EncodedCharacterCount} elapsedMs={elapsed}");
            var userMessage = $"已添加 {MimeLabel(result.MimeType)} 图片（{FormatBytes(result.RawByteCount)}）";
            return new ClipboardImageConversionResult(
                Succeeded: true,
                DataUri: result.DataUri,
                MimeType: result.MimeType,
                RawByteCount: result.RawByteCount,
                EncodedCharacterCount: result.EncodedCharacterCount,
                ErrorCode: null,
                UserMessage: userMessage,
                ElapsedMilliseconds: elapsed,
                Thumbnail: outcome.Thumbnail);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            // 异常消息可能包含文件路径，只记录类型和 HResult。
            _log?.Warn(
                "clipboard.image.failed",
                $"source={source} reason=encodeFailed error={exception.GetType().Name} "
                + $"hr=0x{exception.HResult:X8} elapsedMs={stopwatch.ElapsedMilliseconds}");
            return BuildFailure("encodeFailed", 0, 0, stopwatch.ElapsedMilliseconds);
        }
    }

    private sealed record BuildOutcome(ImageDataUriResult Result, BitmapSource? Thumbnail);

    private static BuildOutcome BuildDataUri(ClipboardImageCapture capture)
    {
        switch (capture.SourceKind)
        {
            case ClipboardImageSourceKind.File:
                return BuildFromFile(capture.FilePath);
            case ClipboardImageSourceKind.Bytes:
                return BuildFromBytes(capture.Bytes);
            case ClipboardImageSourceKind.Bitmap:
                return BuildFromBitmap(capture.Bitmap);
            default:
                return new BuildOutcome(
                    new ImageDataUriResult(false, null, string.Empty, 0, 0, "unsupportedImage"),
                    null);
        }
    }

    private static BuildOutcome BuildFromFile(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return new BuildOutcome(
                new ImageDataUriResult(false, null, string.Empty, 0, 0, "fileReadFailed"),
                null);
        }

        try
        {
            var length = new FileInfo(filePath).Length;
            if (length > ImageDataUri.MaxRawImageBytes)
            {
                return new BuildOutcome(
                    new ImageDataUriResult(
                        false,
                        null,
                        string.Empty,
                        (int)Math.Min(length, int.MaxValue),
                        0,
                        ImageDataUri.ErrorTooLarge),
                    null);
            }

            var bytes = File.ReadAllBytes(filePath);
            return BuildFromBytes(bytes);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new BuildOutcome(
                new ImageDataUriResult(false, null, string.Empty, 0, 0, "fileReadFailed"),
                null);
        }
    }

    private static BuildOutcome BuildFromBytes(byte[]? bytes)
    {
        var mimeType = bytes is null ? null : ImageDataUri.DetectMimeType(bytes);
        if (mimeType is null)
        {
            return new BuildOutcome(
                new ImageDataUriResult(
                    false,
                    null,
                    string.Empty,
                    bytes?.Length ?? 0,
                    0,
                    bytes is null || bytes.Length == 0 ? ImageDataUri.ErrorEmpty : ImageDataUri.ErrorUnsupportedMime),
                null);
        }

        var result = ImageDataUri.TryCreate(mimeType, bytes);
        var thumbnail = result.Succeeded && bytes is not null ? TryCreateThumbnail(bytes) : null;
        return new BuildOutcome(result, thumbnail);
    }

    private static BuildOutcome BuildFromBitmap(BitmapSource? bitmap)
    {
        if (bitmap is null)
        {
            return new BuildOutcome(
                new ImageDataUriResult(false, null, string.Empty, 0, 0, "encodeFailed"),
                null);
        }

        try
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = new MemoryStream();
            encoder.Save(stream);
            return BuildFromBytes(stream.ToArray());
        }
        catch
        {
            return new BuildOutcome(
                new ImageDataUriResult(false, null, string.Empty, 0, 0, "encodeFailed"),
                null);
        }
    }

    private static BitmapSource? TryCreateThumbnail(byte[] imageBytes)
    {
        try
        {
            using var stream = new MemoryStream(imageBytes);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 128;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch
        {
            // 没有缩略图不影响 Base64 发送，界面会显示通用占位块。
            return null;
        }
    }

    private static ClipboardImageCapture ReadSystemClipboard()
    {
        var dataObject = System.Windows.Clipboard.GetDataObject();
        if (dataObject is null)
        {
            return ClipboardImageCapture.NoImage;
        }

        // 文本剪贴板保持原有粘贴行为，避免复制带文字/图片的混合内容时行为变化。
        if (HasText(dataObject))
        {
            return ClipboardImageCapture.NoImage;
        }

        if (dataObject.GetDataPresent(System.Windows.DataFormats.FileDrop)
            && dataObject.GetData(System.Windows.DataFormats.FileDrop) is string[] files)
        {
            var imagePath = files.FirstOrDefault(ImageDataUri.IsSupportedImageFile);
            if (!string.IsNullOrWhiteSpace(imagePath))
            {
                return new ClipboardImageCapture(
                    ClipboardImageCaptureStatus.Ready,
                    ClipboardImageSourceKind.File,
                    FilePath: imagePath);
            }
        }

        if (dataObject.GetDataPresent("PNG"))
        {
            var pngData = dataObject.GetData("PNG");
            if (pngData is MemoryStream stream)
            {
                var bytes = stream.ToArray();
                if (bytes.Length > 0)
                {
                    return new ClipboardImageCapture(
                        ClipboardImageCaptureStatus.Ready,
                        ClipboardImageSourceKind.Bytes,
                        Bytes: bytes);
                }
            }
            else if (pngData is byte[] rawBytes && rawBytes.Length > 0)
            {
                return new ClipboardImageCapture(
                    ClipboardImageCaptureStatus.Ready,
                    ClipboardImageSourceKind.Bytes,
                    Bytes: rawBytes);
            }
        }

        if (dataObject.GetDataPresent(System.Windows.DataFormats.Bitmap, autoConvert: true))
        {
            var image = System.Windows.Clipboard.GetImage();
            if (image is not null)
            {
                image.Freeze();
                return new ClipboardImageCapture(
                    ClipboardImageCaptureStatus.Ready,
                    ClipboardImageSourceKind.Bitmap,
                    Bitmap: image);
            }
        }

        return ClipboardImageCapture.NoImage;
    }

    private static bool HasText(System.Windows.IDataObject dataObject)
    {
        return dataObject.GetDataPresent(System.Windows.DataFormats.UnicodeText)
            || dataObject.GetDataPresent(System.Windows.DataFormats.Text)
            || dataObject.GetDataPresent(System.Windows.DataFormats.StringFormat);
    }

    private static ClipboardImageConversionResult BuildFailure(
        string errorCode,
        int rawByteCount,
        int encodedCharacterCount,
        long elapsedMilliseconds)
    {
        var message = errorCode switch
        {
            "tooLarge" => $"图片过大（{FormatBytes(rawByteCount)}），当前最多支持 {FormatBytes(ImageDataUri.MaxRawImageBytes)}",
            ImageDataUri.ErrorEmpty => "剪贴板图片为空",
            ImageDataUri.ErrorUnsupportedMime => "不支持的图片格式",
            "clipboardBusy" => "剪贴板被占用，请稍后重试",
            "clipboardReadFailed" => "读取剪贴板图片失败",
            "fileReadFailed" => "读取图片文件失败",
            "encodeFailed" => "图片编码失败",
            _ => "图片处理失败",
        };
        return new ClipboardImageConversionResult(
            Succeeded: false,
            DataUri: null,
            MimeType: string.Empty,
            RawByteCount: rawByteCount,
            EncodedCharacterCount: encodedCharacterCount,
            ErrorCode: errorCode,
            UserMessage: message,
            ElapsedMilliseconds: elapsedMilliseconds,
            Thumbnail: null);
    }

    private static bool IsClipboardException(Exception exception)
    {
        return exception is ExternalException or COMException or InvalidOperationException;
    }

    private static string SourceLabel(ClipboardImageCapture capture)
    {
        return capture.SourceKind switch
        {
            ClipboardImageSourceKind.Bytes => "bytes",
            ClipboardImageSourceKind.File => "file",
            ClipboardImageSourceKind.Bitmap => "bitmap",
            _ => "unknown",
        };
    }

    private static string MimeLabel(string mimeType)
    {
        return mimeType.ToLowerInvariant() switch
        {
            "image/png" => "PNG",
            "image/jpeg" => "JPEG",
            "image/gif" => "GIF",
            "image/webp" => "WEBP",
            "image/bmp" => "BMP",
            _ => "图片",
        };
    }

    private static string FormatBytes(int bytes)
    {
        if (bytes < 1024)
        {
            return $"{bytes} B";
        }

        if (bytes < 1024 * 1024)
        {
            return $"{bytes / 1024.0:0.#} KB";
        }

        return $"{bytes / (1024.0 * 1024.0):0.##} MB";
    }
}
