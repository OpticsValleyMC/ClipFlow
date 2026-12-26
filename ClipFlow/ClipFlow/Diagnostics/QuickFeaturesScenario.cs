using System.Runtime.InteropServices;
using ClipFlow.Core;
using ClipFlow.Services;
using ClipFlow.ViewModels;
using ClipFlow.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Windows.ApplicationModel.DataTransfer;

namespace ClipFlow.Diagnostics;

internal static class QuickFeaturesScenario
{
    internal static async Task RunAsync(MainViewModel vm, MainWindow main, FrameworkElement root, Func<QuickHistoryWindow?> popup, Action<string> navigate)
    {
        var report = new List<string>();
        void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); report.Add("PASS: " + message); }
        var input = new TextBox { Text = "before [replace] after", AcceptsReturn = true };
        var other = new Window { Content = input };
        var otherHandle = WinRT.Interop.WindowNative.GetWindowHandle(other);
        using var competitor = new HotkeyService(otherHandle, () => { });
        try
        {
            Check(vm.Settings.HotkeyModifiers == 1 && vm.Settings.HotkeyKey == 0x56, "old settings default to Alt + V");
            var text = "ClipFlow alpha NEEDLE needle 😀 fixture";
            await vm.Store.SaveAsync(new CapturedContent(ContentKind.Text, text, ContentIdentity.TextHash(text)), 500);
            var longText = new string('文', 3000) + "NEEDLE needle tail";
            await vm.Store.SaveAsync(new CapturedContent(ContentKind.Text, longText, ContentIdentity.TextHash(longText)), 500);
            var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aP3sAAAAASUVORK5CYII=");
            var image = await vm.Store.SaveAsync(new CapturedContent(ContentKind.Image, null, ContentIdentity.ImageHash(png, 1, 1), Width: 1, Height: 1, ImagePng: png, ThumbnailPng: png), 500);
            var textRecord = (await vm.Store.LoadAsync()).Single(record => record.Text == text);
            await vm.Store.SetFavoriteAsync(textRecord.Id, true);
            await vm.UpdateSettingsAsync(settings => settings);
            navigate("recent"); vm.Search = "needle";
            await Task.Delay(300); root.UpdateLayout();
            var item = vm.Records.Single(record => record.Id == textRecord.Id);
            Check(vm.Records.Count == 2 && vm.Records.All(record => record.Preview.Contains("NEEDLE")), "search previews include matches beyond the first 512 characters");
            var cards = Find<RecordCard>(root).Where(card => card.DataContext is RecordViewModel record && vm.Records.Contains(record)).ToList();
            Check(cards.Count >= 2 && cards.All(card => ((TextBlock)card.FindName("PreviewText")).TextHighlighters.Single().Ranges.Count == 2), "all case-insensitive keyword occurrences are highlighted");
            await vm.CopyAsync(item);
            Check(item.IsCopied && item.CopyGlyph == "\uE73E" && await ClipboardFixture.ReadTextAsync() == text, "successful clipboard write shows a temporary check mark");
            await Task.Delay(350); root.UpdateLayout();
            await IntegrationScenario.RenderAsync(root, Path.Combine(vm.Store.RootPath, "copy-search.png"));
            await WaitAsync(() => !item.IsCopied);
            Check(item.CopyGlyph == "\uE8C8", "copy feedback automatically restores the copy icon");
            var imageItem = new RecordViewModel(image, vm);
            await vm.CopyAsync(imageItem);
            Check(imageItem.IsCopied && await ClipboardFixture.ReadAsync(view => Task.FromResult(view.Contains(StandardDataFormats.Bitmap))),
                "image copy uses the same successful feedback");
            using (var writer = new ClipboardService(main.DispatcherQueue, (_, _, _) => Task.CompletedTask))
            {
                var result = await writer.CopyAsync(image, vm.Store);
                Check(result.Copied && !result.ClipboardChanged && result.SequenceNumber == ClipboardPrivacy.GetClipboardSequenceNumber(),
                    "image copy retains its exact ownership marker after Flush");
                var replacement = new DataPackage();
                replacement.SetText("replacement");
                await ClipboardFixture.WriteAsync(replacement, allowed: false);
                var outcome = await PasteTarget.PasteCoreAsync(() => true, result.SequenceNumber!.Value,
                    ClipboardPrivacy.GetClipboardSequenceNumber, () => false, () => true, () => true,
                    () => PasteTarget.FocusStatus.Ready, () => throw new InvalidOperationException("Unexpected paste"));
                Check(outcome == PasteOutcome.ClipboardChanged, "a real clipboard replacement cancels auto-paste");
            }
            var missingRecord = await vm.Store.SaveAsync(new CapturedContent(ContentKind.Image, null,
                ContentIdentity.ImageHash(png, 2, 1), Width: 2, Height: 1, ImagePng: png, ThumbnailPng: png), 500);
            File.Delete(vm.Store.ResolveFile(missingRecord.ImagePath!));
            var missing = new RecordViewModel(missingRecord, vm);
            var failed = false;
            try { await vm.CopyAsync(missing); }
            catch (InvalidDataException ex) when (ex.Message == LocalizedStrings.L("ImageUnavailable") && ex.InnerException is not null) { failed = true; }
            Check(failed && !missing.IsCopied, "copying a saved record whose image file is missing leaves success feedback off");
            await vm.DeleteAsync(missing);
            vm.Search = ""; await Task.Delay(100);
            var clearedCards = Find<RecordCard>(root).ToList();
            Check(clearedCards.Count > 0 && clearedCards.All(card => ((TextBlock)card.FindName("PreviewText")).TextHighlighters.Count == 0), "clearing the search removes highlights from recycled cards");
            await vm.ChangeShortcutAsync(7, 0x79); // Ctrl + Alt + Shift + F10, never take the user's Alt+V.
            using var settingsReader = new HistoryStore(vm.Store.RootPath);
            var saved = await settingsReader.InitializeAndLoadAsync();
            Check(saved.HotkeyModifiers == 7 && saved.HotkeyKey == 0x79, "custom shortcut survives storage reload");
            Check(competitor.Register(7, 0x78), "isolated conflicting shortcut registered");
            var rejected = false;
            try { await vm.ChangeShortcutAsync(7, 0x78); } catch (InvalidOperationException) { rejected = true; }
            Check(rejected && vm.Settings.HotkeyKey == 0x79, "conflicts preserve the previous shortcut and preference");
            rejected = false;
            try { await vm.ChangeShortcutAsync(2, 0x56); } catch (InvalidOperationException) { rejected = true; }
            Check(rejected && vm.Settings.HotkeyKey == 0x79, "custom shortcuts cannot intercept the standard Ctrl+V paste gesture");
            navigate("settings"); await Task.Delay(100);
            await IntegrationScenario.RenderAsync(root, Path.Combine(vm.Store.RootPath, "shortcut-settings.png"));
            if (GetForegroundWindow() != WinRT.Interop.WindowNative.GetWindowHandle(main) && GetForegroundWindow() != otherHandle)
            {
                using var panel = new TrayOverlapPanel(true);
                await panel.ActivateFixtureAsync();
            }
            other.Activate(); SetForegroundWindow(otherHandle);
            await WaitAsync(() => GetForegroundWindow() == otherHandle);
            SendMessage(WinRT.Interop.WindowNative.GetWindowHandle(main), 0x10, UIntPtr.Zero, IntPtr.Zero);
            await WaitAsync(() => !IsWindowVisible(WinRT.Interop.WindowNative.GetWindowHandle(main)));
            other.Activate(); SetForegroundWindow(otherHandle);
            await WaitAsync(() => GetForegroundWindow() == otherHandle);
            await Task.Delay(150);
            await NativeWindowCapture.SaveAsync(otherHandle, Path.Combine(vm.Store.RootPath, "paste-target.png"));
            input.Focus(FocusState.Programmatic); input.SelectionStart = 7; input.SelectionLength = 9;
            await NativeKeyboard.ChordAsync(otherHandle, 0x11, 0x12, 0x10, 0x79);
            await WaitAsync(() => popup()?.IsOpen == true);
            var quick = popup()!;
            var quickRoot = (FrameworkElement)quick.Content;
            var search = (TextBox)quickRoot.FindName("SearchBox");
            var list = (ListView)quickRoot.FindName("RecordsList");
            await WaitAsync(() => list.Items.Count == 3);
            Check(!IsWindowVisible(WinRT.Interop.WindowNative.GetWindowHandle(main)), "real global shortcut opens the floating history while main window stays hidden");
            await Task.Delay(300);
            var beforeDrag = quick.AppWindow.Position;
            await NativePointer.DragAsync(quick.NativeHandle, (FrameworkElement)quickRoot.FindName("DragRegion"), beforeDrag.X > 100 ? -70 : 70, beforeDrag.Y > 100 ? -40 : 40);
            Check(Math.Abs(quick.AppWindow.Position.X - beforeDrag.X) >= 40 && quick.IsOpen, "native mouse drag moves floating history without dismissing it");
            var favorites = (ToggleButton)quickRoot.FindName("FavoritesOnly");
            favorites.IsChecked = true;
            await WaitAsync(() => list.Items.Count == 1);
            Check(list.Items.Count == 1, "floating favorites filter includes only saved favorites");
            favorites.IsChecked = false;
            await WaitAsync(() => list.Items.Count == 3);
            search.Focus(FocusState.Programmatic);
            // Seed a committed query, so Enter tests picker selection rather
            // than committing a candidate from the user's active IME.
            search.Text = "alpha";
            await WaitAsync(() => list.Items.Count == 1);
            Check(list.Items.Count == 1 && vm.Search == "", $"floating search filters independently of the main window (rows={list.Items.Count}, floating={search.Text}, main={vm.Search})");
            await NativeWindowCapture.SaveAsync(quick.NativeHandle, Path.Combine(vm.Store.RootPath, "quick-history.png"));
            search.Focus(FocusState.Programmatic);
            await NativeKeyboard.PressAsync(0x28, quick.NativeHandle); await NativeKeyboard.PressAsync(0x0D, quick.NativeHandle);
            await WaitAsync(() => !quick.IsOpen);
            await WaitAsync(() => input.Text == "before " + text + " after");
            Check(await ClipboardFixture.ReadTextAsync() == text, "Enter pastes into the original input selection and dismisses the picker");
            other.Activate(); await Task.Delay(100);
            await NativeKeyboard.ChordAsync(otherHandle, 0x11, 0x12, 0x10, 0x79);
            await WaitAsync(() => popup()?.IsOpen == true);
            var second = popup()!;
            Check(ReferenceEquals(quick, second), "the floating window is reused when reopened");
            var secondRoot = (FrameworkElement)second.Content;
            var secondList = (ListView)secondRoot.FindName("RecordsList");
            await WaitAsync(() => secondList.Items.Count == 3); await Task.Delay(300);
            var favorite = Find<Button>(secondRoot).First(button => button.Tag is RecordViewModel record && record.Id == textRecord.Id && button.Name != "PasteItem");
            var unchanged = input.Text;
            await NativePointer.ClickAsync(second.NativeHandle, favorite);
            await WaitAsync(() => secondList.Items.Cast<RecordViewModel>().Single(record => record.Id == textRecord.Id).Record.IsFavorite == false);
            Check(second.IsOpen && input.Text == unchanged && !(await vm.Store.LoadAsync()).Single(record => record.Id == textRecord.Id).IsFavorite, "favorite action persists and never triggers paste");
            var menuButton = Find<Button>(secondRoot).First(button => button.Flyout is MenuFlyout && button.DataContext is RecordViewModel record && record.Id == image.Id);
            menuButton.Flyout.ShowAt(menuButton); await Task.Delay(150);
            var delete = ((MenuFlyout)menuButton.Flyout).Items.OfType<MenuFlyoutItem>().Single(menu => menu.Text == "删除");
            ((IInvokeProvider)FrameworkElementAutomationPeer.CreatePeerForElement(delete).GetPattern(PatternInterface.Invoke)).Invoke();
            await WaitAsync(() => secondList.Items.Count == 2);
            Check(second.IsOpen && input.Text == unchanged && !(await vm.Store.LoadAsync()).Any(record => record.Id == image.Id), "per-record delete removes storage without pasting or closing the picker");
            ((TextBox)secondRoot.FindName("SearchBox")).Text = "alpha"; await Task.Delay(300);
            var pasteButton = Find<Button>(secondRoot).First(button => button.Name == "PasteItem" && button.Tag is RecordViewModel record && record.Id == textRecord.Id);
            input.SelectionStart = input.Text.Length; input.SelectionLength = 0;
            await NativePointer.ClickAsync(second.NativeHandle, pasteButton);
            await WaitAsync(() => !second.IsOpen && input.Text == unchanged + text);
            Check(true, "real item click restores the original caret and automatically pastes text");
            other.Activate(); input.Focus(FocusState.Programmatic); await Task.Delay(100);
            await NativeKeyboard.ChordAsync(otherHandle, 0x11, 0x12, 0x10, 0x79);
            await WaitAsync(() => popup()?.IsOpen == true);
            await NativeKeyboard.PressAsync(0x1B, popup()!.NativeHandle);
            await WaitAsync(() => popup()?.IsOpen == false);
            Check(true, "Escape closes the floating history and it can reopen");
            for (var i = 0; i < 10; i++)
            {
                var scrolling = "ClipFlow scrolling fixture " + i;
                await vm.Store.SaveAsync(new CapturedContent(ContentKind.Text, scrolling, ContentIdentity.TextHash(scrolling)), 500);
            }
            other.Activate(); await Task.Delay(100);
            await NativeKeyboard.ChordAsync(otherHandle, 0x11, 0x12, 0x10, 0x79);
            await WaitAsync(() => popup()?.IsOpen == true);
            var scrollingPicker = popup()!;
            var scrollingRoot = (FrameworkElement)scrollingPicker.Content;
            var scrollingList = (ListView)scrollingRoot.FindName("RecordsList");
            await WaitAsync(() => scrollingList.Items.Count > 10); await Task.Delay(250);
            var viewer = Find<ScrollViewer>(scrollingList).First();
            var scrollbar = Find<ScrollBar>(scrollingList).First(bar => bar.Orientation == Orientation.Vertical);
            var container = (ListViewItem)scrollingList.ContainerFromIndex(0);
            var card = (FrameworkElement)container.ContentTemplateRoot;
            var cardRight = card.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(card.ActualWidth, 0)).X;
            var barLeft = scrollbar.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point()).X;
            Check(barLeft >= cardRight - .5, $"scrollbar stays outside cards (card={cardRight:F1}, bar={barLeft:F1})");
            await NativePointer.WheelAsync(scrollingPicker.NativeHandle, scrollingList, -120);
            var wheelOffset = viewer.VerticalOffset;
            Check(wheelOffset >= 70, $"wheel responds immediately without a long easing tail (offset={wheelOffset:F1})");
            await Task.Delay(200);
            Check(Math.Abs(viewer.VerticalOffset - wheelOffset) < .5, "wheel stops promptly without trailing drift");
            await NativePointer.WheelAsync(scrollingPicker.NativeHandle, scrollingList, 120);
            await WaitAsync(() => viewer.VerticalOffset < 1);
            if (NativeWindowCapture.Enabled)
            {
                var body = Find<Button>(scrollingRoot).First(button => button.Name == "PasteItem");
                await NativePointer.HoverAsync(scrollingPicker.NativeHandle, body, () =>
                    NativeWindowCapture.SaveAsync(scrollingPicker.NativeHandle, Path.Combine(vm.Store.RootPath, "picker-body-hover.png")));
                var more = Find<Button>(scrollingRoot).First(button => button.Flyout is MenuFlyout);
                await NativePointer.HoverAsync(scrollingPicker.NativeHandle, more, () =>
                    NativeWindowCapture.SaveAsync(scrollingPicker.NativeHandle, Path.Combine(vm.Store.RootPath, "picker-more-hover.png")));
                var star = Find<Button>(scrollingRoot).First(button => button.Tag is RecordViewModel && button.Name != "PasteItem");
                await NativePointer.HoverAsync(scrollingPicker.NativeHandle, star, () =>
                    NativeWindowCapture.SaveAsync(scrollingPicker.NativeHandle, Path.Combine(vm.Store.RootPath, "picker-favorite-hover.png")));
            }
            other.Activate(); await WaitAsync(() => popup()?.IsOpen == false);
            Check(true, "switching to another window dismisses floating history");
            report.Add("SUCCESS");
        }
        catch (Exception ex) { report.Add("FAIL: " + ex); }
        finally { competitor.Dispose(); other.Close(); popup()?.Dismiss(); }
        await File.WriteAllLinesAsync(Path.Combine(vm.Store.RootPath, "quick-results.txt"), report);
    }

    internal static async Task RunPagingAsync(MainViewModel vm)
    {
        var report = new List<string>();
        void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); report.Add("PASS: " + message); }
        QuickHistoryWindow? quick = null;
        try
        {
            await CheckCaptureEditsAsync(vm, Check);
            await vm.UpdateSettingsAsync(settings => settings with { RecordingEnabled = false });
            var older = new string('文', 3000) + " needle past the preview";
            var olderRecord = await vm.Store.SaveAsync(new CapturedContent(ContentKind.Text, older, ContentIdentity.TextHash(older)), 500);
            for (var i = 0; i < 83; i++)
            {
                var text = "ClipFlow recent fixture " + i;
                await vm.Store.SaveAsync(new CapturedContent(ContentKind.Text, text, ContentIdentity.TextHash(text)), 500);
            }
            quick = new QuickHistoryWindow(vm);
            await quick.ShowAsync(PasteTarget.Capture());
            var root = (FrameworkElement)quick.Content;
            var list = (ListView)root.FindName("RecordsList");
            Check(quick.IsOpen && list.Items.Count == HistoryPage.Size && list.Items.Cast<RecordViewModel>().All(item => item.Record.Text is null),
                "first open shows only a page of lightweight previews");
            await vm.UpdateSettingsAsync(settings => settings);
            var previewItem = (RecordViewModel)list.Items[0];
            var mainItem = vm.Records.Single(item => item.Id == previewItem.Id);
            await vm.FavoriteAsync(previewItem);
            Check(previewItem.Record.IsFavorite && mainItem.Record.IsFavorite && ReferenceEquals(mainItem, vm.Records[0]),
                "favorite changes update the existing records in both windows");
            vm.Navigate("favorites");
            await vm.PinAsync(mainItem);
            await vm.FavoriteAsync(previewItem);
            Check(vm.Records.Count == 0 && !previewItem.Record.IsFavorite && !previewItem.Record.IsPinned,
                "unfavoriting clears the same committed pin in the main list and popup");
            vm.Navigate("recent");
            await WaitAsync(() => Find<ScrollViewer>(list).Any(viewer => viewer.ScrollableHeight > 0));
            var scroll = Find<ScrollViewer>(list).First();
            scroll.ChangeView(null, scroll.ScrollableHeight, null, true);
            await WaitAsync(() => list.Items.Count == 2 * HistoryPage.Size);
            Check(list.Items.Cast<RecordViewModel>().Select(item => item.Id).Distinct().Count() == list.Items.Count,
                "scrolling appends a page without replacing or duplicating the first page");
            var handle = quick.NativeHandle;
            quick.Dismiss();
            await quick.ShowAsync(PasteTarget.Capture());
            Check(quick.IsOpen && quick.NativeHandle == handle && list.Items.Count == HistoryPage.Size,
                "reopening the same window immediately restores the first page");
            var search = (TextBox)root.FindName("SearchBox");
            search.Text = "recent";
            search.Text = "needle";
            await WaitAsync(() => list.Items.Count == 1 && list.Items[0] is RecordViewModel item && item.Preview.Contains("needle past the preview"));
            Check(((RecordViewModel)list.Items[0]).SearchQuery == "needle", "the latest query searches full text beyond the loaded pages");
            var olderItem = vm.Records.Single(item => item.Id == olderRecord.Id);
            var actions = new List<System.Collections.Specialized.NotifyCollectionChangedAction>();
            vm.Records.CollectionChanged += TrackChange;
            void TrackChange(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs args) => actions.Add(args.Action);
            try
            {
                await vm.RecordPasteCopyAsync(olderItem.Id);
                Check(ReferenceEquals(vm.Records[0], olderItem)
                    && actions.SequenceEqual([System.Collections.Specialized.NotifyCollectionChangedAction.Move]),
                    "updating copy recency moves one existing card without resetting the list");
                actions.Clear();
                await vm.DeleteAsync(olderItem);
                Check(list.Items.Count == 0 && actions.SequenceEqual([System.Collections.Specialized.NotifyCollectionChangedAction.Remove]),
                    "a committed delete removes just the affected record from both windows");
            }
            finally { vm.Records.CollectionChanged -= TrackChange; }
            quick.Dismiss();
            await vm.Store.ClearAsync(false);
            await quick.ShowAsync(PasteTarget.Capture());
            Check(quick.IsOpen && IsWindowVisible(handle) && list.Items.Count == 0, "reopening after a clear discards cached previews");
            report.Add("SUCCESS");
        }
        catch (Exception ex) { report.Add("FAIL: " + ex); }
        finally { quick?.Shutdown(); }
        await File.WriteAllLinesAsync(Path.Combine(vm.Store.RootPath, "quick-results.txt"), report);
    }

    private static async Task CheckCaptureEditsAsync(MainViewModel vm, Action<bool, string> check)
    {
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aP3sAAAAASUVORK5CYII=");
        var content = new CapturedContent(ContentKind.Image, null, ContentIdentity.ImageHash([1, 2, 3, 255], 1, 1), Width: 1, Height: 1);
        var encodingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeEncoding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var encodes = 0;
        var capture = new ClipboardCapture(content, async token =>
        {
            Interlocked.Increment(ref encodes);
            encodingStarted.TrySetResult();
            await resumeEncoding.Task.WaitAsync(token);
            return content with { ImagePng = png, ThumbnailPng = png };
        });
        var startingGeneration = vm.CaptureGeneration;
        var pending = vm.SaveCaptureForTestAsync(capture);
        try
        {
            await encodingStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await vm.UpdateSettingsAsync(settings => settings with { Theme = ThemeMode.Light, Backdrop = BackdropLevel.Solid, FavoriteSort = HistorySortMode.Content });
            check(vm.CaptureGeneration == startingGeneration, "changing appearance and sort leaves an in-flight capture valid");
        }
        finally { resumeEncoding.TrySetResult(); }
        await pending;
        var image = vm.Records.Single();
        await vm.SaveCaptureForTestAsync(capture);
        check(encodes == 1 && ReferenceEquals(vm.Records.Single(), image), "a duplicate capture reuses the saved screenshot before encoding");
        File.Delete(vm.Store.ResolveFile(image.Record.ThumbnailPath!));
        await vm.SaveCaptureForTestAsync(capture);
        check(encodes == 2 && File.Exists(vm.Store.ResolveFile(image.Record.ThumbnailPath!))
            && ReferenceEquals(vm.Records.Single(), image), "a missing thumbnail triggers encoding and repairs the same history entry");
        await vm.DeleteAsync(image);
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        for (var i = 0; i < 60; i++) { if (condition()) return; await Task.Delay(50); }
        throw new TimeoutException("新增快捷功能验收超时");
    }

    private static IEnumerable<T> Find<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T item) yield return item;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Find<T>(VisualTreeHelper.GetChild(root, i))) yield return child;
    }
    private static async Task<AppSettings> InitializeAndLoadAsync(this HistoryStore store) { await store.InitializeAsync(); return await store.LoadSettingsAsync(); }
    [DllImport("user32")] private static extern IntPtr SendMessage(IntPtr window, uint message, UIntPtr wParam, IntPtr lParam);
    [DllImport("user32")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32")] private static extern IntPtr GetForegroundWindow();
}
