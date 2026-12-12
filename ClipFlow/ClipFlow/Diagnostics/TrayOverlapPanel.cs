using System.Runtime.InteropServices;

namespace ClipFlow.Diagnostics;

// An isolated topmost competitor reproduces the Shell overflow's z-order band
// without changing Explorer, the user's tray layout, or any system settings.
internal sealed class TrayOverlapPanel : IDisposable
{
    private readonly IntPtr _window;

    internal IntPtr Handle => _window;
    internal TrayOverlapPanel(bool fixedPosition = false)
    {
        GetCursorPos(out var point);
        if (fixedPosition) point = new Point { X = 420, Y = 420 };
        _window = CreateWindowEx(fixedPosition ? 0x88u : 0x08000088u, fixedPosition ? "BUTTON" : "STATIC", "", 0x80000000,
            point.X - 320, point.Y - 320, 640, 640, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (_window == IntPtr.Zero) throw new InvalidOperationException("无法创建托盘遮挡验收窗口");
        ShowWindow(_window, 4); // SW_SHOWNOACTIVATE; leave focus available to the menu.
    }

    // A synthetic WM_CONTEXTMENU does not carry Explorer's foreground grant.
    // Put a real input event on the isolated blank panel, never on a desktop app.
    internal async Task ActivateFixtureAsync()
    {
        await Task.Delay(100);
        var point = new Point { X = 180, Y = 180 };
        await NativePointer.ClickAsync(_window, point.X, point.Y, () => WindowFromPoint(point) == _window);
        SetForegroundWindow(_window);
    }

    public void Dispose() => DestroyWindow(_window);
    [DllImport("user32")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32")] private static extern IntPtr WindowFromPoint(Point point);

    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [DllImport("user32")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32", CharSet = CharSet.Unicode, EntryPoint = "CreateWindowExW")]
    private static extern IntPtr CreateWindowEx(uint exStyle, string className, string title, uint style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);
    [DllImport("user32")] private static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32")] private static extern bool DestroyWindow(IntPtr window);
}
