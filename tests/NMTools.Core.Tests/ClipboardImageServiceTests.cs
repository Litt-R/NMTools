using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NMTools.App.Infrastructure;
using NMTools.App.Services;
using NMTools.Core;

namespace NMTools.Core.Tests;

public sealed class ClipboardImageServiceTests
{
    private const int ClipboardCantOpen = unchecked((int)0x800401D0);
    private static readonly byte[] PngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    [Fact]
    public async Task ConvertToDataUriAsync_Bytes_ReturnsDataUriAndNeverLogsContent()
    {
        var log = new FakeLog();
        var service = new ClipboardImageService(log, () => ClipboardImageCapture.NoImage);
        var capture = new ClipboardImageCapture(
            ClipboardImageCaptureStatus.Ready,
            ClipboardImageSourceKind.Bytes,
            Bytes: PngBytes);

        var result = await service.ConvertToDataUriAsync(capture);

        Assert.True(result.Succeeded);
        Assert.NotNull(result.DataUri);
        Assert.StartsWith("data:image/png;base64,", result.DataUri);
        Assert.Equal(PngBytes.Length, result.RawByteCount);
        Assert.Equal(result.DataUri!.Length, result.EncodedCharacterCount);
        Assert.NotNull(result.Thumbnail);
        Assert.Contains("PNG", result.UserMessage);
        var converted = log.Single("clipboard.image.converted");
        Assert.Contains("source=bytes", converted);
        Assert.Contains("mime=image/png", converted);
        Assert.Contains($"rawBytes={PngBytes.Length}", converted);
        Assert.Contains($"encodedChars={result.DataUri.Length}", converted);

        var encoded = Convert.ToBase64String(PngBytes);
        Assert.All(log.Entries, entry =>
        {
            Assert.DoesNotContain(encoded, entry.Message);
        });
    }

    [Fact]
    public async Task ConvertToDataUriAsync_TooLargeBytes_ReturnsFriendlyError()
    {
        var log = new FakeLog();
        var service = new ClipboardImageService(log, () => ClipboardImageCapture.NoImage);
        var bytes = new byte[ImageDataUri.MaxRawImageBytes + 1];
        PngBytes[..8].CopyTo(bytes, 0);
        var capture = new ClipboardImageCapture(
            ClipboardImageCaptureStatus.Ready,
            ClipboardImageSourceKind.Bytes,
            Bytes: bytes);

        var result = await service.ConvertToDataUriAsync(capture);

        Assert.False(result.Succeeded);
        Assert.Equal(ImageDataUri.ErrorTooLarge, result.ErrorCode);
        Assert.Contains("图片过大", result.UserMessage);
        Assert.Contains("最多支持", result.UserMessage);
        var failed = log.Single("clipboard.image.failed");
        Assert.Contains("reason=tooLarge", failed);
        Assert.DoesNotContain(Convert.ToBase64String(bytes[..256]), failed);
    }

    [Fact]
    public async Task ConvertToDataUriAsync_File_ReadsImageBytes()
    {
        var log = new FakeLog();
        var service = new ClipboardImageService(log, () => ClipboardImageCapture.NoImage);
        var path = Path.Combine(Path.GetTempPath(), $"nmtools-image-{Guid.NewGuid():N}.png");
        try
        {
            await File.WriteAllBytesAsync(path, PngBytes);
            var capture = new ClipboardImageCapture(
                ClipboardImageCaptureStatus.Ready,
                ClipboardImageSourceKind.File,
                FilePath: path);

            var result = await service.ConvertToDataUriAsync(capture);

            Assert.True(result.Succeeded);
            Assert.StartsWith("data:image/png;base64,", result.DataUri);
            var converted = log.Single("clipboard.image.converted");
            Assert.Contains("source=file", converted);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void CaptureForPaste_ClipboardBusy_LogsHResultAndReturnsFailure()
    {
        var log = new FakeLog();
        var service = new ClipboardImageService(
            log,
            () => throw new COMException("clipboard busy", ClipboardCantOpen));

        var capture = service.CaptureForPaste();

        Assert.Equal(ClipboardImageCaptureStatus.Failed, capture.Status);
        Assert.Equal("clipboardBusy", capture.ErrorCode);
        var failed = log.Single("clipboard.image.readFailed");
        Assert.Contains("reason=clipboardBusy", failed);
        Assert.Contains("hr=0x800401D0", failed);
        Assert.DoesNotContain("clipboard busy", failed);
    }

    [Fact]
    public void CaptureForPaste_NoImage_ReturnsNoImage()
    {
        var service = new ClipboardImageService(null, () => ClipboardImageCapture.NoImage);

        var capture = service.CaptureForPaste();

        Assert.Equal(ClipboardImageCaptureStatus.NoImage, capture.Status);
    }

    [Fact]
    public async Task ConvertToDataUriAsync_Bitmap_EncodesPngOnBackgroundThread()
    {
        var bitmap = CreateFrozenBitmapOnStaThread();
        var log = new FakeLog();
        var service = new ClipboardImageService(log, () => ClipboardImageCapture.NoImage);
        var capture = new ClipboardImageCapture(
            ClipboardImageCaptureStatus.Ready,
            ClipboardImageSourceKind.Bitmap,
            Bitmap: bitmap);

        var result = await service.ConvertToDataUriAsync(capture);

        Assert.True(result.Succeeded);
        Assert.NotNull(result.DataUri);
        Assert.StartsWith("data:image/png;base64,", result.DataUri);
        var payload = Convert.FromBase64String(result.DataUri!["data:image/png;base64,".Length..]);
        Assert.Equal(PngBytes[..8], payload[..8]);
        Assert.NotNull(result.Thumbnail);
        var converted = log.Single("clipboard.image.converted");
        Assert.Contains("source=bitmap", converted);
        Assert.Contains("mime=image/png", converted);
    }

    [Fact]
    public async Task ConvertToDataUriAsync_BitmapOverLimit_CompressesToJpegUnderLimit()
    {
        var (bitmap, _) = CreateNoisyImageOnStaThread(128, 128);
        var log = new FakeLog();
        var service = new ClipboardImageService(
            log,
            () => ClipboardImageCapture.NoImage,
            maxEncodedCharacters: 12_000);
        var capture = new ClipboardImageCapture(
            ClipboardImageCaptureStatus.Ready,
            ClipboardImageSourceKind.Bitmap,
            Bitmap: bitmap);

        var result = await service.ConvertToDataUriAsync(capture);

        Assert.True(result.Succeeded);
        Assert.True(result.Compressed);
        Assert.Equal("image/jpeg", result.MimeType);
        Assert.NotNull(result.DataUri);
        Assert.StartsWith("data:image/jpeg;base64,", result.DataUri);
        Assert.InRange(result.EncodedCharacterCount, 6_000, 12_000);
        Assert.Equal(result.DataUri!.Length, result.EncodedCharacterCount);
        Assert.True(result.OriginalByteCount > 8192);
        Assert.Contains("已压缩", result.UserMessage);
        Assert.Contains("JPEG", result.UserMessage);
        Assert.NotNull(result.Thumbnail);
        var converted = log.Single("clipboard.image.converted");
        Assert.Contains("mime=image/jpeg", converted);
        Assert.Contains("compressed=True", converted);
        Assert.Contains($"originalBytes={result.OriginalByteCount}", converted);
    }

    [Fact]
    public async Task ConvertToDataUriAsync_BudgetOverride_CompressesWithinRemainingTextBudget()
    {
        var (bitmap, _) = CreateNoisyImageOnStaThread(128, 128);
        var log = new FakeLog();
        var service = new ClipboardImageService(log, () => ClipboardImageCapture.NoImage);
        var capture = new ClipboardImageCapture(
            ClipboardImageCaptureStatus.Ready,
            ClipboardImageSourceKind.Bitmap,
            Bitmap: bitmap);

        var result = await service.ConvertToDataUriAsync(
            capture,
            cancellationToken: default,
            maxEncodedCharacters: 12_000);

        Assert.True(result.Succeeded);
        Assert.True(result.Compressed);
        Assert.Equal("image/jpeg", result.MimeType);
        Assert.InRange(result.EncodedCharacterCount, 1, 12_000);
        Assert.Equal(result.DataUri!.Length, result.EncodedCharacterCount);
    }

    [Fact]
    public async Task ConvertToDataUriAsync_TooSmallBudget_ReturnsTooLargeWithEffectiveLimit()
    {
        var (bitmap, _) = CreateNoisyImageOnStaThread(128, 128);
        var log = new FakeLog();
        var service = new ClipboardImageService(log, () => ClipboardImageCapture.NoImage);
        var capture = new ClipboardImageCapture(
            ClipboardImageCaptureStatus.Ready,
            ClipboardImageSourceKind.Bitmap,
            Bitmap: bitmap);

        var result = await service.ConvertToDataUriAsync(
            capture,
            cancellationToken: default,
            maxEncodedCharacters: 20);

        Assert.False(result.Succeeded);
        Assert.Equal(ImageDataUri.ErrorTooLarge, result.ErrorCode);
        Assert.Contains("20 字符", result.UserMessage);
    }

    [Fact]
    public async Task ConvertToDataUriAsync_BytesOverLimit_DecodesAndCompresses()
    {
        var (_, pngBytes) = CreateNoisyImageOnStaThread(128, 128);
        Assert.True(pngBytes.Length > 8192);
        var log = new FakeLog();
        var service = new ClipboardImageService(
            log,
            () => ClipboardImageCapture.NoImage,
            maxEncodedCharacters: 12_000);
        var capture = new ClipboardImageCapture(
            ClipboardImageCaptureStatus.Ready,
            ClipboardImageSourceKind.Bytes,
            Bytes: pngBytes);

        var result = await service.ConvertToDataUriAsync(capture);

        Assert.True(result.Succeeded);
        Assert.True(result.Compressed);
        Assert.Equal("image/jpeg", result.MimeType);
        Assert.StartsWith("data:image/jpeg;base64,", result.DataUri);
        Assert.InRange(result.EncodedCharacterCount, 6_000, 12_000);
        Assert.Equal(result.DataUri!.Length, result.EncodedCharacterCount);
        Assert.Equal(pngBytes.Length, result.OriginalByteCount);
        var payload = Convert.FromBase64String(result.DataUri!["data:image/jpeg;base64,".Length..]);
        Assert.Equal([0xFF, 0xD8, 0xFF], payload[..3]);
        Assert.Contains("source=bytes", log.Single("clipboard.image.converted"));
    }

    private static (BitmapSource Bitmap, byte[] PngBytes) CreateNoisyImageOnStaThread(int width, int height)
    {
        BitmapSource? bitmap = null;
        byte[]? pngBytes = null;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                var random = new Random(12345);
                var pixels = new byte[width * height * 4];
                random.NextBytes(pixels);
                for (var index = 3; index < pixels.Length; index += 4)
                {
                    pixels[index] = 255;
                }

                bitmap = BitmapSource.Create(
                    width,
                    height,
                    96,
                    96,
                    PixelFormats.Bgra32,
                    palette: null,
                    pixels,
                    stride: width * 4);
                bitmap.Freeze();
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var stream = new MemoryStream();
                encoder.Save(stream);
                pngBytes = stream.ToArray();
            }
            catch (Exception exception)
            {
                error = exception;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null)
        {
            throw error;
        }

        return (bitmap!, pngBytes!);
    }

    private static BitmapSource CreateFrozenBitmapOnStaThread()
    {
        BitmapSource? bitmap = null;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                var pixels = new byte[]
                {
                    0, 0, 255, 255,
                    0, 255, 0, 255,
                    255, 0, 0, 255,
                    255, 255, 255, 255,
                };
                bitmap = BitmapSource.Create(
                    2,
                    2,
                    96,
                    96,
                    PixelFormats.Bgra32,
                    palette: null,
                    pixels,
                    stride: 8);
                bitmap.Freeze();
            }
            catch (Exception exception)
            {
                error = exception;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null)
        {
            throw error;
        }

        return bitmap!;
    }

    private sealed class FakeLog : IDiagnosticLog
    {
        public List<(string Level, string Event, string Message, Exception? Exception)> Entries { get; } = [];

        public bool IsEnabled => true;

        public void Info(string eventName, string message) =>
            Entries.Add(("INFO", eventName, message, null));

        public void Warn(string eventName, string message) =>
            Entries.Add(("WARN", eventName, message, null));

        public void Error(string eventName, string message, Exception? exception = null) =>
            Entries.Add(("ERROR", eventName, message, exception));

        public void Timing(string eventName, long elapsedMilliseconds)
        {
        }

        public void Flush()
        {
        }

        public string Single(string eventName) => Entries.Single(e => e.Event == eventName).Message;
    }
}
