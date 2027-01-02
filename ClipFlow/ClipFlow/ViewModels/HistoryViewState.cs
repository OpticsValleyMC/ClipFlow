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
    // Merge committed changes into an in-flight read snapshot instead of restarting a
    // full scan on every copy. Values are bounded match previews; null means removed.
    private Dictionary<string, string?>? _searchUpdates;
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
#if DEBUG
    internal Func<Task>? BeforeSortRankCommitForTest { get; set; }
    internal Func<IReadOnlyList<string>, CancellationToken, Task<Dictionary<string, string?>>>? LoadTextsOverrideForTest { get; set; }
    internal int StaleSortRetryCountForTest { get; private set; }
    internal long IndexVersionForTest => _index.Version;
    internal int IndexCountForTest => _index.Items.Count;
    internal void ClearContentSortRanksForTest() => _contentSortRanks.Clear();
#endif

    public async Task ReloadAsync(HistoryChange? pendingChange = null)
    {
        CancelPendingWork();
        var revision = owner.Store.Revision;
        var records = await owner.Store.LoadHistoryIndexAsync();
        owner.ClearDeferredCopyMoves();
        _index.Replace(records, revision, preview => new RecordViewModel(preview, owner), (item, preview) => item.Update(preview));
        if (AppliedSearch.Length > 0)
        {
            foreach (var id in _matches.Keys.Where(id => _index.Find(id) is null).ToArray())
                _matches.Remove(id);
            if (pendingChange?.Updated is { } updated && _index.Find(updated.Id) is not null)
                UpdateSearchMatch(updated);
        }
        CancelSortRefresh();
        var sortRanksFailed = false;
        try
        {
            if (await RefreshContentSortRanksAsync(owner.ShutdownToken) == SortRankRefreshResult.Canceled)
            {
                _contentSortRanks.Clear();
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _contentSortRanks.Clear();
            if (owner.ShutdownToken.IsCancellationRequested) return;
            owner.ReportError(ex);
            sortRanksFailed = true;
        }
        if (owner.Search.Length > 0 && owner.IsReady)
            UpdateVisibleRecords(scheduleSortRefresh: false);
        Filter(refreshSearch: true, scheduleSortRefresh: !sortRanksFailed);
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
            CancelPendingWork();
            _contentSortRanks.Clear();
            _index.Replace([], change.Revision);
            ApplySearch(owner.Search, new Dictionary<string, string>(StringComparer.Ordinal));
        }
        else if (_index.Revision != change.PreviousRevision || owner.Store.Revision != change.Revision)
        {
            try { await ReloadAsync(change); }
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
        foreach (var id in ids)
        {
            _matches.Remove(id);
            if (_searchUpdates is not null) _searchUpdates[id] = null;
        }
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
                CancelSortRefresh();
                try
                {
                    var result = await RefreshContentSortRanksAsync(owner.ShutdownToken);
                    if (result == SortRankRefreshResult.Changed && owner.SortMode == HistorySortMode.Content) UpdateVisibleRecords();
                    else if (result == SortRankRefreshResult.Stale && owner.SortMode == HistorySortMode.Content && HasMissingContentSortRanks())
                        ScheduleContentSortRefresh();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    _contentSortRanks.Clear();
                    if (owner.ShutdownToken.IsCancellationRequested) return;
                    owner.ReportError(ex);
                    if (owner.SortMode == HistorySortMode.Content) UpdateVisibleRecords(scheduleSortRefresh: false);
                }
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

        UpdateSearchMatch(change.Updated);
        var item = _index.Upsert(preview, p => new RecordViewModel(p, owner), (current, p) => current.Update(p));
        if (removedRanked || _contentSortRanks.ContainsKey(item.Id)
            || (NeedsContentRank(item) && HasCollidingContentSortBucket(item)))
        {
            CancelSortRefresh();
            try
            {
                var result = await RefreshContentSortRanksAsync(owner.ShutdownToken);
                if (result == SortRankRefreshResult.Canceled)
                {
                    if (owner.ShutdownToken.IsCancellationRequested) return;
                }
                else if (result == SortRankRefreshResult.Changed && owner.SortMode == HistorySortMode.Content)
                {
                    UpdateVisibleRecords();
                    return;
                }
                else if (result == SortRankRefreshResult.Stale && owner.SortMode == HistorySortMode.Content && HasMissingContentSortRanks())
                    ScheduleContentSortRefresh();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                _contentSortRanks.Clear();
                if (owner.ShutdownToken.IsCancellationRequested) return;
                owner.ReportError(ex);
                if (owner.SortMode == HistorySortMode.Content)
                {
                    UpdateVisibleRecords(scheduleSortRefresh: false);
                    return;
                }
            }
        }
        if (!MatchesFilter(item)) { Records.Remove(item); return; }

        var from = Records.IndexOf(item);
        var index = _index.InsertionIndex(Records, item, CompareVisible, from);
        if (from < 0) Records.Insert(index, item);
        else if (from != index) Records.Move(from, index);
    }

    private void UpdateSearchMatch(ClipboardRecord? updated)
    {
        if (updated?.Text is not { } fullText) return;
        string? MatchPreview(string query)
        {
            var match = HistorySearch.Match(updated, query);
            return match < 0 ? null : TextPreview.Create(fullText, match);
        }
        if (AppliedSearch.Length > 0)
        {
            if (MatchPreview(AppliedSearch) is { } match) _matches[updated.Id] = match;
            else _matches.Remove(updated.Id);
        }
        if (_searchUpdates is not null)
            _searchUpdates[updated.Id] = owner.Search == AppliedSearch ? _matches.GetValueOrDefault(updated.Id) : MatchPreview(owner.Search);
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

    public void Filter(bool debounce = false, bool refreshSearch = false, bool scheduleSortRefresh = true)
    {
        CancelSearch();
        if (owner.Search.Length == 0 || !owner.IsReady)
            ApplySearch("", new Dictionary<string, string>(StringComparer.Ordinal), scheduleSortRefresh);
        else if (!refreshSearch && owner.Search == AppliedSearch)
            UpdateVisibleRecords(scheduleSortRefresh);
        else if (!owner.ShutdownToken.IsCancellationRequested)
        {
            _searchCancellation = CancellationTokenSource.CreateLinkedTokenSource(owner.ShutdownToken);
            _ = SearchAsync(owner.Search, debounce, _searchCancellation.Token, scheduleSortRefresh);
        }
    }

    private async Task SearchAsync(string query, bool debounce, CancellationToken token, bool scheduleSortRefresh = true)
    {
        try
        {
            if (debounce) await Task.Delay(150, token);
            token.ThrowIfCancellationRequested();
            var updates = _searchUpdates = new Dictionary<string, string?>(StringComparer.Ordinal);
            var matches = await owner.Store.SearchIndexAsync(query, token);
            token.ThrowIfCancellationRequested();
            foreach (var (id, preview) in updates)
            {
                if (preview is null) matches.Remove(id);
                else matches[id] = preview;
            }
            ApplySearch(query, matches, scheduleSortRefresh);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (owner.ShutdownToken.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { owner.ReportError(ex); }
        finally { if (!token.IsCancellationRequested) _searchUpdates = null; }
    }

    public void CancelSearch()
    {
        _searchCancellation?.Cancel();
        _searchCancellation?.Dispose();
        _searchCancellation = null;
        _searchUpdates = null;
    }

    public void CancelPendingWork()
    {
        CancelSearch();
        CancelSortRefresh();
    }

    private void CancelSortRefresh()
    {
        var cts = _sortRankCancellation;
        _sortRankCancellation = null;
        if (cts is null) return;
        cts.Cancel();
        cts.Dispose();
    }

    public async Task RefreshContentSortAsync()
    {
        CancelSortRefresh();
        try
        {
            if (await RefreshContentSortRanksAsync(owner.ShutdownToken) == SortRankRefreshResult.Canceled) return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _contentSortRanks.Clear();
            if (owner.ShutdownToken.IsCancellationRequested) return;
            owner.ReportError(ex);
            Filter(scheduleSortRefresh: false);
            return;
        }
        Filter();
    }

    public async Task RefreshLanguageAsync()
    {
        foreach (var item in _index.Items) item.RefreshLanguage();
        CancelSortRefresh();
        try
        {
            if (await RefreshContentSortRanksAsync(owner.ShutdownToken) == SortRankRefreshResult.Canceled) return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _contentSortRanks.Clear();
            if (owner.ShutdownToken.IsCancellationRequested) return;
            owner.ReportError(ex);
            if (owner.SortMode == HistorySortMode.Content) Filter(scheduleSortRefresh: false);
            return;
        }
        if (owner.SortMode == HistorySortMode.Content) Filter();
    }

    private void ApplySearch(string query, Dictionary<string, string> matches, bool scheduleSortRefresh = true)
    {
        var refreshPreviews = query.Length > 0 || AppliedSearch.Length > 0;
        AppliedSearch = query;
        _matches = matches;
        UpdateVisibleRecords(scheduleSortRefresh);
        if (refreshPreviews) owner.NotifySearchApplied();
    }

    private void UpdateVisibleRecords(bool scheduleSortRefresh = true)
    {
        var filtered = _index.Items.Where(MatchesFilter).ToList();
        if (!owner.IsFavoritesPage && owner.SortMode == HistorySortMode.OldestCopy)
            filtered.Reverse(); // The recent index is already descending on both time and ID.
        else if (owner.IsFavoritesPage || owner.SortMode == HistorySortMode.Content)
            filtered.Sort(CompareVisible);
        _visible.ReplaceWith(filtered);
        owner.RefreshHistorySummary();
        if (scheduleSortRefresh && owner.SortMode == HistorySortMode.Content && HasMissingContentSortRanks())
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

    private bool HasCollidingContentSortBucket(RecordViewModel item)
    {
        if (item.ContentSortBucketKey is not { } key) return false;
        var comparer = StringComparer.CurrentCultureIgnoreCase;
        foreach (var other in _index.Items)
        {
            if (ReferenceEquals(other, item) || !NeedsContentRank(other)) continue;
            if (!item.IsSortTextTruncated && !other.IsSortTextTruncated) continue;
            if (other.ContentSortBucketKey is { } otherKey && comparer.Equals(key, otherKey))
                return true;
        }
        return false;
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
        if (_sortRankCancellation is not null || owner.ShutdownToken.IsCancellationRequested) return;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(owner.ShutdownToken);
        _sortRankCancellation = cts;
        _ = RefreshContentSortInBackgroundAsync(cts, cts.Token);
    }

    private enum SortRankRefreshResult { Unchanged, Changed, Stale, Canceled }

    private async Task RefreshContentSortInBackgroundAsync(CancellationTokenSource cts, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested && owner.SortMode == HistorySortMode.Content)
            {
                var result = await RefreshContentSortRanksAsync(token);
                if (token.IsCancellationRequested || result == SortRankRefreshResult.Canceled) return;
                if (result == SortRankRefreshResult.Stale)
                {
                    if (!HasMissingContentSortRanks()) return;
#if DEBUG
                    StaleSortRetryCountForTest++;
#endif
                    continue;
                }
                if (result == SortRankRefreshResult.Changed && owner.SortMode == HistorySortMode.Content)
                    UpdateVisibleRecords();
                return;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (owner.ShutdownToken.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { owner.ReportError(ex); }
        finally
        {
            if (ReferenceEquals(_sortRankCancellation, cts))
            {
                _sortRankCancellation = null;
                cts.Dispose();
            }
        }
    }

    private async Task<SortRankRefreshResult> RefreshContentSortRanksAsync(CancellationToken token)
    {
        if (token.IsCancellationRequested) return SortRankRefreshResult.Canceled;
        if (owner.Settings.FavoriteSort != HistorySortMode.Content && owner.Settings.RecentSort != HistorySortMode.Content)
        {
            var hadRanks = _contentSortRanks.Count > 0;
            _contentSortRanks.Clear();
            return hadRanks ? SortRankRefreshResult.Changed : SortRankRefreshResult.Unchanged;
        }

        var buckets = CollectContentSortBuckets();
        if (buckets.Count == 0)
        {
            var hadRanks = _contentSortRanks.Count > 0;
            _contentSortRanks.Clear();
            return hadRanks ? SortRankRefreshResult.Changed : SortRankRefreshResult.Unchanged;
        }

        // Do not hand mutable view models to a worker. Resolve large tied texts and
        // culture-sensitive comparisons away from the dispatcher, then check the version.
        var snapshot = buckets.Select(bucket => bucket.Select(item =>
            (item.Id, item.IsSortTextTruncated, item.SortText)).ToArray()).ToArray();
        var version = _index.Version;
#if DEBUG
        var loadTextsOverride = LoadTextsOverrideForTest;
        var beforeCommit = BeforeSortRankCommitForTest;
#endif
        Dictionary<string, ContentSortRank> next;
        try
        {
            next = await Task.Run(async () =>
            {
                var ranks = new Dictionary<string, ContentSortRank>(StringComparer.Ordinal);
                var bucketId = 0;
                foreach (var bucket in snapshot)
                {
                    token.ThrowIfCancellationRequested();
                    var ids = bucket.Where(item => item.IsSortTextTruncated).Select(item => item.Id).ToArray();
#if DEBUG
                    var texts = loadTextsOverride is not null
                        ? await loadTextsOverride(ids, token).ConfigureAwait(false)
                        : await owner.Store.LoadTextsAsync(ids, token).ConfigureAwait(false);
#else
                    var texts = await owner.Store.LoadTextsAsync(ids, token).ConfigureAwait(false);
#endif
                    token.ThrowIfCancellationRequested();
                    var resolved = bucket.Select(item => (item.Id,
                        item.IsSortTextTruncated && texts.TryGetValue(item.Id, out var text) && text is not null
                            ? text.TrimStart() : item.SortText!)).ToArray();
                    bucketId++;
                    foreach (var (id, rank) in HistoryOrdering.BuildContentSortRanks([resolved]))
                        ranks[id] = new ContentSortRank(bucketId, rank.Rank);
                }
                token.ThrowIfCancellationRequested();
#if DEBUG
                if (beforeCommit is not null) await beforeCommit().ConfigureAwait(false);
#endif
                return ranks;
            }, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return SortRankRefreshResult.Canceled;
        }
        catch (ObjectDisposedException) when (owner.ShutdownToken.IsCancellationRequested)
        {
            return SortRankRefreshResult.Canceled;
        }
        if (token.IsCancellationRequested) return SortRankRefreshResult.Canceled;
        if (version != _index.Version) return SortRankRefreshResult.Stale;
        var changed = !RanksEqual(_contentSortRanks, next);
        _contentSortRanks = next;
        return changed ? SortRankRefreshResult.Changed : SortRankRefreshResult.Unchanged;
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
