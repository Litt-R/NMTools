using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NMTools.App.Views;
using NMTools.Core;

namespace NMTools.Core.Tests;

[CollectionDefinition("WpfWindowTests", DisableParallelization = true)]
public sealed class WpfWindowTestsCollection
{
}

[Collection("WpfWindowTests")]
public sealed class InputWindowTests
{
    [Fact]
    public void NewBubble_DisablesContextMenu_AndUsesSharedTextBudget()
    {
        RunOnSta(() =>
        {
            EnsureApplication();
            var window = new InputWindow(new ScreenPosition(100, 100), enableAnimations: false);
            try
            {
                var textBox = Assert.IsType<TextBox>(window.FindName("InputTextBox"));

                Assert.Null(textBox.ContextMenu);
                Assert.False(ContextMenuService.GetIsEnabled(textBox));
                Assert.Equal(ClipboardTextBudget.MaxCharacters, textBox.MaxLength);
                Assert.False(textBox.IsReadOnly);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void NewBubble_HonorsConfiguredSmallerInputLimit()
    {
        RunOnSta(() =>
        {
            EnsureApplication();
            var window = new InputWindow(
                new ScreenPosition(100, 100),
                maxInputLength: 50_000,
                enableAnimations: false);
            try
            {
                var textBox = Assert.IsType<TextBox>(window.FindName("InputTextBox"));

                Assert.Equal(50_000, textBox.MaxLength);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void RestoredImage_ReducesTextCapacity_AndSnapshotsDraftOnClose()
    {
        RunOnSta(() =>
        {
            EnsureApplication();
            var dataUri = "data:image/png;base64," + new string('A', 1000);
            var draft = new InputImageDraft(
                dataUri,
                "image/png",
                750,
                "已添加 PNG 图片（1 KB）",
                Thumbnail: null);
            var window = new InputWindow(
                new ScreenPosition(100, 100),
                enableAnimations: false,
                initialImages: [draft]);
            try
            {
                var textBox = Assert.IsType<TextBox>(window.FindName("InputTextBox"));
                var expectedCapacity = ClipboardTextBudget.GetTextCapacityWithImage(dataUri.Length);

                Assert.Equal(expectedCapacity, textBox.MaxLength);
                Assert.False(textBox.IsReadOnly);

                window.Close();

                var remaining = Assert.Single(window.RemainingImageDrafts);
                Assert.Equal(dataUri, remaining.DataUri);
                Assert.Equal("image/png", remaining.MimeType);
                Assert.Equal(750, remaining.RawByteCount);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void RestoredImageConsumingBudget_MakesTextReadOnly()
    {
        RunOnSta(() =>
        {
            EnsureApplication();
            const string prefix = "data:image/png;base64,";
            var dataUri = prefix + new string(
                'A',
                ClipboardTextBudget.MaxCharacters - ClipboardTextBudget.TextImageSeparatorCharacters - prefix.Length);
            var draft = new InputImageDraft(
                dataUri,
                "image/png",
                1000,
                "已添加 PNG 图片（1 KB）",
                Thumbnail: null);
            var window = new InputWindow(
                new ScreenPosition(100, 100),
                enableAnimations: false,
                initialImages: [draft]);
            try
            {
                var textBox = Assert.IsType<TextBox>(window.FindName("InputTextBox"));

                Assert.Equal(1, textBox.MaxLength);
                Assert.True(textBox.IsReadOnly);
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static void EnsureApplication()
    {
        var application = Application.Current ?? new Application
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown,
        };

        if (!application.Resources.Contains("AppFont"))
        {
            application.Resources["AppFont"] = new System.Windows.Media.FontFamily("Segoe UI");
        }
    }

    private static void RunOnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
        {
            throw new Xunit.Sdk.XunitException($"STA 线程中的测试失败：{failure}");
        }
    }
}
