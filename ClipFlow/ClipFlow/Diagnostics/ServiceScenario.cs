using ClipFlow.Core;
using ClipFlow.Services;
using Microsoft.UI.Dispatching;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using static ClipFlow.Core.LocalizedStrings;

namespace ClipFlow.Diagnostics;

internal static class ServiceScenario
{
    internal static async Task RunAsync(string root, List<string> report)
    {
        await CheckReaderAsync(root, report);
        await CheckOrientationAsync();
        report.Add("PASS: EXIF rotation applies to the saved dimensions, pixels, hash and thumbnail");
        await CheckHighResolutionPhotoAsync(root);
        report.Add("PASS: high-resolution phone photos decode and encode cleanly under the 210 MP cap");

        var probes = 0;
        if (!await PasteTarget.WaitForFocusAsync(() => ++probes < 6 ? PasteTarget.FocusStatus.Waiting : PasteTarget.FocusStatus.Ready)
            || await PasteTarget.WaitForFocusAsync(() => PasteTarget.FocusStatus.Lost)
            || await PasteTarget.WaitForFocusAsync(() => PasteTarget.FocusStatus.Waiting)
            || !Enumerable.Range(0, 5).Select(PasteTarget.KeysStillDown).SequenceEqual([0, 1, 2, 1, 0]))
            throw new InvalidOperationException("Paste focus or partial input recovery failed.");
        report.Add("PASS: paste waits for delayed focus, stops on focus loss or timeout and releases only held keys");

        // Issue 02: changing the clipboard sequence during modifier wait, focus wait, or pre-send cancels auto-paste without SendInput.
        uint seq = 10;
        var sends = 0;
        var modChecks = 0;
        var modChanged = await PasteTarget.PasteCoreAsync(
            () => true, 10, () => seq,
            () => { if (++modChecks == 2) seq = 11; return true; },
            () => true, () => true, () => PasteTarget.FocusStatus.Ready,
            () => { sends++; return true; });
        if (modChanged != PasteOutcome.ClipboardChanged || sends != 0)
            throw new InvalidOperationException("Auto-paste did not abort when clipboard changed during modifier release wait.");

        seq = 20;
        var focusChecks = 0;
        var focusChanged = await PasteTarget.PasteCoreAsync(
            () => true, 20, () => seq, () => false, () => true, () => true,
            () => { if (++focusChecks == 2) seq = 21; return PasteTarget.FocusStatus.Waiting; },
            () => { sends++; return true; });
        if (focusChanged != PasteOutcome.ClipboardChanged || sends != 0)
            throw new InvalidOperationException("Auto-paste did not abort when clipboard changed during focus wait.");

        seq = 30;
        var readyChecks = 0;
        var preSendChanged = await PasteTarget.PasteCoreAsync(
            () => true, 30, () => seq, () => false, () => true, () => true,
            () => { if (++readyChecks == 1) { seq = 31; return PasteTarget.FocusStatus.Ready; } return PasteTarget.FocusStatus.Ready; },
            () => { sends++; return true; });
        if (preSendChanged != PasteOutcome.ClipboardChanged || sends != 0)
            throw new InvalidOperationException("Auto-paste did not abort when clipboard changed right before SendInput.");

        seq = 40;
        var settled = false;
        var settleAborted = await PasteTarget.PasteCoreAsync(
            () => true, 40, () => seq, () => false, () => true, () => true,
            () => PasteTarget.FocusStatus.Ready, () => { sends++; return true; },
            () => { settled = true; seq = 41; return Task.CompletedTask; });
        if (!settled || settleAborted != PasteOutcome.ClipboardChanged || sends != 0)
            throw new InvalidOperationException("Auto-paste did not re-verify clipboard sequence after settling target focus.");

        seq = 50;
        settled = false;
        var stablePaste = await PasteTarget.PasteCoreAsync(
            () => true, 50, () => seq, () => false, () => true, () => true,
            () => PasteTarget.FocusStatus.Ready, () => { sends++; return true; },
            () => { settled = true; return Task.CompletedTask; });
        if (!settled || stablePaste != PasteOutcome.Pasted || sends != 1)
            throw new InvalidOperationException("Auto-paste failed after settling target focus.");
        if (await PasteTarget.PasteCoreAsync(() => false, 50, () => 50, () => false, () => true, () => true, () => PasteTarget.FocusStatus.Ready, () => true) != PasteOutcome.Failed
            || await PasteTarget.PasteCoreAsync(() => true, 50, () => 51, () => false, () => true, () => true, () => PasteTarget.FocusStatus.Ready, () => true) != PasteOutcome.ClipboardChanged
            || await PasteTarget.PasteCoreAsync(() => true, 50, () => 50, () => false, () => false, () => true, () => PasteTarget.FocusStatus.Ready, () => true) != PasteOutcome.Failed
            || await PasteTarget.PasteCoreAsync(() => true, 50, () => 50, () => false, () => true, () => false, () => PasteTarget.FocusStatus.Ready, () => true) != PasteOutcome.Failed
            || await PasteTarget.PasteCoreAsync(() => true, 50, () => 50, () => false, () => true, () => true, () => PasteTarget.FocusStatus.Lost, () => true) != PasteOutcome.Failed
            || await PasteTarget.PasteCoreAsync(() => true, 50, () => 50, () => false, () => true, () => true, () => PasteTarget.FocusStatus.Ready, () => false) != PasteOutcome.Failed)
            throw new InvalidOperationException("PasteCoreAsync did not handle failure/cancellation branches accurately.");
        report.Add("PASS: auto-paste settles target focus, verifies clipboard sequence and handles failure branches cleanly");

        TrayService.CheckWindowDestructionForTest();
        report.Add("PASS: WM_NCDESTROY detaches both tray and hotkey subclasses before explicit disposal");

        await FeatureScenario.CheckPortableStartupAsync(root, (condition, message) =>
        {
            if (!condition) throw new InvalidOperationException(message);
        });
        report.Add("PASS: portable startup checks the current executable and Windows approval flags in isolated keys");
    }

    private static async Task CheckReaderAsync(string root, List<string> report)
    {
        var notices = 0;
        using var service = new ClipboardService(DispatcherQueue.GetForCurrentThread(),
            (_, _, _) => throw new InvalidOperationException("An abandoned read reached storage."));
        service.Notice += _ => notices++;
        service.Start(true);
        var pending = new TaskCompletionSource<ClipboardPrivacyResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = service.StartPendingProbeForTest(pending.Task);
        if (active.IsCompleted) throw new InvalidOperationException("The delayed probe did not start.");
        await service.SuspendAndDrainAsync().WaitAsync(TimeSpan.FromSeconds(1));
        service.Resume();
        active = service.StartPendingProbeForTest(pending.Task);
        service.SetEnabled(false);
        service.SetEnabled(true);
        await active.WaitAsync(TimeSpan.FromSeconds(1));
        pending.SetResult(ClipboardPrivacyResult.Excluded);
        if (notices != 0) throw new InvalidOperationException("Suspending a read raised a timeout notice.");
        report.Add("PASS: suspension drains a delayed clipboard probe before its timeout without reporting an error");

        using var cancel = new CancellationTokenSource();
        var open = new TaskCompletionSource<TrackedStream>(TaskCreationOptions.RunContinuationsAsynchronously);
        var read = AsyncRead.AwaitReadAsync(open.Task, cancel.Token);
        cancel.Cancel();
        try { await read; throw new InvalidOperationException("Canceled open unexpectedly succeeded."); }
        catch (OperationCanceledException) { }
        var late = new TrackedStream();
        open.SetResult(late);
        await late.Closed.Task.WaitAsync(TimeSpan.FromSeconds(1));
        using var normal = new TrackedStream();
        if (await AsyncRead.AwaitReadAsync(Task.FromResult(normal), CancellationToken.None) != normal
            || normal.Closed.Task.IsCompleted || late.CloseCount != 1)
            throw new InvalidOperationException("Stream ownership changed on the wrong path.");
        report.Add("PASS: a late stream closes exactly once and a successful open transfers ownership");

        using var store = new HistoryStore(root);
        foreach (var path in new string?[] { null, " ", "images/missing.png", "../outside.png" })
        {
            var now = DateTimeOffset.UtcNow;
            var record = new ClipboardRecord("missing", ContentKind.Image, null, "", path, null, 1, 1, now, now, false);
            try { await service.CopyAsync(record, store, () => false); }
            catch (InvalidDataException ex) when (ex.Message == L("ImageUnavailable")) { continue; }
            throw new InvalidOperationException("Invalid image paths should fail with a localized error.");
        }
        report.Add("PASS: missing and invalid image paths produce a localized copy error");

        // Issue 02 + 10: ownership verification after copy and non-canceling slow storage provider on file copy.
        using (var copyService = new ClipboardService(DispatcherQueue.GetForCurrentThread(), (_, _, _) => Task.CompletedTask))
        {
            var writes = 0;
            uint testSeq = 100;
            copyService.ClipboardWriterForTest = _ => { writes++; return true; };
            copyService.SequenceProviderForTest = () => testSeq;
            copyService.OwnershipCheckForTest = (_, _) => (false, 101);
            var textRec = new ClipboardRecord("t1", ContentKind.Text, "hello", "", null, null, 0, 0, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, false);
            var lostOwner = await copyService.CopyAsync(textRec, store);
            if (!lostOwner.Copied || !lostOwner.ClipboardChanged || lostOwner.SequenceNumber is not null || writes != 1)
                throw new InvalidOperationException("Lost clipboard ownership after flush was not reported.");

            writes = 0;
            copyService.OwnershipCheckForTest = null;
            copyService.FileCopyTimeoutForTest = TimeSpan.FromMilliseconds(150);
            var stuckProvider = new TaskCompletionSource<Windows.Storage.IStorageItem>(TaskCreationOptions.RunContinuationsAsynchronously);
            copyService.StorageItemLoaderForTest = (_, _, _) => stuckProvider.Task; // Deliberately ignores CancellationToken.
            var offlinePath = Path.Combine(root, "offline", "share.txt");
            var slowFiles = new ClipboardRecord("f1", ContentKind.Files, offlinePath, "", null, null, 0, 0,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, false,
                Formats: new ClipboardFormats(Files: [new FileReference(offlinePath, false)]));
            var timedOut = false;
            try { await copyService.CopyAsync(slowFiles, store).WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (InvalidDataException ex) when (ex.Message.Contains("share.txt", StringComparison.Ordinal)) { timedOut = true; }
            if (!timedOut || writes != 0)
                throw new InvalidOperationException("Unresponsive storage provider did not time out independently without writing clipboard.");

            var realProbe = Path.Combine(root, "offline", "late-real.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(realProbe)!);
            await File.WriteAllTextAsync(realProbe, "late");
            var lateStorageFile = await Windows.Storage.StorageFile.GetFileFromPathAsync(realProbe);
            using var shutdownCts = new CancellationTokenSource();
            copyService.FileCopyTimeoutForTest = TimeSpan.FromSeconds(30);
            var canceledCopy = copyService.CopyAsync(slowFiles, store, cancellationToken: shutdownCts.Token);
            shutdownCts.Cancel();
            var canceledResult = await canceledCopy.WaitAsync(TimeSpan.FromSeconds(2));
            stuckProvider.TrySetResult(lateStorageFile);
            await Task.Delay(30);
            if (canceledResult.Copied || writes != 0)
                throw new InvalidOperationException("Canceled slow file copy did not stop promptly or wrote to clipboard.");
        }
        report.Add("PASS: file copy enforces independent timeout and exit cancellation against non-canceling providers without late clipboard writes");
    }

    private sealed class TrackedStream : MemoryStream
    {
        internal readonly TaskCompletionSource Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int CloseCount;
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            CloseCount++;
            Closed.TrySetResult();
        }
    }

    private static async Task CheckOrientationAsync()
    {
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, stream);
        // A dark left half and a white right half should become dark above white.
        var pixels = new byte[32 * 16 * 4];
        for (var y = 0; y < 16; y++) Array.Fill(pixels, (byte)255, (y * 32 + 16) * 4, 16 * 4);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, 32, 16, 96, 96, pixels);
        await encoder.BitmapProperties.SetPropertiesAsync(new BitmapPropertySet
        {
            ["System.Photo.Orientation"] = new BitmapTypedValue((ushort)6, PropertyType.UInt16)
        });
        await encoder.FlushAsync();
        stream.Seek(0);
        var image = await new ImageService().DecodeAsync(stream, CancellationToken.None);
        if (image.Width != 16 || image.Height != 32) throw new InvalidOperationException("EXIF dimensions did not rotate.");
        foreach (var png in new[] { image.ImagePng!, image.ThumbnailPng! })
        {
            using var output = new InMemoryRandomAccessStream();
            using var writer = new DataWriter(output);
            writer.WriteBytes(png);
            await writer.StoreAsync();
            output.Seek(0);
            var decoder = await BitmapDecoder.CreateAsync(output);
            var data = (await decoder.GetPixelDataAsync()).DetachPixelData();
            if (decoder.PixelWidth != 16 || decoder.PixelHeight != 32 || data[0] > 20 || data[^4] < 230
                || ContentIdentity.ImageHash(data, 16, 32) != image.Hash)
                throw new InvalidOperationException("The EXIF-rotated image does not match the saved pixel identity.");
        }
    }

    private static async Task CheckHighResolutionPhotoAsync(string root)
    {
        if (!ImageService.ValidDimensions(16320, 12240) || ImageService.ValidDimensions(20000, 20000)
            || ImageService.ValidDimensions(0, 1) || ImageService.ValidDimensions(uint.MaxValue, uint.MaxValue))
            throw new InvalidOperationException("Image dimension guard failed.");
        var large = Environment.GetEnvironmentVariable("CLIPFLOW_TEST_LARGE_IMAGE") == "1";
        uint width = large ? 12000u : 5000u, height = large ? 9000u : 4000u;
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, stream);
        var pixels = new byte[width * height * 4];
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, width, height, 96, 96, pixels);
        await encoder.FlushAsync();
        stream.Seek(0);
        var image = await new ImageService().DecodeAsync(stream, CancellationToken.None);
        if (image.Width != (int)width || image.Height != (int)height
            || image.ImagePng is not { Length: > 0 } || image.ThumbnailPng is not { Length: > 0 })
            throw new InvalidOperationException("A phone-sized photo failed to decode or encode.");
        using (var thumbStream = new InMemoryRandomAccessStream())
        {
            using (var writer = new DataWriter(thumbStream))
            {
                writer.WriteBytes(image.ThumbnailPng);
                await writer.StoreAsync();
                writer.DetachStream();
            }
            thumbStream.Seek(0);
            var thumbDecoder = await BitmapDecoder.CreateAsync(thumbStream);
            if (thumbDecoder.PixelWidth != ImageService.ThumbnailMaxEdge || thumbDecoder.PixelHeight > ImageService.ThumbnailMaxEdge)
                throw new InvalidOperationException($"Thumbnail dimensions were not bounded: {thumbDecoder.PixelWidth}x{thumbDecoder.PixelHeight}.");
        }
        var badPng = Path.Combine(root, "invalid-header.png");
        await File.WriteAllBytesAsync(badPng, new byte[24]);
        var badHeaderRejected = false;
        try { _ = ImageService.ReadPngDimensions(badPng); }
        catch (InvalidDataException) { badHeaderRejected = true; }
        if (!badHeaderRejected)
            throw new InvalidOperationException("ReadPngDimensions accepted an invalid PNG header.");
        File.Delete(badPng);
        if (large) await File.WriteAllBytesAsync(Path.Combine(root, "large-test.png"), image.ImagePng);
    }
}
