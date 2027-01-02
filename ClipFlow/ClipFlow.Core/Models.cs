using static ClipFlow.Core.LocalizedStrings;
using System.Security.Cryptography;
using System.Text;

namespace ClipFlow.Core;

public enum ContentKind { Text, Image, Files }
public enum HistoryLayout { Cards, List, Grid }
public enum ThemeMode { System, Light, Dark }
public enum BackdropLevel { Solid, Subtle, Standard, Strong }
public enum HistorySortMode { RecentCopy, OldestCopy, Content }
public enum AppLanguage { System, SimplifiedChinese, TraditionalChinese, English }
public sealed record AppSettings(ThemeMode Theme = ThemeMode.System, bool RecordingEnabled = true, int HistoryLimit = 500,
    BackdropLevel Backdrop = BackdropLevel.Strong, HistorySortMode FavoriteSort = HistorySortMode.RecentCopy,
    uint HotkeyModifiers = 1, uint HotkeyKey = 0x56, AppLanguage Language = AppLanguage.System,
    HistoryLayout Layout = HistoryLayout.Cards, HistorySortMode RecentSort = HistorySortMode.RecentCopy,
    bool HasCompletedOobe = false);
public sealed record ClipboardRecord(string Id, ContentKind Kind, string? Text, string Hash,
    string? ImagePath, string? ThumbnailPath, int Width, int Height,
    DateTimeOffset CreatedAt, DateTimeOffset CopiedAt, bool IsFavorite, bool IsPinned = false,
    ClipboardFormats? Formats = null, bool HasCorruptedMetadata = false)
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
public sealed record HistoryPreview(ClipboardRecord Metadata, string? Text, Uri? WebLink = null, int TextLength = 0)
{
    public static HistoryPreview FromRecord(ClipboardRecord record, int match = 0, bool textComplete = true, bool keepFormats = false) =>
        new(record with
            {
                Text = null,
                Formats = keepFormats && record.Kind is ContentKind.Image or ContentKind.Files ? record.Formats : null
            },
            record.Text is { } text ? TextPreview.Create(text, match) : null,
            textComplete && record.Kind == ContentKind.Text ? ClipboardFormats.GetWebLink(record.Text) : null,
            record.Text?.Length ?? 0);
}
public sealed record HistoryPage(IReadOnlyList<HistoryPreview> Items, HistoryCursor? Next, long Revision)
{
    public const int Size = 40;
}
public sealed record HistoryChange(long PreviousRevision, long Revision, ClipboardRecord? Updated,
    IReadOnlyList<string> RemovedIds, bool Cleared = false, bool CleanupPending = false, HistoryPreview? Preview = null);
public sealed record CapturedContent(ContentKind Kind, string? Text, string Hash,
    string? ImagePath = null, string? ThumbnailPath = null, int Width = 0, int Height = 0,
    byte[]? ImagePng = null, byte[]? ThumbnailPng = null, ClipboardFormats? Formats = null);

public readonly record struct ContentSortRank(int Bucket, int Rank);

public static class HistoryOrdering
{
    public const int ContentSortBucketPrefixLength = 510;

    public static IEnumerable<ClipboardRecord> ApplyToFavorites(IEnumerable<ClipboardRecord> records, HistorySortMode mode) =>
        records.Where(record => record.IsFavorite).OrderBy(record => record,
            Comparer<ClipboardRecord>.Create((left, right) => Compare(
                left, ContentName(left, left.Text), null, right, ContentName(right, right.Text), null, mode)));

    public static string? ContentName(ClipboardRecord record, string? text) =>
        record.Kind == ContentKind.Files && record.Formats?.Files is { Count: > 0 } files ? files[0].Name : text?.TrimStart();

    public static int Compare(ClipboardRecord left, string? leftText, ContentSortRank? leftRank,
        ClipboardRecord right, string? rightText, ContentSortRank? rightRank, HistorySortMode mode, bool pinnedFirst = true)
    {
        if (pinnedFirst)
        {
            var pin = right.IsPinned.CompareTo(left.IsPinned);
            if (pin != 0) return pin;
        }
        else if (mode == HistorySortMode.RecentCopy) return ClipboardRecord.CompareRecent(left, right);
        if (mode == HistorySortMode.Content)
        {
            var content = leftRank is { } l && rightRank is { } r && l.Bucket == r.Bucket
                ? l.Rank.CompareTo(r.Rank)
                : StringComparer.CurrentCultureIgnoreCase.Compare(leftText ?? L("Image"), rightText ?? L("Image"));
            if (content != 0) return content;
        }
        var time = mode == HistorySortMode.OldestCopy ? left.CopiedAt.CompareTo(right.CopiedAt) : right.CopiedAt.CompareTo(left.CopiedAt);
        return time != 0 ? time : StringComparer.Ordinal.Compare(left.Id, right.Id);
    }

    public static string? GetContentSortBucketKey(string? text)
    {
        if (text is null || text.Length < ContentSortBucketPrefixLength) return null;
        var length = char.IsHighSurrogate(text[ContentSortBucketPrefixLength - 1])
            ? ContentSortBucketPrefixLength - 1
            : ContentSortBucketPrefixLength;
        return text[..length];
    }

    public static Dictionary<string, ContentSortRank> BuildContentSortRanks(
        IEnumerable<IReadOnlyList<(string Id, string Text)>> buckets)
    {
        var ranks = new Dictionary<string, ContentSortRank>(StringComparer.Ordinal);
        var comparer = StringComparer.CurrentCultureIgnoreCase;
        var bucketId = 0;
        foreach (var bucket in buckets)
        {
            if (bucket.Count < 2) continue;
            bucketId++;
            var ordered = bucket.ToArray();
            Array.Sort(ordered, (left, right) => comparer.Compare(left.Text, right.Text));
            var rank = 0;
            for (var i = 0; i < ordered.Length; i++)
            {
                if (i > 0 && comparer.Compare(ordered[i - 1].Text, ordered[i].Text) != 0) rank++;
                ranks[ordered[i].Id] = new ContentSortRank(bucketId, rank);
            }
        }
        return ranks;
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
