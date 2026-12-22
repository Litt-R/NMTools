using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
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
    BitmapSource? Thumbnail,
    int OriginalByteCount,
    bool Compressed);

/// <summary>
/// 读取 Windows 剪贴板图片并转换为单行 Base64 Data URI。
/// 剪贴板读取必须在 STA/UI 线程执行；PNG/JPEG 编码、压缩、文件读取和 Base64 转换放到后台线程。
/// 超过大小上限时先尝试缩放/转 JPEG 压缩到上限以内，仍失败才拒绝。
/// 日志只记录格式、字节数、字符数和耗时，绝不记录图片或 Base64 内容。
/// </summary>
public sealed class ClipboardImageService
{
    private const long MaxSourceFileBytes = 64L * 1024 * 1024;
    private const int MinimumCompressionQuality = 30;
    private const int MaximumCompressionQuality = 100;
    private const int PreferredDimensionSearchQuality = 80;
    private const int MinimumResizeEdge = 32;

    private readonly IDiagnosticLog? _log;
    private readonly Func<ClipboardImageCapture> _captureClipboard;
    private readonly int _maxEncodedCharacters;

    public ClipboardImageService(IDiagnosticLog? log = null)
        : this(log, ReadSystemClipboard, ImageDataUri.MaxEncodedCharacters)
    {
    }

    /// <summary>
    /// 测试专用构造：注入剪贴板读取结果，避免占用真实系统剪贴板或读写用户内容。
    /// </summary>
    public ClipboardImageService(IDiagnosticLog? log, Func<ClipboardImageCapture> captureClipboard)
        : this(log, captureClipboard, ImageDataUri.MaxEncodedCharacters)
    {
    }

    public ClipboardImageService(
        IDiagnosticLog? log,
        Func<ClipboardImageCapture> captureClipboard,
        int maxEncodedCharacters)
    {
        ArgumentNullException.ThrowIfNull(captureClipboard);
        _log = log;
        _captureClipboard = captureClipboard;
        _maxEncodedCharacters = Math.Clamp(maxEncodedCharacters, 1, ImageDataUri.MaxEncodedCharacters);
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
        CancellationToken cancellationToken = default,
        int? maxEncodedCharacters = null)
    {
        ArgumentNullException.ThrowIfNull(capture);
        var stopwatch = Stopwatch.StartNew();
        var source = SourceLabel(capture);
        var effectiveMaxEncodedCharacters = Math.Clamp(
            maxEncodedCharacters ?? _maxEncodedCharacters,
            1,
            _maxEncodedCharacters);

        if (capture.Status == ClipboardImageCaptureStatus.Failed)
        {
            var errorCode = capture.ErrorCode ?? "clipboardReadFailed";
            var failed = BuildFailure(errorCode, 0, 0, stopwatch.ElapsedMilliseconds, effectiveMaxEncodedCharacters);
            _log?.Warn(
                "clipboard.image.failed",
                $"source={source} reason={errorCode} rawBytes=0 elapsedMs={failed.ElapsedMilliseconds}");
            return failed;
        }

        if (capture.Status != ClipboardImageCaptureStatus.Ready)
        {
            return BuildFailure("unsupportedImage", 0, 0, stopwatch.ElapsedMilliseconds, effectiveMaxEncodedCharacters);
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (capture.Bitmap is { IsFrozen: false } bitmap)
            {
                bitmap.Freeze();
            }

            var outcome = await Task.Run(
                () => BuildDataUri(capture, effectiveMaxEncodedCharacters),
                cancellationToken).ConfigureAwait(false);
            var result = outcome.Result;
            var elapsed = stopwatch.ElapsedMilliseconds;
            if (!result.Succeeded)
            {
                var errorCode = result.ErrorCode ?? "encodeFailed";
                _log?.Warn(
                    "clipboard.image.failed",
                    $"source={source} reason={errorCode} rawBytes={result.RawByteCount} elapsedMs={elapsed}");
                return BuildFailure(errorCode, result.RawByteCount, 0, elapsed, effectiveMaxEncodedCharacters);
            }

            _log?.Info(
                "clipboard.image.converted",
                $"source={source} mime={result.MimeType} rawBytes={result.RawByteCount} "
                + $"originalBytes={outcome.OriginalByteCount} compressed={outcome.Compressed} "
                + $"encodedChars={result.EncodedCharacterCount} elapsedMs={elapsed}");
            var userMessage = outcome.Compressed
                ? $"已压缩并添加 {MimeLabel(result.MimeType)} 图片（{FormatBytes(outcome.OriginalByteCount)} → {FormatBytes(result.RawByteCount)}）"
                : $"已添加 {MimeLabel(result.MimeType)} 图片（{FormatBytes(result.RawByteCount)}）";
            return new ClipboardImageConversionResult(
                Succeeded: true,
                DataUri: result.DataUri,
                MimeType: result.MimeType,
                RawByteCount: result.RawByteCount,
                EncodedCharacterCount: result.EncodedCharacterCount,
                ErrorCode: null,
                UserMessage: userMessage,
                ElapsedMilliseconds: elapsed,
                Thumbnail: outcome.Thumbnail,
                OriginalByteCount: outcome.OriginalByteCount,
                Compressed: outcome.Compressed);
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
            return BuildFailure(
                "encodeFailed",
                0,
                0,
                stopwatch.ElapsedMilliseconds,
                effectiveMaxEncodedCharacters);
        }
    }

    private sealed record BuildOutcome(
        ImageDataUriResult Result,
        BitmapSource? Thumbnail,
        int OriginalByteCount,
        bool Compressed);

    private sealed record CompressedImage(byte[] Bytes, string MimeType);

    private static BuildOutcome BuildDataUri(ClipboardImageCapture capture, int maxEncodedCharacters)
    {
        switch (capture.SourceKind)
        {
            case ClipboardImageSourceKind.File:
                return BuildFromFile(capture.FilePath, maxEncodedCharacters);
            case ClipboardImageSourceKind.Bytes:
                return BuildFromBytes(capture.Bytes, maxEncodedCharacters);
            case ClipboardImageSourceKind.Bitmap:
                return BuildFromBitmap(capture.Bitmap, maxEncodedCharacters);
            default:
                return FailureOutcome("unsupportedImage");
        }
    }

    private static BuildOutcome BuildFromFile(string? filePath, int maxEncodedCharacters)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return FailureOutcome("fileReadFailed");
        }

        try
        {
            var length = new FileInfo(filePath).Length;
            if (length > MaxSourceFileBytes)
            {
                return FailureOutcome(
                    ImageDataUri.ErrorTooLarge,
                    (int)Math.Min(length, int.MaxValue));
            }

            var bytes = File.ReadAllBytes(filePath);
            return BuildFromBytes(bytes, maxEncodedCharacters);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return FailureOutcome("fileReadFailed");
        }
    }

    private static BuildOutcome BuildFromBytes(byte[]? bytes, int maxEncodedCharacters)
    {
        var mimeType = bytes is null ? null : ImageDataUri.DetectMimeType(bytes);
        if (mimeType is null)
        {
            return FailureOutcome(
                bytes is null || bytes.Length == 0
                    ? ImageDataUri.ErrorEmpty
                    : ImageDataUri.ErrorUnsupportedMime,
                bytes?.Length ?? 0);
        }

        var result = ImageDataUri.TryCreate(mimeType, bytes);
        if (result.Succeeded && GetDataUriLength(result.MimeType, result.RawByteCount) <= maxEncodedCharacters)
        {
            var thumbnail = TryCreateThumbnail(bytes!);
            return new BuildOutcome(result, thumbnail, bytes!.Length, Compressed: false);
        }

        if (result.ErrorCode is not null && result.ErrorCode != ImageDataUri.ErrorTooLarge)
        {
            return FailureOutcome(result.ErrorCode, bytes?.Length ?? 0);
        }

        var decoded = TryDecodeBitmap(bytes!);
        if (decoded is null)
        {
            return FailureOutcome(ImageDataUri.ErrorTooLarge, bytes!.Length);
        }

        return BuildCompressed(decoded, bytes!.Length, maxEncodedCharacters);
    }

    private static BuildOutcome BuildFromBitmap(BitmapSource? bitmap, int maxEncodedCharacters)
    {
        if (bitmap is null)
        {
            return FailureOutcome("encodeFailed");
        }

        try
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = new MemoryStream();
            encoder.Save(stream);
            var pngBytes = stream.ToArray();
            var result = ImageDataUri.TryCreate("image/png", pngBytes);
            if (result.Succeeded && GetDataUriLength(result.MimeType, result.RawByteCount) <= maxEncodedCharacters)
            {
                var thumbnail = TryCreateThumbnail(pngBytes);
                return new BuildOutcome(result, thumbnail, pngBytes.Length, Compressed: false);
            }

            return BuildCompressed(bitmap, pngBytes.Length, maxEncodedCharacters);
        }
        catch
        {
            return FailureOutcome("encodeFailed");
        }
    }

    private static BuildOutcome BuildCompressed(
        BitmapSource source,
        int originalByteCount,
        int maxEncodedCharacters)
    {
        var compressed = TryCompressBitmap(source, maxEncodedCharacters);
        if (compressed is null)
        {
            return FailureOutcome(ImageDataUri.ErrorTooLarge, originalByteCount);
        }

        var result = ImageDataUri.TryCreate(compressed.MimeType, compressed.Bytes);
        if (!result.Succeeded)
        {
            return FailureOutcome(result.ErrorCode ?? ImageDataUri.ErrorTooLarge, originalByteCount);
        }

        return new BuildOutcome(
            result,
            TryCreateThumbnail(compressed.Bytes),
            originalByteCount,
            Compressed: true);
    }

    private static CompressedImage? TryCompressBitmap(BitmapSource source, int maxEncodedCharacters)
    {
        try
        {
            var originalMaxEdge = Math.Max(source.PixelWidth, source.PixelHeight);

            // 第一优先：保持原始分辨率，在可用字符预算内找到尽可能高的 JPEG 质量。
            var originalPrepared = PrepareForJpeg(source);
            var originalBytes = FindHighestFittingQuality(
                originalPrepared,
                maxEncodedCharacters,
                MinimumCompressionQuality,
                MaximumCompressionQuality);
            if (originalBytes is not null)
            {
                return new CompressedImage(originalBytes, "image/jpeg");
            }

            var minimumEdge = Math.Min(MinimumResizeEdge, originalMaxEdge);
            var maximumResizedEdge = originalMaxEdge - 1;
            if (maximumResizedEdge < minimumEdge)
            {
                return null;
            }

            // 第二优先：原图在最低可接受质量下都放不下时，用二分查找找出能容纳的最高分辨率，
            // 再在该分辨率下尽量提高质量贴近 1 MiB 字符预算。
            var baselineBytes = FindLargestFittingResizedImage(
                source,
                maxEncodedCharacters,
                minimumEdge,
                maximumResizedEdge,
                PreferredDimensionSearchQuality);
            if (baselineBytes is not null)
            {
                return new CompressedImage(baselineBytes, "image/jpeg");
            }

            // 极小预算兜底：放宽到最低质量找一个可容纳的分辨率。
            var fallbackBytes = FindLargestFittingResizedImage(
                source,
                maxEncodedCharacters,
                minimumEdge,
                maximumResizedEdge,
                MinimumCompressionQuality);
            return fallbackBytes is null ? null : new CompressedImage(fallbackBytes, "image/jpeg");
        }
        catch
        {
            // 压缩失败时按未压缩结果超限处理，不抛出到 UI 线程。
        }

        return null;
    }

    private static byte[]? FindLargestFittingResizedImage(
        BitmapSource source,
        int maxEncodedCharacters,
        int minimumEdge,
        int maximumEdge,
        int baselineQuality)
    {
        var smallest = EncodeResizedAtQuality(source, minimumEdge, baselineQuality, maxEncodedCharacters);
        if (smallest is null)
        {
            return null;
        }

        var bestEdge = minimumEdge;
        var bestBytes = smallest;
        var low = minimumEdge + 1;
        var high = maximumEdge;
        while (low <= high)
        {
            var middle = low + ((high - low) / 2);
            var resized = ResizeToMaxEdge(source, middle);
            var prepared = PrepareForJpeg(resized);
            var bytes = EncodeJpeg(prepared, baselineQuality);
            if (FitsJpegBudget(bytes.Length, maxEncodedCharacters))
            {
                bestEdge = middle;
                bestBytes = bytes;
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        var bestResized = ResizeToMaxEdge(source, bestEdge);
        var bestPrepared = PrepareForJpeg(bestResized);
        var tuned = FindHighestFittingQuality(
            bestPrepared,
            maxEncodedCharacters,
            baselineQuality,
            MaximumCompressionQuality);
        return tuned ?? bestBytes;
    }

    private static byte[]? EncodeResizedAtQuality(
        BitmapSource source,
        int maxEdge,
        int quality,
        int maxEncodedCharacters)
    {
        var resized = ResizeToMaxEdge(source, maxEdge);
        var prepared = PrepareForJpeg(resized);
        var bytes = EncodeJpeg(prepared, quality);
        return FitsJpegBudget(bytes.Length, maxEncodedCharacters) ? bytes : null;
    }

    private static byte[]? FindHighestFittingQuality(
        BitmapSource prepared,
        int maxEncodedCharacters,
        int minimumQuality,
        int maximumQuality)
    {
        var maximumBytes = EncodeJpeg(prepared, maximumQuality);
        if (FitsJpegBudget(maximumBytes.Length, maxEncodedCharacters))
        {
            return maximumBytes;
        }

        var minimumBytes = EncodeJpeg(prepared, minimumQuality);
        if (!FitsJpegBudget(minimumBytes.Length, maxEncodedCharacters))
        {
            return null;
        }

        var best = minimumBytes;
        var low = minimumQuality + 1;
        var high = maximumQuality - 1;
        while (low <= high)
        {
            var middle = low + ((high - low) / 2);
            var bytes = EncodeJpeg(prepared, middle);
            if (FitsJpegBudget(bytes.Length, maxEncodedCharacters))
            {
                best = bytes;
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        return best;
    }

    private static bool FitsJpegBudget(int byteCount, int maxEncodedCharacters)
    {
        return byteCount > 0
            && byteCount <= ImageDataUri.MaxRawImageBytes
            && GetDataUriLength("image/jpeg", byteCount) <= maxEncodedCharacters;
    }

    private static int GetDataUriLength(string mimeType, int byteCount)
    {
        var normalized = mimeType.Trim().ToLowerInvariant();
        var prefixLength = 5 + normalized.Length + 8; // "data:" + mime + ";base64,"
        var base64Length = ((byteCount + 2) / 3) * 4;
        return prefixLength + base64Length;
    }

    private static BitmapSource ResizeToMaxEdge(BitmapSource source, int maxEdge)
    {
        var maxDimension = Math.Max(source.PixelWidth, source.PixelHeight);
        if (maxDimension <= maxEdge)
        {
            return source;
        }

        var scale = maxEdge / (double)maxDimension;
        var resized = new TransformedBitmap(source, new ScaleTransform(scale, scale));
        resized.Freeze();
        return resized;
    }

    private static BitmapSource PrepareForJpeg(BitmapSource source)
    {
        if (source.Format == PixelFormats.Bgr24 || source.Format == PixelFormats.Bgr32)
        {
            return source;
        }

        BitmapSource bgra = source.Format == PixelFormats.Bgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var width = bgra.PixelWidth;
        var height = bgra.PixelHeight;
        var stride = width * 4;
        var pixels = new byte[stride * height];
        bgra.CopyPixels(pixels, stride, 0);

        var hasAlpha = false;
        for (var index = 3; index < pixels.Length; index += 4)
        {
            if (pixels[index] != 255)
            {
                hasAlpha = true;
                break;
            }
        }

        if (!hasAlpha)
        {
            var opaque = new FormatConvertedBitmap(bgra, PixelFormats.Bgr24, null, 0);
            opaque.Freeze();
            return opaque;
        }

        var opaqueStride = width * 3;
        var opaquePixels = new byte[opaqueStride * height];
        for (var y = 0; y < height; y++)
        {
            var sourceRow = y * stride;
            var targetRow = y * opaqueStride;
            for (var x = 0; x < width; x++)
            {
                var sourceIndex = sourceRow + x * 4;
                var targetIndex = targetRow + x * 3;
                var alpha = pixels[sourceIndex + 3];
                var inverse = 255 - alpha;
                opaquePixels[targetIndex] = (byte)((pixels[sourceIndex] * alpha + 255 * inverse) / 255);
                opaquePixels[targetIndex + 1] = (byte)((pixels[sourceIndex + 1] * alpha + 255 * inverse) / 255);
                opaquePixels[targetIndex + 2] = (byte)((pixels[sourceIndex + 2] * alpha + 255 * inverse) / 255);
            }
        }

        var result = BitmapSource.Create(
            width,
            height,
            bgra.DpiX,
            bgra.DpiY,
            PixelFormats.Bgr24,
            palette: null,
            opaquePixels,
            opaqueStride);
        result.Freeze();
        return result;
    }

    private static byte[] EncodeJpeg(BitmapSource source, int quality)
    {
        var encoder = new JpegBitmapEncoder { QualityLevel = quality };
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static BitmapSource? TryDecodeBitmap(byte[] imageBytes)
    {
        try
        {
            using var stream = new MemoryStream(imageBytes);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch
        {
            return null;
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

    private static BuildOutcome FailureOutcome(string errorCode, int rawByteCount = 0)
    {
        return new BuildOutcome(
            new ImageDataUriResult(false, null, string.Empty, rawByteCount, 0, errorCode),
            null,
            rawByteCount,
            Compressed: false);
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
        long elapsedMilliseconds,
        int maxEncodedCharacters)
    {
        var message = errorCode switch
        {
            "tooLarge" => $"图片过大（{FormatBytes(rawByteCount)}），自动压缩后仍超过限制（Data URI 最多支持 {maxEncodedCharacters} 字符）",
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
            Thumbnail: null,
            OriginalByteCount: rawByteCount,
            Compressed: false);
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
