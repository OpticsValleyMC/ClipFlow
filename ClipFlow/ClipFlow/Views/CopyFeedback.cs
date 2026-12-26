using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace ClipFlow.Views;

public static class CopyFeedback
{
    public static readonly DependencyProperty IsCopiedProperty = DependencyProperty.RegisterAttached(
        "IsCopied", typeof(bool), typeof(CopyFeedback), new PropertyMetadata(false, OnIsCopiedChanged));

    public static bool GetIsCopied(DependencyObject target) => (bool)target.GetValue(IsCopiedProperty);
    public static void SetIsCopied(DependencyObject target, bool copied) => target.SetValue(IsCopiedProperty, copied);

    public static readonly DependencyProperty SuccessBackgroundProperty = DependencyProperty.RegisterAttached(
        "SuccessBackground", typeof(Brush), typeof(CopyFeedback), new PropertyMetadata(null, OnBrushChanged));
    public static Brush GetSuccessBackground(DependencyObject target) => (Brush)target.GetValue(SuccessBackgroundProperty);
    public static void SetSuccessBackground(DependencyObject target, Brush value) => target.SetValue(SuccessBackgroundProperty, value);
    public static readonly DependencyProperty SuccessForegroundProperty = DependencyProperty.RegisterAttached(
        "SuccessForeground", typeof(Brush), typeof(CopyFeedback), new PropertyMetadata(null, OnBrushChanged));
    public static Brush GetSuccessForeground(DependencyObject target) => (Brush)target.GetValue(SuccessForegroundProperty);
    public static void SetSuccessForeground(DependencyObject target, Brush value) => target.SetValue(SuccessForegroundProperty, value);

    private static readonly string[] States = ["", "PointerOver", "Pressed", "Disabled"];

    private static void OnIsCopiedChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not Button button) return;
        if (GetIsCopied(button)) ApplySuccess(button);
        else ClearSuccess(button);
    }

    private static void OnBrushChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is Button button && GetIsCopied(button)) ApplySuccess(button);
    }

    private static void ApplySuccess(Button button)
    {
        if (GetSuccessBackground(button) is not { } background || GetSuccessForeground(button) is not { } foreground) return;
        foreach (var state in States)
        {
            button.Resources["ButtonBackground" + state] = background;
            button.Resources["ButtonForeground" + state] = foreground;
        }
        button.Background = background;
        button.Foreground = foreground;
    }

    private static void ClearSuccess(Button button)
    {
        foreach (var state in States)
        {
            button.Resources.Remove("ButtonBackground" + state);
            button.Resources.Remove("ButtonForeground" + state);
        }
        button.ClearValue(Control.BackgroundProperty);
        button.ClearValue(Control.ForegroundProperty);
    }
}
