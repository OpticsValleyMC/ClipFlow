using System.Text.Json;
using System.Text;
using static ClipFlow.Core.LocalizedStrings;
namespace ClipFlow.Core;

public sealed class HistoryStore : IDisposable
{
    public const int SchemaVersion = 5;
    public string RootPath { get; }
    public string DatabasePath => Path.Combine(RootPath, "history.db");
    public string ImagesPath => Path.Combine(RootPath, "images");
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _searchGate = new(1, 1);
    private readonly HashSet<string> _pendingFiles = new(StringComparer.OrdinalIgnoreCase);
    private NativeSqlite? _database;
    private NativeSqlite? _searchDatabase;
    private bool _disposed;
    private bool _scanOrphans, _compactDatabase, _checkpointWal, _cleanupPending;
    private DateTimeOffset _retryCompactionAfter, _retryCheckpointAfter;
    private long _revision;
    public long Revision => Interlocked.Read(ref _revision);
    public bool CleanupPending => Volatile.Read(ref _cleanupPending);
    public HistoryStore(string rootPath) => RootPath = Path.GetFullPath(rootPath);

    private Task<T> RunAsync<T>(Func<NativeSqlite, T> work, CancellationToken cancellationToken = default) =>
        RunSerializedAsync(() => work(_database ?? throw new InvalidOperationException(L("DbNotReady"))), cancellationToken);

    private async Task<T> RunSerializedAsync<T>(Func<T> work,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return work();
            }, cancellationToken).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    public Task<bool> InitializeAsync() => RunSerializedAsync(Initialize);

    private bool Initialize()
    {
        if (_database is null)
        {
            Directory.CreateDirectory(RootPath);
            var db = new NativeSqlite(DatabasePath);
            try
            {
                db.Execute("PRAGMA journal_mode=WAL");
                db.Execute("PRAGMA synchronous=FULL");
                // Cover every deletion on the writer, including migration and retention pruning.
                db.Execute("PRAGMA secure_delete=ON");
                Migrate(db);
                Directory.CreateDirectory(ImagesPath);
            }
            catch
            {
                db.Dispose();
                throw;
            }
            Volatile.Write(ref _database, db);
        }
        HistoryChanged();
        _scanOrphans = true;
        RetryCleanup(_database);
        return true;
    }

    private static void Migrate(NativeSqlite db)
    {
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
    }

    private const string MetadataColumns = "hash,image_path,thumbnail_path,width,height,created_at,copied_at,favorite,pinned";
    private const string Columns = "id,kind,text," + MetadataColumns + ",formats";
    private static readonly string PreviewSelect =
        $"SELECT id,kind,CASE WHEN text IS NOT NULL THEN clipflow_search(text,2) END,{MetadataColumns}," +
        $"CASE WHEN kind IN ({(int)ContentKind.Files},{(int)ContentKind.Image}) THEN formats END," +
        $"CASE WHEN kind={(int)ContentKind.Text} AND text IS NOT NULL THEN clipflow_search(text,1) END," +
        "CASE WHEN text IS NOT NULL THEN clipflow_search(text,3) ELSE 0 END FROM entries";

    private static ContentKind StoredKind(long kind) => kind switch
    {
        (long)ContentKind.Image => ContentKind.Image,
        (long)ContentKind.Files => ContentKind.Files,
        _ => ContentKind.Text
    };

    private static ClipboardFormats? TryDeserializeFormats(string? formats, ContentKind kind, out bool corrupted)
    {
        corrupted = false;
        if (formats is null || kind is not (ContentKind.Image or ContentKind.Files)) return null;
        try { return JsonSerializer.Deserialize<ClipboardFormats>(formats); }
        catch (JsonException) { corrupted = true; return null; }
    }

    private static ClipboardRecord Record(object?[] r)
    {
        var kind = StoredKind((long)r[1]!);
        var formats = TryDeserializeFormats(r[12] as string, kind, out var corrupted);
        return new((string)r[0]!, kind, (string?)r[2], (string)r[3]!,
            (string?)r[4], (string?)r[5], (int)(long)r[6]!, (int)(long)r[7]!,
            DateTimeOffset.FromUnixTimeMilliseconds((long)r[8]!), DateTimeOffset.FromUnixTimeMilliseconds((long)r[9]!),
            (long)r[10]! != 0, (long)r[11]! != 0, formats, corrupted);
    }

    private static HistoryPreview PreviewRow(object?[] r)
    {
        var record = Record(r);
        var link = r[13] is string url ? new Uri(url) : null;
        var length = (int)(long)r[14]!;
        return new(record with { Text = null }, record.Text, link, length);
    }

    private static HistoryPreview? ReadPreviewById(NativeSqlite db, string id) =>
        db.QueryWithTextFunctions(PreviewSelect + " WHERE id=?", id).Select(PreviewRow).SingleOrDefault();

    public Task<List<ClipboardRecord>> LoadAsync() => RunAsync(db => db.Query($"SELECT {Columns} FROM entries ORDER BY copied_at DESC,id DESC").Select(Record).ToList());

    // Keep only bounded previews, link flags, text length, and image/file metadata in the main index.
    public Task<List<HistoryPreview>> LoadHistoryIndexAsync() => RunAsync(db =>
        db.QueryWithTextFunctions(PreviewSelect + " ORDER BY copied_at DESC,id DESC").Select(PreviewRow).ToList());

    public Task<ClipboardRecord?> FindAsync(string id) => RunAsync(db =>
        db.Query($"SELECT {Columns} FROM entries WHERE id=?", id).Select(Record).SingleOrDefault());

    public Task<bool> ExistsAsync(string id) => RunAsync(db =>
        db.Scalar("SELECT EXISTS(SELECT 1 FROM entries WHERE id=?)", id) != 0);

    public Task<Dictionary<string, string?>> LoadTextsAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken = default)
    {
        if (ids.Count == 0) return Task.FromResult(new Dictionary<string, string?>(StringComparer.Ordinal));
        var distinct = ids.Distinct(StringComparer.Ordinal).ToArray();
        return RunSearchAsync(db =>
        {
            var texts = new Dictionary<string, string?>(distinct.Length, StringComparer.Ordinal);
            const int batchSize = 200;
            for (var offset = 0; offset < distinct.Length; offset += batchSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = Math.Min(batchSize, distinct.Length - offset);
                var placeholders = string.Join(',', Enumerable.Repeat("?", count));
                var parameters = new object?[count];
                for (var i = 0; i < count; i++) parameters[i] = distinct[offset + i];
                foreach (var row in db.ReadRows($"SELECT id,text FROM entries WHERE id IN ({placeholders})", parameters))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    texts[(string)row[0]!] = row[1] as string;
                }
            }
            return texts;
        }, cancellationToken);
    }

    public Task<HistoryPage> LoadPageAsync(string query, bool favoritesOnly, HistoryCursor? after = null,
        CancellationToken cancellationToken = default) => query.Length == 0
        ? RunAsync(db => ReadPage(db, query, favoritesOnly, after, cancellationToken), cancellationToken)
        : RunSearchAsync(db => ReadPage(db, query, favoritesOnly, after, cancellationToken), cancellationToken);

    public Task<Dictionary<string, string>> SearchIndexAsync(string query, CancellationToken cancellationToken = default) =>
        query.Length == 0
            ? Task.FromResult(new Dictionary<string, string>(StringComparer.Ordinal))
            : RunSearchAsync(db =>
            {
                const string sql = """
                    SELECT id, preview
                    FROM (
                        SELECT id, clipflow_search(text, 0) AS preview
                        FROM entries WHERE text IS NOT NULL
                        ORDER BY copied_at DESC, id DESC LIMIT -1
                    )
                    WHERE preview IS NOT NULL
                    """;
                var rows = db.Search(sql, query, cancellationToken);
                var matches = new Dictionary<string, string>(rows.Count, StringComparer.Ordinal);
                foreach (var row in rows)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    matches[(string)row[0]!] = (string)row[1]!;
                }
                return matches;
            }, cancellationToken);

    private async Task<T> RunSearchAsync<T>(Func<NativeSqlite, T> work, CancellationToken token)
    {
        await _searchGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (Volatile.Read(ref _database) is null) throw new InvalidOperationException(L("DbNotReady"));
                _searchDatabase ??= new NativeSqlite(DatabasePath, readOnly: true);
                return work(_searchDatabase);
            }, token).ConfigureAwait(false);
        }
        finally { _searchGate.Release(); }
    }

    private const int PreviewBytes = 2048;

    private static string DecodePreview(byte[] bytes)
    {
        if (bytes.Length <= PreviewBytes) return Encoding.UTF8.GetString(bytes);

        // The extra byte tells us whether the cut falls inside a UTF-8 sequence.
        var end = PreviewBytes;
        while (end > 0 && (bytes[end] & 0xC0) == 0x80) end--;
        return Encoding.UTF8.GetString(bytes, 0, end);
    }

    private HistoryPage ReadPage(NativeSqlite db, string query, bool favoritesOnly, HistoryCursor? after, CancellationToken token)
    {
        // Stamp the page before starting the SQLite snapshot. A concurrent write may make it stale.
        var revision = Revision;
        var searching = query.Length > 0;
        var where = favoritesOnly ? "favorite=1" : "1=1";
        var parameters = new List<object?>();
        if (after is not null)
        {
            where += " AND (copied_at,id)<(?,?)";
            parameters.Add(after.CopiedAt.ToUnixTimeMilliseconds());
            parameters.Add(after.Id);
        }
        const string order = "ORDER BY copied_at DESC,id DESC";
        const int pageLimit = HistoryPage.Size + 1;
        // The inner LIMIT keeps SQLite from flattening the preview into the filter and evaluating it twice.
        var sql = searching ? $"""
            SELECT id,kind,preview,{MetadataColumns},NULL,
                   CASE WHEN kind={(int)ContentKind.Text} THEN clipflow_search(text,1) END
            FROM (
                SELECT * FROM (
                    SELECT id,kind,text,{MetadataColumns},clipflow_search(text,0) AS preview
                    FROM entries WHERE {where} AND text IS NOT NULL
                    {order} LIMIT -1
                )
                WHERE preview IS NOT NULL
                LIMIT {pageLimit}
            )
            {order}
            """ : $"""
            SELECT id,kind,CASE WHEN text IS NOT NULL THEN coalesce(substr(CAST(text AS BLOB),1,{PreviewBytes + 1}),X'') END,
                   {MetadataColumns},NULL
            FROM entries WHERE {where} {order} LIMIT {pageLimit}
            """;
        var rows = searching ? db.Search(sql, query, token, parameters.ToArray())
            : db.ReadRows(sql, parameters.ToArray(), blobColumn: 2).ToList();
        var items = new List<HistoryPreview>(Math.Min(rows.Count, HistoryPage.Size));
        foreach (var row in rows.Take(HistoryPage.Size))
        {
            token.ThrowIfCancellationRequested();
            if (searching)
            {
                var record = Record(row);
                items.Add(new HistoryPreview(record with { Text = null }, record.Text, row[13] is string url ? new Uri(url) : null));
                continue;
            }
            // Determine completeness before dropping a partial character that could end a URL.
            var prefix = (byte[]?)row[2];
            var decoded = prefix is null ? null : DecodePreview(prefix);
            if (prefix is { Length: > PreviewBytes } && string.IsNullOrWhiteSpace(decoded))
            {
                // Indentation consumed the entire quick-view prefix. Let SQLite find
                // the first visible characters without loading the full string here.
                if (ReadPreviewById(db, (string)row[0]!) is { } preview) items.Add(preview);
                continue;
            }
            row[2] = decoded;
            items.Add(HistoryPreview.FromRecord(Record(row), textComplete: prefix is null || prefix.Length <= PreviewBytes));
        }
        var next = rows.Count > HistoryPage.Size ? HistoryCursor.FromRecord(items[^1].Metadata) : null;
        return new HistoryPage(items, next, revision);
    }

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
        return CompleteChange(db, updated, removed, preview: updated is null ? null : HistoryPreview.FromRecord(updated, keepFormats: true));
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
            return updated is null ? null : CompleteChange(db, updated, removed, preview: HistoryPreview.FromRecord(updated, keepFormats: true));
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
        const string tail = "FROM entries WHERE favorite=0 AND pinned=0 ORDER BY copied_at DESC,id DESC LIMIT -1 OFFSET ?";
        var removed = db.Query("SELECT id,image_path,thumbnail_path " + tail, offset).Select(Removed).ToList();
        if (removed.Count > 0) db.Execute("DELETE FROM entries WHERE id IN (SELECT id " + tail + ")", offset);
        return removed;
    }

    public Task<HistoryChange> SetFavoriteAsync(string id, bool? favorite = null, int? historyLimit = null) => RunAsync(db =>
    {
        HistoryPreview? preview = null;
        List<RemovedRecord> removed = [];
        db.Transaction(() =>
        {
            var current = ReadPreviewById(db, id);
            if (current is null) return;
            var record = current.Metadata;
            var value = favorite ?? !record.IsFavorite;
            if (record.IsFavorite == value) return;
            var pinned = value && record.IsPinned;
            db.Execute("UPDATE entries SET favorite=?,pinned=? WHERE id=?", value, pinned, id);
            preview = current with { Metadata = record with { IsFavorite = value, IsPinned = pinned } };
            if (!value)
            {
                var limit = historyLimit ?? ParseHistoryLimit(db.Query("SELECT value FROM settings WHERE key='limit'").SingleOrDefault()?[0] as string);
                removed = Prune(db, limit);
                if (removed.Any(item => item.Id == id)) preview = null;
            }
        });
        return CompleteChange(db, preview?.Metadata, removed, preview: preview);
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
        HistoryPreview? preview = null;
        db.Transaction(() =>
        {
            var current = ReadPreviewById(db, id);
            if (current is null) return;
            var next = change(db, current.Metadata);
            if (next != current.Metadata) preview = current with { Metadata = next };
        });
        return CompleteChange(db, preview?.Metadata, [], preview: preview);
    });

    public Task<HistoryChange> DeleteAsync(string id) => RunAsync(db =>
    {
        List<RemovedRecord> removed = [];
        db.Transaction(() =>
        {
            removed = db.Query("SELECT id,image_path,thumbnail_path FROM entries WHERE id=?", id).Select(Removed).ToList();
            if (removed.Count > 0) db.Execute("DELETE FROM entries WHERE id=?", id);
        });
        return CompleteChange(db, null, removed, immediateCheckpoint: true);
    });
    public Task<AppLanguage> ReadLanguageAsync() => RunSerializedAsync(() =>
    {
        try
        {
            if (_database is { } database) return ReadLanguage(database);
            if (!File.Exists(DatabasePath)) return AppLanguage.System;
            using var db = new NativeSqlite(DatabasePath, readOnly: true);
            return ReadLanguage(db);
        }
        catch (IOException) { return AppLanguage.System; } // Normal initialization reports storage errors.
    });

    private static AppLanguage ReadLanguage(NativeSqlite db) =>
        ParseLanguage(db.Query("SELECT value FROM settings WHERE key='language'").FirstOrDefault()?[0] as string);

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
        HistorySortMode ReadSort(string key) =>
            Enum.TryParse<HistorySortMode>(values.GetValueOrDefault(key), out var order) && Enum.IsDefined(order)
                ? order : HistorySortMode.RecentCopy;
        var modifiers = values.TryGetValue("hotkey_modifiers", out var hm) && uint.TryParse(hm, out var m) && m is > 0 and <= 7 ? m : 1u;
        var key = values.TryGetValue("hotkey_key", out var hk) && uint.TryParse(hk, out var k) && (k is >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A or >= 0x70 and <= 0x7A) ? k : 0x56u;
        var language = ParseLanguage(values.GetValueOrDefault("language"));
        var layout = Enum.TryParse<HistoryLayout>(values.GetValueOrDefault("layout"), out var view) && Enum.IsDefined(view) ? view : HistoryLayout.Cards;
        return new AppSettings(theme, enabled, limit, backdrop, ReadSort("favorite_sort"), modifiers, key, language, layout, ReadSort("recent_sort"));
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
            foreach (var pair in new[] { ("theme", settings.Theme.ToString()), ("recording", settings.RecordingEnabled.ToString()), ("limit", limit.ToString()), ("backdrop", settings.Backdrop.ToString()), ("favorite_sort", settings.FavoriteSort.ToString()), ("recent_sort", settings.RecentSort.ToString()), ("language", settings.Language.ToString()), ("layout", settings.Layout.ToString()) })
                db.Execute("INSERT INTO settings(key,value) VALUES(?,?) ON CONFLICT(key) DO UPDATE SET value=excluded.value", pair.Item1, pair.Item2);
            if (enforceHistoryLimit || limit != previousLimit) removed = Prune(db, limit);
        });
        return CompleteChange(db, null, removed);
    });

    public Task<HistoryChange> ClearAsync(bool allData) => RunAsync(db =>
    {
        List<RemovedRecord> assets = [];
        db.Transaction(() =>
        {
            assets = db.Query("SELECT id,image_path,thumbnail_path FROM entries WHERE image_path IS NOT NULL OR thumbnail_path IS NOT NULL")
                .Select(Removed).ToList();
            db.Execute("DELETE FROM entries");
            if (allData) db.Execute("DELETE FROM settings");
        });
        foreach (var record in assets) RememberImageFiles(record.ImagePath, record.ThumbnailPath);
        _scanOrphans = true;
        _compactDatabase = true;
        _checkpointWal = false;
        _retryCompactionAfter = default;
        return CompleteChange(db, null, [], cleared: true);
    });
    // Used only after the user confirms clearing ALL data when initialization failed.
    // Migrations never call this method, and initialization never deletes existing data.
    public Task ResetBrokenDataAsync() => RunSerializedAsync(() =>
    {
        _searchGate.Wait();
        try
        {
            CloseDatabase();
            HistoryChanged();
            _pendingFiles.Clear();
            _compactDatabase = false;
            _checkpointWal = false;
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
            {
                var path = DatabasePath + suffix;
                if (File.Exists(path)) File.Delete(path);
            }
            if (Directory.Exists(ImagesPath))
                foreach (var file in Directory.EnumerateFiles(ImagesPath))
                    if (IsManagedImageFile(file)) File.Delete(file);
            return Initialize();
        }
        finally { _searchGate.Release(); }
    });

    public void Dispose()
    {
        _gate.Wait();
        try
        {
            _searchGate.Wait();
            try { _disposed = true; CloseDatabase(); }
            finally { _searchGate.Release(); }
        }
        finally { _gate.Release(); }
    }

    private void CloseDatabase()
    {
        _searchDatabase?.Dispose();
        _searchDatabase = null;
        _database?.Dispose();
        Volatile.Write(ref _database, null);
    }

    public string ResolveFile(string relative)
    {
        var full = Path.GetFullPath(Path.Combine(RootPath, relative));
        if (!full.StartsWith(ImagesPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(L("ImagePathOutsideStorage"));
        return full;
    }

    public bool IsInsideStorage(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var root = RootPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return full.Equals(root, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return true;
        }
    }

    internal static bool IsManagedImageFile(string path)
    {
        var name = Path.GetFileName(path);
        ReadOnlySpan<char> stem;
        if (name.EndsWith(".thumb.png.tmp", StringComparison.OrdinalIgnoreCase)) stem = name.AsSpan(0, name.Length - 14);
        else if (name.EndsWith(".thumb.png", StringComparison.OrdinalIgnoreCase)) stem = name.AsSpan(0, name.Length - 10);
        else if (name.EndsWith(".png.tmp", StringComparison.OrdinalIgnoreCase)) stem = name.AsSpan(0, name.Length - 8);
        else if (name.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) stem = name.AsSpan(0, name.Length - 4);
        else return false;
        if (stem.Length != 64) return false;
        foreach (var ch in stem)
            if (!Uri.IsHexDigit(ch)) return false;
        return true;
    }

    private HistoryChange CompleteChange(NativeSqlite db, ClipboardRecord? updated, List<RemovedRecord> removed,
        bool cleared = false, HistoryPreview? preview = null, bool immediateCheckpoint = false)
    {
        var previous = Revision;
        if (updated is not null || removed.Count > 0 || cleared) HistoryChanged();
        foreach (var record in removed) RememberImageFiles(record.ImagePath, record.ThumbnailPath);
        if (removed.Count > 0)
        {
            _checkpointWal = true;
            if (immediateCheckpoint) _retryCheckpointAfter = default;
        }
        RetryCleanup(db);
        return new HistoryChange(previous, Revision, updated, removed.Select(record => record.Id).ToArray(), cleared, CleanupPending, preview);
    }

    public Task<bool> RetryPendingCleanupAsync() => RunAsync(db =>
    {
        RetryCleanup(db, forceMaintenance: true);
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

    private static bool IsCheckpointComplete(List<object?[]> result) =>
        result.Count > 0 && result[0][0] is 0L
        && (result[0].Length < 3 || (result[0][1] is long log && result[0][2] is long done && log == done));

    private void RetryCleanup(NativeSqlite db, bool forceMaintenance = false)
    {
        // Maintenance after a successful commit must never turn it into a failed user operation.
        try
        {
            if (_scanOrphans)
            {
                foreach (var file in Directory.EnumerateFiles(ImagesPath))
                    if (IsManagedImageFile(file)) _pendingFiles.Add(file);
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

        if (_compactDatabase && (forceMaintenance || DateTimeOffset.UtcNow >= _retryCompactionAfter) && _searchGate.Wait(0))
        {
            _retryCompactionAfter = DateTimeOffset.UtcNow.AddSeconds(30);
            try
            {
                if (IsCheckpointComplete(db.Query("PRAGMA wal_checkpoint(TRUNCATE)")))
                {
                    db.Execute("VACUUM");
                    _compactDatabase = !IsCheckpointComplete(db.Query("PRAGMA wal_checkpoint(TRUNCATE)"));
                    if (!_compactDatabase) _checkpointWal = false;
                }
            }
            catch (IOException) { }
            finally { _searchGate.Release(); }
        }
        else if (_checkpointWal && !_compactDatabase && (forceMaintenance || DateTimeOffset.UtcNow >= _retryCheckpointAfter) && _searchGate.Wait(0))
        {
            _retryCheckpointAfter = DateTimeOffset.UtcNow.AddSeconds(5);
            try
            {
                if (IsCheckpointComplete(db.Query("PRAGMA wal_checkpoint(TRUNCATE)")))
                    _checkpointWal = false;
            }
            catch (IOException) { }
            finally { _searchGate.Release(); }
        }
        Volatile.Write(ref _cleanupPending, _scanOrphans || _pendingFiles.Count > 0 || _compactDatabase || _checkpointWal);
    }
}
