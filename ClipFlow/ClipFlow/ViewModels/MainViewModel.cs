using static ClipFlow.Core.LocalizedStrings;
using ClipFlow.Core;
using ClipFlow.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Collections.ObjectModel;

namespace ClipFlow.ViewModels;

public sealed class MainViewModel : ObservableObject, IDisposable
{
    public HistoryStore Store { get; }
    private readonly ClipboardService _clipboard;
    private readonly DispatcherQueueTimer _cleanupTimer;
    private readonly SemaphoreSlim _operations = new(1, 1);
    private List<RecordViewModel> _all = [];
    private Dictionary<string, RecordViewModel> _byId = [];
    private readonly Dictionary<string, long> _pendingCopyMoves = [];
    private long _copyNumber;
    private long _allRevision = -1;
    private HistoryPage? _recentPage;
    private bool _shuttingDown, _cleanupReported;
    internal event Action<HistoryChange>? HistoryChanged;
#if DEBUG
    internal int CaptureGeneration => _clipboard.CaptureGeneration;
    internal Task SaveCaptureForTestAsync(ClipboardCapture capture)
    {
        var generation = CaptureGeneration;
        return SaveCaptureAsync(capture, () => CaptureGeneration == generation, CancellationToken.None);
    }
    internal Task CopyForTestAsync(RecordViewModel item, bool copied) => CopyHistoryItemAsync(item, () => Task.FromResult(copied));
#endif
    public ObservableCollection<RecordViewModel> Records { get; } = [];
    public AppSettings Settings { get; private set; } = new();
    public event Action<ThemeMode>? ThemeChanged;
    public event Action<AppSettings>? AppearanceChanged;
    public Func<uint, uint, bool>? RegisterShortcut { get; set; }
    public string ShortcutLabel => HotkeyService.Label(Settings.HotkeyModifiers, Settings.HotkeyKey);
    internal bool HasShortcutConflict { get; private set; }
    public string ShortcutStatus => HasShortcutConflict ? L("ShortcutConflict") : "";
    public Visibility ShortcutStatusVisibility => HasShortcutConflict ? Visibility.Visible : Visibility.Collapsed;
    internal void SetShortcutConflict(bool conflict)
    {
        if (HasShortcutConflict == conflict) return;
        HasShortcutConflict = conflict;
        Raise(nameof(ShortcutStatus)); Raise(nameof(ShortcutStatusVisibility));
    }
    internal static string ShortcutErrorMessage(Exception error) => error is ShortcutException rejected
        ? L(rejected.ResourceKey) : L("OperationFailedStorage");

    private sealed class ShortcutException(string resourceKey) : InvalidOperationException(L(resourceKey))
    {
        internal string ResourceKey { get; } = resourceKey;
    }
    public async Task ChangeShortcutAsync(uint modifiers, uint key)
    {
        if (modifiers == 2 && key == 0x56) throw new ShortcutException("StandardPasteShortcut");
        if (RegisterShortcut?.Invoke(modifiers, key) != true) throw new ShortcutException("ShortcutUnavailable");
        var previous = Settings;
        try
        {
            await UpdateSettingsAsync(Settings with { HotkeyModifiers = modifiers, HotkeyKey = key });
            SetShortcutConflict(false);
        }
        catch { RegisterShortcut(previous.HotkeyModifiers, previous.HotkeyKey); Settings = previous; SettingsChanged(); throw; }
    }
    public StartupService Startup { get; } = new();
    private StartupSnapshot _startup = new(false, false, "ReadingStartup");
    private int _startupOperations;
    private Task? _startupRefresh;
    public bool StartupEnabled
    {
        get => _startup.Enabled;
        set { if (value != _startup.Enabled && CanChangeStartup) _ = ApplyStartupFromBindingAsync(value); }
    }
    public bool CanChangeStartup => _startupOperations == 0 && _startup.CanChange;
    public string StartupDescription => _startup.Description;
    internal StartupSnapshot StartupStatus => _startup;
    internal event Action? LanguageChanged;
    public event Action<string, bool>? Notice;
    public Func<RecordViewModel, Task>? DetailRequested { get; set; }
    public Func<bool, Task<bool>>? ConfirmClear { get; set; }
    private string _page = "recent", _search = "";
    private int _typeFilter;
    private bool _ready;
    public bool IsReady
    {
        get => _ready;
        private set
        {
            Set(ref _ready, value); Raise(nameof(RetryVisibility));
            RaiseRecordingStatus(); Raise(nameof(CanClearHistory));
            Raise(nameof(CanChangeLanguage));
        }
    }
    public Visibility RetryVisibility => IsReady ? Visibility.Collapsed : Visibility.Visible;
    public string PageTitle => _page switch { "favorites" => L("Favorites"), "settings" => L("Settings"), _ => L("Recent") };
    public Visibility HistoryVisibility => _page == "settings" ? Visibility.Collapsed : Visibility.Visible;
    public Visibility SettingsVisibility => _page == "settings" ? Visibility.Visible : Visibility.Collapsed;
    public Visibility EmptyVisibility => Records.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public string EmptyTitle => !IsReady ? L("PreparingHistory") : Search.Length > 0 || _typeFilter != 0 ? L("NoMatches") : _page == "favorites" ? L("FirstFavorite") : L("StartByCopying");
    public string EmptyDescription => !IsReady ? L("RetryHelp") : Search.Length > 0 || _typeFilter != 0 ? L("SearchHelp") : _page == "favorites" ? L("FavoriteHelp") : L("FirstCopyHelp");
    public string CountLabel => L("CountFormat", Records.Count);
    public string AboutVersion => AppInfo.AboutVersion;
    public string AboutAuthor => AppInfo.AboutAuthor;
    public string SearchPlaceholder => _page == "favorites" ? L("SearchFavorites") : L("SearchHistory");
    public bool ShowRecordingBanner => IsReady && !RecordingEnabled;
    public Visibility RecordingDotVisibility => RecordingEnabled ? Visibility.Visible : Visibility.Collapsed;
    public string RecordingButton => !IsReady ? L("RecordingUnavailable") : Settings.RecordingEnabled ? L("PauseRecording") : L("ResumeRecording");
    public bool CanClearHistory => IsReady && _all.Count > 0;
    public Visibility ClearHistoryVisibility => _page == "recent" ? Visibility.Visible : Visibility.Collapsed;
    public string Search { get => _search; set { if (Set(ref _search, value)) Filter(); } }
    public int TypeFilter { get => _typeFilter; set { if (value is >= 0 and <= 4 && Set(ref _typeFilter, value)) Filter(); } }
    public HistoryLayout Layout => Settings.Layout;
    public Task ChangeLayoutAsync(HistoryLayout layout)
    {
        if (!IsReady || layout == Settings.Layout) return Task.CompletedTask;
        Settings = Settings with { Layout = layout };
        Raise(nameof(Layout));
        return ExclusiveAsync(() => Store.SaveLayoutAsync(layout));
    }
    public int ThemeIndex { get => (int)Settings.Theme; set { if (value is >= 0 and <= 2 && value != ThemeIndex) _ = ApplySettingsFromBindingAsync(Settings with { Theme = (ThemeMode)value }); } }
    public int BackdropIndex { get => (int)Settings.Backdrop; set { if (value is >= 0 and <= 3 && value != BackdropIndex) _ = ApplySettingsFromBindingAsync(Settings with { Backdrop = (BackdropLevel)value }); } }
    public int FavoriteSortIndex { get => (int)Settings.FavoriteSort; set { if (value is >= 0 and <= 2 && value != FavoriteSortIndex) _ = ChangeSortAsync((FavoriteSortMode)value); } }
    private bool _changingLanguage;
    public int LanguageIndex => (int)Settings.Language;
    public bool CanChangeLanguage => IsReady && !_changingLanguage;
    public Visibility FavoritesVisibility => _page == "favorites" ? Visibility.Visible : Visibility.Collapsed;
    public bool IsFavoritesPage => _page == "favorites";
    public bool RecordingEnabled { get => IsReady && Settings.RecordingEnabled; set { if (IsReady && value != Settings.RecordingEnabled) _ = ApplySettingsFromBindingAsync(Settings with { RecordingEnabled = value }); } }
    public int HistoryLimit => Settings.HistoryLimit;
    public double HistoryLimitValue { get => Settings.HistoryLimit; set { if (double.IsFinite(value) && value != Settings.HistoryLimit) _ = ApplySettingsFromBindingAsync(Settings with { HistoryLimit = (int)Math.Clamp(value, 10, 10000) }); } }
    public AsyncCommand ToggleRecordingCommand { get; }
    public AsyncCommand ClearHistoryCommand { get; }
    public AsyncCommand ClearDataCommand { get; }
    public AsyncCommand RetryCommand { get; }

    public MainViewModel(DispatcherQueue dispatcher, string? dataRoot = null)
    {
        Store = new HistoryStore(dataRoot ?? LocalDataPath.GetRoot());
        _clipboard = new ClipboardService(dispatcher, SaveCaptureAsync);
        _clipboard.Notice += message => Notice?.Invoke(message, false);
        _cleanupTimer = dispatcher.CreateTimer();
        _cleanupTimer.Interval = TimeSpan.FromSeconds(30);
        _cleanupTimer.IsRepeating = false;
        _cleanupTimer.Tick += RetryPendingCleanup;
        ToggleRecordingCommand = new AsyncCommand(() => UpdateSettingsAsync(Settings with { RecordingEnabled = !Settings.RecordingEnabled }), ReportError);
        ClearHistoryCommand = new AsyncCommand(() => ClearAsync(false), ReportError);
        ClearDataCommand = new AsyncCommand(() => ClearAsync(true), ReportError);
        RetryCommand = new AsyncCommand(InitializeAsync, ReportError);
    }
    private Task ExclusiveAsync(Func<Task> operation) => ExclusiveAsync(async () =>
    {
        await operation();
        return true;
    });

    private async Task<T> ExclusiveAsync<T>(Func<Task<T>> operation)
    {
        await _operations.WaitAsync();
        try { return await operation(); } finally { _operations.Release(); }
    }
    public async Task InitializeAsync()
    {
        try
        {
            await ExclusiveAsync(async () =>
            {
                await Store.InitializeAsync();
                Settings = await Store.LoadSettingsAsync();
                await Store.SaveSettingsAsync(Settings, enforceHistoryLimit: true);
                IsReady = true; SettingsChanged();
                await ReloadAsync();
                _clipboard.Start(Settings.RecordingEnabled);
                ReportPendingCleanup();
            });
        }
        catch (Exception ex) { IsReady = false; _clipboard.SetEnabled(false); Filter(); ReportError(ex); }
    }
    public void Navigate(string page)
    {
        _page = page is "favorites" or "settings" ? page : "recent"; _typeFilter = 0; _search = "";
        foreach (var property in new[] { nameof(PageTitle), nameof(HistoryVisibility), nameof(SettingsVisibility), nameof(ClearHistoryVisibility), nameof(SearchPlaceholder), nameof(Search), nameof(TypeFilter), nameof(FavoritesVisibility) }) Raise(property);
        Filter();
    }
    private async Task SaveCaptureAsync(ClipboardCapture capture, Func<bool> isCurrent, CancellationToken token)
    {
        bool CanSave() => isCurrent() && IsReady && Settings.RecordingEnabled;
        var content = capture.Content;
        if (capture.EncodeImage is { } encode)
        {
            try
            {
                var reused = await ExclusiveAsync(async () =>
                {
                    if (!CanSave()) return false;
                    var change = await Store.TryReuseImageAsync(content.Hash, Settings.HistoryLimit, token, content.Formats?.Image);
                    if (change is null) return false;
                    await ApplyHistoryChangeAsync(change);
                    ReportPendingCleanup();
                    return true;
                });
                if (reused || !CanSave()) return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { ReportError(ex); return; }

            content = (await Task.Run(() => encode(token), token)) with { Formats = content.Formats };
        }
        await ExclusiveAsync(async () =>
        {
            if (!CanSave()) return;
            token.ThrowIfCancellationRequested();
            try { await ApplyHistoryChangeAsync(await Store.SaveChangeAsync(content, Settings.HistoryLimit)); }
            catch (Exception ex) { ReportError(ex); }
            ReportPendingCleanup();
        });
    }

    private async Task ReloadAsync()
    {
        var revision = Store.Revision;
        var records = await Store.LoadHistoryIndexAsync();
        _all = records.Select(r =>
        {
            if (_byId.TryGetValue(r.Id, out var vm))
            {
                if (vm.Record != r) vm.Update(r);
                return vm;
            }
            return new RecordViewModel(r, this);
        }).ToList();
        _byId = _all.ToDictionary(item => item.Id);
        _allRevision = revision;
        _recentPage = null;
        Filter();
    }

    private async Task ApplyHistoryChangeAsync(HistoryChange change)
    {
        var synchronized = true;
        if (change.Cleared)
        {
            _pendingCopyMoves.Clear();
            _all.Clear();
            _byId.Clear();
            Records.Clear();
        }
        else if (_allRevision != change.PreviousRevision || Store.Revision != change.Revision)
        {
            try { await ReloadAsync(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                synchronized = false;
                _allRevision = -1;
                ApplyRecordChanges(change);
                Notice?.Invoke(L("HistoryLoadFailed"), true);
            }
        }
        else if (change.Revision != change.PreviousRevision)
        {
            ApplyRecordChanges(change);
        }

        if (change.Revision == change.PreviousRevision && !change.Cleared) return;
        if (synchronized && Store.Revision == change.Revision) _allRevision = change.Revision;
        _recentPage = null;
        RefreshHistorySummary();
        HistoryChanged?.Invoke(change);
    }

    private void ApplyRecordChanges(HistoryChange change)
    {
        RemoveRecords(change.RemovedIds);
        if (change.Updated is { } updated) UpsertRecord(updated);
    }

    private void RemoveRecords(IReadOnlyList<string> ids)
    {
        if (ids.Count == 0) return;
        foreach (var id in ids) _pendingCopyMoves.Remove(id);
        if (ids.Count == 1)
        {
            if (!_byId.Remove(ids[0], out var item)) return;
            _all.Remove(item);
            Records.Remove(item);
            return;
        }
        var removed = ids.ToHashSet(StringComparer.Ordinal);
        _all.RemoveAll(item => removed.Contains(item.Id));
        foreach (var id in ids) _byId.Remove(id);
        for (var index = Records.Count - 1; index >= 0; index--)
            if (removed.Contains(Records[index].Id)) Records.RemoveAt(index);
    }

    private void UpsertRecord(ClipboardRecord record)
    {
        if (record.Kind is not (ContentKind.Files or ContentKind.Image) && record.Formats is not null) record = record with { Formats = null };
        if (_byId.TryGetValue(record.Id, out var existing))
        {
            var moved = existing.Record.CopiedAt != record.CopiedAt;
            if (moved) _all.Remove(existing);
            existing.Update(record);
            if (moved) _all.Insert(InsertionIndex(_all, existing, favorites: false), existing);
        }
        else
        {
            existing = new RecordViewModel(record, this);
            _byId.Add(record.Id, existing);
            _all.Insert(InsertionIndex(_all, existing, favorites: false), existing);
        }

        if (MatchesFilter(existing))
        {
            var from = Records.IndexOf(existing);
            var index = InsertionIndex(Records, existing, IsFavoritesPage, from);
            if (from < 0) Records.Insert(index, existing);
            else if (from != index) Records.Move(from, index);
        }
        else Records.Remove(existing);
    }

    private int InsertionIndex(IList<RecordViewModel> items, RecordViewModel item, bool favorites, int skip = -1)
    {
        var low = 0;
        var high = items.Count - (skip >= 0 ? 1 : 0);
        while (low < high)
        {
            var middle = (low + high) / 2;
            var other = items[skip >= 0 && middle >= skip ? middle + 1 : middle].Record;
            var order = favorites ? FavoriteOrdering.Compare(other, item.Record, Settings.FavoriteSort)
                : ClipboardRecord.CompareRecent(other, item.Record);
            if (order < 0) low = middle + 1;
            else high = middle;
        }
        return low;
    }
    internal HistoryPage? GetCachedRecentPage()
    {
        var revision = Store.Revision;
        if (_recentPage?.Revision == revision) return _recentPage;
        _recentPage = null;
        if (_allRevision != revision) return null;

        var items = _all.Take(HistoryPage.Size).Select(item => HistoryPreview.FromRecord(item.Record)).ToArray();
        var next = _all.Count > HistoryPage.Size ? HistoryCursor.FromRecord(items[^1].Metadata) : null;
        return _recentPage = new HistoryPage(items, next, revision);
    }
    internal async Task<HistoryPage> LoadQuickPageAsync(string query, bool favoritesOnly, HistoryCursor? after, CancellationToken token)
    {
        var recent = query.Length == 0 && !favoritesOnly && after is null;
        if (recent && GetCachedRecentPage() is { } cached) return cached;
        var page = await Store.LoadPageAsync(query, favoritesOnly, after, token);
        if (recent && !token.IsCancellationRequested && page.Revision == Store.Revision) _recentPage = page;
        return page;
    }
    private void Filter(bool refreshItems = true)
    {
        if (refreshItems)
            foreach (var item in _all) item.RefreshPage();
        var filtered = _all.Where(MatchesFilter).ToList();
        if (IsFavoritesPage)
            filtered.Sort((left, right) => FavoriteOrdering.Compare(left.Record, right.Record, Settings.FavoriteSort));
        var ids = filtered.Select(r => r.Id).ToHashSet();
        for (var i = Records.Count - 1; i >= 0; i--) if (!ids.Contains(Records[i].Id)) Records.RemoveAt(i);
        for (var i = 0; i < filtered.Count; i++)
        {
            if (i < Records.Count && Records[i].Id == filtered[i].Id) continue;
            var from = Records.IndexOf(filtered[i]);
            if (from >= 0) Records.Move(from, i); else Records.Insert(i, filtered[i]);
        }
        RefreshHistorySummary();
    }

    private bool MatchesFilter(RecordViewModel record) => (!IsFavoritesPage || record.Record.IsFavorite)
        && (_typeFilter switch
        {
            1 => record.DisplayKind == ContentKind.Text,
            2 => record.Record.Kind == ContentKind.Image,
            3 => record.Record.Kind == ContentKind.Files,
            4 => record.DisplayKind == ContentKind.Link,
            _ => true
        })
        && (Search.Length == 0 || record.Record.Text?.Contains(Search, StringComparison.OrdinalIgnoreCase) == true);

    private void RefreshHistorySummary()
    {
        Raise(nameof(EmptyVisibility)); Raise(nameof(EmptyTitle)); Raise(nameof(EmptyDescription)); Raise(nameof(CountLabel));
        Raise(nameof(CanClearHistory));
    }
    public Task CopyAsync(RecordViewModel item) => CopyHistoryItemAsync(item, () => CopyRecordAsync(item.Id));

    private Task CopyHistoryItemAsync(RecordViewModel item, Func<Task<bool>> copy) => ExclusiveAsync(async () =>
    {
        if (_shuttingDown || !await copy()) return;
        var feedback = item.MarkCopiedAsync();
        if (_byId.TryGetValue(item.Id, out var row) && row != item)
            feedback = Task.WhenAll(feedback, row.MarkCopiedAsync());
        _pendingCopyMoves[item.Id] = ++_copyNumber;
        _ = MoveAfterCopyFeedbackAsync(item.Id, _copyNumber, feedback);
    });

    private async Task MoveAfterCopyFeedbackAsync(string id, long copyNumber, Task feedback)
    {
        try
        {
            await feedback;
            await Task.Delay(300);
            await ExclusiveAsync(async () =>
            {
                if (_shuttingDown || _pendingCopyMoves.GetValueOrDefault(id) != copyNumber) return;
                _pendingCopyMoves.Remove(id);
                await TouchHistoryAsync(id);
            });
        }
        catch (Exception ex) { if (!_shuttingDown) ReportError(ex); }
    }
    internal Task<bool> CopyForPasteAsync(string id, Func<bool> requested) => ExclusiveAsync(() => CopyRecordAsync(id, requested));

    private async Task<bool> CopyRecordAsync(string id, Func<bool>? requested = null)
    {
        if (requested?.Invoke() == false) return false;
        var record = _allRevision == Store.Revision && _byId.TryGetValue(id, out var cached)
            ? cached.Record : await FindRecordAsync(id);
        if (requested?.Invoke() == false) return false;
        return await _clipboard.CopyAsync(record, Store, requested);
    }

    private async Task<ClipboardRecord> FindRecordAsync(string id) =>
        await Store.FindAsync(id) ?? throw new InvalidOperationException(L("CopyFailed"));

    internal async Task RecordPasteCopyAsync(string id)
    {
        if (_shuttingDown) return;
        try
        {
            await ExclusiveAsync(async () =>
            {
                // A pending main-window copy may still be showing feedback.
                if (!_shuttingDown && !_pendingCopyMoves.ContainsKey(id)) await TouchHistoryAsync(id);
            });
        }
        catch (Exception ex) { ReportError(ex); }
    }
    private async Task TouchHistoryAsync(string id)
    {
        await ApplyHistoryChangeAsync(await Store.TouchChangeAsync(id));
        ReportPendingCleanup();
    }
    public Task<HistoryChange> FavoriteAsync(RecordViewModel item) => EditHistoryAsync(() => Store.SetFavoriteAsync(item.Id));
    public Task<HistoryChange> PinAsync(RecordViewModel item) => EditHistoryAsync(() => Store.SetPinnedAsync(item.Id));

    private Task<HistoryChange> EditHistoryAsync(Func<Task<HistoryChange>> edit, string? success = null) => ExclusiveAsync(async () =>
    {
        var change = await edit();
        await ApplyHistoryChangeAsync(change);
        if (success is not null && change.Revision != change.PreviousRevision) Notice?.Invoke(L(success), false);
        ReportPendingCleanup();
        return change;
    });
    private async Task ChangeSortAsync(FavoriteSortMode sort)
    {
        try { await UpdateSettingsAsync(Settings with { FavoriteSort = sort }); }
        catch (Exception ex) { ReportError(ex); }
    }
    public Task RefreshStartupAsync() => _startupRefresh is { IsCompleted: false } pending ? pending : _startupRefresh = RefreshStartupCoreAsync();
    private async Task RefreshStartupCoreAsync()
    {
        _startupOperations++; Raise(nameof(CanChangeStartup));
        try { _startup = await Startup.RefreshAsync(); }
        finally { _startupOperations--; RaiseStartup(); }
    }
    public async Task SetStartupAsync(bool enabled)
    {
        if (!CanChangeStartup) return;
        _startupOperations++; Raise(nameof(CanChangeStartup));
        try { _startup = await Startup.SetEnabledAsync(enabled); }
        finally { _startupOperations--; RaiseStartup(); }
    }
    private void RaiseStartup()
    { Raise(nameof(StartupEnabled)); Raise(nameof(CanChangeStartup)); Raise(nameof(StartupDescription)); }
    private async Task ApplyStartupFromBindingAsync(bool enabled)
    {
        try { await SetStartupAsync(enabled); } catch (Exception ex) { ReportError(ex); }
    }
    private async Task ApplySettingsFromBindingAsync(AppSettings settings)
    {
        try { await UpdateSettingsAsync(settings); } catch (Exception ex) { ReportError(ex); }
    }
    public Task<HistoryChange> DeleteAsync(RecordViewModel item) => EditHistoryAsync(() => Store.DeleteAsync(item.Id), "ItemDeleted");
    public async Task ShowDetailAsync(RecordViewModel item)
    {
        if (DetailRequested is not { } show) return;
        if (item.IsPreview)
            item = new RecordViewModel(await FindRecordAsync(item.Id), this);
        await show(item);
    }
    public async Task ChangeLanguageAsync(AppLanguage language)
    {
        if (!CanChangeLanguage || language == Settings.Language) return;
        _changingLanguage = true;
        Raise(nameof(CanChangeLanguage));
        try
        {
            await ExclusiveAsync(async () =>
            {
                if (!IsReady) return;
                await Store.SaveLanguageAsync(language);
                Settings = Settings with { Language = language };
                ApplyLanguage();
                Raise(nameof(LanguageIndex));
            });
        }
        finally { _changingLanguage = false; Raise(nameof(CanChangeLanguage)); }
    }

    private void ApplyLanguage()
    {
        UiLanguage.Apply(Settings.Language);
        foreach (var record in _all) record.RefreshLanguage();
        if (IsFavoritesPage && Settings.FavoriteSort == FavoriteSortMode.Content) Filter(refreshItems: false);
        foreach (var property in new[] { nameof(PageTitle), nameof(EmptyTitle), nameof(EmptyDescription),
            nameof(CountLabel), nameof(SearchPlaceholder), nameof(RecordingButton),
            nameof(StartupDescription), nameof(AboutVersion), nameof(AboutAuthor), nameof(ShortcutStatus) }) Raise(property);
        LanguageChanged?.Invoke();
    }

    public async Task UpdateSettingsAsync(AppSettings settings)
    {
        if (!IsReady) return;
        var previous = Settings;
        Settings = settings with { Language = Settings.Language, HistoryLimit = Math.Clamp(settings.HistoryLimit, 10, 10000) };
        if (Settings.RecordingEnabled != previous.RecordingEnabled) _clipboard.SetEnabled(Settings.RecordingEnabled);
        if (Settings != previous) SettingsChanged();
        if (IsFavoritesPage && Settings.FavoriteSort != previous.FavoriteSort) Filter(refreshItems: false);
        await EditHistoryAsync(() => Store.SaveSettingsAsync(Settings));
    }
    private void SettingsChanged()
    {
        Raise(nameof(ShortcutLabel));
        foreach (var name in new[] { nameof(ThemeIndex), nameof(BackdropIndex), nameof(FavoriteSortIndex), nameof(LanguageIndex), nameof(HistoryLimit), nameof(HistoryLimitValue), nameof(Layout) }) Raise(name);
        RaiseRecordingStatus();
        ThemeChanged?.Invoke(Settings.Theme);
        AppearanceChanged?.Invoke(Settings);
    }
    private void RaiseRecordingStatus()
    {
        foreach (var name in new[] { nameof(RecordingEnabled), nameof(RecordingButton),
            nameof(ShowRecordingBanner), nameof(RecordingDotVisibility) }) Raise(name);
    }
    private async Task ClearAsync(bool allData)
    {
        if ((!allData && !CanClearHistory) || ConfirmClear is null || !await ConfirmClear(allData)) return;
        await _clipboard.SuspendAndDrainAsync();
        try
        {
            await ExclusiveAsync(async () =>
            {
                HistoryChange change;
                if (IsReady) change = await Store.ClearAsync(allData);
                else
                {
                    var revision = Store.Revision;
                    await Store.ResetBrokenDataAsync();
                    IsReady = true;
                    _clipboard.Start(true);
                    change = new HistoryChange(revision, Store.Revision, null, [], Cleared: true);
                }
                if (allData) { Settings = new AppSettings(); _clipboard.SetEnabled(true); ApplyLanguage(); SettingsChanged(); }
                await ApplyHistoryChangeAsync(change);
            });
            Notice?.Invoke(allData ? L("AllDataCleared") : L("HistoryCleared"), false);
            ReportPendingCleanup();
        }
        finally { _clipboard.Resume(); }
    }
    private void ReportPendingCleanup()
    {
        var pending = Store.CleanupPending;
        if (pending && !_cleanupReported) Notice?.Invoke(L("CleanupDeferred"), false);
        _cleanupReported = pending;
        _cleanupTimer.Stop();
        if (pending && !_shuttingDown) _cleanupTimer.Start();
    }

    private async void RetryPendingCleanup(DispatcherQueueTimer sender, object args)
    {
        if (_shuttingDown || !Store.CleanupPending) return;
        try { await Store.RetryPendingCleanupAsync(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        if (!_shuttingDown) ReportPendingCleanup();
    }
    public void ReportError(Exception ex) => Notice?.Invoke(ex is InvalidDataException ? ex.Message : L("OperationFailedStorage"), true);
    public void Dispose()
    {
        _shuttingDown = true;
        _cleanupTimer.Stop();
        _clipboard.Dispose();
    }
    public async Task ShutdownAsync()
    {
        _shuttingDown = true;
        await _clipboard.SuspendAndDrainAsync();
        try
        {
            await ExclusiveAsync(async () =>
            {
                foreach (var copy in _pendingCopyMoves.OrderBy(entry => entry.Value))
                    await Store.TouchAsync(copy.Key);
                _pendingCopyMoves.Clear();
            });
        }
        finally { Dispose(); }
    }
}
