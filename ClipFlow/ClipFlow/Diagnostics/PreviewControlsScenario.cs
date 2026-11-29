using ClipFlow.Core;
using ClipFlow.Views;
using ClipFlow.ViewModels;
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
            var close = (Button)viewer.FindName("ClosePreviewButton");
            if (Grid.GetRow(close) != Grid.GetRow(title) || Grid.GetColumn(close) != 1
                || heading.RowDefinitions[0].Height.Value != close.Height
                || close.VerticalAlignment != VerticalAlignment.Center)
                throw new InvalidOperationException("The close control is not aligned with the title row.");
            report.Add("PASS: image viewer places its close control in the title row");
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

            File.WriteAllText(progress, "History actions");
            await model.Store.InitializeAsync();
            var older = await model.Store.SaveAsync(ClipboardFormats.FromText(address.OriginalString)!, 500);
            var newer = await model.Store.SaveAsync(ClipboardFormats.FromText("newer text")!, 500);
            await model.InitializeAsync();
            model.TypeFilter = 4;
            if (model.Records.Single().Id != older.Id || model.Records.Single().DisplayKind != ContentKind.Link)
                throw new InvalidOperationException("The web link filter did not find the URL in history.");
            model.TypeFilter = 1;
            if (model.Records.Single().Id != newer.Id)
                throw new InvalidOperationException("A web link appeared in the text filter.");
            model.TypeFilter = 0;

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
            report.Add("SUCCESS");
            File.Delete(progress);
        }
        catch (Exception ex) { report.Add("FAIL: " + ex); }
        File.WriteAllLines(Path.Combine(root, "preview-controls-results.txt"), report);
    }
}
