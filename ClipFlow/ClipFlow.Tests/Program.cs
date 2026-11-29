using ClipFlow.Core;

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
var parent = Path.Combine(testRoot, Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(parent);
var passed = 0;
void Check(bool value, string name) { if (!value) throw new Exception("FAIL: " + name); Console.WriteLine("PASS: " + name); passed++; }
CapturedContent Text(string value) => new(ContentKind.Text, value, ContentIdentity.TextHash(value));
try
{
    var store = new HistoryStore(Path.Combine(parent, "fresh 数据目录"));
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
    var longRestart = new HistoryStore(store.RootPath);
    await longRestart.InitializeAsync();
    Check((await longRestart.LoadAsync()).Single(r => r.Id == longRecord.Id).Text == longText, "two-million-character text survives database restart without truncation");
    var pages = new TextPages(longText);
    Check(pages.Count > 1 && string.Concat(Enumerable.Range(0, pages.Count).Select(pages.GetPage)) == longText, "long-text pages preserve every character and final content");
    var boundaries = new TextPages("abc😀\r\nxyz", 4);
    Check(string.Concat(Enumerable.Range(0, boundaries.Count).Select(boundaries.GetPage)) == "abc😀\r\nxyz"
        && Enumerable.Range(0, boundaries.Count).All(i => !char.IsLowSurrogate(boundaries.GetPage(i)[0]) && !char.IsHighSurrogate(boundaries.GetPage(i)[^1])), "page boundaries preserve surrogate pairs and CRLF");
    Check(TextPages.Preview(longText).Length <= 513 && new TextPages("").GetPage(0) == "", "list preview is bounded and empty details remain valid");

    var formatStore = new HistoryStore(Path.Combine(parent, "mixed formats"));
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
    var reopenedFormats = new HistoryStore(formatStore.RootPath);
    await reopenedFormats.InitializeAsync();
    Check((await reopenedFormats.FindAsync(files.Id))?.Formats?.Files?.SequenceEqual(references) == true
        && references[0].Describe() == "PDF · 1.5 KB"
        && (await reopenedFormats.LoadPageAsync("计划.pdf", true)).Items.Single().Metadata is { Kind: ContentKind.Files, Formats: null },
        "file types, paths and sizes survive restart, and search doesn't load the file payload in the quick panel");
    var linkRow = (await reopenedFormats.LoadHistoryIndexAsync()).Single(row => row.Id == link.Id);
    var prose = await reopenedFormats.SaveAsync(Text(url + new string('a', 2048) + " and a note"), 500);
    var quickRows = (await reopenedFormats.LoadPageAsync("", false)).Items;
    Check(HistoryPreview.FromRecord(linkRow).WebLink?.OriginalString == url
        && quickRows.Single(row => row.Metadata.Id == link.Id).WebLink?.OriginalString == url
        && quickRows.Single(row => row.Metadata.Id == prose.Id).WebLink is null,
        "both history paths recognize saved links and ignore truncated text that resembles a URL");
    Check((await reopenedFormats.LoadSettingsAsync()).Layout == HistoryLayout.Grid, "view mode survives restart");
    await reopenedFormats.DeleteAsync(files.Id);
    Check(await reopenedFormats.FindAsync(files.Id) is null, "removing a file-reference record removes it from history");

    var pickerStore = new HistoryStore(Path.Combine(parent, "quick-history"));
    await pickerStore.InitializeAsync();
    var olderMatch = await pickerStore.SaveAsync(Text(longText + " PREVIEW-KEY K"), 500);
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
        && allPreviews.Single(row => row.Metadata.Id == embeddedNul.Id).Text == TextPages.Preview(embeddedNul.Text!)
        && allPreviews.Last().Text == TextPages.Preview(olderMatch.Text!),
        "preview pages bound text and preserve Unicode and embedded NUL");
    var matchPage = await pickerStore.LoadPageAsync("preview-key", false);
    Check(matchPage.Items.Single() is { } found && found.Metadata.Id == olderMatch.Id
        && found.Text!.Contains("PREVIEW-KEY K") && (await pickerStore.FindAsync(found.Metadata.Id))?.Text == olderMatch.Text,
        "full-text search reaches beyond the first page and opens the original text by ID");
    var searchPage = await pickerStore.LoadPageAsync("SEARCH WORD", false);
    var nextMatches = await pickerStore.LoadPageAsync("SEARCH WORD", false, searchPage.Next);
    Check(searchPage.Items.Count == 40 && nextMatches.Items.Count == 40
        && !searchPage.Items.Select(row => row.Metadata.Id).Intersect(nextMatches.Items.Select(row => row.Metadata.Id)).Any()
        && (await pickerStore.LoadPageAsync("", true)).Items.Single().Metadata.Id == olderMatch.Id,
        "search and favorites page over the full history");
    using (var cancelPage = new CancellationTokenSource())
    {
        cancelPage.Cancel();
        var canceledPage = false;
        try { await pickerStore.LoadPageAsync("search", false, cancellationToken: cancelPage.Token); }
        catch (OperationCanceledException) { canceledPage = true; }
        Check(canceledPage, "obsolete page reads can be canceled");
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
    var restarted = new HistoryStore(store.RootPath);
    await restarted.InitializeAsync();
    Check((await restarted.LoadAsync()).Any(r => r.Id == first.Id && r.IsFavorite), "restart persistence");
    Check(await restarted.LoadSettingsAsync() == new AppSettings(ThemeMode.Dark, false, 20), "settings persistence");
    await store.SaveLanguageAsync(AppLanguage.TraditionalChinese);
    var languageReader = new HistoryStore(store.RootPath);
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
    catch (InvalidDataException) { externalRejected = true; }
    Check(externalRejected && !(await store.LoadAsync()).Any(r => r.Kind == ContentKind.Image), "image source paths cannot be persisted without an owned copy");
    var image = await store.SaveAsync(new CapturedContent(ContentKind.Image, null, hash, Width: 1, Height: 1, ImagePng: [1, 2, 3], ThumbnailPng: [4, 5]), 500);
    Check(File.Exists(store.ResolveFile(image.ImagePath!)) && File.Exists(store.ResolveFile(image.ThumbnailPath!)), "image and thumbnail saved outside SQLite");
    await store.SaveAsync(new CapturedContent(ContentKind.Image, null, hash, Width: 1, Height: 1, ImagePng: [1, 2, 3], ThumbnailPng: [4, 5]), 500);
    Check((await store.LoadAsync()).Count(r => r.Kind == ContentKind.Image) == 1, "image deduplication");
    await store.DeleteAsync(image.Id);
    Check(!Directory.EnumerateFiles(store.ImagesPath).Any(), "image delete removes original and thumbnail");

    var imageStore = new HistoryStore(Path.Combine(parent, "image-reuse-and-cleanup"));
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
        Check((await imageStore.LoadHistoryIndexAsync()).Single().Formats?.Image ==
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

    var changes = new HistoryStore(Path.Combine(parent, "incremental-history"));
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
    Check(lowerLimit.RemovedIds.Count == 2 && (await changes.LoadAsync()).Count == 10,
        "lowering the retention limit prunes and returns just the evicted records");

    for (var i = 0; i < 25; i++) await store.SaveAsync(Text("prune " + i), 10);
    Check((await store.LoadAsync()).Count == 10, "retention cap");
    await store.ClearAsync(false);
    Check((await store.LoadAsync()).Count == 0 && (await store.LoadSettingsAsync()) is { Theme: ThemeMode.Dark, Language: AppLanguage.English }, "clear history preserves settings");
    await store.ClearAsync(true);
    Check(await store.LoadSettingsAsync() == new AppSettings() && await languageReader.ReadLanguageAsync() == AppLanguage.System, "clear all resets settings including language");
    var migration = new HistoryStore(Path.Combine(parent, "migration"));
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
    await migration.InitializeAsync();
    var migrated = await migration.LoadAsync();
    Check(migrated.Count == 2 && migrated[0].Id == "new" && migrated[0].IsFavorite && migrated[0].Text == "legacy", "v1 migration preserves newest content and merges favorite");
    Check(migrated.Single(r => r.Id == "url") is { Kind: ContentKind.Text, IsFavorite: true },
        "schema upgrade leaves saved URLs as text and preserves favorites");
    Check((await migration.LoadSettingsAsync()).Theme == ThemeMode.Dark, "migration preserves settings");
    using (var db = new NativeSqlite(migration.DatabasePath)) Check(db.Scalar("PRAGMA user_version") == HistoryStore.SchemaVersion, "schema version");
    var v2 = new HistoryStore(Path.Combine(parent, "v2 migration"));
    Directory.CreateDirectory(v2.ImagesPath);
    File.WriteAllBytes(Path.Combine(v2.ImagesPath, "old.png"), [1, 2, 3]);
    File.WriteAllBytes(Path.Combine(v2.ImagesPath, "old.thumb.png"), [4, 5]);
    using (var db = new NativeSqlite(v2.DatabasePath))
    {
        db.Execute("CREATE TABLE entries(id TEXT PRIMARY KEY,kind INTEGER NOT NULL,text TEXT,hash TEXT NOT NULL,image_path TEXT,width INTEGER NOT NULL,height INTEGER NOT NULL,created_at INTEGER NOT NULL,copied_at INTEGER NOT NULL,favorite INTEGER NOT NULL,thumbnail_path TEXT)");
        db.Execute("CREATE TABLE settings(key TEXT PRIMARY KEY,value TEXT NOT NULL)");
        db.Execute("CREATE UNIQUE INDEX idx_content ON entries(kind,hash)");
        db.Execute("INSERT INTO entries VALUES('text',0,'旧版收藏','text',NULL,0,0,1,2,1,NULL)");
        db.Execute("INSERT INTO entries VALUES('image',1,NULL,'image','images/old.png',2,3,1,3,1,'images/old.thumb.png')");
        db.Execute("INSERT INTO settings VALUES('theme','Dark')");
        db.Execute("PRAGMA user_version=2");
    }
    await v2.InitializeAsync();
    Check((await v2.LoadAsync()) is var oldRows && oldRows.Count == 2 && oldRows.All(r => r.IsFavorite && !r.IsPinned)
        && oldRows.Single(r => r.Id == "text").Text == "旧版收藏" && File.Exists(Path.Combine(v2.ImagesPath, "old.png"))
        && File.Exists(Path.Combine(v2.ImagesPath, "old.thumb.png")), "v2 to v3 preserves favorites, text and owned image files");
    Check((await v2.LoadSettingsAsync()) is { Theme: ThemeMode.Dark, Backdrop: BackdropLevel.Strong, FavoriteSort: FavoriteSortMode.RecentCopy }, "old settings receive compatible backdrop and sort defaults");
    var favoriteStore = new HistoryStore(Path.Combine(parent, "favorites"));
    await favoriteStore.InitializeAsync();
    var alpha = await favoriteStore.SaveAsync(Text("Alpha"), 500);
    var beta = await favoriteStore.SaveAsync(Text("Beta"), 500);
    var other = await favoriteStore.SaveAsync(Text("not favorite"), 500);
    await favoriteStore.SetFavoriteAsync(alpha.Id, true); await favoriteStore.SetFavoriteAsync(beta.Id, true);
    await favoriteStore.SetPinnedAsync(alpha.Id, true); await favoriteStore.SetPinnedAsync(other.Id, true);
    var favorites = await favoriteStore.LoadAsync();
    Check(FavoriteOrdering.Apply(favorites, FavoriteSortMode.RecentCopy).First().Id == alpha.Id
        && favorites.First().Id == other.Id && !favorites.Single(r => r.Id == other.Id).IsPinned, "pinning affects favorites only and cannot pin non-favorites");
    await favoriteStore.SaveAsync(Text("Alpha"), 500);
    Check((await favoriteStore.LoadAsync()).Single(r => r.Id == alpha.Id).IsPinned, "duplicate copy preserves favorite pin");
    await favoriteStore.SetPinnedAsync(alpha.Id, false);
    favorites = await favoriteStore.LoadAsync();
    Check(FavoriteOrdering.Apply(favorites, FavoriteSortMode.RecentCopy).First().Id == alpha.Id
        && FavoriteOrdering.Apply(favorites, FavoriteSortMode.OldestCopy).First().Id == beta.Id
        && FavoriteOrdering.Apply(favorites, FavoriteSortMode.Content).First().Id == alpha.Id, "favorite time and content ordering use actual content and copy times");
    await favoriteStore.SetPinnedAsync(beta.Id, true);
    await favoriteStore.SaveSettingsAsync(new AppSettings(Backdrop: BackdropLevel.Solid, FavoriteSort: FavoriteSortMode.Content));
    var featureRestart = new HistoryStore(favoriteStore.RootPath); await featureRestart.InitializeAsync();
    Check((await featureRestart.LoadAsync()).Single(r => r.Id == beta.Id).IsPinned
        && (await featureRestart.LoadSettingsAsync()) is { Backdrop: BackdropLevel.Solid, FavoriteSort: FavoriteSortMode.Content }, "pin, backdrop and favorite sort survive restart");
    await favoriteStore.SetFavoriteAsync(beta.Id, false);
    await favoriteStore.SetFavoriteAsync(beta.Id, true);
    Check(!(await favoriteStore.LoadAsync()).Single(r => r.Id == beta.Id).IsPinned, "removing a favorite clears its pin before re-favoriting");
    using (var db = new NativeSqlite(favoriteStore.DatabasePath))
    { db.Execute("UPDATE settings SET value='999' WHERE key IN ('backdrop','favorite_sort')"); }
    Check((await favoriteStore.LoadSettingsAsync()) is { Backdrop: BackdropLevel.Strong, FavoriteSort: FavoriteSortMode.RecentCopy }, "invalid appearance and sort settings fall back safely");
    using (var db = new NativeSqlite(migration.DatabasePath)) db.Execute("PRAGMA user_version=99");
    var rejected = false;
    try { await new HistoryStore(migration.RootPath).InitializeAsync(); } catch (InvalidDataException) { rejected = true; }
    using (var db = new NativeSqlite(migration.DatabasePath)) Check(rejected && db.Scalar("SELECT COUNT(*) FROM entries") == migrated.Count, "future schema rejected without data loss");
    var broken = new HistoryStore(Path.Combine(parent, "broken"));
    Directory.CreateDirectory(broken.RootPath);
    var damaged = new byte[] { 0, 1, 2, 3, 4 };
    await File.WriteAllBytesAsync(broken.DatabasePath, damaged);
    var failed = false;
    try { await broken.InitializeAsync(); } catch (IOException) { failed = true; }
    Check(failed && File.ReadAllBytes(broken.DatabasePath).SequenceEqual(damaged), "initialization failure retains corrupt database");
    await broken.ResetBrokenDataAsync();
    Check((await broken.LoadAsync()).Count == 0 && await broken.LoadSettingsAsync() == new AppSettings(), "explicit clear-all can recover failed initialization");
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
    try { await RetryPolicy.RunAsync<int>(() => { attempts++; throw new IOException(); }, _ => true); } catch (IOException) { }
    Check(attempts == 4, "persistent failure has bounded retries");
    attempts = 0;
    try { await RetryPolicy.RunAsync<int>(() => { attempts++; throw new InvalidDataException(); }, _ => false); } catch (InvalidDataException) { }
    Check(attempts == 1, "unsupported format is not retried");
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

    Console.WriteLine($"{passed} checks passed.");
}
finally
{
    // Only this generated test directory is removed; application history is never touched.
    if (Path.GetFullPath(parent).StartsWith(testRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) Directory.Delete(parent, true);
}
