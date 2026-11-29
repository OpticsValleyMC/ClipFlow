using static ClipFlow.Core.LocalizedStrings;
using ClipFlow.Core;
using Microsoft.UI.Dispatching;
using System.Runtime.InteropServices;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Streams;

namespace ClipFlow.Services;

// One active read, one coalesced pending event, and a sequence check before persistence.
public sealed class ClipboardService : IDisposable
{
    private readonly DispatcherQueue _dispatcher;
    private readonly DispatcherQueueTimer _debounce;
    private readonly ImageService _images = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Func<ClipboardCapture, Func<bool>, CancellationToken, Task> _save;
    private bool _enabled, _pending, _suspended, _disposed, _started;
    private int _generation;
    private uint _lastSequence;
    private Task _active = Task.CompletedTask;
    private Task<ClipboardPrivacyResult>? _privacyRead;
    private uint _privacySequence;
    private readonly string _session = Guid.NewGuid().ToString("N");
    public event Action<string>? Notice;
#if DEBUG
    internal int CaptureGeneration => _generation;
#endif
    internal ClipboardService(DispatcherQueue dispatcher, Func<ClipboardCapture, Func<bool>, CancellationToken, Task> save)
    {
        _dispatcher = dispatcher; _save = save;
        _debounce = dispatcher.CreateTimer();
        _debounce.Interval = TimeSpan.FromMilliseconds(100);
        _debounce.IsRepeating = false;
        _debounce.Tick += (_, _) => { if (_active.IsCompleted && _pending && CanRecord) _active = ProcessAsync(); };
    }
    private bool CanRecord => _enabled && !_suspended && !_disposed;
    [System.Diagnostics.Conditional("DEBUG")]
    private static void Trace(string message)
    {
#if DEBUG
        var root = Environment.GetEnvironmentVariable("CLIPFLOW_TEST_DATA_ROOT");
        if (root is null) return;
        try { File.AppendAllText(Path.Combine(root, "clipboard-trace.txt"), $"{DateTimeOffset.Now:O} {message}\n"); } catch { }
#endif
    }
    public void Start(bool enabled)
    {
        if (_started) return;
        _enabled = enabled;
#if DEBUG
        if (Environment.GetEnvironmentVariable("CLIPFLOW_TEST_DATA_ROOT") is not null
            && Environment.GetEnvironmentVariable("CLIPFLOW_SELF_TEST") is "chrome-check" or "quick-paging-check" or "pan-check" or "preview-controls")
            return;
#endif
        _lastSequence = ClipboardPrivacy.GetClipboardSequenceNumber();
        Clipboard.ContentChanged += OnChanged; _started = true;
    }
    public void SetEnabled(bool enabled)
    {
        if (_enabled == enabled) return;
        _enabled = enabled; _generation++; _pending = false; _debounce.Stop();
        _lastSequence = ClipboardPrivacy.GetClipboardSequenceNumber();
    }
    private void OnChanged(object? sender, object e) => _dispatcher.TryEnqueue(() =>
    {
        Trace($"event seq={ClipboardPrivacy.GetClipboardSequenceNumber()} enabled={CanRecord} active={_active.IsCompleted}");
        if (!CanRecord) return;
        _pending = true;
        _debounce.Stop(); _debounce.Start();
    });
    public async Task SuspendAndDrainAsync()
    {
        _suspended = true; _generation++; _pending = false; _debounce.Stop();
        await _active;
    }
    public void Resume()
    {
        _lastSequence = ClipboardPrivacy.GetClipboardSequenceNumber();
        _suspended = false;
    }
    private async Task ProcessAsync()
    {
        _pending = false;
        var sequence = ClipboardPrivacy.GetClipboardSequenceNumber();
        var generation = _generation;
        bool IsCurrent() => CanRecord && generation == _generation && sequence == ClipboardPrivacy.GetClipboardSequenceNumber();
        Trace($"read seq={sequence} last={_lastSequence} generation={generation}");
        if (sequence == _lastSequence || !CanRecord) return;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            var (completed, read) = await RetryPolicy.TryRunAsync<ClipboardRead?>(async () =>
            {
                if (!IsCurrent()) return (true, null);
                try
                {
                    // Keep just one native probe in flight if a clipboard owner delays rendering.
                    if (_privacyRead is { IsCompleted: false } pending && _privacySequence != sequence)
                        await pending.WaitAsync(timeout.Token);
                    if (!IsCurrent()) return (true, null);
                    if (_privacyRead is null || _privacyRead.IsCompleted)
                    {
                        _privacySequence = sequence;
                        _privacyRead = Task.Run(ClipboardPrivacy.Check);
                    }
                    var privacy = await _privacyRead.WaitAsync(timeout.Token);
                    if (privacy == ClipboardPrivacyResult.Busy)
                    {
                        Trace("privacy-busy");
                        return (false, null);
                    }
                    if (privacy == ClipboardPrivacyResult.Excluded || !IsCurrent()) return (true, null);
                    return (true, await ReadAsync(timeout.Token));
                }
                catch (Exception ex) when (IsTransient(ex)) { return (false, null); }
            }, timeout.Token);
            if (!completed) { Trace("read-busy"); return; }
            if (!IsCurrent()) return;
            if (read?.Capture is { } capture) await _save(capture, IsCurrent, timeout.Token);
            if (read?.Files is { } files)
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                await SaveStorageItemsAsync(files, IsCurrent, timeout.Token);
            }
            if (IsCurrent()) _lastSequence = sequence;
        }
        catch (OperationCanceledException) { Trace("read-timeout"); if (!_disposed && CanRecord) Notice?.Invoke(L("ClipboardTimeout")); }
        catch (Exception ex)
        {
            Trace($"read-error HRESULT={ex.HResult:X8} {ex.GetType().Name}");
            if (!_disposed) Notice?.Invoke(ex is InvalidDataException ? ex.Message : L("ClipboardReadFailed"));
        }
        finally
        {
            if (_pending && CanRecord) { _debounce.Stop(); _debounce.Start(); }
        }
    }
    private sealed record ClipboardRead(ClipboardCapture? Capture = null, IReadOnlyList<IStorageItem>? Files = null);

    private async Task<ClipboardRead?> ReadAsync(CancellationToken token)
    {
        var view = Clipboard.GetContent();
        if (view.Properties.TryGetValue("ClipFlow.Session", out var value) && value as string == _session) return null;
        var hasBitmap = view.Contains(StandardDataFormats.Bitmap);
        var hasText = view.Contains(StandardDataFormats.Text);
        var hasWebLink = view.Contains(StandardDataFormats.WebLink);
        IReadOnlyList<IStorageItem>? files = null;
        if (view.Contains(StandardDataFormats.StorageItems))
        {
            try { files = await view.GetStorageItemsAsync().AsTask(token); }
            catch (Exception ex) when (hasBitmap && ex is not OperationCanceledException && !IsTransient(ex))
            { /* A shared bitmap can be valid even if its optional storage item is no longer available. */ }
        }
        if (files?.Count > ClipboardFormats.MaxFiles) throw new InvalidDataException(L("TooManyFiles", ClipboardFormats.MaxFiles));
        // For a selection, keep every item and classify the files individually.
        if (files is { Count: > 1 }) return new ClipboardRead(Files: files);
        var pngAvailable = view.Contains("PNG");
        Exception? bitmapFailure = null;
        if (hasBitmap)
        {
            // Screenshot tools can also advertise a temporary file. Keep the actual bitmap.
            try
            {
                var reference = await view.GetBitmapAsync().AsTask(token);
                using var stream = await reference.OpenReadAsync().AsTask(token);
                var capture = await Task.Run(() => _images.PrepareAsync(stream, token), token);
                if (files is { Count: 1 } && files[0] is StorageFile source &&
                    IsImageFile(source) && Path.IsPathFullyQualified(source.Path))
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(TimeSpan.FromMilliseconds(500));
                    try
                    {
                        var properties = await source.GetBasicPropertiesAsync().AsTask(deadline.Token).WaitAsync(deadline.Token);
                        capture = WithImageSource(capture, source.Path, properties.Size);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException
                        || ex is OperationCanceledException && !token.IsCancellationRequested) { }
                }
                return new ClipboardRead(capture);
            }
            catch (Exception ex) when ((files is { Count: 1 } || hasText || hasWebLink || pngAvailable)
                && ex is not OperationCanceledException && !IsTransient(ex))
            {
                bitmapFailure = ex;
            }
        }
        if (files is not { Count: > 0 } && pngAvailable)
        {
            // Some browser clipboard providers publish a PNG stream without a bitmap.
            try
            {
                var png = await view.GetDataAsync("PNG").AsTask(token);
                using var stream = png switch
                {
                    RandomAccessStreamReference reference => await reference.OpenReadAsync().AsTask(token),
                    IRandomAccessStream nativeStream => nativeStream,
                    _ => null
                };
                if (stream is not null)
                    return new ClipboardRead(await Task.Run(() => _images.PrepareAsync(stream, token), token));
            }
            catch (Exception ex) when ((hasText || hasWebLink) && ex is not OperationCanceledException && !IsTransient(ex))
            { bitmapFailure = ex; }
        }
        if (files is { Count: 1 }) return new ClipboardRead(Files: files);

        var text = hasText ? await view.GetTextAsync().AsTask(token) : null;
        if (string.IsNullOrEmpty(text) && hasWebLink)
            text = (await view.GetWebLinkAsync().AsTask(token)).OriginalString;
        var read = await CaptureTextAsync(text, token);
        if (read is null && bitmapFailure is not null) throw bitmapFailure;
        return read;
    }

    private static Task<ClipboardRead?> CaptureTextAsync(string? text, CancellationToken token) =>
        Task.Run(() =>
        {
            var content = ClipboardFormats.FromText(text);
            return content is null ? null : new ClipboardRead(new ClipboardCapture(content));
        }, token);

    private async Task SaveStorageItemsAsync(IReadOnlyList<IStorageItem> files, Func<bool> isCurrent, CancellationToken token)
    {
        var images = files.OfType<StorageFile>().Where(IsImageFile).ToArray();
        var references = files.Where(item => item is not StorageFile file || !IsImageFile(file)).ToArray();
        if (references.Length > 0)
        {
            using var metadataTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            metadataTimeout.CancelAfter(TimeSpan.FromMilliseconds(900));
            var items = new FileReference[references.Length];
            for (var index = 0; index < items.Length; index += 8)
            {
                if (!isCurrent()) return;
                var batch = await Task.WhenAll(references.Skip(index).Take(8).Select(ReadReferenceAsync));
                batch.CopyTo(items, index);
            }
            if (isCurrent()) await _save(new ClipboardCapture(ClipboardFormats.FromFiles(items)), isCurrent, token);

            async Task<FileReference> ReadReferenceAsync(IStorageItem item)
            {
                if (item is not StorageFile file) return new FileReference(item.Path, item.IsOfType(StorageItemTypes.Folder));
                if (metadataTimeout.IsCancellationRequested) return new FileReference(file.Path, false);
                try
                {
                    var size = await file.GetBasicPropertiesAsync().AsTask(metadataTimeout.Token).WaitAsync(metadataTimeout.Token);
                    return new FileReference(file.Path, false, size.Size);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or OperationCanceledException)
                { return new FileReference(file.Path, false); }
            }
        }

        var failed = 0;
        foreach (var image in images)
        {
            if (!isCurrent()) return;
            token.ThrowIfCancellationRequested();
            using var imageTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            imageTimeout.CancelAfter(TimeSpan.FromSeconds(4));
            var imageToken = imageTimeout.Token;
            try
            {
                using var stream = await image.OpenReadAsync().AsTask(imageToken).WaitAsync(imageToken);
                var capture = await Task.Run(() => _images.PrepareAsync(stream, imageToken), imageToken);
                if (Path.IsPathFullyQualified(image.Path)) capture = WithImageSource(capture, image.Path, stream.Size);
                if (isCurrent()) await _save(capture, isCurrent, imageToken);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or COMException ||
                ex is OperationCanceledException && !token.IsCancellationRequested)
            { failed++; }
        }
        if (failed > 0 && isCurrent()) Notice?.Invoke(L("ImageFilesSkipped", failed));
    }

    private static ClipboardCapture WithImageSource(ClipboardCapture capture, string path, ulong size) =>
        capture with { Content = capture.Content with { Formats = new ClipboardFormats(Image: new ImageFileDetails(path, size)) } };

    private static bool IsImageFile(StorageFile file) => file.ContentType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true ||
        file.FileType.ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".tif" or ".tiff" or ".webp"
            or ".ico" or ".jxr" or ".heic" or ".heif" or ".avif" or ".svg" or ".dng";
    private static bool IsTransient(Exception ex) => ex.HResult is unchecked((int)0x800401D0) or unchecked((int)0x80070005) or unchecked((int)0x8000000A) or unchecked((int)0x80070578) or unchecked((int)0x80070020);
    public async Task<bool> CopyAsync(ClipboardRecord record, HistoryStore store, Func<bool>? requested = null)
    {
        var data = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
        data.Properties["ClipFlow.Session"] = _session;
        if (record.Kind == ContentKind.Image)
        {
            var file = await StorageFile.GetFileFromPathAsync(store.ResolveFile(record.ImagePath ?? ""));
            data.SetBitmap(RandomAccessStreamReference.CreateFromFile(file));
        }
        else if (record.Kind == ContentKind.Files)
        {
            if (record.Formats?.Files is not { Count: > 0 } references)
                throw new InvalidDataException(L("FilePathsUnavailable"));

            var items = new List<IStorageItem>(references.Count);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(8));
            foreach (var reference in references)
            {
                if (requested?.Invoke() == false) return false;
                try
                {
                    IStorageItem item = reference.IsFolder
                        ? await StorageFolder.GetFolderFromPathAsync(reference.Path).AsTask(deadline.Token)
                        : await StorageFile.GetFileFromPathAsync(reference.Path).AsTask(deadline.Token);
                    items.Add(item);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or COMException
                    || ex is OperationCanceledException && !_lifetime.IsCancellationRequested)
                {
                    throw new InvalidDataException(L("FileUnavailableCopy", reference.Name), ex);
                }
            }
            data.SetStorageItems(items);
        }
        else
        {
            if (record.Text is not { Length: > 0 } text) throw new InvalidDataException(L("PlainTextUnavailable"));
            data.SetText(text);
        }
        var (_, copied) = await RetryPolicy.TryRunAsync<bool>(() =>
        {
            if (requested?.Invoke() == false) return Task.FromResult((true, false));
            try
            {
                var success = Clipboard.SetContentWithOptions(data, new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false });
                return Task.FromResult((success, success));
            }
            catch (Exception ex) when (IsTransient(ex)) { return Task.FromResult((false, false)); }
        }, _lifetime.Token);
        if (!copied)
        {
            if (requested?.Invoke() == false) return false;
            throw new InvalidDataException(L("ClipboardStillBusy"));
        }
        _lastSequence = ClipboardPrivacy.GetClipboardSequenceNumber();
        try { Clipboard.Flush(); } catch (COMException) { Notice?.Invoke(L("ClipboardFlushFailed")); }
        return true;
    }
    public void Dispose()
    {
        _disposed = true; _generation++; _debounce.Stop(); _lifetime.Cancel();
        if (_started) Clipboard.ContentChanged -= OnChanged;
    }
}
