using ClipFlow.Core;
using ClipFlow.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage;
using FileAttributes = System.IO.FileAttributes;
using static ClipFlow.Core.LocalizedStrings;

namespace ClipFlow.Views;

public sealed partial class FileDetailView : UserControl
{
    private readonly FileDetailRow[] _rows;
    private CancellationTokenSource? _lookup;
    private CancellationTokenSource? _folderLookup;
    private Task<ulong>? _folderMeasurement;

    internal FileDetailView(IReadOnlyList<FileReference> references)
    {
        InitializeComponent();
        _rows = references.Select(file => new FileDetailRow(file)).ToArray();
        ItemCount.Text = L("FilesCount", _rows.Length);
        FileList.ItemsSource = _rows;
        Loaded += async (_, _) => await ReadSizesAsync();
        Unloaded += (_, _) => { _lookup?.Cancel(); _folderLookup?.Cancel(); };
    }

    private async void MeasureFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: FileDetailRow row } button ||
            _folderLookup is not null || _folderMeasurement is { IsCompleted: false }) return;

        using var lookup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        _folderLookup = lookup;
        var token = lookup.Token;
        button.IsEnabled = false;
        row.SetFolderSizeStatus(L("MeasuringFolder"));
        try
        {
            _folderMeasurement = Task.Run(() => MeasureFolder(row.Path, token), token);
            var size = await _folderMeasurement.WaitAsync(token);
            if (IsLoaded) row.SetFolderSizeStatus(ClipboardFormats.FormatFileSize(size));
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (IsLoaded) row.SetFolderSizeStatus(L("FileSizeUnknown"));
        }
        finally
        {
            button.IsEnabled = true;
            _folderLookup = null;
        }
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

    private async Task ReadSizesAsync()
    {
        if (_lookup is not null) return;
        using var lookup = new CancellationTokenSource();
        _lookup = lookup;
        try
        {
            foreach (var batch in _rows.Chunk(4))
            {
                if (lookup.IsCancellationRequested) return;
                await Task.WhenAll(batch.Select(row => row.ReadMetadataAsync(lookup.Token)));
            }
        }
        finally { _lookup = null; }
    }
}

public sealed class FileDetailRow : ObservableObject
{
    private readonly FileReference _file;
    private string _metadata;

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
    internal void SetFolderSizeStatus(string status) => Metadata = $"{_file.TypeLabel} · {status}";

    internal async Task ReadMetadataAsync(CancellationToken closed)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(closed);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            if (_file.IsFolder)
                await StorageFolder.GetFolderFromPathAsync(Path).AsTask(timeout.Token).WaitAsync(timeout.Token);
            else
            {
                var file = await StorageFile.GetFileFromPathAsync(Path).AsTask(timeout.Token).WaitAsync(timeout.Token);
                var properties = await file.GetBasicPropertiesAsync().AsTask(timeout.Token).WaitAsync(timeout.Token);
                if (!closed.IsCancellationRequested) Metadata = _file.Describe(properties.Size);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            if (!closed.IsCancellationRequested) Metadata = $"{_file.Describe()} · {L("FileUnavailable")}";
        }
    }

}
