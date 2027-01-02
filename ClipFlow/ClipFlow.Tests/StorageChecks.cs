using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using ClipFlow.Core;

internal static class StorageChecks
{
    private static readonly byte[] SamplePng = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aP3sAAAAASUVORK5CYII=");

    public static async Task RunAsync(string parent, Action<bool, string> check)
    {
        for (var version = 3; version <= 5; version++)
            await UpgradeAsync(Path.Combine(parent, $"upgrade-{version}"), version, check);
        await RetentionAsync(Path.Combine(parent, "retention-reference"), check);
        await RecoveryAsync(parent, check);
        await ConcurrentImageSafetyAsync(Path.Combine(parent, "concurrent-images"), check);
        await DeferredCopySessionAsync(Path.Combine(parent, "deferred-session"), check);
        await EdgeCasesAsync(Path.Combine(parent, "edge-cases"), check);
    }

    private static byte[] MakePng(string tag)
    {
        var data = Encoding.ASCII.GetBytes("Comment\0" + tag);
        var chunk = new byte[12 + data.Length];
        BinaryPrimitives.WriteInt32BigEndian(chunk, data.Length);
        "tEXt"u8.CopyTo(chunk.AsSpan(4));
        data.AsSpan().CopyTo(chunk.AsSpan(8));
        var crc = 0xFFFF_FFFFu;
        foreach (var b in chunk.AsSpan(4, 4 + data.Length))
        {
            crc ^= b;
            for (var bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB8_8320u : crc >> 1;
        }
        BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(8 + data.Length), ~crc);
        return [.. SamplePng[..^12], .. chunk, .. SamplePng[^12..]];
    }

    private static void CreateOldIndexes(NativeSqlite db)
    {
        db.Execute("CREATE INDEX idx_favorite ON entries(favorite,copied_at DESC,id DESC)");
        db.Execute("CREATE INDEX idx_favorite_pinned ON entries(favorite,pinned DESC,copied_at DESC)");
        db.Execute("CREATE INDEX idx_kind ON entries(kind,copied_at DESC)");
    }

    private static async Task UpgradeAsync(string root, int version, Action<bool, string> check)
    {
        var imagesDir = Path.Combine(root, "images");
        Directory.CreateDirectory(imagesDir);
        var path = Path.Combine(root, "history.db");
        var imgHash = new string('A', 64);
        var imgRel = Path.Combine("images", imgHash + ".png");
        var imgThumbRel = Path.Combine("images", imgHash + ".thumb.png");
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aP3sAAAAASUVORK5CYII=");
        File.WriteAllBytes(Path.Combine(imagesDir, imgHash + ".png"), png);
        File.WriteAllBytes(Path.Combine(imagesDir, imgHash + ".thumb.png"), png);

        using (var db = new NativeSqlite(path))
        {
            db.Execute("CREATE TABLE entries(id TEXT PRIMARY KEY,kind INTEGER NOT NULL,text TEXT,hash TEXT NOT NULL,image_path TEXT,width INTEGER NOT NULL DEFAULT 0,height INTEGER NOT NULL DEFAULT 0,created_at INTEGER NOT NULL,copied_at INTEGER NOT NULL,favorite INTEGER NOT NULL DEFAULT 0,thumbnail_path TEXT,pinned INTEGER NOT NULL DEFAULT 0)");
            db.Execute("CREATE TABLE settings(key TEXT PRIMARY KEY,value TEXT NOT NULL)");
            db.Execute("INSERT INTO settings VALUES('theme','Dark')");
            db.Execute("CREATE UNIQUE INDEX idx_content ON entries(kind,hash)");
            db.Execute("INSERT INTO entries VALUES('kept',0,?,'legacy',NULL,0,0,3,7,1,NULL,1)", "a\0B😀");
            db.Execute("INSERT INTO entries VALUES('ord',0,'ordinary row','ord-hash',NULL,0,0,2,5,0,NULL,0)");
            db.Execute("INSERT INTO entries VALUES('img',1,NULL,?,?,1,1,1,4,0,?,0)", imgHash, imgRel, imgThumbRel);
            if (version == 3)
            {
                db.Execute("CREATE INDEX idx_copied ON entries(copied_at DESC)");
                db.Execute("CREATE INDEX idx_favorite ON entries(favorite,copied_at DESC)");
                db.Execute("CREATE INDEX idx_favorite_pinned ON entries(favorite,pinned DESC,copied_at DESC)");
                db.Execute("CREATE INDEX idx_kind ON entries(kind,copied_at DESC)");
            }
            else
            {
                db.Execute("CREATE INDEX idx_copied ON entries(copied_at DESC,id DESC)");
                CreateOldIndexes(db);
            }
            if (version == 5)
            {
                var validImageFormats = JsonSerializer.Serialize(new ClipboardFormats(Image: new ImageFileDetails(LocalBytes: (ulong)png.Length)));
                db.Execute("ALTER TABLE entries ADD COLUMN formats TEXT");
                db.Execute("UPDATE entries SET formats='legacy-format' WHERE id='kept'");
                db.Execute("UPDATE entries SET formats=? WHERE id='img'", validImageFormats);
                db.Execute("CREATE INDEX idx_images ON entries(width)"); // Force DDL failure after other indexes changed.
            }
            db.Execute($"PRAGMA user_version={version}");
        }
        using var store = new HistoryStore(root);
        if (version == 5)
        {
            var rejected = false;
            try { await store.InitializeAsync(); }
            catch (IOException) { rejected = true; }
            using var db = new NativeSqlite(path);
            var favIndexSql = db.Query("SELECT sql FROM sqlite_master WHERE type='index' AND name='idx_favorite'")
                .SingleOrDefault()?[0] as string;
            check(rejected && db.Scalar("PRAGMA user_version") == 5 &&
                db.Scalar("SELECT count(*) FROM sqlite_master WHERE name IN ('idx_kind','idx_favorite_pinned')") == 2 &&
                db.Scalar("SELECT count(*) FROM sqlite_master WHERE name='idx_ordinary'") == 0 &&
                favIndexSql is not null && !favIndexSql.Contains("WHERE", StringComparison.OrdinalIgnoreCase) &&
                (string)db.Query("PRAGMA integrity_check")[0][0]! == "ok",
                "failed v6 migration rolls back all index changes, restores non-partial idx_favorite and preserves integrity");
            db.Execute("DROP INDEX idx_images");
        }
        await store.InitializeAsync();
        var index = await store.LoadHistoryIndexAsync();
        var kept = index.Single(r => r.Metadata.Id == "kept");
        var ord = index.Single(r => r.Metadata.Id == "ord");
        var img = index.Single(r => r.Metadata.Id == "img");
        check(index.Count == 3 &&
            kept.Metadata is { Id: "kept", IsFavorite: true, IsPinned: true, Text: null } && kept.Text == "a\0B😀" &&
            kept.TextLength == 5 && kept.Metadata.CreatedAt.ToUnixTimeMilliseconds() == 3 && kept.Metadata.CopiedAt.ToUnixTimeMilliseconds() == 7 &&
            ord.Metadata is { Id: "ord", IsFavorite: false, IsPinned: false, Text: null } && ord.Text == "ordinary row" &&
            img.Metadata is { Id: "img", Kind: ContentKind.Image, IsFavorite: false, IsPinned: false } &&
            img.Metadata.ImagePath == imgRel && img.Metadata.ThumbnailPath == imgThumbRel &&
            File.Exists(store.ResolveFile(imgRel)) && File.Exists(store.ResolveFile(imgThumbRel)) &&
            (version != 5 || (img.Metadata.Formats?.Image?.LocalBytes == (ulong)png.Length && !img.Metadata.HasCorruptedMetadata)) &&
            (await store.SearchIndexAsync("\0b😀")).ContainsKey("kept") && (await store.LoadSettingsAsync()).Theme == ThemeMode.Dark,
            $"v{version} preserves pinned, ordinary and image rows, embedded NUL, UTF-16 length, time, settings and Unicode search");
        using (var db = new NativeSqlite(path))
        {
            check(db.Scalar("PRAGMA user_version") == HistoryStore.SchemaVersion &&
                (string)db.Query("PRAGMA integrity_check")[0][0]! == "ok" &&
                db.Scalar("SELECT count(*) FROM sqlite_master WHERE type='index' AND name IN ('idx_content','idx_copied','idx_favorite','idx_ordinary','idx_images')") == 5 &&
                db.Scalar("SELECT count(*) FROM sqlite_master WHERE type='index' AND name IN ('idx_kind','idx_favorite_pinned','idx_merge_v1')") == 0 &&
                (version != 5 || (string)db.Query("SELECT formats FROM entries WHERE id='kept'")[0][0]! == "legacy-format"),
                $"v{version} migration installs v6 indexes, removes legacy indexes, retains raw metadata and keeps integrity");
        }
        if (version != 5)
        {
            await VerifyPostMigrationWritesAsync(store, version, check);
            return;
        }
        store.Dispose();
        // Exercise the reverse index migration only in this synthetic database.
        using (var db = new NativeSqlite(path))
        {
            db.Transaction(() =>
            {
                db.Execute("DROP INDEX idx_ordinary");
                db.Execute("DROP INDEX idx_images");
                db.Execute("DROP INDEX idx_favorite");
                CreateOldIndexes(db);
                db.Execute("PRAGMA user_version=5");
            });
            check(db.Scalar("SELECT count(*) FROM entries WHERE favorite=1 AND pinned=1") == 1 &&
                db.Scalar("PRAGMA user_version") == 5, "reverse migration restores v5 indexes without rewriting data");
        }
        using var reopened = new HistoryStore(root);
        await reopened.InitializeAsync();
        check((await reopened.LoadHistoryIndexAsync()).SequenceEqual(index), "reapplying v6 after rollback is lossless");
        await VerifyPostMigrationWritesAsync(reopened, version, check);
    }

    private static async Task VerifyPostMigrationWritesAsync(HistoryStore active, int version, Action<bool, string> check)
    {
        var added = await active.SaveAsync(ClipboardFormats.FromText($"post-upgrade-v{version}")!, 10);
        var favorited = await active.SetFavoriteAsync(added.Id, true, 10);
        var deleted = await active.DeleteAsync(added.Id);
        using var db = new NativeSqlite(active.DatabasePath);
        check(added.Text == $"post-upgrade-v{version}" &&
            favorited.Updated is { IsFavorite: true } && favorited.Updated.Id == added.Id &&
            deleted.RemovedIds.SequenceEqual([added.Id]) && await active.FindAsync(added.Id) is null &&
            (string)db.Query("PRAGMA integrity_check")[0][0]! == "ok",
            $"v{version} upgraded store supports post-migration save, favorite and delete with intact integrity");
    }

    private static async Task RetentionAsync(string root, Action<bool, string> check)
    {
        using var store = new HistoryStore(root);
        await store.InitializeAsync();
        using (var db = new NativeSqlite(store.DatabasePath))
        {
            db.Execute("""
                WITH RECURSIVE seq(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM seq WHERE i<450)
                INSERT INTO entries(id,kind,text,hash,created_at,copied_at,favorite,pinned)
                SELECT printf('%03d',i),0,'tie'||i,i,i,1,i=1,i=1 FROM seq
                """);
        }
        var trim = await store.SaveSettingsAsync(new AppSettings(HistoryLimit: 10));
        var expected = Enumerable.Range(441, 10)
            .Reverse()
            .Select(i => (Id: i.ToString("D3"), Text: (string?)$"tie{i}", IsFavorite: false))
            .Append((Id: "001", Text: (string?)"tie1", IsFavorite: true))
            .ToList();
        var actualAfterTrim = (await store.LoadAsync()).Select(x => (x.Id, x.Text, x.IsFavorite)).ToList();
        check(trim.RemovedIds.SequenceEqual(Enumerable.Range(2, 439).Reverse().Select(i => i.ToString("D3"))) &&
            actualAfterTrim.SequenceEqual(expected) &&
            (await store.FindAsync("001")) is { IsPinned: true },
            "tied multi-batch trim deletes exactly the announced tail and keeps pins");
        var random = new Random(716);
        for (var i = 0; i < 100; i++)
        {
            if (random.Next(3) == 0 && expected.Count > 0)
            {
                var at = random.Next(expected.Count);
                var old = expected[at];
                await store.SetFavoriteAsync(old.Id, !old.IsFavorite);
                expected[at] = (old.Id, old.Text, !old.IsFavorite);
            }
            else
            {
                var text = $"value-{random.Next(24)}";
                var saved = await store.SaveAsync(ClipboardFormats.FromText(text)!, 10);
                var prior = expected.FindIndex(x => x.Text == text);
                var next = prior < 0 ? (saved.Id, text, false) : expected[prior];
                if (prior >= 0) expected.RemoveAt(prior);
                expected.Insert(0, next);
            }
            if (expected.Count(x => !x.IsFavorite) > 10) expected.RemoveAt(expected.FindLastIndex(x => !x.IsFavorite));
            if (!(await store.LoadAsync()).Select(x => (x.Id, x.Text, x.IsFavorite)).SequenceEqual(expected))
                throw new InvalidOperationException($"Retention diverged at operation {i}.");
        }
        check(true, "100 deterministic recopy and favorite transitions match the independent retention model");
    }

    // No Dispose, finalizers or normal SQLite close. The child exits with a durable WAL,
    // spilled uncommitted WAL frames, an orphan image, and a stale managed temp file.
    public static async Task InterruptAsync(string testRoot, Guid testId)
    {
        var root = Path.Combine(testRoot, testId.ToString("N"), "interrupt");
        if (Directory.Exists(root)) throw new InvalidOperationException("Expected a fresh fixture.");
        using var store = new HistoryStore(root);
        await store.InitializeAsync();
        var record = await store.SaveAsync(ClipboardFormats.FromText("committed")!, 10);
        await store.SetFavoriteAsync(record.Id, true);
        await store.SetPinnedAsync(record.Id, true);
        await store.SaveAsync(new CapturedContent(ContentKind.Image, null, new string('A', 64), ImagePng: [1, 2, 3]), 10);
        var orphan = Path.Combine("images", new string('B', 64) + ".png");
        File.WriteAllBytes(store.ResolveFile(orphan), [4, 5, 6]);
        var staleTmp = Path.Combine("images", new string('C', 64) + ".png.tmp");
        File.WriteAllBytes(store.ResolveFile(staleTmp), [7, 8, 9]);
        var walBefore = new FileInfo(store.DatabasePath + "-wal").Length;
        using var db = new NativeSqlite(store.DatabasePath);
        db.Execute("PRAGMA cache_size=1");
        db.Execute("BEGIN IMMEDIATE");
        db.Execute("DELETE FROM entries WHERE favorite=1");
        db.Execute("INSERT INTO entries(id,kind,hash,image_path,created_at,copied_at) VALUES('partial',1,'partial',?,1,1)", orphan);
        var spillText = new string('W', 8192);
        for (var i = 0; i < 24; i++)
            db.Execute("INSERT INTO entries(id,kind,text,hash,created_at,copied_at) VALUES(?,0,?,?,?,?)",
                $"spill-{i:D2}", spillText, $"spill-hash-{i:D2}", 100 + i, 100 + i);
        if (new FileInfo(store.DatabasePath + "-wal").Length <= walBefore)
            throw new InvalidOperationException("Uncommitted transaction did not spill into WAL.");
        Environment.Exit(73);
    }

    private static async Task RecoveryAsync(string parent, Action<bool, string> check)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        start.ArgumentList.Add("--sqlite-interrupt");
        start.ArgumentList.Add(Path.GetFileName(parent));
        using var child = Process.Start(start)!;
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        var root = Path.Combine(parent, "interrupt");
        check(child.ExitCode == 73 && File.Exists(Path.Combine(root, "history.db-wal")), "child stops before WAL close");
        using var store = new HistoryStore(root);
        await store.InitializeAsync();
        var rows = await store.LoadAsync();
        var image = rows.Single(r => r.Kind == ContentKind.Image);
        var path = store.ResolveFile(image.ImagePath!);
        using var db = new NativeSqlite(store.DatabasePath);
        check(rows.Count == 2 &&
            rows.Single(r => r.Kind == ContentKind.Text) is { Text: "committed", IsFavorite: true, IsPinned: true } &&
            File.ReadAllBytes(path).SequenceEqual(new byte[] { 1, 2, 3 }) &&
            Directory.GetFiles(store.ImagesPath).Single() == path &&
            await store.FindAsync("partial") is null &&
            await store.FindAsync("spill-00") is null &&
            (string)db.Query("PRAGMA integrity_check")[0][0]! == "ok",
            "WAL recovery preserves confirmed commits and live image bytes, rolls back spilled uncommitted frames and removes orphan and stale temp files");
        db.Execute("INSERT INTO entries(id,kind,hash,image_path,created_at,copied_at) VALUES('alias',1,'alias',?,1,1)", image.ImagePath!.Replace('\\', '/').ToLowerInvariant());
        await store.DeleteAsync(image.Id);
        check(File.Exists(path), "normalized shared image reference survives deletion of one owner");
        await store.DeleteAsync("alias");
        check(!File.Exists(path), "last image owner releases the file");
    }

    private static async Task ConcurrentImageSafetyAsync(string root, Action<bool, string> check)
    {
        var timeoutRoot = Path.Combine(root, "writer-timeout");
        using (var seed = new HistoryStore(timeoutRoot))
            await seed.InitializeAsync();
        var timeoutHash = ContentIdentity.ImageHash([10, 20, 30, 255], 1, 1);
        var timeoutOrphanHash = ContentIdentity.ImageHash([99, 98, 97, 255], 1, 1);
        var timeoutOrigRel = Path.Combine("images", timeoutHash + ".png");
        var timeoutThumbRel = Path.Combine("images", timeoutHash + ".thumb.png");
        var timeoutOrphanRel = Path.Combine("images", timeoutOrphanHash + ".png");
        var timeoutOrigBytes = MakePng("timeout-orig");
        var timeoutThumbBytes = MakePng("timeout-thumb");
        var timeoutOrigPath = Path.Combine(timeoutRoot, timeoutOrigRel);
        var timeoutThumbPath = Path.Combine(timeoutRoot, timeoutThumbRel);
        var timeoutOrphanPath = Path.Combine(timeoutRoot, timeoutOrphanRel);
        File.WriteAllBytes(timeoutOrigPath, timeoutOrigBytes);
        File.WriteAllBytes(timeoutThumbPath, timeoutThumbBytes);
        File.WriteAllBytes(timeoutOrphanPath, MakePng("timeout-orphan"));

        var timeoutDbPath = Path.Combine(timeoutRoot, "history.db");
        long externalRowsBefore;
        bool pendingDuringLock, filesIntactDuringLock, pendingAfterRetry, pendingPropertyAfterRetry;
        using (var writer = new NativeSqlite(timeoutDbPath))
        {
            var committed = false;
            writer.Execute("BEGIN IMMEDIATE");
            try
            {
                writer.Execute(
                    "INSERT INTO entries(id,kind,hash,image_path,thumbnail_path,width,height,created_at,copied_at) VALUES('uncommitted-timeout',1,?,?,?,1,1,1,1)",
                    timeoutHash, timeoutOrigRel, timeoutThumbRel);
                using (var reader = new NativeSqlite(timeoutDbPath))
                    externalRowsBefore = reader.Scalar("SELECT COUNT(*) FROM entries");

                using var storeB = new HistoryStore(timeoutRoot);
                await storeB.InitializeAsync();
                pendingDuringLock = storeB.CleanupPending;
                filesIntactDuringLock = File.Exists(timeoutOrigPath) && File.Exists(timeoutThumbPath)
                    && File.ReadAllBytes(timeoutOrigPath).SequenceEqual(timeoutOrigBytes)
                    && File.ReadAllBytes(timeoutThumbPath).SequenceEqual(timeoutThumbBytes);

                writer.Execute("COMMIT");
                committed = true;

                pendingAfterRetry = await storeB.RetryPendingCleanupAsync();
                pendingPropertyAfterRetry = storeB.CleanupPending;
            }
            finally
            {
                if (!committed) writer.Execute("ROLLBACK");
            }
        }
        var origAfterRetry = File.Exists(timeoutOrigPath) && File.ReadAllBytes(timeoutOrigPath).SequenceEqual(timeoutOrigBytes);
        var thumbAfterRetry = File.Exists(timeoutThumbPath) && File.ReadAllBytes(timeoutThumbPath).SequenceEqual(timeoutThumbBytes);
        var orphanRemoved = !File.Exists(timeoutOrphanPath);
        using (var reopened = new HistoryStore(timeoutRoot))
        {
            await reopened.InitializeAsync();
            var rows = await reopened.LoadAsync();
            using var verifyDb = new NativeSqlite(reopened.DatabasePath);
            var integrity = (string)verifyDb.Query("PRAGMA integrity_check")[0][0]!;
            check(externalRowsBefore == 0 && pendingDuringLock && filesIntactDuringLock
                && !pendingAfterRetry && !pendingPropertyAfterRetry
                && origAfterRetry && thumbAfterRetry && orphanRemoved
                && rows.Count == 1 && rows[0] is { Id: "uncommitted-timeout", Kind: ContentKind.Image }
                && rows[0].ImagePath == timeoutOrigRel && rows[0].ThumbnailPath == timeoutThumbRel
                && integrity == "ok",
                "InitializeAsync defers orphan cleanup while an uncommitted writer exceeds busy_timeout and preserves image files on retry");
        }

        var waitRoot = Path.Combine(root, "writer-commits-in-timeout");
        using (var seed = new HistoryStore(waitRoot))
            await seed.InitializeAsync();
        var waitHash = ContentIdentity.ImageHash([11, 22, 33, 255], 1, 1);
        var waitOrphanHash = ContentIdentity.ImageHash([88, 77, 66, 255], 1, 1);
        var waitOrigRel = Path.Combine("images", waitHash + ".png");
        var waitThumbRel = Path.Combine("images", waitHash + ".thumb.png");
        var waitOrphanRel = Path.Combine("images", waitOrphanHash + ".png");
        var waitOrigBytes = MakePng("wait-orig");
        var waitThumbBytes = MakePng("wait-thumb");
        var waitOrigPath = Path.Combine(waitRoot, waitOrigRel);
        var waitThumbPath = Path.Combine(waitRoot, waitThumbRel);
        var waitOrphanPath = Path.Combine(waitRoot, waitOrphanRel);
        File.WriteAllBytes(waitOrigPath, waitOrigBytes);
        File.WriteAllBytes(waitThumbPath, waitThumbBytes);
        File.WriteAllBytes(waitOrphanPath, MakePng("wait-orphan"));

        var waitDbPath = Path.Combine(waitRoot, "history.db");
        long waitExternalRowsBefore;
        bool stillWaitingAt150Ms, waitCleanupPending;
        using (var writer = new NativeSqlite(waitDbPath))
        {
            var committed = false;
            writer.Execute("BEGIN IMMEDIATE");
            try
            {
                writer.Execute(
                    "INSERT INTO entries(id,kind,hash,image_path,thumbnail_path,width,height,created_at,copied_at) VALUES('committed-in-timeout',1,?,?,?,1,1,1,1)",
                    waitHash, waitOrigRel, waitThumbRel);
                using (var reader = new NativeSqlite(waitDbPath))
                    waitExternalRowsBefore = reader.Scalar("SELECT COUNT(*) FROM entries");

                using var storeB = new HistoryStore(waitRoot);
                var initTask = storeB.InitializeAsync();
                await Task.Delay(150);
                stillWaitingAt150Ms = !initTask.IsCompleted;
                writer.Execute("COMMIT");
                committed = true;
                await initTask;
                waitCleanupPending = storeB.CleanupPending;
            }
            finally
            {
                if (!committed) writer.Execute("ROLLBACK");
            }
        }
        var waitOrigIntact = File.Exists(waitOrigPath) && File.ReadAllBytes(waitOrigPath).SequenceEqual(waitOrigBytes);
        var waitThumbIntact = File.Exists(waitThumbPath) && File.ReadAllBytes(waitThumbPath).SequenceEqual(waitThumbBytes);
        var waitOrphanRemoved = !File.Exists(waitOrphanPath);
        using (var reopened = new HistoryStore(waitRoot))
        {
            await reopened.InitializeAsync();
            var rows = await reopened.LoadAsync();
            using var verifyDb = new NativeSqlite(reopened.DatabasePath);
            var integrity = (string)verifyDb.Query("PRAGMA integrity_check")[0][0]!;
            check(waitExternalRowsBefore == 0 && stillWaitingAt150Ms && !waitCleanupPending
                && waitOrigIntact && waitThumbIntact && waitOrphanRemoved
                && rows.Count == 1 && rows[0] is { Id: "committed-in-timeout", Kind: ContentKind.Image }
                && rows[0].ImagePath == waitOrigRel && rows[0].ThumbnailPath == waitThumbRel
                && integrity == "ok",
                "InitializeAsync waits for an active writer committing within busy_timeout, preserves its images and deletes orphans");
        }

        var raceRoot = Path.Combine(root, "dual-store-race");
        var expectedImages = new List<(string Hash, byte[] Orig, byte[] Thumb)>(12);
        using (var storeA = new HistoryStore(raceRoot))
        {
            await storeA.InitializeAsync();
            for (var i = 0; i < 12; i++)
            {
                var hash = ContentIdentity.ImageHash([(byte)(i + 1), (byte)(i * 17), 42, 255], 1, 1);
                var origBytes = MakePng($"race-orig-{i}");
                var thumbBytes = MakePng($"race-thumb-{i}");
                expectedImages.Add((hash, origBytes, thumbBytes));
                var capture = new CapturedContent(ContentKind.Image, null, hash, Width: 1, Height: 1,
                    ImagePng: origBytes, ThumbnailPng: thumbBytes);
                var stagger = i % 3;
                var saveTask = Task.Run(async () =>
                {
                    if (stagger == 1) await Task.Delay(1);
                    await storeA.SaveAsync(capture, 500);
                });
                var initTask = Task.Run(async () =>
                {
                    if (stagger == 2) await Task.Delay(1);
                    using var storeB = new HistoryStore(raceRoot);
                    await storeB.InitializeAsync();
                });
                await Task.WhenAll(saveTask, initTask);
            }
        }
        using (var reopened = new HistoryStore(raceRoot))
        {
            await reopened.InitializeAsync();
            var stillPending = await reopened.RetryPendingCleanupAsync();
            var savedRows = await reopened.LoadAsync();
            var allIntact = savedRows.Count == expectedImages.Count
                && Directory.GetFiles(reopened.ImagesPath).Length == expectedImages.Count * 2
                && expectedImages.All(item =>
                {
                    var row = savedRows.SingleOrDefault(r => r.Kind == ContentKind.Image && r.Hash == item.Hash);
                    if (row is not { ImagePath: not null, ThumbnailPath: not null }) return false;
                    var origPath = reopened.ResolveFile(row.ImagePath);
                    var thumbPath = reopened.ResolveFile(row.ThumbnailPath);
                    return File.Exists(origPath) && File.Exists(thumbPath)
                        && File.ReadAllBytes(origPath).SequenceEqual(item.Orig)
                        && File.ReadAllBytes(thumbPath).SequenceEqual(item.Thumb);
                });
            using var verifyDb = new NativeSqlite(reopened.DatabasePath);
            var integrity = (string)verifyDb.Query("PRAGMA integrity_check")[0][0]!;
            check(!stillPending && !reopened.CleanupPending && allIntact && integrity == "ok",
                "concurrent SaveAsync and InitializeAsync across two HistoryStore instances preserve all images, thumbnails and integrity");
        }
    }

    private static async Task DeferredCopySessionAsync(string root, Action<bool, string> check)
    {
        using var store = new HistoryStore(root);
        var session = new HistorySession(store);
        await session.InitializeAsync();

        var rec = await store.SaveAsync(ClipboardFormats.FromText("deferred paste item")!, 500);
        var touch = await store.TouchChangeAsync(rec.Id);
        session.DeferPasteUpdate(rec.Id, touch);
        var fav = await store.SetFavoriteAsync(rec.Id, true, 500);
        var pin = await store.SetPinnedAsync(rec.Id, true);
        var updated = session.TryUpdateDeferredCopy(pin.Preview!);
        var taken = session.TakeDeferredPasteUpdate(rec.Id);
        check(fav.Preview is { Metadata: { IsFavorite: true, IsPinned: false } }
            && updated
            && taken is { Updated: { IsFavorite: true, IsPinned: true }, Preview.Metadata: { IsFavorite: true, IsPinned: true } }
            && taken.Preview.Metadata.CopiedAt >= touch.Preview!.Metadata.CopiedAt
            && !session.HasAnyDeferredCopies,
            "TryUpdateDeferredCopy merges favorite and pin updates into pending deferred paste updates");

        var bothRec = await store.SaveAsync(ClipboardFormats.FromText("deferred copy and paste item")!, 500);
        var copyTouch = await store.TouchChangeAsync(bothRec.Id);
        var copyToken = session.DeferCopyMove(bothRec.Id, copyTouch);
        var pasteTouch = await store.TouchChangeAsync(bothRec.Id);
        session.DeferPasteUpdate(bothRec.Id, pasteTouch);
        _ = await store.SetFavoriteAsync(bothRec.Id, true, 500);
        var bothPin = await store.SetPinnedAsync(bothRec.Id, true);
        var updatedBoth = session.TryUpdateDeferredCopy(bothPin.Preview!);
        var takenCopy = session.TakeDeferredCopy(bothRec.Id, copyToken);
        var takenPaste = session.TakeDeferredPasteUpdate(bothRec.Id);
        var updatedAfterClear = session.TryUpdateDeferredCopy(bothPin.Preview!);
        check(updatedBoth
            && takenCopy is { Updated: { IsFavorite: true, IsPinned: true }, Preview.Metadata: { IsFavorite: true, IsPinned: true } }
            && takenCopy.Preview.Metadata.CopiedAt >= copyTouch.Preview!.Metadata.CopiedAt
            && takenPaste is { Updated: { IsFavorite: true, IsPinned: true }, Preview.Metadata: { IsFavorite: true, IsPinned: true } }
            && takenPaste.Preview.Metadata.CopiedAt >= pasteTouch.Preview!.Metadata.CopiedAt
            && !updatedAfterClear
            && !session.HasAnyDeferredCopies,
            "TryUpdateDeferredCopy updates both pending copy-move and paste-update snapshots for the same record");
    }

    private static async Task EdgeCasesAsync(string root, Action<bool, string> check)
    {
        using (var store = new HistoryStore(Path.Combine(root, "core-edges")))
        {
            await store.InitializeAsync();

            var emptyContent = new CapturedContent(ContentKind.Text, "", ContentIdentity.TextHash(""));
            var emptyFirst = await store.SaveAsync(emptyContent, 500);
            var emptyIndex = await store.LoadHistoryIndexAsync();
            var emptySearch = await store.SearchIndexAsync("x");
            var emptyDup = await store.SaveAsync(emptyContent, 500);
            check(emptyFirst.Text == "" &&
                emptyIndex.Single(r => r.Metadata.Id == emptyFirst.Id) is { Text: "", TextLength: 0 } &&
                emptySearch.Count == 0 &&
                emptyDup.Id == emptyFirst.Id && emptyDup.Text == "",
                "empty-string text records survive RowView.TextSpan across index load, search and duplicate save");

            var paddedLong = await store.SaveAsync(ClipboardFormats.FromText(new string(' ', 2040) + new string('A', 520))!, 500);
            var paddedUrl = await store.SaveAsync(ClipboardFormats.FromText(new string(' ', 2040) + "https://example.test/indented")!, 500);
            var quickPage = await store.LoadPageAsync("", false);
            check(quickPage.Items.Single(p => p.Metadata.Id == paddedLong.Id).Text == new string('A', TextPreview.Limit) + "…" &&
                quickPage.Items.Single(p => p.Metadata.Id == paddedUrl.Id).WebLink?.OriginalString == "https://example.test/indented",
                "ReadPage preserves full previews and web links after long leading whitespace");

            const string rawSurrogate = "bad\uD800surrogate";
            const string expectedSurrogate = "bad\uFFFDsurrogate";
            var surrogateFirst = await store.SaveAsync(ClipboardFormats.FromText(rawSurrogate)!, 500);
            var surrogateDup = await store.SaveAsync(ClipboardFormats.FromText(rawSurrogate)!, 500);
            var surrogateStored = await store.FindAsync(surrogateFirst.Id);
            check(surrogateFirst.Text == expectedSurrogate && surrogateDup.Id == surrogateFirst.Id &&
                surrogateDup.Text == expectedSurrogate && surrogateStored?.Text == expectedSurrogate,
                "lone UTF-16 surrogate normalizes consistently across first save, duplicate save and FindAsync");

            using (var db = new NativeSqlite(store.DatabasePath))
            {
                var plan = string.Join("; ", db.Query(
                    "EXPLAIN QUERY PLAN SELECT image_path,thumbnail_path FROM entries WHERE image_path IS NOT NULL OR thumbnail_path IS NOT NULL")
                    .Select(r => (string)r[3]!));
                check(plan.Contains("USING COVERING INDEX idx_images", StringComparison.Ordinal),
                    "image asset lookup uses covering index idx_images");
            }
        }

        using (var cancelStore = new HistoryStore(Path.Combine(root, "search-cancel")))
        {
            await cancelStore.InitializeAsync();
            var payload = new string('q', 8192);
            using (var db = new NativeSqlite(cancelStore.DatabasePath))
            {
                db.Execute("""
                    WITH RECURSIVE seq(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM seq WHERE i<=2000)
                    INSERT INTO entries(id,kind,text,hash,created_at,copied_at)
                    SELECT printf('scan-%05d',i),0,CASE WHEN i=1 THEN 'scan-hit-marker' ELSE ?||i END,printf('scan-h-%05d',i),i,i FROM seq
                    """, payload);
            }
            _ = await cancelStore.SearchIndexAsync("scan-hit-marker");
            using var cts = new CancellationTokenSource();
            var visited = 0;
            var canceled = false;
            cancelStore.SearchRowVisitedForTest = () =>
            {
                if (Interlocked.Increment(ref visited) == 5) cts.Cancel();
            };
            try
            {
                await cancelStore.SearchIndexAsync("definitely-missing", cts.Token);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { canceled = true; }
            finally { cancelStore.SearchRowVisitedForTest = null; }

            var afterCancel = await cancelStore.SearchIndexAsync("scan-hit-marker");
            check(canceled && visited == 5 && afterCancel.Count == 1 && afterCancel.ContainsKey("scan-00001"),
                "mid-scan SearchIndexAsync cancellation stops deterministically at row 6 and leaves the search connection usable");
        }

        using (var nullCancelStore = new HistoryStore(Path.Combine(root, "search-cancel-null")))
        {
            await nullCancelStore.InitializeAsync();
            using (var db = new NativeSqlite(nullCancelStore.DatabasePath))
            {
                db.Execute("""
                    WITH RECURSIVE seq(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM seq WHERE i<=500)
                    INSERT INTO entries(id,kind,text,hash,created_at,copied_at)
                    SELECT printf('img-scan-%04d',i),1,NULL,printf('img-scan-h-%04d',i),i,i FROM seq
                    """);
            }
            _ = await nullCancelStore.SearchIndexAsync("warm-up");
            using var cts = new CancellationTokenSource();
            var visitedNull = 0;
            var canceledNull = false;
            nullCancelStore.SearchRowVisitedForTest = () =>
            {
                if (Interlocked.Increment(ref visitedNull) == 5) cts.Cancel();
            };
            try
            {
                await nullCancelStore.SearchIndexAsync("definitely-missing", cts.Token);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { canceledNull = true; }
            finally { nullCancelStore.SearchRowVisitedForTest = null; }

            var afterNullCancel = await nullCancelStore.SearchIndexAsync("definitely-missing");
            check(canceledNull && visitedNull == 5 && afterNullCancel.Count == 0,
                "mid-scan SearchIndexAsync cancellation interrupts runs of text-NULL image rows at row 6 and leaves search usable");
        }

        var futureRoot = Path.Combine(root, "future-locked");
        Directory.CreateDirectory(futureRoot);
        var futurePath = Path.Combine(futureRoot, "history.db");
        using (var seed = new NativeSqlite(futurePath))
        {
            seed.Execute("PRAGMA journal_mode=WAL");
            seed.Execute("CREATE TABLE entries(id TEXT PRIMARY KEY)");
            seed.Execute("PRAGMA user_version=7");
        }
        using (var blocker = new NativeSqlite(futurePath))
        {
            blocker.Execute("BEGIN IMMEDIATE");
            try
            {
                using var futureStore = new HistoryStore(futureRoot);
                var rejectedFuture = false;
                try { await futureStore.InitializeAsync(); }
                catch (InvalidDataException ex) when (ex.Message == LocalizedStrings.L("DbNewerVersion")) { rejectedFuture = true; }
                check(rejectedFuture, "future schema version is rejected with InvalidDataException even under an active write lock");
            }
            finally { blocker.Execute("ROLLBACK"); }
        }
    }
}
