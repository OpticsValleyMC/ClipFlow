namespace ClipFlow.Core;

public static class TextPreview
{
    public const int Limit = 512;
    private const int MatchContext = 80;

    public static string Create(string text, int match = 0) =>
        text.Length <= Limit && match <= MatchContext ? text.TrimStart() : Create(text.AsSpan(), match);

    internal static string Create(ReadOnlySpan<char> text, int match)
    {
        // Match offsets refer to the original text, including its indentation.
        var visible = text.TrimStart();
        match -= text.Length - visible.Length;
        var start = Math.Max(0, match - MatchContext);
        if (start > 0 && char.IsSurrogatePair(visible[start - 1], visible[start])) start--;
        var end = Math.Min(start + Limit, visible.Length);
        if (end < visible.Length && char.IsSurrogatePair(visible[end - 1], visible[end])) end--;
        return string.Concat(start > 0 ? "…" : "", visible[start..end], end < visible.Length ? "…" : "");
    }
}
