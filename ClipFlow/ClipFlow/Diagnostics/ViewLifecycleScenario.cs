using ClipFlow.Core;
using ClipFlow.Services;
using ClipFlow.ViewModels;
using ClipFlow.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics;
using static ClipFlow.Core.LocalizedStrings;

namespace ClipFlow.Diagnostics;

internal static class ViewLifecycleScenario
{
    internal static async Task RunAsync(Grid root, MainViewModel model, List<string> report)
    {
        var work = new RectInt32(-1920, -100, 1920, 1080);
        var bounds = QuickHistoryWindow.PickerBounds(work, -1, 970, 1.5);
        if (bounds is not { X: -540, Y: 380, Width: 540, Height: 600 }
            || QuickHistoryWindow.PickerBounds(work, -1920, -100, 0).Width != 360
            || QuickHistoryWindow.PickerBounds(new RectInt32(0, 0, 200, 220), 80, 60, 2).Height != 220)
            throw new InvalidOperationException("Picker bounds exceed the monitor work area.");
        report.Add("PASS: picker respects negative monitor coordinates, scaling, zero DPI and small work areas");

        var blocked = new TaskCompletionSource<ulong>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new FileDetailRow(new FileReference("first", true));
        var second = new FileDetailRow(new FileReference("second", true));
        await first.MeasureAsync((_, _) => blocked.Task, default, TimeSpan.FromMilliseconds(30));
        if (!first.CanMeasure || !first.Metadata.Contains(L("FileSizeUnknown"))) throw new InvalidOperationException("Folder stayed busy.");
        await second.MeasureAsync((_, _) => Task.FromResult(1024UL), default, TimeSpan.FromSeconds(1));
        await first.MeasureAsync((_, _) => Task.FromResult(2048UL), default, TimeSpan.FromSeconds(1));
        blocked.SetException(new IOException("late result"));
        await Task.Yield();
        if (!second.Metadata.Contains(ClipboardFormats.FormatFileSize(1024)) || !first.Metadata.Contains(ClipboardFormats.FormatFileSize(2048)))
            throw new InvalidOperationException("A previous folder measurement overwrote a later request.");
        report.Add("PASS: a timed-out folder allows another folder and a retry before its worker finishes");

        var menu = new TrayMenuWindow(_ => { });
        try
        {
            var startup = new StartupSnapshot(true, true, "StartupEnabledHelp");
            menu.UpdateItems((true, true), startup);
            var recording = (MenuFlyoutItem)menu.CommandsForTest[TrayService.ToggleRecordingCommand];
            var toggle = (ToggleMenuFlyoutItem)menu.CommandsForTest[TrayService.ToggleStartupCommand];
            var binding = recording.GetBindingExpression(MenuFlyoutItem.TextProperty);
            menu.UpdateItems((true, true), startup);
            if (!ReferenceEquals(binding, recording.GetBindingExpression(MenuFlyoutItem.TextProperty)) || !toggle.IsChecked)
                throw new InvalidOperationException("Unchanged tray state replaced a binding.");
            menu.UpdateItems((true, false), new StartupSnapshot(false, false, "StartupUnavailable"));
            if (menu.CommandsForTest[TrayService.ToggleRecordingCommand] != recording || recording.Text != L("ResumeRecording")
                || toggle.IsEnabled || toggle.IsChecked) throw new InvalidOperationException("Tray state was not refreshed in place.");
            report.Add("PASS: tray items retain unchanged bindings and update recording and startup state in place");
        }
        finally { menu.Shutdown(); }

        var host = new Grid { Width = 420, Height = 320 };
        Grid.SetRowSpan(host, 2);
        root.Children.Add(host);
        try
        {
            var grid = new GridView { Visibility = Visibility.Collapsed, ItemsSource = new[] { "sample" } };
            var wheel = new ListWheelScroll(grid, 48);
            host.Children.Add(grid);
            host.UpdateLayout();
            grid.Visibility = Visibility.Visible;
            host.UpdateLayout();
            await WaitAsync(() => wheel.AttachedForTest, "The initially collapsed GridView did not attach its scroll viewer.");
            grid.Visibility = Visibility.Collapsed;
            if (wheel.AttachedForTest || ListWheelScroll.ScrollDistance(1, 48, 300) != 16 ||
                ListWheelScroll.ScrollDistance(3, 48, 300) != 48 || ListWheelScroll.ScrollDistance(uint.MaxValue, 48, 300) != 300)
                throw new InvalidOperationException("Wheel attachment or system distances are incorrect.");
            report.Add("PASS: a collapsed grid attaches when shown, detaches when hidden and respects line and page scrolling");

            var now = DateTimeOffset.UtcNow;
            var record = new ClipboardRecord("image", ContentKind.Image, null, "", "images/missing.png", null, 1, 1, now, now, false);
            var image = new RecordViewModel(record, model);
            if (image.Thumbnail is not null) throw new InvalidOperationException("Reading the thumbnail allocated a bitmap.");
            var card = new RecordCard { DataContext = image };
            host.Children.Add(card);
            await WaitAsync(() => image.ImageFailureVisibility == Visibility.Visible, "Missing thumbnail had no placeholder.");
            var pngPath = model.Store.ResolveFile("images/recovered.png");
            await File.WriteAllBytesAsync(pngPath, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aP3sAAAAASUVORK5CYII="));
            image.Update(record with { ThumbnailPath = "images/recovered.png" });
            await WaitAsync(() => image.Thumbnail is { PixelWidth: 1 }, "A repaired thumbnail did not load.");
            card.DataContext = new RecordViewModel(record with { Id = "other", ThumbnailPath = "images/recovered.png" }, model);
            await WaitAsync(() => image.Thumbnail is null, "The recycled card retained the previous bitmap.");
            var other = (RecordViewModel)card.DataContext;
            await WaitAsync(() => other.Thumbnail is { PixelWidth: 1 }, "Recycled image did not load.");
            host.Children.Remove(card);
            await WaitAsync(() => other.Thumbnail is null, "The unloaded card retained a bitmap.");
            report.Add("PASS: thumbnail reads are passive, missing images recover, recycling and unload release bitmap references");

            var stack = new StackPanel();
            stack.Children.Add(card);
            stack.Children.Add(new Border { Height = 1200 });
            var scroller = new ScrollViewer { Content = stack, Height = 280 };
            host.Children.Add(scroller);
            await WaitAsync(() => other.Thumbnail is not null && scroller.ScrollableHeight > 700, "Scroll fixture did not load.");
            scroller.ChangeView(null, 700, null, true);
            await WaitAsync(() => other.Thumbnail is null, "Offscreen image retained a bitmap.");
            scroller.ChangeView(null, 0, null, true);
            await WaitAsync(() => other.Thumbnail is not null, "Returning to the image did not request it again.");
            stack.Children.Remove(card);
            host.Children.Remove(scroller);
            report.Add("PASS: scrolling an image out of the viewport releases its bitmap and scrolling back reloads it");

            var text = (TextBlock)card.FindName("PreviewText");
            text.Text = "match me";
            SearchHighlight.SetQuery(text, "match");
            var detail = new ImageDetailView(pngPath, other, () => Task.CompletedTask, () => Task.CompletedTask);
            var copy = (Button)detail.FindName("CopyButton");
            host.Children.Add(card);
            host.Children.Add(detail);
            await WaitAsync(() => detail.IsLoaded, "The image detail did not load.");
            await detail.LoadTask;
            CopyFeedback.SetIsCopied(copy, true);
            foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
            {
                host.RequestedTheme = theme;
                await Task.Yield();
                var match = text.TextHighlighters.Single();
                if (match.Background != SearchHighlight.GetMatchBackground(text) || match.Foreground != SearchHighlight.GetMatchForeground(text)
                    || copy.Background != CopyFeedback.GetSuccessBackground(copy) || copy.Foreground != CopyFeedback.GetSuccessForeground(copy))
                    throw new InvalidOperationException("The active theme and feedback brushes diverged.");
            }
            report.Add("PASS: match and copy brushes track light and dark themes on the element");
            var unloaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            detail.Unloaded += (_, _) => unloaded.TrySetResult();
            host.Children.Remove(detail);
            await unloaded.Task.WaitAsync(TimeSpan.FromSeconds(2));
            if (((Image)detail.FindName("OriginalImage")).Source is not null)
                throw new InvalidOperationException("An unloaded image detail retained the original.");
            var canceled = new ImageDetailView(pngPath, other, () => Task.CompletedTask, () => Task.CompletedTask);
            var removed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            canceled.Loaded += (_, _) => host.Children.Remove(canceled);
            canceled.Unloaded += (_, _) => removed.TrySetResult();
            host.Children.Add(canceled);
            await removed.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await canceled.LoadTask.WaitAsync(TimeSpan.FromSeconds(2));
            if (((Image)canceled.FindName("OriginalImage")).Source is not null
                || ((TextBlock)canceled.FindName("Failure")).Visibility == Visibility.Visible)
                throw new InvalidOperationException("A canceled load changed an unloaded preview.");
            if (Environment.GetEnvironmentVariable("CLIPFLOW_TEST_LARGE_IMAGE") == "1")
            {
                var path = Path.Combine(model.Store.RootPath, "..", "large-test.png");
                var large = new ImageDetailView(path, other, () => Task.CompletedTask, () => Task.CompletedTask);
                host.Children.Add(large);
                await WaitAsync(() => large.IsLoaded, "Large image fixture did not load.");
                await large.LoadTask;
                if (((Image)large.FindName("OriginalImage")).Source is not Microsoft.UI.Xaml.Media.Imaging.BitmapImage
                    { PixelWidth: 6144, PixelHeight: 4608 })
                    {
                    var bitmap = ((Image)large.FindName("OriginalImage")).Source as Microsoft.UI.Xaml.Media.Imaging.BitmapImage;
                    throw new InvalidOperationException($"Unexpected preview size {bitmap?.PixelWidth} x {bitmap?.PixelHeight}, decode={bitmap?.DecodePixelWidth}, error={((TextBlock)large.FindName("Failure")).Visibility}");
                }
                host.Children.Remove(large);
                report.Add("PASS: 108 MP original opens in a bounded 6144 x 4608 preview");
            }
            var oversized = model.Store.ResolveFile("images/oversized.png");
            using (var file = File.Create(oversized)) file.SetLength((long)ImageService.MaxFileBytes + 1);
            var invalid = new ImageDetailView(oversized, other, () => Task.CompletedTask, () => Task.CompletedTask);
            host.Children.Add(invalid);
            await WaitAsync(() => invalid.IsLoaded, "Oversized image test failed to load.");
            await invalid.LoadTask;
            if (((TextBlock)invalid.FindName("Failure")).Text != L("ImageReadLimit"))
                throw new InvalidOperationException("The specific localized image error was lost.");
            host.Children.Remove(invalid);
            File.Delete(oversized);
            report.Add("PASS: preview unload releases the original and an oversized file shows the localized size error");
        }
        finally { root.Children.Remove(host); }
    }

    private static async Task WaitAsync(Func<bool> ready, string error)
    {
        for (var i = 0; i < 60 && !ready(); i++) await Task.Delay(25);
        if (!ready()) throw new TimeoutException(error);
    }
}
