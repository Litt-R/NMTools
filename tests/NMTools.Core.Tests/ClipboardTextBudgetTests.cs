using NMTools.Core;

namespace NMTools.Core.Tests;

public sealed class ClipboardTextBudgetTests
{
    [Fact]
    public void DefaultInputLength_UsesEntireClipboardBudget()
    {
        Assert.Equal(ClipboardTextBudget.MaxCharacters, new InputBridgeOptions().MaxInputLength);
        Assert.Equal(ClipboardTextBudget.MaxCharacters, InputBridgeOptions.DefaultMaxInputLength);
        Assert.Equal(ClipboardTextBudget.MaxCharacters, ImageDataUri.MaxEncodedCharacters);
    }

    [Fact]
    public void ImageBudget_ReservesTextSpaceAndSeparator()
    {
        Assert.Equal(
            ClipboardTextBudget.MaxCharacters - ClipboardTextBudget.ReservedTextCharactersForImage,
            ClipboardTextBudget.GetImageCharacterBudget(0));
        Assert.Equal(
            ClipboardTextBudget.MaxCharacters
                - 1234
                - ClipboardTextBudget.TextImageSeparatorCharacters
                - ClipboardTextBudget.ReservedTextCharactersForImage,
            ClipboardTextBudget.GetImageCharacterBudget(1234));
    }

    [Fact]
    public void TextCapacity_LeavesRoomForSeparator()
    {
        Assert.Equal(
            ClipboardTextBudget.MaxCharacters - 100 - ClipboardTextBudget.TextImageSeparatorCharacters,
            ClipboardTextBudget.GetTextCapacityWithImage(100));
        Assert.Equal(0, ClipboardTextBudget.GetTextCapacityWithImage(ClipboardTextBudget.MaxCharacters));
    }

    [Fact]
    public void FitsSubmission_AllowsExactlyAtLimitAndRejectsOverflow()
    {
        const string prefix = "data:image/png;base64,";
        const string text = "请看这张图";
        var dataUri = prefix + new string(
            'A',
            ClipboardTextBudget.MaxCharacters - text.Length - ClipboardTextBudget.TextImageSeparatorCharacters - prefix.Length);

        Assert.True(ClipboardTextBudget.FitsSubmission(text, [dataUri]));
        Assert.False(ClipboardTextBudget.FitsSubmission(text + "!", [dataUri]));
        Assert.False(ClipboardTextBudget.FitsSubmission(text, [dataUri + "A"]));
    }
}
