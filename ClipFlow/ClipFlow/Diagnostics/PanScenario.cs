using ClipFlow.Core;
using ClipFlow.ViewModels;
using ClipFlow.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace ClipFlow.Diagnostics;

internal static class PanScenario
{
    internal static async Task RunAsync(MainViewModel vm, MainWindow host, FrameworkElement root, Func<RecordViewModel, ContentDialog> createDialog)
    {
        var path = Path.Combine(vm.Store.RootPath, "mouse-pan-results.txt");
        var report = new List<string>();
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
            const int width = 1920, height = 1440;
            var pixels = new byte[width * height * 4];
            for (var y = 0; y < height; y++) for (var x = 0; x < width; x++)
            {
                var offset = (y * width + x) * 4;
                pixels[offset] = (byte)((x / 120 + y / 120) % 2 == 0 ? 200 : 70);
                pixels[offset + 1] = (byte)(y * 255 / height); pixels[offset + 2] = (byte)(x * 255 / width); pixels[offset + 3] = 255;
            }
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, width, height, 96, 96, pixels);
            await encoder.FlushAsync(); stream.Seek(0);
            var captured = await new Services.ImageService().DecodeAsync(stream, CancellationToken.None);
            await vm.Store.SaveAsync(captured, 500);
            var record = (await vm.Store.LoadAsync()).First(r => r.Kind == ContentKind.Image);
            var dialog = createDialog(new RecordViewModel(record, vm));
            var operation = dialog.ShowAsync();
            try
            {
                var detail = (ImageDetailView)dialog.Content;
                for (var i = 0; i < 100 && !detail.IsLoaded; i++) await Task.Delay(50);
                if (!detail.IsLoaded) throw new TimeoutException("图片预览测试窗口未打开。");
                await detail.LoadTask;
                await ImageInputScenario.RunAsync(detail, root, host);
                report.Add("PASS: native mouse wheel zoom, pointer anchor, min/max bounds, blank margins, and two-axis drag after zoom");
            }
            finally
            {
                dialog.Hide();
                await operation;
            }
            report.Add("SUCCESS");
        }
        catch (Exception ex) { report.Add("FAIL: " + ex); }
        await File.WriteAllLinesAsync(path, report);
    }
}
