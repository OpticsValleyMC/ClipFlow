using static ClipFlow.Core.LocalizedStrings;
using System.Security.Cryptography;
using System.Text;

namespace ClipFlow.Core;

public enum ContentKind { Text, Image, Files, Link = 5 }
public enum HistoryLayout { Cards, List, Grid }
public enum ThemeMode { System, Light, Dark }
public enum BackdropLevel { Solid, Subtle, Standard, Strong }
public enum FavoriteSortMode { RecentCopy, OldestCopy, Content }
public enum AppLanguage { System, SimplifiedChinese, TraditionalChinese, English }
public sealed record AppSettings(ThemeMode Theme = ThemeMode.System, bool RecordingEnabled = true, int HistoryLimit = 500,
    BackdropLevel Backdrop = BackdropLevel.Strong, FavoriteSortMode FavoriteSort = FavoriteSortMode.RecentCopy,
    uint HotkeyModifiers = 1, uint HotkeyKey = 0x56, AppLanguage Language = AppLanguage.System,
    HistoryLayout Layout = HistoryLayout.Cards);
public sealed record ClipboardRecord(string Id, ContentKind Kind, string? Text, string Hash,
    string? ImagePath, string? ThumbnailPath, int Width, int Height,
    DateTimeOffset CreatedAt, DateTimeOffset CopiedAt, bool IsFavorite, bool IsPinned = false,
    ClipboardFormats? Formats = null)
{
    public static int CompareRecent(ClipboardRecord left, ClipboardRecord right)
    {
        var time = right.CopiedAt.CompareTo(left.CopiedAt);
        return time != 0 ? time : StringComparer.Ordinal.Compare(right.Id, left.Id);
    }
}
public sealed record HistoryCursor(DateTimeOffset CopiedAt, string Id)
{
    public static HistoryCursor FromRecord(ClipboardRecord record) => new(record.CopiedAt, record.Id);
}
public sealed record HistoryPreview(ClipboardRecord Metadata, string? Text, Uri? WebLink = null)
{
    public static HistoryPreview FromRecord(ClipboardRecord record, int match = 0, bool textComplete = true) =>
        new(record with { Text = null, Formats = null }, record.Text is { } text ? TextPages.PreviewAround(text, match) : null,
            textComplete && record.Kind == ContentKind.Text ? ClipboardFormats.GetWebLink(record.Text) : null);
}
public sealed record HistoryPage(IReadOnlyList<HistoryPreview> Items, HistoryCursor? Next, long Revision)
{
    public const int Size = 40;
}
public sealed record HistoryChange(long PreviousRevision, long Revision, ClipboardRecord? Updated,
    IReadOnlyList<string> RemovedIds, bool Cleared = false, bool CleanupPending = false);
public sealed record CapturedContent(ContentKind Kind, string? Text, string Hash,
    string? ImagePath = null, string? ThumbnailPath = null, int Width = 0, int Height = 0,
    byte[]? ImagePng = null, byte[]? ThumbnailPng = null, ClipboardFormats? Formats = null);

public static class FavoriteOrdering
{
    public static IEnumerable<ClipboardRecord> Apply(IEnumerable<ClipboardRecord> records, FavoriteSortMode mode) =>
        records.Where(record => record.IsFavorite).OrderBy(record => record,
            Comparer<ClipboardRecord>.Create((left, right) => Compare(left, right, mode)));

    public static int Compare(ClipboardRecord left, ClipboardRecord right, FavoriteSortMode mode)
    {
        var pin = right.IsPinned.CompareTo(left.IsPinned);
        if (pin != 0) return pin;
        if (mode == FavoriteSortMode.Content)
        {
            var content = StringComparer.CurrentCultureIgnoreCase.Compare(left.Text ?? L("Image"), right.Text ?? L("Image"));
            if (content != 0) return content;
        }
        var time = mode == FavoriteSortMode.OldestCopy ? left.CopiedAt.CompareTo(right.CopiedAt) : right.CopiedAt.CompareTo(left.CopiedAt);
        return time != 0 ? time : StringComparer.Ordinal.Compare(left.Id, right.Id);
    }
}

public static class ContentIdentity
{
    public static string TextHash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    // Hash decoded BGRA pixels plus dimensions, so image container metadata does not produce duplicates.
    public static string ImageHash(byte[] pixels, int width, int height)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(BitConverter.GetBytes(width));
        hash.AppendData(BitConverter.GetBytes(height));
        hash.AppendData(pixels);
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}

public static class RetryPolicy
{
    public static async Task<(bool Completed, T Value)> TryRunAsync<T>(
        Func<Task<(bool Completed, T Value)>> action, CancellationToken cancellationToken = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await action();
            if (result.Completed || attempt >= 3) return result;
            await Task.Delay(40 * (attempt + 1), cancellationToken);
        }
    }

    public static async Task<T> RunAsync<T>(Func<Task<T>> action, Func<Exception, bool> transient,
        CancellationToken cancellationToken = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { return await action(); }
            catch (Exception ex) when (attempt < 3 && transient(ex))
            {
                await Task.Delay(40 * (attempt + 1), cancellationToken);
            }
        }
    }
}
