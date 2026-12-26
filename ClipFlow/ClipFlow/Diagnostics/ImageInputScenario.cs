using System.Runtime.InteropServices;
using ClipFlow.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace ClipFlow.Diagnostics;

// Debug-only native input directed at the isolated app's verified viewport.
internal static class ImageInputScenario
{
    internal static async Task RunAsync(ImageDetailView detail, FrameworkElement root, MainWindow host)
    {
        var surface = (Canvas)detail.FindName("PreviewSurface");
        var image = (Image)detail.FindName("OriginalImage");
        var window = WinRT.Interop.WindowNative.GetWindowHandle(host);
        host.RestoreWindow();
        await Task.Delay(100);
        if (GetForegroundWindow() != window)
        {
            using (var grant = new TrayOverlapPanel(fixedPosition: true))
                await grant.ActivateFixtureAsync();
            for (var attempt = 0; attempt < 5 && GetForegroundWindow() != window; attempt++)
            {
                host.RestoreWindow();
                await Task.Delay(100);
            }
        }
        if (GetForegroundWindow() != window) throw new InvalidOperationException("图片输入测试窗口不在前台。");
        var location = surface.TransformToVisual(root).TransformPoint(new Point(0, 0));
        var anchor = new Point(surface.ActualWidth * .37, surface.ActualHeight * .43);
        var point = new NativePoint
        {
            X = (int)Math.Round((location.X + anchor.X) * root.XamlRoot.RasterizationScale),
            Y = (int)Math.Round((location.Y + anchor.Y) * root.XamlRoot.RasterizationScale)
        };
        if (!ClientToScreen(window, ref point) || GetAncestor(WindowFromPoint(point), 2) != window)
            throw new InvalidOperationException("图片输入测试区域被其他窗口遮挡。");
        if (!GetCursorPos(out var previous) || new[] { 1, 2, 4, 5, 6 }.Any(key => GetAsyncKeyState(key) < 0))
            throw new InvalidOperationException("鼠标正在使用，停止图片输入测试。");
        var expected = point;
        var positioned = false;
        var pressed = false;
        async Task WaitAsync(Func<bool> condition, string timeout = "图片滚轮未响应。")
        {
            for (var i = 0; i < 40; i++) { if (condition()) return; await Task.Delay(25); }
            throw new TimeoutException(timeout);
        }
        void VerifyInputTarget()
        {
            if (GetForegroundWindow() != window || !GetCursorPos(out var current)
                || current.X != expected.X || current.Y != expected.Y || GetAncestor(WindowFromPoint(current), 2) != window)
                throw new InvalidOperationException("图片输入测试失去焦点，停止输入。");
        }
        void Input(params MouseInput[] values)
        {
            VerifyInputTarget();
            var inputs = values.Select(v => new NativeInput { Data = new InputData { Mouse = v } }).ToArray();
            if (SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeInput>()) != inputs.Length)
                throw new IOException("图片原生鼠标输入失败。");
        }
        void Wheel(int delta) => Input(new MouseInput { Data = unchecked((uint)delta), Flags = 0x800 });
        void MoveWhileDragging(NativePoint destination)
        {
            var width = GetSystemMetrics(78); var height = GetSystemMetrics(79);
            if (width <= 0 || height <= 0) throw new IOException("无法读取测试桌面尺寸。");
            var x = destination.X - GetSystemMetrics(76);
            var y = destination.Y - GetSystemMetrics(77);
            // Cursor positioning alone does not deliver a captured pointer move to WinUI.
            Input(new MouseInput { X = (int)((x + 0.5) * 65536 / width), Y = (int)((y + 0.5) * 65536 / height),
                Flags = 0x0001 | 0x4000 | 0x8000 });
            expected = destination;
        }
        void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
        try
        {
            if (!SetCursorPos(point.X, point.Y)) throw new IOException("无法定位图片测试指针。");
            positioned = true;
            await Task.Delay(100);
            detail.SetViewForTest(2, 150, 150);
            var before = detail.ZoomScale;
            var pixelX = (-detail.Origin.X + anchor.X) / before;
            var pixelY = (-detail.Origin.Y + anchor.Y) / before;
            Wheel(120); await WaitAsync(() => detail.ZoomScale > before + .01);
            await Task.Delay(100);
            Assert(Math.Abs(detail.ZoomScale - before * 1.25) < .01, "同一次滚轮事件被重复处理。");
            Assert(Math.Abs((-detail.Origin.X + anchor.X) / detail.ZoomScale - pixelX) < 3
                && Math.Abs((-detail.Origin.Y + anchor.Y) / detail.ZoomScale - pixelY) < 3,
                "滚轮缩放未保留鼠标锚点。");
            Wheel(-120); await WaitAsync(() => Math.Abs(detail.ZoomScale - before) < .01);
            for (var i = 0; i < 4; i++) { Wheel(960); await Task.Delay(80); }
            Assert(Math.Abs(detail.ZoomScale - 8) < .01, "滚轮缩放超过上限或未达到上限。");
            for (var i = 0; i < 7; i++) { Wheel(-960); await Task.Delay(80); }
            Assert(Math.Abs(detail.ZoomScale - detail.FitScale) < .01, "滚轮缩放超过下限或未达到下限。");
            Wheel(-120); await Task.Delay(100);
            Assert(Math.Abs(detail.ZoomScale - detail.FitScale) < .01, "到达下限后仍响应为越界缩放。");
            // Move cursor onto the actual blank left margin outside the fitted image rect before testing wheel zoom.
            var marginLocal = new Point(Math.Max(4, detail.Origin.X * 0.5), surface.ActualHeight * .5);
            Assert(marginLocal.X < detail.Origin.X, "图片预览左侧没有可供测试的空白边距。");
            var marginPoint = new NativePoint
            {
                X = (int)Math.Round((location.X + marginLocal.X) * root.XamlRoot.RasterizationScale),
                Y = (int)Math.Round((location.Y + marginLocal.Y) * root.XamlRoot.RasterizationScale)
            };
            if (!ClientToScreen(window, ref marginPoint) || !SetCursorPos(marginPoint.X, marginPoint.Y))
                throw new IOException("无法定位图片空白边距测试指针。");
            expected = marginPoint;
            await Task.Delay(50);
            Wheel(120); await WaitAsync(() => detail.ZoomScale > detail.FitScale + .0001);
            if (!SetCursorPos(point.X, point.Y)) throw new IOException("无法恢复图片锚点测试指针。");
            expected = point;
            await Task.Delay(50);
            detail.SetViewForTest(2, 150, 150); await Task.Delay(150);
            var horizontal = -detail.Origin.X; var vertical = -detail.Origin.Y;
            Input(new MouseInput { Flags = 2 }); pressed = true; await Task.Delay(80);
            Assert(detail.IsDragging, $"左键未开始拖动；viewport={surface.ActualWidth}/{surface.ActualHeight}; offsets={horizontal}/{vertical}");
            var moved = new NativePoint { X = expected.X - 45, Y = expected.Y - 35 };
            MoveWhileDragging(moved);
            await WaitAsync(() => -detail.Origin.X > horizontal + 10 && -detail.Origin.Y > vertical + 10,
                "放大后的图片未跟随鼠标移动。");
            Input(new MouseInput { Flags = 4 }); pressed = false;
            await WaitAsync(() => !detail.IsDragging, "释放鼠标后图片仍处于拖动状态。");
            Assert(-detail.Origin.X > horizontal + 10 && -detail.Origin.Y > vertical + 10
                && !detail.IsDragging && detail.CompletedDrags.Count > 0,
                $"滚轮缩放后左键拖动或释放失败：{horizontal}/{vertical} -> {-detail.Origin.X}/{-detail.Origin.Y}; dragging={detail.IsDragging}; completed={detail.CompletedDrags.Count}。");
            Assert(image.Source is not null, "缩放后原图丢失。");
        }
        finally
        {
            if (pressed) SendInput(1, [new NativeInput { Data = new InputData { Mouse = new MouseInput { Flags = 4 } } }], Marshal.SizeOf<NativeInput>());
            if (positioned && GetForegroundWindow() == window && GetCursorPos(out var current)
                && current.X == expected.X && current.Y == expected.Y)
                SetCursorPos(previous.X, previous.Y);
        }
    }
    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeInput { public uint Type; public InputData Data; }
    [StructLayout(LayoutKind.Explicit)] private struct InputData { [FieldOffset(0)] public MouseInput Mouse; }
    [StructLayout(LayoutKind.Sequential)] private struct MouseInput { public int X, Y; public uint Data, Flags, Time; public UIntPtr Extra; }
    [DllImport("user32")] private static extern uint SendInput(uint count, NativeInput[] inputs, int size);
    [DllImport("user32")] private static extern bool ClientToScreen(IntPtr window, ref NativePoint point);
    [DllImport("user32")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] private static extern IntPtr WindowFromPoint(NativePoint point);
    [DllImport("user32")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32")] private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32")] private static extern short GetAsyncKeyState(int key);
}
