namespace ClipFlow.Core;

public enum HistoryFilterKind { All, Text, Images, Files, Links }

public static class HistorySearch
{
    public static int Match(ClipboardRecord record, string query) =>
        record.Text?.IndexOf(query, StringComparison.OrdinalIgnoreCase) ?? -1;

    public static Dictionary<string, int> FindMatches(IEnumerable<ClipboardRecord> records, string query, CancellationToken token)
    {
        var matches = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var record in records)
        {
            token.ThrowIfCancellationRequested();
            var match = Match(record, query);
            if (match >= 0) matches.Add(record.Id, match);
        }
        return matches;
    }

    public static bool Includes(ClipboardRecord record, bool hasLink, HistoryFilterKind kind, bool favoritesOnly,
        IReadOnlyDictionary<string, int>? matches) =>
        Includes(record, hasLink, kind, favoritesOnly, matches is null || matches.ContainsKey(record.Id));

    public static bool Includes(ClipboardRecord record, bool hasLink, HistoryFilterKind kind, bool favoritesOnly,
        IReadOnlyDictionary<string, string>? matches) =>
        Includes(record, hasLink, kind, favoritesOnly, matches is null || matches.ContainsKey(record.Id));

    private static bool Includes(ClipboardRecord record, bool hasLink, HistoryFilterKind kind, bool favoritesOnly,
        bool queryMatched) =>
        (!favoritesOnly || record.IsFavorite) && queryMatched && (kind switch
        {
            HistoryFilterKind.Text => record.Kind == ContentKind.Text && !hasLink,
            HistoryFilterKind.Images => record.Kind == ContentKind.Image,
            HistoryFilterKind.Files => record.Kind == ContentKind.Files,
            HistoryFilterKind.Links => record.Kind == ContentKind.Text && hasLink,
            _ => true
        });
}

// The selector lets the UI keep stable row objects while the index operates on clipboard records.
public sealed class HistoryIndex<T>(Func<T, ClipboardRecord> recordOf, Func<ClipboardRecord, T> create,
    Action<T, ClipboardRecord> update, Func<T, HistoryPreview>? previewOf = null, Func<T, string?>? sortTextOf = null,
    Func<T, ContentSortRank?>? sortRankOf = null) where T : class
{
    private readonly Func<T, HistoryPreview> _previewOf = previewOf ?? (item => HistoryPreview.FromRecord(recordOf(item)));
    private readonly Func<T, string?> _sortTextOf = sortTextOf ?? (item => recordOf(item).Text);
    private readonly Func<T, ContentSortRank?> _sortRankOf = sortRankOf ?? (_ => null);
    private List<T> _items = [];
    private Dictionary<string, T> _byId = new(StringComparer.Ordinal);
    private HistoryPage? _recentPage;
    public IReadOnlyList<T> Items => _items;
    public long Revision { get; private set; } = -1;
    public long Version { get; private set; }

    public T? Find(string id) => _byId.GetValueOrDefault(id);

    public void Replace(IEnumerable<ClipboardRecord> records, long revision)
    {
        _items = records.Select(record =>
        {
            if (Find(record.Id) is not { } item) return create(record);
            if (recordOf(item) != record) update(item, record);
            return item;
        }).ToList();
        _byId = _items.ToDictionary(item => recordOf(item).Id, StringComparer.Ordinal);
        Changed(revision);
    }

    public void Replace(IEnumerable<HistoryPreview> previews, long revision,
        Func<HistoryPreview, T> createPreview, Action<T, HistoryPreview> updatePreview)
    {
        _items = previews.Select(preview =>
        {
            if (Find(preview.Metadata.Id) is not { } item) return createPreview(preview);
            updatePreview(item, preview);
            return item;
        }).ToList();
        _byId = _items.ToDictionary(item => recordOf(item).Id, StringComparer.Ordinal);
        Changed(revision);
    }

    public void Changed(long revision)
    {
        Revision = revision;
        Version++;
        _recentPage = null;
    }

    public void Remove(IReadOnlyList<string> ids)
    {
        if (ids.Count == 0) return;
        if (ids.Count == 1)
        {
            if (_byId.Remove(ids[0], out var item)) _items.Remove(item);
            return;
        }
        var removed = ids.ToHashSet(StringComparer.Ordinal);
        _items.RemoveAll(item => removed.Contains(recordOf(item).Id));
        foreach (var id in ids) _byId.Remove(id);
    }

    public T Upsert(ClipboardRecord record)
    {
        if (Find(record.Id) is { } current)
        {
            var moved = recordOf(current).CopiedAt != record.CopiedAt;
            if (moved) _items.Remove(current);
            update(current, record);
            if (moved) _items.Insert(InsertionIndex(_items, current), current);
            return current;
        }

        var item = create(record);
        _byId.Add(record.Id, item);
        _items.Insert(InsertionIndex(_items, item), item);
        return item;
    }

    public T Upsert(HistoryPreview preview, Func<HistoryPreview, T> createPreview, Action<T, HistoryPreview> updatePreview)
    {
        if (Find(preview.Metadata.Id) is { } current)
        {
            var moved = recordOf(current).CopiedAt != preview.Metadata.CopiedAt;
            if (moved) _items.Remove(current);
            updatePreview(current, preview);
            if (moved) _items.Insert(InsertionIndex(_items, current), current);
            return current;
        }

        var item = createPreview(preview);
        _byId.Add(preview.Metadata.Id, item);
        _items.Insert(InsertionIndex(_items, item), item);
        return item;
    }

    public int InsertionIndex(IList<T> items, T item, FavoriteSortMode? favoriteSort = null, int skip = -1)
    {
        var record = recordOf(item);
        var sortText = _sortTextOf(item);
        var sortRank = _sortRankOf(item);
        var low = 0;
        var high = items.Count - (skip >= 0 ? 1 : 0);
        while (low < high)
        {
            var middle = (low + high) / 2;
            var otherItem = items[skip >= 0 && middle >= skip ? middle + 1 : middle];
            var other = recordOf(otherItem);
            var order = favoriteSort is { } sort
                ? FavoriteOrdering.Compare(other, _sortTextOf(otherItem), _sortRankOf(otherItem), record, sortText, sortRank, sort)
                : ClipboardRecord.CompareRecent(other, record);
            if (order < 0) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    public HistoryPage? RecentPage(long revision)
    {
        if (_recentPage?.Revision == revision) return _recentPage;
        _recentPage = null;
        if (Revision != revision) return null;

        var previews = _items.Take(HistoryPage.Size).Select(item =>
        {
            var preview = _previewOf(item);
            return preview.Metadata.Formats is null ? preview : preview with { Metadata = preview.Metadata with { Formats = null } };
        }).ToArray();
        var next = _items.Count > HistoryPage.Size ? HistoryCursor.FromRecord(previews[^1].Metadata) : null;
        return _recentPage = new HistoryPage(previews, next, revision);
    }

    public void CacheRecentPage(HistoryPage page, long revision)
    {
        if (page.Revision == revision) _recentPage = page;
    }
}
