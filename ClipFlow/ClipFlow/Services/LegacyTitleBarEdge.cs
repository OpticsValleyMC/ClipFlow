using System.Runtime.InteropServices;

namespace ClipFlow.Services;

internal sealed class LegacyTitleBarEdge : IDisposable
{
    private const uint EraseBackground = 0x0014;
    private const uint NonClientDestroy = 0x0082;
    private const uint SubclassId = 74;
    private readonly nint _window;
    private readonly SubclassProc _callback;
    private bool _attached;
    private uint _color;

    internal LegacyTitleBarEdge(nint window)
    {
        _window = window;
        _callback = HandleMessage;
        _attached = SetWindowSubclass(window, _callback, SubclassId, 0);
    }

    internal void UpdateColor(Windows.UI.Color color)
    {
        _color = (uint)(color.R | color.G << 8 | color.B << 16);
        if (_attached && GetClientRect(_window, out var edge))
        {
            edge.Bottom = 1;
            InvalidateRect(_window, ref edge, true);
        }
    }

    private nint HandleMessage(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        if (message == NonClientDestroy) Dispose();
        var result = DefSubclassProc(hwnd, message, wParam, lParam);
        // WinUI's child surface leaves the first physical row exposed on Windows 10.
        if (message == EraseBackground && wParam != 0 && !IsZoomed(hwnd) &&
            GetClientRect(hwnd, out var edge) && edge.Bottom > 0)
        {
            edge.Bottom = 1;
            var brush = CreateSolidBrush(_color);
            if (brush != 0)
            {
                FillRect((nint)wParam, ref edge, brush);
                DeleteObject(brush);
            }
        }
        return result;
    }

    public void Dispose()
    {
        if (!_attached) return;
        RemoveWindowSubclass(_window, _callback, SubclassId);
        _attached = false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    private delegate nint SubclassProc(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data);

    [DllImport("comctl32")] private static extern bool SetWindowSubclass(nint hwnd, SubclassProc callback, nuint id, nuint data);
    [DllImport("comctl32")] private static extern bool RemoveWindowSubclass(nint hwnd, SubclassProc callback, nuint id);
    [DllImport("comctl32")] private static extern nint DefSubclassProc(nint hwnd, uint message, nuint wParam, nint lParam);
    [DllImport("user32")] private static extern bool GetClientRect(nint hwnd, out Rect rect);
    [DllImport("user32")] private static extern bool InvalidateRect(nint hwnd, ref Rect rect, bool erase);
    [DllImport("user32")] private static extern bool IsZoomed(nint hwnd);
    [DllImport("user32")] private static extern int FillRect(nint dc, ref Rect rect, nint brush);
    [DllImport("gdi32")] private static extern nint CreateSolidBrush(uint color);
    [DllImport("gdi32")] private static extern bool DeleteObject(nint handle);
}
