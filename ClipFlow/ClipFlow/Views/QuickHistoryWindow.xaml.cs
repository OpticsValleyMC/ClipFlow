using static ClipFlow.Core.LocalizedStrings;
using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using ClipFlow.Core;
using ClipFlow.ViewModels;
using ClipFlow.Services;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.System;

namespace ClipFlow.Views;

public sealed partial class QuickHistoryWindow : Window
{
    private readonly MainViewModel _owner;
    private PasteTarget? _pasteTarget;
    private readonly ObservableCollection<RecordViewModel> _records = [];
    private readonly HashSet<string> _displayedIds = [];
    private readonly TaskCompletionSource _initialLoad = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource? _queryCancellation;
    private HistoryCursor? _nextPage;
    private bool _loadingPage;
    private bool _open, _ready, _copying, _changing, _shutdown;
    private int _generation;
    private long _latestChangeRevision;
    private readonly ListWheelScroll _wheelScroll;
    internal bool IsShowing => _open;
    internal bool IsOpen => _open && _ready;
    internal IntPtr NativeHandle => WinRT.Interop.WindowNative.GetWindowHandle(this);
    internal QuickHistoryWindow(MainViewModel owner)
    {
        InitializeComponent(); _owner = owner;
        UiLanguage.BindLanguage(Root);
        _owner.HistoryChanged += ApplyHistoryChange;
        Root.Loaded += (_, _) => _initialLoad.TrySetResult();
        RecordsList.ItemsSource = _records;
        _wheelScroll = new ListWheelScroll(RecordsList, distancePerNotch: 88);
        _wheelScroll.ViewChanged += ListViewChanged;
        AppWindow.SetPresenter(OverlappedPresenter.CreateForContextMenu());
        try { AppWindow.IsShownInSwitchers = false; } catch (NotImplementedException) { }
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(true, true); presenter.IsAlwaysOnTop = true;
        }
        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            ExtendsContentIntoTitleBar = true;
            AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Collapsed;
            SetTitleBar(DragRegion);
        }
        else
        {
            if (AppWindow.Presenter is OverlappedPresenter fallback) fallback.SetBorderAndTitleBar(false, false);
            DragRegion.PointerPressed += (_, args) =>
            {
                if (args.GetCurrentPoint(DragRegion).Properties.IsLeftButtonPressed)
                { ReleaseCapture(); SendMessage(NativeHandle, 0xA1, new UIntPtr(2), IntPtr.Zero); args.Handled = true; }
            };
        }
        if (DesktopAcrylicController.IsSupported())
        {
            SystemBackdrop = new DesktopAcrylicBackdrop();
            Root.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        }
        Activated += (_, args) => { if (_open && !_copying && args.WindowActivationState == WindowActivationState.Deactivated) Dismiss(); };
        AppWindow.Closing += (_, args) => { if (!_shutdown) { args.Cancel = true; Dismiss(); } };
        // TextBox consumes Escape to undo text edits. Closing the floating
        // history must also work while its search field owns keyboard focus.
        Root.PreviewKeyDown += (_, args) =>
        {
            if (_open && args.Key == VirtualKey.Escape) { args.Handled = true; Dismiss(); }
        };
        Root.KeyDown += async (_, args) =>
        {
            if (args.Key == VirtualKey.Escape) { args.Handled = true; Dismiss(); }
            else if (args.Key == VirtualKey.Down && SearchBox.FocusState != FocusState.Unfocused && RecordsList.Items.Count > 0)
            { args.Handled = true; RecordsList.SelectedIndex = 0; RecordsList.Focus(FocusState.Keyboard); }
            else if (args.Key == VirtualKey.Enter && CanPasteFromKeyboard())
            {
                args.Handled = true;
                if (RecordsList.SelectedItem is RecordViewModel selected) await CopyAsync(selected);
                else if (RecordsList.Items.FirstOrDefault() is RecordViewModel first) await CopyAsync(first);
            }
        };
    }
    internal async Task ShowAsync(PasteTarget pasteTarget)
    {
        var generation = ++_generation;
        _pasteTarget = pasteTarget;
        Root.RequestedTheme = _owner.Settings.Theme switch { ThemeMode.Light => ElementTheme.Light, ThemeMode.Dark => ElementTheme.Dark, _ => ElementTheme.Default };
        ToolTipService.SetToolTip(DragRegion, L("DragPanelShortcutFormat", _owner.ShortcutLabel));
        SearchBox.Text = ""; FavoritesOnly.IsChecked = false;
        GetCursorPos(out var cursor);
        var work = DisplayArea.GetFromPoint(new PointInt32(cursor.X, cursor.Y), DisplayAreaFallback.Nearest).WorkArea;
        var monitor = MonitorFromPoint(cursor, 2); // MONITOR_DEFAULTTONEAREST
        var scale = GetScaleFactorForMonitor(monitor, out var percent) == 0 ? percent / 100d : 1d;
        AppWindow.MoveAndResize(PickerBounds(work, cursor.X, cursor.Y, scale));
        _open = true;
        try
        {
            var page = ResetQueryAsync(debounce: false);
            AppWindow.Show(); Activate(); SetForegroundWindow(NativeHandle);
            // The same content is reused after hiding. Loaded may not fire on a later show.
            if (Root.IsLoaded) _initialLoad.TrySetResult();
            await _initialLoad.Task.WaitAsync(TimeSpan.FromSeconds(2));
            if (!IsCurrent(generation)) return;
            // Refine custom scaling only once the visible HWND belongs to the target monitor.
            if (MonitorFromWindow(NativeHandle, 2) == monitor && GetDpiForWindow(NativeHandle) is > 0 and var dpi
                && Math.Abs(scale - dpi / 96d) > .001)
                AppWindow.MoveAndResize(PickerBounds(work, cursor.X, cursor.Y, dpi / 96d));
            if (!SearchBox.Focus(FocusState.Programmatic))
                Root.DispatcherQueue.TryEnqueue(() => { if (IsCurrent(generation)) SearchBox.Focus(FocusState.Programmatic); });
            _ready = true;
            await page;
        }
        catch when (!IsCurrent(generation)) { }
        catch { Dismiss(); throw; }
    }

    private bool IsCurrent(int generation) => _open && generation == _generation;

    internal static RectInt32 PickerBounds(RectInt32 work, int x, int y, double scale)
    {
        scale = Math.Max(1d, scale);
        var width = Math.Min(work.Width, (int)Math.Round(360 * scale));
        var height = Math.Min(work.Height, (int)Math.Round(400 * scale));
        return new RectInt32(Math.Clamp(x, work.X, work.X + work.Width - width),
            Math.Clamp(y, work.Y, work.Y + work.Height - height), width, height);
    }

    private Task ResetQueryAsync(bool debounce)
    {
        if (!_open) return Task.CompletedTask;
        CancelQuery();
        _queryCancellation = new CancellationTokenSource();
        _nextPage = null;
        _records.Clear();
        _displayedIds.Clear();
        _wheelScroll.ScrollToTop();
        EmptyText.Visibility = Visibility.Collapsed;
        SetStatus("LoadingHistory");
        return LoadPageAsync(after: null, _queryCancellation.Token, debounce);
    }

    private void CancelQuery()
    {
        _queryCancellation?.Cancel();
        _queryCancellation?.Dispose();
        _queryCancellation = null;
    }

    private async Task LoadPageAsync(HistoryCursor? after, CancellationToken token, bool debounce = false)
    {
        _loadingPage = true;
        var query = SearchBox.Text;
        var favorites = FavoritesOnly.IsChecked == true;
        try
        {
            if (debounce) await Task.Delay(150, token);
            var page = await _owner.LoadQuickPageAsync(query, favorites, after, token);
            while (!token.IsCancellationRequested && page.Revision < _latestChangeRevision)
                page = await _owner.LoadQuickPageAsync(query, favorites, after, token);
            if (token.IsCancellationRequested) return;
            foreach (var item in page.Items)
                if (_displayedIds.Add(item.Metadata.Id)) _records.Add(new RecordViewModel(item, _owner, query));
            _nextPage = page.Next;
            UpdateEmptyState();
            if (after is null) SetStatus("PastePanelHint");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch { if (!token.IsCancellationRequested) SetStatus("HistoryLoadFailed"); }
        finally { if (!token.IsCancellationRequested) _loadingPage = false; }
    }

    private void UpdateEmptyState()
    {
        UiLanguage.Bind(EmptyLabel, TextBlock.TextProperty, SearchBox.Text.Length > 0 ? "NoMatches" : FavoritesOnly.IsChecked == true ? "NoFavorites" : "NoClipboardItems");
        EmptyText.Visibility = _records.Count == 0 && _nextPage is null ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void ListViewChanged(ScrollViewer viewer)
    {
        if (viewer.ScrollableHeight - viewer.VerticalOffset <= viewer.ViewportHeight) await LoadNextPageAsync();
    }
    private Task LoadNextPageAsync() =>
        _open && !_loadingPage && !_copying && !_changing && _nextPage is { } after && _queryCancellation is { } query
            ? LoadPageAsync(after, query.Token)
            : Task.CompletedTask;
    private async Task CopyAsync(RecordViewModel record)
    {
        if (_copying || _changing || !_records.Contains(record) || _pasteTarget is not { } target) return;
        _copying = true;
        var generation = _generation;
        ClipboardCopyResult copy = default;
        try
        {
            copy = await _owner.CopyForPasteAsync(record.Id, () => IsCurrent(generation));
            if (!copy.Copied || !IsCurrent(generation)) return;
            if (copy.ClipboardChanged || copy.SequenceNumber is not { } sequence)
            {
                SetStatus("AutoPasteClipboardChanged");
                return;
            }
            var outcome = await target.PasteAsync(NativeHandle, () => IsCurrent(generation), sequence);
            if (!IsCurrent(generation)) return;
            if (outcome == PasteOutcome.Pasted) Dismiss();
            else if (outcome == PasteOutcome.ClipboardChanged)
            {
                if (GetForegroundWindow() == NativeHandle || target.IsForeground)
                {
                    SetStatus("AutoPasteClipboardChanged");
                    Activate(); SetForegroundWindow(NativeHandle);
                }
                else Dismiss();
            }
            else if (GetForegroundWindow() == NativeHandle || target.IsForeground)
            {
                SetStatus("AutoPasteFailed");
                Activate(); SetForegroundWindow(NativeHandle);
            }
            else Dismiss();
        }
        catch (InvalidDataException ex) when (!copy.Copied)
        {
            if (IsCurrent(generation)) StatusText.Text = ex.Message;
        }
        catch { if (IsCurrent(generation)) SetStatus(copy.Copied ? "AutoPasteFailed" : "CopyFailed"); }
        finally
        {
            _copying = false;
            if (copy.Copied) _ = _owner.RecordPasteCopyAsync(record.Id);
        }
    }
    private bool CanPasteFromKeyboard()
    {
        var element = FocusManager.GetFocusedElement(Root.XamlRoot) as DependencyObject;
        while (element is not null)
        {
            if (element is Button) return false; // Buttons handle their own Enter action.
            if (element is TextBox) return ReferenceEquals(element, SearchBox);
            if (element is ListViewItem or ListView) return true;
            element = VisualTreeHelper.GetParent(element);
        }
        return false;
    }
    private async Task ChangeRecordAsync(RecordViewModel item, bool delete)
    {
        if (_copying || _changing || !_records.Contains(item)) return;
        _changing = true;
        var generation = _generation;
        try
        {
            var change = delete ? await _owner.DeleteAsync(item) : await _owner.FavoriteAsync(item);
            if (!IsCurrent(generation)) return;
            if (change.Updated is { } updated) SetStatus(updated.IsFavorite ? "Favorited" : "Unfavorited");
            else if (change.RemovedIds.Count > 0) SetStatus(change.CleanupPending ? "CleanupDeferred" : (delete ? "Deleted" : "Unfavorited"));
            else SetStatus("ActionFailed");
        }
        catch { if (IsCurrent(generation)) SetStatus("ActionFailed"); }
        finally { _changing = false; }
        if (IsCurrent(generation) && _records.Count < HistoryPage.Size) await LoadNextPageAsync();
    }

    private void ApplyHistoryChange(HistoryChange change)
    {
        _latestChangeRevision = change.Revision;
        if (!_open) return;
        if (change.Cleared)
        {
            _ = ResetQueryAsync(debounce: false);
            return;
        }
        if (_loadingPage && _records.Count == 0) return;

        foreach (var id in change.RemovedIds) RemoveRecord(id);
        if (change.Updated is { } updated) UpdateRecord(updated, change.Preview);
        UpdateEmptyState();
    }

    private void RemoveRecord(string id)
    {
        if (!_displayedIds.Remove(id)) return;
        if (_records.FirstOrDefault(record => record.Id == id) is { } item) _records.Remove(item);
    }

    private void UpdateRecord(ClipboardRecord record, HistoryPreview? preview)
    {
        var query = SearchBox.Text;
        var current = _records.FirstOrDefault(item => item.Id == record.Id);
        var match = 0;
        if (query.Length > 0)
        {
            if (record.Text is not null)
                match = record.Text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
            else if (current is null)
            {
                _ = ResetQueryAsync(debounce: false);
                return;
            }
        }
        if (match < 0 || (FavoritesOnly.IsChecked == true && !record.IsFavorite))
        {
            RemoveRecord(record.Id);
            return;
        }

        if (current is null && _nextPage is { } next
            && (record.CopiedAt < next.CopiedAt || (record.CopiedAt == next.CopiedAt && StringComparer.Ordinal.Compare(record.Id, next.Id) < 0)))
            return;

        var index = _records.Where(item => item != current).TakeWhile(item => ClipboardRecord.CompareRecent(item.Record, record) < 0).Count();
        if (current is null)
        {
            var entry = record.Text is not null ? HistoryPreview.FromRecord(record, match)
                : preview is not null ? preview with { Metadata = preview.Metadata with { Formats = null } }
                : HistoryPreview.FromRecord(record, match);
            _records.Insert(index, new RecordViewModel(entry, _owner, query));
            _displayedIds.Add(record.Id);
        }
        else
        {
            var from = _records.IndexOf(current);
            current.Update(record with { Text = null, Formats = null });
            if (from != index) _records.Move(from, index);
        }
    }
    private void SetStatus(string key) => UiLanguage.Bind(StatusText, TextBlock.TextProperty, key);

    internal void RefreshLanguage()
    {
        ToolTipService.SetToolTip(DragRegion, L("DragPanelShortcutFormat", _owner.ShortcutLabel));
        foreach (var item in RecordsList.Items.OfType<RecordViewModel>()) item.RefreshLanguage();
    }
    private static RecordViewModel? Item(object sender) => (sender as FrameworkElement)?.Tag as RecordViewModel;
    private async void Favorite_Click(object sender, RoutedEventArgs args) { if (Item(sender) is { } item) await ChangeRecordAsync(item, false); }
    private async void Delete_Click(object sender, RoutedEventArgs args) { if (Item(sender) is { } item) await ChangeRecordAsync(item, true); }
    private async void Paste_Click(object sender, RoutedEventArgs args) { if (Item(sender) is { } item) await CopyAsync(item); }
    private void ClipboardTab_Click(object sender, RoutedEventArgs args) => FavoritesOnly.IsChecked = false;
    private async void Search_Changed(object sender, TextChangedEventArgs args) => await ResetQueryAsync(debounce: true);
    private async void Favorites_Changed(object sender, RoutedEventArgs args)
    {
        if (AllIndicator is not null) AllIndicator.Visibility = FavoritesOnly.IsChecked == true ? Visibility.Collapsed : Visibility.Visible;
        if (FavoriteIndicator is not null) FavoriteIndicator.Visibility = FavoritesOnly.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        await ResetQueryAsync(debounce: false);
    }
    private void Close_Click(object sender, RoutedEventArgs args) => Dismiss();
    internal void Dismiss()
    {
        if (!_open) return;
        _open = false;
        _ready = false;
        _generation++;
        _pasteTarget = null;
        CancelQuery();
        AppWindow.Hide();
        _records.Clear();
        _displayedIds.Clear();
    }
    internal void Shutdown()
    {
        _shutdown = true;
        _owner.HistoryChanged -= ApplyHistoryChange;
        Dismiss();
        Close();
    }
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [DllImport("user32")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32")] private static extern IntPtr MonitorFromPoint(Point point, uint flags);
    [DllImport("user32")] private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
    [DllImport("shcore")] private static extern int GetScaleFactorForMonitor(IntPtr monitor, out int percent);
    [DllImport("user32")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32")] private static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] private static extern bool ReleaseCapture();
    [DllImport("user32")] private static extern IntPtr SendMessage(IntPtr window, uint message, UIntPtr wParam, IntPtr lParam);
}
