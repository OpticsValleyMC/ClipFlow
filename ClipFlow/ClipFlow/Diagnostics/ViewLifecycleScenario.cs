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
            if (((Image)detail.FindName("OriginalImage")).Source is not Microsoft.UI.Xaml.Media.Imaging.BitmapImage { PixelWidth: 1 }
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

            // Switch to Grid layout (TileTemplate) with real mixed image records.
            list.ItemsSource = null;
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
            grid.ItemsSource = null;
            await WaitAsync(() => mixed.All(item => item.Thumbnail is null), "Clearing HistoryGrid retained thumbnail references.");
            report.Add("PASS: virtualized HistoryList and HistoryGrid TileTemplate scroll mixed wide images and release thumbnails cleanly");
        }
        finally
        {
            host.Children.Remove(view);
        }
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
