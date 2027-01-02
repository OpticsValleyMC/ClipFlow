using ClipFlow.Core;
using ClipFlow.Services;
using ClipFlow.ViewModels;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace ClipFlow.Views;

// A recycled container may change data context without unloading. Track each stable slot independently
// and defer thumbnail acquisition/release off the synchronous EffectiveViewportChanged layout pass.
public static class ThumbnailViewport
{
    private const double ReleaseMargin = 96;

    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled", typeof(bool), typeof(ThumbnailViewport), new PropertyMetadata(false, Changed));
    public static bool GetEnabled(DependencyObject target) => (bool)target.GetValue(EnabledProperty);
    public static void SetEnabled(DependencyObject target, bool value) => target.SetValue(EnabledProperty, value);

    private static readonly DependencyProperty OwnerProperty = DependencyProperty.RegisterAttached(
        "Owner", typeof(object), typeof(ThumbnailViewport), new PropertyMetadata(null));
    private static readonly DependencyProperty OutsideProperty = DependencyProperty.RegisterAttached(
        "Outside", typeof(bool), typeof(ThumbnailViewport), new PropertyMetadata(false));
    private static readonly DependencyProperty PendingProperty = DependencyProperty.RegisterAttached(
        "Pending", typeof(bool), typeof(ThumbnailViewport), new PropertyMetadata(false));

    private static void Changed(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not FrameworkElement element) return;
        if (args.NewValue is true)
        {
            element.Loaded += Loaded;
            element.Unloaded += Unloaded;
            element.DataContextChanged += ContextChanged;
            element.EffectiveViewportChanged += ViewportChanged;
            ScheduleRefresh(element);
        }
        else
        {
            element.Loaded -= Loaded;
            element.Unloaded -= Unloaded;
            element.DataContextChanged -= ContextChanged;
            element.EffectiveViewportChanged -= ViewportChanged;
            Reset(element);
        }
    }

    private static void Loaded(object sender, RoutedEventArgs args) => ScheduleRefresh((FrameworkElement)sender);
    private static void Unloaded(object sender, RoutedEventArgs args) => Reset((FrameworkElement)sender);
    private static void Reset(FrameworkElement element)
    {
        element.ClearValue(OutsideProperty);
        element.ClearValue(PendingProperty);
        SetOwner(element, null);
    }
    private static void ContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender.GetValue(OwnerProperty) is RecordViewModel previous && !ReferenceEquals(previous, sender.DataContext))
            SetOwner(sender, null);
        ScheduleRefresh(sender);
    }
    private static void ViewportChanged(FrameworkElement sender, EffectiveViewportChangedEventArgs args)
    {
        var viewport = args.EffectiveViewport;
        var height = Math.Max(1, sender.ActualHeight);
        var wasOutside = (bool)sender.GetValue(OutsideProperty);
        // Use hysteresis so subpixel rounding or minor container shifts near viewport edges cannot oscillate.
        var margin = wasOutside ? 0d : ReleaseMargin;
        var outside = viewport.IsEmpty || viewport.Bottom <= -margin || viewport.Top >= height + margin;
        if (outside != wasOutside)
        {
            sender.SetValue(OutsideProperty, outside);
            ScheduleRefresh(sender);
        }
    }

    private static void ScheduleRefresh(FrameworkElement element)
    {
        if (!GetEnabled(element) || !element.IsLoaded || (bool)element.GetValue(PendingProperty)) return;
        if (element.DispatcherQueue is not { } dispatcher) return;
        element.SetValue(PendingProperty, true);
        if (!dispatcher.TryEnqueue(DispatcherQueuePriority.Normal, () =>
        {
            element.ClearValue(PendingProperty);
            if (!GetEnabled(element) || !element.IsLoaded) return;
            Refresh(element);
        }))
        {
            element.ClearValue(PendingProperty);
        }
    }

    private static void Refresh(FrameworkElement element) => SetOwner(element,
        element.IsLoaded && !(bool)element.GetValue(OutsideProperty)
            && element.DataContext is RecordViewModel { Record.Kind: ContentKind.Image } row
            ? row : null);

    private static void SetOwner(FrameworkElement element, RecordViewModel? row)
    {
        var previous = element.GetValue(OwnerProperty) as RecordViewModel;
        if (ReferenceEquals(previous, row)) return;
        element.SetValue(OwnerProperty, row);
        previous?.ReleaseThumbnail();
        if (row is null) return;
        // Only the list uses an explicitly sized square crop. Other views use the full thumbnail.
        var pixels = element.Width == element.Height && double.IsFinite(element.Width)
            ? (int)Math.Ceiling(element.Width * (element.XamlRoot?.RasterizationScale ?? 1d))
            : ImageService.ThumbnailMaxEdge;
        row.AcquireThumbnail(pixels);
    }
}
