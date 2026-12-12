using ClipFlow.Core;
using ClipFlow.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ClipFlow.Views;

// A recycled container may change data context without unloading. Track each Image independently.
public static class ThumbnailViewport
{
    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled", typeof(bool), typeof(ThumbnailViewport), new PropertyMetadata(false, Changed));
    public static bool GetEnabled(DependencyObject target) => (bool)target.GetValue(EnabledProperty);
    public static void SetEnabled(DependencyObject target, bool value) => target.SetValue(EnabledProperty, value);

    private static readonly DependencyProperty OwnerProperty = DependencyProperty.RegisterAttached(
        "Owner", typeof(object), typeof(ThumbnailViewport), new PropertyMetadata(null));
    private static readonly DependencyProperty OutsideProperty = DependencyProperty.RegisterAttached(
        "Outside", typeof(bool), typeof(ThumbnailViewport), new PropertyMetadata(false));

    private static void Changed(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not Image image) return;
        if (args.NewValue is true)
        {
            image.Loaded += Loaded;
            image.Unloaded += Unloaded;
            image.DataContextChanged += ContextChanged;
            image.EffectiveViewportChanged += ViewportChanged;
            Refresh(image);
        }
        else
        {
            image.Loaded -= Loaded;
            image.Unloaded -= Unloaded;
            image.DataContextChanged -= ContextChanged;
            image.EffectiveViewportChanged -= ViewportChanged;
            Reset(image);
        }
    }

    private static void Loaded(object sender, RoutedEventArgs args) => Refresh((Image)sender);
    private static void Unloaded(object sender, RoutedEventArgs args) => Reset((Image)sender);
    private static void Reset(Image image)
    {
        image.ClearValue(OutsideProperty);
        SetOwner(image, null);
    }
    private static void ContextChanged(FrameworkElement sender, DataContextChangedEventArgs args) => Refresh((Image)sender);
    private static void ViewportChanged(FrameworkElement sender, EffectiveViewportChangedEventArgs args)
    {
        var viewport = args.EffectiveViewport;
        sender.SetValue(OutsideProperty, viewport.IsEmpty || viewport.Bottom <= 0 || viewport.Top >= Math.Max(1, sender.ActualHeight));
        Refresh((Image)sender);
    }
    private static void Refresh(Image image) => SetOwner(image,
        image.IsLoaded && !(bool)image.GetValue(OutsideProperty) && image.DataContext is RecordViewModel { Record.Kind: ContentKind.Image } row
            ? row : null);

    private static void SetOwner(Image image, RecordViewModel? row)
    {
        var previous = image.GetValue(OwnerProperty) as RecordViewModel;
        if (ReferenceEquals(previous, row)) return;
        image.SetValue(OwnerProperty, row);
        previous?.ReleaseThumbnail();
        row?.AcquireThumbnail();
    }
}
