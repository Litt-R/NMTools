using NMTools.Core;

namespace NMTools.Core.Tests;

public sealed class ImageDataUriTests
{
    private static readonly byte[] PngBytes =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x01, 0x02, 0x03,
    ];

    [Fact]
    public void TryCreate_PngBytes_ReturnsSingleLineDataUriThatRoundTrips()
    {
        var result = ImageDataUri.TryCreate("image/png", PngBytes);

        Assert.True(result.Succeeded);
        Assert.NotNull(result.DataUri);
        Assert.Equal("image/png", result.MimeType);
        Assert.Equal(PngBytes.Length, result.RawByteCount);
        Assert.Equal(result.DataUri!.Length, result.EncodedCharacterCount);
        Assert.StartsWith("data:image/png;base64,", result.DataUri);
        Assert.DoesNotContain('\n', result.DataUri);
        Assert.DoesNotContain('\r', result.DataUri);
        var payload = result.DataUri["data:image/png;base64,".Length..];
        Assert.Equal(PngBytes, Convert.FromBase64String(payload));
    }

    [Theory]
    [InlineData("image/png", "image/png")]
    [InlineData("IMAGE/JPEG", "image/jpeg")]
    [InlineData(" image/gif ", "image/gif")]
    public void NormalizeMimeType_NormalizesSupportedTypes(string input, string expected)
    {
        Assert.Equal(expected, ImageDataUri.NormalizeMimeType(input));
    }

    [Fact]
    public void TryCreate_EmptyBytes_ReturnsEmptyError()
    {
        var result = ImageDataUri.TryCreate("image/png", []);

        Assert.False(result.Succeeded);
        Assert.Equal(ImageDataUri.ErrorEmpty, result.ErrorCode);
        Assert.Null(result.DataUri);
    }

    [Fact]
    public void TryCreate_TooLargeBytes_ReturnsTooLargeError()
    {
        var bytes = new byte[ImageDataUri.MaxRawImageBytes + 1];

        var result = ImageDataUri.TryCreate("image/png", bytes);

        Assert.False(result.Succeeded);
        Assert.Equal(ImageDataUri.ErrorTooLarge, result.ErrorCode);
        Assert.Equal(bytes.Length, result.RawByteCount);
        Assert.Null(result.DataUri);
    }

    [Fact]
    public void TryCreate_BytesOverEncodedLimitButUnderRawLimit_ReturnsTooLargeError()
    {
        // 5 MB raw limit is much larger than the 1 MiB Data URI character budget,
        // so the encoded-character cap must reject before building the full string.
        var bytes = new byte[ImageDataUri.MaxEncodedCharacters];

        var result = ImageDataUri.TryCreate("image/png", bytes);

        Assert.False(result.Succeeded);
        Assert.Equal(ImageDataUri.ErrorTooLarge, result.ErrorCode);
        Assert.Null(result.DataUri);
    }

    [Fact]
    public void TryCreate_UnsupportedMime_ReturnsUnsupportedError()
    {
        var result = ImageDataUri.TryCreate("text/plain", PngBytes);

        Assert.False(result.Succeeded);
        Assert.Equal(ImageDataUri.ErrorUnsupportedMime, result.ErrorCode);
    }

    [Fact]
    public void DetectMimeType_RecognizesCommonImageSignatures()
    {
        Assert.Equal("image/png", ImageDataUri.DetectMimeType(PngBytes));
        Assert.Equal("image/jpeg", ImageDataUri.DetectMimeType([0xFF, 0xD8, 0xFF, 0xE0]));
        Assert.Equal("image/gif", ImageDataUri.DetectMimeType("GIF89a"u8));
        Assert.Equal(
            "image/webp",
            ImageDataUri.DetectMimeType([0x52, 0x49, 0x46, 0x46, 0, 0, 0, 0, 0x57, 0x45, 0x42, 0x50]));
        Assert.Equal("image/bmp", ImageDataUri.DetectMimeType("BM"u8));
        Assert.Null(ImageDataUri.DetectMimeType([1, 2, 3, 4]));
    }

    [Fact]
    public void SubmissionTextComposer_CombinesTextAndImagesOnSeparateLines()
    {
        Assert.Equal("hello", SubmissionTextComposer.Compose("hello", []));
        Assert.Equal("", SubmissionTextComposer.Compose(null, []));
        Assert.Equal(
            "data:image/png;base64,AAA=",
            SubmissionTextComposer.Compose("", ["data:image/png;base64,AAA="]));
        Assert.Equal(
            "请看这张图\n\ndata:image/png;base64,AAA=\ndata:image/jpeg;base64,BBB=",
            SubmissionTextComposer.Compose(
                "请看这张图",
                ["data:image/png;base64,AAA=", "data:image/jpeg;base64,BBB="]));
    }

    [Theory]
    [InlineData("clip.png", true)]
    [InlineData("clip.JPG", true)]
    [InlineData("clip.jpeg", true)]
    [InlineData("clip.gif", true)]
    [InlineData("clip.webp", true)]
    [InlineData("clip.bmp", true)]
    [InlineData("clip.txt", false)]
    [InlineData("clip", false)]
    public void IsSupportedImageFile_ChecksExtensionCaseInsensitively(string path, bool expected)
    {
        Assert.Equal(expected, ImageDataUri.IsSupportedImageFile(path));
    }
}
