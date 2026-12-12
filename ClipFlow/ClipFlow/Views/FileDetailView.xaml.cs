using ClipFlow.Core;
using ClipFlow.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage;
using FileAttributes = System.IO.FileAttributes;
using static ClipFlow.Core.LocalizedStrings;
using static ClipFlow.Services.AsyncRead;

namespace ClipFlow.Views;

public sealed partial class FileDetailView : UserControl
{
    private readonly FileDetailRow[] _rows;
    private CancellationTokenSource? _lookup;
    private static readonly SemaphoreSlim FolderWorkers = new(4, 4);

    internal FileDetailView(IReadOnlyList<FileReference> references)
    {
        InitializeComponent();
        _rows = references.Select(file => new FileDetailRow(file)).ToArray();
        ItemCount.Text = L("FilesCount", _rows.Length);
        FileList.ItemsSource = _rows;
        Loaded += async (_, _) =>
        {
            if (_lookup is not null) return;
            _lookup = new CancellationTokenSource();
            await ReadSizesAsync(_lookup.Token);
        };
        Unloaded += (_, _) =>
        {
            _lookup?.Cancel();
            _lookup?.Dispose();
            _lookup = null;
        };
    }

    private async void MeasureFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: FileDetailRow row } && _lookup is not null)
            await row.MeasureAsync(MeasureFolderAsync, _lookup.Token, TimeSpan.FromSeconds(3));
    }

    private static async Task<ulong> MeasureFolderAsync(string path, CancellationToken token)
    {
        // A network filesystem can block inside enumeration after cancellation.
        await FolderWorkers.WaitAsync(token).ConfigureAwait(false);
        try { return await Task.Run(() => MeasureFolder(path, token), token).ConfigureAwait(false); }
        finally { FolderWorkers.Release(); }
    }

    private static ulong MeasureFolder(string path, CancellationToken token)
    {
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(path));
        var visited = 0;
        ulong bytes = 0;
        while (pending.TryPop(out var folder))
        {
            token.ThrowIfCancellationRequested();
            if ((folder.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException();
            foreach (var item in folder.EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                if (++visited > 25_000 || (item.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException();
                if (item is DirectoryInfo directory) pending.Push(directory);
                else if (item is FileInfo file) bytes += (ulong)file.Length;
            }
        }
        return bytes;
    }

    private async Task ReadSizesAsync(CancellationToken token)
    {
        foreach (var batch in _rows.Chunk(4))
        {
            if (token.IsCancellationRequested) return;
            await Task.WhenAll(batch.Select(row => row.ReadMetadataAsync(token)));
        }
    }
}

public sealed class FileDetailRow : ObservableObject
{
    private readonly FileReference _file;
    private string _metadata;
    private bool _canMeasure = true;
    private bool _measurementRequested;
    public bool CanMeasure { get => _canMeasure; private set => Set(ref _canMeasure, value); }

    internal FileDetailRow(FileReference file)
    {
        _file = file;
        _metadata = file.Describe();
    }

    public string Name => _file.Name;
    public string Path => _file.Path;
    public string Glyph => _file.IsFolder ? "\uE8B7" : "\uE8A5";
    public Visibility FolderActionVisibility => _file.IsFolder ? Visibility.Visible : Visibility.Collapsed;
    public string Metadata { get => _metadata; private set => Set(ref _metadata, value); }
    private void SetFolderSizeStatus(string status) => Metadata = $"{_file.TypeLabel} · {status}";

    internal async Task MeasureAsync(Func<string, CancellationToken, Task<ulong>> measure, CancellationToken closed, TimeSpan timeout)
    {
        if (!CanMeasure || closed.IsCancellationRequested) return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(closed);
        deadline.CancelAfter(timeout);
        CanMeasure = false;
        _measurementRequested = true;
        SetFolderSizeStatus(L("MeasuringFolder"));
        try
        {
            var task = measure(Path, deadline.Token);
            var size = await AwaitReadAsync(task, deadline.Token);
            if (!closed.IsCancellationRequested) SetFolderSizeStatus(ClipboardFormats.FormatFileSize(size));
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            SetFolderSizeStatus(L("FileSizeUnknown"));
        }
        finally { CanMeasure = true; }
    }

    internal async Task ReadMetadataAsync(CancellationToken closed)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(closed);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            if (_file.IsFolder)
                await AwaitReadAsync(StorageFolder.GetFolderFromPathAsync(Path).AsTask(timeout.Token), timeout.Token);
            else
            {
                var file = await AwaitReadAsync(StorageFile.GetFileFromPathAsync(Path).AsTask(timeout.Token), timeout.Token);
                var properties = await AwaitReadAsync(file.GetBasicPropertiesAsync().AsTask(timeout.Token), timeout.Token);
                if (!closed.IsCancellationRequested) Metadata = _file.Describe(properties.Size);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            if (!closed.IsCancellationRequested && !_measurementRequested) Metadata = $"{_file.Describe()} · {L("FileUnavailable")}";
        }
    }

}
