using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace ClipFlow.Views;

public static class ImageFileTip
{
    public static readonly DependencyProperty FileNameProperty = DependencyProperty.RegisterAttached(
        "FileName", typeof(string), typeof(ImageFileTip), new PropertyMetadata(null, Changed));

    public static string? GetFileName(DependencyObject target) => (string?)target.GetValue(FileNameProperty);
    public static void SetFileName(DependencyObject target, string? value) => target.SetValue(FileNameProperty, value);

    private static void Changed(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not Button button) return;
        button.PointerEntered -= Entered;
        button.PointerExited -= Close;
        button.PointerCanceled -= Close;
        button.PointerCaptureLost -= Close;
        button.PointerWheelChanged -= Close;
        button.Click -= Close;
        button.Unloaded -= Close;
        // A virtualized tile can switch records without receiving PointerExited.
        if (ToolTipService.GetToolTip(button) is ToolTip previous)
        {
            previous.IsOpen = false;
            ToolTipService.SetToolTip(button, null);
        }

        if (args.NewValue is not string { Length: > 0 } name) return;
        ToolTipService.SetToolTip(button, new ToolTip { Content = name, IsHitTestVisible = false });
        button.PointerEntered += Entered;
        button.PointerExited += Close;
        button.PointerCanceled += Close;
        button.PointerCaptureLost += Close;
        button.PointerWheelChanged += Close;
        button.Click += Close;
        button.Unloaded += Close;
    }

    private static void Entered(object sender, PointerRoutedEventArgs args)
    {
        if (args.Pointer.PointerDeviceType != PointerDeviceType.Touch) Show((Button)sender);
    }

    internal static void Show(Button button)
    {
        if (button.XamlRoot is not { } root || ToolTipService.GetToolTip(button) is not ToolTip tip) return;
        tip.XamlRoot = root;
        tip.PlacementTarget = button;
        tip.IsOpen = true;
    }

    private static void Close(object sender, RoutedEventArgs args)
    {
        if (sender is Button button && ToolTipService.GetToolTip(button) is ToolTip tip)
            tip.IsOpen = false;
    }
}
