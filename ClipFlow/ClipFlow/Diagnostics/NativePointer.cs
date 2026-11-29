using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;

namespace ClipFlow.Diagnostics;

internal static class NativePointer
{
    internal static async Task HoverAsync(IntPtr window, FrameworkElement element, Func<Task> capture)
    {
        using var cursor = new TestCursor(window, Center(window, element), () => GetForegroundWindow() == window);
        await Task.Delay(180);
        cursor.Verify();
        await capture();
    }

    internal static async Task WheelAsync(IntPtr window, FrameworkElement element, int delta)
    {
        using var cursor = new TestCursor(window, Center(window, element), () => GetForegroundWindow() == window);
        cursor.Verify();
        var input = Mouse(0x800);
        input.Data.Mouse.Data = unchecked((uint)delta);
        if (Send(input) != 1) throw new IOException("鼠标滚轮输入失败。");
        await Task.Delay(80);
    }

    internal static Task ClickAsync(IntPtr window, FrameworkElement element)
    {
        var point = Center(window, element);
        return ClickAsync(window, point.X, point.Y, () => GetForegroundWindow() == window);
    }

    internal static async Task ClickAsync(IntPtr window, int x, int y, Func<bool> hasFocus)
    {
        using var cursor = new TestCursor(window, new Point(x, y), hasFocus);
        cursor.Verify();
        var sent = Send(Mouse(2), Mouse(4));
        if (sent != 2)
        {
            if (sent == 1) Send(Mouse(4));
            throw new IOException("鼠标点击失败。");
        }
        await Task.Delay(120);
    }

    internal static async Task DragAsync(IntPtr window, FrameworkElement element, int dx, int dy)
    {
        var point = Center(window, element);
        // Native caption dragging enters a modal loop on the test window's UI thread.
        await Task.Run(async () =>
        {
            using var cursor = new TestCursor(window, point, () => GetForegroundWindow() == window);
            cursor.Verify();
            if (Send(Mouse(2)) != 1) throw new IOException("鼠标按下失败。");
            try
            {
                for (var i = 1; i <= 10; i++)
                {
                    await Task.Delay(20);
                    cursor.Move(new Point(point.X + dx * i / 10, point.Y + dy * i / 10));
                }
            }
            finally { Send(Mouse(4)); }
        });
        await Task.Delay(100);
    }

    private sealed class TestCursor : IDisposable
    {
        private readonly Func<bool> _hasFocus;
        private readonly IntPtr _target;
        private readonly Point _original;
        private Point _last;

        internal TestCursor(IntPtr target, Point point, Func<bool> hasFocus)
        {
            _target = target;
            _hasFocus = hasFocus;
            if (!hasFocus() || !HitsTarget(point) || new[] { 1, 2, 4, 5, 6 }.Any(key => GetAsyncKeyState(key) < 0)
                || !GetCursorPos(out _original))
                throw new InvalidOperationException("测试窗口失去焦点、被遮挡或鼠标正在使用，停止输入。");
            SetPosition(point);
        }

        internal void Verify(bool verifyHit = true)
        {
            if (!_hasFocus() || !GetCursorPos(out var current) || current != _last || (verifyHit && !HitsTarget(current)))
                throw new InvalidOperationException("鼠标或焦点已离开测试目标，停止输入。");
        }

        internal void Move(Point point)
        {
            Verify(verifyHit: false);
            SetPosition(point);
        }

        private bool HitsTarget(Point point) => GetAncestor(WindowFromPoint(point), 2) == _target;

        private void SetPosition(Point point)
        {
            if (!SetCursorPos(point.X, point.Y)) throw new IOException("鼠标移动失败。");
            _last = point;
        }

        public void Dispose()
        {
            GetWindowThreadProcessId(GetForegroundWindow(), out var owner);
            if (owner == Environment.ProcessId && GetCursorPos(out var current) && current == _last)
                SetCursorPos(_original.X, _original.Y);
        }
    }

    private static Point Center(IntPtr window, FrameworkElement element)
    {
        var position = element.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(element.ActualWidth / 2, element.ActualHeight / 2));
        var scale = element.XamlRoot.RasterizationScale;
        var point = new Point((int)Math.Round(position.X * scale), (int)Math.Round(position.Y * scale));
        if (!ClientToScreen(window, ref point)) throw new IOException("无法读取测试控件的屏幕位置。");
        return point;
    }

    private static uint Send(params Input[] inputs) => SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());
    private static Input Mouse(uint flags) => new() { Data = new Data { Mouse = new MouseInput { Flags = flags } } };
    [StructLayout(LayoutKind.Sequential)] private record struct Point(int X, int Y);
    [StructLayout(LayoutKind.Sequential)] private struct Input { public uint Type; public Data Data; }
    [StructLayout(LayoutKind.Explicit)] private struct Data { [FieldOffset(0)] public MouseInput Mouse; [FieldOffset(0)] public KeyboardInput Keyboard; }
    [StructLayout(LayoutKind.Sequential)] private struct MouseInput { public int X, Y; public uint Data, Flags, Time; public UIntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct KeyboardInput { public ushort Key, Scan; public uint Flags, Time; public UIntPtr Extra; }
    [DllImport("user32")] private static extern bool ClientToScreen(IntPtr window, ref Point point);
    [DllImport("user32")] private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32")] private static extern uint SendInput(uint count, Input[] inputs, int size);
}
