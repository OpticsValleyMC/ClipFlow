using ClipFlow.Core;
using ClipFlow.Services;
using ClipFlow.ViewModels;
using ClipFlow.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.Storage;

namespace ClipFlow.Diagnostics;

// Opt-in real WinUI/clipboard test. Uses a separately selected data directory and non-sensitive fixtures.
internal static class IntegrationScenario
{
    public static async Task RunAsync(MainViewModel vm, MainWindow window, FrameworkElement root, Action<string> navigate, Action<int,int> resize,
        Func<RecordViewModel, ContentDialog> createDetailDialog, Func<Task> checkBackdrop, Action activateWindow,
        Func<Func<string, Task>, Task> checkFeatures)
    {
        var report = new List<string>();
        var rootPath = vm.Store.RootPath;
        async Task CheckAsync(string name, Func<Task> action)
        {
            await action(); report.Add("PASS: " + name);
            await File.WriteAllLinesAsync(Path.Combine(rootPath, "integration-results.txt"), report);
        }
        void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
        async Task WaitAsync(Func<bool> condition)
        {
            for (var i = 0; i < 50; i++) { if (condition()) return; await Task.Delay(100); }
            throw new TimeoutException("剪贴板监听未在 5 秒内完成。");
        }
        async Task SetDataAsync(DataPackage data, bool allowed = true)
        {
            activateWindow();
            await Task.Delay(100);
            await ClipboardFixture.WriteAsync(data, allowed);
        }
        Task SetTextAsync(string text)
        {
            var data = new DataPackage(); data.SetText(text);
            return SetDataAsync(data);
        }
        try
        {
            Assert(vm.IsReady, "数据库初始化失败。");
            await CheckAsync("native Mica, themes, transparent layering, fallback and background restore", checkBackdrop);
            var history = (FrameworkElement)root.FindName("HistoryContent");
            var status = (InfoBar)history.FindName("RecordingStatus");
            var moreButton = (Button)history.FindName("HistoryMoreButton");
            var clearHistoryItem = (MenuFlyoutItem)((MenuFlyout)moreButton.Flyout).Items[0];
            var compactStatus = (TextBlock)root.FindName("CompactRecordingLabel");
            var compactStatusGroup = (FrameworkElement)root.FindName("CompactRecordingStatus");
            var recordingAction = (Button)root.FindName("RecordingAction");
            Assert(!vm.CanClearHistory && moreButton.IsEnabled && !clearHistoryItem.IsEnabled,
                $"空历史时应能打开更多菜单，但不能清空。(CanClear={vm.CanClearHistory}, Records={vm.Records.Count}, MoreEnabled={moreButton.IsEnabled}, ItemEnabled={clearHistoryItem.IsEnabled})");
            Assert(!status.IsOpen && compactStatusGroup.Visibility == Visibility.Visible && compactStatus.Text == LocalizedStrings.L("RecordingCompact"), "正常状态仍显示横幅。");
            Assert(((NavigationView)root.FindName("Navigation")).MenuItems.Count == 2, "独立图片页面未移除。");
            await CheckAsync("real text capture", async () =>
            {
                await SetTextAsync("ClipFlow 集成验收\n这是通过真实 Windows 剪贴板写入的文本。\n搜索、收藏与复制均可使用。");
                await WaitAsync(() => vm.Records.Count == 1);
                Assert(clearHistoryItem.IsEnabled, "有历史记录时仍不能清空。");
            });
            var first = vm.Records[0];
            await CheckAsync("history layouts share records, search and preferences", async () =>
            {
                var list = (ListView)history.FindName("HistoryList");
                var grid = (GridView)history.FindName("HistoryGrid");
                vm.Search = "集成验收";
                await WaitAsync(() => vm.AppliedSearch == "集成验收");
                await vm.ChangeLayoutAsync(HistoryLayout.List);
                Assert(list.ItemsSource == vm.Records && grid.ItemsSource is null && vm.Records.Single() == first,
                    "切换到列表时未保留搜索结果。");
                await vm.ChangeLayoutAsync(HistoryLayout.Grid);
                Assert(grid.ItemsSource == vm.Records && list.ItemsSource is null && vm.Search == "集成验收"
                    && (await vm.Store.LoadSettingsAsync()).Layout == HistoryLayout.Grid, "网格未使用同一批记录或未保存视图。");
                await vm.ChangeLayoutAsync(HistoryLayout.Cards);
                vm.Search = "";
            });
            var originalTime = first.Record.CopiedAt;
            await CheckAsync("repeat copy updates time without inserting", async () =>
            {
                await SetTextAsync((await vm.Store.FindAsync(first.Id))!.Text!);
                await WaitAsync(() => vm.Records[0].Record.CopiedAt > originalTime);
                Assert(vm.Records.Count == 1, "重复内容生成了新记录。");
            });
            await CheckAsync("long text capture, continuous scroll, full copy and restart", async () =>
            {
                var line = "长文本内容：ClipFlow 保留原文与换行。😀\r\n";
                var longText = "长文开头\r\n" + string.Concat(Enumerable.Repeat(line, 12_000)) + "长文末尾🚀";
                await SetTextAsync(longText);
                await WaitAsync(() => vm.Records.Count == 2);
                var item = vm.Records.Single(r => r.Preview.StartsWith("长文开头", StringComparison.Ordinal));
                Assert(item.Preview.Length <= 513 && item.Record.Text is null, "列表仍在布局或持有完整长文。");
                var fullItem = new RecordViewModel((await vm.Store.FindAsync(item.Id))!, vm);
                var dialog = createDetailDialog(fullItem);
                var operation = dialog.ShowAsync();
                try
                {
                    var detail = (TextDetailView)dialog.Content;
                    await WaitAsync(() => detail.IsLoaded && detail.ActualHeight > 0);
                    var textBox = (TextBox)detail.FindName("FullText");
                    Assert(textBox.Text.StartsWith("长文开头") && textBox.Text.EndsWith("长文末尾🚀"), "完整文本缺少开头或结尾。");
                    var scroller = FindDescendant<ScrollViewer>(textBox);
                    await WaitAsync(() => scroller.ScrollableHeight > 0);
                    scroller.ChangeView(null, scroller.ScrollableHeight, null, true);
                    await WaitAsync(() => Math.Abs(scroller.VerticalOffset - scroller.ScrollableHeight) < 1);
                    await RenderAsync(dialog, Path.Combine(rootPath, "long-text-detail.png"));
                    await vm.CopyAsync(item);
                    Assert(await ClipboardFixture.ReadTextAsync() == longText, "复制的长文被截断。");
                }
                finally { dialog.Hide(); await operation; }
                resize(760, 560); await WaitAsync(() => root.ActualWidth < 800);
                var narrowDialog = createDetailDialog(fullItem);
                var narrowOperation = narrowDialog.ShowAsync();
                try
                {
                    await WaitAsync(() => ((FrameworkElement)narrowDialog.Content).IsLoaded);
                    Assert(narrowDialog.ActualWidth <= root.ActualWidth && narrowDialog.ActualHeight <= root.ActualHeight, "窄窗口长文对话框超出窗口。");
                    await RenderAsync(narrowDialog, Path.Combine(rootPath, "long-text-narrow.png"));
                }
                finally { narrowDialog.Hide(); await narrowOperation; resize(1100, 760); }
                await WaitAsync(() => root.ActualWidth > 1000);
                using var second = new HistoryStore(rootPath); await second.InitializeAsync();
                Assert((await second.LoadAsync()).Single(r => r.Id == item.Id).Text == longText, "重启后的长文被截断。");
                await vm.DeleteAsync(item);
                // Bounded oversized input must not compromise subsequent events.
                await SetTextAsync(new string('x', 2_000_001)); await Task.Delay(600);
                Assert(vm.Records.Count == 1, "超出上限的文本未正确跳过。");
                const string afterOversized = "oversized recovery fixture";
                await SetTextAsync(afterOversized);
                await WaitAsync(() => vm.Records.Any(r => r.Preview == afterOversized));
                await vm.DeleteAsync(vm.Records.Single(r => r.Preview == afterOversized));
            });
            await CheckAsync("favorite, search and own copy", async () =>
            {
                await vm.FavoriteAsync(first);
                navigate("favorites"); Assert(vm.Records.Count == 1 && vm.Records[0].Record.IsFavorite, "收藏筛选失败。");
                Assert(moreButton.Visibility == Visibility.Collapsed, "收藏夹仍显示清空历史。");
                vm.Search = "不会匹配的关键词";
                await WaitAsync(() => vm.AppliedSearch == "不会匹配的关键词");
                Assert(vm.Records.Count == 0, "搜索空状态失败。");
                vm.Search = "集成验收";
                await WaitAsync(() => vm.AppliedSearch == "集成验收");
                Assert(vm.Records.Count == 1, "搜索失败。");
                await vm.CopyAsync(first);
                var ownCopyTime = (await vm.Store.FindAsync(first.Id))?.CopiedAt;
                Assert(ownCopyTime is not null, "内部复制后未在数据库中找到原记录。");
                await WaitAsync(() => !first.IsCopied);
                await WaitAsync(() => first.Record.CopiedAt == ownCopyTime);
                await Task.Delay(600);
                var afterOwnCopy = await vm.Store.LoadAsync();
                Assert(afterOwnCopy.Count == 1 && afterOwnCopy[0].CopiedAt == ownCopyTime && first.Record.CopiedAt == ownCopyTime,
                    "内部复制触发了二次采集或重复记录。");
                navigate("recent");
            });
            await CheckAsync("pause and privacy flags", async () =>
            {
                root.UpdateLayout();
                var pausePosition = recordingAction.TransformToVisual(root).TransformPoint(default);
                var labelPosition = compactStatus.TransformToVisual(root).TransformPoint(default);
                Assert(recordingAction.ActualWidth == 32 && recordingAction.ActualHeight == 32 &&
                    Math.Abs(pausePosition.Y + 16 - labelPosition.Y - compactStatus.ActualHeight / 2) <= 1,
                    "暂停按钮应为 32 DIP 方形并与状态文字垂直居中。");
                await vm.UpdateSettingsAsync(settings => settings with { RecordingEnabled = false });
                Assert(status.IsOpen && status.Severity == InfoBarSeverity.Error && compactStatusGroup.Visibility == Visibility.Collapsed,
                    "暂停后没有显示红色横幅。");
                ((InfoBar)root.FindName("Feedback")).IsOpen = false;
                await Task.Delay(100);
                root.UpdateLayout();
                var resumePosition = recordingAction.TransformToVisual(root).TransformPoint(default);
                Assert(recordingAction.ActualWidth == 32 && recordingAction.ActualHeight == 32 &&
                    Math.Abs(resumePosition.X - pausePosition.X) <= 1 && Math.Abs(resumePosition.Y - pausePosition.Y) <= 1,
                    "切换到继续按钮后尺寸或位置发生变化。");
                await RenderAsync(root, Path.Combine(rootPath, "recent-paused.png"));
                await SetTextAsync("此内容在暂停期间复制，不能保存。"); await Task.Delay(600);
                Assert((await vm.Store.LoadAsync()).Count == 1, "暂停未生效。");
                await vm.UpdateSettingsAsync(settings => settings with { RecordingEnabled = true });
                Assert(!status.IsOpen && compactStatusGroup.Visibility == Visibility.Visible, "继续记录状态未恢复。");
                var excluded = new DataPackage(); excluded.SetText("明确禁止历史保存的测试内容");
                await SetDataAsync(excluded, false); await Task.Delay(600);
                Assert((await vm.Store.LoadAsync()).Count == 1, "隐私标记未生效。");
            });
            await CheckAsync("real image capture and duplicate pixels", async () =>
            {
                using var stream = new InMemoryRandomAccessStream();
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
                var pixels = new byte[320 * 180 * 4];
                for (var y = 0; y < 180; y++) for (var x = 0; x < 320; x++)
                {
                    var offset = (y * 320 + x) * 4;
                    pixels[offset] = (byte)(160 + x / 4); pixels[offset + 1] = (byte)(90 + y / 2);
                    pixels[offset + 2] = (byte)(70 + x / 3); pixels[offset + 3] = 255;
                }
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, 320, 180, 96, 96, pixels);
                await encoder.FlushAsync(); stream.Seek(0);
                var data = new DataPackage(); data.SetBitmap(RandomAccessStreamReference.CreateFromStream(stream));
                await SetDataAsync(data); await WaitAsync(() => vm.Records.Count == 2);
                var image = vm.Records.Single(r => r.Record.Kind == ContentKind.Image);
                Assert(image.Record.Width == 320 && image.Record.Height == 180, "图片尺寸失败。");
                Assert(File.Exists(vm.Store.ResolveFile(image.Record.ThumbnailPath!)), "缩略图未保存。");
                await WaitAsync(() => image.Thumbnail is { PixelWidth: > 0 });
                var preview = image.Thumbnail!;
                Assert(Math.Abs((double)preview.PixelWidth / preview.PixelHeight - 320d / 180) < .01, "图片预览宽高比不正确。");
                var before = image.Record.CopiedAt;
                await SetDataAsync(data);
                await WaitAsync(() => image.Record.CopiedAt > before);
                Assert(vm.Records.Count == 2, "图片重复保存。");
                var dialog = createDetailDialog(image);
                var open = dialog.ShowAsync();
                try
                {
                    var detail = (ImageDetailView)dialog.Content;
                    await WaitAsync(() => detail.IsLoaded);
                    await detail.LoadTask;
                    var button = (Button)detail.FindName("OpenWindowButton");
                    var peer = new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(button);
                    ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)peer.GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)).Invoke();
                    await WaitAsync(() => window.ImageWindowForTest is not null);
                    var standalone = window.ImageWindowForTest!;
                    Assert(standalone.Title == Path.GetFileName(image.ImagePathLabel)
                        && standalone.AppWindow.ClientSize is { Width: 320, Height: 180 },
                        "独立图片窗口未使用文件名和图片像素尺寸。");
                }
                finally
                {
                    if (window.ImageWindowForTest is { } standalone) standalone.Close();
                    if ((dialog.Content as ImageDetailView)?.IsLoaded == true) dialog.Hide();
                    await open;
                    activateWindow();
                }
                before = image.Record.CopiedAt;
                data.SetText("https://example.test/source-image.png");
                await SetDataAsync(data);
                await WaitAsync(() => image.Record.CopiedAt > before);
                Assert(vm.Records.Count == 2, "同时提供来源网址的图片应只归到图片。");
                await vm.CopyAsync(image);
                vm.TypeFilter = 2;
                Assert(vm.Records.Count == 1 && vm.Records[0].Record.Kind == ContentKind.Image, "最近记录的图片筛选失败。");
                vm.TypeFilter = 0;
                Assert(vm.Records.Count == 2, "最近记录未同时包含文本和图片。");
            });
            await CheckAsync("file references round trip as a batch and reject missing paths", async () =>
            {
                var sourceDirectory = Path.Combine(rootPath, "file-fixtures");
                var folderPath = Path.Combine(sourceDirectory, "资料");
                Directory.CreateDirectory(folderPath);
                var filePath = Path.Combine(sourceDirectory, "计划.txt");
                var imagePath = Path.Combine(sourceDirectory, "capture.png");
                await File.WriteAllTextAsync(filePath, "file fixture");
                try
                {
                    var source = await StorageFile.GetFileFromPathAsync(filePath);
                    var folder = await StorageFolder.GetFolderFromPathAsync(folderPath);
                    var image = vm.Records.Single(r => r.Record.Kind == ContentKind.Image);
                    File.Copy(vm.Store.ResolveFile(image.Record.ImagePath!), imagePath);
                    var imageFile = await StorageFile.GetFileFromPathAsync(imagePath);
                    var imageOnly = new DataPackage();
                    imageOnly.SetStorageItems(new IStorageItem[] { imageFile });
                    var before = image.Record.CopiedAt;
                    await SetDataAsync(imageOnly);
                    await WaitAsync(() => image.Record.CopiedAt > before);
                    Assert(vm.Records.All(r => r.Record.Kind != ContentKind.Files), "单张图片被归到了文件。");
                    before = image.Record.CopiedAt;
                    var data = new DataPackage();
                    data.SetStorageItems(new IStorageItem[] { source, imageFile, folder });
                    await SetDataAsync(data);
                    await WaitAsync(() => vm.Records.Any(r => r.Record.Kind == ContentKind.Files));
                    await WaitAsync(() => image.Record.CopiedAt > before);
                    var item = vm.Records.Single(r => r.Record.Kind == ContentKind.Files);
                    Assert(item.Record.Formats?.Files is { Count: 2 } files && files[0] == new FileReference(filePath, false, 12)
                        && item.FilePreviews.First().Description.Contains("12 字节")
                        && files[1] == new FileReference(folderPath, true) && item.Record.ImagePath is null, "文件记录未只保留原路径。");
                    var details = createDetailDialog(item);
                    var display = details.ShowAsync();
                    try
                    {
                        var view = (FileDetailView)details.Content;
                        var rows = ((ListView)view.FindName("FileList")).Items.OfType<FileDetailRow>().ToArray();
                        await WaitAsync(() => rows[0].Metadata.Contains("字节"));
                        Assert(view.Width <= 408 && view.ActualHeight <= 290
                            && rows[0].Metadata.StartsWith("TXT") && rows[1].Metadata == "文件夹",
                            "文件详情没有使用紧凑布局或未显示文件格式、大小。");
                    }
                    finally { details.Hide(); await display; }
                    vm.TypeFilter = 3;
                    Assert(vm.Records.Single().Id == item.Id, "文件筛选失败。");
                    vm.TypeFilter = 0;
                    await vm.CopyAsync(item);
                    var items = await ClipboardFixture.ReadAsync(async view => await view.GetStorageItemsAsync());
                    Assert(items.Select(value => value.Path).SequenceEqual(new[] { filePath, folderPath }), "回贴未恢复整批文件和文件夹。");

                    File.Move(filePath, filePath + ".moved");
                    const string sentinel = "existing clipboard before missing file";
                    var sentinelData = new DataPackage();
                    sentinelData.SetText(sentinel);
                    await SetDataAsync(sentinelData, false);
                    var rejected = false;
                    try { await vm.CopyAsync(item); }
                    catch (InvalidDataException ex) { rejected = ex.Message.Contains("计划.txt"); }
                    Assert(rejected && await ClipboardFixture.ReadTextAsync() == sentinel, "路径失效时未报告文件名，或覆盖了已有剪贴板。");
                    await vm.DeleteAsync(item);
                    Assert(File.Exists(filePath + ".moved") && Directory.Exists(folderPath), "删除历史记录影响了源文件。");
                }
                finally
                {
                    if (File.Exists(imagePath)) File.Delete(imagePath);
                    if (File.Exists(filePath)) File.Delete(filePath);
                    if (File.Exists(filePath + ".moved")) File.Delete(filePath + ".moved");
                    Directory.Delete(folderPath);
                    Directory.Delete(sourceDirectory);
                }
            });
            await CheckAsync("plain and native web links share one record and copy as text", async () =>
            {
                const string url = "https://example.test/clipflow?case=1#section";
                vm.TypeFilter = 4;
                await SetTextAsync(url);
                await WaitAsync(() => vm.Records.Count == 1);
                var item = vm.Records.Single();
                var before = item.Record.CopiedAt;
                var native = new DataPackage();
                native.SetWebLink(new Uri(url));
                await SetDataAsync(native);
                await WaitAsync(() => item.Record.CopiedAt > before);
                Assert(vm.Records.Single().Id == item.Id && item.WebLink?.OriginalString == url, "网页链接未正确分类或去重。");
                await vm.CopyAsync(item);
                Assert(await ClipboardFixture.ReadTextAsync() == url, "回贴时未保留完整链接。");
                await vm.DeleteAsync(item);
                vm.TypeFilter = 0;
            });
            await CheckAsync("missing and corrupt thumbnail placeholders", async () =>
            {
                var record = vm.Records.Single(r => r.Record.Kind == ContentKind.Image).Record;
                var missing = new RecordViewModel(record with { ThumbnailPath = "images/missing-fixture.png" }, vm);
                var corruptPath = vm.Store.ResolveFile("images/corrupt-fixture.png");
                await File.WriteAllBytesAsync(corruptPath, new byte[] { 1, 2, 3 });
                var corrupt = new RecordViewModel(record with { ThumbnailPath = "images/corrupt-fixture.png" }, vm);
                // WinUI defers decoding until an Image uses the BitmapImage in the visual tree.
                var fixture = new RecordCard { DataContext = missing, Width = 300, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
                var panel = (Microsoft.UI.Xaml.Controls.Panel)root;
                panel.Children.Add(fixture);
                try
                {
                    await WaitAsync(() => missing.ImageFailureVisibility == Visibility.Visible);
                    fixture.DataContext = corrupt;
                    await WaitAsync(() => corrupt.ImageFailureVisibility == Visibility.Visible);
                    corrupt.Update(record);
                    await WaitAsync(() => corrupt.Thumbnail is { PixelWidth: > 0 });
                }
                finally { panel.Children.Remove(fixture); File.Delete(corruptPath); }
                await WaitAsync(() => corrupt.Thumbnail is null);
            });
            await CheckAsync("HD thumbnail, original image zoom and corrupt original recovery", async () =>
            {
                using var stream = new InMemoryRandomAccessStream();
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
                var pixels = new byte[1920 * 1080 * 4];
                for (var y = 0; y < 1080; y++) for (var x = 0; x < 1920; x++)
                {
                    var offset = (y * 1920 + x) * 4;
                    var stripe = (byte)((x / 2 + y / 2) % 2 == 0 ? 245 : 30);
                    pixels[offset] = stripe; pixels[offset + 1] = (byte)(y % 255); pixels[offset + 2] = (byte)(x % 255); pixels[offset + 3] = 255;
                }
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, 1920, 1080, 96, 96, pixels);
                await encoder.FlushAsync(); stream.Seek(0);
                var data = new DataPackage(); data.SetBitmap(RandomAccessStreamReference.CreateFromStream(stream));
                await SetDataAsync(data); await WaitAsync(() => vm.Records.Count == 3);
                var image = vm.Records.Single(r => r.Record.Width == 1920);
                await WaitAsync(() => image.Thumbnail is { PixelWidth: > 0 });
                var thumbnail = image.Thumbnail!;
                Assert(thumbnail.PixelWidth == ImageService.ThumbnailMaxEdge && thumbnail.PixelHeight == 576, "高清缩略图分辨率或比例错误。");
                var dialog = createDetailDialog(image);
                var operation = dialog.ShowAsync();
                try
                {
                    var detail = (ImageDetailView)dialog.Content;
                    await WaitAsync(() => detail.IsLoaded);
                    await detail.LoadTask;
                    var original = (Microsoft.UI.Xaml.Controls.Image)detail.FindName("OriginalImage");
                    var bitmap = original.Source as BitmapImage;
                    Assert(bitmap?.PixelWidth == 1920 && bitmap.PixelHeight == 1080, "详情未加载原始像素。");
                    await RenderAsync(dialog, Path.Combine(rootPath, "image-detail-fit.png"));
                    detail.SetViewForTest(2, 150, 150);
                    await WaitAsync(() => detail.Origin.X < 0 && detail.Origin.Y < 0);
                    await RenderAsync(dialog, Path.Combine(rootPath, "image-detail-zoomed.png"));
                }
                finally { dialog.Hide(); await operation; }
                var corruptPath = vm.Store.ResolveFile("images/corrupt-original.png");
                await File.WriteAllBytesAsync(corruptPath, [1, 2, 3]);
                var corrupt = new RecordViewModel(image.Record with { ImagePath = "images/corrupt-original.png" }, vm);
                var brokenDialog = createDetailDialog(corrupt);
                var brokenOperation = brokenDialog.ShowAsync();
                try
                {
                    var detail = (ImageDetailView)brokenDialog.Content;
                    await WaitAsync(() => detail.IsLoaded); await detail.LoadTask;
                    Assert(((FrameworkElement)detail.FindName("Failure")).Visibility == Visibility.Visible, "损坏原图未显示占位。");
                }
                finally { brokenDialog.Hide(); await brokenOperation; File.Delete(corruptPath); }
                await vm.DeleteAsync(image);
            });
            await CheckAsync("image aspect-fit, centered portrait, zoom buttons and narrow preview", async () =>
            {
                foreach (var (width, height) in new[] { (1632, 1131), (240, 1280), (1280, 240), (20, 4000) })
                {
                    using var stream = new InMemoryRandomAccessStream();
                    var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
                    var pixels = new byte[width * height * 4];
                    for (var i = 0; i < pixels.Length; i += 4)
                    {
                        pixels[i] = 100; pixels[i + 1] = (byte)((i / 4 / width) % 255);
                        pixels[i + 2] = (byte)((i / 4 % width) % 255); pixels[i + 3] = 255;
                    }
                    encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, (uint)width, (uint)height, 96, 96, pixels);
                    await encoder.FlushAsync(); stream.Seek(0);
                    var count = vm.Records.Count;
                    var data = new DataPackage(); data.SetBitmap(RandomAccessStreamReference.CreateFromStream(stream));
                    await SetDataAsync(data); await WaitAsync(() => vm.Records.Count == count + 1);
                    var image = vm.Records.Single(record => record.Record.Width == width && record.Record.Height == height);
                    foreach (var narrow in new[] { false, true })
                    {
                        resize(narrow ? 760 : 1100, narrow ? 560 : 760);
                        await WaitAsync(() => narrow ? root.ActualWidth < 800 : root.ActualWidth > 1000);
                        var dialog = createDetailDialog(image); var operation = dialog.ShowAsync();
                        try
                        {
                            var detail = (ImageDetailView)dialog.Content;
                            await WaitAsync(() => detail.IsLoaded); await detail.LoadTask; await Task.Delay(100);
                            var surface = (Canvas)detail.FindName("PreviewSurface");
                            var original = (Microsoft.UI.Xaml.Controls.Image)detail.FindName("OriginalImage");
                            Assert(original.ActualWidth <= surface.ActualWidth && original.ActualHeight <= surface.ActualHeight, "适应窗口裁切了图片。");
                            Assert(Math.Abs(2 * detail.Origin.X + original.ActualWidth - surface.ActualWidth) < 2
                                && Math.Abs(2 * detail.Origin.Y + original.ActualHeight - surface.ActualHeight) < 2, "原图未居中。");
                            Assert(((TextBlock)detail.FindName("PixelLabel")).Text == LocalizedStrings.L("ImagePixelSize", width, height)
                                && Grid.GetRow((FrameworkElement)detail.FindName("PreviewToolbar")) == 2, "预览未显示尺寸或底部工具栏。");
                            var minus = (Button)detail.FindName("ZoomOutButton"); var plus = (Button)detail.FindName("ZoomInButton");
                            Assert((string)minus.Content == "−" && (string)plus.Content == "+" && minus.Width == plus.Width, "缩放符号或尺寸不统一。");
                            var before = detail.ZoomScale;
                            var peer = new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(plus);
                            ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)peer.GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)).Invoke();
                            await WaitAsync(() => detail.ZoomScale > before);
                            peer = new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(minus);
                            ((Microsoft.UI.Xaml.Automation.Provider.IInvokeProvider)peer.GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Invoke)).Invoke();
                            await WaitAsync(() => Math.Abs(detail.ZoomScale - before) < .01);
                            if (width == 1632 || width == 240)
                                await RenderAsync(dialog, Path.Combine(rootPath, $"image-aspect-{width}{(narrow ? "-narrow" : "")}.png"));
                        }
                        finally { dialog.Hide(); await operation; }
                    }
                    await vm.DeleteAsync(image);
                }
                resize(1100, 760); await Task.Delay(200);
            });
            await CheckAsync("occupied clipboard retries and subsequent events recover", async () =>
            {
                await LockClipboardAsync("temporary clipboard lock fixture", 270);
                await WaitAsync(() => vm.Records.Count == 3);
                await vm.DeleteAsync(vm.Records.Single(r => r.Preview == "temporary clipboard lock fixture"));
                await LockClipboardAsync("persistent clipboard lock fixture", 1000);
                await Task.Delay(600);
                Assert(vm.Records.Count == 2, "持续占用应在有限重试后跳过。");
                await SetTextAsync("after clipboard lock fixture");
                await WaitAsync(() => vm.Records.Count == 3);
                await vm.DeleteAsync(vm.Records.Single(r => r.Preview == "after clipboard lock fixture"));
            });
            await SetTextAsync("一个更轻松的复制空间。\nClipFlow 使用 WinUI 3 原生控件，将文字与图片保存在本机。");
            await WaitAsync(() => vm.Records.Count == 3);
            await CheckAsync("startup state policy, adjustable backdrop, favorite pin/order and restart persistence", () => checkFeatures(SetTextAsync));
            await CheckAsync("light, dark, system themes and layout renders", async () =>
            {
                ((InfoBar)root.FindName("Feedback")).IsOpen = false;
                foreach (var mode in new[] { ThemeMode.Light, ThemeMode.Dark, ThemeMode.System })
                {
                    await vm.UpdateSettingsAsync(settings => settings with { Theme = mode });
                    await Task.Delay(250);
                    if (mode == ThemeMode.Light) Assert(root.ActualTheme == ElementTheme.Light, "浅色主题未生效。");
                    else if (mode == ThemeMode.Dark) Assert(root.ActualTheme == ElementTheme.Dark, "深色主题未生效。");
                    await RenderAsync(root, Path.Combine(rootPath, $"recent-{mode}.png"));
                }
                navigate("settings"); await Task.Delay(250);
                await RenderAsync(root, Path.Combine(rootPath, "settings.png"));
                resize(760, 560);
                await WaitAsync(() => root.ActualWidth < 800 && !((NavigationView)root.FindName("Navigation")).IsPaneOpen);
                await RenderAsync(root, Path.Combine(rootPath, "settings-narrow.png"));
                navigate("recent"); await Task.Delay(250);
                await RenderAsync(root, Path.Combine(rootPath, "recent-narrow.png"));
                await vm.UpdateSettingsAsync(settings => settings with { RecordingEnabled = false });
                await Task.Delay(250);
                await RenderAsync(root, Path.Combine(rootPath, "recent-paused-narrow.png"));
                await vm.UpdateSettingsAsync(settings => settings with { RecordingEnabled = true });
                resize(1100,760);
                await WaitAsync(() => ((NavigationView)root.FindName("Navigation")).IsPaneOpen
                    && ((FrameworkElement)root.FindName("PaneFooterText")).Visibility == Visibility.Visible);
            });
            await CheckAsync("image deletion removes both files", async () =>
            {
                var image = vm.Records.Single(r => r.Record.Kind == ContentKind.Image);
                var original = vm.Store.ResolveFile(image.Record.ImagePath!); var thumbnail = vm.Store.ResolveFile(image.Record.ThumbnailPath!);
                await vm.DeleteAsync(image);
                Assert(!File.Exists(original) && !File.Exists(thumbnail), "删除图片未清理文件。");
            });
            await CheckAsync("restart storage", async () =>
            {
                using var second = new HistoryStore(rootPath); await second.InitializeAsync();
                var items = await second.LoadAsync();
                Assert(items.Count == 2 && items.Any(i => i.IsFavorite), "重启后记录或收藏丢失。");
            });
            await CheckAsync("clear cancel and confirm", async () =>
            {
                vm.ConfirmClear = _ => Task.FromResult(false); vm.ClearHistoryCommand.Execute(null); await Task.Delay(150);
                Assert((await vm.Store.LoadAsync()).Count == 2, "取消清空仍删除数据。");
                vm.ConfirmClear = _ => Task.FromResult(true); vm.ClearDataCommand.Execute(null);
                await WaitAsync(() => vm.Records.Count == 0);
                Assert(await vm.Store.LoadSettingsAsync() == new AppSettings(), "清空全部未重置设置。");
                Assert(moreButton.IsEnabled && !clearHistoryItem.IsEnabled, "清空后应能打开更多菜单，但不能再次清空。");
                ((InfoBar)root.FindName("Feedback")).IsOpen = false;
                await Task.Delay(100);
                await RenderAsync(root, Path.Combine(rootPath, "recent-empty.png"));
                var emptyText = (TextBlock)history.FindName("EmptyDescriptionText");
                Assert(emptyText.ActualHeight <= 30 && emptyText.ActualWidth > 0 && !emptyText.IsTextTrimmed,
                    "正常窗口下空状态说明未完整显示在单行。");
            });
            await SetTextAsync("重启后保留的收藏记录");
            await WaitAsync(() => vm.Records.Count == 1);
            await vm.FavoriteAsync(vm.Records[0]);
            await vm.UpdateSettingsAsync(_ => new AppSettings(ThemeMode.Dark, false, 50));
            report.Add("SUCCESS");
        }
        catch (Exception ex) { report.Add("FAIL: " + ex); }
        finally { await File.WriteAllLinesAsync(Path.Combine(rootPath, "integration-results.txt"), report); }
    }
    public static async Task CheckRestartAsync(MainViewModel vm, FrameworkElement root, Action<string> navigate)
    {
        var report = new List<string>();
        try
        {
            if (!vm.IsReady || vm.Records.Count != 1 || vm.Records[0].Preview != "重启后保留的收藏记录" || !vm.Records[0].Record.IsFavorite)
                throw new InvalidOperationException("应用重启后记录或收藏未恢复。");
            if (vm.Settings != new AppSettings(ThemeMode.Dark, false, 50)) throw new InvalidOperationException("应用重启后设置未恢复。");
            navigate("favorites");
            if (vm.Records.Count != 1 || root.ActualTheme != ElementTheme.Dark) throw new InvalidOperationException("应用重启后收藏页或主题错误。");
            await Task.Delay(250);
            await RenderAsync(root, Path.Combine(vm.Store.RootPath, "restart.png"));
            report.Add("PASS: application process restart restores history, favorites, theme, pause and retention");
            report.Add("SUCCESS");
        }
        catch (Exception ex) { report.Add("FAIL: " + ex); }
        await File.WriteAllLinesAsync(Path.Combine(vm.Store.RootPath, "restart-results.txt"), report);
    }
    internal static async Task RenderAsync(FrameworkElement root, string path)
    {
        // RenderTargetBitmap omits the compositor's Mica surface. Render the real theme fallback behind XAML.
        var fallback = root.FindName("RenderBackdrop") as FrameworkElement;
        if (fallback is not null) fallback.Visibility = Visibility.Visible;
        var target = new RenderTargetBitmap();
        try { await target.RenderAsync(root); }
        finally { if (fallback is not null) fallback.Visibility = Visibility.Collapsed; }
        var buffer = await target.GetPixelsAsync();
        var pixels = new byte[(int)buffer.Length];
        using (var reader = DataReader.FromBuffer(buffer)) reader.ReadBytes(pixels);
        using var file = File.Open(path, FileMode.Create, FileAccess.ReadWrite);
        using var stream = file.AsRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)target.PixelWidth, (uint)target.PixelHeight, 96, 96, pixels);
        await encoder.FlushAsync();
    }
    internal static T FindDescendant<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(parent, index);
            if (child is T found) return found;
            try { return FindDescendant<T>(child); } catch (InvalidOperationException) { }
        }
        throw new InvalidOperationException($"找不到 {typeof(T).Name}。");
    }
    private static async Task LockClipboardAsync(string text, int milliseconds)
    {
        var helper = Environment.GetEnvironmentVariable("CLIPFLOW_LOCK_HELPER") ?? throw new InvalidOperationException("请通过 scripts/Test.ps1 -Integration 设置独立剪贴板占用测试程序。");
        var info = new System.Diagnostics.ProcessStartInfo(helper) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        info.ArgumentList.Add("--hold-clipboard"); info.ArgumentList.Add(text); info.ArgumentList.Add(milliseconds.ToString());
        using var process = System.Diagnostics.Process.Start(info) ?? throw new IOException("无法启动剪贴板测试程序。");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var errors = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            if (process.ExitCode != 0) throw new IOException("独立剪贴板占用测试程序失败：" + await errors);
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(); }
                catch (InvalidOperationException) when (process.HasExited) { }
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await process.WaitForExitAsync(cleanup.Token);
            }
        }
    }
}
