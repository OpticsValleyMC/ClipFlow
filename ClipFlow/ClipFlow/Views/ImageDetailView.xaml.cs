using ClipFlow.Core;
using ClipFlow.ViewModels;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.System;
using static ClipFlow.Core.LocalizedStrings;

namespace ClipFlow.Views;

public sealed partial class ImageDetailView : UserControl
{
    private const double MaxScale = 8;
    private readonly string _path;
    private readonly Func<Task> _copy;
    private readonly Func<Task> _save;
    private readonly bool _standalone;
    private readonly InputSystemCursor _handCursor = InputSystemCursor.Create(InputSystemCursorShape.Hand);
    private readonly InputSystemCursor _dragCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeAll);
    private bool _started, _fit = true, _pointerOver;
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
            Background = (Brush)Application.Current.Resources["ApplicationPageBackgroundThemeBrush"];
        }
        Loaded += (_, _) =>
        {
            if (_started) return;
            _started = true;
            if (bitmap is null) LoadTask = LoadAsync();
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
        Unloaded += (_, _) => { EndDrag(); OriginalImage.Source = null; };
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

    private void UpdateCursor() =>
        ProtectedCursor = _dragPointer is not null && _dragMoved ? _dragCursor : _pointerOver && CanPan ? _handCursor : null;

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

    private async Task LoadAsync()
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(_path);
            using var stream = await file.OpenReadAsync();
            if (stream.Size > 64 * 1024 * 1024) throw new InvalidDataException(L("ImageReadLimit"));
            var decoder = await BitmapDecoder.CreateAsync(stream);
            if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0 || (ulong)decoder.PixelWidth * decoder.PixelHeight > 16_000_000)
                throw new InvalidDataException(L("InvalidImageDimensions"));
            stream.Seek(0);
            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(stream);
            if (!IsLoaded) return;
            ShowBitmap(bitmap);
        }
        catch
        {
            Failure.Visibility = Visibility.Visible;
            PreviewSurface.Visibility = Visibility.Collapsed;
        }
        finally { HideLoading(); }
    }

    private void ShowBitmap(BitmapImage bitmap)
    {
        var dpi = XamlRoot?.RasterizationScale ?? 1;
        _imageWidth = bitmap.PixelWidth / dpi;
        _imageHeight = bitmap.PixelHeight / dpi;
        PixelLabel.Text = L("ImagePixelSize", bitmap.PixelWidth, bitmap.PixelHeight);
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
        catch { ActionStatus.Text = L("SaveImageFailed"); }
        finally { SaveButton.IsEnabled = true; }
    }
}
