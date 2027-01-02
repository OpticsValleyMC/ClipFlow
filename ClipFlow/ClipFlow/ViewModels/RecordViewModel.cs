using static ClipFlow.Core.LocalizedStrings;
using ClipFlow.Core;
using ClipFlow.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Windows.Input;

namespace ClipFlow.ViewModels;

public sealed class RecordViewModel : ObservableObject
{
    public ClipboardRecord Record { get; private set; }
    public Uri? WebLink { get; private set; }
    public string Id => Record.Id;
    private readonly string? _query;
    private readonly string? _preparedPreview;
    private string? _basePreview;
    private int _textLength;
    internal bool IsPreview => _query is not null;
    internal bool IsSortTextTruncated => Record.Kind == ContentKind.Text && Record.Text is null && _textLength > TextPreview.Limit && _basePreview is { Length: >= TextPreview.Limit } preview && preview[^1] == '…';
    internal string? SortText
    {
        get
        {
            if (Record.Kind == ContentKind.Image) return null;
            if (IsSortTextTruncated && _basePreview is { Length: > 0 } preview && preview[^1] == '…')
                return preview[..^1];
            return HistoryOrdering.ContentName(Record, Record.Text ?? _basePreview);
        }
    }
    internal string? ContentSortBucketKey => Record.Kind == ContentKind.Image ? null : HistoryOrdering.GetContentSortBucketKey(SortText);
    internal bool HasDamagedFileReferences => Record.Kind == ContentKind.Files && !IsPreview
        && (Record.HasCorruptedMetadata || Record.Formats?.Files is not { Count: > 0 });
    public bool CanCopy => !HasDamagedFileReferences;
    public string SearchQuery => _query ?? _owner.AppliedSearch;
    public string Preview
    {
        get
        {
            if (Record.Kind == ContentKind.Image) return L("ViewImage");
            var preview = _preparedPreview ?? _owner.SearchPreview(Id) ?? _basePreview;
            return string.IsNullOrWhiteSpace(preview) ? L("WhitespaceText") : preview;
        }
    }
    public string CompactPreview => Record.Kind switch
    {
        ContentKind.Image when Record.Width > 0 && Record.Height > 0 => L("CompactImageFormat", Record.Width, Record.Height, ImageSizeLabel),
        ContentKind.Image => ImageSizeLabel,
        ContentKind.Files when HasDamagedFileReferences => L("CorruptedFileHint"),
        ContentKind.Files when Record.Formats?.Files is { Count: 1 } files => $"{files[0].Name} · {files[0].Describe()}",
        ContentKind.Files when Record.Formats?.Files is { Count: > 1 } files => $"{files[0].Name} · {L("FilesCount", files.Count)}",
        _ => Preview.ReplaceLineEndings(" ")
    };
    public AlignmentY ThumbnailAlignment => Record.Height > Record.Width ? AlignmentY.Top : AlignmentY.Center;
    public string? ImageFileName => Path.GetFileName(Record.Formats?.Image?.SourcePath);
    public string CompactImageFileSuffix => ImageFileName is { Length: > 0 } name ? "\u2002" + name : "";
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
    public string DetailHint => WebLink is not null ? KindLabel : Record.Kind switch
    {
        ContentKind.Image => L("ViewOriginalImage"),
        ContentKind.Text => L("FullTextHintFormat", _textLength),
        ContentKind.Files when HasDamagedFileReferences => L("CorruptedFileHint"),
        ContentKind.Files => L("FilesCount", Record.Formats?.Files?.Count ?? 0),
        _ => KindLabel
    };
    public string KindLabel => L(WebLink is not null ? "WebLink" : Record.Kind switch
    {
        ContentKind.Image => "Image",
        ContentKind.Files => "Files",
        _ => "Text"
    });
    public string TypeGlyph => WebLink is not null ? "\uE71B" : Record.Kind switch
    {
        ContentKind.Image => "\uEB9F",
        ContentKind.Files => "\uE8B7",
        _ => "\uE8FD"
    };
    public IEnumerable<FileCardItem> FilePreviews => Record.Formats?.Files?.Take(3).Select(file =>
        new FileCardItem(file.Name, file.Path, file.IsFolder ? "\uE8B7" : "\uE8A5", file.Describe())) ?? [];
    public sealed record FileCardItem(string Name, string Path, string Glyph, string Description);
    public Visibility FileVisibility => Record.Kind == ContentKind.Files ? Visibility.Visible : Visibility.Collapsed;
    public Visibility MoreFilesVisibility => Record.Formats?.Files?.Count > 3 ? Visibility.Visible : Visibility.Collapsed;
    public string MoreFiles => L("MoreFiles", Math.Max(0, (Record.Formats?.Files?.Count ?? 0) - 3));
    public string Timestamp => Record.CopiedAt.ToLocalTime().ToString(L("TimestampFormat"), LocalizedStrings.Culture);
    public string ShortDate
    {
        get
        {
            var local = Record.CopiedAt.ToLocalTime();
            return local.ToString(local.Date == DateTime.Today ? "HH:mm" : "M", LocalizedStrings.Culture);
        }
    }
    internal void RefreshDate() => Raise(nameof(ShortDate));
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
    private int _thumbnailUsers;
    private int _thumbnailShortEdge;
    private int _thumbnailVersion;
    private readonly HistoryStore _store;
    public BitmapImage? Thumbnail { get; private set; }

    internal void AcquireThumbnail(int shortEdgePixels)
    {
        if (++_thumbnailUsers > 1)
        {
            if (shortEdgePixels <= _thumbnailShortEdge) return;
            // A larger view may attach before the compact row has unloaded.
            ClearThumbnail();
        }
        _thumbnailShortEdge = shortEdgePixels;
        if (!_imageFailed) _ = LoadThumbnailAsync();
    }

    internal void ReleaseThumbnail()
    {
        if (_thumbnailUsers > 0 && --_thumbnailUsers == 0) ClearThumbnail();
    }

    private void ClearThumbnail()
    {
        _thumbnailVersion++;
        if (Thumbnail is not { } bitmap) return;
        bitmap.ImageFailed -= ThumbnailFailed;
        Thumbnail = null;
        Raise(nameof(Thumbnail));
    }

    private async Task LoadThumbnailAsync()
    {
        var version = _thumbnailVersion;
        try
        {
            var path = _store.ResolveFile(Record.ThumbnailPath ?? Record.ImagePath ?? throw new InvalidDataException());
            var (width, height) = (Record.Width, Record.Height);
            if (width <= 0 || height <= 0)
            {
                (width, height) = await Task.Run(() => ImageService.ReadPngDimensions(path));
                // The last card may have scrolled away, or the record may have been repaired.
                if (version != _thumbnailVersion) return;
            }
            var uri = new Uri(path);
            // WinUI opens the URI asynchronously. Set only the longer axis to preserve aspect ratio.
            var bitmap = new BitmapImage();
            var longer = Math.Max(width, height);
            var shorter = Math.Min(width, height);
            var target = Math.Min(longer, ImageService.ThumbnailMaxEdge);
            if (_thumbnailShortEdge < shorter)
                target = (int)Math.Min(target, Math.Ceiling((double)longer * _thumbnailShortEdge / shorter));
            if (width >= height) bitmap.DecodePixelWidth = target;
            else bitmap.DecodePixelHeight = target;
            Thumbnail = bitmap;
            bitmap.ImageFailed += ThumbnailFailed;
            bitmap.UriSource = uri;
            Raise(nameof(Thumbnail));
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or UriFormatException
            or IOException or UnauthorizedAccessException or NotSupportedException or System.Runtime.InteropServices.COMException)
        {
            if (version == _thumbnailVersion) MarkImageFailed();
        }
    }

    private void ThumbnailFailed(object sender, ExceptionRoutedEventArgs args)
    {
        if (ReferenceEquals(sender, Thumbnail)) MarkImageFailed();
    }
    public ICommand CopyCommand { get; }
    public ICommand FavoriteCommand { get; }
    public ICommand DeleteCommand { get; }
    public ICommand DetailCommand { get; }
    public RecordViewModel(ClipboardRecord record, MainViewModel owner)
    {
        Record = record;
        _basePreview = record.Text is { } text ? TextPreview.Create(text) : null;
        _textLength = record.Text?.Length ?? 0;
        if (record.Kind == ContentKind.Text) WebLink = ClipboardFormats.GetWebLink(record.Text);
        _owner = owner;
        _store = owner.Store;
        CopyCommand = new AsyncCommand(() => owner.CopyAsync(this), owner.ReportError);
        FavoriteCommand = new AsyncCommand(() => owner.FavoriteAsync(this), owner.ReportError);
        DeleteCommand = new AsyncCommand(() => owner.DeleteAsync(this), owner.ReportError);
        DetailCommand = new AsyncCommand(() => owner.ShowDetailAsync(this), owner.ReportError);
        PinCommand = new AsyncCommand(() => owner.PinAsync(this), owner.ReportError);
    }
    internal RecordViewModel(HistoryPreview preview, MainViewModel owner, string? query = null) : this(preview.Metadata, owner)
    {
        _basePreview = preview.Text;
        _textLength = preview.TextLength;
        WebLink = preview.WebLink;
        if (query is not null)
        {
            _query = query;
            _preparedPreview = preview.Text;
        }
    }
    internal HistoryPreview ToHistoryPreview() =>
        new(Record with { Text = null, Formats = null }, _basePreview, WebLink, _textLength);
    public void Update(HistoryPreview preview)
    {
        var previousPreview = _basePreview;
        var previousLength = _textLength;
        var previousLink = WebLink;
        _basePreview = preview.Text;
        _textLength = preview.TextLength;
        WebLink = preview.WebLink;
        UpdateCore(preview.Metadata, previewChanged: _basePreview != previousPreview || _textLength != previousLength,
            linkChanged: WebLink != previousLink);
    }
    public void Update(ClipboardRecord record)
    {
        var previousPreview = _basePreview;
        var previousLength = _textLength;
        var previousLink = WebLink;
        if (record.Text is not null)
        {
            _basePreview = TextPreview.Create(record.Text);
            _textLength = record.Text.Length;
            if (record.Kind == ContentKind.Text) WebLink = ClipboardFormats.GetWebLink(record.Text);
        }
        UpdateCore(record, previewChanged: _basePreview != previousPreview || _textLength != previousLength,
            linkChanged: WebLink != previousLink);
    }
    private void UpdateCore(ClipboardRecord record, bool previewChanged, bool linkChanged)
    {
        var previous = Record;
        var previousCanCopy = CanCopy;
        var retryImage = record.Kind == ContentKind.Image && (record.ImagePath != previous.ImagePath ||
            record.ThumbnailPath != previous.ThumbnailPath || (_imageFailed && record.CopiedAt != previous.CopiedAt));
        Record = record;
        if (CanCopy != previousCanCopy)
        {
            Raise(nameof(CanCopy));
            Raise(nameof(DetailHint));
            Raise(nameof(CompactPreview));
        }
        if (record.Kind == ContentKind.Image &&
            (record.Formats?.Image != previous.Formats?.Image || record.ImagePath != previous.ImagePath ||
             record.Width != previous.Width || record.Height != previous.Height))
        {
            if (record.ImagePath != previous.ImagePath) { _legacyImageBytes = null; _sizeRequestedFor = null; }
            Raise(nameof(ImagePathLabel)); Raise(nameof(ImageSizeLabel)); Raise(nameof(Dimensions));
            Raise(nameof(ImageFileName)); Raise(nameof(CompactImageFileSuffix)); Raise(nameof(ThumbnailAlignment));
            Raise(nameof(CompactPreview));
        }
        if (retryImage)
        {
            ClearThumbnail();
            _imageFailed = false;
            Raise(nameof(ImageFailureVisibility)); Raise(nameof(ImagePreviewVisibility));
            if (_thumbnailUsers > 0 && Thumbnail is null) _ = LoadThumbnailAsync();
        }
        if (record.CopiedAt != previous.CopiedAt) { Raise(nameof(Timestamp)); RefreshDate(); }
        if (record.IsFavorite != previous.IsFavorite)
        {
            Raise(nameof(FavoriteGlyph)); Raise(nameof(FavoriteLabel)); Raise(nameof(FavoriteVisibility)); Raise(nameof(PinActionVisibility));
        }
        if (record.IsPinned != previous.IsPinned)
        {
            Raise(nameof(PinLabel)); Raise(nameof(PinGlyph)); Raise(nameof(PinnedVisibility));
        }
        if (record.Kind == ContentKind.Files && (!SameFiles(record.Formats?.Files, previous.Formats?.Files)
            || record.HasCorruptedMetadata != previous.HasCorruptedMetadata))
        {
            Raise(nameof(FilePreviews)); Raise(nameof(CompactPreview)); Raise(nameof(DetailHint)); Raise(nameof(MoreFiles)); Raise(nameof(MoreFilesVisibility));
        }
        if (linkChanged)
        {
            Raise(nameof(KindLabel)); Raise(nameof(TypeGlyph)); Raise(nameof(DetailHint));
        }
        if (previewChanged)
        {
            Raise(nameof(Preview)); Raise(nameof(CompactPreview)); Raise(nameof(DetailHint));
        }
    }
    private static bool SameFiles(IReadOnlyList<FileReference>? left, IReadOnlyList<FileReference>? right) =>
        ReferenceEquals(left, right) || left is not null && right is not null && left.SequenceEqual(right);
    internal void RefreshSearch() { Raise(nameof(Preview)); Raise(nameof(CompactPreview)); Raise(nameof(SearchQuery)); }
    internal void RefreshPins() { Raise(nameof(PinActionVisibility)); Raise(nameof(PinnedVisibility)); }
    internal void RefreshLanguage()
    {
        foreach (var property in new[] { nameof(Preview), nameof(CompactPreview), nameof(FilePreviews), nameof(MoreFiles), nameof(CopyLabel), nameof(DetailHint), nameof(KindLabel),
            nameof(Timestamp), nameof(ShortDate), nameof(Dimensions), nameof(ImageSizeLabel), nameof(FavoriteLabel), nameof(PinLabel) }) Raise(property);
    }
    private void MarkImageFailed()
    {
        _imageFailed = true;
        ClearThumbnail();
        Raise(nameof(ImageFailureVisibility)); Raise(nameof(ImagePreviewVisibility));
    }
}
