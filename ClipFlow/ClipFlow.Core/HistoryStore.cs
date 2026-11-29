using System.Text.Json;
using System.Text;
using static ClipFlow.Core.LocalizedStrings;
namespace ClipFlow.Core;

public sealed class HistoryStore
{
    public const int SchemaVersion = 5;
    public string RootPath { get; }
    public string DatabasePath => Path.Combine(RootPath, "history.db");
    public string ImagesPath => Path.Combine(RootPath, "images");
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HashSet<string> _pendingFiles = new(StringComparer.OrdinalIgnoreCase);
    private bool _ready;
    private bool _scanOrphans, _compactDatabase, _cleanupPending;
    private DateTimeOffset _retryCompactionAfter;
    private long _revision;
    public long Revision => Interlocked.Read(ref _revision);
    public bool CleanupPending => Volatile.Read(ref _cleanupPending);
    public HistoryStore(string rootPath) => RootPath = Path.GetFullPath(rootPath);

    private async Task<T> RunAsync<T>(Func<NativeSqlite, T> work, bool initializing = false,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                if (!initializing && !_ready) throw new InvalidOperationException(L("DbNotReady"));
                Directory.CreateDirectory(RootPath);
                using var db = new NativeSqlite(DatabasePath);
                return work(db);
            }, cancellationToken).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }
    public Task<bool> InitializeAsync() => RunAsync(db =>
    {
        db.Execute("PRAGMA journal_mode=WAL");
        db.Execute("PRAGMA synchronous=FULL");
        var version = db.Scalar("PRAGMA user_version");
        if (version > SchemaVersion) throw new InvalidDataException(L("DbNewerVersion"));
        // Each migration and its version update commit together. Never delete/recreate a failed database.
        db.Transaction(() =>
        {
            if (version < 1)
            {
                db.Execute("CREATE TABLE entries(id TEXT PRIMARY KEY, kind INTEGER NOT NULL, text TEXT, hash TEXT NOT NULL, image_path TEXT, width INTEGER NOT NULL DEFAULT 0, height INTEGER NOT NULL DEFAULT 0, created_at INTEGER NOT NULL, copied_at INTEGER NOT NULL, favorite INTEGER NOT NULL DEFAULT 0)");
                db.Execute("CREATE TABLE settings(key TEXT PRIMARY KEY, value TEXT NOT NULL)");
                db.Execute("PRAGMA user_version=1");
            }
            if (version < 2)
            {
                db.Execute("ALTER TABLE entries ADD COLUMN thumbnail_path TEXT");
                // Merge possible v1 duplicates while preserving favorite status on the newest row.
                db.Execute("UPDATE entries SET favorite=(SELECT MAX(e.favorite) FROM entries e WHERE e.kind=entries.kind AND e.hash=entries.hash)");
                db.Execute("DELETE FROM entries WHERE rowid NOT IN (SELECT (SELECT e.rowid FROM entries e WHERE e.kind=g.kind AND e.hash=g.hash ORDER BY e.copied_at DESC,e.rowid DESC LIMIT 1) FROM entries g GROUP BY g.kind,g.hash)");
                db.Execute("CREATE UNIQUE INDEX idx_content ON entries(kind,hash)");
                db.Execute("CREATE INDEX idx_copied ON entries(copied_at DESC)");
                db.Execute("CREATE INDEX idx_favorite ON entries(favorite,copied_at DESC)");
                db.Execute("CREATE INDEX idx_kind ON entries(kind,copied_at DESC)");
                db.Execute("PRAGMA user_version=2");
            }
            if (version < 3)
            {
                db.Execute("ALTER TABLE entries ADD COLUMN pinned INTEGER NOT NULL DEFAULT 0");
                db.Execute("CREATE INDEX idx_favorite_pinned ON entries(favorite,pinned DESC,copied_at DESC)");
                db.Execute("PRAGMA user_version=3");
            }
            if (version < 4)
            {
                db.Execute("DROP INDEX IF EXISTS idx_copied");
                db.Execute("DROP INDEX IF EXISTS idx_favorite");
                db.Execute("CREATE INDEX idx_copied ON entries(copied_at DESC,id DESC)");
                db.Execute("CREATE INDEX idx_favorite ON entries(favorite,copied_at DESC,id DESC)");
                db.Execute("PRAGMA user_version=4");
            }
            if (version < 5)
            {
                db.Execute("ALTER TABLE entries ADD COLUMN formats TEXT");
                db.Execute("PRAGMA user_version=5");
            }
        });
        Directory.CreateDirectory(ImagesPath);
        _ready = true;
        HistoryChanged();
        _scanOrphans = true;
        RetryCleanup(db);
        return true;
    }, true);

    private const string MetadataColumns = "hash,image_path,thumbnail_path,width,height,created_at,copied_at,favorite,pinned";
    private const string Columns = "id,kind,text," + MetadataColumns + ",formats";
    private static ContentKind StoredKind(long kind) => kind switch
    {
        (long)ContentKind.Image => ContentKind.Image,
        (long)ContentKind.Files => ContentKind.Files,
        _ => ContentKind.Text
    };
    private static ClipboardRecord Record(object?[] r) => new((string)r[0]!, StoredKind((long)r[1]!), (string?)r[2], (string)r[3]!,
        (string?)r[4], (string?)r[5], (int)(long)r[6]!, (int)(long)r[7]!,
        DateTimeOffset.FromUnixTimeMilliseconds((long)r[8]!), DateTimeOffset.FromUnixTimeMilliseconds((long)r[9]!), (long)r[10]! != 0, (long)r[11]! != 0,
        r[12] is string formats && StoredKind((long)r[1]!) is ContentKind.Image or ContentKind.Files
            ? JsonSerializer.Deserialize<ClipboardFormats>(formats) : null);
    public Task<List<ClipboardRecord>> LoadAsync() => RunAsync(db => db.Query($"SELECT {Columns} FROM entries ORDER BY copied_at DESC,id DESC").Select(Record).ToList());

    // Only files and images need auxiliary metadata in the history index.
    public Task<List<ClipboardRecord>> LoadHistoryIndexAsync() => RunAsync(db =>
        db.Query($"SELECT id,kind,text,{MetadataColumns},CASE WHEN kind IN (?,?) THEN formats END FROM entries ORDER BY copied_at DESC,id DESC",
            (int)ContentKind.Files, (int)ContentKind.Image).Select(Record).ToList());

    public Task<ClipboardRecord?> FindAsync(string id) => RunAsync(db =>
        db.Query($"SELECT {Columns} FROM entries WHERE id=?", id).Select(Record).SingleOrDefault());

    public Task<HistoryPage> LoadPageAsync(string query, bool favoritesOnly, HistoryCursor? after = null,
        CancellationToken cancellationToken = default) => RunAsync(db =>
    {
        var searching = query.Length > 0;
        // The byte prefix preserves embedded NULs. Its cutoff is beyond any 512 UTF-16 units shown in the UI.
        const int previewBytes = 2048;
        var text = searching ? "text" : $"CAST(substr(CAST(text AS BLOB),1,{previewBytes}) AS TEXT)";
        var where = favoritesOnly ? "favorite=1" : "1=1";
        var parameters = new List<object?>();
        if (after is not null)
        {
            where += " AND (copied_at,id)<(?,?)";
            parameters.Add(after.CopiedAt.ToUnixTimeMilliseconds());
            parameters.Add(after.Id);
        }
        var limit = searching ? "" : $" LIMIT {HistoryPage.Size + 1}";
        var rows = db.ReadRows($"SELECT id,kind,{text},{MetadataColumns},NULL FROM entries WHERE {where} ORDER BY copied_at DESC,id DESC{limit}",
            parameters.ToArray());
        var items = new List<HistoryPreview>(HistoryPage.Size);
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fullText = (string?)row[2];
            var match = searching ? fullText?.IndexOf(query, StringComparison.OrdinalIgnoreCase) ?? -1 : 0;
            if (match < 0) continue;
            if (items.Count == HistoryPage.Size) return new HistoryPage(items, HistoryCursor.FromRecord(items[^1].Metadata), Revision);

            // A truncated text prefix could look like a complete URL.
            var textComplete = searching || fullText is null || Encoding.UTF8.GetByteCount(fullText) < previewBytes;
            items.Add(HistoryPreview.FromRecord(Record(row), match, textComplete));
        }
        return new HistoryPage(items, null, Revision);
    }, cancellationToken: cancellationToken);

    private void HistoryChanged() => Interlocked.Increment(ref _revision);

    public async Task<ClipboardRecord> SaveAsync(CapturedContent content, int limit) =>
        (await SaveChangeAsync(content, limit).ConfigureAwait(false)).Updated!;

    public Task<HistoryChange> SaveChangeAsync(CapturedContent content, int limit) => RunAsync(db =>
    {
        if (content.Kind == ContentKind.Image)
        {
            if (content.ImagePng is not { Length: > 0 })
                throw new InvalidDataException(L("ImageRequiresLocalCopy"));
            if (content.Hash.Length != 64 || !content.Hash.All(Uri.IsHexDigit)) throw new InvalidDataException(L("InvalidHash"));
            var original = Path.Combine("images", content.Hash + ".png");
            var thumbnail = Path.Combine("images", content.Hash + ".thumb.png");
            content = content with { ImagePath = original, ThumbnailPath = content.ThumbnailPng is null ? null : thumbnail };
        }
        ClipboardRecord? previousImage = null;
        ClipboardRecord? updated = null;
        List<RemovedRecord> removed = [];
        try
        {
            if (content.Kind == ContentKind.Image)
            {
                WriteAtomic(ResolveFile(content.ImagePath!), content.ImagePng!);
                if (content.ThumbnailPng is not null) WriteAtomic(ResolveFile(content.ThumbnailPath!), content.ThumbnailPng);
            }
            db.Transaction(() =>
            {
                if (content.Kind == ContentKind.Image)
                {
                    previousImage = FindImage(db, content.Hash);
                    var details = content.Formats?.Image ?? previousImage?.Formats?.Image ?? new ImageFileDetails();
                    content = content with { Formats = new ClipboardFormats(Image: details with { LocalBytes = (ulong)content.ImagePng!.Length }) };
                }
                var now = NextCopyTime(db);
                db.Execute("INSERT INTO entries(id,kind,text,hash,image_path,thumbnail_path,width,height,created_at,copied_at,favorite,formats) VALUES(?,?,?,?,?,?,?,?,?,?,0,?) ON CONFLICT(kind,hash) DO UPDATE SET copied_at=excluded.copied_at,image_path=COALESCE(excluded.image_path,entries.image_path),thumbnail_path=COALESCE(excluded.thumbnail_path,entries.thumbnail_path),formats=COALESCE(excluded.formats,entries.formats)",
                    Guid.NewGuid().ToString("N"), (int)content.Kind, content.Text, content.Hash, content.ImagePath, content.ThumbnailPath, content.Width, content.Height, now, now,
                    content.Formats is { } formats ? JsonSerializer.Serialize(formats) : null);
                removed = Prune(db, limit);
                updated = Record(db.Query($"SELECT {Columns} FROM entries WHERE kind=? AND hash=?", (int)content.Kind, content.Hash)[0]);
            });
        }
        catch
        {
            if (content.Kind == ContentKind.Image)
            {
                RememberImageFiles(content.ImagePath, content.ThumbnailPath);
                RememberImageFiles(content.ImagePath + ".tmp", content.ThumbnailPath is { } thumbnail ? thumbnail + ".tmp" : null);
                RetryCleanup(db);
            }
            throw;
        }
        if (previousImage is not null)
            RememberImageFiles(previousImage.ImagePath == updated!.ImagePath ? null : previousImage.ImagePath,
                previousImage.ThumbnailPath == updated.ThumbnailPath ? null : previousImage.ThumbnailPath);
        return CompleteChange(db, updated, removed);
    });

    public Task<HistoryChange?> TryReuseImageAsync(string hash, int limit, CancellationToken cancellationToken = default, ImageFileDetails? source = null) =>
        RunAsync<HistoryChange?>(db =>
        {
            ClipboardRecord? updated = null;
            List<RemovedRecord> removed = [];
            db.Transaction(() =>
            {
                var existing = FindImage(db, hash);
                if (existing is null || !IsCompletePng(existing.ImagePath, out var length) || !IsCompletePng(existing.ThumbnailPath, out _)) return;
                var now = NextCopyTime(db);
                var previous = existing.Formats?.Image;
                var details = source ?? previous ?? new ImageFileDetails();
                var formats = new ClipboardFormats(Image: details with
                {
                    LocalBytes = length
                });
                db.Execute("UPDATE entries SET copied_at=?,formats=? WHERE id=?", now, JsonSerializer.Serialize(formats), existing.Id);
                updated = existing with { CopiedAt = DateTimeOffset.FromUnixTimeMilliseconds(now), Formats = formats };
                removed = Prune(db, limit);
            });
            return updated is null ? null : CompleteChange(db, updated, removed);
        }, cancellationToken: cancellationToken);

    private static ClipboardRecord? FindImage(NativeSqlite db, string hash) =>
        db.Query($"SELECT {Columns} FROM entries WHERE kind=? AND hash=?", (int)ContentKind.Image, hash).Select(Record).SingleOrDefault();

    private bool IsCompletePng(string? relativePath, out ulong length)
    {
        length = 0;
        if (relativePath is null) return false;
        try
        {
            using var file = File.OpenRead(ResolveFile(relativePath));
            if (file.Length < 45) return false;
            length = (ulong)file.Length;
            Span<byte> header = stackalloc byte[8];
            file.ReadExactly(header);
            ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
            if (!header.SequenceEqual(signature)) return false;
            Span<byte> end = stackalloc byte[12];
            file.Seek(-end.Length, SeekOrigin.End);
            file.ReadExactly(end);
            ReadOnlySpan<byte> endChunk = [0, 0, 0, 0, 73, 69, 78, 68, 174, 66, 96, 130];
            return end.SequenceEqual(endChunk);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidDataException)
        {
            return false;
        }
    }

    private static void WriteAtomic(string path, byte[] bytes)
    {
        var temporary = path + ".tmp";
        File.WriteAllBytes(temporary, bytes);
        File.Move(temporary, path, true);
    }
    private sealed record RemovedRecord(string Id, string? ImagePath, string? ThumbnailPath);
    private static RemovedRecord Removed(object?[] row) => new((string)row[0]!, (string?)row[1], (string?)row[2]);
    private static long NextCopyTime(NativeSqlite db) => Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        db.Scalar("SELECT COALESCE(MAX(copied_at),0)+1 FROM entries"));

    private static List<RemovedRecord> Prune(NativeSqlite db, int limit)
    {
        var offset = Math.Clamp(limit, 10, 10000);
        const string tail = "FROM entries ORDER BY copied_at DESC,id DESC LIMIT -1 OFFSET ?";
        var removed = db.Query("SELECT id,image_path,thumbnail_path " + tail, offset).Select(Removed).ToList();
        if (removed.Count > 0) db.Execute("DELETE FROM entries WHERE id IN (SELECT id " + tail + ")", offset);
        return removed;
    }

    public Task<HistoryChange> SetFavoriteAsync(string id, bool? favorite = null) => ChangeRecordAsync(id, (db, record) =>
    {
        var value = favorite ?? !record.IsFavorite;
        if (record.IsFavorite == value) return record;
        var pinned = value && record.IsPinned;
        db.Execute("UPDATE entries SET favorite=?,pinned=? WHERE id=?", value, pinned, id);
        return record with { IsFavorite = value, IsPinned = pinned };
    });

    public Task<HistoryChange> SetPinnedAsync(string id, bool? pinned = null) => ChangeRecordAsync(id, (db, record) =>
    {
        var value = pinned ?? !record.IsPinned;
        if (!record.IsFavorite || record.IsPinned == value) return record;
        db.Execute("UPDATE entries SET pinned=? WHERE id=?", value, id);
        return record with { IsPinned = value };
    });

    public async Task<DateTimeOffset?> TouchAsync(string id) => (await TouchChangeAsync(id).ConfigureAwait(false)).Updated?.CopiedAt;

    public Task<HistoryChange> TouchChangeAsync(string id) => ChangeRecordAsync(id, (db, record) =>
    {
        var now = NextCopyTime(db);
        db.Execute("UPDATE entries SET copied_at=? WHERE id=?", now, id);
        return record with { CopiedAt = DateTimeOffset.FromUnixTimeMilliseconds(now) };
    });

    private Task<HistoryChange> ChangeRecordAsync(string id, Func<NativeSqlite, ClipboardRecord, ClipboardRecord> change) => RunAsync(db =>
    {
        ClipboardRecord? updated = null;
        db.Transaction(() =>
        {
            var record = db.Query($"SELECT {Columns} FROM entries WHERE id=?", id).Select(Record).SingleOrDefault();
            if (record is null) return;
            var next = change(db, record);
            if (next != record) updated = next;
        });
        return CompleteChange(db, updated, []);
    });

    public Task<HistoryChange> DeleteAsync(string id) => RunAsync(db =>
    {
        List<RemovedRecord> removed = [];
        db.Transaction(() =>
        {
            removed = db.Query("SELECT id,image_path,thumbnail_path FROM entries WHERE id=?", id).Select(Removed).ToList();
            if (removed.Count > 0) db.Execute("DELETE FROM entries WHERE id=?", id);
        });
        return CompleteChange(db, null, removed);
    });
    public Task<AppLanguage> ReadLanguageAsync() => Task.Run(() =>
    {
        if (!File.Exists(DatabasePath)) return AppLanguage.System;
        try
        {
            using var db = new NativeSqlite(DatabasePath, readOnly: true);
            return ParseLanguage(db.Query("SELECT value FROM settings WHERE key='language'").FirstOrDefault()?[0] as string);
        }
        catch (IOException) { return AppLanguage.System; } // Normal initialization reports storage errors.
    });

    private static AppLanguage ParseLanguage(string? value) =>
        Enum.TryParse<AppLanguage>(value, out var language) && Enum.IsDefined(language) ? language : AppLanguage.System;

    public Task SaveLanguageAsync(AppLanguage language) => RunAsync(db =>
    {
        db.Execute("INSERT INTO settings(key,value) VALUES('language',?) ON CONFLICT(key) DO UPDATE SET value=excluded.value", language.ToString());
        return true;
    });

    public Task SaveLayoutAsync(HistoryLayout layout) => RunAsync(db =>
    {
        db.Execute("INSERT INTO settings(key,value) VALUES('layout',?) ON CONFLICT(key) DO UPDATE SET value=excluded.value", layout.ToString());
        return true;
    });

    public Task<AppSettings> LoadSettingsAsync() => RunAsync(db =>
    {
        var values = db.Query("SELECT key,value FROM settings").ToDictionary(r => (string)r[0]!, r => (string)r[1]!);
        var theme = values.TryGetValue("theme", out var t) && Enum.TryParse<ThemeMode>(t, out var mode) && Enum.IsDefined(mode) ? mode : ThemeMode.System;
        var enabled = !values.TryGetValue("recording", out var e) || e != "False";
        var limit = ParseHistoryLimit(values.GetValueOrDefault("limit"));
        var backdrop = values.TryGetValue("backdrop", out var b) && Enum.TryParse<BackdropLevel>(b, out var level) && Enum.IsDefined(level) ? level : BackdropLevel.Strong;
        var sort = values.TryGetValue("favorite_sort", out var f) && Enum.TryParse<FavoriteSortMode>(f, out var order) && Enum.IsDefined(order) ? order : FavoriteSortMode.RecentCopy;
        var modifiers = values.TryGetValue("hotkey_modifiers", out var hm) && uint.TryParse(hm, out var m) && m is > 0 and <= 7 ? m : 1u;
        var key = values.TryGetValue("hotkey_key", out var hk) && uint.TryParse(hk, out var k) && (k is >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A or >= 0x70 and <= 0x7A) ? k : 0x56u;
        var language = ParseLanguage(values.GetValueOrDefault("language"));
        var layout = Enum.TryParse<HistoryLayout>(values.GetValueOrDefault("layout"), out var view) && Enum.IsDefined(view) ? view : HistoryLayout.Cards;
        return new AppSettings(theme, enabled, limit, backdrop, sort, modifiers, key, language, layout);
    });
    private static int ParseHistoryLimit(string? value) =>
        int.TryParse(value, out var limit) ? Math.Clamp(limit, 10, 10000) : 500;

    public Task<HistoryChange> SaveSettingsAsync(AppSettings settings, bool enforceHistoryLimit = false) => RunAsync(db =>
    {
        var limit = Math.Clamp(settings.HistoryLimit, 10, 10000);
        List<RemovedRecord> removed = [];
        db.Transaction(() =>
        {
            var previousLimit = ParseHistoryLimit(db.Query("SELECT value FROM settings WHERE key='limit'").SingleOrDefault()?[0] as string);
            db.Execute("INSERT INTO settings(key,value) VALUES('hotkey_modifiers',?) ON CONFLICT(key) DO UPDATE SET value=excluded.value", settings.HotkeyModifiers.ToString());
            db.Execute("INSERT INTO settings(key,value) VALUES('hotkey_key',?) ON CONFLICT(key) DO UPDATE SET value=excluded.value", settings.HotkeyKey.ToString());
            foreach (var pair in new[] { ("theme", settings.Theme.ToString()), ("recording", settings.RecordingEnabled.ToString()), ("limit", limit.ToString()), ("backdrop", settings.Backdrop.ToString()), ("favorite_sort", settings.FavoriteSort.ToString()), ("language", settings.Language.ToString()), ("layout", settings.Layout.ToString()) })
                db.Execute("INSERT INTO settings(key,value) VALUES(?,?) ON CONFLICT(key) DO UPDATE SET value=excluded.value", pair.Item1, pair.Item2);
            if (enforceHistoryLimit || limit != previousLimit) removed = Prune(db, limit);
        });
        return CompleteChange(db, null, removed);
    });

    public Task<HistoryChange> ClearAsync(bool allData) => RunAsync(db =>
    {
        db.Execute("PRAGMA secure_delete=ON");
        db.Transaction(() => { db.Execute("DELETE FROM entries"); if (allData) db.Execute("DELETE FROM settings"); });
        _scanOrphans = true;
        _compactDatabase = true;
        _retryCompactionAfter = default;
        return CompleteChange(db, null, [], cleared: true);
    });
    // Used only after the user confirms clearing ALL data when initialization failed.
    // Migrations never call this method, and initialization never deletes existing data.
    public async Task ResetBrokenDataAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                _ready = false;
                HistoryChanged();
                _pendingFiles.Clear();
                _compactDatabase = false;
                foreach (var name in new[] { "history.db", "history.db-wal", "history.db-shm" })
                {
                    var path = Path.Combine(RootPath, name);
                    if (File.Exists(path)) File.Delete(path);
                }
                if (Directory.Exists(ImagesPath))
                    foreach (var file in Directory.EnumerateFiles(ImagesPath)) File.Delete(file);
            }).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
        await InitializeAsync().ConfigureAwait(false);
    }
    public string ResolveFile(string relative)
    {
        var full = Path.GetFullPath(Path.Combine(RootPath, relative));
        if (!full.StartsWith(ImagesPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(L("ImagePathOutsideStorage"));
        return full;
    }
    private HistoryChange CompleteChange(NativeSqlite db, ClipboardRecord? updated, List<RemovedRecord> removed,
        bool cleared = false)
    {
        var previous = Revision;
        if (updated is not null || removed.Count > 0 || cleared) HistoryChanged();
        foreach (var record in removed) RememberImageFiles(record.ImagePath, record.ThumbnailPath);
        RetryCleanup(db);
        return new HistoryChange(previous, Revision, updated, removed.Select(record => record.Id).ToArray(), cleared, CleanupPending);
    }

    public Task<bool> RetryPendingCleanupAsync() => RunAsync(db =>
    {
        RetryCleanup(db);
        return CleanupPending;
    });

    private string? TryResolveImageFile(string? relativePath)
    {
        if (relativePath is null) return null;
        try { return ResolveFile(relativePath); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or InvalidDataException) { return null; }
    }

    private void RememberImageFiles(string? image, string? thumbnail)
    {
        if (TryResolveImageFile(image) is { } path) _pendingFiles.Add(path);
        if (TryResolveImageFile(thumbnail) is { } thumbnailPath) _pendingFiles.Add(thumbnailPath);
    }

    private void RetryCleanup(NativeSqlite db)
    {
        // Maintenance after a successful commit must never turn it into a failed user operation.
        try
        {
            if (_scanOrphans)
            {
                foreach (var file in Directory.EnumerateFiles(ImagesPath)) _pendingFiles.Add(file);
                _scanOrphans = false;
            }
            if (_pendingFiles.Count > 0)
            {
                foreach (var row in db.ReadRows("SELECT image_path,thumbnail_path FROM entries WHERE image_path IS NOT NULL OR thumbnail_path IS NOT NULL"))
                    foreach (var value in row)
                        if (TryResolveImageFile(value as string) is { } livePath) _pendingFiles.Remove(livePath);

                foreach (var file in _pendingFiles.ToArray())
                {
                    try { File.Delete(file); _pendingFiles.Remove(file); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        if (_compactDatabase && DateTimeOffset.UtcNow >= _retryCompactionAfter)
        {
            _retryCompactionAfter = DateTimeOffset.UtcNow.AddSeconds(30);
            try
            {
                if (db.Query("PRAGMA wal_checkpoint(TRUNCATE)")[0][0] is 0L)
                {
                    db.Execute("VACUUM");
                    _compactDatabase = db.Query("PRAGMA wal_checkpoint(TRUNCATE)")[0][0] is not 0L;
                }
            }
            catch (IOException) { }
        }
        Volatile.Write(ref _cleanupPending, _scanOrphans || _pendingFiles.Count > 0 || _compactDatabase);
    }
}
