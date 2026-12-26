using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using ClipFlow.Core;

namespace ClipFlow.ViewModels;

internal sealed class HistoryViewState
{
    private readonly MainViewModel owner;
    private readonly HistoryIndex<RecordViewModel> _index;
    private readonly HistoryRecords _visible = [];
    private Dictionary<string, string> _matches = new(StringComparer.Ordinal);
    private Dictionary<string, ContentSortRank> _contentSortRanks = new(StringComparer.Ordinal);
    private CancellationTokenSource? _searchCancellation;
    private CancellationTokenSource? _sortRankCancellation;

    public HistoryViewState(MainViewModel owner)
    {
        this.owner = owner;
        _index = new(item => item.Record,
            record => new RecordViewModel(record, owner), (item, record) => item.Update(record),
            item => item.ToHistoryPreview());
    }

    public ObservableCollection<RecordViewModel> Records => _visible;
    public int Count => _index.Items.Count;
    public bool HasCorruptedMetadata => _index.Items.Any(item => item.Record.HasCorruptedMetadata);
    public string AppliedSearch { get; private set; } = "";
    public string? SearchPreview(string id) => _matches.GetValueOrDefault(id);
    public RecordViewModel? Find(string id) => _index.Find(id);
    public ClipboardRecord? FindCurrent(string id) => _index.Revision == owner.Store.Revision ? Find(id)?.Record : null;
    public bool IsCurrent => _index.Revision == owner.Store.Revision;

    public async Task ReloadAsync()
    {
        var revision = owner.Store.Revision;
        var records = await owner.Store.LoadHistoryIndexAsync();
        owner.ClearDeferredCopyMoves();
        _index.Replace(records, revision, preview => new RecordViewModel(preview, owner), (item, preview) => item.Update(preview));
        CancelSortRefresh();
        await RefreshContentSortRanksAsync();
        Filter(refreshSearch: true);
    }

    public void SyncDeferredRevision(long previousRevision, long revision)
    {
        if (_index.Revision == previousRevision) _index.Changed(revision);
    }

    public async Task ApplyDeferredCopyAsync(HistoryChange change)
    {
        await ApplyRecordsAsync(change, respectDeferredMove: false);
        owner.NotifyHistoryChanged(change);
    }

    public async Task ApplyAsync(HistoryChange change)
    {
        var synchronized = true;
        if (change.Cleared)
        {
            CancelSortRefresh();
            _contentSortRanks.Clear();
            _index.Replace([], change.Revision);
            _matches.Clear();
            Records.Clear();
        }
        else if (_index.Revision != change.PreviousRevision || owner.Store.Revision != change.Revision)
        {
            try { await ReloadAsync(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                synchronized = false;
                _index.Changed(-1);
                await ApplyRecordsAsync(change, respectDeferredMove: true);
                owner.ShowHistoryLoadFailure();
            }
        }
        else if (change.Revision != change.PreviousRevision) await ApplyRecordsAsync(change, respectDeferredMove: true);

        if (change.Revision == change.PreviousRevision && !change.Cleared) return;
        _index.Changed(synchronized && owner.Store.Revision == change.Revision ? change.Revision : _index.Revision);
        owner.NotifyHistoryChanged(change);
    }

    private async Task ApplyRecordsAsync(HistoryChange change, bool respectDeferredMove)
    {
        var ids = change.RemovedIds;
        var single = ids.Count == 1 ? _index.Find(ids[0]) : null;
        var removedRanked = ids.Any(_contentSortRanks.ContainsKey);
        _index.Remove(ids);
        foreach (var id in ids) _matches.Remove(id);
        if (single is not null) Records.Remove(single);
        else if (ids.Count > 1)
        {
            var removedIds = ids.ToHashSet(StringComparer.Ordinal);
            for (var i = Records.Count - 1; i >= 0; i--)
                if (removedIds.Contains(Records[i].Id)) Records.RemoveAt(i);
        }
        var preview = change.Preview ?? (change.Updated is { } updated ? HistoryPreview.FromRecord(updated, keepFormats: true) : null);
        if (preview is null)
        {
            if (removedRanked)
            {
                var ranksChanged = await RefreshContentSortRanksAsync();
                if (ranksChanged && owner.SortMode == HistorySortMode.Content) UpdateVisibleRecords();
            }
            return;
        }

        var record = preview.Metadata;
        if (record.Kind is not (ContentKind.Files or ContentKind.Image) && record.Formats is not null)
        {
            record = record with { Formats = null };
            preview = preview with { Metadata = record };
        }
        if (respectDeferredMove && _index.Find(record.Id) is { } existing && owner.TryUpdateDeferredCopy(preview))
            preview = preview with { Metadata = record with { CopiedAt = existing.Record.CopiedAt } };

        if (AppliedSearch.Length > 0 && change.Updated?.Text is { } fullText)
        {
            var match = HistorySearch.Match(change.Updated, AppliedSearch);
            if (match < 0) _matches.Remove(record.Id);
            else _matches[record.Id] = TextPreview.Create(fullText, match);
        }
        var item = _index.Upsert(preview, p => new RecordViewModel(p, owner), (current, p) => current.Update(p));
        if (removedRanked || _contentSortRanks.ContainsKey(item.Id)
            || (NeedsContentRank(item) && item.ContentSortBucketKey is not null))
        {
            var ranksChanged = await RefreshContentSortRanksAsync();
            if (ranksChanged && owner.SortMode == HistorySortMode.Content)
            {
                UpdateVisibleRecords();
                return;
            }
        }
        if (!MatchesFilter(item)) { Records.Remove(item); return; }

        var from = Records.IndexOf(item);
        var index = _index.InsertionIndex(Records, item, CompareVisible, from);
        if (from < 0) Records.Insert(index, item);
        else if (from != index) Records.Move(from, index);
    }

    public HistoryPage? GetCachedRecentPage() => owner.HasDeferredCopyMoves ? null : _index.RecentPage(owner.Store.Revision);

    public async Task<HistoryPage> LoadQuickPageAsync(string query, bool favoritesOnly, HistoryCursor? after, CancellationToken token)
    {
        var recent = query.Length == 0 && !favoritesOnly && after is null;
        if (recent && GetCachedRecentPage() is { } cached) return cached;
        var page = await owner.Store.LoadPageAsync(query, favoritesOnly, after, token);
        if (recent && !token.IsCancellationRequested && !owner.HasDeferredCopyMoves) _index.CacheRecentPage(page, owner.Store.Revision);
        return page;
    }

    public void Filter(bool debounce = false, bool refreshSearch = false)
    {
        CancelSearch();
        if (owner.Search.Length == 0)
            ApplySearch("", new Dictionary<string, string>(StringComparer.Ordinal));
        else if (!refreshSearch && owner.Search == AppliedSearch)
            UpdateVisibleRecords();
        else
        {
            _searchCancellation = new CancellationTokenSource();
            _ = SearchAsync(owner.Search, debounce, _searchCancellation.Token);
        }
    }

    private async Task SearchAsync(string query, bool debounce, CancellationToken token)
    {
        try
        {
            if (debounce) await Task.Delay(150, token);
            while (!token.IsCancellationRequested)
            {
                var version = _index.Version;
                var matches = await owner.Store.SearchIndexAsync(query, token);
                token.ThrowIfCancellationRequested();
                if (version != _index.Version) continue;
                ApplySearch(query, matches);
                return;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { owner.ReportError(ex); }
    }

    public void CancelSearch()
    {
        _searchCancellation?.Cancel();
        _searchCancellation?.Dispose();
        _searchCancellation = null;
        CancelSortRefresh();
    }

    private void CancelSortRefresh()
    {
        _sortRankCancellation?.Cancel();
        _sortRankCancellation?.Dispose();
        _sortRankCancellation = null;
    }

    public async Task RefreshContentSortAsync()
    {
        CancelSortRefresh();
        await RefreshContentSortRanksAsync();
        Filter();
    }

    public async Task RefreshLanguageAsync()
    {
        foreach (var item in _index.Items) item.RefreshLanguage();
        CancelSortRefresh();
        await RefreshContentSortRanksAsync();
        if (owner.SortMode == HistorySortMode.Content) Filter();
    }

    private void ApplySearch(string query, Dictionary<string, string> matches)
    {
        var refreshPreviews = query.Length > 0 || AppliedSearch.Length > 0;
        AppliedSearch = query;
        _matches = matches;
        UpdateVisibleRecords();
        if (refreshPreviews) owner.NotifySearchApplied();
    }

    private void UpdateVisibleRecords()
    {
        var filtered = _index.Items.Where(MatchesFilter).ToList();
        if (owner.IsFavoritesPage || owner.SortMode != HistorySortMode.RecentCopy)
            filtered.Sort(CompareVisible);
        _visible.ReplaceWith(filtered);
        owner.RefreshHistorySummary();
        if (owner.SortMode == HistorySortMode.Content && HasMissingContentSortRanks())
            ScheduleContentSortRefresh();
    }

    private int CompareVisible(RecordViewModel left, RecordViewModel right)
    {
        var sort = owner.SortMode;
        var content = sort == HistorySortMode.Content;
        return HistoryOrdering.Compare(
            left.Record, content ? left.SortText : null, content ? RankOf(left) : null,
            right.Record, content ? right.SortText : null, content ? RankOf(right) : null,
            sort, pinnedFirst: owner.IsFavoritesPage);
    }

    private bool NeedsContentRank(RecordViewModel item) => owner.Settings.RecentSort == HistorySortMode.Content
        || (item.Record.IsFavorite && owner.Settings.FavoriteSort == HistorySortMode.Content);

    private ContentSortRank? RankOf(RecordViewModel item) =>
        _contentSortRanks.TryGetValue(item.Id, out var rank) ? rank : null;

    private List<List<RecordViewModel>> CollectContentSortBuckets()
    {
        var groups = new Dictionary<string, List<RecordViewModel>>(StringComparer.CurrentCultureIgnoreCase);
        foreach (var item in _index.Items)
        {
            if (!NeedsContentRank(item) || item.ContentSortBucketKey is not { } key) continue;
            if (!groups.TryGetValue(key, out var group)) groups[key] = group = [];
            group.Add(item);
        }
        var tied = new List<List<RecordViewModel>>();
        foreach (var group in groups.Values)
            if (group.Count > 1 && group.Any(item => item.IsSortTextTruncated))
                tied.Add(group);
        return tied;
    }

    private bool HasMissingContentSortRanks()
    {
        foreach (var bucket in CollectContentSortBuckets())
        {
            if (!_contentSortRanks.TryGetValue(bucket[0].Id, out var first)) return true;
            for (var i = 1; i < bucket.Count; i++)
                if (!_contentSortRanks.TryGetValue(bucket[i].Id, out var rank) || rank.Bucket != first.Bucket)
                    return true;
        }
        return false;
    }

    private void ScheduleContentSortRefresh()
    {
        CancelSortRefresh();
        _sortRankCancellation = new CancellationTokenSource();
        _ = RefreshContentSortInBackgroundAsync(_sortRankCancellation.Token);
    }

    private async Task RefreshContentSortInBackgroundAsync(CancellationToken token)
    {
        try
        {
            var changed = await RefreshContentSortRanksAsync(token);
            if (!token.IsCancellationRequested && changed && owner.SortMode == HistorySortMode.Content)
                UpdateVisibleRecords();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { owner.ReportError(ex); }
    }

    private async Task<bool> RefreshContentSortRanksAsync(CancellationToken token = default)
    {
        if (owner.Settings.FavoriteSort != HistorySortMode.Content && owner.Settings.RecentSort != HistorySortMode.Content)
        {
            var hadRanks = _contentSortRanks.Count > 0;
            _contentSortRanks.Clear();
            return hadRanks;
        }

        var buckets = CollectContentSortBuckets();
        if (buckets.Count == 0)
        {
            var hadRanks = _contentSortRanks.Count > 0;
            _contentSortRanks.Clear();
            return hadRanks;
        }

        var idsToLoad = buckets
            .SelectMany(bucket => bucket)
            .Where(item => item.IsSortTextTruncated)
            .Select(item => item.Id)
            .ToList();
        var version = _index.Version;
        var texts = await owner.Store.LoadTextsAsync(idsToLoad, token);
        if (token.IsCancellationRequested || version != _index.Version) return false;

        var resolvedBuckets = new List<IReadOnlyList<(string Id, string Text)>>(buckets.Count);
        foreach (var bucket in buckets)
        {
            var entries = new List<(string Id, string Text)>(bucket.Count);
            foreach (var item in bucket)
            {
                var fullText = item.IsSortTextTruncated && texts.TryGetValue(item.Id, out var loaded) && loaded is not null
                    ? loaded.TrimStart()
                    : item.SortText ?? "";
                entries.Add((item.Id, fullText));
            }
            resolvedBuckets.Add(entries);
        }

        var next = HistoryOrdering.BuildContentSortRanks(resolvedBuckets);
        var changed = !RanksEqual(_contentSortRanks, next);
        _contentSortRanks = next;
        return changed;
    }

    private static bool RanksEqual(Dictionary<string, ContentSortRank> left, Dictionary<string, ContentSortRank> right)
    {
        if (left.Count != right.Count) return false;
        foreach (var (id, rank) in left)
            if (!right.TryGetValue(id, out var other) || other != rank)
                return false;
        return true;
    }

    private bool MatchesFilter(RecordViewModel item) => HistorySearch.Includes(item.Record, item.WebLink is not null,
        (HistoryFilterKind)owner.TypeFilter, owner.IsFavoritesPage, AppliedSearch.Length == 0 ? null : _matches);

    private sealed class HistoryRecords : ObservableCollection<RecordViewModel>
    {
        public void ReplaceWith(List<RecordViewModel> records)
        {
            if (this.SequenceEqual(records)) return;
            CheckReentrancy();
            var countChanged = Count != records.Count;
            Items.Clear();
            foreach (var record in records) Items.Add(record);
            if (countChanged) OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
    }
}
