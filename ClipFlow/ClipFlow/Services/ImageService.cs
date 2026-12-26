using static ClipFlow.Core.LocalizedStrings;
using ClipFlow.Core;
using System.Buffers.Binary;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace ClipFlow.Services;

internal sealed record ClipboardCapture(CapturedContent Content, Func<CancellationToken, Task<CapturedContent>>? EncodeImage = null);

public sealed class ImageService
{
    public const int ThumbnailMaxEdge = 1024;

    // Stored originals and thumbnails are PNGs. Read only the signature and IHDR dimensions.
    internal static (int Width, int Height) ReadPngDimensions(string path)
    {
        using var file = File.OpenRead(path);
        Span<byte> header = stackalloc byte[24];
        file.ReadExactly(header);
        ReadOnlySpan<byte> prefix = [137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13, 73, 72, 68, 82];
        var width = BinaryPrimitives.ReadInt32BigEndian(header[16..]);
        var height = BinaryPrimitives.ReadInt32BigEndian(header[20..]);
        if (!header.StartsWith(prefix) || width <= 0 || height <= 0) throw new InvalidDataException();
        return (width, height);
    }

    public const ulong MaxFileBytes = 896UL * 1024 * 1024;
    public const ulong MaxPixels = 210_000_000;
    internal static bool ValidDimensions(uint width, uint height) =>
        width > 0 && height > 0 && (ulong)width * height <= MaxPixels;

    public async Task<CapturedContent> DecodeAsync(IRandomAccessStream stream, CancellationToken cancellationToken)
    {
        var capture = await Task.Run(() => PrepareAsync(stream, cancellationToken), cancellationToken);
        return await Task.Run(() => capture.EncodeImage!(cancellationToken), cancellationToken);
    }

    internal async Task<ClipboardCapture> PrepareAsync(IRandomAccessStream stream, CancellationToken cancellationToken)
    {
        if (stream.Size > MaxFileBytes) throw new InvalidDataException(L("ImageTooLarge"));
        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(cancellationToken);
        var width = decoder.OrientedPixelWidth;
        var height = decoder.OrientedPixelHeight;
        if (!ValidDimensions(width, height)) throw new InvalidDataException(L("ImageTooManyPixels"));
        var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
            new BitmapTransform(), ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb).AsTask(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var pixels = data.DetachPixelData();
        var hash = ContentIdentity.ImageHash(pixels, (int)width, (int)height);
        var content = new CapturedContent(ContentKind.Image, null, hash, Width: (int)width, Height: (int)height);
        return new ClipboardCapture(content, async token =>
        {
            var original = await EncodeAsync(pixels, width, height, false, token);
            if ((ulong)original.Length > MaxFileBytes) throw new InvalidDataException(L("ImageTooLarge"));
            var thumbnail = await EncodeAsync(pixels, width, height, true, token);
            return content with { ImagePng = original, ThumbnailPng = thumbnail };
        });
    }
    private static async Task<byte[]> EncodeAsync(byte[] pixels, uint width, uint height, bool thumbnail, CancellationToken token)
    {
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream).AsTask(token);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, width, height, 96, 96, pixels);
        if (thumbnail)
        {
            var scale = Math.Min(1d, ThumbnailMaxEdge / (double)Math.Max(width, height));
            encoder.BitmapTransform.ScaledWidth = Math.Max(1, (uint)(width * scale));
            encoder.BitmapTransform.ScaledHeight = Math.Max(1, (uint)(height * scale));
            encoder.BitmapTransform.InterpolationMode = BitmapInterpolationMode.Fant;
        }
        await encoder.FlushAsync().AsTask(token);
        if (stream.Size > MaxFileBytes) throw new InvalidDataException(L("ImageTooLarge"));
        stream.Seek(0);
        var bytes = new byte[(int)stream.Size];
        await stream.AsStreamForRead().ReadExactlyAsync(bytes, token);
        return bytes;
    }
}
