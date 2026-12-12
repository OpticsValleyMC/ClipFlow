using ClipFlow.Core;
using ClipFlow.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using System.Collections.Specialized;
using System.ComponentModel;

namespace ClipFlow.Views;

public sealed partial class HistoryView : UserControl
{
    private MainViewModel? _owner;
    private readonly ListWheelScroll _listWheel;
    private readonly ListWheelScroll _gridWheel;
    private HistoryLayout? _layout;

    public HistoryView()
    {
        InitializeComponent();
        _listWheel = new ListWheelScroll(HistoryList, distancePerNotch: 48);
        _gridWheel = new ListWheelScroll(HistoryGrid, distancePerNotch: 48);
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

    private void ApplyLayout()
    {
        if (Visibility == Visibility.Collapsed)
        {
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
    }

    private async void Layout_Click(object sender, RoutedEventArgs e)
    {
        if (_owner is null || sender is not ToggleButton { Tag: string tag } ||
            !Enum.TryParse<HistoryLayout>(tag, out var layout)) return;

        try { await _owner.ChangeLayoutAsync(layout); }
        catch (Exception ex) { _owner.ReportError(ex); }
        ApplyLayout();
    }

    private void HistoryGrid_Loaded(object sender, RoutedEventArgs e) => SizeTiles();
    private void HistoryGrid_SizeChanged(object sender, SizeChangedEventArgs e) => SizeTiles();

    private void SizeTiles()
    {
        if (HistoryGrid.ItemsPanelRoot is not ItemsWrapGrid panel || HistoryGrid.ActualWidth <= 0) return;
        var horizontalPadding = HistoryGrid.Padding.Left + HistoryGrid.Padding.Right;
        var width = Math.Max(1, HistoryGrid.ActualWidth - horizontalPadding);
        var columns = Math.Clamp((int)(width / 174), 1, 3);
        panel.MaximumRowsOrColumns = columns;
        panel.ItemWidth = Math.Floor(width / columns);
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
