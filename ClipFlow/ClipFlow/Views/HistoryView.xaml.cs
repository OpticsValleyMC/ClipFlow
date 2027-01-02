using ClipFlow.Core;
using ClipFlow.ViewModels;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System.Collections.Specialized;
using System.ComponentModel;

namespace ClipFlow.Views;

public sealed partial class HistoryView : UserControl
{
    private const double TileWidthStep = 4;
    private const double MinimumTileWidth = 228; // Date, four favorite actions and spacing.
    private MainViewModel? _owner;
    private readonly ListWheelScroll _listWheel;
    private readonly ListWheelScroll _gridWheel;
    private readonly DispatcherQueueTimer _midnight;
    private HistoryLayout? _layout;
    private Grid? _hoveredRow;

    public HistoryView()
    {
        InitializeComponent();
        _listWheel = new ListWheelScroll(HistoryList, distancePerNotch: 48);
        _gridWheel = new ListWheelScroll(HistoryGrid, distancePerNotch: 48);
        _midnight = DispatcherQueue.CreateTimer();
        _midnight.IsRepeating = false;
        _midnight.Tick += (_, _) => RefreshShortDates();
        Loaded += (_, _) => RefreshShortDates();
        Unloaded += (_, _) => _midnight.Stop();
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => ApplyLayout());
        DataContextChanged += (_, _) =>
        {
            var next = DataContext as MainViewModel;
            if (ReferenceEquals(_owner, next)) return;

            if (_owner is not null)
            {
                _owner.Records.CollectionChanged -= RecordsChanged;
                _owner.PropertyChanged -= OwnerChanged;
            }

            _owner = next;
            ClearHistoryItem.DataContext = _owner;
            _layout = null;
            if (_owner is not null)
            {
                _owner.Records.CollectionChanged += RecordsChanged;
                _owner.PropertyChanged += OwnerChanged;
            }
            ApplyLayout();
        };
    }

    private void OwnerChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(MainViewModel.Layout)) ApplyLayout();
        else if (args.PropertyName is nameof(MainViewModel.AppliedSearch) or nameof(MainViewModel.IsFavoritesPage))
        {
            var control = _layout == HistoryLayout.Grid ? (ListViewBase)HistoryGrid : HistoryList;
            if (control.ItemsPanelRoot is not { } panel) return;
            foreach (var child in panel.Children)
            {
                if (child is not ContentControl { Content: RecordViewModel record }) continue;
                if (args.PropertyName == nameof(MainViewModel.AppliedSearch)) record.RefreshSearch();
                else record.RefreshPins();
            }
        }
    }

    internal void RefreshShortDates()
    {
        _midnight.Stop();
        if (!IsLoaded || _layout is not (HistoryLayout.Grid or HistoryLayout.List)) return;
        var control = _layout == HistoryLayout.Grid ? (ListViewBase)HistoryGrid : HistoryList;
        if (control.ItemsPanelRoot is { } panel)
            foreach (var child in panel.Children)
                if (child is ContentControl { Content: RecordViewModel item }) item.RefreshDate();

        var now = DateTime.Now;
        var delay = now.Date.AddDays(1) - now + TimeSpan.FromSeconds(1);
        if (delay < TimeSpan.FromSeconds(1)) delay = TimeSpan.FromSeconds(1);
        _midnight.Interval = delay;
        _midnight.Start();
    }

    private void ApplyLayout()
    {
        if (Visibility == Visibility.Collapsed)
        {
            _midnight.Stop();
            HistoryList.ItemsSource = HistoryGrid.ItemsSource = null;
            _layout = null;
            return;
        }
        var layout = _owner?.Layout ?? HistoryLayout.Cards;
        CardsButton.IsChecked = layout == HistoryLayout.Cards;
        ListButton.IsChecked = layout == HistoryLayout.List;
        GridButton.IsChecked = layout == HistoryLayout.Grid;
        if (_layout == layout) return;
        _layout = layout;

        var grid = layout == HistoryLayout.Grid;
        // Only one virtualizing control consumes the history at a time.
        HistoryList.Visibility = grid ? Visibility.Collapsed : Visibility.Visible;
        HistoryGrid.Visibility = grid ? Visibility.Visible : Visibility.Collapsed;
        if (grid)
        {
            HistoryList.ItemsSource = null;
            HistoryGrid.ItemsSource = _owner?.Records;
        }
        else
        {
            HistoryGrid.ItemsSource = null;
            HistoryList.ItemTemplate = (DataTemplate)Resources[layout == HistoryLayout.List ? "CompactTemplate" : "CardTemplate"];
            HistoryList.ItemsSource = _owner?.Records;
        }
        RefreshShortDates();
    }

    private void CompactRow_Entered(object sender, PointerRoutedEventArgs args)
    {
        if (args.Pointer.PointerDeviceType == PointerDeviceType.Touch) return;
        var next = (Grid)sender;
        if (_hoveredRow is { } previous && !ReferenceEquals(previous, next))
        {
            _hoveredRow = null;
            UpdateCompactRow(previous);
        }
        _hoveredRow = next;
        ShowCompactActions(next, true);
    }

    private void CompactRow_Exited(object sender, PointerRoutedEventArgs args)
    {
        if (ReferenceEquals(sender, _hoveredRow)) _hoveredRow = null;
        UpdateCompactRow((Grid)sender);
    }

    private void CompactRow_DataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (ReferenceEquals(sender, _hoveredRow)) _hoveredRow = null;
        UpdateCompactRow((Grid)sender);
    }

    private void CompactRow_Unloaded(object sender, RoutedEventArgs args)
    {
        // The template namescope may already be gone. Refresh recycled rows on Loaded.
        if (ReferenceEquals(sender, _hoveredRow)) _hoveredRow = null;
    }

    private void CompactRow_FocusChanged(object sender, RoutedEventArgs args) => UpdateCompactRow((Grid)sender);

    private void UpdateCompactRow(Grid row)
    {
        if (row == _hoveredRow) return;
        var focused = row.XamlRoot is { } root ? FocusManager.GetFocusedElement(root) as Control : null;
        DependencyObject? element = focused?.FocusState is FocusState.Keyboard or FocusState.Programmatic ? focused : null;
        while (element is not null && element != row) element = VisualTreeHelper.GetParent(element);
        ShowCompactActions(row, element == row);
    }

    private void CompactStatus_Tapped(object sender, TappedRoutedEventArgs args)
    {
        if (args.PointerDeviceType == PointerDeviceType.Touch && args.OriginalSource == sender
            && ((Grid)sender).FindName("CompactDetail") is Button detail)
            detail.Focus(FocusState.Programmatic);
    }

    internal static void ShowCompactActions(Grid row, bool show)
    {
        // Both layers stay measured so the text never shifts when the actions appear.
        if (row.FindName("CompactActions") is not ContentControl actions
            || row.FindName("CompactStatus") is not StackPanel status) return;
        actions.Opacity = show ? 1 : 0;
        actions.IsHitTestVisible = show;
        status.Opacity = show ? 0 : 1;
    }

    private async void Layout_Click(object sender, RoutedEventArgs e)
    {
        if (_owner is null || sender is not ToggleButton { Tag: string tag } ||
            !Enum.TryParse<HistoryLayout>(tag, out var layout)) return;

        try { await _owner.ChangeLayoutAsync(layout); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { _owner.ReportError(ex); }
        ApplyLayout();
    }

    internal void BeginGridResize()
    {
        if (_layout != HistoryLayout.Grid || HistoryGrid.ActualWidth <= 0) return;
        // Keep the virtualizing viewport stable throughout the native sizing loop.
        // Even with fixed tile widths, changing the viewport can recycle whole rows.
        HistoryGrid.Width = HistoryGrid.ActualWidth;
        HistoryGrid.Height = HistoryGrid.ActualHeight;
        HistoryGrid.HorizontalAlignment = HorizontalAlignment.Left;
        HistoryGrid.VerticalAlignment = VerticalAlignment.Top;
    }

    internal void EndGridResize()
    {
        if (double.IsNaN(HistoryGrid.Width)) return;
        HistoryGrid.ClearValue(WidthProperty);
        HistoryGrid.ClearValue(HeightProperty);
        HistoryGrid.ClearValue(HorizontalAlignmentProperty);
        HistoryGrid.ClearValue(VerticalAlignmentProperty);
        InvalidateMeasure();
    }

    protected override Windows.Foundation.Size MeasureOverride(Windows.Foundation.Size availableSize)
    {
        // The negative grid margin cancels the scrollbar gutter. Size the cells before
        // measuring children so a shrinking window never lays out at the previous width.
        var width = availableSize.Width;
        if (_layout == HistoryLayout.Grid && double.IsNaN(HistoryGrid.Width)
            && double.IsFinite(width) && width >= TileWidthStep && XamlRoot is { } root)
        {
            // The first measure after switching from the list creates the virtualizing panel.
            if (HistoryGrid.ItemsPanelRoot is null) base.MeasureOverride(availableSize);
            if (HistoryGrid.ItemsPanelRoot is ItemsWrapGrid panel)
                SizeTiles(panel, width, root.RasterizationScale);
        }
        return base.MeasureOverride(availableSize);
    }

    private static void SizeTiles(ItemsWrapGrid panel, double width, double scale)
    {
        var columns = Math.Max(1, (int)(width / MinimumTileWidth));
        // Four-DIP steps align to whole pixels at 100/125/150/175% and let adjacent
        // drag positions reuse the same item measurements. Round down at custom scales too.
        var cell = Math.Floor(width / columns / TileWidthStep) * TileWidthStep;
        var itemWidth = Math.Floor(cell * scale) / scale;
        if (panel.ItemWidth != itemWidth) panel.ItemWidth = itemWidth;
    }

    private void RecordsChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        var grid = _layout == HistoryLayout.Grid;
        var wheel = grid ? _gridWheel : _listWheel;
        wheel.Reset();
        if (args.NewStartingIndex != 0 || !wheel.IsNearTop) return;

        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_owner?.Records.FirstOrDefault() is not { } first || !wheel.IsNearTop) return;
            if (_layout == HistoryLayout.Grid) HistoryGrid.ScrollIntoView(first, ScrollIntoViewAlignment.Leading);
            else HistoryList.ScrollIntoView(first, ScrollIntoViewAlignment.Leading);
        });
    }
}
