using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using ClipFlow.Core;

// Opt in with --sqlite-benchmark <rows>. One process per size for peak working set.
internal static class SqliteBenchmark
{
    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong Reads, Writes, Other, ReadBytes, WriteBytes, OtherBytes;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool GetProcessIoCounters(IntPtr process, out IoCounters counters);

    private static IoCounters Io()
    {
        using var process = Process.GetCurrentProcess();
        if (!GetProcessIoCounters(process.Handle, out var counters))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return counters;
    }

    private static async Task Measure(string label, int count, Func<int, Task> action)
    {
        var times = new double[count];
        var io = Io();
        var allocated = GC.GetTotalAllocatedBytes(true);
        for (var i = 0; i < count; i++)
        {
            var start = Stopwatch.GetTimestamp();
            await action(i);
            times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        var bytes = GC.GetTotalAllocatedBytes(true) - allocated;
        var end = Io();
        Array.Sort(times);
        var latency = count < 20 ? string.Join('/', times.Select(t => t.ToString("F3"))) :
            $"{times[(count - 1) / 2]:F3}/{times[(int)Math.Ceiling(.95 * count) - 1]:F3}";
        Console.WriteLine($"{label} n={count} ms={latency} ops/s={count * 1000 / times.Sum():F1} alloc/op={bytes / count} read={end.ReadBytes - io.ReadBytes} write={end.WriteBytes - io.WriteBytes}");
    }

    internal static async Task RunAsync(string root, int rows)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        if (rows is not (500 or 10000 or 100000 or 1000000)) throw new ArgumentOutOfRangeException(nameof(rows));
        if (new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace < 4096L * rows + 256_000_000 ||
            GC.GetGCMemoryInfo().TotalAvailableMemoryBytes < 2500L * rows + 256_000_000)
            throw new InvalidOperationException("Insufficient benchmark resources.");
        var limit = Math.Min(rows, 10000);
        var repeats = rows >= 100000 ? 3 : 20;
        using (var seed = new HistoryStore(root))
        {
            await seed.InitializeAsync();
            await seed.SaveSettingsAsync(new AppSettings(HistoryLimit: limit));
            using var db = new NativeSqlite(seed.DatabasePath);
            // Deterministic mixed text and URL records with ties. Seed is not timed.
            db.Execute("""
                WITH RECURSIVE seq(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM seq WHERE i<?)
                INSERT INTO entries(id,kind,text,hash,created_at,copied_at)
                SELECT printf('%032x',i),0,CASE WHEN i%20=0 THEN 'https://example.test/'
                    WHEN i%997=0 THEN '稀有 needle ' ELSE '样本 sample 😀 ' END || i,
                    printf('%064x',i),i,i/2 FROM seq
                """, rows);
            if (rows > limit)
            {
                await Measure("over-limit-read", 3, _ => seed.LoadPageAsync("", false));
                db.Execute("UPDATE entries SET favorite=1,pinned=(created_at%17=0) WHERE created_at<=?", rows - limit);
            }
        }
        using var store = new HistoryStore(root);
        var session = new HistorySession(store);
        await Measure("open", 1, _ => session.InitializeAsync());
        var writer = (NativeSqlite)typeof(HistoryStore).GetField("_database", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(store)!;
        string Scalar(string sql) => writer.Query(sql)[0][0]!.ToString()!;
        Console.WriteLine($"rows={rows} OS={Environment.OSVersion.Version} runtime={Environment.Version} {RuntimeInformation.ProcessArchitecture} sqlite={Scalar("SELECT sqlite_version()")} v={Scalar("PRAGMA user_version")} {Scalar("PRAGMA journal_mode")} sync={Scalar("PRAGMA synchronous")} secure={Scalar("PRAGMA secure_delete")} db={new FileInfo(store.DatabasePath).Length} freePages={Scalar("PRAGMA freelist_count")}");
        foreach (var sql in new[] {
            "SELECT id,image_path,thumbnail_path FROM entries WHERE favorite=0 AND pinned=0 ORDER BY copied_at DESC,id DESC LIMIT -1 OFFSET 10000",
            "SELECT id,text FROM entries WHERE favorite=1 AND (copied_at,id)<(100,'x') ORDER BY copied_at DESC,id DESC LIMIT 41",
            "SELECT id,text FROM entries WHERE text IS NOT NULL ORDER BY copied_at DESC,id DESC",
            "SELECT id,text FROM entries",
            "SELECT image_path,thumbnail_path FROM entries WHERE image_path IS NOT NULL OR thumbnail_path IS NOT NULL",
            "SELECT COALESCE(MAX(copied_at),0)+1 FROM entries" })
            Console.WriteLine(string.Join("; ", writer.Query("EXPLAIN QUERY PLAN " + sql).Select(r => r[3])));

        var cursor = new HistoryCursor(DateTimeOffset.FromUnixTimeMilliseconds(50), 100.ToString("x32"));
        await Measure("first-index", 1, _ => store.LoadHistoryIndexAsync());
        await Measure("index", repeats, async _ =>
        {
            if ((await store.LoadHistoryIndexAsync()).Count != rows) throw new Exception("Unexpected pruning");
        });
        if (rows <= 100000) await MeasureOrdering(store);
        await Measure("page", 50, _ => store.LoadPageAsync("", false));
        await Measure("deep", 50, _ => store.LoadPageAsync("", false, cursor));
        await Measure("favorites", 50, _ => store.LoadPageAsync("", true, cursor));
        await Measure("find", 50, _ => store.FindAsync(cursor.Id));
        await Measure("quick-search", repeats, _ => store.LoadPageAsync("needle", false));
        foreach (var query in new[] { "missing", "NEEDLE", "sample" })
        {
            var expected = (await store.SearchIndexAsync(query)).Count;
            Console.WriteLine($"matches={expected}");
            await Measure(query, repeats, async _ =>
            {
                if ((await store.SearchIndexAsync(query)).Count != expected) throw new Exception("Search changed");
            });
        }
        var duplicate = ClipboardFormats.FromText("duplicate")!;
        var record = await store.SaveAsync(duplicate, limit);
        await Measure("insert-evict", 60, i => store.SaveAsync(ClipboardFormats.FromText($"added-{i}")!, limit));
        await Measure("duplicate", 60, _ => store.SaveAsync(duplicate, limit));
        if (rows >= 100000)
        {
            using var cancel = new CancellationTokenSource();
            using var started = new ManualResetEventSlim();
            store.SearchRowVisitedForTest = () => started.Set();
            Task<Dictionary<string, string>>? search = null;
            try
            {
                search = store.SearchIndexAsync("missing", cancel.Token);
                if (!started.Wait(TimeSpan.FromSeconds(5)))
                    throw new InvalidOperationException("SearchIndexAsync did not start scanning before timeout.");
                store.SearchRowVisitedForTest = null;
                await Measure("concurrent-save", 1, _ => store.SaveAsync(ClipboardFormats.FromText("concurrent")!, limit));
                await Measure("cancel", 1, async _ =>
                {
                    cancel.Cancel();
                    try { await search; Console.WriteLine("search finished before cancellation"); }
                    catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
                });
            }
            finally
            {
                store.SearchRowVisitedForTest = null;
                if (search is not null && !search.IsCompleted)
                {
                    cancel.Cancel();
                    try { await search; }
                    catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
                }
            }
        }
        await Measure("favorite-toggle", 20, _ => store.SetFavoriteAsync(record.Id, historyLimit: limit));
        await Measure("settings", 20, i => store.SaveSettingsAsync(
            session.Settings with { Theme = i % 2 == 0 ? ThemeMode.Dark : ThemeMode.Light }));
        await store.SaveSettingsAsync(session.Settings);
        var files = ClipboardFormats.FromFiles([new FileReference(Path.Combine(root, "fixture.txt"), false, 1024)]);
        await Measure("file-reference", 20, _ => store.SaveAsync(files, limit));
        if (rows == 10000)
        {
            using var blocker = new NativeSqlite(store.DatabasePath);
            blocker.Execute("BEGIN IMMEDIATE");
            var revision = store.Revision;
            try
            {
                await Measure("writer-busy", 1, async _ =>
                {
                    try { await store.SaveAsync(duplicate, limit); }
                    catch (IOException) when (store.Revision == revision) { return; }
                    throw new InvalidOperationException("Unexpected writer behavior under contention.");
                });
            }
            finally { blocker.Execute("ROLLBACK"); }
        }
        var large = ClipboardFormats.FromText(new string('长', ClipboardFormats.MaxTextLength - 1) + 'Z')!;
        await Measure("large-new", 1, _ => store.SaveAsync(large, limit));
        await Measure("large-repeat", 3, _ => store.SaveAsync(large, limit));
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aP3sAAAAASUVORK5CYII=");
        var image = await store.SaveAsync(new CapturedContent(ContentKind.Image, null, ContentIdentity.ImageHash([255, 255, 255, 255], 1, 1), Width: 1, Height: 1, ImagePng: png, ThumbnailPng: png), limit);
        Console.WriteLine($"images={Directory.GetFiles(store.ImagesPath).Sum(p => new FileInfo(p).Length)} wal={new FileInfo(store.DatabasePath + "-wal").Length}");
        await Measure("image-reuse", 20, _ => store.TryReuseImageAsync(image.Hash, limit));
        using (File.OpenRead(store.ResolveFile(image.ImagePath!)))
            await Measure("locked-delete", 1, _ => store.DeleteAsync(image.Id));
        await Measure("cleanup", 1, _ => store.RetryPendingCleanupAsync());
        var liveFiles = new List<string>(100);
        writer.Transaction(() =>
        {
            for (var i = 0; i < 50; i++)
            {
                var liveHash = ContentIdentity.ImageHash([(byte)i, 1, 2, 255], 1, 1);
                var rel = Path.Combine("images", liveHash + ".png");
                var thumbRel = Path.Combine("images", liveHash + ".thumb.png");
                var fullPath = store.ResolveFile(rel);
                var thumbFullPath = store.ResolveFile(thumbRel);
                File.WriteAllBytes(fullPath, png);
                File.WriteAllBytes(thumbFullPath, png);
                liveFiles.Add(fullPath);
                liveFiles.Add(thumbFullPath);
                writer.Execute("INSERT INTO entries(id,kind,hash,image_path,thumbnail_path,width,height,created_at,copied_at,favorite,pinned) VALUES(?,1,?,?,?,1,1,1,1,1,0)",
                    $"live-img-{i:D2}", liveHash, rel, thumbRel);
            }
        });
        var extraImage = await store.SaveAsync(new CapturedContent(ContentKind.Image, null,
            ContentIdentity.ImageHash([200, 201, 202, 255], 1, 1), Width: 1, Height: 1, ImagePng: png, ThumbnailPng: png), limit);
        var extraImagePath = store.ResolveFile(extraImage.ImagePath!);
        var extraThumbPath = store.ResolveFile(extraImage.ThumbnailPath!);
        using (File.OpenRead(extraImagePath))
        using (File.OpenRead(extraThumbPath))
            await store.DeleteAsync(extraImage.Id);
        await Measure("cleanup-live-images", 1, _ => store.RetryPendingCleanupAsync());
        if (store.CleanupPending) throw new InvalidOperationException("Live-image cleanup remained pending.");
        if (File.Exists(extraImagePath) || File.Exists(extraThumbPath))
            throw new InvalidOperationException("Deleted image files remained on disk after live-image cleanup.");
        if (liveFiles.Count != 100)
            throw new InvalidOperationException($"Expected 100 live image files, found {liveFiles.Count}.");
        foreach (var liveFile in liveFiles)
        {
            if (!File.Exists(liveFile) || !File.ReadAllBytes(liveFile).SequenceEqual(png))
                throw new InvalidOperationException($"Live image asset missing or corrupted after cleanup: {liveFile}");
        }
        await Measure("delete", 1, _ => store.DeleteAsync(record.Id));
        await Measure("clear", 1, _ => store.ClearAsync(false));
        using var process = Process.GetCurrentProcess();
        Console.WriteLine($"peak={process.PeakWorkingSet64} cleared={new FileInfo(store.DatabasePath).Length} integrity={Scalar("PRAGMA integrity_check")}");
    }

    private static async Task MeasureOrdering(HistoryStore store)
    {
        var index = await store.LoadHistoryIndexAsync();
        await Measure("filter-links", 20, _ =>
        {
            _ = index.Count(p => HistorySearch.Includes(p.Metadata, p.WebLink != null, HistoryFilterKind.Links, false, (Dictionary<string, string>?)null));
            return Task.CompletedTask;
        });
        foreach (var mode in Enum.GetValues<HistorySortMode>())
            await Measure(mode.ToString(), 3, _ =>
            {
                var copy = index.ToArray();
                Array.Sort(copy, (a,b) => HistoryOrdering.Compare(a.Metadata, a.Text, null, b.Metadata, b.Text, null, mode, false));
                return Task.CompletedTask;
            });
    }
}
