using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace ClipFlow.Views;

public static class SearchHighlight
{
    public static readonly DependencyProperty QueryProperty = DependencyProperty.RegisterAttached("Query", typeof(string), typeof(SearchHighlight), new PropertyMetadata("", Changed));
    public static string GetQuery(DependencyObject element) => (string)element.GetValue(QueryProperty);
    public static void SetQuery(DependencyObject element, string value) => element.SetValue(QueryProperty, value);
    public static readonly DependencyProperty MatchBackgroundProperty = DependencyProperty.RegisterAttached(
        "MatchBackground", typeof(Brush), typeof(SearchHighlight), new PropertyMetadata(null, Changed));
    public static Brush GetMatchBackground(DependencyObject target) => (Brush)target.GetValue(MatchBackgroundProperty);
    public static void SetMatchBackground(DependencyObject target, Brush value) => target.SetValue(MatchBackgroundProperty, value);
    public static readonly DependencyProperty MatchForegroundProperty = DependencyProperty.RegisterAttached(
        "MatchForeground", typeof(Brush), typeof(SearchHighlight), new PropertyMetadata(null, Changed));
    public static Brush GetMatchForeground(DependencyObject target) => (Brush)target.GetValue(MatchForegroundProperty);
    public static void SetMatchForeground(DependencyObject target, Brush value) => target.SetValue(MatchForegroundProperty, value);
    private static void Changed(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is not TextBlock block) return;
        if (block.ReadLocalValue(ObserverProperty) == DependencyProperty.UnsetValue)
        {
            block.RegisterPropertyChangedCallback(TextBlock.TextProperty, (target, _) => Apply((TextBlock)target));
            block.SetValue(ObserverProperty, true);
        }
        Apply(block);
    }
    private static readonly DependencyProperty ObserverProperty = DependencyProperty.RegisterAttached("Observer", typeof(bool), typeof(SearchHighlight), new PropertyMetadata(false));
    private static void Apply(TextBlock block)
    {
        block.TextHighlighters.Clear();
        var query = GetQuery(block);
        if (string.IsNullOrEmpty(query) || GetMatchBackground(block) is not { } background
            || GetMatchForeground(block) is not { } foreground) return;
        var highlighter = new TextHighlighter
        {
            Background = background,
            Foreground = foreground
        };
        for (var start = 0; start <= block.Text.Length - query.Length;)
        {
            var index = block.Text.IndexOf(query, start, StringComparison.OrdinalIgnoreCase);
            if (index < 0) break;
            highlighter.Ranges.Add(new TextRange { StartIndex = index, Length = query.Length });
            start = index + query.Length;
        }
        if (highlighter.Ranges.Count > 0) block.TextHighlighters.Add(highlighter);
    }
}
