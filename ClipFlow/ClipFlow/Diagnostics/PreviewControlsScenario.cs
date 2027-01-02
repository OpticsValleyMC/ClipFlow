using ClipFlow.Core;
using ClipFlow.Views;
using ClipFlow.ViewModels;
using ClipFlow.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using static ClipFlow.Core.LocalizedStrings;

namespace ClipFlow.Diagnostics;

// Builds and measures the real WinUI controls without opening or activating a window.
internal static class PreviewControlsScenario
{
    internal static async Task RunAsync(string root)
    {
        Directory.CreateDirectory(root);
        var report = new List<string>();
        var progress = Path.Combine(root, "preview-controls-progress.txt");
        try
        {
            File.WriteAllText(progress, "Clipboard and Windows services");
            await CheckHistoryBurstAsync(root, report);
            await ServiceScenario.RunAsync(root, report);
            File.WriteAllText(progress, "Link preview");
            var address = new Uri("https://example.test/article?q=word#heading");
            var linkDialog = MainWindow.CreateLinkPreview(address, 1100, 760);
            if (linkDialog.Content is not ScrollViewer { Width: <= 440, MaxHeight: <= 160, Content: TextBlock addressText }
                || addressText.Text != address.OriginalString || !addressText.IsTextSelectionEnabled
                || linkDialog.PrimaryButtonText != L("OpenInBrowser") || linkDialog.SecondaryButtonText != L("Copy")
                || linkDialog.DefaultButton != ContentDialogButton.Close)
                throw new InvalidOperationException("Web links need a compact preview and a separate browser action.");
            report.Add("PASS: web link preview shows the full address and only opens on an explicit browser action");
            File.WriteAllText(progress, "Dialog resources");
            var imageDialog = new ContentDialog();
            MainWindow.StyleImagePreviewDialog(imageDialog, 900);
            if (imageDialog.Resources["ContentDialogSeparatorThickness"] is not Thickness { Bottom: 0 }
                || imageDialog.Resources["ContentDialogTopOverlay"] is not SolidColorBrush { Color.A: 0 })
                throw new InvalidOperationException("Image-only dialog still has a command-area separator or overlay.");
            report.Add("PASS: image-only dialog disables the extra footer separator and overlay");
            File.WriteAllText(progress, "Preview control construction");
            using var model = new MainViewModel(DispatcherQueue.GetForCurrentThread(), root);
            var now = DateTimeOffset.UtcNow;
            var item = new RecordViewModel(new ClipboardRecord("sample", ContentKind.Image, null, "",
                null, null, 320, 180, now, now, false), model);
            var viewer = new ImageDetailView("", item, () => Task.CompletedTask, () => Task.CompletedTask);
            var heading = (Grid)viewer.FindName("PreviewHeading");
            var title = (TextBlock)viewer.FindName("PreviewTitle");
            var pixels = (TextBlock)viewer.FindName("PixelLabel");
            var close = (Button)viewer.FindName("ClosePreviewButton");
            if (Grid.GetRow(close) != Grid.GetRow(title) || Grid.GetColumn(close) != 1
                || heading.RowDefinitions[0].Height.Value != close.Height
                || close.VerticalAlignment != VerticalAlignment.Center
                || pixels.Visibility != Visibility.Visible || pixels.Text != L("ImagePixelSize", 320, 180))
                throw new InvalidOperationException("The close control or pixel metadata row is misaligned.");
            var zeroDimItem = new RecordViewModel(new ClipboardRecord("zero", ContentKind.Image, null, "",
                null, null, 0, 0, now, now, false), model);
            var zeroDimViewer = new ImageDetailView("", zeroDimItem, () => Task.CompletedTask, () => Task.CompletedTask);
            if (((TextBlock)zeroDimViewer.FindName("PixelLabel")).Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Empty PixelLabel remained visible and indented ImageSizeLabel.");
            var historyView = new HistoryView();
            var historyList = (ListView)historyView.FindName("HistoryList");
            var historyGrid = (GridView)historyView.FindName("HistoryGrid");
            if (historyList.Margin.Right >= 0 || historyList.Padding.Right != -historyList.Margin.Right
                || historyGrid.Margin.Right >= 0 || historyGrid.Padding.Right != -historyGrid.Margin.Right)
                throw new InvalidOperationException("History views do not reserve a right scrollbar gutter outside cards.");
            report.Add("PASS: image viewer aligns header metadata and history views reserve a right scrollbar gutter");
            if (RecordingIcon.Create(true) is not PathIcon { Data: not null } ||
                RecordingIcon.Create(false) is not FontIcon { Glyph: "\uE768" })
                throw new InvalidOperationException("The tray recording icon lost its pause or resume shape.");
            foreach (var recording in new[] { true, false })
            {
                var icon = RecordingIcon.CreateForHeader(recording);
                icon.Measure(new Windows.Foundation.Size(32, 32));
                var bounds = icon.Data.Bounds;
                if (icon.DesiredSize.Width != 16 || icon.DesiredSize.Height != 16 ||
                    bounds.Width is < 8 or > 12 || bounds.Height is < 11 or > 14 ||
                    Math.Abs(bounds.X + bounds.Width / 2 - 8) > 0.05 || Math.Abs(bounds.Y + bounds.Height / 2 - 8) > 0.05)
                    throw new InvalidOperationException($"Header icon is not compact and centered: {bounds}.");
            }
            report.Add("PASS: pause and resume have compact, centered glyphs in the same 16-DIP icon box");
            var trayIcon = (DataTemplate)Application.Current.Resources["OpenClipFlowTrayIconTemplate"];
            if (trayIcon.LoadContent() is not PathIcon { Width: 16, Height: 16, Data: not null } firstIcon
                || trayIcon.LoadContent() is not PathIcon secondIcon || ReferenceEquals(firstIcon, secondIcon))
                throw new InvalidOperationException("The tray icon template must create a new 16-DIP icon for each menu.");
            report.Add("PASS: the compiled tray template creates an independent icon for each menu");

            File.WriteAllText(progress, "History actions");
            await model.Store.InitializeAsync();
            var older = await model.Store.SaveAsync(ClipboardFormats.FromText(address.OriginalString)!, 500);
            var newer = await model.Store.SaveAsync(ClipboardFormats.FromText("newer text")!, 500);
            await model.InitializeAsync();
            model.TypeFilter = 4;
            if (model.Records.Single().Id != older.Id || model.Records.Single().WebLink is null)
                throw new InvalidOperationException("The web link filter did not find the URL in history.");
            model.TypeFilter = 1;
            if (model.Records.Single().Id != newer.Id)
                throw new InvalidOperationException("A web link appeared in the text filter.");
            model.TypeFilter = 0;

            var filterApplied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resetCount = 0;
            model.Records.CollectionChanged += (_, args) =>
            {
                if (args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset) resetCount++;
            };
            model.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(MainViewModel.AppliedSearch)) filterApplied.TrySetResult();
            };
            model.Search = "example.test";
            model.Search = "NEWER";
            if (model.Records.Count != 2) throw new InvalidOperationException("Typing refreshed history before the debounce completed.");
            await filterApplied.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (model.AppliedSearch != "NEWER" || model.Records.Single().Id != newer.Id || resetCount != 1)
                throw new InvalidOperationException("Only the latest query should replace the visible records once.");
            model.Search = "";
            if (model.Records.Count != 2 || model.Records.Any(record => record.SearchQuery.Length > 0))
                throw new InvalidOperationException("Clearing the query did not restore unfiltered history and previews.");
            report.Add("PASS: main search debounces typing, publishes only the latest result and resets the collection once");

            var row = model.Records.Single(record => record.Id == older.Id);
            await model.CopyForTestAsync(row, copied: false);
            if (row.IsCopied || model.Records[0].Id != newer.Id)
                throw new InvalidOperationException("A failed copy showed success or moved the record.");
            var feedbackEnded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            row.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(RecordViewModel.IsCopied) && !row.IsCopied)
                    feedbackEnded.TrySetResult(model.Records[0].Id == newer.Id && row.Record.CopiedAt == older.CopiedAt);
            };
            var reordered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            model.HistoryChanged += change =>
            {
                if (change.Updated?.Id == older.Id)
                    reordered.TrySetResult(feedbackEnded.Task.IsCompletedSuccessfully && !row.IsCopied && model.Records[0] == row);
            };
            await model.CopyForTestAsync(row, copied: true);
            if (!row.IsCopied || model.Records[0].Id != newer.Id ||
                !await feedbackEnded.Task.WaitAsync(TimeSpan.FromSeconds(5)) ||
                !await reordered.Task.WaitAsync(TimeSpan.FromSeconds(5)))
                throw new InvalidOperationException("A successful copy moved before its feedback finished or never moved.");
            report.Add("PASS: copy feedback finishes in place before history reorders, and failed copies stay in place");

            model.SetShortcutConflict(true);
            if (model.ShortcutStatus.Length == 0 || model.ShortcutStatusVisibility != Visibility.Visible)
                throw new InvalidOperationException("The conflict warning was not shown.");
            model.RegisterShortcut = (_, key) => key == 0x79;
            await model.ChangeShortcutAsync(7, 0x79);
            if (model.ShortcutStatus.Length != 0 || model.ShortcutStatusVisibility != Visibility.Collapsed)
                throw new InvalidOperationException("A resolved shortcut conflict remained visible.");
            report.Add("PASS: changing to an available shortcut clears and collapses the conflict warning");

            File.WriteAllText(progress, "Settings writes");
            await CheckSettingsAsync(model, report);
            File.WriteAllText(progress, "Review regression checks");
            await CheckReviewRegressionsAsync(root, report);
            File.WriteAllText(progress, "Startup failure recovery");
            var fail = true;
            var startup = new StartupService(() => fail
                ? Task.FromException<IStartupRegistration?>(new FormatException("fixture startup failure"))
                : Task.FromResult<IStartupRegistration?>(null));
            var failedStartup = await startup.RefreshAsync();
            fail = false;
            var nextStartup = await startup.RefreshAsync();
            var log = await File.ReadAllTextAsync(Path.Combine(root, LifecycleLog.FileName));
            if (failedStartup.DescriptionKey != "StartupReadFailed" || nextStartup.DescriptionKey != "StartupUnavailable"
                || !log.Contains("Read Windows startup registration", StringComparison.Ordinal)
                || !log.Contains("System.FormatException", StringComparison.Ordinal) || log.Contains("fixture startup failure", StringComparison.Ordinal))
                throw new InvalidOperationException("Unexpected startup failures must be logged and allow another status refresh.");
            report.Add("PASS: unexpected startup registration errors are logged without exception messages and refresh can recover");
            File.WriteAllText(progress, "Lifecycle log concurrency and rotation");
            await CheckLifecycleLogAsync(root, report);
            report.Add("SUCCESS");
            File.Delete(progress);
        }
        catch (Exception ex) { report.Add("FAIL: " + ex); }
        File.WriteAllLines(Path.Combine(root, "preview-controls-results.txt"), report);
    }

    private static async Task CheckHistoryBurstAsync(string root, List<string> report)
    {
        var dispatcher = DispatcherQueue.GetForCurrentThread();
        using (var vm = new MainViewModel(dispatcher, Path.Combine(root, "history-burst")))
        {
            await vm.Store.InitializeAsync();
            await vm.Store.SaveSettingsAsync(new AppSettings(HistoryLimit: 10000));
            await Task.Run(() =>
            {
                using var db = new NativeSqlite(vm.Store.DatabasePath);
                db.Execute("""
                    WITH RECURSIVE seq(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM seq WHERE i<10000)
                    INSERT INTO entries(id,kind,text,hash,created_at,copied_at)
                    SELECT printf('%032x',i),0,'burst '||i,printf('%064x',i),i,i FROM seq
                    """);
            });
            await vm.InitializeAsync();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            await vm.Store.LoadHistoryIndexAsync();
            var read = watch.Elapsed.TotalMilliseconds;
            watch.Restart();
            await vm.InitializeAsync();
            var reload = watch.Elapsed.TotalMilliseconds;
            var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(vm.AppliedSearch) && vm.AppliedSearch == "burst") published.TrySetResult();
            };
            vm.Search = "discard";
            vm.Search = "burst";
            vm.TypeFilter = (int)HistoryFilterKind.Text; // Start the new search without waiting for debounce.
            watch.Restart();
            for (var i = 0; i < 20; i++)
                await vm.SaveCaptureForTestAsync(new ClipboardCapture(ClipboardFormats.FromText($"burst new {i}")!));
            await published.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var burst = watch.Elapsed.TotalMilliseconds;
            if (vm.Records.Count != 10000 || vm.Records[0].Preview != "burst new 19" || vm.Records.Any(r => r.Record.Text != null))
                throw new InvalidOperationException("A search racing with retention lost updates or retained full records.");
            var dispatched = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
            watch.Restart();
            dispatcher.TryEnqueue(() => dispatched.SetResult(watch.Elapsed.TotalMilliseconds));
            vm.Navigate("recent");
            var dispatch = await dispatched.Task.WaitAsync(TimeSpan.FromSeconds(5));
            report.Add($"PASS: 10k history read={read:F2}ms reload={reload:F2}ms search+20 publishes={burst:F2}ms navigation dispatch={dispatch:F2}ms");

            // In-flight and active search mutations: deterministically freeze SQLite read snapshot mid-scan before committing all 4 mutations.
            var deleteDuringSearch = vm.Records.Single(r => r.Preview == "burst new 5");
            var dupTargetId = vm.Records.Single(r => r.Preview == "burst new 0").Id;
            var searchDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var searchSnapshotActive = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseSearch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var blocked = 0;
            void OnBurstSearchApplied(object? _, System.ComponentModel.PropertyChangedEventArgs e)
            {
                if (e.PropertyName == nameof(vm.AppliedSearch) && vm.AppliedSearch == "burst") searchDone.TrySetResult();
            }
            vm.PropertyChanged += OnBurstSearchApplied;
            vm.Store.SearchRowVisitedForTest = () =>
            {
                if (Interlocked.Exchange(ref blocked, 1) == 0)
                {
                    searchSnapshotActive.TrySetResult();
                    if (!releaseSearch.Task.Wait(TimeSpan.FromSeconds(10)))
                        throw new TimeoutException("Timed out waiting to release in-flight search snapshot.");
                }
            };
            try
            {
                vm.Search = "burst";
                vm.TypeFilter = (int)HistoryFilterKind.Text; // Start immediately without debounce.
                await searchSnapshotActive.Task.WaitAsync(TimeSpan.FromSeconds(5));
                if (vm.AppliedSearch == "burst")
                    throw new InvalidOperationException("In-flight search published before the read snapshot barrier was released.");
                await vm.SaveCaptureForTestAsync(new ClipboardCapture(ClipboardFormats.FromText("unrelated-no-match")!));
                await vm.SaveCaptureForTestAsync(new ClipboardCapture(ClipboardFormats.FromText(new string('x', 600) + "burst-tail")!));
                await vm.SaveCaptureForTestAsync(new ClipboardCapture(ClipboardFormats.FromText("burst new 0")!));
                await vm.DeleteAsync(deleteDuringSearch);
                releaseSearch.TrySetResult();
                await searchDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                releaseSearch.TrySetResult();
                vm.Store.SearchRowVisitedForTest = null;
                vm.PropertyChanged -= OnBurstSearchApplied;
            }

            var tailMatch = vm.Records.SingleOrDefault(r => r.Preview.Contains("burst-tail", StringComparison.Ordinal));
            if (vm.Records.Any(r => r.Preview == "unrelated-no-match") ||
                (await vm.Store.LoadPageAsync("unrelated-no-match", false)).Items.Count != 1 ||
                vm.Records[0].Id != dupTargetId || vm.Records[0].Preview != "burst new 0" ||
                tailMatch is null || vm.Records[1].Id != tailMatch.Id || tailMatch.Record.Text is not null ||
                vm.SearchPreview(tailMatch.Id)?.Contains("burst-tail", StringComparison.Ordinal) != true ||
                vm.SearchPreview(deleteDuringSearch.Id) is not null ||
                vm.Records.Select(r => r.Id).Distinct(StringComparer.Ordinal).Count() != vm.Records.Count ||
                vm.Records.Any(r => r.Id == deleteDuringSearch.Id))
                throw new InvalidOperationException("In-flight search mishandled non-matching capture, duplicate bump, tail match or delete.");

            // Also verify the same four mutations while the search is already active.
            var activeDupId = vm.Records.Single(r => r.Preview == "burst new 1").Id;
            await vm.SaveCaptureForTestAsync(new ClipboardCapture(ClipboardFormats.FromText("unrelated-active-no-match")!));
            await vm.SaveCaptureForTestAsync(new ClipboardCapture(ClipboardFormats.FromText(new string('y', 600) + "burst-active-tail")!));
            var activeTail = vm.Records[0];
            if (vm.Records.Any(r => r.Preview == "unrelated-active-no-match") ||
                !activeTail.Preview.Contains("burst-active-tail", StringComparison.Ordinal) || activeTail.Record.Text is not null)
                throw new InvalidOperationException("Active search mishandled non-matching or tail-only capture.");
            await vm.SaveCaptureForTestAsync(new ClipboardCapture(ClipboardFormats.FromText("burst new 1")!));
            if (vm.Records[0].Id != activeDupId ||
                vm.Records.Select(r => r.Id).Distinct(StringComparer.Ordinal).Count() != vm.Records.Count)
                throw new InvalidOperationException("Active search mishandled duplicate capture bump.");
            await vm.DeleteAsync(vm.Records[0]);
            if (vm.Records.Any(r => r.Id == activeDupId))
                throw new InvalidOperationException("Active search did not remove a manually deleted record.");
            vm.Navigate("recent");
            report.Add("PASS: in-flight and active search handle non-matches, duplicate bumps, >512-char tail matches and manual deletes");

            var recentIds = vm.Records.Select(r => r.Id).Reverse().ToArray();
            await vm.UpdateSettingsAsync(settings => settings with { RecentSort = HistorySortMode.OldestCopy });
            if (!vm.Records.Select(r => r.Id).SequenceEqual(recentIds))
                throw new InvalidOperationException("Oldest first must reverse the full recent order.");
            var prefix = new string('a', 1024);
            foreach (var suffix in new[] { "Z", "A" })
                await vm.SaveCaptureForTestAsync(new ClipboardCapture(ClipboardFormats.FromText(prefix + suffix)!));
            var expectedFirst = vm.Records[^1].Id;
            await vm.UpdateSettingsAsync(settings => settings with { RecentSort = HistorySortMode.Content });
            if (vm.Records[0].Id != expectedFirst || vm.Records[0].Record.Text is not null)
                throw new InvalidOperationException("Content sort did not resolve the tied prefix off the visible rows.");

            // H1/H2 deterministic regression: pause background content-sort mid-flight, force stale retry via concurrent capture & deferred copy.
            await vm.UpdateSettingsAsync(settings => settings with { RecentSort = HistorySortMode.RecentCopy });
            var collidePrefix = new string('b', 1024);
            await vm.SaveCaptureForTestAsync(new ClipboardCapture(ClipboardFormats.FromText(collidePrefix + "A")!));
            var collideIdA = vm.Records[0].Id;
            await vm.SaveCaptureForTestAsync(new ClipboardCapture(ClipboardFormats.FromText(collidePrefix + "Z")!));
            var collideIdZ = vm.Records[0].Id;
            await vm.UpdateSettingsAsync(settings => settings with { RecentSort = HistorySortMode.Content });

            int IndexOfId(string id)
            {
                for (var j = 0; j < vm.Records.Count; j++)
                    if (vm.Records[j].Id == id) return j;
                return -1;
            }

            var backgroundSortPass = 0;
            var backgroundSortInFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseBackgroundSort = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var staleBeforeCapture = vm.HistoryStateForTest.StaleSortRetryCountForTest;
            vm.HistoryStateForTest.BeforeSortRankCommitForTest = async () =>
            {
                if (Interlocked.Increment(ref backgroundSortPass) == 1)
                {
                    backgroundSortInFlight.TrySetResult();
                    await releaseBackgroundSort.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }
            };
            int posA = -1, posZ = -1;
            try
            {
                vm.HistoryStateForTest.ClearContentSortRanksForTest();
                vm.TypeFilter = (int)HistoryFilterKind.Text; // Naturally schedules background content sort via UpdateVisibleRecords.
                await backgroundSortInFlight.Task.WaitAsync(TimeSpan.FromSeconds(5));
                if (IndexOfId(collideIdZ) >= IndexOfId(collideIdA))
                    throw new InvalidOperationException("Missing content sort ranks did not temporarily fall back to timestamp tie order.");
                vm.Search = "b";
                vm.Search = "";
                await vm.SaveCaptureForTestAsync(new ClipboardCapture(ClipboardFormats.FromText("short-interrupter")!));
                releaseBackgroundSort.TrySetResult();
                for (var i = 0; i < 200; i++)
                {
                    posA = IndexOfId(collideIdA);
                    posZ = IndexOfId(collideIdZ);
                    if (posA >= 0 && posZ > posA) break;
                    await Task.Delay(25);
                }
            }
            finally
            {
                releaseBackgroundSort.TrySetResult();
                vm.HistoryStateForTest.BeforeSortRankCommitForTest = null;
            }
            if (vm.HistoryStateForTest.StaleSortRetryCountForTest <= staleBeforeCapture
                || posA < 0 || posZ <= posA || vm.Records.All(r => r.Preview != "short-interrupter")
                || vm.Records[posA].Record.Text is not null || vm.Records[posZ].Record.Text is not null)
                throw new InvalidOperationException($"Concurrent capture dropped background content-sort ranks (retries={vm.HistoryStateForTest.StaleSortRetryCountForTest}, posA={posA}, posZ={posZ}).");

            // H2: verify deferred copy move bumps _index.Version and forces another stale background sort retry.
            var deferredPass = 0;
            var deferredSortInFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseDeferredSort = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var shortInterrupter = vm.Records.Single(r => r.Preview == "short-interrupter");
            var deferredApplied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnDeferredCopyChanged(HistoryChange change)
            {
                if (change.Updated?.Id == shortInterrupter.Id) deferredApplied.TrySetResult();
            }
            vm.HistoryChanged += OnDeferredCopyChanged;
            vm.HistoryStateForTest.BeforeSortRankCommitForTest = async () =>
            {
                if (Interlocked.Increment(ref deferredPass) == 1)
                {
                    deferredSortInFlight.TrySetResult();
                    await releaseDeferredSort.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }
            };
            var staleBeforeDeferred = vm.HistoryStateForTest.StaleSortRetryCountForTest;
            var versionBeforeDeferred = vm.HistoryStateForTest.IndexVersionForTest;
            posA = -1;
            posZ = -1;
            try
            {
                vm.HistoryStateForTest.ClearContentSortRanksForTest();
                vm.TypeFilter = (int)HistoryFilterKind.All; // Naturally schedules background content sort again.
                await deferredSortInFlight.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await vm.CopyForTestAsync(shortInterrupter, copied: true);
                var versionAfterSync = vm.HistoryStateForTest.IndexVersionForTest;
                await deferredApplied.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var versionAfterDeferred = vm.HistoryStateForTest.IndexVersionForTest;
                if (versionAfterSync <= versionBeforeDeferred || versionAfterDeferred <= versionAfterSync)
                    throw new InvalidOperationException($"Deferred copy did not bump index version (before={versionBeforeDeferred}, sync={versionAfterSync}, applied={versionAfterDeferred}).");
                releaseDeferredSort.TrySetResult();
                for (var i = 0; i < 200; i++)
                {
                    posA = IndexOfId(collideIdA);
                    posZ = IndexOfId(collideIdZ);
                    if (posA >= 0 && posZ > posA) break;
                    await Task.Delay(25);
                }
            }
            finally
            {
                releaseDeferredSort.TrySetResult();
                vm.HistoryStateForTest.BeforeSortRankCommitForTest = null;
                vm.HistoryChanged -= OnDeferredCopyChanged;
            }
            if (vm.HistoryStateForTest.StaleSortRetryCountForTest <= staleBeforeDeferred
                || posA < 0 || posZ <= posA
                || vm.Records[posA].Record.Text is not null || vm.Records[posZ].Record.Text is not null)
                throw new InvalidOperationException($"Deferred copy did not trigger stale background content-sort retry (retries={vm.HistoryStateForTest.StaleSortRetryCountForTest}, posA={posA}, posZ={posZ}).");
            report.Add("PASS: oldest-first and background long-prefix content ordering survive bursts and concurrent captures");
        }

        // OldestCopy with tied CopiedAt timestamps matches HistoryOrdering.Compare and preserves pinned favorites on top.
        using (var vm = new MainViewModel(dispatcher, Path.Combine(root, "history-oldest-ties")))
        {
            await vm.Store.InitializeAsync();
            await Task.Run(() =>
            {
                using var db = new NativeSqlite(vm.Store.DatabasePath);
                db.Execute("INSERT INTO entries(id,kind,text,hash,created_at,copied_at,favorite,pinned) VALUES('tie-a',0,'tie-a','h-a',1,5000,1,0)");
                db.Execute("INSERT INTO entries(id,kind,text,hash,created_at,copied_at,favorite,pinned) VALUES('tie-b',0,'tie-b','h-b',1,5000,1,1)");
                db.Execute("INSERT INTO entries(id,kind,text,hash,created_at,copied_at,favorite,pinned) VALUES('tie-c',0,'tie-c','h-c',1,5000,0,0)");
                db.Execute("INSERT INTO entries(id,kind,text,hash,created_at,copied_at,favorite,pinned) VALUES('tie-d',0,'tie-d','h-d',1,4000,1,0)");
                db.Execute("INSERT INTO entries(id,kind,text,hash,created_at,copied_at,favorite,pinned) VALUES('tie-e',0,'tie-e','h-e',1,5000,1,1)");
            });
            await vm.InitializeAsync();
            var recentReversed = vm.Records.Select(r => r.Id).Reverse().ToArray();
            var expectedRecentOldest = vm.Records.ToList();
            expectedRecentOldest.Sort((left, right) => HistoryOrdering.Compare(
                left.Record, null, null, right.Record, null, null, HistorySortMode.OldestCopy, pinnedFirst: false));
            await vm.UpdateSettingsAsync(settings => settings with { RecentSort = HistorySortMode.OldestCopy });
            if (!vm.Records.Select(r => r.Id).SequenceEqual(recentReversed) ||
                !vm.Records.Select(r => r.Id).SequenceEqual(expectedRecentOldest.Select(r => r.Id)))
                throw new InvalidOperationException("OldestCopy Reverse() diverged from HistoryOrdering.Compare on tied timestamps.");

            vm.Navigate("favorites");
            var expectedFavOldest = vm.Records.ToList();
            expectedFavOldest.Sort((left, right) => HistoryOrdering.Compare(
                left.Record, null, null, right.Record, null, null, HistorySortMode.OldestCopy, pinnedFirst: true));
            await vm.UpdateSettingsAsync(settings => settings with { FavoriteSort = HistorySortMode.OldestCopy });
            if (!vm.Records.Select(r => r.Id).SequenceEqual(["tie-b", "tie-e", "tie-d", "tie-a"]) ||
                !vm.Records.Select(r => r.Id).SequenceEqual(expectedFavOldest.Select(r => r.Id)))
                throw new InvalidOperationException("Favorites OldestCopy did not keep pinned items on top or misordered tied timestamps.");
            report.Add("PASS: OldestCopy matches HistoryOrdering on tied timestamps and keeps pinned favorites on top");
        }
    }

    private static async Task CheckLifecycleLogAsync(string root, List<string> report)
    {
        const int fileLimit = 512 * 1024;
        var path = Path.Combine(root, LifecycleLog.FileName);
        var backup = path + ".old";
        var entries = Enumerable.Range(0, 64).Select(index => $"parallel-log-entry-{index:D2}").ToArray();
        await Task.WhenAll(entries.Select(entry => Task.Run(() => LifecycleLog.Write(entry, new IOException()))));
        var combined = await File.ReadAllTextAsync(path);
        if (entries.Any(entry => !combined.Contains(entry + ": System.IO.IOException", StringComparison.Ordinal)))
            throw new InvalidOperationException("Concurrent lifecycle logging lost an entry.");
        report.Add("PASS: concurrent lifecycle writers preserve every entry");

        var nearLimit = new string('x', fileLimit - 20_000);
        await File.WriteAllTextAsync(path, nearLimit);
        LifecycleLog.Write(new string('字', 13_000), new IOException());
        if (await File.ReadAllTextAsync(backup) != nearLimit || new FileInfo(path).Length > fileLimit)
            throw new InvalidOperationException("Lifecycle log rotation must count UTF-8 bytes.");

        var fullLog = new string('y', fileLimit);
        await File.WriteAllTextAsync(path, fullLog);
        LifecycleLog.Write(new string('字', fileLimit), new IOException());
        if (await File.ReadAllTextAsync(backup) != fullLog || new FileInfo(path).Length > fileLimit
            || !(await File.ReadAllTextAsync(path)).Contains("[truncated]", StringComparison.Ordinal))
            throw new InvalidOperationException("Rotation must replace the backup and bound a single oversized entry.");

        await File.WriteAllTextAsync(path, fullLog + "x");
        LifecycleLog.Write("reset oversized legacy log", new IOException());
        if (new FileInfo(path).Length > fileLimit || new FileInfo(backup).Length > fileLimit)
            throw new InvalidOperationException("An oversized legacy log must not survive as an oversized backup.");
        report.Add("PASS: lifecycle logs rotate at 512 KiB by UTF-8 size and retain one bounded backup");
    }

    private static async Task CheckSettingsAsync(MainViewModel model, List<string> report)
    {
        var view = new SettingsView { DataContext = model };
        var backdrop = (ComboBox)view.FindName("BackdropBox");
        // The standalone control is never attached to a window, so provide its source directly.
        backdrop.DataContext = model;
        view.Measure(new Windows.Foundation.Size(720, 900));
        await Task.Yield();
        var prior = model.Settings;
        if (backdrop.SelectedIndex != (int)prior.Backdrop)
            throw new InvalidOperationException($"The settings binding did not display the saved backdrop. Expected {(int)prior.Backdrop}, got {backdrop.SelectedIndex}.");

        using var db = new NativeSqlite(model.Store.DatabasePath);
        db.Execute("CREATE TABLE test_setting_writes(name TEXT)");
        db.Execute("CREATE TRIGGER audit_backdrop AFTER UPDATE ON settings WHEN NEW.key='backdrop' BEGIN INSERT INTO test_setting_writes VALUES(NEW.key); END");
        db.Execute("CREATE TRIGGER reject_backdrop BEFORE UPDATE ON settings WHEN NEW.key='backdrop' BEGIN SELECT RAISE(ABORT, 'fixture rejects backdrop'); END");
        var failure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        model.Notice += (_, error) => { if (error) failure.TrySetResult(); };
        backdrop.SelectedIndex = (int)BackdropLevel.Solid;
        await failure.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (backdrop.SelectedIndex != (int)prior.Backdrop || model.Settings != prior || await model.Store.LoadSettingsAsync() != prior)
            throw new InvalidOperationException("A failed setting write changed the database, model, or control.");

        db.Execute("DROP TRIGGER reject_backdrop");
        backdrop.SelectedIndex = (int)BackdropLevel.Solid;
        await model.UpdateSettingsAsync(settings => settings);
        if (model.Settings.Backdrop != BackdropLevel.Solid || backdrop.SelectedIndex != (int)BackdropLevel.Solid
            || db.Scalar("SELECT COUNT(*) FROM test_setting_writes") != 1)
            throw new InvalidOperationException("A backdrop change must generate exactly one settings write.");
        report.Add("PASS: the settings control writes once and displays the saved value again after a failed write");

        var committed = model.Settings;
        Task theme;
        Task recording;
        db.Execute("BEGIN IMMEDIATE");
        try
        {
            theme = model.UpdateSettingsAsync(settings => settings with { Theme = ThemeMode.Dark });
            recording = model.UpdateSettingsAsync(settings => settings with { RecordingEnabled = false });
            if (model.Settings != committed) throw new InvalidOperationException("A queued setting was published before it committed.");
        }
        finally { db.Execute("ROLLBACK"); }
        await Task.WhenAll(theme, recording);
        if (model.Settings is not { Theme: ThemeMode.Dark, RecordingEnabled: false } || await model.Store.LoadSettingsAsync() != model.Settings)
            throw new InvalidOperationException("Queued settings changes overwrote each other.");

        var cleared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        model.HistoryChanged += change => { if (change.Cleared) cleared.TrySetResult(); };
        model.ConfirmClear = _ => Task.FromResult(true);
        model.ClearDataCommand.Execute(null);
        var afterClear = model.UpdateSettingsAsync(settings => settings with { HistoryLimit = 25 });
        await Task.WhenAll(cleared.Task, afterClear).WaitAsync(TimeSpan.FromSeconds(5));
        var expected = new AppSettings(HistoryLimit: 25);
        if (model.Settings != expected || await model.Store.LoadSettingsAsync() != expected)
            throw new InvalidOperationException("A queued setting restored stale values after clear all.");
        report.Add("PASS: queued setting writes publish after commit and apply only their requested field after a clear");
    }

    private static async Task CheckReviewRegressionsAsync(string root, List<string> report)
    {
        var dispatcher = DispatcherQueue.GetForCurrentThread();

        // Issue 01: failed pause write still blocks subsequent captures in memory, reports restart state, and stays paused after unlock.
        var pauseRoot = Path.Combine(root, "pause-failure");
        using (var vm = new MainViewModel(dispatcher, pauseRoot))
        {
            await vm.InitializeAsync();
            var notices = new List<(string Message, bool Error)>();
            vm.Notice += (message, error) => notices.Add((message, error));
            using (var blocker = new NativeSqlite(vm.Store.DatabasePath))
            {
                blocker.Execute("CREATE TRIGGER reject_recording BEFORE UPDATE ON settings WHEN NEW.key='recording' BEGIN SELECT RAISE(ABORT, 'recording locked'); END");
                vm.ToggleRecordingCommand.Execute(null);
                for (var i = 0; i < 60 && notices.Count == 0; i++) await Task.Delay(25);
                if (vm.RecordingEnabled || !notices.Any(n => n.Error && n.Message == L("PauseNotSaved")))
                    throw new InvalidOperationException("Failed pause write did not keep recording paused or report the restart warning.");
                await vm.SaveCaptureForTestAsync(new ClipboardCapture(ClipboardFormats.FromText("captured-while-locked")!));
                if ((await vm.Store.LoadAsync()).Count != 0)
                    throw new InvalidOperationException("Capture succeeded while pause write failed.");
                blocker.Execute("DROP TRIGGER reject_recording");
            }
            // After unlock, pause must still block new captures until user explicitly resumes.
            await vm.SaveCaptureForTestAsync(new ClipboardCapture(ClipboardFormats.FromText("captured-after-unlock")!));
            if (vm.RecordingEnabled || (await vm.Store.LoadAsync()).Count != 0)
                throw new InvalidOperationException("Capture resumed unexpectedly after write lock cleared.");
            await vm.SetRecordingAsync(true);
            await vm.SaveCaptureForTestAsync(new ClipboardCapture(ClipboardFormats.FromText("captured-after-resume")!));
            if (!vm.RecordingEnabled || (await vm.Store.LoadAsync()).Count != 1)
                throw new InvalidOperationException("Resuming after an unsaved pause did not restore capture.");
        }
        report.Add("PASS: failed pause keeps capture blocked in memory before and after unlock and notifies restart state");

        // Issue 03 + 06: immediate timestamp commit prevents eviction/misordering during feedback; failed touch doesn't block quick paste copy.
        var copyOrderRoot = Path.Combine(root, "copy-order");
        using (var vm = new MainViewModel(dispatcher, copyOrderRoot))
        {
            await vm.InitializeAsync();
            await vm.UpdateSettingsAsync(s => s with { HistoryLimit = 10 });
            for (var i = 0; i < 10; i++)
                await vm.SaveCaptureForTestAsync(new ClipboardCapture(ClipboardFormats.FromText($"ord-{i}")!));
            var oldestItem = vm.Records[^1]; // ord-0
            await vm.CopyForTestAsync(oldestItem, copied: true);
            // Capture B while A's feedback is still active: A must NOT be evicted and B must be strictly newer than A.
            await vm.SaveCaptureForTestAsync(new ClipboardCapture(ClipboardFormats.FromText("external-B")!));
            if (await vm.Store.FindAsync(oldestItem.Id) is null)
                throw new InvalidOperationException("Just-copied oldest item was evicted during feedback.");
            for (var i = 0; i < 120 && vm.Records[1].Id != oldestItem.Id; i++) await Task.Delay(25);
            if (vm.Records[0].Preview != "external-B" || vm.Records[1].Id != oldestItem.Id)
                throw new InvalidOperationException($"Copy order mismatch after feedback: [0]={vm.Records[0].Preview}, [1]={vm.Records[1].Preview}.");

            // Not-full ordering + consecutive copies.
            await vm.Store.ClearAsync(false);
            await vm.UpdateSettingsAsync(s => s with { HistoryLimit = 20 });
            await vm.SaveCaptureForTestAsync(new ClipboardCapture(ClipboardFormats.FromText("item-A")!));
            await vm.SaveCaptureForTestAsync(new ClipboardCapture(ClipboardFormats.FromText("item-B")!));
            var itemA = vm.Records.Single(r => r.Preview == "item-A");
            await vm.CopyForTestAsync(itemA, copied: true);
            await vm.SaveCaptureForTestAsync(new ClipboardCapture(ClipboardFormats.FromText("item-C")!));
            for (var i = 0; i < 120 && vm.Records[1].Id != itemA.Id; i++) await Task.Delay(25);
            if (vm.Records[0].Preview != "item-C" || vm.Records[1].Id != itemA.Id)
                throw new InvalidOperationException("Unfilled history put older copied A ahead of newer external C.");

            // Issue 06: failed timestamp touch during main copy must not leave subsequent quick-panel paste copy stuck.
            var target = vm.Records[^1]; // item-B
            using (var blocker = new NativeSqlite(vm.Store.DatabasePath))
            {
                blocker.Execute("CREATE TRIGGER reject_touch BEFORE UPDATE ON entries BEGIN SELECT RAISE(ABORT, 'touch blocked'); END");
                await vm.CopyForTestAsync(target, copied: true);
                blocker.Execute("DROP TRIGGER reject_touch");
            }
            await vm.RecordPasteCopyAsync(target.Id);
            if (vm.Records[0].Id != target.Id)
                throw new InvalidOperationException("Quick-panel paste copy stayed skipped after an earlier timestamp update failure.");
        }
        // Exit during feedback delay preserves the committed copy timestamp.
        var exitCopyRoot = Path.Combine(root, "copy-exit-during-feedback");
        string exitTargetId;
        DateTimeOffset beforeExitCopy;
        using (var vm = new MainViewModel(dispatcher, exitCopyRoot))
        {
            await vm.InitializeAsync();
            await vm.SaveCaptureForTestAsync(new ClipboardCapture(ClipboardFormats.FromText("first-item")!));
            await vm.SaveCaptureForTestAsync(new ClipboardCapture(ClipboardFormats.FromText("second-item")!));
            var target = vm.Records[^1];
            exitTargetId = target.Id;
            beforeExitCopy = target.Record.CopiedAt;
            await vm.CopyForTestAsync(target, copied: true);
            await vm.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        using (var reopened = new HistoryStore(exitCopyRoot))
        {
            await reopened.InitializeAsync();
            var saved = await reopened.FindAsync(exitTargetId);
            if (saved is null || saved.CopiedAt <= beforeExitCopy)
                throw new InvalidOperationException("Exiting during copy feedback lost the committed copy timestamp.");
        }
        report.Add("PASS: copy commits timestamps immediately in real order, survives exit during feedback and recovers after touch failures");

        // Issue 04: export destination check rejects paths inside ClipFlow's internal storage.
        using (var exportStore = new HistoryStore(Path.Combine(root, "export-check")))
        {
            var blocked = false;
            try { MainWindow.ValidateImageExportDestination(exportStore, Path.Combine(exportStore.ImagesPath, "my-export.png")); }
            catch (InvalidDataException ex) when (ex.Message == L("SaveImageInsideStorage")) { blocked = true; }
            if (!blocked) throw new InvalidOperationException("Export into internal images folder was not rejected.");
            MainWindow.ValidateImageExportDestination(exportStore, Path.Combine(root, "external-export.png"));
        }
        report.Add("PASS: image export rejects destinations inside internal ClipFlow storage");

        // Issue 07 (UI) + 08 (UI) + 13 (favorites debounced search without desktop):
        var uiRoot = Path.Combine(root, "ui-regressions");
        using (var vm = new MainViewModel(dispatcher, uiRoot))
        {
            await vm.InitializeAsync();
            await vm.UpdateSettingsAsync(s => s with { HistoryLimit = 10 });
            var oldest = await vm.Store.SaveAsync(ClipboardFormats.FromText("fav-oldest")!, 10);
            await vm.Store.SetFavoriteAsync(oldest.Id, true, 10);
            for (var i = 0; i < 10; i++) await vm.Store.SaveAsync(ClipboardFormats.FromText($"reg-{i}")!, 10);
            await vm.InitializeAsync();
            var oldestVm = vm.Records.Single(r => r.Id == oldest.Id);
            await vm.FavoriteAsync(oldestVm);
            if (vm.Records.Count != 10 || vm.Records.Any(r => r.Id == oldest.Id))
                throw new InvalidOperationException("Unfavoriting an oldest record re-inserted an evicted item into the view.");

            // Issue 13: favorites page debounced search (matches IntegrationScenario without desktop interaction).
            var favTarget = vm.Records[0];
            await vm.FavoriteAsync(favTarget);
            vm.Navigate("favorites");
            if (vm.Records.Count != 1 || !vm.Records[0].Record.IsFavorite)
                throw new InvalidOperationException("Favorites navigation did not filter favorites.");
            vm.Search = "不会匹配的关键词";
            for (var i = 0; i < 80 && vm.AppliedSearch != "不会匹配的关键词"; i++) await Task.Delay(25);
            if (vm.AppliedSearch != "不会匹配的关键词" || vm.Records.Count != 0)
                throw new InvalidOperationException("Debounced empty favorites search failed.");
            vm.Search = "reg-";
            for (var i = 0; i < 80 && vm.AppliedSearch != "reg-"; i++) await Task.Delay(25);
            if (vm.AppliedSearch != "reg-" || vm.Records.Count != 1)
                throw new InvalidOperationException("Debounced matching favorites search failed.");
            vm.Search = "";
            vm.Navigate("recent");
        }
        report.Add("PASS: unfavoriting enforces retention in UI and favorites debounced search updates AppliedSearch cleanly");

        // Issue 08: corrupted file metadata loads healthy history on startup and retry, disables copy on damaged item.
        var corruptRoot = Path.Combine(root, "corrupt-ui");
        using (var seed = new HistoryStore(corruptRoot))
        {
            await seed.InitializeAsync();
            for (var i = 0; i < 5; i++) await seed.SaveAsync(ClipboardFormats.FromText($"good-{i}")!, 500);
            var damaged = await seed.SaveAsync(ClipboardFormats.FromFiles([new(Path.Combine(root, "a.txt"), false)]), 500);
            using var db = new NativeSqlite(seed.DatabasePath);
            db.Execute("UPDATE entries SET formats='{truncated' WHERE id=?", damaged.Id);
        }
        using (var vm = new MainViewModel(dispatcher, corruptRoot))
        {
            var notices = new List<string>();
            vm.Notice += (msg, _) => notices.Add(msg);
            await vm.InitializeAsync();
            await vm.InitializeAsync(); // retry path
            var damagedVm = vm.Records.Single(r => r.Record.Kind == ContentKind.Files);
            var copyRejected = false;
            try { await vm.CopyAsync(damagedVm); }
            catch (InvalidDataException ex) when (ex.Message == L("CorruptedFileRecord")) { copyRejected = true; }
            if (!vm.IsReady || vm.Records.Count != 6 || damagedVm.CanCopy || damagedVm.DetailHint != L("CorruptedFileHint")
                || !copyRejected || !notices.Contains(L("CorruptedMetadataNotice")))
                throw new InvalidOperationException("Corrupted file metadata broke startup/retry or allowed copying the damaged item.");
        }
        report.Add("PASS: corrupted file metadata keeps healthy history available on startup and retry and disables copy with a repair hint");

        // Issue 10: slow non-canceling file copy does not block pause or shutdown and never writes clipboard late.
        var slowCopyRoot = Path.Combine(root, "slow-copy-exit");
        var slowProbeFile = Path.Combine(slowCopyRoot, "offline.bin");
        Directory.CreateDirectory(slowCopyRoot);
        await File.WriteAllTextAsync(slowProbeFile, "slow-probe");
        var slowStorageFile = await Windows.Storage.StorageFile.GetFileFromPathAsync(slowProbeFile);
        using (var vm = new MainViewModel(dispatcher, slowCopyRoot))
        {
            await vm.InitializeAsync();
            var fileRec = await vm.Store.SaveAsync(ClipboardFormats.FromFiles([new(slowProbeFile, false)]), 500);
            await vm.InitializeAsync();
            var fileVm = vm.Records.Single(r => r.Id == fileRec.Id);
            var blockedStorage = new TaskCompletionSource<Windows.Storage.IStorageItem>(TaskCreationOptions.RunContinuationsAsynchronously);
            var clipboardWrites = 0;
            vm.ClipboardForTest.StorageItemLoaderForTest = (_, _, _) => blockedStorage.Task;
            vm.ClipboardForTest.ClipboardWriterForTest = _ => { clipboardWrites++; return true; };
            var pendingCopy = vm.CopyAsync(fileVm);
            // Pause must complete immediately without waiting on slow storage.
            await vm.SetRecordingAsync(false).WaitAsync(TimeSpan.FromSeconds(2));
            if (vm.RecordingEnabled) throw new InvalidOperationException("Pause did not apply while file copy waited on storage.");
            // Shutdown must complete promptly even though blockedStorage ignores cancellation.
            await vm.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(2));
            await pendingCopy.WaitAsync(TimeSpan.FromSeconds(2));
            // Resolve with a real StorageFile (not an exception) so late-write suppression is genuinely proven.
            blockedStorage.TrySetResult(slowStorageFile);
            await Task.Delay(30);
            if (clipboardWrites != 0) throw new InvalidOperationException("Late storage completion wrote to the clipboard after shutdown.");
        }
        report.Add("PASS: slow file copy never blocks pause or shutdown and suppresses late clipboard writes");

        // Follow-up P1: clearing history invalidates pending slow file copies and prevents any late clipboard writes.
        var clearCopyRoot = Path.Combine(root, "slow-copy-clear");
        var probeFile = Path.Combine(clearCopyRoot, "probe.txt");
        Directory.CreateDirectory(clearCopyRoot);
        await File.WriteAllTextAsync(probeFile, "probe");
        var realStorageFile = await Windows.Storage.StorageFile.GetFileFromPathAsync(probeFile);
        using (var vm = new MainViewModel(dispatcher, clearCopyRoot))
        {
            await vm.InitializeAsync();
            var fileRec = await vm.Store.SaveAsync(ClipboardFormats.FromFiles([new(probeFile, false)]), 500);
            await vm.InitializeAsync();
            var fileVm = vm.Records.Single(r => r.Id == fileRec.Id);
            var blockedStorage = new TaskCompletionSource<Windows.Storage.IStorageItem>(TaskCreationOptions.RunContinuationsAsynchronously);
            var clipboardWrites = 0;
            vm.ClipboardForTest.StorageItemLoaderForTest = (_, _, _) => blockedStorage.Task;
            vm.ClipboardForTest.ClipboardWriterForTest = _ => { clipboardWrites++; return true; };
            var pendingCopy = vm.CopyAsync(fileVm);
            vm.ConfirmClear = _ => Task.FromResult(true);
            var cleared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            vm.HistoryChanged += change => { if (change.Cleared) cleared.TrySetResult(); };
            vm.ClearHistoryCommand.Execute(null);
            await cleared.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await pendingCopy.WaitAsync(TimeSpan.FromSeconds(2));
            blockedStorage.TrySetResult(realStorageFile);
            await Task.Delay(50);
            if ((await vm.Store.LoadAsync()).Count != 0 || clipboardWrites != 0)
                throw new InvalidOperationException($"Cleared history still allowed late clipboard write (writes={clipboardWrites}).");

            // Deleting a single record while its slow file copy is pending also prevents a late clipboard write.
            var secondRec = await vm.Store.SaveAsync(ClipboardFormats.FromFiles([new(probeFile, false)]), 500);
            await vm.InitializeAsync();
            var secondVm = vm.Records.Single(r => r.Id == secondRec.Id);
            var deleteBlocked = new TaskCompletionSource<Windows.Storage.IStorageItem>(TaskCreationOptions.RunContinuationsAsynchronously);
            vm.ClipboardForTest.StorageItemLoaderForTest = (_, _, _) => deleteBlocked.Task;
            var pendingDeleteCopy = vm.CopyAsync(secondVm);
            await vm.DeleteAsync(secondVm);
            deleteBlocked.TrySetResult(realStorageFile);
            await pendingDeleteCopy.WaitAsync(TimeSpan.FromSeconds(2));
            await Task.Delay(50);
            if ((await vm.Store.LoadAsync()).Count != 0 || clipboardWrites != 0)
                throw new InvalidOperationException($"Deleted record still allowed late clipboard write (writes={clipboardWrites}).");
        }
        report.Add("PASS: clearing or deleting history invalidates pending slow file copies and prevents late clipboard writes");

        using (var vm = new MainViewModel(dispatcher, Path.Combine(root, "history-order")))
        {
            await vm.InitializeAsync();
            var z = await vm.Store.SaveAsync(ClipboardFormats.FromText("Zebra sample")!, 500);
            var a = await vm.Store.SaveAsync(ClipboardFormats.FromText("alpha sample")!, 500);
            await vm.Store.SaveAsync(ClipboardFormats.FromText("https://example.test/sample")!, 500);
            await vm.Store.SetFavoriteAsync(z.Id, true, 500);
            await vm.Store.SetFavoriteAsync(a.Id, true, 500);
            await vm.Store.SetPinnedAsync(z.Id, true);
            await vm.InitializeAsync();
            var history = new HistoryView { DataContext = vm };
            var type = (ComboBox)history.FindName("TypeFilterBox");
            var sort = (ComboBox)history.FindName("SortBox");
            type.DataContext = sort.DataContext = vm;
            history.Measure(new Windows.Foundation.Size(620, 400));
            await Task.Yield();
            type.SelectedIndex = (int)HistoryFilterKind.Text;
            if (sort.SelectedIndex != 0 || !vm.Records.Select(r => r.Id).SequenceEqual([a.Id, z.Id]))
                throw new InvalidOperationException("Recent text filter must ignore favorite pins and start newest first.");
            sort.SelectedIndex = (int)HistorySortMode.OldestCopy;
            await vm.UpdateSettingsAsync(s => s);
            if (!vm.Records.Select(r => r.Id).SequenceEqual([z.Id, a.Id]))
                throw new InvalidOperationException("Oldest first did not preserve the text filter.");
            sort.SelectedIndex = (int)HistorySortMode.Content;
            await vm.UpdateSettingsAsync(s => s);
            await vm.SaveCaptureForTestAsync(new ClipboardCapture(ClipboardFormats.FromText("Beta sample")!));
            if (!vm.Records.Select(r => r.Preview).SequenceEqual(["alpha sample", "Beta sample", "Zebra sample"])
                || vm.GetCachedRecentPage()?.Items[0].Text != "Beta sample")
                throw new InvalidOperationException("Live A-Z insertion or the independent recent quick page is wrong.");
            vm.Navigate("favorites");
            type.SelectedIndex = (int)HistoryFilterKind.Text;
            if (sort.SelectedIndex != 0 || vm.Records[0].Id != z.Id)
                throw new InvalidOperationException("Favorites lost its sort mode or pin.");
            sort.SelectedIndex = (int)HistorySortMode.Content;
            await vm.UpdateSettingsAsync(s => s);
            if (!vm.Records.Select(r => r.Id).SequenceEqual([z.Id, a.Id]))
                throw new InvalidOperationException("A-Z must keep pinned favorites first.");
            await vm.PinAsync(vm.Records[0]);
            if (!vm.Records.Select(r => r.Id).SequenceEqual([a.Id, z.Id]))
                throw new InvalidOperationException("Unpinned favorites should return to their alphabetical position.");
            sort.SelectedIndex = (int)HistorySortMode.OldestCopy;
            await vm.UpdateSettingsAsync(s => s);
            vm.Navigate("recent");
            if (sort.SelectedIndex != (int)HistorySortMode.Content || vm.Records.Count != 4)
                throw new InvalidOperationException("Recent sort did not survive navigation.");
            type.SelectedIndex = (int)HistoryFilterKind.Files;
            foreach (var (folder, name) in new[] { ("Z", "Alpha.sample"), ("A", "Beta.sample"), ("B", "Other.txt") })
            {
                var file = new FileReference(Path.Combine(root, folder, name), false);
                await vm.SaveCaptureForTestAsync(new ClipboardCapture(ClipboardFormats.FromFiles([file])));
            }
            var searched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            vm.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(MainViewModel.AppliedSearch)) searched.TrySetResult();
            };
            vm.Search = "sample";
            await searched.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (!vm.Records.Select(r => r.SortText).SequenceEqual(["Alpha.sample", "Beta.sample"]))
                throw new InvalidOperationException("File search should sort by the displayed name, ignoring parent folders.");
        }
        report.Add("PASS: type and sort controls combine on both pages, isolate pins and keep live inserts and quick history ordered");

        // Long shared prefixes require full-text comparison without retaining Record.Text.
        var favSortRoot = Path.Combine(root, "fav-content-sort");
        var sharedPrefix = new string('s', 550);
        string idA, idZ, idM, idLowerA, idB;
        using (var vm = new MainViewModel(dispatcher, favSortRoot))
        {
            await vm.InitializeAsync();
            var savedA = await vm.Store.SaveAsync(ClipboardFormats.FromText(sharedPrefix + "A")!, 500);
            var savedZ = await vm.Store.SaveAsync(ClipboardFormats.FromText(sharedPrefix + "Z")!, 500);
            var savedM = await vm.Store.SaveAsync(ClipboardFormats.FromText(sharedPrefix + "M")!, 500);
            var savedLowerA = await vm.Store.SaveAsync(ClipboardFormats.FromText(sharedPrefix + "a")!, 500);
            idA = savedA.Id; idZ = savedZ.Id; idM = savedM.Id; idLowerA = savedLowerA.Id;
            await vm.Store.SetFavoriteAsync(idA, true, 500);
            await vm.Store.SetFavoriteAsync(idZ, true, 500);
            await vm.Store.SetFavoriteAsync(idM, true, 500);
            await vm.Store.SetFavoriteAsync(idLowerA, true, 500);
            await vm.InitializeAsync();

            vm.Navigate("favorites");
            await vm.UpdateSettingsAsync(s => s with { FavoriteSort = HistorySortMode.Content });
            var actual = vm.Records.Select(r => r.Id).ToArray();
            if (!actual.SequenceEqual([idLowerA, idA, idM, idZ]) || vm.Records.Any(r => r.Record.Text is not null))
                throw new InvalidOperationException($"Shared-prefix favorites sorted wrong or retained full text: {string.Join(',', actual)}");

            // Promote a previously unranked colliding item to favorites while RecentSort != Content and FavoriteSort == Content.
            await vm.SaveCaptureForTestAsync(new ClipboardCapture(ClipboardFormats.FromText(sharedPrefix + "B")!));
            var itemB = (await vm.Store.LoadAsync()).Single(r => r.Text == sharedPrefix + "B");
            idB = itemB.Id;
            vm.Navigate("recent");
            await vm.FavoriteAsync(vm.Records.Single(r => r.Id == idB));
            vm.Navigate("favorites");
            if (!vm.Records.Select(r => r.Id).SequenceEqual([idLowerA, idA, idB, idM, idZ]))
                throw new InvalidOperationException("Live-promoted shared-prefix favorite did not sort by full text while RecentSort was not Content.");

            // Also verify RecentSort = Content resolves a non-favorite colliding record.
            await vm.SaveCaptureForTestAsync(new ClipboardCapture(ClipboardFormats.FromText(sharedPrefix + "C")!));
            var idC = (await vm.Store.LoadAsync()).Single(r => r.Text == sharedPrefix + "C").Id;
            vm.Navigate("recent");
            await vm.UpdateSettingsAsync(s => s with { RecentSort = HistorySortMode.Content });
            if (!vm.Records.Select(r => r.Id).SequenceEqual([idLowerA, idA, idB, idC, idM, idZ])
                || vm.Records.Any(r => r.Record.Text is not null))
                throw new InvalidOperationException("Recent A-Z did not resolve the non-favorite shared-prefix record.");
        }
        // Reopening with FavoriteSort.Content saved immediately sorts colliding favorites on synchronous Navigate("favorites").
        using (var reopened = new MainViewModel(dispatcher, favSortRoot))
        {
            await reopened.InitializeAsync();
            reopened.Navigate("favorites");
            if (!reopened.Records.Select(r => r.Id).SequenceEqual([idLowerA, idA, idB, idM, idZ])
                || reopened.Records.Any(r => r.Record.Text is not null))
                throw new InvalidOperationException("Reopened favorites with Content sort did not resolve shared-prefix ties immediately.");
        }
        report.Add("PASS: favorites content sort resolves >512-char shared prefixes on demand without retaining full text");

        // Follow-up P2 (startup background capture assertion): lightweight index matches Preview and persists full text in Store.
        var startupAssertRoot = Path.Combine(root, "startup-preview-assert");
        using (var vm = new MainViewModel(dispatcher, startupAssertRoot))
        {
            await vm.InitializeAsync();
            var marker = "ClipFlow silent startup fixture " + Guid.NewGuid();
            await vm.SaveCaptureForTestAsync(new ClipboardCapture(ClipboardFormats.FromText(marker)!));
            var captured = vm.Records.SingleOrDefault(r => r.Preview == marker);
            if (captured is null || captured.Record.Text is not null || (await vm.Store.FindAsync(captured.Id))?.Text != marker)
                throw new InvalidOperationException("Background capture lightweight preview / full-text store verification failed.");
        }
        report.Add("PASS: background startup capture verification matches lightweight preview and validates full text via Store.FindAsync");

        // P2-04: partial search-connection read failures must keep Records synchronized with _index across incremental inserts and reloads.
        var partialReadRoot = Path.Combine(root, "partial-read-sync");
        using (var vm = new MainViewModel(dispatcher, partialReadRoot))
        {
            await vm.InitializeAsync();
            await vm.UpdateSettingsAsync(s => s with { RecentSort = HistorySortMode.Content });
            var prefix = new string('f', 600);
            await vm.SaveCaptureForTestAsync(new ClipboardCapture(ClipboardFormats.FromText(prefix + "Z")!));
            var partialIdZ = vm.Records.Single().Id;

            var initialSearchReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnInitialSearch(object? _, System.ComponentModel.PropertyChangedEventArgs e)
            {
                if (e.PropertyName == nameof(MainViewModel.AppliedSearch) && vm.AppliedSearch == "ffff")
                    initialSearchReady.TrySetResult();
            }
            vm.PropertyChanged += OnInitialSearch;
            try
            {
                vm.Search = "ffff";
                await initialSearchReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally { vm.PropertyChanged -= OnInitialSearch; }

            if ((await vm.Store.LoadAsync()).Count != 1 || vm.HistoryStateForTest.IndexCountForTest != 1 || vm.Records.Count != 1)
                throw new InvalidOperationException("Initial content-sort search state did not start with DB=1, index=1, visible=1.");

            var phase2Errors = 0;
            var phase2SearchErrorReported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var watchingPhase2 = false;
            void OnPartialReadNotice(string _, bool error)
            {
                if (watchingPhase2 && error && Interlocked.Increment(ref phase2Errors) >= 2)
                    phase2SearchErrorReported.TrySetResult();
            }
            vm.Notice += OnPartialReadNotice;
            vm.HistoryStateForTest.LoadTextsOverrideForTest = (_, _) =>
                Task.FromException<Dictionary<string, string?>>(new IOException("simulated search read failure"));
            vm.Store.SearchRowVisitedForTest = () => throw new IOException("simulated search read failure");
            try
            {
                // Phase 1: incremental colliding insert while search read connection fails.
                await vm.SaveCaptureForTestAsync(new ClipboardCapture(ClipboardFormats.FromText(prefix + "A")!));
                if ((await vm.Store.LoadAsync()).Count != 2 || vm.HistoryStateForTest.IndexCountForTest != 2
                    || vm.Records.Count != 2 || !vm.HistoryStateForTest.IsCurrent)
                    throw new InvalidOperationException($"Incremental colliding insert under read failure desynced view (index={vm.HistoryStateForTest.IndexCountForTest}, visible={vm.Records.Count}, current={vm.HistoryStateForTest.IsCurrent}).");

                // Phase 2: force stale-revision reload while both sort-rank and search reads fail persistently.
                await vm.Store.TouchChangeAsync(partialIdZ);
                watchingPhase2 = true;
                await vm.SaveCaptureForTestAsync(new ClipboardCapture(ClipboardFormats.FromText(prefix + "B")!));
                await phase2SearchErrorReported.Task.WaitAsync(TimeSpan.FromSeconds(5));
                if ((await vm.Store.LoadAsync()).Count != 3 || vm.HistoryStateForTest.IndexCountForTest != 3
                    || vm.Records.Count != 3 || !vm.HistoryStateForTest.IsCurrent)
                    throw new InvalidOperationException($"Stale-revision reload under persistent read failure desynced view (index={vm.HistoryStateForTest.IndexCountForTest}, visible={vm.Records.Count}, current={vm.HistoryStateForTest.IsCurrent}).");
            }
            finally
            {
                vm.Notice -= OnPartialReadNotice;
                vm.HistoryStateForTest.LoadTextsOverrideForTest = null;
                vm.Store.SearchRowVisitedForTest = null;
            }

            // Phase 3: clear failures, reload, and verify exact full-text A, B, Z ordering without retaining Record.Text.
            var recoveredSearch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnRecoveredSearch(object? _, System.ComponentModel.PropertyChangedEventArgs e)
            {
                if (e.PropertyName == nameof(MainViewModel.AppliedSearch) && vm.AppliedSearch == "ffff")
                    recoveredSearch.TrySetResult();
            }
            vm.PropertyChanged += OnRecoveredSearch;
            try
            {
                await vm.InitializeAsync();
                await recoveredSearch.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally { vm.PropertyChanged -= OnRecoveredSearch; }

            var saved = await vm.Store.LoadAsync();
            var partialIdA = saved.Single(r => r.Text == prefix + "A").Id;
            var partialIdB = saved.Single(r => r.Text == prefix + "B").Id;
            if (saved.Count != 3 || vm.HistoryStateForTest.IndexCountForTest != 3 || vm.Records.Count != 3
                || !vm.Records.Select(r => r.Id).SequenceEqual([partialIdA, partialIdB, partialIdZ])
                || vm.Records.Any(r => r.Record.Text is not null))
                throw new InvalidOperationException("Recovery after search read failure did not restore full-text A, B, Z ordering.");
        }
        report.Add("PASS: partial search-connection read failures keep Records synchronized with _index across incremental inserts and reloads");

        // P2-05: deferred quick-paste and main copy updates must preserve concurrent favorite/pin edits.
        var deferredMetaRoot = Path.Combine(root, "deferred-paste-metadata");
        using (var vm = new MainViewModel(dispatcher, deferredMetaRoot))
        {
            await vm.InitializeAsync();
            await vm.SaveCaptureForTestAsync(new ClipboardCapture(ClipboardFormats.FromText("older")!));
            await vm.SaveCaptureForTestAsync(new ClipboardCapture(ClipboardFormats.FromText("newer")!));
            vm.ClipboardForTest.ClipboardWriterForTest = _ => true;
            vm.ClipboardForTest.SequenceProviderForTest = () => 77;

            var olderVm = vm.Records.Single(r => r.Preview == "older");
            var olderId = olderVm.Id;
            var copyResult = await vm.CopyForPasteAsync(olderId, () => true);
            if (!copyResult.Copied)
                throw new InvalidOperationException("CopyForPasteAsync failed under headless test clipboard writer.");

            await vm.FavoriteAsync(olderVm);
            await vm.PinAsync(olderVm);
            if (!olderVm.Record.IsFavorite || !olderVm.Record.IsPinned)
                throw new InvalidOperationException("Favorite and pin did not apply before RecordPasteCopyAsync.");

            await vm.RecordPasteCopyAsync(olderId);
            if (!olderVm.Record.IsFavorite || !olderVm.Record.IsPinned
                || await vm.Store.FindAsync(olderId) is not { IsFavorite: true, IsPinned: true }
                || !vm.HistoryStateForTest.IsCurrent || vm.Records[0].Id != olderId)
                throw new InvalidOperationException("RecordPasteCopyAsync overwrote favorite/pin metadata or failed to reorder.");

            // Overlapping main copy deferral + quick paste deferral + concurrent favorite edit.
            var newerVm = vm.Records.Single(r => r.Preview == "newer");
            var newerId = newerVm.Id;
            await vm.CopyForTestAsync(newerVm, copied: true);
            var overlapPaste = await vm.CopyForPasteAsync(newerId, () => true);
            if (!overlapPaste.Copied)
                throw new InvalidOperationException("Overlapping CopyForPasteAsync failed.");
            await vm.FavoriteAsync(newerVm);

            var overlapApplied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnOverlapApplied(HistoryChange change)
            {
                if (change.Updated?.Id == newerId) overlapApplied.TrySetResult();
            }
            vm.HistoryChanged += OnOverlapApplied;
            try
            {
                await vm.RecordPasteCopyAsync(newerId);
                await overlapApplied.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally { vm.HistoryChanged -= OnOverlapApplied; }

            if (!newerVm.Record.IsFavorite
                || await vm.Store.FindAsync(newerId) is not { IsFavorite: true }
                || !vm.HistoryStateForTest.IsCurrent || vm.Records[0].Id != newerId)
                throw new InvalidOperationException("Overlapping main copy and quick paste deferrals overwrote favorite state.");
        }
        report.Add("PASS: deferred quick-paste and main copy updates preserve concurrent favorite and pin changes");
    }
}
