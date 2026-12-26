using ClipFlow.Core;
using ClipFlow.Services;
using ClipFlow.ViewModels;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.System;
using static ClipFlow.Core.LocalizedStrings;
using static ClipFlow.Services.AsyncRead;

namespace ClipFlow.Views;

public sealed partial class ImageDetailView : UserControl
{
    private const double MaxScale = 8;
    private readonly string _path;
    private readonly Func<Task> _copy;
    private readonly Func<Task> _save;
    private readonly bool _standalone;
    private InputSystemCursor? _handCursor, _dragCursor;
    private CancellationTokenSource? _load;
    private bool _fit = true, _pointerOver;
    private double _imageWidth, _imageHeight, _scale = 1;
    private Point _origin, _dragStart, _dragOrigin;
    private uint? _dragPointer;
    private bool _dragMoved;
    private ImageViewport _viewport;

    public Task LoadTask { get; private set; } = Task.CompletedTask;
    internal event Action? CloseRequested;
    internal event Action<BitmapImage>? OpenWindowRequested;
#if DEBUG
    internal List<(double X, double Y)> CompletedDrags { get; } = [];
    internal bool IsDragging => _dragPointer is not null;
    internal double ZoomScale => _scale;
    internal Point Origin => _origin;
    internal double FitScale => _viewport.FitScale;
    internal void SetViewForTest(double scale, double x, double y)
    {
        _fit = false;
        ApplyView(scale, _viewport.Bound(-x, -y, scale));
    }
#endif
    private bool HasImage => _imageWidth > 0 && _viewport.Width > 0 && _viewport.Height > 0;
    private bool CanPan => HasImage && (_imageWidth * _scale > _viewport.Width + .5 || _imageHeight * _scale > _viewport.Height + .5);

    internal ImageDetailView(string path, RecordViewModel item, Func<Task> copy, Func<Task> save, BitmapImage? bitmap = null)
    {
        InitializeComponent();
        DataContext = item;
        _path = path;
        _copy = copy;
        _save = save;
        _standalone = bitmap is not null;
        if (_standalone)
        {
            ViewerLayout.RowSpacing = 0;
            PreviewHeading.Visibility = PreviewToolbar.Visibility = Visibility.Collapsed;
            OriginalImage.Source = bitmap;
        }
        else ClearValue(BackgroundProperty);
        if (item.Record.Width > 0 && item.Record.Height > 0)
        {
            PixelLabel.Text = L("ImagePixelSize", item.Record.Width, item.Record.Height);
            PixelLabel.Visibility = Visibility.Visible;
        }
        Loaded += (_, _) =>
        {
            if (_load is not null) return;
            _load = new CancellationTokenSource();
            Failure.Visibility = Visibility.Collapsed;
            PreviewSurface.Visibility = LoadingRing.Visibility = Visibility.Visible;
            LoadingRing.IsActive = true;
            if (bitmap is null) LoadTask = LoadAsync(_load.Token);
            else { ShowBitmap(bitmap); HideLoading(); }
        };
        PreviewSurface.PointerWheelChanged += Preview_Wheel;
        PreviewSurface.PointerPressed += Preview_Pressed;
        PreviewSurface.PointerMoved += Preview_Moved;
        PreviewSurface.PointerReleased += (_, e) => { if (_dragPointer == e.Pointer.PointerId) EndDrag(); };
        PreviewSurface.PointerCaptureLost += (_, _) => EndDrag();
        PreviewSurface.PointerCanceled += (_, _) => EndDrag();
        PreviewSurface.PointerEntered += (_, _) => { _pointerOver = true; UpdateCursor(); };
        PreviewSurface.PointerExited += (_, _) => { _pointerOver = false; UpdateCursor(); };
        PreviewSurface.AddHandler(UIElement.DoubleTappedEvent, new DoubleTappedEventHandler((_, e) => { Fit(); e.Handled = true; }), true);
        // ContentDialog can reparent a still-loaded viewer and deliver stale Unloaded events.
        Unloaded += (_, _) => { if (!IsLoaded) ReleaseImage(); };
    }

    internal void ReleaseImage()
    {
        _load?.Cancel();
        _load?.Dispose();
        _load = null;
        _pointerOver = false;
        EndDrag();
        ProtectedCursor = null;
        _handCursor?.Dispose();
        _dragCursor?.Dispose();
        _handCursor = _dragCursor = null;
        OriginalImage.Source = null;
        _imageWidth = _imageHeight = 0;
        _fit = true;
        HideLoading();
        ZoomControls.IsEnabled = CopyButton.IsEnabled = SaveButton.IsEnabled = OpenWindowButton.IsEnabled = false;
    }

    private void Preview_SizeChanged(object sender, SizeChangedEventArgs e) => ResizeViewport(e.NewSize.Width, e.NewSize.Height);
    private void ResizeViewport(double width, double height)
    {
        var last = _viewport;
        _viewport = new ImageViewport(width, height, _imageWidth, _imageHeight, _standalone ? 0 : 12);
        ((RectangleGeometry)PreviewSurface.Clip).Rect = new Rect(0, 0, width, height);
        if (!HasImage) return;
        if (_fit || _scale <= _viewport.FitScale) Fit();
        else ApplyView(_scale, _viewport.Bound(_origin.X + (width - last.Width) / 2, _origin.Y + (height - last.Height) / 2, _scale));
    }

    private void ApplyView(double scale, (double X, double Y) origin)
    {
        if (_scale != scale || double.IsNaN(OriginalImage.Width))
        {
            OriginalImage.Width = _imageWidth * scale;
            OriginalImage.Height = _imageHeight * scale;
        }
        _scale = scale;
        _origin = new Point(origin.X, origin.Y);
        Canvas.SetLeft(OriginalImage, origin.X);
        Canvas.SetTop(OriginalImage, origin.Y);
        ZoomLabel.Text = scale < .01 ? scale.ToString("P1", Culture) : scale.ToString("P0", Culture);
        UpdateCursor();
    }

    private void Fit()
    {
        EndDrag();
        _fit = true;
        if (!HasImage) return;
        var scale = _viewport.FitScale;
        ApplyView(scale, _viewport.Bound(0, 0, scale));
    }

    private void ZoomAt(double multiplier, Point anchor, double shiftX = 0, double shiftY = 0)
    {
        if (!HasImage) return;
        var next = Math.Clamp(_scale * multiplier, _viewport.FitScale, MaxScale);
        if (next <= _viewport.FitScale) { Fit(); return; }
        _fit = false;
        ApplyView(next, _viewport.ZoomAt(_origin.X, _origin.Y, _scale, next, anchor.X, anchor.Y, shiftX, shiftY));
    }

    private void Preview_Wheel(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(PreviewSurface);
        if (!HasImage || point.Properties.IsHorizontalMouseWheel || point.Properties.MouseWheelDelta == 0) return;
        EndDrag();
        ZoomAt(Math.Pow(1.25, Math.Clamp(point.Properties.MouseWheelDelta / 120d, -8, 8)), point.Position);
        e.Handled = true;
    }

    private void Preview_Pressed(object sender, PointerRoutedEventArgs e)
    {
        if (_dragPointer is not null || !CanPan || e.Pointer.PointerDeviceType != PointerDeviceType.Mouse) return;
        var point = e.GetCurrentPoint(PreviewSurface);
        if (!point.Properties.IsLeftButtonPressed || !PreviewSurface.CapturePointer(e.Pointer)) return;
        _dragPointer = e.Pointer.PointerId;
        _dragStart = point.Position;
        _dragOrigin = _origin;
        _dragMoved = false;
    }

    private void Preview_Moved(object sender, PointerRoutedEventArgs e)
    {
        if (_dragPointer != e.Pointer.PointerId) return;
        var point = e.GetCurrentPoint(PreviewSurface);
        if (!point.Properties.IsLeftButtonPressed) { EndDrag(); return; }
        var dx = point.Position.X - _dragStart.X;
        var dy = point.Position.Y - _dragStart.Y;
        if (!_dragMoved && Math.Abs(dx) + Math.Abs(dy) < 3) return;
        _dragMoved = true;
        ApplyView(_scale, _viewport.Bound(_dragOrigin.X + dx, _dragOrigin.Y + dy, _scale));
        e.Handled = true;
    }

    private void EndDrag()
    {
        if (_dragPointer is null) return;
#if DEBUG
        if (_dragMoved) CompletedDrags.Add((-_origin.X, -_origin.Y));
#endif
        _dragPointer = null;
        PreviewSurface.ReleasePointerCaptures();
        UpdateCursor();
    }

    private void UpdateCursor()
    {
        if (_load is null) return;
        ProtectedCursor = _dragPointer is not null && _dragMoved
            ? _dragCursor ??= InputSystemCursor.Create(InputSystemCursorShape.SizeAll)
            : _pointerOver && CanPan ? _handCursor ??= InputSystemCursor.Create(InputSystemCursorShape.Hand) : null;
    }

    private void Preview_ManipulationDelta(object sender, ManipulationDeltaRoutedEventArgs e)
    {
        if (e.PointerDeviceType == PointerDeviceType.Mouse) return;
        var shift = e.Delta.Translation;
        var scale = e.Delta.Scale > 0 ? e.Delta.Scale : 1;
        ZoomAt(scale, new Point(e.Position.X - shift.X, e.Position.Y - shift.Y), shift.X, shift.Y);
        e.Handled = true;
    }

    private void Viewer_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape && _standalone) { CloseRequested?.Invoke(); e.Handled = true; return; }
        if (!HasImage || e.Key != VirtualKey.Home) return;
        Fit();
        e.Handled = true;
    }

    private static Task<IRandomAccessStream> OpenImageAsync(string path, CancellationToken token) => Task.Run(() =>
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 65536, useAsync: true);
        try
        {
            if ((ulong)file.Length > ImageService.MaxFileBytes) throw new InvalidDataException(L("ImageReadLimit"));
            return file.AsRandomAccessStream();
        }
        catch { file.Dispose(); throw; }
    }, token);

    private async Task LoadAsync(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            // Inspect and decode the same handle. Avoid copying the entire PNG into two memory streams.
            using var stream = await AwaitReadAsync(OpenImageAsync(_path, timeout.Token), timeout.Token);
            var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(timeout.Token);
            var width = decoder.PixelWidth;
            var height = decoder.PixelHeight;
            if (!ImageService.ValidDimensions(width, height)) throw new InvalidDataException(L("InvalidImageDimensions"));
            stream.Seek(0);
            var bitmap = new BitmapImage();
            const int edge = 6144;
            if (Math.Max(width, height) > edge)
            {
                bitmap.DecodePixelType = DecodePixelType.Physical;
                if (width >= height) bitmap.DecodePixelWidth = edge;
                else bitmap.DecodePixelHeight = edge;
            }
            await bitmap.SetSourceAsync(stream).AsTask(timeout.Token).WaitAsync(timeout.Token);
            if (token.IsCancellationRequested || !IsLoaded) return;
            if (bitmap.PixelWidth <= 0 || bitmap.PixelHeight <= 0)
                throw new InvalidDataException(L("ImageUnavailable"));
            ShowBitmap(bitmap, (int)width, (int)height);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested || !IsLoaded) return;
            Failure.Text = ex is InvalidDataException ? ex.Message : L("ImageUnavailable");
            Failure.Visibility = Visibility.Visible;
            PreviewSurface.Visibility = Visibility.Collapsed;
        }
        finally { if (!token.IsCancellationRequested) HideLoading(); }
    }

    private void ShowBitmap(BitmapImage bitmap, int? sourceWidth = null, int? sourceHeight = null)
    {
        var dpi = XamlRoot?.RasterizationScale ?? 1;
        _imageWidth = bitmap.PixelWidth / dpi;
        _imageHeight = bitmap.PixelHeight / dpi;
        var labelWidth = sourceWidth is > 0 ? sourceWidth.Value : bitmap.PixelWidth;
        var labelHeight = sourceHeight is > 0 ? sourceHeight.Value : bitmap.PixelHeight;
        if (sourceWidth is > 0 && sourceHeight is > 0 || (bitmap.DecodePixelWidth == 0 && bitmap.DecodePixelHeight == 0) || PixelLabel.Visibility != Visibility.Visible)
            PixelLabel.Text = L("ImagePixelSize", labelWidth, labelHeight);
        PixelLabel.Visibility = Visibility.Visible;
        OriginalImage.Source = bitmap;
        ZoomControls.IsEnabled = CopyButton.IsEnabled = SaveButton.IsEnabled = OpenWindowButton.IsEnabled = true;
        ResizeViewport(PreviewSurface.ActualWidth, PreviewSurface.ActualHeight);
    }

    private void HideLoading() { LoadingRing.IsActive = false; LoadingRing.Visibility = Visibility.Collapsed; }

    private void OpenWindow_Click(object sender, RoutedEventArgs e)
    {
        if (OriginalImage.Source is BitmapImage bitmap) OpenWindowRequested?.Invoke(bitmap);
    }

    private void ClosePreview_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();
    private void ZoomIn_Click(object sender, RoutedEventArgs e) => ZoomAt(1.25, new Point(_viewport.Width / 2, _viewport.Height / 2));
    private void ZoomOut_Click(object sender, RoutedEventArgs e) => ZoomAt(.8, new Point(_viewport.Width / 2, _viewport.Height / 2));

    private async void Copy_Click(object sender, RoutedEventArgs e)
    {
        CopyButton.IsEnabled = false;
        ActionStatus.Text = "";
        try { await _copy(); }
        catch { ActionStatus.Text = L("CopyFailed"); }
        finally { CopyButton.IsEnabled = true; }
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        SaveButton.IsEnabled = false;
        ActionStatus.Text = "";
        try { await _save(); }
        catch (InvalidDataException ex) { ActionStatus.Text = ex.Message; }
        catch { ActionStatus.Text = L("SaveImageFailed"); }
        finally { SaveButton.IsEnabled = true; }
    }
}
