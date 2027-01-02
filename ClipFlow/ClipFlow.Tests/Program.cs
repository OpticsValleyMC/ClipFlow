using ClipFlow.Core;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

if (args.Length == 3 && args[0] == "--hold-clipboard")
{
    if (Environment.GetEnvironmentVariable("CLIPFLOW_TEST_ALLOW_CLIPBOARD") != "1")
        throw new InvalidOperationException("Run the clipboard fixture through the opt-in integration test.");
    ClipboardLockFixture.Run(args[1], int.Parse(args[2]));
    return;
}

if (!OperatingSystem.IsWindows())
    throw new PlatformNotSupportedException("ClipFlow tests use Windows winsqlite3.dll; run on Windows 10 build 19041 or later.");
// Independent of the checkout location and the caller's working directory.
var testRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "artifacts", "tests"));
if (args is ["--sqlite-interrupt", var testId])
{
    await StorageChecks.InterruptAsync(testRoot, Guid.ParseExact(testId, "N"));
    return;
}
var parent = Path.Combine(testRoot, Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(parent);
var passed = 0;
void Check(bool value, string name) { if (!value) throw new Exception("FAIL: " + name); Console.WriteLine("PASS: " + name); passed++; }
CapturedContent Text(string value) => new(ContentKind.Text, value, ContentIdentity.TextHash(value));

[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
static (WeakReference Connection, WeakReference Statement) AbandonWriter(string path)
{
    // Deliberately leave both handles undisposed with the write lock held.
    var db = new NativeSqlite(path);
    db.Execute("BEGIN IMMEDIATE");
    var prepare = typeof(NativeSqlite).GetMethod("Prepare", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var statement = prepare.Invoke(db, ["SELECT 1", Array.Empty<object?>()])!;
    return (new WeakReference(db), new WeakReference(statement));
}

try
{
    if (args is ["--sqlite-benchmark", var size])
    {
        await SqliteBenchmark.RunAsync(parent, int.Parse(size));
        return;
    }

    var sqliteImports = typeof(NativeSqlite).GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
        .Select(method => method.GetCustomAttribute<DllImportAttribute>())
        .OfType<DllImportAttribute>()
        .Where(import => import.Value == "winsqlite3")
        .ToArray();
    var sqliteCallbacks = typeof(NativeSqlite).GetNestedTypes(BindingFlags.NonPublic)
        .Select(type => type.GetCustomAttribute<UnmanagedFunctionPointerAttribute>())
        .OfType<UnmanagedFunctionPointerAttribute>()
        .ToArray();
    Check(sqliteImports.Length > 0 && sqliteImports.All(import => import.CallingConvention == CallingConvention.StdCall)
        && sqliteCallbacks.Length >= 2 && sqliteCallbacks.All(cb => cb.CallingConvention == CallingConvention.StdCall),
        "WinSQLite imports and unmanaged callbacks use the Windows x86 calling convention");
    Check(typeof(NativeSqlite).Assembly.GetCustomAttribute<DefaultDllImportSearchPathsAttribute>()?.Paths == DllImportSearchPath.System32,
        "the core assembly restricts native imports to System32");

    using (var db = new NativeSqlite(":memory:"))
    {
        var prepare = typeof(NativeSqlite).GetMethod("Prepare", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var statement = (SafeHandle)prepare.Invoke(db, ["SELECT 1", Array.Empty<object?>()])!;
        statement.Dispose();
        statement.Dispose();
        Check(statement.IsClosed && db.Scalar("SELECT 42") == 42, "releasing a statement twice leaves its connection usable");
        db.Dispose();
        db.Dispose();
        var rejectedQuery = false;
        try { db.Query("SELECT 1"); } catch (ObjectDisposedException) { rejectedQuery = true; }
        Check(rejectedQuery, "a disposed SQLite connection rejects queries after repeated disposal");
    }

    var abandonedPath = Path.Combine(parent, "abandoned.db");
    var abandoned = AbandonWriter(abandonedPath);
    for (var pass = 0; pass < 4 && (abandoned.Connection.IsAlive || abandoned.Statement.IsAlive); pass++)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
    }
    using (var nextWriter = new NativeSqlite(abandonedPath))
    {
        nextWriter.Execute("CREATE TABLE recovered(id INTEGER)");
        Check(!abandoned.Connection.IsAlive && !abandoned.Statement.IsAlive && nextWriter.Scalar("SELECT COUNT(*) FROM recovered") == 0,
            "finalizing an abandoned statement and connection releases the write lock");
    }

    var oobeRoot = Path.Combine(parent, "oobe");
    using (var fresh = new HistoryStore(oobeRoot))
    {
        var session = new HistorySession(fresh);
        await session.InitializeAsync();
        Check(session.ShouldShowOobe && !session.Settings.HasCompletedOobe, "a new empty database starts onboarding");
        await session.UpdateSettingsAsync(settings => settings with { HasCompletedOobe = true });
        Check(!session.ShouldShowOobe && (await fresh.LoadSettingsAsync()).HasCompletedOobe, "dismissing onboarding persists completion");
    }
    using (var existing = new HistoryStore(oobeRoot))
    {
        var session = new HistorySession(existing);
        await session.InitializeAsync();
        Check(!session.ShouldShowOobe && session.Settings.HasCompletedOobe, "completed onboarding stays closed after restart");
        await existing.ClearAsync(allData: true);
    }
    using (var emptyUpgrade = new HistoryStore(oobeRoot))
    {
        var session = new HistorySession(emptyUpgrade);
        await session.InitializeAsync();
        Check(!session.ShouldShowOobe, "an existing database with no history or settings skips onboarding");
    }

    using (var sessionStore = new HistoryStore(Path.Combine(parent, "history-session")))
    {
        var session = new HistorySession(sessionStore);
        await session.RunAsync(session.InitializeAsync);
        var previous = session.Settings;
        using var settingsDb = new NativeSqlite(sessionStore.DatabasePath);
        settingsDb.Execute("CREATE TRIGGER reject_recording BEFORE UPDATE ON settings WHEN NEW.key='recording' BEGIN SELECT RAISE(ABORT, 'recording blocked'); END");
        var recordingRejected = false;
        // Also mutate Theme (written before 'recording') so atomicity proves no partial transaction committed.
        try { await session.RunAsync(() => session.UpdateSettingsAsync(settings => settings with { Theme = ThemeMode.Dark, RecordingEnabled = false })); }
        catch (IOException ex) when (ex.Message == "recording blocked") { recordingRejected = true; }
        Check(recordingRejected && session.Settings == previous && await sessionStore.LoadSettingsAsync() == previous,
            "a failed session write publishes neither new settings nor a partial transaction");
        settingsDb.Execute("DROP TRIGGER reject_recording");

        var releaseClear = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await session.RunAsync(() => session.UpdateSettingsAsync(settings => settings with { Theme = ThemeMode.Dark }));
        var clear = session.RunAsync(async () => { await releaseClear.Task; await session.ClearAsync(allData: true, ready: true); });
        var update = session.RunAsync(() => session.UpdateSettingsAsync(settings => settings with { RecordingEnabled = false }));
        releaseClear.SetResult();
        await Task.WhenAll(clear, update);
        Check(session.Settings == new AppSettings(RecordingEnabled: false) && await sessionStore.LoadSettingsAsync() == session.Settings,
            "a queued setting after clear uses reset defaults and preserves unrelated fields");

        var firstCopy = await sessionStore.SaveAsync(Text("first copy"), 500);
        var secondCopy = await sessionStore.SaveAsync(Text("second copy"), 500);
        var firstTouch = await sessionStore.TouchChangeAsync(firstCopy.Id);
        var obsolete = session.DeferCopyMove(firstCopy.Id, firstTouch);
        var secondTouch = await sessionStore.TouchChangeAsync(secondCopy.Id);
        var secondToken = session.DeferCopyMove(secondCopy.Id, secondTouch);
        var latestTouch = await sessionStore.TouchChangeAsync(firstCopy.Id);
        var latestCopy = session.DeferCopyMove(firstCopy.Id, latestTouch);
        Check(session.HasAnyDeferredCopies
            && !session.IsCurrentCopy(firstCopy.Id, obsolete) && session.IsCurrentCopy(firstCopy.Id, latestCopy)
            && session.TryUpdateDeferredCopy(HistoryPreview.FromRecord(firstCopy with { CopiedAt = firstCopy.CopiedAt.AddSeconds(-5) }))
            && session.TakeDeferredCopy(firstCopy.Id, obsolete) is null
            && session.TakeDeferredCopy(firstCopy.Id, latestCopy) is { } mergedFirst
            && mergedFirst.Revision == latestTouch.Revision && mergedFirst.Updated!.CopiedAt == latestTouch.Updated!.CopiedAt
            && session.TakeDeferredCopy(secondCopy.Id, secondToken)?.Revision == secondTouch.Revision
            && !session.HasAnyDeferredCopies,
            "only the newest copy token can apply a deferred UI move while timestamps commit in real copy order");
        var pasteTouch = await sessionStore.TouchChangeAsync(secondCopy.Id);
        session.DeferPasteUpdate(secondCopy.Id, pasteTouch);
        Check(session.HasAnyDeferredCopies && session.TakeDeferredPasteUpdate(secondCopy.Id)?.Revision == pasteTouch.Revision
            && session.TakeDeferredPasteUpdate(secondCopy.Id) is null && !session.HasAnyDeferredCopies,
            "deferred paste updates can be stored and consumed once");
        session.DeferPasteUpdate(firstCopy.Id, latestTouch);
        session.ForgetRemovedCopies([firstCopy.Id]);
        Check(!session.HasAnyDeferredCopies, "forgetting removed copies clears deferred state");
        await session.RunAsync(() => session.ChangeLayoutAsync(HistoryLayout.Grid));
        await session.RunAsync(() => session.ChangeLanguageAsync(AppLanguage.English));
        var flushed = await sessionStore.LoadAsync();
        Check(flushed.Select(record => record.Id).SequenceEqual([secondCopy.Id, firstCopy.Id])
            && session.Settings is { Layout: HistoryLayout.Grid, Language: AppLanguage.English }
            && !session.HasDeferredCopy(firstCopy.Id) && !session.HasDeferredCopy(secondCopy.Id),
            "committed copy touches preserve exact order and layout/language changes update session settings");

        // Restore committed RecordingEnabled = true before verifying the in-memory pause override.
        await session.RunAsync(() => session.UpdateSettingsAsync(settings => settings with { RecordingEnabled = true }));
        Check(session.Settings.RecordingEnabled && session.EffectiveRecordingEnabled && !session.RecordingPausedInMemory,
            "committed recording state starts enabled before testing in-memory pause");
        session.PauseRecordingInMemory();
        Check(session.RecordingPausedInMemory && !session.EffectiveRecordingEnabled
            && session.Settings.RecordingEnabled && (await sessionStore.LoadSettingsAsync()).RecordingEnabled,
            "in-memory pause blocks recording immediately without mutating committed settings");
        session.ClearRecordingPauseOverride();
        Check(!session.RecordingPausedInMemory && session.EffectiveRecordingEnabled && session.Settings.RecordingEnabled,
            "clearing the in-memory pause override restores committed recording state");
    }

    var indexTime = DateTimeOffset.UtcNow;
    var indexedRecords = Enumerable.Range(0, HistoryPage.Size + 1).Select(i =>
        new ClipboardRecord(i.ToString(), ContentKind.Text, i == 0 ? "https://example.test" : "ordinary text",
            "", null, null, 0, 0, indexTime, indexTime.AddSeconds(-i), IsFavorite: i == 0)).ToArray();
    var index = new HistoryIndex<System.Runtime.CompilerServices.StrongBox<ClipboardRecord>>(
        row => row.Value!, record => new(record), (row, record) => row.Value = record);
    index.Replace(indexedRecords, revision: 4);
    var firstPage = index.RecentPage(4);
    Check(firstPage?.Items.Count == HistoryPage.Size && firstPage.Next?.Id == (HistoryPage.Size - 1).ToString()
        && ReferenceEquals(firstPage, index.RecentPage(4)) && index.RecentPage(5) is null,
        "the recent index reuses its page only for the matching revision and supplies the next cursor");
    var previousRow = index.Find(indexedRecords[^1].Id);
    var latestRecord = indexedRecords[^1] with { CopiedAt = indexTime.AddSeconds(1) };
    var movedRow = index.Upsert(latestRecord);
    index.Remove([indexedRecords[1].Id]);
    index.Changed(5);
    Check(index.RecentPage(5)?.Items[0].Metadata.Id == latestRecord.Id && index.Find(indexedRecords[1].Id) is null
        && ReferenceEquals(previousRow, movedRow), "the recent index moves a changed item without replacing its row identity");
    var matches = HistorySearch.FindMatches(indexedRecords, "EXAMPLE", CancellationToken.None);
    var indexedLink = indexedRecords[0];
    var hasLink = ClipboardFormats.GetWebLink(indexedLink.Text) is not null;
    Check(matches.Count == 1 && matches[indexedLink.Id] == indexedLink.Text!.IndexOf("example", StringComparison.Ordinal)
        && HistorySearch.Includes(indexedLink, hasLink, HistoryFilterKind.Links, true, matches)
        && !HistorySearch.Includes(indexedLink, hasLink, HistoryFilterKind.Text, true, matches)
        && !HistorySearch.Includes(indexedRecords[1], false, HistoryFilterKind.All, false, matches),
        "headless history search combines case-insensitive matching, favorites and link classification");

    var connectionField = typeof(HistoryStore).GetField("_database", BindingFlags.Instance | BindingFlags.NonPublic)!;
    NativeSqlite Connection(HistoryStore history) => (NativeSqlite)connectionField.GetValue(history)!;
    using (var persistent = new HistoryStore(Path.Combine(parent, "connection lifecycle")))
    {
        await persistent.InitializeAsync();
        var connection = Connection(persistent);
        var walPath = persistent.DatabasePath + "-wal";
        await Task.WhenAll(persistent.SaveAsync(Text("first write"), 500), persistent.SaveLanguageAsync(AppLanguage.English));
        Check((await persistent.LoadAsync()).Count == 1 && await persistent.ReadLanguageAsync() == AppLanguage.English
            && ReferenceEquals(connection, Connection(persistent)) && new FileInfo(walPath).Length > 0
            && connection.Query("PRAGMA journal_mode")[0][0] is "wal" && connection.Scalar("PRAGMA synchronous") == 2,
            "reads and writes retain one WAL connection configured for FULL synchronization");
        await persistent.InitializeAsync();
        Check(ReferenceEquals(connection, Connection(persistent)), "reinitialization retains the active connection");

        var oldId = (await persistent.LoadPageAsync("first write", false)).Items.Single().Metadata.Id;
        var reset = persistent.ResetBrokenDataAsync();
        var queuedRead = persistent.FindAsync(oldId);
        var queuedWrite = persistent.SaveAsync(Text("after reset"), 500);
        var concurrentSearch = persistent.LoadPageAsync("first write", false);
        await Task.WhenAll(reset, queuedRead, queuedWrite, concurrentSearch).WaitAsync(TimeSpan.FromSeconds(10));
        var saved = await queuedWrite;
        Check(await queuedRead is null && (await persistent.LoadPageAsync("after reset", false)).Items.Single().Metadata.Id == saved.Id,
            "reads and writes queued behind reset see the replacement database and search reconnects");
        Check(!ReferenceEquals(connection, Connection(persistent)) && Connection(persistent).Scalar("PRAGMA synchronous") == 2
            && Connection(persistent).Scalar("PRAGMA secure_delete") == 1 && await persistent.ReadLanguageAsync() == AppLanguage.System,
            "reset restores FULL synchronization, secure deletion and default settings");
        persistent.Dispose();
        var disposed = false;
        try { await persistent.InitializeAsync(); } catch (ObjectDisposedException) { disposed = true; }
        Check(disposed && !File.Exists(walPath) && !File.Exists(persistent.DatabasePath + "-shm"),
            "disposing the last connection cleans up WAL files and prevents reopening a disposed store");

        using var reopened = new HistoryStore(persistent.RootPath);
        await reopened.InitializeAsync();
        Check((await reopened.LoadAsync()).Single().Id == saved.Id, "committed data survives closing and reopening the store");
    }

    var privacyRoot = Path.Combine(parent, "secure deletion");
    const string deleteMarker = "delete-test-marker-582e";
    const string pruneMarker = "prune-test-marker-28cc";
    string deleteId, privacyPath;
    using (var seed = new HistoryStore(privacyRoot))
    {
        await seed.InitializeAsync();
        privacyPath = seed.DatabasePath;
        deleteId = (await seed.SaveAsync(Text(string.Concat(Enumerable.Repeat(deleteMarker, 600))), 500)).Id;
        await seed.SaveAsync(Text(string.Concat(Enumerable.Repeat(pruneMarker, 600))), 500);
    }
    // Closing the last WAL connection checkpoints the test data into the main file.
    var seededBytes = File.ReadAllBytes(privacyPath);
    Check(seededBytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(deleteMarker)) >= 0
        && seededBytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(pruneMarker)) >= 0,
        "both test markers are present in the database before deletion");
    using (var privacy = new HistoryStore(privacyRoot))
    {
        await privacy.InitializeAsync();
        Check(Connection(privacy).Scalar("PRAGMA secure_delete") == 1, "secure deletion is active before any clear");
        await privacy.DeleteAsync(deleteId);
        for (var i = 0; i < 10; i++) await privacy.SaveAsync(Text($"keep {i}"), 10);
    }
    var remainingBytes = File.ReadAllBytes(privacyPath);
    Check(remainingBytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(deleteMarker)) < 0
        && remainingBytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(pruneMarker)) < 0,
        "single deletion and automatic pruning scrub text from checkpointed database pages");

    // Issue 05: verify active DB and WAL scrubbing while writer connection stays open and across active search read transactions.
    var liveScrubRoot = Path.Combine(parent, "live-wal-scrub");
    const string liveDeleteMarker = "live-delete-marker-91aa";
    const string readerBlockedMarker = "reader-blocked-marker-77bb";
    const string livePruneMarker = "live-prune-marker-44cc";
    string blockedId;
    using (var seed = new HistoryStore(liveScrubRoot))
    {
        await seed.InitializeAsync();
        blockedId = (await seed.SaveAsync(Text(string.Concat(Enumerable.Repeat(readerBlockedMarker, 200))), 500)).Id;
    }
    using (var live = new HistoryStore(liveScrubRoot))
    {
        await live.InitializeAsync();
        var liveWal = live.DatabasePath + "-wal";
        var sameSessionId = (await live.SaveAsync(Text(string.Concat(Enumerable.Repeat(liveDeleteMarker, 200))), 500)).Id;
        static bool ContainsAscii(string path, string marker)
        {
            if (!File.Exists(path)) return false;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            return bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(marker)) >= 0;
        }
        Check(ContainsAscii(live.DatabasePath, liveDeleteMarker) || ContainsAscii(liveWal, liveDeleteMarker),
            "live delete marker is written to active storage before deletion");
        await live.DeleteAsync(sameSessionId);
        Check(!live.CleanupPending && !ContainsAscii(live.DatabasePath, liveDeleteMarker) && !ContainsAscii(liveWal, liveDeleteMarker),
            "single deletion scrubs both active database and WAL while the writer connection stays open");

        // Trigger creation of the read-only search connection and hold a read transaction during deletion.
        _ = await live.SearchIndexAsync("reader-blocked-marker");
        var searchField = typeof(HistoryStore).GetField("_searchDatabase", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var readerConn = (NativeSqlite)searchField.GetValue(live)!;
        readerConn.Execute("BEGIN");
        try
        {
            var _ = readerConn.Scalar("SELECT COUNT(*) FROM entries");
            var deletedWhileReading = await live.DeleteAsync(blockedId);
            Check(deletedWhileReading.CleanupPending && live.CleanupPending,
                "deletion defers WAL truncation when a search read transaction holds an active snapshot");
        }
        finally { readerConn.Execute("ROLLBACK"); }
        Check(!await live.RetryPendingCleanupAsync()
            && !ContainsAscii(live.DatabasePath, readerBlockedMarker)
            && !ContainsAscii(liveWal, readerBlockedMarker),
            "retrying deferred cleanup truncates WAL and scrubs both active database files once readers finish");

        await live.SaveAsync(Text(string.Concat(Enumerable.Repeat(livePruneMarker, 200))), 10);
        Check(ContainsAscii(live.DatabasePath, livePruneMarker) || ContainsAscii(liveWal, livePruneMarker),
            "live prune marker is written to active storage before eviction");
        for (var i = 0; i < 10; i++) await live.SaveAsync(Text($"live-keep-{i}"), 10);
        await live.RetryPendingCleanupAsync();
        Check(!live.CleanupPending && !ContainsAscii(live.DatabasePath, livePruneMarker) && !ContainsAscii(liveWal, livePruneMarker),
            "pruning schedules WAL truncation and scrubs evicted text from both active files without closing the writer");

        // Deferred VACUUM after ClearAsync when a search snapshot is open completes on retry.
        await live.SaveAsync(Text("clear-vacuum-fixture"), 10);
        _ = await live.SearchIndexAsync("clear-vacuum");
        readerConn.Execute("BEGIN");
        try
        {
            _ = readerConn.Scalar("SELECT COUNT(*) FROM entries");
            var clearedWhileReading = await live.ClearAsync(allData: false);
            Check(clearedWhileReading.CleanupPending && live.CleanupPending,
                "clearing history defers VACUUM while a search read snapshot is active");
        }
        finally { readerConn.Execute("ROLLBACK"); }
        Check(!await live.RetryPendingCleanupAsync() && !live.CleanupPending,
            "retrying deferred cleanup finishes VACUUM after search snapshot closes");
    }

    using var store = new HistoryStore(Path.Combine(parent, "fresh 数据目录"));
    Check(await store.ReadLanguageAsync() == AppLanguage.System && !File.Exists(store.DatabasePath), "language lookup defaults to system without creating a database");
    await store.InitializeAsync();
    var first = await store.SaveAsync(Text("你好 ClipFlow\nsecond line ' SQL"), 500);
    await store.SetFavoriteAsync(first.Id, true);
    await Task.Delay(20);
    await store.SaveAsync(Text("another"), 500);
    var updated = await store.SaveAsync(Text(first.Text!), 500);
    var records = await store.LoadAsync();
    Check(records.Count == 2 && records[0].Id == first.Id && updated.IsFavorite && updated.CopiedAt > first.CopiedAt, "duplicate moves to top, updates time and preserves favorite");
    Check(records[0].Text == first.Text, "Unicode and SQL quoting round trip");
    var nul = await store.SaveAsync(Text("before\0after"), 500);
    Check((await store.LoadAsync()).Single(r => r.Id == nul.Id).Text == "before\0after", "embedded NUL is preserved");
    const string longPrefix = "开始😀\r\n", longSuffix = "\r\n结束🚀";
    var longText = longPrefix + new string('文', 2_000_000 - longPrefix.Length - longSuffix.Length) + longSuffix;
    var longRecord = await store.SaveAsync(Text(longText), 500);
    using var longRestart = new HistoryStore(store.RootPath);
    await longRestart.InitializeAsync();
    Check((await longRestart.LoadAsync()).Single(r => r.Id == longRecord.Id).Text == longText, "two-million-character text survives database restart without truncation");
    Check(TextPreview.Create(longText).Length <= 513 && TextPreview.Create("") == "", "bounded preview supports empty text");
    var indented = new string(' ', 3000) + "\r\n\t　\n    import json\r\n    second line";
    var deepMatchText = new string('a', 100) + "😀" + new string('b', 79) + "DEEP-NEEDLE tail";
    var deepPreview = TextPreview.Create(deepMatchText, deepMatchText.IndexOf("DEEP-NEEDLE", StringComparison.Ordinal));
    Check(TextPreview.Create(indented) == "import json\r\n    second line"
        && TextPreview.Create(indented, indented.IndexOf("import", StringComparison.Ordinal)).StartsWith("import json")
        && deepPreview.StartsWith("…😀", StringComparison.Ordinal) && deepPreview.Contains("DEEP-NEEDLE", StringComparison.Ordinal),
        "leading blank lines and whitespace are skipped and mid-text search previews preserve leading ellipsis and surrogate pairs");
    Check(TextPreview.Create(new string('x', 511) + "😀") == new string('x', 511) + "…",
        "preview boundary preserves surrogate pairs");
    var indentedRecord = await store.SaveAsync(Text(indented), 500);
    Check((await store.LoadHistoryIndexAsync()).Single(p => p.Metadata.Id == indentedRecord.Id).Text!.StartsWith("import json")
        && (await store.LoadPageAsync("", false)).Items.Single(p => p.Metadata.Id == indentedRecord.Id).Text!.StartsWith("import json")
        && (await store.FindAsync(indentedRecord.Id))?.Text == indented, "SQLite preview skips blank lines without changing the original text");

    using var formatStore = new HistoryStore(Path.Combine(parent, "mixed formats"));
    await formatStore.InitializeAsync();
    FileReference[] references = [new(Path.Combine(parent, "计划.pdf"), false), new(Path.Combine(parent, "资料"), true)];
    var files = await formatStore.SaveAsync(ClipboardFormats.FromFiles(references), 500);
    await formatStore.SetFavoriteAsync(files.Id, true);
    references[0] = references[0] with { SizeBytes = 1536 };
    var fileCopy = await formatStore.SaveAsync(ClipboardFormats.FromFiles(references), 500);
    Check(fileCopy.Id == files.Id && fileCopy.IsFavorite && !Directory.EnumerateFiles(formatStore.ImagesPath).Any(),
        "file and folder selections deduplicate and store paths without creating managed files");
    const string url = "https://example.test/主题?q=a%20b#part";
    const string copiedUrl = "  " + url + "\r\n";
    var link = await formatStore.SaveAsync(ClipboardFormats.FromText(copiedUrl)!, 500);
    Check(ClipboardFormats.GetWebLink(copiedUrl)?.OriginalString == url
        && ClipboardFormats.GetWebLink("http://localhost:8080/page")?.Port == 8080,
        "only the URL is passed to the browser, with its path, query and fragment intact");
    Check(new[] { "https://", "file://example.test/notes.txt", "javascript:alert(1)", "see https://example.test",
            "https://example.test/a b", "https://example.test/\nhttps://second.test", "https://example.test/\0a",
            "https://example.test\\wrong", "https://example.test/%no", "https://example.test@another.test" }
        .All(value => ClipboardFormats.GetWebLink(value) is null),
        "non-web protocols, prose and ambiguous addresses stay ordinary text");
    Check(link is { Kind: ContentKind.Text, Text: copiedUrl, Formats: null }
        && (await formatStore.SaveAsync(ClipboardFormats.FromText(copiedUrl)!, 500)).Id == link.Id,
        "links preserve the literal clipboard text and share text deduplication");
    await formatStore.SaveLayoutAsync(HistoryLayout.Grid);
    using var reopenedFormats = new HistoryStore(formatStore.RootPath);
    await reopenedFormats.InitializeAsync();
    Check((await reopenedFormats.FindAsync(files.Id))?.Formats?.Files?.SequenceEqual(references) == true
        && references[0].Describe() == "PDF · 1.5 KB"
        && (await reopenedFormats.LoadPageAsync("计划.pdf", true)).Items.Single().Metadata is { Kind: ContentKind.Files, Formats: null },
        "file types, paths and sizes survive restart, and search doesn't load the file payload in the quick panel");
    var linkRow = (await reopenedFormats.LoadHistoryIndexAsync()).Single(row => row.Metadata.Id == link.Id);
    var prose = await reopenedFormats.SaveAsync(Text(url + new string('a', 2048) + " and a note"), 500);
    var exactUrl = "https://example.test/".PadRight(2044, 'a') + "😀";
    var exactLink = await reopenedFormats.SaveAsync(Text(exactUrl), 500);
    var longerLink = await reopenedFormats.SaveAsync(Text(exactUrl + "b"), 500);
    var splitLink = await reopenedFormats.SaveAsync(Text(exactUrl[..^2] + "aa界 more"), 500);
    var empty = await reopenedFormats.SaveAsync(Text(""), 500);
    var quickRows = (await reopenedFormats.LoadPageAsync("", false)).Items;
    var linkMatches = (await reopenedFormats.LoadPageAsync(url, false)).Items;
    Check(empty.Text == "" && quickRows.Single(row => row.Metadata.Id == empty.Id).Text == ""
        && linkMatches.All(row => row.Metadata.Id != empty.Id),
        "stored empty text does not match a nonempty query or interrupt the search");
    Check(quickRows.Single(row => row.Metadata.Id == exactLink.Id).WebLink?.OriginalString == exactUrl
        && quickRows.Single(row => row.Metadata.Id == longerLink.Id).WebLink is null
        && quickRows.Single(row => row.Metadata.Id == splitLink.Id).WebLink is null,
        "a complete 2048-byte URL is recognized without accepting longer or partial UTF-8 prefixes");
    // Inspect the decoded prefix before the UI's shorter 512-character limit can hide a bad tail.
    var decode = typeof(HistoryStore).GetMethod("DecodePreview", BindingFlags.Static | BindingFlags.NonPublic)!
        .CreateDelegate<Func<byte[], string>>();
    foreach (var character in new[] { "é", "界", "😀" })
    {
        for (var partial = 1; partial < Encoding.UTF8.GetByteCount(character); partial++)
        {
            var prefix = "a\0".PadRight(2048 - partial, 'b');
            Check(decode(Encoding.UTF8.GetBytes(prefix + character)[..2049]) == prefix,
                $"UTF-8 preview omits exactly {partial} incomplete bytes of {character} and preserves NUL");
        }
    }
    Check(linkRow.WebLink?.OriginalString == url
        && quickRows.Single(row => row.Metadata.Id == link.Id).WebLink?.OriginalString == url
        && quickRows.Single(row => row.Metadata.Id == prose.Id).WebLink is null
        && linkMatches.Single(row => row.Metadata.Id == link.Id).WebLink?.OriginalString == url
        && linkMatches.Single(row => row.Metadata.Id == prose.Id).WebLink is null,
        "both history paths recognize saved links and ignore truncated text that resembles a URL");
    Check((await reopenedFormats.LoadSettingsAsync()).Layout == HistoryLayout.Grid, "view mode survives restart");
    await reopenedFormats.DeleteAsync(files.Id);
    Check(await reopenedFormats.FindAsync(files.Id) is null, "removing a file-reference record removes it from history");

    using var pickerStore = new HistoryStore(Path.Combine(parent, "quick-history"));
    await pickerStore.InitializeAsync();
    var olderMatch = await pickerStore.SaveAsync(Text(longText + " PREVIEW-KEY K 𐐀"), 500);
    await pickerStore.SetFavoriteAsync(olderMatch.Id, true);
    var embeddedNul = await pickerStore.SaveAsync(Text("first\0" + new string('界', 800)), 500);
    using (var db = new NativeSqlite(pickerStore.DatabasePath))
    {
        // Put several equal timestamps on either side of the first page boundary.
        db.Execute("""
            WITH RECURSIVE sample(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM sample WHERE n<87)
            INSERT INTO entries(id,kind,text,hash,created_at,copied_at)
            SELECT printf('tie-%03d',n),0,'recent search word '||n,'sample-'||n,1,?
            FROM sample
            """, embeddedNul.CopiedAt.ToUnixTimeMilliseconds() + 1);
    }
    var latest = await pickerStore.LoadPageAsync("", false);
    var middle = await pickerStore.LoadPageAsync("", false, latest.Next);
    var tail = await pickerStore.LoadPageAsync("", false, middle.Next);
    var allPreviews = latest.Items.Concat(middle.Items).Concat(tail.Items).ToArray();
    Check(latest.Items.Count == 40 && middle.Items.Count == 40 && tail.Items.Count == 9 && tail.Next is null
        && allPreviews.Select(row => row.Metadata.Id).SequenceEqual((await pickerStore.LoadAsync()).Select(row => row.Id)),
        "history pages visit equal timestamps in stable order without skips or duplicates");
    Check(allPreviews.All(row => row.Metadata.Text is null && row.Text!.Length <= 513)
        && allPreviews.Single(row => row.Metadata.Id == embeddedNul.Id).Text == TextPreview.Create(embeddedNul.Text!)
        && allPreviews.Last().Text == TextPreview.Create(olderMatch.Text!),
        "preview pages bound text and preserve Unicode and embedded NUL");
    var matchPage = await pickerStore.LoadPageAsync("preview-key", false);
    Check(matchPage.Items.Single() is { } found && found.Metadata.Id == olderMatch.Id
        && found.Text!.Contains("PREVIEW-KEY K") && (await pickerStore.FindAsync(found.Metadata.Id))?.Text == olderMatch.Text,
        "full-text search reaches beyond the first page and opens the original text by ID");
    var unicodeMatch = await pickerStore.LoadPageAsync("𐐨", false);
    var nulMatch = await pickerStore.LoadPageAsync("\0界", false);
    Check(unicodeMatch.Items.Single().Metadata.Id == olderMatch.Id
        && nulMatch.Items.Single().Text == TextPreview.Create(embeddedNul.Text!),
        "SQLite search uses ordinal Unicode case folding and matches across embedded NULs");
    var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
    var noMatch = await pickerStore.LoadPageAsync("absent from the long-text fixture", false);
    var searchAllocations = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
    Check(noMatch.Items.Count == 0 && searchAllocations < 1_000_000,
        "a nonmatching two-million-character row is not allocated as a managed string");

    var searchDatabaseField = typeof(HistoryStore).GetField("_searchDatabase", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var searchConnection = (NativeSqlite)searchDatabaseField.GetValue(pickerStore)!;
    searchConnection.Execute("BEGIN");
    try
    {
        var priorCount = searchConnection.Scalar("SELECT COUNT(*) FROM settings");
        await pickerStore.SaveLanguageAsync(AppLanguage.English).WaitAsync(TimeSpan.FromSeconds(5));
        Check(searchConnection.Scalar("SELECT COUNT(*) FROM settings") == priorCount
            && await pickerStore.ReadLanguageAsync() == AppLanguage.English,
            "the search reader can hold a WAL snapshot while the writer commits");
    }
    finally { searchConnection.Execute("ROLLBACK"); }
    var searchPage = await pickerStore.LoadPageAsync("SEARCH WORD", false);
    var nextMatches = await pickerStore.LoadPageAsync("SEARCH WORD", false, searchPage.Next);
    var tailMatches = await pickerStore.LoadPageAsync("SEARCH WORD", false, nextMatches.Next);
    var allSearchIds = searchPage.Items.Concat(nextMatches.Items).Concat(tailMatches.Items).Select(row => row.Metadata.Id).ToArray();
    using (var db = new NativeSqlite(pickerStore.DatabasePath))
    {
        db.Execute("UPDATE entries SET favorite=1 WHERE id LIKE 'tie-0%'");
    }
    var favPage1 = await pickerStore.LoadPageAsync("", true);
    var favPage2 = await pickerStore.LoadPageAsync("", true, favPage1.Next);
    var favPage3 = await pickerStore.LoadPageAsync("", true, favPage2.Next);
    Check(searchPage.Items.Count == 40 && nextMatches.Items.Count == 40 && tailMatches.Items.Count == 7 && tailMatches.Next is null
        && allSearchIds.Distinct(StringComparer.Ordinal).Count() == 87
        && favPage1.Items.Count == 40 && favPage2.Items.Count == 40 && favPage3.Items.Count == 8 && favPage3.Next is null
        && favPage3.Items.Last().Metadata.Id == olderMatch.Id,
        "search and favorites page over the full history without skips or duplicates");
    using (var cancelPage = new CancellationTokenSource())
    {
        cancelPage.Cancel();
        var canceledPage = false;
        try { await pickerStore.LoadPageAsync("search", false, cancellationToken: cancelPage.Token); }
        catch (OperationCanceledException) { canceledPage = true; }
        Check(canceledPage, "pre-canceled page reads cancel immediately");
    }
    using (var midQueryCancel = new CancellationTokenSource())
    {
        var searchMethod = typeof(NativeSqlite).GetMethod("Search", BindingFlags.Instance | BindingFlags.NonPublic)!;
        midQueryCancel.CancelAfter(15);
        var interruptedMidQuery = false;
        try
        {
            searchMethod.Invoke(searchConnection, [
                "WITH RECURSIVE spin(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM spin WHERE n<5000000) SELECT n FROM spin",
                "x", midQueryCancel.Token, Array.Empty<object?>()
            ]);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is OperationCanceledException) { interruptedMidQuery = true; }
        Check(interruptedMidQuery && searchConnection.Scalar("SELECT 1") == 1,
            "SQLite progress handler interrupts active queries mid-execution and leaves the connection usable");
    }
    var copiedAt = await pickerStore.TouchAsync(olderMatch.Id);
    var afterCopy = await pickerStore.LoadPageAsync("", false);
    Check(copiedAt == afterCopy.Items[0].Metadata.CopiedAt && afterCopy.Items[0].Metadata.Id == olderMatch.Id
        && afterCopy.Revision > latest.Revision && await pickerStore.TouchAsync("missing") is null,
        "copy recency updates one record, invalidates the first page and never recreates a missing record");
    await pickerStore.DeleteAsync(olderMatch.Id);
    Check(pickerStore.Revision > matchPage.Revision && await pickerStore.FindAsync(olderMatch.Id) is null,
        "a committed deletion invalidates the cached page and removes its copy source");
    var revisionBeforeClear = pickerStore.Revision;
    await pickerStore.ClearAsync(false);
    Check(pickerStore.Revision > revisionBeforeClear && (await pickerStore.LoadPageAsync("", false)).Items.Count == 0,
        "clearing history invalidates its preview snapshot");

    await store.SaveSettingsAsync(new AppSettings(ThemeMode.Dark, false, 20));
    using var restarted = new HistoryStore(store.RootPath);
    await restarted.InitializeAsync();
    Check((await restarted.LoadAsync()).Any(r => r.Id == first.Id && r.IsFavorite), "restart persistence");
    Check(await restarted.LoadSettingsAsync() == new AppSettings(ThemeMode.Dark, false, 20), "settings persistence");
    await store.SaveLanguageAsync(AppLanguage.TraditionalChinese);
    using var languageReader = new HistoryStore(store.RootPath);
    Check(await languageReader.ReadLanguageAsync() == AppLanguage.TraditionalChinese
        && await restarted.LoadSettingsAsync() == new AppSettings(ThemeMode.Dark, false, 20, Language: AppLanguage.TraditionalChinese),
        "language preference is available before app initialization and preserves other settings");
    using (var db = new NativeSqlite(store.DatabasePath)) db.Execute("UPDATE settings SET value='invalid' WHERE key='language'");
    Check(await languageReader.ReadLanguageAsync() == AppLanguage.System && (await store.LoadSettingsAsync()).Language == AppLanguage.System,
        "invalid language preferences fall back to system");
    await store.SaveLanguageAsync(AppLanguage.English);

    Check(LocalizedStrings.ResolveCulture(AppLanguage.System, ["fr-FR", "zh-Hant-HK"]).Name == "zh-TW"
        && LocalizedStrings.ResolveCulture(AppLanguage.System, ["zh-SG"]).Name == "zh-CN"
        && LocalizedStrings.ResolveCulture(AppLanguage.System, ["ja-JP"]).Name == "en-US", "system language maps supported Windows preferences and falls back to English");
    foreach (var (language, expected) in new[] { (AppLanguage.English, "Settings"), (AppLanguage.TraditionalChinese, "設定"), (AppLanguage.SimplifiedChinese, "设置") })
    {
        LocalizedStrings.UseCulture(LocalizedStrings.ResolveCulture(language, ["de-DE"]));
        Check(LocalizedStrings.L("Settings") == expected, $"{language} uses its own translation resources");
    }
    var pixels = new byte[] { 1, 2, 3, 255 };
    var hash = ContentIdentity.ImageHash(pixels, 1, 1);
    Check(hash != ContentIdentity.ImageHash(pixels, 1, 2), "image identity includes dimensions");
    var externalRejected = false;
    try { await store.SaveAsync(new CapturedContent(ContentKind.Image, null, hash, ImagePath: Path.Combine(Path.GetTempPath(), "external-screenshot.png")), 500); }
    catch (InvalidDataException ex) when (ex.Message == LocalizedStrings.L("ImageRequiresLocalCopy")) { externalRejected = true; }
    Check(externalRejected && !(await store.LoadAsync()).Any(r => r.Kind == ContentKind.Image), "saving an image requires bytes for an owned copy");
    var ownedImage = Path.Combine("images", "fixture.png");
    Check(store.ResolveFile(ownedImage) == Path.Combine(store.ImagesPath, "fixture.png"), "image path resolution allows an owned image");
    foreach (var (path, label) in new[]
    {
        (Path.Combine("images", "..", "fixture.png"), "relative traversal"),
        (Path.Combine(store.RootPath, "fixture.png"), "absolute external path"),
        (Path.Combine("images-sibling", "fixture.png"), "sibling prefix")
    })
    {
        var pathRejected = false;
        try { _ = store.ResolveFile(path); }
        catch (InvalidDataException ex) when (ex.Message == LocalizedStrings.L("ImagePathOutsideStorage")) { pathRejected = true; }
        Check(pathRejected, $"the image path resolver rejects {label}");
    }
    var image = await store.SaveAsync(new CapturedContent(ContentKind.Image, null, hash, Width: 1, Height: 1, ImagePng: [1, 2, 3], ThumbnailPng: [4, 5]), 500);
    Check(File.Exists(store.ResolveFile(image.ImagePath!)) && File.Exists(store.ResolveFile(image.ThumbnailPath!)), "image and thumbnail saved outside SQLite");
    await store.SaveAsync(new CapturedContent(ContentKind.Image, null, hash, Width: 1, Height: 1, ImagePng: [1, 2, 3], ThumbnailPng: [4, 5]), 500);
    Check((await store.LoadAsync()).Count(r => r.Kind == ContentKind.Image) == 1, "image deduplication");
    await store.DeleteAsync(image.Id);
    Check(!Directory.EnumerateFiles(store.ImagesPath).Any(), "image delete removes original and thumbnail");

    using var imageStore = new HistoryStore(Path.Combine(parent, "image-reuse-and-cleanup"));
    await imageStore.InitializeAsync();
    var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aP3sAAAAASUVORK5CYII=");
    var capture = new CapturedContent(ContentKind.Image, null, hash, Width: 1, Height: 1, ImagePng: png, ThumbnailPng: png);
    var originalImage = await imageStore.SaveAsync(capture, 500);
    Check(originalImage.Formats?.Image is { SourcePath: null, LocalBytes: { } savedBytes } && savedBytes == (ulong)png.Length,
        "a bitmap records the actual size of its saved copy");
    var originalFile = imageStore.ResolveFile(originalImage.ImagePath!);
    var thumbnailFile = imageStore.ResolveFile(originalImage.ThumbnailPath!);
    await imageStore.SetFavoriteAsync(originalImage.Id, true);
    await imageStore.SetPinnedAsync(originalImage.Id, true);
    var writeTime = File.GetLastWriteTimeUtc(originalFile);
    using (File.Open(originalFile, FileMode.Open, FileAccess.Read, FileShare.Read))
    {
        var source = new ImageFileDetails(Path.Combine(parent, "source.webp"), 1777);
        var reused = await imageStore.TryReuseImageAsync(hash, 500, source: source);
        Check(reused?.Updated is { IsFavorite: true, IsPinned: true } reusedImage && reusedImage.Id == originalImage.Id
            && reusedImage.CopiedAt > originalImage.CopiedAt && File.GetLastWriteTimeUtc(originalFile) == writeTime,
            "duplicate PNG updates recency and keeps the existing assets, favorite and pin");
        _ = await imageStore.TryReuseImageAsync(hash, 500);
        Check((await imageStore.LoadHistoryIndexAsync()).Single().Metadata.Formats?.Image ==
            source with { LocalBytes = (ulong)png.Length }, "deduplicated images keep the original path and real file size in the history index");
    }
    File.Delete(thumbnailFile);
    var beforeRepair = imageStore.Revision;
    Check(await imageStore.TryReuseImageAsync(hash, 500) is null && imageStore.Revision == beforeRepair,
        "a missing thumbnail requires encoding without changing the saved record");
    var repaired = await imageStore.SaveAsync(capture, 500);
    await File.WriteAllBytesAsync(originalFile, [1, 2, 3]);
    Check(repaired.Id == originalImage.Id && File.Exists(thumbnailFile) && await imageStore.TryReuseImageAsync(hash, 500) is null,
        "recapture repairs a missing asset and rejects an incomplete PNG");
    await imageStore.SaveAsync(capture, 500);

    using (File.Open(originalFile, FileMode.Open, FileAccess.Read, FileShare.Read))
    {
        var deletion = await imageStore.DeleteAsync(originalImage.Id);
        var saved = await imageStore.SaveChangeAsync(Text("committed with deferred cleanup"), 500);
        var settingsChange = await imageStore.SaveSettingsAsync(new AppSettings(ThemeMode.Dark));
        Check(deletion.RemovedIds.SequenceEqual([originalImage.Id]) && saved.Updated is not null
            && saved.PreviousRevision == deletion.Revision && settingsChange.Revision == saved.Revision
            && imageStore.CleanupPending && File.Exists(originalFile) && !File.Exists(thumbnailFile)
            && (await imageStore.LoadSettingsAsync()).Theme == ThemeMode.Dark,
            "a locked image cannot make a committed delete, capture or settings change report a failure");
    }
    await imageStore.SaveSettingsAsync(new AppSettings(ThemeMode.Light));
    Check(!imageStore.CleanupPending && !File.Exists(originalFile), "the next write retries deferred image cleanup");
    await imageStore.SaveAsync(capture, 500);
    using (File.Open(originalFile, FileMode.Open, FileAccess.Read, FileShare.Read))
    {
        var clear = await imageStore.ClearAsync(allData: false);
        Check(clear.Cleared && clear.CleanupPending && (await imageStore.LoadAsync()).Count == 0,
            "clear commits the empty history while a locked asset awaits cleanup");
    }
    Check(!await imageStore.RetryPendingCleanupAsync() && !File.Exists(originalFile),
        "deferred cleanup can complete without another history mutation");

    using var retention = new HistoryStore(Path.Combine(parent, "protected-retention"));
    await retention.InitializeAsync();
    var favoriteImage = await retention.SaveAsync(capture, 500);
    await retention.SetFavoriteAsync(favoriteImage.Id, true);
    var pinnedOnly = await retention.SaveAsync(Text("pinned without favorite flag"), 500);
    // The schema permits a pin flag in existing data even when the favorite flag is clear.
    using (var db = new NativeSqlite(retention.DatabasePath))
        db.Execute("UPDATE entries SET pinned=1 WHERE id=?", pinnedOnly.Id);
    var ordinaryImage = await retention.SaveAsync(capture with { Hash = ContentIdentity.ImageHash([8, 9, 10, 255], 1, 1) }, 500);
    var ordinaryRecords = new List<ClipboardRecord>();
    for (var i = 0; i < 11; i++) ordinaryRecords.Add(await retention.SaveAsync(Text("ordinary " + i), 500));

    var trimmed = await retention.SaveSettingsAsync(new AppSettings(HistoryLimit: 10));
    Check(trimmed.RemovedIds.SequenceEqual([ordinaryRecords[0].Id, ordinaryImage.Id])
        && !File.Exists(retention.ResolveFile(ordinaryImage.ImagePath!))
        && !File.Exists(retention.ResolveFile(ordinaryImage.ThumbnailPath!)),
        "lowering the limit evicts the oldest ordinary records and cleans up their image files");
    var nextCapture = await retention.SaveChangeAsync(Text("new copy at limit"), 10);
    Check(nextCapture.RemovedIds.SequenceEqual([ordinaryRecords[1].Id]), "copying at the limit evicts the oldest ordinary record");
    await retention.SaveAsync(Text("above limit before image reuse"), 500);
    var reusedFavorite = await retention.TryReuseImageAsync(favoriteImage.Hash, 10);
    Check(reusedFavorite?.Updated is { IsFavorite: true } && reusedFavorite.RemovedIds.SequenceEqual([ordinaryRecords[2].Id])
        && await retention.FindAsync(pinnedOnly.Id) is { IsPinned: true, IsFavorite: false }
        && (await retention.LoadAsync()).Count == 12
        && File.Exists(retention.ResolveFile(favoriteImage.ImagePath!))
        && File.Exists(retention.ResolveFile(favoriteImage.ThumbnailPath!)),
        "automatic pruning preserves favorites, pins and the protected original image and thumbnail");

    using var changes = new HistoryStore(Path.Combine(parent, "incremental-history"));
    await changes.InitializeAsync();
    var oldest = await changes.SaveAsync(Text("oldest"), 10);
    for (var i = 0; i < 9; i++) await changes.SaveAsync(Text("delta fixture " + i), 10);
    var replacement = await changes.SaveChangeAsync(Text("newest"), 10);
    var marked = await changes.SetFavoriteAsync(replacement.Updated!.Id);
    Check(replacement.RemovedIds.SequenceEqual([oldest.Id]) && replacement.Updated.Text == "newest"
        && marked.PreviousRevision == replacement.Revision && marked.Updated?.IsFavorite == true
        && (await changes.LoadAsync()).Count == 10, "insert, retention and favorite mutations return authoritative deltas");
    var appearance = await changes.SaveSettingsAsync(new AppSettings(ThemeMode.Dark, HistoryLimit: 500));
    Check(appearance.Revision == marked.Revision && appearance.RemovedIds.Count == 0, "appearance settings leave the history revision unchanged");
    await changes.SaveAsync(Text("above the limit first"), 500);
    await changes.SaveAsync(Text("above the limit second"), 500);
    var lowerLimit = await changes.SaveSettingsAsync(new AppSettings(ThemeMode.Dark, HistoryLimit: 10));
    Check(lowerLimit.RemovedIds.Count == 1 && (await changes.LoadAsync()).Count == 11,
        "lowering the retention limit prunes and returns just the evicted records");

    for (var i = 0; i < 25; i++) await store.SaveAsync(Text("prune " + i), 10);
    var retained = await store.LoadAsync();
    Check(retained.Count(record => !record.IsFavorite && !record.IsPinned) == 10
        && retained.Any(record => record.Id == first.Id && record.IsFavorite), "retention cap counts only ordinary records");
    await store.ClearAsync(false);
    Check((await store.LoadAsync()).Count == 0 && (await store.LoadSettingsAsync()) is { Theme: ThemeMode.Dark, Language: AppLanguage.English }, "clear history preserves settings");
    await store.ClearAsync(true);
    Check(await store.LoadSettingsAsync() == new AppSettings() && await languageReader.ReadLanguageAsync() == AppLanguage.System, "clear all resets settings including language");
    using var migration = new HistoryStore(Path.Combine(parent, "migration"));
    Directory.CreateDirectory(migration.RootPath);
    using (var db = new NativeSqlite(migration.DatabasePath))
    {
        db.Execute("CREATE TABLE entries(id TEXT PRIMARY KEY, kind INTEGER NOT NULL, text TEXT, hash TEXT NOT NULL, image_path TEXT, width INTEGER NOT NULL DEFAULT 0, height INTEGER NOT NULL DEFAULT 0, created_at INTEGER NOT NULL, copied_at INTEGER NOT NULL, favorite INTEGER NOT NULL DEFAULT 0)");
        db.Execute("CREATE TABLE settings(key TEXT PRIMARY KEY,value TEXT NOT NULL)");
        db.Execute("INSERT INTO entries VALUES('old',0,'legacy','legacy-hash',NULL,0,0,1,2,1)");
        db.Execute("INSERT INTO entries VALUES('new',0,'legacy','legacy-hash',NULL,0,0,1,3,0)");
        db.Execute("INSERT INTO entries VALUES('url',0,'https://example.test/legacy','link-hash',NULL,0,0,1,1,1)");
        db.Execute("INSERT INTO settings VALUES('theme','Dark')");
        db.Execute("PRAGMA user_version=1");
    }
    var upgradedSession = new HistorySession(migration);
    await upgradedSession.InitializeAsync();
    Check(!upgradedSession.ShouldShowOobe, "upgrading a legacy database with history skips onboarding");
    var migrated = await migration.LoadAsync();
    Check(migrated.Count == 2 && migrated[0].Id == "new" && migrated[0].IsFavorite && migrated[0].Text == "legacy", "v1 migration preserves newest content and merges favorite");
    Check(migrated.Single(r => r.Id == "url") is { Kind: ContentKind.Text, IsFavorite: true },
        "schema upgrade leaves saved URLs as text and preserves favorites");
    Check((await migration.LoadSettingsAsync()).Theme == ThemeMode.Dark, "migration preserves settings");
    var postV1 = await migration.SaveAsync(Text("post-v1-write"), 500);
    var postV1Found = await migration.FindAsync(postV1.Id);
    await migration.DeleteAsync(postV1.Id);
    using (var db = new NativeSqlite(migration.DatabasePath))
    {
        Check(db.Scalar("PRAGMA user_version") == HistoryStore.SchemaVersion
            && postV1.Text == "post-v1-write" && postV1Found?.Text == "post-v1-write"
            && (string)db.Query("PRAGMA integrity_check")[0][0]! == "ok"
            && db.Scalar("SELECT count(*) FROM sqlite_master WHERE type='index' AND name IN ('idx_kind','idx_favorite_pinned','idx_merge_v1')") == 0,
            "v1 migration updates schema version, removes obsolete indexes, supports post-migration writes and preserves integrity");
    }
    using var v2 = new HistoryStore(Path.Combine(parent, "v2 migration"));
    Directory.CreateDirectory(v2.ImagesPath);
    File.WriteAllBytes(Path.Combine(v2.ImagesPath, "old.png"), [1, 2, 3]);
    File.WriteAllBytes(Path.Combine(v2.ImagesPath, "old.thumb.png"), [4, 5]);
    using (var db = new NativeSqlite(v2.DatabasePath))
    {
        db.Execute("CREATE TABLE entries(id TEXT PRIMARY KEY,kind INTEGER NOT NULL,text TEXT,hash TEXT NOT NULL,image_path TEXT,width INTEGER NOT NULL DEFAULT 0,height INTEGER NOT NULL DEFAULT 0,created_at INTEGER NOT NULL,copied_at INTEGER NOT NULL,favorite INTEGER NOT NULL DEFAULT 0,thumbnail_path TEXT)");
        db.Execute("CREATE TABLE settings(key TEXT PRIMARY KEY,value TEXT NOT NULL)");
        db.Execute("CREATE UNIQUE INDEX idx_content ON entries(kind,hash)");
        db.Execute("CREATE INDEX idx_copied ON entries(copied_at DESC)");
        db.Execute("CREATE INDEX idx_favorite ON entries(favorite,copied_at DESC)");
        db.Execute("CREATE INDEX idx_kind ON entries(kind,copied_at DESC)");
        db.Execute("INSERT INTO entries VALUES('text',0,'旧版收藏','text',NULL,0,0,1,2,1,NULL)");
        db.Execute("INSERT INTO entries VALUES('image',1,NULL,'image','images/old.png',2,3,1,3,1,'images/old.thumb.png')");
        db.Execute("INSERT INTO settings VALUES('theme','Dark')");
        db.Execute("PRAGMA user_version=2");
    }
    await v2.InitializeAsync();
    Check((await v2.LoadAsync()) is var oldRows && oldRows.Count == 2 && oldRows.All(r => r.IsFavorite && !r.IsPinned)
        && oldRows.Single(r => r.Id == "text").Text == "旧版收藏" && File.Exists(Path.Combine(v2.ImagesPath, "old.png"))
        && File.Exists(Path.Combine(v2.ImagesPath, "old.thumb.png")), "v2 to v3 preserves favorites, text and owned image files");
    Check((await v2.LoadSettingsAsync()) is { Theme: ThemeMode.Dark, Backdrop: BackdropLevel.Strong, FavoriteSort: HistorySortMode.RecentCopy, RecentSort: HistorySortMode.RecentCopy }, "old settings receive compatible backdrop and sort defaults");
    var postV2 = await v2.SaveAsync(Text("post-v2-write"), 500);
    using (var db = new NativeSqlite(v2.DatabasePath))
    {
        Check(postV2.Text == "post-v2-write" && (await v2.FindAsync(postV2.Id))?.Text == "post-v2-write"
            && db.Scalar("PRAGMA user_version") == HistoryStore.SchemaVersion
            && (string)db.Query("PRAGMA integrity_check")[0][0]! == "ok"
            && db.Scalar("SELECT count(*) FROM sqlite_master WHERE type='index' AND name IN ('idx_kind','idx_favorite_pinned','idx_merge_v1')") == 0,
            "v2 migration removes obsolete indexes, supports post-migration writes and preserves integrity");
    }
    using var favoriteStore = new HistoryStore(Path.Combine(parent, "favorites"));
    await favoriteStore.InitializeAsync();
    var middleFav = await favoriteStore.SaveAsync(Text("Middle"), 500);
    var alpha = await favoriteStore.SaveAsync(Text("Alpha"), 500);
    var beta = await favoriteStore.SaveAsync(Text("Beta"), 500);
    var other = await favoriteStore.SaveAsync(Text("not favorite"), 500);
    await favoriteStore.SetFavoriteAsync(middleFav.Id, true);
    await favoriteStore.SetFavoriteAsync(alpha.Id, true); await favoriteStore.SetFavoriteAsync(beta.Id, true);
    await favoriteStore.SetPinnedAsync(alpha.Id, true); await favoriteStore.SetPinnedAsync(other.Id, true);
    var favorites = await favoriteStore.LoadAsync();
    Check(HistoryOrdering.ApplyToFavorites(favorites, HistorySortMode.RecentCopy).First().Id == alpha.Id
        && favorites.First().Id == other.Id && !favorites.Single(r => r.Id == other.Id).IsPinned, "pinning affects favorites only and cannot pin non-favorites");
    await favoriteStore.SaveAsync(Text("Alpha"), 500);
    Check((await favoriteStore.LoadAsync()).Single(r => r.Id == alpha.Id).IsPinned, "duplicate copy preserves favorite pin");
    await favoriteStore.SetPinnedAsync(alpha.Id, false);
    // Re-save Beta so all three sort modes have strictly distinct winners: Recent=Beta, Oldest=Middle, Content=Alpha.
    await favoriteStore.SaveAsync(Text("Beta"), 500);
    favorites = await favoriteStore.LoadAsync();
    Check(HistoryOrdering.ApplyToFavorites(favorites, HistorySortMode.RecentCopy).First().Id == beta.Id
        && HistoryOrdering.ApplyToFavorites(favorites, HistorySortMode.OldestCopy).First().Id == middleFav.Id
        && HistoryOrdering.ApplyToFavorites(favorites, HistorySortMode.Content).First().Id == alpha.Id, "favorite time and content ordering produce distinct winners");
    await favoriteStore.SetPinnedAsync(beta.Id, true);
    await favoriteStore.SaveSettingsAsync(new AppSettings(Backdrop: BackdropLevel.Solid, FavoriteSort: HistorySortMode.Content, RecentSort: HistorySortMode.OldestCopy));
    using var featureRestart = new HistoryStore(favoriteStore.RootPath); await featureRestart.InitializeAsync();
    Check((await featureRestart.LoadAsync()).Single(r => r.Id == beta.Id).IsPinned
        && (await featureRestart.LoadSettingsAsync()) is { Backdrop: BackdropLevel.Solid, FavoriteSort: HistorySortMode.Content, RecentSort: HistorySortMode.OldestCopy }, "pin, backdrop and independent history sort orders survive restart");
    await favoriteStore.SetFavoriteAsync(beta.Id, false);
    await favoriteStore.SetFavoriteAsync(beta.Id, true);
    Check(!(await favoriteStore.LoadAsync()).Single(r => r.Id == beta.Id).IsPinned, "removing a favorite clears its pin before re-favoriting");
    using (var db = new NativeSqlite(favoriteStore.DatabasePath))
    { db.Execute("UPDATE settings SET value='999' WHERE key IN ('backdrop','favorite_sort','recent_sort')"); }
    Check((await favoriteStore.LoadSettingsAsync()) is { Backdrop: BackdropLevel.Strong, FavoriteSort: HistorySortMode.RecentCopy, RecentSort: HistorySortMode.RecentCopy }, "invalid appearance and sort settings fall back safely");
    using (var db = new NativeSqlite(migration.DatabasePath)) db.Execute("PRAGMA user_version=99");
    var rejected = false;
    using var newer = new HistoryStore(migration.RootPath);
    try { await newer.InitializeAsync(); } catch (InvalidDataException) { rejected = true; }
    using (var db = new NativeSqlite(migration.DatabasePath)) Check(rejected && db.Scalar("SELECT COUNT(*) FROM entries") == migrated.Count, "future schema rejected without data loss");
    using var broken = new HistoryStore(Path.Combine(parent, "broken"));
    Directory.CreateDirectory(broken.RootPath);
    var damaged = new byte[] { 0, 1, 2, 3, 4 };
    await File.WriteAllBytesAsync(broken.DatabasePath, damaged);
    var failed = false;
    try { await broken.InitializeAsync(); } catch (IOException) { failed = true; }
    Check(failed && File.ReadAllBytes(broken.DatabasePath).SequenceEqual(damaged), "initialization failure retains corrupt database");
    var journalPath = broken.DatabasePath + "-journal";
    await File.WriteAllBytesAsync(journalPath, damaged);
    var recovery = broken.ResetBrokenDataAsync();
    var afterRecovery = broken.LoadAsync();
    await Task.WhenAll(recovery, afterRecovery).WaitAsync(TimeSpan.FromSeconds(10));
    Check(!File.Exists(journalPath) && (await afterRecovery).Count == 0 && await broken.LoadSettingsAsync() == new AppSettings(),
        "explicit recovery removes the rollback journal and initializes the database before queued reads");
    var attempts = 0;
    var result = await RetryPolicy.RunAsync(() => { if (++attempts < 3) throw new IOException(); return Task.FromResult(42); }, e => e is IOException);
    Check(result == 42 && attempts == 3, "temporary failure recovers");
    attempts = 0;
    var busyThenReady = await RetryPolicy.TryRunAsync(() => Task.FromResult((++attempts == 3, attempts)));
    Check(busyThenReady is (true, 3), "clipboard busy can recover without throwing");
    attempts = 0;
    var alwaysBusy = await RetryPolicy.TryRunAsync(() => Task.FromResult((false, ++attempts)));
    Check(alwaysBusy is (false, 4), "persistent clipboard busy stops after four attempts without throwing");
    attempts = 0;
    var persistentIoThrown = false;
    try { await RetryPolicy.RunAsync<int>(() => { attempts++; throw new IOException(); }, _ => true); }
    catch (IOException) { persistentIoThrown = true; }
    Check(persistentIoThrown && attempts == 4, "persistent failure has bounded retries and propagates its exception");
    attempts = 0;
    var unsupportedThrown = false;
    try { await RetryPolicy.RunAsync<int>(() => { attempts++; throw new InvalidDataException(); }, _ => false); }
    catch (InvalidDataException) { unsupportedThrown = true; }
    Check(unsupportedThrown && attempts == 1, "unsupported format is not retried and propagates its exception");
    using var canceled = new CancellationTokenSource();
    canceled.Cancel();
    var observedCancellation = false;
    var ranCanceledAttempt = false;
    try { await RetryPolicy.RunAsync(() => { ranCanceledAttempt = true; return Task.FromResult(0); }, _ => true, canceled.Token); }
    catch (OperationCanceledException) { observedCancellation = true; }
    Check(observedCancellation && !ranCanceledAttempt, "a canceled retry does not start the operation");
    var viewport = new ImageViewport(800, 600, 1254, 1254);
    var centered = viewport.Bound(0, 0, viewport.FitScale);
    Check(centered == (112, 12) && viewport.Bound(-500, -500, 1) == (-454, -500)
        && new ImageViewport(800, 600, 20, 4000).FitScale == .144,
        "preview fits square and tall images, centers the short axis and clamps panning");
    var zoomed = viewport.ZoomAt(-230, -300, 1, 1.25, 400, 300);
    Check(zoomed == (-387.5, -450) && viewport.ZoomAt(zoomed.X, zoomed.Y, 1.25, 1, 400, 300) == (-230, -300),
        "zoom in and out keeps the same image pixel under the pointer");
    var roomyDialog = ImageWindowSizing.Dialog(1500, 1000);
    var smallDialog = ImageWindowSizing.Dialog(760, 560);
    Check(roomyDialog.Width == 900 && smallDialog.Width == 712
        && Math.Abs(smallDialog.Width / smallDialog.Height - 1.618) < .001,
        "image preview dialog keeps its golden ratio and fits a small host");
    Check(ImageWindowSizing.Client(640, 480, 1600, 900) == (640, 480)
        && ImageWindowSizing.Client(4000, 2000, 1600, 900) == (1600, 800),
        "standalone preview uses actual image dimensions unless the work area is too small");

    // Issue 04: preserve unknown / user-exported files in ImagesPath while still cleaning managed orphans and legacy referenced files.
    using (var orphanStore = new HistoryStore(Path.Combine(parent, "user-export-preservation")))
    {
        await orphanStore.InitializeAsync();
        var userExport = Path.Combine(orphanStore.ImagesPath, "my-export.png");
        var unknownNote = Path.Combine(orphanStore.ImagesPath, "notes.txt");
        var managedHash = ContentIdentity.ImageHash([11, 22, 33, 255], 1, 1);
        var orphanManaged = Path.Combine(orphanStore.ImagesPath, managedHash + ".png");
        var orphanTemp = Path.Combine(orphanStore.ImagesPath, managedHash + ".thumb.png.tmp");
        var legacyReferenced = Path.Combine(orphanStore.ImagesPath, "legacy-old.png");
        File.WriteAllBytes(userExport, [1, 2, 3]);
        File.WriteAllText(unknownNote, "keep me");
        File.WriteAllBytes(orphanManaged, [4, 5, 6]);
        File.WriteAllBytes(orphanTemp, [7, 8]);
        File.WriteAllBytes(legacyReferenced, [9, 10]);
        using (var db = new NativeSqlite(orphanStore.DatabasePath))
            db.Execute("INSERT INTO entries(id,kind,text,hash,image_path,width,height,created_at,copied_at,favorite,pinned) VALUES('legacy',1,NULL,'legacy-hash','images/legacy-old.png',1,1,1,1,0,0)");
        await orphanStore.InitializeAsync();
        Check(File.Exists(userExport) && File.Exists(unknownNote) && File.Exists(legacyReferenced)
            && !File.Exists(orphanManaged) && !File.Exists(orphanTemp),
            "startup orphan cleanup removes only unmanaged ClipFlow hash files and preserves user exports and legacy referenced images");
        Check(orphanStore.IsInsideStorage(userExport) && orphanStore.IsInsideStorage(orphanStore.RootPath)
            && !orphanStore.IsInsideStorage(Path.Combine(parent, "outside.png")),
            "storage boundary check detects paths inside ClipFlow data storage and allows external folders");
        await orphanStore.ClearAsync(allData: false);
        Check(!File.Exists(legacyReferenced) && File.Exists(userExport) && File.Exists(unknownNote),
            "clear history deletes legacy referenced images while preserving user-exported files in the images folder");
        File.WriteAllBytes(orphanManaged, [4, 5, 6]);
        await orphanStore.ResetBrokenDataAsync();
        Check(!File.Exists(orphanManaged) && File.Exists(userExport) && File.Exists(unknownNote),
            "broken data reset deletes only ClipFlow-managed files and preserves unknown files");
    }

    // Issue 07: unfavoriting enforces the ordinary retention limit in the same transaction.
    using (var unfavoriteStore = new HistoryStore(Path.Combine(parent, "unfavorite-limit")))
    {
        await unfavoriteStore.InitializeAsync();
        await unfavoriteStore.SaveSettingsAsync(new AppSettings(HistoryLimit: 10));
        var oldestFav = await unfavoriteStore.SaveAsync(Text("oldest-favorite"), 10);
        await unfavoriteStore.SetFavoriteAsync(oldestFav.Id, true, 10);
        var ordinaryTen = new List<ClipboardRecord>();
        for (var i = 0; i < 10; i++) ordinaryTen.Add(await unfavoriteStore.SaveAsync(Text($"ordinary-{i}"), 10));
        var evictedSelf = await unfavoriteStore.SetFavoriteAsync(oldestFav.Id, false, 10);
        var afterSelfEvict = await unfavoriteStore.LoadAsync();
        Check(evictedSelf.Updated is null && evictedSelf.RemovedIds.SequenceEqual([oldestFav.Id])
            && afterSelfEvict.Count == 10 && afterSelfEvict.All(r => r.Id != oldestFav.Id),
            "unfavoriting the oldest record prunes itself in the same transaction without returning it as Updated");

        var newestFav = await unfavoriteStore.SaveAsync(Text("newest-favorite"), 10);
        await unfavoriteStore.SetFavoriteAsync(newestFav.Id, true, 10);
        // Bring ordinary count back to 10 (9 remain after newestFav replaced ordinaryTen[0], add one more).
        var tenthOrdinary = await unfavoriteStore.SaveAsync(Text("ordinary-extra"), 10);
        // Pass historyLimit: null to verify the DB settings fallback path.
        var evictedOther = await unfavoriteStore.SetFavoriteAsync(newestFav.Id, false);
        var afterOtherEvict = await unfavoriteStore.LoadAsync();
        Check(evictedOther.Updated is { IsFavorite: false } && evictedOther.Updated.Id == newestFav.Id
            && evictedOther.RemovedIds.SequenceEqual([ordinaryTen[1].Id])
            && afterOtherEvict.Count(r => !r.IsFavorite && !r.IsPinned) == 10
            && afterOtherEvict.Any(r => r.Id == tenthOrdinary.Id),
            "unfavoriting the newest record uses saved retention limit and evicts the oldest ordinary record");
    }

    // Issue 08: corrupted formats JSON on one row does not prevent loading healthy rows or corrupt raw DB data.
    using (var corruptMetaStore = new HistoryStore(Path.Combine(parent, "corrupt-formats")))
    {
        await corruptMetaStore.InitializeAsync();
        for (var i = 0; i < 9; i++) await corruptMetaStore.SaveAsync(Text($"healthy-{i}"), 500);
        var goodFiles = await corruptMetaStore.SaveAsync(ClipboardFormats.FromFiles([new(Path.Combine(parent, "doc.txt"), false)]), 500);
        var imgSample = await corruptMetaStore.SaveAsync(capture, 500);
        using (var db = new NativeSqlite(corruptMetaStore.DatabasePath))
        {
            db.Execute("UPDATE entries SET formats='{broken-json' WHERE id=?", goodFiles.Id);
            db.Execute("UPDATE entries SET formats='[invalid' WHERE id=?", imgSample.Id);
        }
        var indexEntries = await corruptMetaStore.LoadHistoryIndexAsync();
        var allEntries = await corruptMetaStore.LoadAsync();
        var loadedFile = await corruptMetaStore.FindAsync(goodFiles.Id);
        using var verifyRaw = new NativeSqlite(corruptMetaStore.DatabasePath);
        var rawFormats = verifyRaw.Query("SELECT formats FROM entries WHERE id=?", goodFiles.Id)[0][0] as string;
        Check(indexEntries.Count == 11 && allEntries.Count == 11
            && indexEntries.Single(e => e.Metadata.Id == goodFiles.Id).Metadata is { HasCorruptedMetadata: true, Formats: null }
            && indexEntries.Single(e => e.Metadata.Id == imgSample.Id).Metadata is { HasCorruptedMetadata: true, Formats: null }
            && loadedFile is { HasCorruptedMetadata: true, Formats: null }
            && rawFormats == "{broken-json",
            "corrupted formats JSON is isolated per row, preserves the raw row, and loads all healthy history");
    }

    // Issue 09: main history index retains only bounded previews and searches on the read connection without retaining full text.
    using (var memoryStore = new HistoryStore(Path.Combine(parent, "bounded-index-memory")))
    {
        await memoryStore.InitializeAsync();
        const int count = 25;
        string targetId = "";
        for (var i = 0; i < count; i++)
        {
            var suffix = $" TAIL-NEEDLE-{i:D2}";
            var payload = new string('文', ClipboardFormats.MaxTextLength - suffix.Length) + suffix;
            var saved = await memoryStore.SaveAsync(Text(payload), 500);
            if (i == 17) targetId = saved.Id;
        }
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var heapBefore = GC.GetTotalMemory(forceFullCollection: true);
        var lightweight = await memoryStore.LoadHistoryIndexAsync();
        var heapAfter = GC.GetTotalMemory(forceFullCollection: true);
        var heapDelta = heapAfter - heapBefore;
        var searchMatches = await memoryStore.SearchIndexAsync("tail-needle-17");
        using var cancelSearch = new CancellationTokenSource();
        cancelSearch.Cancel();
        var searchCanceled = false;
        try { await memoryStore.SearchIndexAsync("tail-needle", cancelSearch.Token); }
        catch (OperationCanceledException) { searchCanceled = true; }
        var fullOnDemand = await memoryStore.FindAsync(targetId);
        Check(lightweight.Count == count
            && lightweight.All(item => item.Metadata.Text is null && item.Text is { Length: <= 513 } && item.TextLength == ClipboardFormats.MaxTextLength)
            && heapDelta < 10 * 1024 * 1024
            && searchMatches.Count == 1 && searchMatches[targetId].Contains("TAIL-NEEDLE-17", StringComparison.Ordinal)
            && searchCanceled
            && fullOnDemand?.Text?.Length == ClipboardFormats.MaxTextLength && fullOnDemand.Text.EndsWith("TAIL-NEEDLE-17", StringComparison.Ordinal),
            $"main history index keeps bounded memory ({heapDelta / 1024} KiB for 25x2M chars), searches on read connection, and loads full text by ID");

        var loadedPair = await memoryStore.LoadTextsAsync([targetId, lightweight[0].Metadata.Id]);
        Check(await memoryStore.ExistsAsync(targetId)
            && !await memoryStore.ExistsAsync("missing-id")
            && loadedPair.Count == 2
            && loadedPair[targetId]?.EndsWith("TAIL-NEEDLE-17", StringComparison.Ordinal) == true,
            "ExistsAsync and LoadTextsAsync verify record existence and load full texts on demand by ID");
    }

    // Core coverage: ClipboardFormats bounds, FileReference formatting, IsCompletePng header/tail, LoadTextsAsync >200 batching, and bucket surrogate boundary.
    {
        var emptyFilesRejected = false;
        try { ClipboardFormats.FromFiles([]); } catch (InvalidDataException) { emptyFilesRejected = true; }
        var tooManyFilesRejected = false;
        try { ClipboardFormats.FromFiles(Enumerable.Range(0, ClipboardFormats.MaxFiles + 1).Select(i => new FileReference(Path.Combine(parent, $"f{i}.txt"), false)).ToArray()); }
        catch (InvalidDataException) { tooManyFilesRejected = true; }
        var relativeFileRejected = false;
        try { ClipboardFormats.FromFiles([new FileReference("relative.txt", false)]); } catch (InvalidDataException) { relativeFileRejected = true; }
        var oversizedTextRejected = false;
        try { ClipboardFormats.FromText(new string('z', ClipboardFormats.MaxTextLength + 1)); } catch (InvalidDataException) { oversizedTextRejected = true; }
        Check(emptyFilesRejected && tooManyFilesRejected && relativeFileRejected && oversizedTextRejected
            && ClipboardFormats.FromText(null) is null && ClipboardFormats.FromText("") is null
            && ClipboardFormats.FormatFileSize(512).Contains("512")
            && ClipboardFormats.FormatFileSize(2UL << 20).EndsWith("MB", StringComparison.Ordinal)
            && ClipboardFormats.FormatFileSize(3UL << 30).EndsWith("GB", StringComparison.Ordinal)
            && ClipboardFormats.FormatFileSize(4UL << 40).EndsWith("TB", StringComparison.Ordinal)
            && new FileReference(Path.Combine(parent, "README"), false).Describe().Contains(LocalizedStrings.L("File"))
            && new FileReference(Path.Combine(parent, "folder"), true).Describe() == LocalizedStrings.L("Folder"),
            "ClipboardFormats and FileReference validate boundaries and format all file kinds and size units");

        using var batchStore = new HistoryStore(Path.Combine(parent, "batch-and-png"));
        await batchStore.InitializeAsync();
        var ids = new List<string>(215);
        for (var i = 0; i < 215; i++) ids.Add((await batchStore.SaveAsync(Text($"batch-item-{i}"), 500)).Id);
        var loadedBatch = await batchStore.LoadTextsAsync(ids);
        var badHeaderHash = ContentIdentity.ImageHash([9, 8, 7, 255], 1, 1);
        var savedPng = await batchStore.SaveAsync(new CapturedContent(ContentKind.Image, null, badHeaderHash, Width: 1, Height: 1, ImagePng: png, ThumbnailPng: png), 500);
        var corruptHeader = new byte[64];
        Array.Copy(png, corruptHeader, Math.Min(png.Length, corruptHeader.Length));
        corruptHeader[0] = 0;
        File.WriteAllBytes(batchStore.ResolveFile(savedPng.ImagePath!), corruptHeader);
        var reusedBadHeader = await batchStore.TryReuseImageAsync(badHeaderHash, 500);
        var corruptEnd = new byte[Math.Max(64, png.Length)];
        Array.Copy(png, corruptEnd, png.Length);
        corruptEnd[^1] ^= 0xFF;
        File.WriteAllBytes(batchStore.ResolveFile(savedPng.ImagePath!), corruptEnd);
        var reusedBadEnd = await batchStore.TryReuseImageAsync(badHeaderHash, 500);
        var surrogateKey = HistoryOrdering.GetContentSortBucketKey(new string('k', HistoryOrdering.ContentSortBucketPrefixLength - 1) + "😀tail");
        Check(loadedBatch.Count == 215 && loadedBatch[ids[210]] == "batch-item-210"
            && reusedBadHeader is null && reusedBadEnd is null
            && HistoryOrdering.GetContentSortBucketKey("short") is null
            && surrogateKey is { Length: HistoryOrdering.ContentSortBucketPrefixLength - 1 },
            "LoadTextsAsync spans multiple 200-ID batches, IsCompletePng rejects bad PNG header/IEND, and sort bucket keys respect surrogate pairs");
    }

    // Favorite content sort tie-breaking resolves shared >512-char prefixes without retaining full text.
    using (var tieSortStore = new HistoryStore(Path.Combine(parent, "favorite-content-ties")))
    {
        await tieSortStore.InitializeAsync();
        var shared = new string('p', 550);
        var recA = await tieSortStore.SaveAsync(Text(shared + "A"), 500);
        var recZ = await tieSortStore.SaveAsync(Text(shared + "Z"), 500);
        var recLowerA = await tieSortStore.SaveAsync(Text(shared + "a"), 500);
        await tieSortStore.SetFavoriteAsync(recA.Id, true, 500);
        await tieSortStore.SetFavoriteAsync(recZ.Id, true, 500);
        await tieSortStore.SetFavoriteAsync(recLowerA.Id, true, 500);
        var previews = await tieSortStore.LoadHistoryIndexAsync();
        var texts = await tieSortStore.LoadTextsAsync(previews.Select(p => p.Metadata.Id).ToList());
        var ranks = HistoryOrdering.BuildContentSortRanks([
            previews.Select(p => (p.Metadata.Id, texts[p.Metadata.Id]!)).ToList()
        ]);
        var ordered = previews.OrderBy(p => p, Comparer<HistoryPreview>.Create((left, right) =>
            HistoryOrdering.Compare(left.Metadata, left.Text?[..^1], ranks[left.Metadata.Id],
                right.Metadata, right.Text?[..^1], ranks[right.Metadata.Id], HistorySortMode.Content))).ToList();
        var fullOrdered = HistoryOrdering.ApplyToFavorites(await tieSortStore.LoadAsync(), HistorySortMode.Content).ToList();
        Check(ordered.Select(p => p.Metadata.Id).SequenceEqual(fullOrdered.Select(r => r.Id))
            && ordered[0].Metadata.Id == recLowerA.Id
            && ordered[1].Metadata.Id == recA.Id
            && ordered[2].Metadata.Id == recZ.Id,
            "favorite content sort ranks resolve >512-char shared prefixes and preserve case-insensitive copy-time ties");
    }

    await StorageChecks.RunAsync(parent, Check);
    Console.WriteLine($"{passed} checks passed.");
}
finally
{
    // Only this generated test directory is removed; application history is never touched.
    if (Path.GetFullPath(parent).StartsWith(testRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) Directory.Delete(parent, true);
}
