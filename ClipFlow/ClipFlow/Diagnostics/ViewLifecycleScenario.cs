using ClipFlow.Core;
using ClipFlow.Services;
using ClipFlow.ViewModels;
using ClipFlow.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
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
        blocked.SetResult(4096UL);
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
            var startupTipBinding = toggle.GetBindingExpression(ToolTipService.ToolTipProperty);
            menu.UpdateItems((true, true), startup);
            if (binding is null || !ReferenceEquals(binding, recording.GetBindingExpression(MenuFlyoutItem.TextProperty))
                || startupTipBinding is null || !ReferenceEquals(startupTipBinding, toggle.GetBindingExpression(ToolTipService.ToolTipProperty))
                || !toggle.IsChecked)
                throw new InvalidOperationException("Unchanged tray state replaced or lost a binding.");
            menu.UpdateItems((true, false), new StartupSnapshot(false, false, "StartupUnavailable"));
            if (menu.CommandsForTest[TrayService.ToggleRecordingCommand] != recording || recording.Text != L("ResumeRecording")
                || toggle.IsEnabled || toggle.IsChecked) throw new InvalidOperationException("Tray state was not refreshed in place.");
            menu.UpdateItems((false, false), new StartupSnapshot(false, false, "StartupUnavailable"));
            if (recording.IsEnabled || recording.Text != L("RecordingUnavailable"))
                throw new InvalidOperationException("Unready tray state did not disable recording toggle.");
            report.Add("PASS: tray items retain unchanged bindings and update recording and startup state in place");
        }
        finally { menu.Shutdown(); }

        await CheckOobeAsync(root, model, report);
        await CheckSettingsHeaderAsync(root, model, report);
        await CheckContinuousTextAsync(root, model, report);
        await CheckGridResizeAsync(root, model, report);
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

            // Wide images (e.g. 884x72) shrink vertically under Uniform stretch; sweeping both viewport edges must not cycle layout.
            var widePath = model.Store.ResolveFile("images/wide-banner.png");
            await WriteSolidPngAsync(widePath, 884, 72);
            var wideRecord = new ClipboardRecord("wide", ContentKind.Image, null, "", "images/wide-banner.png", "images/wide-banner.png", 884, 72, now, now, false);
            var wideVm = new RecordViewModel(wideRecord, model);
            var wideCard = new RecordCard { DataContext = wideVm };
            var wideStack = new StackPanel();
            wideStack.Children.Add(new Border { Height = 500 });
            wideStack.Children.Add(wideCard);
            wideStack.Children.Add(new Border { Height = 500 });
            var wideScroller = new ScrollViewer { Content = wideStack, Height = 280 };
            host.Children.Add(wideScroller);
            await WaitAsync(() => wideScroller.ScrollableHeight > 500, "Wide image scroll fixture did not load.");
            var loads = 0;
            var releases = 0;
            wideVm.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName != nameof(RecordViewModel.Thumbnail)) return;
                if (wideVm.Thumbnail is null) releases++;
                else loads++;
            };
            for (var pass = 1; pass <= 3; pass++)
            {
                for (var offset = 200; offset <= 960; offset += 8)
                {
                    wideScroller.ChangeView(null, offset, null, true);
                    if (offset == 504)
                        await WaitAsync(() => wideVm.Thumbnail is { PixelWidth: 884, PixelHeight: 72 }, "Visible wide image did not decode.");
                    await Task.Delay(10);
                }
                await WaitAsync(() => wideVm.Thumbnail is null, "Wide image retained above viewport.");
                if (loads != pass || releases != pass)
                    throw new InvalidOperationException($"Wide image pass {pass}: {loads} loads, {releases} releases.");
                wideScroller.ChangeView(null, 0, null, true);
                await WaitAsync(() => wideScroller.VerticalOffset == 0, "Wide image scroll did not reset.");
            }
            wideStack.Children.Remove(wideCard);
            host.Children.Remove(wideScroller);
            report.Add("PASS: three wide-image viewport sweeps each loaded and released exactly once");

            var tallPath = model.Store.ResolveFile("images/tall.png");
            await WriteSolidPngAsync(tallPath, 128, 4096);
            var tall = new RecordViewModel(record with { Id = "tall", ImagePath = "images/tall.png", Width = 0, Height = 0 }, model);
            var tallCard = new RecordCard { DataContext = tall };
            host.Children.Add(tallCard);
            // URI-backed BitmapImage can report the original pixel dimensions even with a decode target.
            await WaitAsync(() => tall.Thumbnail is { PixelWidth: > 0, PixelHeight: > 0 }, "Tall preview did not decode.");
            if (tall.Thumbnail is not { DecodePixelHeight: ImageService.ThumbnailMaxEdge, DecodePixelWidth: 0 })
                throw new InvalidOperationException("Unknown dimensions did not bound the tall preview by its long edge.");
            host.Children.Remove(tallCard);
            await WaitAsync(() => tall.Thumbnail is null, "Tall preview was retained after unload.");
            if (await Task.Run(() => ImageService.ReadPngDimensions(tallPath)) != (128, 4096))
                throw new InvalidOperationException("Preview changed the original dimensions.");
            report.Add("PASS: missing dimensions and no thumbnail request long-edge decoding, release on unload and preserve the 128x4096 original");

            var text = (TextBlock)card.FindName("PreviewText");
            text.Text = "match me";
            SearchHighlight.SetQuery(text, "match");
            var detail = new ImageDetailView(pngPath, other, () => Task.CompletedTask, () => Task.CompletedTask);
            var copy = (Button)detail.FindName("CopyButton");
            host.Children.Add(card);
            host.Children.Add(detail);
            await WaitAsync(() => detail.IsLoaded, "The image detail did not load.");
            await detail.LoadTask;
            if (((Image)detail.FindName("OriginalImage")).Stretch != Stretch.Uniform
                || ((Image)detail.FindName("OriginalImage")).Source is not Microsoft.UI.Xaml.Media.Imaging.BitmapImage { PixelWidth: 1 }
                || ((TextBlock)detail.FindName("Failure")).Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("The image detail failed to decode before testing unload.");
            CopyFeedback.SetIsCopied(copy, true);
            var themeColors = new List<(Windows.UI.Color MatchBg, Windows.UI.Color CopyBg)>();
            foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
            {
                host.RequestedTheme = theme;
                host.UpdateLayout();
                await Task.Yield();
                var match = text.TextHighlighters.Single();
                if (match.Background != SearchHighlight.GetMatchBackground(text) || match.Foreground != SearchHighlight.GetMatchForeground(text)
                    || copy.Background != CopyFeedback.GetSuccessBackground(copy) || copy.Foreground != CopyFeedback.GetSuccessForeground(copy))
                    throw new InvalidOperationException("The active theme and feedback brushes diverged.");
                if (match.Background is not Microsoft.UI.Xaml.Media.SolidColorBrush matchBg
                    || copy.Background is not Microsoft.UI.Xaml.Media.SolidColorBrush copyBg)
                    throw new InvalidOperationException("Theme feedback brushes were not solid color brushes.");
                themeColors.Add((matchBg.Color, copyBg.Color));
            }
            if (themeColors[0].MatchBg == themeColors[1].MatchBg || themeColors[0].CopyBg == themeColors[1].CopyBg)
                throw new InvalidOperationException("Theme switch did not produce distinct Light and Dark feedback brush colors.");
            CopyFeedback.SetIsCopied(copy, false);
            if (Equals(copy.Background, CopyFeedback.GetSuccessBackground(copy))
                || Equals(copy.Foreground, CopyFeedback.GetSuccessForeground(copy))
                || copy.Background is not Microsoft.UI.Xaml.Media.SolidColorBrush { Color.A: 0 }
                || copy.Resources.Count != 0)
                throw new InvalidOperationException($"Clearing CopyFeedback left brush overrides behind (bg={copy.Background}, count={copy.Resources.Count}).");
            report.Add("PASS: match and copy brushes track distinct light and dark themes and clean up when cleared");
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

            // Always exercise the >6144 bounded-decode path with a fast wide PNG (exact 0.8x -> 6144x64).
            var boundedPath = model.Store.ResolveFile("images/bounded-7680x80.png");
            await WriteSolidPngAsync(boundedPath, 7680, 80);
            var bounded = new ImageDetailView(boundedPath, other, () => Task.CompletedTask, () => Task.CompletedTask);
            host.Children.Add(bounded);
            await WaitAsync(() => bounded.IsLoaded, "Bounded preview fixture did not load.");
            await bounded.LoadTask;
            if (((Image)bounded.FindName("OriginalImage")).Source is not Microsoft.UI.Xaml.Media.Imaging.BitmapImage
                { DecodePixelWidth: 6144, DecodePixelHeight: 0, DecodePixelType: Microsoft.UI.Xaml.Media.Imaging.DecodePixelType.Physical, PixelWidth: > 0, PixelHeight: > 0 }
                || ((TextBlock)bounded.FindName("PixelLabel")).Text != L("ImagePixelSize", 7680, 80)
                || ((TextBlock)bounded.FindName("Failure")).Visibility != Visibility.Collapsed)
            {
                var b = ((Image)bounded.FindName("OriginalImage")).Source as Microsoft.UI.Xaml.Media.Imaging.BitmapImage;
                throw new InvalidOperationException($"Bounded >6144 preview unexpected: {b?.PixelWidth}x{b?.PixelHeight}, decode={b?.DecodePixelWidth} ({b?.DecodePixelType}), failure={((TextBlock)bounded.FindName("Failure")).Visibility}.");
            }
            host.Children.Remove(bounded);
            File.Delete(boundedPath);
            report.Add("PASS: images exceeding 6144 px open in a bounded preview on every run");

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
            await CheckMixedVirtualizedLayoutsAsync(host, model, wideRecord, report);
        }
        finally { root.Children.Remove(host); }
    }

    private static async Task CheckMixedVirtualizedLayoutsAsync(Grid host, MainViewModel model, ClipboardRecord wideImage, List<string> report)
    {
        var now = DateTimeOffset.UtcNow;
        var mixed = Enumerable.Range(0, 60).Select(i => (i % 3) switch
        {
            0 => new RecordViewModel(wideImage with { Id = $"mix-img-{i}", CopiedAt = now.AddSeconds(-i) }, model),
            1 => new RecordViewModel(new ClipboardRecord($"mix-file-{i}", ContentKind.Files, "doc.txt", "", null, null, 0, 0, now, now.AddSeconds(-i), false,
                Formats: new ClipboardFormats(Files: [new FileReference(Path.Combine(model.Store.RootPath, "doc.txt"), false, 512)])), model),
            _ => new RecordViewModel(new ClipboardRecord($"mix-txt-{i}", ContentKind.Text, $"Mixed record {i}", "", null, null, 0, 0, now, now.AddSeconds(-i), false), model)
        }).ToArray();

        var view = new HistoryView { DataContext = model };
        host.Children.Add(view);
        try
        {
            var list = (ListView)view.FindName("HistoryList");
            var grid = (GridView)view.FindName("HistoryGrid");
            list.ItemsSource = mixed;
            host.UpdateLayout();
            var listScroller = IntegrationScenario.FindDescendant<ScrollViewer>(list);
            await WaitAsync(() => listScroller.ScrollableHeight > 400, "Mixed HistoryList did not become scrollable.");
            for (var offset = 0d; offset <= Math.Min(listScroller.ScrollableHeight, 1200d); offset += 120d)
            {
                listScroller.ChangeView(null, offset, null, true);
                await Task.Delay(15);
            }
            listScroller.ChangeView(null, 0, null, true);
            await WaitAsync(() => mixed[0].Thumbnail is { PixelWidth: 884, PixelHeight: 72 }, "Mixed HistoryList wide image did not decode.");

            list.ItemsSource = null;
            await WaitAsync(() => mixed.All(item => item.Thumbnail is null), "Clearing cards retained thumbnail references.");
            list.ItemTemplate = (DataTemplate)view.Resources["CompactTemplate"];
            list.ItemsSource = mixed;
            host.UpdateLayout();
            await CheckCompactRowsAsync(list, mixed[0]);
            list.ItemsSource = null;
            await WaitAsync(() => mixed.All(item => item.Thumbnail is null), "Clearing compact rows retained thumbnail references.");
            report.Add("PASS: compact rows align images, files and text, swap time and star for actions, and release small thumbnails");

            // Switch to Grid layout (TileTemplate) with real mixed image records.
            list.Visibility = Visibility.Collapsed;
            grid.Visibility = Visibility.Visible;
            grid.ItemsSource = mixed;
            host.UpdateLayout();
            var gridScroller = IntegrationScenario.FindDescendant<ScrollViewer>(grid);
            await WaitAsync(() => gridScroller.ScrollableHeight > 200, "Mixed HistoryGrid did not become scrollable.");
            for (var offset = 0d; offset <= Math.Min(gridScroller.ScrollableHeight, 900d); offset += 90d)
            {
                gridScroller.ChangeView(null, offset, null, true);
                await Task.Delay(15);
            }
            gridScroller.ChangeView(null, 0, null, true);
            await WaitAsync(() => mixed[0].Thumbnail is { PixelWidth: 884, PixelHeight: 72 }, "Mixed HistoryGrid TileTemplate wide image did not decode.");
            var tile = (FrameworkElement)((GridViewItem)grid.ContainerFromIndex(0)).ContentTemplateRoot;
            var image = (Grid)tile.FindName("TileImage");
            var caption = (TextBlock)tile.FindName("TileCaption");
            var previewButton = (Button)tile.FindName("TilePreviewButton");
            var date = (TextBlock)tile.FindName("TileDate");
            var today = DateTimeOffset.Now;
            mixed[0].Update(mixed[0].Record with { CopiedAt = today, Formats = new ClipboardFormats(Image: new ImageFileDetails(LocalBytes: 2048)) });
            host.UpdateLayout();
            var height = image.ActualHeight;
            var captionTop = caption.TransformToVisual(tile).TransformPoint(default).Y;
            if (image.Background is not ImageBrush { Stretch: Stretch.UniformToFill, AlignmentY: AlignmentY.Center } brush
                || brush.ImageSource != mixed[0].Thumbnail || height <= 0 || ToolTipService.GetToolTip(previewButton) is not null
                || caption.Text != "884 × 72 · 2 KB" || date.Text != today.ToString("HH:mm", Culture))
                throw new InvalidOperationException("Grid screenshot did not fill its tile with a compact caption, local time and no path.");

            var yesterday = today.AddDays(-1);
            var fileName = $"{Guid.NewGuid():N}.png";
            mixed[0].Update(mixed[0].Record with
            {
                ImagePath = "images/tall.png", ThumbnailPath = null, Width = 128, Height = 4096, CopiedAt = yesterday,
                Formats = new ClipboardFormats(Image: new ImageFileDetails(Path.Combine(model.Store.RootPath, fileName), 3072))
            });
            await WaitAsync(() => mixed[0].Thumbnail is { PixelHeight: > 0 }, "Grid portrait did not decode.");
            host.UpdateLayout();
            if (brush.AlignmentY != AlignmentY.Top || brush.ImageSource != mixed[0].Thumbnail || image.ActualHeight != height
                || caption.TransformToVisual(tile).TransformPoint(default).Y != captionTop
                || ToolTipService.GetToolTip(previewButton) is not ToolTip { Content: string label } tip
                || label != fileName || caption.Text != "128 × 4096 · 3 KB"
                || date.Text != yesterday.ToString("M", Culture))
                throw new InvalidOperationException("Grid portrait lost its crop, alignment, filename tooltip or month/day.");
            ImageFileTip.Show(previewButton);
            if (!tip.IsOpen || tip.PlacementTarget != previewButton)
                throw new InvalidOperationException("Filename tip did not open immediately on the preview button.");
            mixed[0].Update(mixed[0].Record with { Formats = new ClipboardFormats(Image: new ImageFileDetails(LocalBytes: 3072)) });
            if (tip.IsOpen || ToolTipService.GetToolTip(previewButton) is not null)
                throw new InvalidOperationException("A recycled tile retained the previous image filename.");
            report.Add("PASS: grid keeps thumbnails and captions aligned, clears recycled filename tips and uses local times or dates");
            grid.ItemsSource = null;
            await WaitAsync(() => mixed.All(item => item.Thumbnail is null), "Clearing HistoryGrid retained thumbnail references.");
            report.Add("PASS: virtualized HistoryList and HistoryGrid TileTemplate scroll mixed wide images and release thumbnails cleanly");
        }
        finally
        {
            host.Children.Remove(view);
        }
    }

    private static async Task CheckCompactRowsAsync(ListView list, RecordViewModel item)
    {
        var original = item.Record;
        var now = DateTimeOffset.Now;
        item.Update(original with { CopiedAt = now, Formats = new ClipboardFormats(Image: new ImageFileDetails(LocalBytes: 2048)) });
        await WaitAsync(() => item.Thumbnail is { PixelWidth: > 0 } && list.ContainerFromIndex(2) is ListViewItem,
            "Compact image and text rows were not realized.");
        list.UpdateLayout();
        Grid Row(int index) => (Grid)((ListViewItem)list.ContainerFromIndex(index)).ContentTemplateRoot;
        var row = Row(0);
        var image = (Grid)row.FindName("CompactImage");
        var caption = (TextBlock)row.FindName("CompactImageCaption");
        var status = (StackPanel)row.FindName("CompactStatus");
        var date = (TextBlock)row.FindName("CompactDate");
        var star = (FontIcon)row.FindName("CompactStar");
        var actions = (ContentControl)row.FindName("CompactActions");
        var pixels = Math.Ceiling(32 * row.XamlRoot.RasterizationScale);
        if (image is not { ActualWidth: 32, ActualHeight: 32, Background: ImageBrush { Stretch: Stretch.UniformToFill } brush }
            || brush.ImageSource != item.Thumbnail || item.Thumbnail!.DecodePixelWidth != Math.Min(884, Math.Ceiling(884 * pixels / 72))
            || row.ActualHeight != Row(1).ActualHeight || row.ActualHeight != Row(2).ActualHeight
            || caption.Text != "884 × 72 · 2 KB" || date.Text != now.ToString("HH:mm", Culture)
            || star.Visibility != Visibility.Collapsed || status.Opacity != 1 || actions.Opacity != 0 || actions.IsHitTestVisible)
            throw new InvalidOperationException("Compact screenshot row has an incorrect thumbnail, caption, date or action state.");

        var fileName = $"{Guid.NewGuid():N}.png";
        item.Update(item.Record with { IsFavorite = true, CopiedAt = now.AddDays(-1),
            Formats = new ClipboardFormats(Image: new ImageFileDetails(Path.Combine(Path.GetTempPath(), fileName), 3072)) });
        list.UpdateLayout();
        if (!caption.Text.StartsWith("884 × 72 · 3 KB", StringComparison.Ordinal) || !caption.Text.EndsWith(fileName, StringComparison.Ordinal)
            || caption.Text.Contains(Path.DirectorySeparatorChar) || star.Visibility != Visibility.Visible
            || date.Text != now.AddDays(-1).ToString("M", Culture) || row.ActualHeight != Row(2).ActualHeight)
            throw new InvalidOperationException("Compact external images must keep the filename inline, show a star and retain the row height.");
        var width = caption.ActualWidth;
        HistoryView.ShowCompactActions(row, true);
        list.UpdateLayout();
        if (actions.Opacity != 1 || !actions.IsHitTestVisible || status.Opacity != 0 || caption.ActualWidth != width)
            throw new InvalidOperationException("Showing compact actions shifted the caption or left the timestamp visible.");
        HistoryView.ShowCompactActions(row, false);
        item.Update(original);
        if (actions.IsHitTestVisible || status.Opacity != 1 || caption.Text.Contains(fileName))
            throw new InvalidOperationException("Compact row retained its actions or previous filename.");
    }

    private static async Task CheckOobeAsync(Grid root, MainViewModel model, List<string> report)
    {
        static void Click(Button button)
        {
            var peer = new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(button);
            ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)peer.GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)).Invoke();
        }

        static (double X, double Y, double Width) BoundsIn(FrameworkElement element, UIElement container)
        {
            var origin = element.TransformToVisual(container).TransformPoint(default);
            return (origin.X, origin.Y, element.ActualWidth);
        }

        async Task CheckVisualsAsync(OobeDialog setup)
        {
            if (setup.FrameForTest.CornerRadius.TopLeft <= 0 || setup.PrimaryForTest.CornerRadius.TopLeft <= 0
                || setup.SkipForTest.CornerRadius.TopLeft <= 0)
                throw new InvalidOperationException("Onboarding lost its Fluent dialog or button corners.");
            if (setup.FrameForTest.BorderThickness.Left < 1 || !setup.HasDropShadowForTest)
                throw new InvalidOperationException("Onboarding lost its 1px frame border or elevation shadow.");
            if (setup.SmokeForTest.Fill is not Microsoft.UI.Xaml.Media.SolidColorBrush smoke || smoke.Color.A <= 0x4D)
                throw new InvalidOperationException("Onboarding smoke backdrop was not darkened.");
            await IntegrationScenario.RenderAsync(setup.FrameForTest, Path.Combine(model.Store.RootPath, $"Oobe-{setup.RequestedTheme}.png"));
        }

        var dialog = new OobeDialog(model) { XamlRoot = root.XamlRoot, RequestedTheme = ElementTheme.Light };
        var running = dialog.ShowAndCompleteAsync();
        var heading = (TextBlock)dialog.FindName("Heading");
        (double X, double Width)? primarySlot = null;
        foreach (var name in new[] { "OobeWelcome", "OobeStartup", "OobeShortcut", "OobeReady" })
        {
            await WaitAsync(() => heading.IsLoaded && heading.Text == L(name), $"Missing onboarding step {name}.");
            if (name == "OobeWelcome")
                await WaitAsync(() => ((Image)dialog.FindName("Logo")).Source is Microsoft.UI.Xaml.Media.Imaging.BitmapImage { PixelWidth: > 0 },
                    "Onboarding logo did not load.");
            heading.UpdateLayout();
            if (name == "OobeWelcome") await CheckVisualsAsync(dialog);
            var primary = BoundsIn(dialog.PrimaryForTest, dialog.FrameForTest);
            if (primary.Width < dialog.FrameForTest.ActualWidth - 64)
                throw new InvalidOperationException($"Onboarding primary button did not span the footer on {name}.");
            if (primarySlot is { } expected && (Math.Abs(primary.X - expected.X) > 1 || Math.Abs(primary.Width - expected.Width) > 1))
                throw new InvalidOperationException($"Onboarding primary button shifted horizontally on {name}.");
            primarySlot ??= (primary.X, primary.Width);
            var expectSkip = name != "OobeReady";
            if ((dialog.SkipForTest.Visibility == Visibility.Visible) != expectSkip)
                throw new InvalidOperationException($"Unexpected onboarding skip visibility on {name}.");
            if (expectSkip)
            {
                var skip = BoundsIn(dialog.SkipForTest, dialog.FrameForTest);
                if (skip.X <= dialog.FrameForTest.ActualWidth / 2 || skip.Y > 80)
                    throw new InvalidOperationException($"Onboarding skip button was not placed in the top-right header on {name}.");
            }
            if (heading.IsTextTrimmed || heading.ActualWidth <= 0) throw new InvalidOperationException($"Unreadable onboarding heading {name}.");
            if (name == "OobeStartup" && ((ToggleSwitch)dialog.FindName("StartupToggle")).IsEnabled != model.CanChangeStartup)
                throw new InvalidOperationException("Onboarding did not reflect Windows startup availability.");
            if (name == "OobeReady")
            {
                if (!dialog.HasCheckmarkVisualForTest)
                    throw new InvalidOperationException("Onboarding finish step did not create its animated vector checkmark.");
                var back = (Button)dialog.FindName("BackButton");
                Click(back);
                await WaitAsync(() => heading.Text == L("OobeShortcut"), "Onboarding back button did not return to shortcut step.");
                Click(dialog.PrimaryForTest);
                await WaitAsync(() => heading.Text == L("OobeReady"), "Onboarding did not return to finish step after stepping back.");
            }
            if (name == "OobeShortcut")
            {
                var back = (Button)dialog.FindName("BackButton");
                var shortcutBox = (TextBox)dialog.FindName("Shortcut");
                var shortcutError = (TextBlock)dialog.FindName("ShortcutError");
                if (shortcutBox.Text != model.ShortcutLabel)
                    throw new InvalidOperationException("Onboarding lost the saved shortcut.");
                dialog.SetShortcut(new ShortcutGesture(7, 0x7A, null));
                Click(back);
                await WaitAsync(() => heading.Text == L("OobeStartup"), "Onboarding back button did not return to startup step.");
                Click(dialog.PrimaryForTest);
                await WaitAsync(() => heading.Text == L("OobeShortcut"), "Onboarding did not return to shortcut step.");
                if (shortcutBox.Text != HotkeyService.Label(7, 0x7A) || !dialog.IsPrimaryButtonEnabled)
                    throw new InvalidOperationException("Onboarding lost the chosen shortcut candidate after stepping back.");

                var register = model.RegisterShortcut;
                try
                {
                    dialog.SetShortcut(new ShortcutGesture(0, 0, L("ShortcutInvalidKeys")));
                    if (dialog.IsPrimaryButtonEnabled || shortcutError.Text != L("ShortcutInvalidKeys"))
                        throw new InvalidOperationException("Invalid shortcut gesture did not disable onboarding Next.");
                    model.RegisterShortcut = (_, key) => key == 0x79;
                    dialog.SetShortcut(new ShortcutGesture(7, 0x78, null));
                    Click(dialog.PrimaryForTest);
                    await WaitAsync(() => !dialog.IsPrimaryButtonEnabled, "An unavailable shortcut advanced onboarding.");
                    if (shortcutError.Text != L("ShortcutUnavailable"))
                        throw new InvalidOperationException("Missing shortcut conflict warning.");
                    dialog.SetShortcut(new ShortcutGesture(7, 0x79, null));
                    Click(dialog.PrimaryForTest);
                    await WaitAsync(() => heading.Text == L("OobeReady"), "An available shortcut did not advance onboarding.");
                    if (((TextBlock)dialog.FindName("Description")).Text != L("OobeReadyHelp", HotkeyService.Label(7, 0x79))
                        || (await model.Store.LoadSettingsAsync()).HotkeyKey != 0x79)
                        throw new InvalidOperationException("Onboarding did not save and display the chosen shortcut.");
                }
                finally { model.RegisterShortcut = register; }
                continue;
            }
            Click(dialog.PrimaryForTest);
        }
        await running.WaitAsync(TimeSpan.FromSeconds(3));
        if (!(await model.Store.LoadSettingsAsync()).HasCompletedOobe) throw new InvalidOperationException("Onboarding completion was lost.");
        await model.UpdateSettingsAsync(settings => settings with { HasCompletedOobe = false });
        dialog = new OobeDialog(model) { XamlRoot = root.XamlRoot, RequestedTheme = ElementTheme.Dark };
        running = dialog.ShowAndCompleteAsync();
        await WaitAsync(() => ((TextBlock)dialog.FindName("Heading")).IsLoaded, "Could not reopen onboarding.");
        await CheckVisualsAsync(dialog);
        Click(dialog.SkipForTest);
        await running.WaitAsync(TimeSpan.FromSeconds(3));
        if (!(await model.Store.LoadSettingsAsync()).HasCompletedOobe) throw new InvalidOperationException("Skipping did not complete onboarding.");
        report.Add("PASS: four onboarding steps keep native Fluent corners, top-right skip, shortcut candidate preservation/validation, and persist finish or skip");
    }

    private static async Task CheckSettingsHeaderAsync(Grid root, MainViewModel model, List<string> report)
    {
        model.Navigate("settings");
        try
        {
            root.UpdateLayout();
            var settings = (SettingsView)root.FindName("SettingsContent");
            var scroll = (ScrollViewer)settings.FindName("SettingsScroll");
            var clipHost = (Grid)settings.FindName("SettingsClipHost");
            var items = (StackPanel)settings.FindName("SettingsItems");
            var glass = (Grid)settings.FindName("HeaderGlass");
            var host = (Border)settings.FindName("BlurHost");
            var language = (ComboBox)settings.FindName("LanguageBox");
            await WaitAsync(() => glass.ActualHeight > 0 && scroll.ScrollableHeight > 0 && host.ActualWidth > 0, "Settings did not lay out.");
            if (Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementChildVisual(host)
                is not Microsoft.UI.Composition.ContainerVisual { Children.Count: 3 } container
                || container.Children.OfType<Microsoft.UI.Composition.SpriteVisual>()
                    .Count(v => v.Brush is Microsoft.UI.Composition.CompositionEffectBrush) != 3)
                throw new InvalidOperationException("Missing settings progressive blur header bands.");
            if (Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(clipHost).Clip
                is not Microsoft.UI.Composition.InsetClip)
                throw new InvalidOperationException("Missing settings scroll clip.");
            if (Math.Abs(host.ActualWidth - items.ActualWidth) > 1)
                throw new InvalidOperationException($"Settings header blur width {host.ActualWidth} does not match content width {items.ActualWidth}.");

            double LanguageTop() => language.TransformToVisual(glass).TransformPoint(default).Y;
            var initial = LanguageTop();
            if (initial < glass.ActualHeight) throw new InvalidOperationException("Header covers initial settings.");
            scroll.ChangeView(null, initial - glass.ActualHeight / 2, null, true);
            await WaitAsync(() => LanguageTop() < glass.ActualHeight, "Settings did not scroll behind the header.");
            language.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
            await WaitAsync(() => LanguageTop() >= glass.ActualHeight - 1, "Header obscures the requested control.");
            scroll.ChangeView(null, 0, null, true);

            var aboutExpander = (Expander)settings.FindName("AboutExpander");
            var subtitleText = (TextBlock)settings.FindName("AboutSubtitleText");
            var copyVersion = (Button)settings.FindName("CopyVersionButton");
            var rateButton = (Button)settings.FindName("RateInStoreButton");
            if (!aboutExpander.IsExpanded || !subtitleText.Text.Contains(AppInfo.Version, StringComparison.Ordinal) || !copyVersion.IsEnabled)
                throw new InvalidOperationException($"Unexpected About expander state: expanded={aboutExpander.IsExpanded}, subtitle='{subtitleText.Text}', enabled={copyVersion.IsEnabled}.");
            var expectedRateVisibility = AppInfo.IsPackaged ? Visibility.Visible : Visibility.Collapsed;
            if (rateButton.Visibility != expectedRateVisibility)
                throw new InvalidOperationException($"Store rating row visibility {rateButton.Visibility} did not match packaging state.");
            var msixSummary = AppInfo.FormatDiagnosticSummary("27.0.0.0", System.Runtime.InteropServices.Architecture.X64, true, new Version(10, 0, 26300, 0));
            var portableSummary = AppInfo.FormatDiagnosticSummary("27.0.0.0", System.Runtime.InteropServices.Architecture.X64, false, new Version(10, 0, 19045, 0));
            if (msixSummary != "ClipFlow 27.0.0.0 (x64 / MSIX) · Windows 11 (10.0.26300)"
                || portableSummary != "ClipFlow 27.0.0.0 (x64 / Portable) · Windows 10 (10.0.19045)")
                throw new InvalidOperationException($"Unexpected diagnostic summaries: '{msixSummary}' / '{portableSummary}'.");
            if (AppInfo.PrivacyPolicyUri.AbsoluteUri != "https://github.com/OpticsValleyMC/ClipFlow/blob/main/PRIVACY.md")
                throw new InvalidOperationException($"Unexpected privacy policy URI: {AppInfo.PrivacyPolicyUri}");
            var licenses = AppInfo.GetLicenseFiles();
            if (licenses.Count < 2 || !licenses[0].IsOverview || licenses[1].FileName != "ClipFlow-MIT.txt"
                || !licenses.Any(doc => doc.FileName == "Win2D-LICENSE.txt" && doc.DisplayName.StartsWith("Win2D", StringComparison.Ordinal))
                || licenses.Any(doc => doc.DisplayName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
                    || doc.DisplayName.EndsWith(".md", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"Bundled license inventory mismatch ({licenses.Count} files).");
            report.Add("PASS: settings scroll cleanly behind the full-bleed progressive blur header, bring controls back below it, and render About metadata and links");
        }
        finally { model.Navigate("recent"); }
    }

    private static async Task CheckContinuousTextAsync(Grid root, MainViewModel model, List<string> report)
    {
        var now = DateTimeOffset.UtcNow;
        var text = "\r\n  \t\r\n    import json\r\n" + string.Concat(Enumerable.Repeat("    example 😀\r\n", 3000)) + "end 🚀";
        var record = new ClipboardRecord("text", ContentKind.Text, text, "", null, null, 0, 0, now, now, false);
        var row = new RecordViewModel(HistoryPreview.FromRecord(record), model);
        if (!row.CompactPreview.StartsWith("import json") || row.CompactPreview.Contains('\n')
            || !row.Preview.StartsWith("import json\r\n    example") || row.Record.Text is not null
            || new RecordViewModel(record with { Text = " \n\t" }, model).CompactPreview != L("WhitespaceText"))
            throw new InvalidOperationException("Leading whitespace obscured a bounded preview.");
        await CheckScrollToEndAsync(root, text);
        await CheckScrollToEndAsync(root, new string('文', ClipboardFormats.MaxTextLength - 6) + "end 🚀");
        report.Add("PASS: blank lines do not hide previews and a single selectable text field scrolls to the end at 2,000,000 characters");
    }

    private static async Task CheckScrollToEndAsync(Grid root, string text)
    {
        var detail = new TextDetailView(text) { Width = 600, Height = 380 };
        Grid.SetRowSpan(detail, 2);
        root.Children.Add(detail);
        try
        {
            var box = (TextBox)detail.FindName("FullText");
            root.UpdateLayout();
            await WaitAsync(() => box.IsLoaded && box.ActualHeight > 0, "Text field did not load.");
            var viewer = IntegrationScenario.FindDescendant<ScrollViewer>(box);
            await WaitAsync(() => viewer.ScrollableHeight > 0, "Text detail cannot scroll.");
            if (box.Text.ReplaceLineEndings() != text || viewer.VerticalOffset > 0)
                throw new InvalidOperationException("The single text field lost content or did not start at the top.");
            viewer.ChangeView(null, viewer.ScrollableHeight, null, true);
            await WaitAsync(() => Math.Abs(viewer.VerticalOffset - viewer.ScrollableHeight) < 1, "Text detail did not reach the end.");
            box.Select(box.Text.Length - 6, 6);
            if (box.SelectedText != "end 🚀") throw new InvalidOperationException("Cannot select the last line.");
        }
        finally { root.Children.Remove(detail); }
    }

    private static async Task CheckGridResizeAsync(Grid root, MainViewModel model, List<string> report)
    {
        var history = (HistoryView)root.FindName("HistoryContent");
        var grid = (GridView)history.FindName("HistoryGrid");
        var original = model.Layout;
        await model.ChangeLayoutAsync(HistoryLayout.Grid);
        var now = DateTimeOffset.UtcNow;
        grid.ItemsSource = Enumerable.Range(0, 2274).Select(i => new RecordViewModel(
            new ClipboardRecord(i.ToString(), ContentKind.Text, $"Grid item {i}", "", null, null, 0, 0, now, now, false), model)).ToArray();
        try
        {
            history.Width = 891;
            root.UpdateLayout();
            await WaitAsync(() => grid.ContainerFromIndex(5) is GridViewItem, "History tiles were not realized.");
            var panel = (ItemsWrapGrid)grid.ItemsPanelRoot;
            if (panel.ItemWidth * 3 < history.ActualWidth - 12)
                throw new InvalidOperationException($"First grid activation has incorrect tile width {panel.ItemWidth}.");
            var watch = new System.Diagnostics.Stopwatch();
            var changes = 0;
            var widths = Enumerable.Range(840, 80).Reverse().Concat(Enumerable.Range(840, 80))
                .Concat([620, 683, 684, 685, 891, 912, 1140, 1368, 915, 620]);
            foreach (var width in widths)
            {
                var before = panel.ItemWidth;
                watch.Start();
                history.Width = width;
                root.UpdateLayout();
                watch.Stop();
                if (before != panel.ItemWidth) changes++;
                var first = (GridViewItem)grid.ContainerFromIndex(0);
                var columns = Enumerable.Range(0, 8).TakeWhile(i => grid.ContainerFromIndex(i) is GridViewItem tile
                    && tile.TransformToVisual(first).TransformPoint(default).Y == 0).Count();
                if (columns * panel.ItemWidth < history.ActualWidth - 24 || columns * panel.ItemWidth > history.ActualWidth + 1)
                    throw new InvalidOperationException($"Missing column at {width}: {columns} x {panel.ItemWidth}, grid {grid.ActualWidth}, panel {panel.ActualWidth}, scale {root.XamlRoot.RasterizationScale}.");
            }
            if (changes >= 40) throw new InvalidOperationException("Small width changes repeatedly resized every tile.");
            report.Add($"PASS: grid resize, {widths.Count()} steps, {changes} tile width changes, {watch.ElapsedMilliseconds} ms");

            history.Width = 891;
            root.UpdateLayout();
            var frozenWidth = grid.ActualWidth;
            var frozenTile = panel.ItemWidth;
            var firstTile = grid.ContainerFromIndex(0);
            watch.Restart();
            history.BeginGridResize();
            watch.Stop();
            foreach (var width in widths)
            {
                watch.Start();
                history.Width = width;
                root.UpdateLayout();
                watch.Stop();
                if (grid.ActualWidth != frozenWidth || panel.ItemWidth != frozenTile || grid.ContainerFromIndex(0) != firstTile)
                    throw new InvalidOperationException("Interactive resize rearranged the virtualized grid.");
            }
            watch.Start();
            history.EndGridResize();
            root.UpdateLayout();
            watch.Stop();
            if (Math.Abs(grid.ActualWidth - 640) > 1 || Math.Abs(panel.ItemWidth - 308) > 1)
                throw new InvalidOperationException($"Grid did not reflow after release: {grid.ActualWidth}, {panel.ItemWidth}.");
            report.Add($"PASS: interactive resize kept the grid stable until release, {watch.ElapsedMilliseconds} ms");
        }
        finally
        {
            history.EndGridResize();
            history.ClearValue(FrameworkElement.WidthProperty);
            grid.ItemsSource = model.Records;
            await model.ChangeLayoutAsync(original);
        }
    }

    private static async Task WriteSolidPngAsync(string path, uint width, uint height)
    {
        var pixels = new byte[width * height * 4];
        for (var i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
        using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, Windows.Graphics.Imaging.BitmapAlphaMode.Straight, width, height, 96, 96, pixels);
        await encoder.FlushAsync();
        stream.Seek(0);
        var bytes = new byte[(int)stream.Size];
        await stream.AsStreamForRead().ReadExactlyAsync(bytes);
        await File.WriteAllBytesAsync(path, bytes);
    }

    private static async Task WaitAsync(Func<bool> ready, string error)
    {
        for (var i = 0; i < 60 && !ready(); i++) await Task.Delay(25);
        if (!ready()) throw new TimeoutException(error);
    }
}
