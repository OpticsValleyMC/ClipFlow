using static ClipFlow.Core.LocalizedStrings;
using ClipFlow.Core;
using ClipFlow.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Windows.Input;

namespace ClipFlow.ViewModels;

public sealed class RecordViewModel : ObservableObject
{
    public ClipboardRecord Record { get; private set; }
    public Uri? WebLink { get; private set; }
    public ContentKind DisplayKind => WebLink is null ? Record.Kind : ContentKind.Link;
    public string Id => Record.Id;
    private readonly string? _query;
    private readonly string? _preparedPreview;
    internal bool IsPreview => _query is not null;
    public string SearchQuery => _query ?? _owner.Search;
    public string Preview
    {
        get
        {
            if (_preparedPreview is not null) return _preparedPreview;
            if (Record.Kind == ContentKind.Image) return L("ViewImage");
            if (Record.Text is not { Length: > 0 } text) return "";
            var match = SearchQuery.Length > 0 ? text.IndexOf(SearchQuery, StringComparison.OrdinalIgnoreCase) : -1;
            return TextPages.PreviewAround(text, match);
        }
    }
    public string CompactPreview => Record.Kind switch
    {
        ContentKind.Image => $"{KindLabel} · {ImageSizeLabel} · {Dimensions}",
        ContentKind.Files when Record.Formats?.Files is { Count: 1 } files => $"{files[0].Name} · {files[0].Describe()}",
        ContentKind.Files when Record.Formats?.Files is { Count: > 1 } files => $"{files[0].Name} · {L("FilesCount", files.Count)}",
        _ => Preview
    };
    private int _copyVersion;
    public bool IsCopied { get; private set; }
    public string CopyGlyph => IsCopied ? "\uE73E" : "\uE8C8";
    public string CopyLabel => IsCopied ? L("Copied") : L("CopyItem");
    internal async Task MarkCopiedAsync()
    {
        var version = ++_copyVersion;
        IsCopied = true; Raise(nameof(IsCopied)); Raise(nameof(CopyGlyph)); Raise(nameof(CopyLabel));
        await Task.Delay(1200);
        if (version != _copyVersion) return;
        IsCopied = false; Raise(nameof(IsCopied)); Raise(nameof(CopyGlyph)); Raise(nameof(CopyLabel));
    }
    public string DetailHint => DisplayKind switch
    {
        ContentKind.Image => L("ViewOriginalImage"),
        ContentKind.Text => L("FullTextHintFormat", Record.Text?.Length ?? 0),
        ContentKind.Files => L("FilesCount", Record.Formats?.Files?.Count ?? 0),
        _ => KindLabel
    };
    public string KindLabel => L(DisplayKind switch
    {
        ContentKind.Image => "Image",
        ContentKind.Files => "Files",
        ContentKind.Link => "WebLink",
        _ => "Text"
    });
    public string TypeGlyph => DisplayKind switch
    {
        ContentKind.Image => "\uEB9F",
        ContentKind.Files => "\uE8B7",
        ContentKind.Link => "\uE71B",
        _ => "\uE8FD"
    };
    public IEnumerable<FileCardItem> FilePreviews => Record.Formats?.Files?.Take(3).Select(file =>
        new FileCardItem(file.Name, file.Path, file.IsFolder ? "\uE8B7" : "\uE8A5", file.Describe())) ?? [];
    public sealed record FileCardItem(string Name, string Path, string Glyph, string Description);
    public Visibility FileVisibility => Record.Kind == ContentKind.Files ? Visibility.Visible : Visibility.Collapsed;
    public Visibility MoreFilesVisibility => Record.Formats?.Files?.Count > 3 ? Visibility.Visible : Visibility.Collapsed;
    public string MoreFiles => L("MoreFiles", Math.Max(0, (Record.Formats?.Files?.Count ?? 0) - 3));
    public string Timestamp => Record.CopiedAt.ToLocalTime().ToString(L("TimestampFormat"), LocalizedStrings.Culture);
    public string ShortDate => Record.CopiedAt.ToLocalTime().ToString("M", LocalizedStrings.Culture);
    public string Dimensions => L("DimensionsFormat", Record.Width, Record.Height);
    public string ImagePathLabel
    {
        get
        {
            if (Record.Kind != ContentKind.Image) return "";
            if (Record.Formats?.Image is { SourcePath: { } path, SourceBytes: not null }) return path;
            try { return Record.ImagePath is { } local ? _store.ResolveFile(local) : ""; }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException) { return ""; }
        }
    }
    private ulong? _legacyImageBytes;
    private string? _sizeRequestedFor;
    public string ImageSizeLabel
    {
        get
        {
            if (Record.Kind != ContentKind.Image) return "";
            var details = Record.Formats?.Image;
            var bytes = details?.SourceBytes ?? details?.LocalBytes ?? _legacyImageBytes;
            if (bytes is null && Record.ImagePath is { } path && _sizeRequestedFor != path)
            {
                _sizeRequestedFor = path;
                _ = ReadLegacyImageSizeAsync(path);
            }
            return bytes is { } size ? ClipboardFormats.FormatFileSize(size) : L("FileSizeUnknown");
        }
    }
    private async Task ReadLegacyImageSizeAsync(string path)
    {
        try
        {
            var length = await Task.Run(() => new FileInfo(_store.ResolveFile(path)).Length);
            if (Record.ImagePath != path) return;
            _legacyImageBytes = (ulong)length;
            Raise(nameof(ImageSizeLabel)); Raise(nameof(CompactPreview));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) { }
    }
    public string FavoriteGlyph => Record.IsFavorite ? "\uE735" : "\uE734";
    public string FavoriteLabel => Record.IsFavorite ? L("RemoveFavorite") : L("Favorite");
    public Visibility FavoriteVisibility => Record.IsFavorite ? Visibility.Visible : Visibility.Collapsed;
    private readonly MainViewModel _owner;
    public Visibility PinActionVisibility => Record.IsFavorite && _owner.IsFavoritesPage ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PinnedVisibility => Record.IsPinned && _owner.IsFavoritesPage ? Visibility.Visible : Visibility.Collapsed;
    public string PinLabel => Record.IsPinned ? L("Unpin") : L("PinFavorite");
    public string PinGlyph => Record.IsPinned ? "\uE77A" : "\uE718";
    public ICommand PinCommand { get; }
    public Visibility TextVisibility => Record.Kind == ContentKind.Image ? Visibility.Collapsed : Visibility.Visible;
    public Visibility CardTextVisibility => Record.Kind is ContentKind.Image or ContentKind.Files ? Visibility.Collapsed : Visibility.Visible;
    public Visibility ImageVisibility => Record.Kind == ContentKind.Image ? Visibility.Visible : Visibility.Collapsed;
    private bool _imageFailed;
    public Visibility ImageFailureVisibility => _imageFailed ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ImagePreviewVisibility => !_imageFailed ? Visibility.Visible : Visibility.Collapsed;
    private BitmapImage? _thumbnail;
    private readonly HistoryStore _store;
    public BitmapImage? Thumbnail
    {
        get
        {
            if (Record.Kind != ContentKind.Image || _imageFailed || _thumbnail is not null) return _thumbnail;
            try
            {
                var path = _store.ResolveFile(Record.ThumbnailPath ?? Record.ImagePath ?? "");
                if (!File.Exists(path)) { MarkImageFailed(); return null; }
                // Set only the longer axis; fixing both dimensions would distort the source aspect ratio.
                _thumbnail = new BitmapImage();
                if (Record.Width >= Record.Height) _thumbnail.DecodePixelWidth = Math.Clamp(Record.Width, 1, ImageService.ThumbnailMaxEdge);
                else _thumbnail.DecodePixelHeight = Math.Clamp(Record.Height, 1, ImageService.ThumbnailMaxEdge);
                _thumbnail.ImageFailed += (_, _) => MarkImageFailed();
                _thumbnail.UriSource = new Uri(path);
            }
            catch { MarkImageFailed(); }
            return _thumbnail;
        }
    }
    public ICommand CopyCommand { get; }
    public ICommand FavoriteCommand { get; }
    public ICommand DeleteCommand { get; }
    public ICommand DetailCommand { get; }
    public RecordViewModel(ClipboardRecord record, MainViewModel owner)
    {
        Record = record;
        if (record.Kind == ContentKind.Text) WebLink = ClipboardFormats.GetWebLink(record.Text);
        _owner = owner;
        _store = owner.Store;
        CopyCommand = new AsyncCommand(() => owner.CopyAsync(this), owner.ReportError);
        FavoriteCommand = new AsyncCommand(() => owner.FavoriteAsync(this), owner.ReportError);
        DeleteCommand = new AsyncCommand(() => owner.DeleteAsync(this), owner.ReportError);
        DetailCommand = new AsyncCommand(() => owner.ShowDetailAsync(this), owner.ReportError);
        PinCommand = new AsyncCommand(() => owner.PinAsync(this), owner.ReportError);
    }
    internal RecordViewModel(HistoryPreview preview, MainViewModel owner, string query) : this(preview.Metadata, owner)
    {
        _query = query;
        _preparedPreview = preview.Text;
        WebLink = preview.WebLink;
    }
    public void Update(ClipboardRecord record)
    {
        var previous = Record;
        var retryImage = record.Kind == ContentKind.Image && (record.ImagePath != previous.ImagePath ||
            record.ThumbnailPath != previous.ThumbnailPath || (_imageFailed && record.CopiedAt != previous.CopiedAt));
        Record = record;
        if (record.Kind == ContentKind.Image &&
            (record.Formats?.Image != previous.Formats?.Image || record.ImagePath != previous.ImagePath))
        {
            if (record.ImagePath != previous.ImagePath) { _legacyImageBytes = null; _sizeRequestedFor = null; }
            Raise(nameof(ImagePathLabel)); Raise(nameof(ImageSizeLabel)); Raise(nameof(CompactPreview));
        }
        if (retryImage)
        {
            _imageFailed = false; _thumbnail = null;
            Raise(nameof(Thumbnail)); Raise(nameof(ImageFailureVisibility)); Raise(nameof(ImagePreviewVisibility));
        }
        if (record.CopiedAt != previous.CopiedAt) { Raise(nameof(Timestamp)); Raise(nameof(ShortDate)); }
        if (record.IsFavorite != previous.IsFavorite)
        {
            Raise(nameof(FavoriteGlyph)); Raise(nameof(FavoriteLabel)); Raise(nameof(FavoriteVisibility)); Raise(nameof(PinActionVisibility));
        }
        if (record.IsPinned != previous.IsPinned)
        {
            Raise(nameof(PinLabel)); Raise(nameof(PinGlyph)); Raise(nameof(PinnedVisibility));
        }
        if (record.Kind == ContentKind.Files && !SameFiles(record.Formats?.Files, previous.Formats?.Files))
        {
            Raise(nameof(FilePreviews)); Raise(nameof(CompactPreview)); Raise(nameof(DetailHint)); Raise(nameof(MoreFiles)); Raise(nameof(MoreFilesVisibility));
        }
        if (record.Text != previous.Text)
        {
            if (record.Kind == ContentKind.Text)
            {
                WebLink = ClipboardFormats.GetWebLink(record.Text);
                Raise(nameof(KindLabel)); Raise(nameof(TypeGlyph));
            }
            Raise(nameof(Preview)); Raise(nameof(CompactPreview)); Raise(nameof(DetailHint));
        }
    }
    private static bool SameFiles(IReadOnlyList<FileReference>? left, IReadOnlyList<FileReference>? right) =>
        ReferenceEquals(left, right) || left is not null && right is not null && left.SequenceEqual(right);
    public void RefreshPage() { Raise(nameof(PinActionVisibility)); Raise(nameof(PinnedVisibility)); Raise(nameof(Preview)); Raise(nameof(CompactPreview)); Raise(nameof(SearchQuery)); }
    internal void RefreshLanguage()
    {
        foreach (var property in new[] { nameof(Preview), nameof(CompactPreview), nameof(FilePreviews), nameof(MoreFiles), nameof(CopyLabel), nameof(DetailHint), nameof(KindLabel),
            nameof(Timestamp), nameof(ShortDate), nameof(Dimensions), nameof(ImageSizeLabel), nameof(FavoriteLabel), nameof(PinLabel) }) Raise(property);
    }
    public void MarkImageFailed()
    {
        _imageFailed = true; Raise(nameof(ImageFailureVisibility)); Raise(nameof(ImagePreviewVisibility));
    }
}
