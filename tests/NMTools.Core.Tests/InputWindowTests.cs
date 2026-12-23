using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NMTools.App.Infrastructure;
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

    [Fact]
    public void BubbleContentRendered_LogsPostRenderProbesForDispatcherPriorities()
    {
        RunOnSta(() =>
        {
            EnsureApplication();
            var log = new CapturingLog();
            var window = new InputWindow(
                new ScreenPosition(100, 100),
                enableAnimations: false,
                log: log,
                triggerTimestamp: Stopwatch.GetTimestamp());
            try
            {
                // 不真正显示窗口（避免激活/抢焦点），直接触发 WPF 的 ContentRendered 回调。
                var onContentRendered = typeof(Window).GetMethod(
                    "OnContentRendered",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.NotNull(onContentRendered);
                onContentRendered!.Invoke(window, [EventArgs.Empty]);

                var frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(
                    DispatcherPriority.SystemIdle,
                    new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);

                var probes = log.Entries
                    .Where(entry => entry.EventName == "bridge.bubble.probe")
                    .Select(entry => entry.Message)
                    .ToArray();

                Assert.Collection(
                    probes,
                    message => Assert.Contains("priority=normal", message),
                    message => Assert.Contains("priority=render", message),
                    message => Assert.Contains("priority=input", message),
                    message => Assert.Contains("priority=send", message),
                    message => Assert.Contains("priority=background", message),
                    message => Assert.Contains("priority=contextIdle", message),
                    message => Assert.Contains("priority=applicationIdle", message));
                Assert.All(probes, message =>
                {
                    Assert.Contains("elapsedMs=", message);
                    Assert.Contains("sinceRenderedMs=", message);
                    Assert.Contains("deltaMs=", message);
                });
                Assert.Contains(log.Entries, entry =>
                    entry.EventName == "bridge.bubble.step"
                    && entry.Message.Contains("step=rendered", StringComparison.Ordinal));
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void WindowActivated_LogsBubbleEvent()
    {
        RunOnSta(() =>
        {
            EnsureApplication();
            var log = new CapturingLog();
            var window = new InputWindow(
                new ScreenPosition(100, 100),
                enableAnimations: false,
                log: log,
                triggerTimestamp: Stopwatch.GetTimestamp());
            try
            {
                var onActivated = typeof(Window).GetMethod(
                    "OnActivated",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.NotNull(onActivated);
                onActivated!.Invoke(window, [EventArgs.Empty]);

                Assert.Contains(log.Entries, entry =>
                    entry.EventName == "bridge.bubble.event"
                    && entry.Message.Contains("name=activated", StringComparison.Ordinal)
                    && entry.Message.Contains("elapsedMs=", StringComparison.Ordinal));
            }
            finally
            {
                window.Close();
            }
        });
    }

    private sealed class CapturingLog : IDiagnosticLog
    {
        public List<(string Level, string EventName, string Message)> Entries { get; } = [];

        public bool IsEnabled => true;

        public void Info(string eventName, string message) => Entries.Add(("INFO", eventName, message));

        public void Warn(string eventName, string message) => Entries.Add(("WARN", eventName, message));

        public void Error(string eventName, string message, Exception? exception = null) =>
            Entries.Add(("ERROR", eventName, message));

        public void Timing(string eventName, long elapsedMilliseconds) =>
            Entries.Add(("INFO", eventName, $"elapsedMs={elapsedMilliseconds}"));

        public void Flush()
        {
        }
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
