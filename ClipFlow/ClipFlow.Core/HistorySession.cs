namespace ClipFlow.Core;

// A session owns committed settings and the sequence of history mutations.
// Callers keep related writes and their presentation updates in the same RunAsync operation.
public sealed class HistorySession(HistoryStore store)
{
    private readonly SemaphoreSlim _operations = new(1, 1);
    private readonly object _copyLock = new();
    private readonly Dictionary<string, (long Number, HistoryChange Change)> _deferredCopies = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HistoryChange> _deferredPasteUpdates = new(StringComparer.Ordinal);
    private long _copyNumber;
    private bool _pausedInMemory;
    public HistoryStore Store { get; } = store;
    public AppSettings Settings { get; private set; } = new();
    public bool RecordingPausedInMemory => Volatile.Read(ref _pausedInMemory);
    public bool EffectiveRecordingEnabled => Settings.RecordingEnabled && !RecordingPausedInMemory;

    public void PauseRecordingInMemory() => Volatile.Write(ref _pausedInMemory, true);
    public void ClearRecordingPauseOverride() => Volatile.Write(ref _pausedInMemory, false);

    public Task RunAsync(Func<Task> operation) => RunAsync(async () =>
    {
        await operation();
        return true;
    });

    public async Task<T> RunAsync<T>(Func<Task<T>> operation)
    {
        await _operations.WaitAsync();
        try { return await operation(); }
        finally { _operations.Release(); }
    }

    public async Task InitializeAsync()
    {
        await Store.InitializeAsync();
        var settings = await Store.LoadSettingsAsync();
        await Store.SaveSettingsAsync(settings, enforceHistoryLimit: true);
        Settings = settings;
        ClearRecordingPauseOverride();
    }

    public async Task<HistoryChange?> UpdateSettingsAsync(Func<AppSettings, AppSettings> update)
    {
        var requested = update(Settings);
        var next = requested with { Language = Settings.Language, HistoryLimit = Math.Clamp(requested.HistoryLimit, 10, 10000) };
        if (next == Settings) return null;
        var change = await Store.SaveSettingsAsync(next);
        Settings = next;
        if (!next.RecordingEnabled) ClearRecordingPauseOverride();
        return change;
    }

    public async Task ChangeLayoutAsync(HistoryLayout layout)
    {
        await Store.SaveLayoutAsync(layout);
        Settings = Settings with { Layout = layout };
    }

    public async Task ChangeLanguageAsync(AppLanguage language)
    {
        await Store.SaveLanguageAsync(language);
        Settings = Settings with { Language = language };
    }

    public async Task<HistoryChange> ClearAsync(bool allData, bool ready)
    {
        HistoryChange change;
        if (ready) change = await Store.ClearAsync(allData);
        else
        {
            var revision = Store.Revision;
            await Store.ResetBrokenDataAsync();
            change = new HistoryChange(revision, Store.Revision, null, [], Cleared: true);
        }
        lock (_copyLock)
        {
            _deferredCopies.Clear();
            _deferredPasteUpdates.Clear();
        }
        if (allData)
        {
            Settings = new AppSettings();
            ClearRecordingPauseOverride();
        }
        return change;
    }

    public bool HasAnyDeferredCopies
    {
        get { lock (_copyLock) return _deferredCopies.Count > 0 || _deferredPasteUpdates.Count > 0; }
    }

    public long DeferCopyMove(string id, HistoryChange change)
    {
        lock (_copyLock)
        {
            var number = ++_copyNumber;
            _deferredCopies[id] = (number, change);
            return number;
        }
    }

    public bool HasDeferredCopy(string id)
    {
        lock (_copyLock) return _deferredCopies.ContainsKey(id);
    }

    public bool IsCurrentCopy(string id, long number)
    {
        lock (_copyLock) return _deferredCopies.TryGetValue(id, out var current) && current.Number == number;
    }

    public HistoryChange? TakeDeferredCopy(string id, long number)
    {
        lock (_copyLock)
        {
            if (!_deferredCopies.TryGetValue(id, out var current) || current.Number != number) return null;
            _deferredCopies.Remove(id);
            return current.Change;
        }
    }

    public void ClearDeferredCopy(string id, long number)
    {
        lock (_copyLock)
        {
            if (_deferredCopies.TryGetValue(id, out var current) && current.Number == number)
                _deferredCopies.Remove(id);
        }
    }

    public bool TryUpdateDeferredCopy(HistoryPreview preview)
    {
        lock (_copyLock)
        {
            if (!_deferredCopies.TryGetValue(preview.Metadata.Id, out var current)) return false;
            var currentPreview = current.Change.Preview;
            var copiedAt = currentPreview is not null && currentPreview.Metadata.CopiedAt > preview.Metadata.CopiedAt
                ? currentPreview.Metadata.CopiedAt : preview.Metadata.CopiedAt;
            var merged = preview with { Metadata = preview.Metadata with { CopiedAt = copiedAt } };
            _deferredCopies[preview.Metadata.Id] = (current.Number, current.Change with { Updated = merged.Metadata, Preview = merged });
            return true;
        }
    }

    public void DeferPasteUpdate(string id, HistoryChange change)
    {
        lock (_copyLock) _deferredPasteUpdates[id] = change;
    }

    public HistoryChange? TakeDeferredPasteUpdate(string id)
    {
        lock (_copyLock)
        {
            if (!_deferredPasteUpdates.Remove(id, out var change)) return null;
            return change;
        }
    }

    public void ForgetRemovedCopies(IReadOnlyList<string> ids)
    {
        if (ids.Count == 0) return;
        lock (_copyLock)
        {
            foreach (var id in ids)
            {
                _deferredCopies.Remove(id);
                _deferredPasteUpdates.Remove(id);
            }
        }
    }

    public void ClearAllDeferredCopies()
    {
        lock (_copyLock)
        {
            _deferredCopies.Clear();
            _deferredPasteUpdates.Clear();
        }
    }
}
