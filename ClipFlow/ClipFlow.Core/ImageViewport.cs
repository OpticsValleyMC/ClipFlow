namespace ClipFlow.Core;

public readonly record struct ImageViewport(double Width, double Height, double ImageWidth, double ImageHeight, double Inset = 12)
{
    public double FitScale => Math.Min(1, Math.Min(Math.Max(1, Width - Inset * 2) / ImageWidth,
        Math.Max(1, Height - Inset * 2) / ImageHeight));

    public (double X, double Y) Bound(double x, double y, double scale) =>
        (BoundAxis(x, Width, ImageWidth * scale), BoundAxis(y, Height, ImageHeight * scale));

    private static double BoundAxis(double offset, double viewport, double image) =>
        image <= viewport ? (viewport - image) / 2 : Math.Clamp(offset, viewport - image, 0);

    public (double X, double Y) ZoomAt(double x, double y, double oldScale, double newScale,
        double anchorX, double anchorY, double shiftX = 0, double shiftY = 0)
    {
        var ratio = newScale / oldScale;
        return Bound(anchorX - (anchorX - x) * ratio + shiftX, anchorY - (anchorY - y) * ratio + shiftY, newScale);
    }
}

public static class ImageWindowSizing
{
    private const double GoldenRatio = 1.61803398875;
    public static (double Width, double Height) Dialog(double hostWidth, double hostHeight)
    {
        var width = Math.Min(900, Math.Min(Math.Max(1, hostWidth - 48), Math.Max(1, hostHeight - 48) * GoldenRatio));
        return (width, width / GoldenRatio);
    }

    public static (int Width, int Height) Client(int imageWidth, int imageHeight, int availableWidth, int availableHeight)
    {
        var scale = Math.Min(1, Math.Min((double)availableWidth / imageWidth, (double)availableHeight / imageHeight));
        return (Math.Max(1, (int)Math.Floor(imageWidth * scale)), Math.Max(1, (int)Math.Floor(imageHeight * scale)));
    }
}
