using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System.Runtime.InteropServices;
using Windows.System;

namespace ClipFlow.Views;

internal sealed class ListWheelScroll
{
    private const int WheelDeltaPerNotch = 120;
    private readonly ListViewBase _list;
    private readonly PointerEventHandler _pressed;
    private UIElement? _content;
    private readonly double _distancePerNotch;
    private ScrollViewer? _viewer;
#if DEBUG
    internal bool AttachedForTest => _viewer is not null;
#endif
    private double? _destination;
    internal event Action<ScrollViewer>? ViewChanged;

    internal ListWheelScroll(ListViewBase list, double distancePerNotch)
    {
        _distancePerNotch = distancePerNotch;
        _list = list;
        _pressed = (_, _) => Reset();
        list.Loaded += (_, _) => Attach();
        list.Unloaded += (_, _) => Detach();
        list.SizeChanged += (_, _) => Attach();
        list.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => Attach());
        list.RegisterPropertyChangedCallback(Control.TemplateProperty, (_, _) => { Detach(); Attach(); });
        list.PreviewKeyDown += (_, _) => Reset();
    }

    internal void Reset() => _destination = null;
    internal bool IsNearTop => (_viewer?.VerticalOffset ?? 0) < 1;
    internal void ScrollToTop()
    {
        Reset();
        _viewer?.ChangeView(null, 0, null, true);
    }

    private void LayoutUpdated(object? sender, object args) => Attach();

    private void Attach()
    {
        if (!_list.IsLoaded || _list.Visibility != Visibility.Visible) { Detach(); return; }
        if (_viewer is not null) return;
        _list.LayoutUpdated -= LayoutUpdated;
        if (FindScrollViewer(_list) is not { Content: UIElement content } viewer)
        {
            // A GridView that starts collapsed may not have applied its template yet.
            _list.LayoutUpdated += LayoutUpdated;
            return;
        }
        _viewer = viewer;
        _content = content;
        content.PointerWheelChanged += WheelChanged;
        viewer.AddHandler(UIElement.PointerPressedEvent, _pressed, true);
        viewer.ViewChanged += ViewerChanged;
    }

    private void Detach()
    {
        _list.LayoutUpdated -= LayoutUpdated;
        if (_viewer is { } viewer)
        {
            viewer.RemoveHandler(UIElement.PointerPressedEvent, _pressed);
            viewer.ViewChanged -= ViewerChanged;
        }
        if (_content is not null) _content.PointerWheelChanged -= WheelChanged;
        _content = null;
        _viewer = null;
        Reset();
    }

    private void ViewerChanged(object? sender, ScrollViewerViewChangedEventArgs args)
    {
        if (_viewer is not { } viewer) return;
        if (_destination is { } destination && Math.Abs(viewer.VerticalOffset - destination) < .5) Reset();
        if (!args.IsIntermediate) ViewChanged?.Invoke(viewer);
    }

    private void WheelChanged(object sender, PointerRoutedEventArgs args)
    {
        if (_viewer is not { } viewer) return;
        var properties = args.GetCurrentPoint(viewer).Properties;
        const uint touchpad = 0x10, getWheelScrollLines = 0x0068;
        if (args.Handled || args.Pointer.PointerDeviceType != PointerDeviceType.Mouse || args.IsGenerated
            || args.KeyModifiers != VirtualKeyModifiers.None || properties.IsHorizontalMouseWheel
            || properties.MouseWheelDelta == 0 || properties.MouseWheelDelta % WheelDeltaPerNotch != 0
            || (GetCurrentInputMessageSource(out var source) && source.Device == touchpad)
            || !SystemParametersInfo(getWheelScrollLines, 0, out var lines, 0))
        {
            Reset();
            return;
        }
        if (lines == 0) { Reset(); args.Handled = true; return; }
        var distance = properties.MouseWheelDelta / WheelDeltaPerNotch * ScrollDistance(lines, _distancePerNotch, viewer.ViewportHeight);
        var offset = Math.Clamp((_destination ?? viewer.VerticalOffset) - distance, 0, viewer.ScrollableHeight);
        // Accumulate new deltas while the preceding offset is still pending.
        _destination = offset;
        args.Handled = viewer.ChangeView(null, offset, null, true);
        if (!args.Handled) Reset();
    }

    internal static double ScrollDistance(uint lines, double defaultDistance, double viewport) =>
        lines == uint.MaxValue ? viewport : Math.Min(viewport, defaultDistance * lines / 3d);

    [StructLayout(LayoutKind.Sequential)] private struct InputSource { public uint Device, Origin; }
    [DllImport("user32")] private static extern bool GetCurrentInputMessageSource(out InputSource source);
    [DllImport("user32", EntryPoint = "SystemParametersInfoW")] private static extern bool SystemParametersInfo(uint action, uint parameter, out uint value, uint flags);

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is ScrollViewer viewer) return viewer;
            if (FindScrollViewer(child) is { } nested) return nested;
        }
        return null;
    }
}
