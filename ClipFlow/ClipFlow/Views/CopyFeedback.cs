using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace ClipFlow.Views;

public static class CopyFeedback
{
    public static readonly DependencyProperty IsCopiedProperty = DependencyProperty.RegisterAttached(
        "IsCopied", typeof(bool), typeof(CopyFeedback), new PropertyMetadata(false, OnChanged));

    public static bool GetIsCopied(DependencyObject target) => (bool)target.GetValue(IsCopiedProperty);
    public static void SetIsCopied(DependencyObject target, bool copied) => target.SetValue(IsCopiedProperty, copied);

    private static readonly string[] States = ["", "PointerOver", "Pressed", "Disabled"];

    private static void OnChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not Button button) return;
        if (args.NewValue is true)
        {
            var green = (Brush)Application.Current.Resources["SystemFillColorSuccessBrush"];
            var white = new SolidColorBrush(Microsoft.UI.Colors.White);
            foreach (var state in States)
            {
                button.Resources["ButtonBackground" + state] = green;
                button.Resources["ButtonForeground" + state] = white;
            }
            button.Background = green;
            button.Foreground = white;
            return;
        }
        foreach (var state in States)
        {
            button.Resources.Remove("ButtonBackground" + state);
            button.Resources.Remove("ButtonForeground" + state);
        }
        button.ClearValue(Control.BackgroundProperty);
        button.ClearValue(Control.ForegroundProperty);
    }
}
