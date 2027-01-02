using static ClipFlow.Core.LocalizedStrings;
using static ClipFlow.Services.AsyncRead;
using ClipFlow.Core;
using Microsoft.UI.Dispatching;
using System.Runtime.InteropServices;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Streams;

namespace ClipFlow.Services;

public readonly record struct ClipboardCopyResult(bool Copied, uint? SequenceNumber = null, bool ClipboardChanged = false);

internal sealed class PreparedClipboardCopy(DataPackage data, string copyId)
{
    internal DataPackage Data { get; } = data;
    internal string CopyId { get; } = copyId;
}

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
    private CancellationTokenSource? _activeRead;
    private Task<ClipboardPrivacyResult>? _privacyRead;
    private uint _privacySequence;
    private readonly string _session = Guid.NewGuid().ToString("N");
    public event Action<string>? Notice;
#if DEBUG
    internal int CaptureGeneration => _generation;
    internal Func<string, bool, CancellationToken, Task<IStorageItem>>? StorageItemLoaderForTest { get; set; }
    internal TimeSpan FileCopyTimeoutForTest { get; set; } = TimeSpan.FromSeconds(8);
    internal Func<DataPackage, bool>? ClipboardWriterForTest { get; set; }
    internal Func<uint>? SequenceProviderForTest { get; set; }
    internal Func<string, uint, (bool Owned, uint Sequence)>? OwnershipCheckForTest { get; set; }
    internal Task StartPendingProbeForTest(Task<ClipboardPrivacyResult> pending)
    {
        _privacySequence = ClipboardPrivacy.GetClipboardSequenceNumber();
        _lastSequence = ~_privacySequence;
        _privacyRead = pending;
        return _active = ProcessAsync();
    }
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
            && Environment.GetEnvironmentVariable("CLIPFLOW_SELF_TEST") is "chrome-check" or "quick-paging-check" or "pan-check" or "preview-controls" or "close-without-tray")
            return;
#endif
        _lastSequence = ClipboardPrivacy.GetClipboardSequenceNumber();
        Clipboard.ContentChanged += OnChanged; _started = true;
    }
    public void SetEnabled(bool enabled)
    {
        if (_enabled == enabled) return;
        _enabled = enabled;
        InvalidateRead();
        _lastSequence = ClipboardPrivacy.GetClipboardSequenceNumber();
    }
    private void InvalidateRead()
    {
        _generation++;
        _pending = false;
        _debounce.Stop();
        _activeRead?.Cancel();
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
        _suspended = true;
        InvalidateRead();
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
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _activeRead = timeout;
        try
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            var (completed, read) = await RetryPolicy.TryRunAsync<ClipboardRead?>(async () =>
            {
                if (!IsCurrent()) return (true, null);
                try
                {
                    // Keep just one native probe in flight if a clipboard owner delays rendering.
                    if (_privacyRead is { IsCompleted: false } pending && _privacySequence != sequence)
                        await AwaitReadAsync(pending, timeout.Token);
                    if (!IsCurrent()) return (true, null);
                    if (_privacyRead is null || _privacyRead.IsCompleted)
                    {
                        _privacySequence = sequence;
                        _privacyRead = Task.Run(ClipboardPrivacy.Check);
                    }
                    var privacy = await AwaitReadAsync(_privacyRead, timeout.Token);
                    if (privacy == ClipboardPrivacyResult.Busy)
                    {
                        Trace("privacy-busy");
                        return (false, null);
                    }
                    if (privacy == ClipboardPrivacyResult.Excluded || !IsCurrent()) return (true, null);
                    return (true, await ReadAsync(timeout));
                }
                catch (Exception ex) when (IsTransient(ex)) { return (false, null); }
            }, timeout.Token);
            if (!completed) { Trace("read-busy"); return; }
            if (!IsCurrent()) return;
            if (read?.Capture is { } capture)
            {
                if (capture.EncodeImage is not null) timeout.CancelAfter(TimeSpan.FromSeconds(60));
                await _save(capture, IsCurrent, timeout.Token);
            }
            if (read?.Files is { } files)
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(120));
                await SaveStorageItemsAsync(files, IsCurrent, timeout.Token);
            }
            if (IsCurrent()) _lastSequence = sequence;
        }
        catch (OperationCanceledException) when (generation != _generation) { Trace("read-canceled"); }
        catch (OperationCanceledException) { Trace("read-timeout"); if (IsCurrent()) Notice?.Invoke(L("ClipboardTimeout")); }
        catch (Exception ex)
        {
            Trace($"read-error HRESULT={ex.HResult:X8} {ex.GetType().Name}");
            if (IsCurrent()) Notice?.Invoke(ex is InvalidDataException ? ex.Message : L("ClipboardReadFailed"));
        }
        finally
        {
            _activeRead = null;
            if (_pending && CanRecord) { _debounce.Stop(); _debounce.Start(); }
        }
    }

    private Task<ClipboardCapture> PrepareImageAsync(IRandomAccessStream stream, CancellationToken token, string? sourcePath = null) =>
        // The worker owns the stream even if the caller stops waiting before decoding finishes.
        AwaitReadAsync(Task.Run(async () =>
        {
            using (stream)
            {
                token.ThrowIfCancellationRequested();
                var capture = await _images.PrepareAsync(stream, token);
                return sourcePath is not null && Path.IsPathFullyQualified(sourcePath)
                    ? WithImageSource(capture, sourcePath, stream.Size) : capture;
            }
        }), token);

    private sealed record ClipboardRead(ClipboardCapture? Capture = null, IReadOnlyList<IStorageItem>? Files = null);

    private async Task<ClipboardRead?> ReadAsync(CancellationTokenSource deadlineSource)
    {
        var token = deadlineSource.Token;
        var view = Clipboard.GetContent();
        if (view.Properties.TryGetValue("ClipFlow.Session", out var value) && value as string == _session) return null;
        var hasBitmap = view.Contains(StandardDataFormats.Bitmap);
        var hasText = view.Contains(StandardDataFormats.Text);
        var hasWebLink = view.Contains(StandardDataFormats.WebLink);
        IReadOnlyList<IStorageItem>? files = null;
        if (view.Contains(StandardDataFormats.StorageItems))
        {
            try { files = await AwaitReadAsync(view.GetStorageItemsAsync().AsTask(token), token); }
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
                var reference = await AwaitReadAsync(view.GetBitmapAsync().AsTask(token), token);
                var stream = await AwaitReadAsync(reference.OpenReadAsync().AsTask(token), token);
                deadlineSource.CancelAfter(TimeSpan.FromSeconds(30));
                var capture = await PrepareImageAsync(stream, token);
                if (files is { Count: 1 } && files[0] is StorageFile source &&
                    IsImageFile(source) && Path.IsPathFullyQualified(source.Path))
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(TimeSpan.FromMilliseconds(500));
                    try
                    {
                        var properties = await AwaitReadAsync(source.GetBasicPropertiesAsync().AsTask(deadline.Token), deadline.Token);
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
                var png = await AwaitReadAsync(view.GetDataAsync("PNG").AsTask(token), token);
                var stream = png switch
                {
                    RandomAccessStreamReference reference => await AwaitReadAsync(reference.OpenReadAsync().AsTask(token), token),
                    IRandomAccessStream nativeStream => nativeStream,
                    _ => null
                };
                if (stream is not null)
                {
                    deadlineSource.CancelAfter(TimeSpan.FromSeconds(30));
                    return new ClipboardRead(await PrepareImageAsync(stream, token));
                }
            }
            catch (Exception ex) when ((hasText || hasWebLink) && ex is not OperationCanceledException && !IsTransient(ex))
            { bitmapFailure = ex; }
        }
        if (files is { Count: 1 }) return new ClipboardRead(Files: files);

        var text = hasText ? await AwaitReadAsync(view.GetTextAsync().AsTask(token), token) : null;
        if (string.IsNullOrEmpty(text) && hasWebLink)
            text = (await AwaitReadAsync(view.GetWebLinkAsync().AsTask(token), token)).OriginalString;
        var read = await AwaitReadAsync(CaptureTextAsync(text, token), token);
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
                token.ThrowIfCancellationRequested();
                if (!isCurrent()) return;
                var batch = await Task.WhenAll(references.Skip(index).Take(8).Select(ReadReferenceAsync));
                batch.CopyTo(items, index);
            }
            token.ThrowIfCancellationRequested();
            if (isCurrent()) await _save(new ClipboardCapture(ClipboardFormats.FromFiles(items)), isCurrent, token);

            async Task<FileReference> ReadReferenceAsync(IStorageItem item)
            {
                if (item is not StorageFile file) return new FileReference(item.Path, item.IsOfType(StorageItemTypes.Folder));
                if (metadataTimeout.IsCancellationRequested) return new FileReference(file.Path, false);
                try
                {
                    var size = await AwaitReadAsync(file.GetBasicPropertiesAsync().AsTask(metadataTimeout.Token), metadataTimeout.Token);
                    return new FileReference(file.Path, false, size.Size);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or OperationCanceledException)
                { return new FileReference(file.Path, false); }
            }
        }

        var failed = 0;
        string? singleError = null;
        foreach (var image in images)
        {
            if (!isCurrent()) return;
            token.ThrowIfCancellationRequested();
            using var imageTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            imageTimeout.CancelAfter(TimeSpan.FromSeconds(60));
            var imageToken = imageTimeout.Token;
            try
            {
                var path = image.Path;
                var stream = await AwaitReadAsync(image.OpenReadAsync().AsTask(imageToken), imageToken);
                var capture = await PrepareImageAsync(stream, imageToken, path);
                if (isCurrent()) await _save(capture, isCurrent, imageToken);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or COMException ||
                ex is OperationCanceledException && !token.IsCancellationRequested)
            {
                failed++;
                if (ex is InvalidDataException && singleError is null) singleError = ex.Message;
            }
        }
        if (failed > 0 && isCurrent()) Notice?.Invoke(failed == 1 && singleError is not null ? singleError : L("ImageFilesSkipped", failed));
    }

    private static ClipboardCapture WithImageSource(ClipboardCapture capture, string path, ulong size) =>
        capture with { Content = capture.Content with { Formats = new ClipboardFormats(Image: new ImageFileDetails(path, size)) } };

    private static bool IsImageFile(StorageFile file) => file.ContentType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true ||
        file.FileType.ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".tif" or ".tiff" or ".webp"
            or ".ico" or ".jxr" or ".heic" or ".heif" or ".avif" or ".svg" or ".dng";
    private static bool IsTransient(Exception ex) => ex.HResult is unchecked((int)0x800401D0) or unchecked((int)0x80070005) or unchecked((int)0x8000000A) or unchecked((int)0x80070578) or unchecked((int)0x80070020);
    private Task<IStorageItem> LoadStorageItemAsync(string path, bool isFolder, CancellationToken token)
    {
#if DEBUG
        if (StorageItemLoaderForTest is { } loader) return loader(path, isFolder, token);
#endif
        return isFolder
            ? LoadFolderAsync(path, token)
            : LoadFileAsync(path, token);

        static async Task<IStorageItem> LoadFolderAsync(string p, CancellationToken t) =>
            await StorageFolder.GetFolderFromPathAsync(p).AsTask(t);
        static async Task<IStorageItem> LoadFileAsync(string p, CancellationToken t) =>
            await StorageFile.GetFileFromPathAsync(p).AsTask(t);
    }

    private uint GetSequenceNumber()
    {
#if DEBUG
        if (SequenceProviderForTest is { } provider) return provider();
#endif
        return ClipboardPrivacy.GetClipboardSequenceNumber();
    }

    internal async Task<PreparedClipboardCopy?> PrepareCopyAsync(ClipboardRecord record, HistoryStore store,
        Func<bool>? requested = null, CancellationToken cancellationToken = default)
    {
        if (_disposed || _lifetime.IsCancellationRequested || cancellationToken.IsCancellationRequested)
            return null;

        var copyId = Guid.NewGuid().ToString("N");
        var data = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
        data.Properties["ClipFlow.Session"] = _session;
        // A custom clipboard format survives Flush even when DataPackage properties do not.
        data.SetData(CopyFormat, copyId);

        if (record.Kind == ContentKind.Image)
        {
            if (string.IsNullOrWhiteSpace(record.ImagePath)) throw new InvalidDataException(L("ImageUnavailable"));
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                var path = store.ResolveFile(record.ImagePath);
                var item = await AwaitReadAsync(LoadStorageItemAsync(path, isFolder: false, deadline.Token), deadline.Token);
                if (item is not StorageFile file) throw new InvalidDataException(L("ImageUnavailable"));
                if (_disposed || _lifetime.IsCancellationRequested || cancellationToken.IsCancellationRequested || requested?.Invoke() == false)
                    return null;
                data.SetBitmap(RandomAccessStreamReference.CreateFromFile(file));
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested || cancellationToken.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                or InvalidDataException or NotSupportedException or COMException or OperationCanceledException)
            {
                throw new InvalidDataException(L("ImageUnavailable"), ex);
            }
        }
        else if (record.Kind == ContentKind.Files)
        {
            if (record.HasCorruptedMetadata)
                throw new InvalidDataException(L("CorruptedFileRecord"));
            if (record.Formats?.Files is not { Count: > 0 } references)
                throw new InvalidDataException(L("FilePathsUnavailable"));

            var items = new List<IStorageItem>(references.Count);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
#if DEBUG
            deadline.CancelAfter(FileCopyTimeoutForTest);
#else
            deadline.CancelAfter(TimeSpan.FromSeconds(8));
#endif
            foreach (var reference in references)
            {
                if (_disposed || _lifetime.IsCancellationRequested || cancellationToken.IsCancellationRequested || requested?.Invoke() == false)
                    return null;
                try
                {
                    var item = await AwaitReadAsync(LoadStorageItemAsync(reference.Path, reference.IsFolder, deadline.Token), deadline.Token);
                    items.Add(item);
                }
                catch (OperationCanceledException) when (_lifetime.IsCancellationRequested || cancellationToken.IsCancellationRequested)
                {
                    return null;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or COMException or OperationCanceledException)
                {
                    throw new InvalidDataException(L("FileUnavailableCopy", reference.Name), ex);
                }
            }
            if (_disposed || _lifetime.IsCancellationRequested || cancellationToken.IsCancellationRequested || requested?.Invoke() == false)
                return null;
            data.SetStorageItems(items);
        }
        else
        {
            if (record.Text is not { Length: > 0 } text) throw new InvalidDataException(L("PlainTextUnavailable"));
            data.SetText(text);
        }
        return new PreparedClipboardCopy(data, copyId);
    }

    internal static PreparedClipboardCopy PrepareTransientText(string text)
    {
        var copyId = Guid.NewGuid().ToString("N");
        var data = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
        data.SetData(CopyFormat, copyId);
        data.SetText(text);
        return new PreparedClipboardCopy(data, copyId);
    }

    internal async Task<ClipboardCopyResult> WritePreparedCopyAsync(PreparedClipboardCopy prepared,
        Func<bool>? requested = null, CancellationToken cancellationToken = default)
    {
        if (_disposed || _lifetime.IsCancellationRequested || cancellationToken.IsCancellationRequested || requested?.Invoke() == false)
            return default;

        prepared.Data.Properties["ClipFlow.Session"] = _session;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        bool copied;
        try
        {
            (_, copied) = await RetryPolicy.TryRunAsync<bool>(() =>
            {
                if (_disposed || linked.IsCancellationRequested || requested?.Invoke() == false)
                    return Task.FromResult((true, false));
                try
                {
#if DEBUG
                    if (ClipboardWriterForTest is { } writer)
                    {
                        var ok = writer(prepared.Data);
                        return Task.FromResult((ok, ok));
                    }
#endif
                    var success = Clipboard.SetContentWithOptions(prepared.Data, new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false });
                    return Task.FromResult((success, success));
                }
                catch (Exception ex) when (IsTransient(ex)) { return Task.FromResult((false, false)); }
            }, linked.Token);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            return default;
        }
        if (!copied)
        {
            if (_disposed || linked.IsCancellationRequested || requested?.Invoke() == false) return default;
            throw new InvalidDataException(L("ClipboardStillBusy"));
        }

        var sequenceBeforeFlush = GetSequenceNumber();
#if DEBUG
        if (ClipboardWriterForTest is null)
#endif
        {
            try { Clipboard.Flush(); } catch (COMException) { Notice?.Invoke(L("ClipboardFlushFailed")); }
        }
        var (owned, sequence) = await ConfirmClipboardOwnershipAsync(prepared.CopyId, sequenceBeforeFlush);
        if (owned)
        {
            _lastSequence = sequence;
            return new ClipboardCopyResult(Copied: true, SequenceNumber: sequence, ClipboardChanged: false);
        }
        return new ClipboardCopyResult(Copied: true, SequenceNumber: null, ClipboardChanged: true);
    }

    private const string CopyFormat = "ClipFlow.CopyId.v1";

    private async Task<(bool Owned, uint Sequence)> ConfirmClipboardOwnershipAsync(string copyId, uint sequenceBeforeFlush)
    {
#if DEBUG
        if (OwnershipCheckForTest is { } check) return check(copyId, sequenceBeforeFlush);
        if (ClipboardWriterForTest is not null)
        {
            var current = GetSequenceNumber();
            return (current == sequenceBeforeFlush, current);
        }
#endif
        var sequence = GetSequenceNumber();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        try
        {
            var matches = await RetryPolicy.RunAsync(async () =>
            {
                if (GetSequenceNumber() != sequence) return false;
                var view = Clipboard.GetContent();
                if (!view.Contains(CopyFormat)) return false;
                var value = await AwaitReadAsync(view.GetDataAsync(CopyFormat).AsTask(deadline.Token), deadline.Token);
                if (value is string text) return text == copyId;

                // After Flush Windows exposes the custom string as a null-terminated UTF-16 stream.
                using var stream = value as IRandomAccessStream;
                if (stream is not { Size: 64 or 66 }) return false;
                var bytes = new byte[(int)stream.Size];
                await stream.AsStreamForRead().ReadExactlyAsync(bytes, deadline.Token);
                return System.Text.Encoding.Unicode.GetString(bytes).TrimEnd('\0') == copyId;
            }, IsTransient, deadline.Token);
            return (matches && sequence == GetSequenceNumber(), sequence);
        }
        catch (Exception ex) when (ex is COMException or OperationCanceledException or IOException || IsTransient(ex))
        {
            return (false, sequence);
        }
    }

    public async Task<ClipboardCopyResult> CopyAsync(ClipboardRecord record, HistoryStore store,
        Func<bool>? requested = null, CancellationToken cancellationToken = default)
    {
        var prepared = await PrepareCopyAsync(record, store, requested, cancellationToken);
        return prepared is null ? default : await WritePreparedCopyAsync(prepared, requested, cancellationToken);
    }
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        InvalidateRead();
        _lifetime.Cancel();
        if (_started) Clipboard.ContentChanged -= OnChanged;
    }
}
