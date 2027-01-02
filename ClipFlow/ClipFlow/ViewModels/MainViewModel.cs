using static ClipFlow.Core.LocalizedStrings;
using ClipFlow.Core;
using ClipFlow.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using System.Collections.ObjectModel;
using System.Runtime.InteropServices;

namespace ClipFlow.ViewModels;

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly HistorySession _session;
    private readonly HistoryViewState _history;
    private readonly ClipboardHistoryMonitor _monitor;
    private readonly StartupControls _startup;
    private readonly CancellationTokenSource _shutdownCancellation = new();
    private readonly object _copyScopeLock = new();
    private long _copyGeneration;
    private CancellationTokenSource _copyCancellation = new();
    private bool _shuttingDown;
    private Task? _shutdown;
    public HistoryStore Store => _session.Store;
    internal CancellationToken ShutdownToken => _shutdownCancellation.Token;
    internal event Action<HistoryChange>? HistoryChanged;
#if DEBUG
    internal ClipboardService ClipboardForTest => _monitor.ClipboardForTest;
    internal HistoryViewState HistoryStateForTest => _history;
    internal int CaptureGeneration => _monitor.CaptureGeneration;
    internal Task SaveCaptureForTestAsync(ClipboardCapture capture) => _monitor.SaveCaptureForTestAsync(capture);
    internal Task CopyForTestAsync(RecordViewModel item, bool copied) => CopyHistoryItemAsync(item, () => Task.FromResult(copied));
    internal Task CopyForTestAsync(RecordViewModel item, Func<Task<bool>> copy) => CopyHistoryItemAsync(item, copy);
#endif
    public ObservableCollection<RecordViewModel> Records => _history.Records;
    public AppSettings Settings => _session.Settings;
    internal bool ShouldShowOobe => IsReady && _session.ShouldShowOobe
#if DEBUG
        && Environment.GetEnvironmentVariable("CLIPFLOW_SELF_TEST") is null
#endif
        ;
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

    internal sealed class ShortcutException(string resourceKey) : InvalidOperationException(L(resourceKey))
    {
        internal string ResourceKey { get; } = resourceKey;
    }
    public Task ChangeShortcutAsync(uint modifiers, uint key) => _session.RunAsync(async () =>
    {
        if (!IsReady || _shuttingDown) return;
        if (modifiers == 2 && key == 0x56) throw new ShortcutException("StandardPasteShortcut");
        if (RegisterShortcut?.Invoke(modifiers, key) != true) throw new ShortcutException("ShortcutUnavailable");
        var previous = Settings;
        if ((modifiers, key) != (previous.HotkeyModifiers, previous.HotkeyKey))
        {
            HistoryChange? change;
            try { change = await _session.UpdateSettingsAsync(settings => settings with { HotkeyModifiers = modifiers, HotkeyKey = key }); }
            catch
            {
                SetShortcutConflict(RegisterShortcut?.Invoke(previous.HotkeyModifiers, previous.HotkeyKey) != true);
                throw;
            }
            if (change is not null) await ApplySavedSettingsAsync(previous, change);
        }
        SetShortcutConflict(false);
    });
    public bool StartupEnabled
    {
        get => _startup.Snapshot.Enabled;
        set { if (value != StartupEnabled && CanChangeStartup) _ = TrySetStartupAsync(value); }
    }
    public bool CanChangeStartup => _startup.CanChange;
    public string StartupDescription => _startup.Snapshot.Description;
    internal StartupSnapshot StartupStatus => _startup.Snapshot;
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
            ClearHistoryCommand.NotifyCanExecuteChanged();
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
    public string AboutSubtitle => AppInfo.AboutSubtitle;
    public Visibility StoreRateVisibility => AppInfo.IsPackaged ? Visibility.Visible : Visibility.Collapsed;
    public string SearchPlaceholder => _page == "favorites" ? L("SearchFavorites") : L("SearchHistory");
    public bool ShowRecordingBanner => IsReady && !RecordingEnabled;
    public Visibility RecordingDotVisibility => RecordingEnabled ? Visibility.Visible : Visibility.Collapsed;
    public string RecordingButton => !IsReady ? L("RecordingUnavailable") : RecordingEnabled ? L("PauseRecording") : L("ResumeRecording");
    public bool CanClearHistory => IsReady && _history.Count > 0;
    public Visibility ClearHistoryVisibility => _page == "recent" ? Visibility.Visible : Visibility.Collapsed;
    public string Search { get => _search; set { if (Set(ref _search, value)) Filter(debounce: true); } }
    internal string AppliedSearch => _history.AppliedSearch;
    internal string? SearchPreview(string id) => _history.SearchPreview(id);
    internal bool HasRecord(string id) => _history.Find(id) is not null;
    internal bool HasDeferredCopyMoves => _session.HasAnyDeferredCopies;
    internal void ClearDeferredCopyMoves() => _session.ClearAllDeferredCopies();
    internal bool TryUpdateDeferredCopy(HistoryPreview preview) => _session.TryUpdateDeferredCopy(preview);
    internal void NotifySearchApplied() => Raise(nameof(AppliedSearch));
    public int TypeFilter { get => _typeFilter; set { if (Enum.IsDefined((HistoryFilterKind)value) && Set(ref _typeFilter, value)) Filter(); } }
    public HistoryLayout Layout => Settings.Layout;
    public Task ChangeLayoutAsync(HistoryLayout layout) => _session.RunAsync(async () =>
    {
        if (!IsReady || _shuttingDown || layout == Settings.Layout) return;
        await _session.ChangeLayoutAsync(layout);
        Raise(nameof(Layout));
    });
    public int ThemeIndex
    {
        get => (int)Settings.Theme;
        set { if (Enum.IsDefined((ThemeMode)value)) _ = UpdateSettingsAsync(settings => settings with { Theme = (ThemeMode)value }, nameof(ThemeIndex)); }
    }
    public int BackdropIndex
    {
        get => (int)Settings.Backdrop;
        set { if (Enum.IsDefined((BackdropLevel)value)) _ = UpdateSettingsAsync(settings => settings with { Backdrop = (BackdropLevel)value }, nameof(BackdropIndex)); }
    }
    internal HistorySortMode SortMode => IsFavoritesPage ? Settings.FavoriteSort : Settings.RecentSort;
    public int SortIndex
    {
        get => (int)SortMode;
        set
        {
            var sort = (HistorySortMode)value;
            if (!Enum.IsDefined(sort) || sort == SortMode) return;
            var favorites = IsFavoritesPage;
            _ = UpdateSettingsAsync(settings => favorites
                ? settings with { FavoriteSort = sort }
                : settings with { RecentSort = sort }, nameof(SortIndex));
        }
    }
    private bool _changingLanguage;
    public int LanguageIndex => (int)Settings.Language;
    public bool CanChangeLanguage => IsReady && !_changingLanguage;
    public bool IsFavoritesPage => _page == "favorites";
    public bool RecordingEnabled
    {
        get => IsReady && _session.EffectiveRecordingEnabled;
        set => _ = SetRecordingAsync(value);
    }
    public int HistoryLimit => Settings.HistoryLimit;
    public double HistoryLimitValue
    {
        get => Settings.HistoryLimit;
        set
        {
            if (!double.IsFinite(value)) return;
            var limit = (int)Math.Clamp(value, 10, 10000);
            _ = UpdateSettingsAsync(settings => settings with { HistoryLimit = limit }, nameof(HistoryLimitValue), refreshBinding: value != limit);
        }
    }
    public AsyncCommand ToggleRecordingCommand { get; }
    public AsyncCommand ClearHistoryCommand { get; }
    public AsyncCommand ClearDataCommand { get; }
    public AsyncCommand RetryCommand { get; }

    public MainViewModel(DispatcherQueue dispatcher, string? dataRoot = null)
    {
        _session = new HistorySession(new HistoryStore(dataRoot ?? LocalDataPath.GetRoot()));
        _history = new HistoryViewState(this);
        _startup = new StartupControls(() => _shuttingDown, NotifyStartup);
        _monitor = new ClipboardHistoryMonitor(dispatcher, _session, () => IsReady, ApplyHistoryChangeAsync,
            ReportError, message => Notice?.Invoke(message, false));
        ToggleRecordingCommand = new AsyncCommand(() => SetRecordingAsync(!RecordingEnabled), ReportError);
        ClearHistoryCommand = new AsyncCommand(() => ClearAsync(false), ReportError, () => CanClearHistory);
        ClearDataCommand = new AsyncCommand(() => ClearAsync(true), ReportError);
        RetryCommand = new AsyncCommand(InitializeAsync, ReportError);
    }
    public async Task InitializeAsync()
    {
        try
        {
            await _session.RunAsync(async () =>
            {
                if (_shuttingDown) return;
                await _session.InitializeAsync();
                IsReady = true; SettingsChanged();
                await _history.ReloadAsync();
                if (!_shuttingDown) _monitor.Start(_session.EffectiveRecordingEnabled);
                if (_history.HasCorruptedMetadata && !_shuttingDown)
                    Notice?.Invoke(L("CorruptedMetadataNotice"), true);
                _monitor.ReportPendingCleanup();
            });
        }
        catch (Exception ex)
        {
            LifecycleLog.Write("Initialize clipboard history", ex);
            if (_shuttingDown) return;
            IsReady = false;
            _monitor.SetEnabled(false);
            Filter();
            ReportError(ex);
        }
    }
    public void Navigate(string page)
    {
        _page = page is "favorites" or "settings" ? page : "recent"; _typeFilter = 0; _search = "";
        foreach (var property in new[] { nameof(PageTitle), nameof(HistoryVisibility), nameof(SettingsVisibility), nameof(ClearHistoryVisibility), nameof(SearchPlaceholder), nameof(Search), nameof(TypeFilter), nameof(SortIndex) }) Raise(property);
        Filter();
        Raise(nameof(IsFavoritesPage));
    }
    private void Filter(bool debounce = false) => _history.Filter(debounce);
    internal HistoryPage? GetCachedRecentPage() => _history.GetCachedRecentPage();
    internal Task<HistoryPage> LoadQuickPageAsync(string query, bool favoritesOnly, HistoryCursor? after, CancellationToken token) =>
        _history.LoadQuickPageAsync(query, favoritesOnly, after, token);

    private Task ApplyHistoryChangeAsync(HistoryChange change)
    {
        _session.ForgetRemovedCopies(change.RemovedIds);
        return _history.ApplyAsync(change);
    }

    internal void NotifyHistoryChanged(HistoryChange change)
    {
        RefreshHistorySummary();
        HistoryChanged?.Invoke(change);
    }

    internal void ShowHistoryLoadFailure() => Notice?.Invoke(L("HistoryLoadFailed"), true);

    internal void RefreshHistorySummary()
    {
        Raise(nameof(EmptyVisibility)); Raise(nameof(EmptyTitle)); Raise(nameof(EmptyDescription)); Raise(nameof(CountLabel));
        Raise(nameof(CanClearHistory));
        ClearHistoryCommand.NotifyCanExecuteChanged();
    }
    private (long Generation, CancellationTokenSource Scope) BeginCopyRequest()
    {
        CancellationTokenSource previous;
        CancellationTokenSource scope;
        long generation;
        lock (_copyScopeLock)
        {
            generation = ++_copyGeneration;
            previous = _copyCancellation;
            _copyCancellation = new CancellationTokenSource();
            scope = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCancellation.Token, _copyCancellation.Token);
        }
        try { previous.Cancel(); }
        finally { previous.Dispose(); }
        return (generation, scope);
    }

    private void InvalidatePendingCopies()
    {
        CancellationTokenSource previous;
        lock (_copyScopeLock)
        {
            _copyGeneration++;
            previous = _copyCancellation;
            _copyCancellation = new CancellationTokenSource();
        }
        try { previous.Cancel(); }
        finally { previous.Dispose(); }
    }

    private bool IsCopyRequestCurrent(long generation)
    {
        lock (_copyScopeLock) return !_shuttingDown && _copyGeneration == generation;
    }

    private async Task<bool> IsRecordAvailableForCopyAsync(string id)
    {
        if (!IsReady || _shuttingDown) return false;
        if (_history.IsCurrent && _history.Find(id) is null) return false;
        return await Store.ExistsAsync(id);
    }

    internal async Task<bool> CopyDiagnosticSummaryAsync()
    {
        if (_shuttingDown) return false;
        var prepared = ClipboardService.PrepareTransientText(AppInfo.DiagnosticSummary);
        try
        {
            return (await _monitor.WritePreparedCopyAsync(prepared, () => !_shuttingDown, _shutdownCancellation.Token)).Copied;
        }
        catch (Exception ex) when (ex is InvalidDataException or COMException)
        {
            return false;
        }
    }

    public async Task CopyAsync(RecordViewModel item)
    {
        if (_shuttingDown) return;
        var (generation, scope) = BeginCopyRequest();
        using (scope)
        {
            bool IsRequestValid() => IsCopyRequestCurrent(generation) && !scope.IsCancellationRequested;
            var prepared = await PrepareCopyRecordAsync(item.Id, IsRequestValid, scope.Token);
            if (prepared is null || !IsRequestValid()) return;
            await CopyHistoryItemAsync(item, async () =>
            {
                if (!IsRequestValid() || !await IsRecordAvailableForCopyAsync(item.Id)) return false;
                return (await _monitor.WritePreparedCopyAsync(prepared, IsRequestValid, scope.Token)).Copied;
            }, IsRequestValid);
        }
    }

    private Task CopyHistoryItemAsync(RecordViewModel item, Func<Task<bool>> copy, Func<bool>? isValid = null) => _session.RunAsync(async () =>
    {
        if (_shuttingDown || isValid?.Invoke() == false || !await copy()) return;
        var feedback = item.MarkCopiedAsync();
        if (_history.Find(item.Id) is { } row && row != item)
            feedback = Task.WhenAll(feedback, row.MarkCopiedAsync());
        HistoryChange change;
        try { change = await Store.TouchChangeAsync(item.Id); }
        catch (ObjectDisposedException) when (_shuttingDown) { return; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { if (!_shuttingDown) ReportError(ex); return; }
        if (change.Updated is null) return;
        var number = _session.DeferCopyMove(item.Id, change);
        _history.SyncDeferredRevision(change.PreviousRevision, change.Revision);
        _monitor.ReportPendingCleanup();
        _ = MoveAfterCopyFeedbackAsync(item.Id, number, feedback);
    });

    private async Task MoveAfterCopyFeedbackAsync(string id, long copyNumber, Task feedback)
    {
        try
        {
            await feedback;
            await Task.Delay(300, _shutdownCancellation.Token);
            await _session.RunAsync(async () =>
            {
                if (_shuttingDown) return;
                if (_session.TakeDeferredCopy(id, copyNumber) is { } change)
                    await _history.ApplyDeferredCopyAsync(change);
            });
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) when (_shuttingDown) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { if (!_shuttingDown) ReportError(ex); }
        finally { _session.ClearDeferredCopy(id, copyNumber); }
    }

    internal async Task<ClipboardCopyResult> CopyForPasteAsync(string id, Func<bool> requested)
    {
        if (_shuttingDown || !requested()) return default;
        var (generation, scope) = BeginCopyRequest();
        using (scope)
        {
            bool IsRequestValid() => IsCopyRequestCurrent(generation) && !scope.IsCancellationRequested && requested();
            var prepared = await PrepareCopyRecordAsync(id, IsRequestValid, scope.Token);
            if (prepared is null || !IsRequestValid()) return default;
            return await _session.RunAsync(async () =>
            {
                if (!IsRequestValid() || !await IsRecordAvailableForCopyAsync(id)) return default;
                var result = await _monitor.WritePreparedCopyAsync(prepared, IsRequestValid, scope.Token);
                if (!result.Copied) return result;
                try
                {
                    var change = await Store.TouchChangeAsync(id);
                    if (change.Updated is not null)
                    {
                        _session.DeferPasteUpdate(id, change);
                        _history.SyncDeferredRevision(change.PreviousRevision, change.Revision);
                        _monitor.ReportPendingCleanup();
                    }
                }
                catch (ObjectDisposedException) when (_shuttingDown) { }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { if (!_shuttingDown) ReportError(ex); }
                return result;
            });
        }
    }

    private async Task<PreparedClipboardCopy?> PrepareCopyRecordAsync(string id, Func<bool>? requested = null,
        CancellationToken cancellationToken = default)
    {
        if (requested?.Invoke() == false || cancellationToken.IsCancellationRequested || _shuttingDown) return null;
        var cached = _history.FindCurrent(id);
        ClipboardRecord? record;
        if (cached is not null && cached.Kind != ContentKind.Text) record = cached;
        else
        {
            record = await Store.FindAsync(id);
            if (requested?.Invoke() == false || cancellationToken.IsCancellationRequested || _shuttingDown) return null;
            if (record is null) throw new InvalidOperationException(L("CopyFailed"));
        }
        return await _monitor.PrepareCopyAsync(record, requested, cancellationToken);
    }

    private async Task<ClipboardRecord> FindRecordAsync(string id) =>
        await Store.FindAsync(id) ?? throw new InvalidOperationException(L("CopyFailed"));

    internal async Task RecordPasteCopyAsync(string id)
    {
        if (_shuttingDown) return;
        try
        {
            await _session.RunAsync(async () =>
            {
                if (_shuttingDown) return;
                if (_session.TakeDeferredPasteUpdate(id) is { } deferred)
                {
                    if (_session.HasDeferredCopy(id))
                    {
                        if (deferred.Preview is { } preview) _session.TryUpdateDeferredCopy(preview);
                        return;
                    }
                    await _history.ApplyDeferredCopyAsync(deferred);
                    return;
                }
                var change = await Store.TouchChangeAsync(id);
                if (change.Updated is null) return;
                if (_session.HasDeferredCopy(id))
                {
                    if (change.Preview is { } preview) _session.TryUpdateDeferredCopy(preview);
                    _history.SyncDeferredRevision(change.PreviousRevision, change.Revision);
                }
                else await ApplyHistoryChangeAsync(change);
                _monitor.ReportPendingCleanup();
            });
        }
        catch (ObjectDisposedException) when (_shuttingDown) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { if (!_shuttingDown) ReportError(ex); }
    }
    public Task<HistoryChange> FavoriteAsync(RecordViewModel item) => EditHistoryAsync(() => Store.SetFavoriteAsync(item.Id, historyLimit: Settings.HistoryLimit));
    public Task<HistoryChange> PinAsync(RecordViewModel item) => EditHistoryAsync(() => Store.SetPinnedAsync(item.Id));

    private Task<HistoryChange> EditHistoryAsync(Func<Task<HistoryChange>> edit, string? success = null) => _session.RunAsync(async () =>
    {
        if (_shuttingDown) return new HistoryChange(Store.Revision, Store.Revision, null, []);
        var change = await edit();
        await ApplyHistoryChangeAsync(change);
        if (success is not null && change.Revision != change.PreviousRevision) Notice?.Invoke(L(success), false);
        _monitor.ReportPendingCleanup();
        return change;
    });
    public Task RefreshStartupAsync() => _startup.RefreshAsync();
    public Task SetStartupAsync(bool enabled) => _startup.SetEnabledAsync(enabled);

    private void NotifyStartup(bool snapshotChanged)
    {
        if (snapshotChanged) Raise(nameof(StartupEnabled));
        Raise(nameof(CanChangeStartup));
        if (snapshotChanged) Raise(nameof(StartupDescription));
    }

    internal async Task TrySetStartupAsync(bool enabled)
    {
        try { await SetStartupAsync(enabled); }
        catch (Exception ex) { LifecycleLog.Write("Update startup controls", ex); }
    }
    public Task<HistoryChange> DeleteAsync(RecordViewModel item) => EditHistoryAsync(() => Store.DeleteAsync(item.Id), "ItemDeleted");
    public async Task ShowDetailAsync(RecordViewModel item)
    {
        if (DetailRequested is not { } show) return;
        if (item.IsPreview || (item.Record.Kind == ContentKind.Text && item.Record.Text is null))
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
            await _session.RunAsync(async () =>
            {
                if (!IsReady || _shuttingDown) return;
                await _session.ChangeLanguageAsync(language);
                await ApplyLanguageAsync();
                Raise(nameof(LanguageIndex));
            });
        }
        finally { _changingLanguage = false; Raise(nameof(CanChangeLanguage)); }
    }

    private async Task ApplyLanguageAsync()
    {
        UiLanguage.Apply(Settings.Language);
        await _history.RefreshLanguageAsync();
        foreach (var property in new[] { nameof(PageTitle), nameof(EmptyTitle), nameof(EmptyDescription),
            nameof(CountLabel), nameof(SearchPlaceholder), nameof(RecordingButton),
            nameof(StartupDescription), nameof(AboutSubtitle), nameof(ShortcutStatus) }) Raise(property);
        LanguageChanged?.Invoke();
    }

    public async Task SetRecordingAsync(bool enabled)
    {
        if (!IsReady || _shuttingDown) return;
        if (!enabled)
        {
            // Block new captures and invalidate any in-flight clipboard read before waiting on storage.
            _session.PauseRecordingInMemory();
            _monitor.SetEnabled(false);
            RaiseRecordingStatus();
            try
            {
                await _session.RunAsync(async () =>
                {
                    if (!IsReady || _shuttingDown) return;
                    var previous = Settings;
                    if (await _session.UpdateSettingsAsync(settings => settings with { RecordingEnabled = false }) is { } change)
                        await ApplySavedSettingsAsync(previous, change);
                    else
                    {
                        _session.ClearRecordingPauseOverride();
                        RaiseRecordingStatus();
                    }
                });
            }
            catch (Exception ex)
            {
                LifecycleLog.Write("Save paused recording preference", ex);
                if (_shuttingDown) return;
                _session.PauseRecordingInMemory();
                _monitor.SetEnabled(false);
                RaiseRecordingStatus();
                Notice?.Invoke(L("PauseNotSaved"), true);
            }
            return;
        }

        try
        {
            await _session.RunAsync(async () =>
            {
                if (!IsReady || _shuttingDown) return;
                var previous = Settings;
                if (await _session.UpdateSettingsAsync(settings => settings with { RecordingEnabled = true }) is { } change)
                {
                    _session.ClearRecordingPauseOverride();
                    await ApplySavedSettingsAsync(previous, change);
                }
                else
                {
                    _session.ClearRecordingPauseOverride();
                    _monitor.SetEnabled(true);
                    RaiseRecordingStatus();
                }
            });
        }
        catch (ObjectDisposedException) when (_shuttingDown) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            RaiseRecordingStatus();
            if (!_shuttingDown) ReportError(ex);
        }
    }

    public Task UpdateSettingsAsync(Func<AppSettings, AppSettings> update) => UpdateSettingsAsync(update, null);

    private async Task UpdateSettingsAsync(Func<AppSettings, AppSettings> update, string? bindingProperty, bool refreshBinding = false)
    {
        if (bindingProperty is not null && (!IsReady || _shuttingDown)) return;
        try
        {
            await _session.RunAsync(async () =>
            {
                if (!IsReady || _shuttingDown) return;
                var previous = Settings;
                if (await _session.UpdateSettingsAsync(update) is { } change)
                    await ApplySavedSettingsAsync(previous, change);
                else if (!_history.IsCurrent)
                {
                    // External writes can invalidate the history even when settings are unchanged.
                    var revision = Store.Revision;
                    await ApplyHistoryChangeAsync(new HistoryChange(revision, revision, null, []));
                }
            });
            if (refreshBinding) Raise(bindingProperty);
        }
        catch (ObjectDisposedException) when (_shuttingDown && bindingProperty is not null) { }
        catch (Exception ex) when (bindingProperty is not null && ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Raise(bindingProperty);
            if (!_shuttingDown) ReportError(ex);
        }
    }

    private async Task ApplySavedSettingsAsync(AppSettings previous, HistoryChange change)
    {
        _monitor.SetEnabled(_session.EffectiveRecordingEnabled);
        SettingsChanged();
        if (Settings.FavoriteSort != previous.FavoriteSort || Settings.RecentSort != previous.RecentSort)
            await _history.RefreshContentSortAsync();
        await ApplyHistoryChangeAsync(change);
        _monitor.ReportPendingCleanup();
    }

    private void SettingsChanged()
    {
        Raise(nameof(ShortcutLabel));
        foreach (var name in new[] { nameof(ThemeIndex), nameof(BackdropIndex), nameof(SortIndex), nameof(LanguageIndex), nameof(HistoryLimit), nameof(HistoryLimitValue), nameof(Layout) }) Raise(name);
        RaiseRecordingStatus();
        AppearanceChanged?.Invoke(Settings);
    }
    private void RaiseRecordingStatus()
    {
        foreach (var name in new[] { nameof(RecordingEnabled), nameof(RecordingButton),
            nameof(ShowRecordingBanner), nameof(RecordingDotVisibility) }) Raise(name);
    }
    private async Task ClearAsync(bool allData)
    {
        if (_shuttingDown || (!allData && !CanClearHistory) || ConfirmClear is null || !await ConfirmClear(allData) || _shuttingDown) return;
        InvalidatePendingCopies();
        await _monitor.SuspendAndDrainAsync();
        try
        {
            await _session.RunAsync(async () =>
            {
                if (_shuttingDown) return;
                InvalidatePendingCopies();
                var wasReady = IsReady;
                var change = await _session.ClearAsync(allData, wasReady);
                if (!wasReady)
                {
                    IsReady = true;
                    if (!_shuttingDown) _monitor.Start(true);
                }
                await ApplyHistoryChangeAsync(change);
                if (allData) { _monitor.SetEnabled(true); await ApplyLanguageAsync(); SettingsChanged(); }
            });
            if (!_shuttingDown)
            {
                Notice?.Invoke(allData ? L("AllDataCleared") : L("HistoryCleared"), false);
                _monitor.ReportPendingCleanup();
            }
        }
        finally { if (!_shuttingDown) _monitor.Resume(); }
    }
    public void ReportError(Exception ex) => Notice?.Invoke(ex is InvalidDataException ? ex.Message : L("OperationFailedStorage"), true);
    internal void ShowNotice(string message, bool error = false) => Notice?.Invoke(message, error);
    public void Dispose()
    {
        try { StopMonitoring(); }
        finally { Store.Dispose(); }
    }

    private void StopMonitoring()
    {
        _shuttingDown = true;
        if (!_shutdownCancellation.IsCancellationRequested) _shutdownCancellation.Cancel();
        _history.CancelPendingWork();
        _monitor.Dispose();
    }

    public Task ShutdownAsync() => _shutdown ??= ShutdownCoreAsync();

    private async Task ShutdownCoreAsync()
    {
        _shuttingDown = true;
        if (!_shutdownCancellation.IsCancellationRequested) _shutdownCancellation.Cancel();
        _history.CancelPendingWork();
        try
        {
            _monitor.StopCapturing();
            try { await _monitor.SuspendAndDrainAsync(); }
            catch (Exception ex) { LifecycleLog.Write("Drain clipboard reader on exit", ex); }
            await _session.RunAsync(() =>
            {
                _session.ClearAllDeferredCopies();
                return Task.CompletedTask;
            });
        }
        finally
        {
            try { StopMonitoring(); }
            finally { await Task.Run(Store.Dispose); }
        }
    }
}
