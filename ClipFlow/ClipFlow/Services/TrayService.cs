using static ClipFlow.Core.LocalizedStrings;
using System.Runtime.InteropServices;
using ClipFlow.Core;
using ClipFlow.Views;

namespace ClipFlow.Services;

// Native notification-area icon and menu. All calls and callbacks stay on the window's UI thread.
internal sealed class TrayService : IDisposable
{
    internal const uint CallbackMessage = 0x8000 + 71;
    internal const uint OpenCommand = 0xCF01, ExitCommand = 0xCF02, ToggleRecordingCommand = 0xCF03, ToggleStartupCommand = 0xCF04, SettingsCommand = 0xCF05;
    private const uint ShowMenuMessage = 0x8000 + 72;
    private const uint NonClientDestroy = 0x0082;
    private const uint IconId = 1;
    private readonly IntPtr _window, _icon, _menuWindow;
    private readonly Action _open, _exit, _toggleRecording, _openSettings;
    private readonly Func<(bool Ready, bool Recording)> _recordingState;
    private readonly Func<StartupSnapshot> _startupState;
    private readonly Func<Task> _refreshStartup;
    private readonly Action _toggleStartup;
    private readonly Func<ThemeMode> _theme;
    private TrayMenuWindow? _fluentMenu;
    private readonly SubclassProc _callback;
    private readonly uint _taskbarCreated;
    private bool _disposed, _subclassed, _version4, _menuQueued, _menuOpen, _opening;
    private long _menuGeneration;
    private Point _menuPoint;
    public bool IsAvailable { get; private set; }
    internal static string VersionLabel => AppInfo.VersionLabel;

    public TrayService(IntPtr window, Action open, Action openSettings, Action exit, Action toggleRecording,
        Func<(bool Ready, bool Recording)> recordingState, Func<StartupSnapshot> startupState,
        Func<Task> refreshStartup, Action toggleStartup, Func<ThemeMode> theme)
    {
        _window = window; _open = open; _openSettings = openSettings; _exit = exit; _callback = WindowProc;
        _toggleRecording = toggleRecording; _recordingState = recordingState;
        _startupState = startupState; _refreshStartup = refreshStartup; _toggleStartup = toggleStartup; _theme = theme;
        // WinUI's hidden main window cannot reliably own an active native menu.
        // A separate off-screen tool window keeps menu activation out of WinUI.
        _menuWindow = CreateWindowEx(0x80, "STATIC", "ClipFlow Tray Menu Owner", 0x80000000,
            -32000, -32000, 1, 1, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        var iconSize = GetSystemMetricsForDpi(49, GetDpiForWindow(window));
        _icon = LoadImage(IntPtr.Zero, Path.Combine(AppContext.BaseDirectory, "Assets", "ClipFlow.ico"), 1, iconSize, iconSize, 0x10);
        if (_icon == IntPtr.Zero) _icon = CreateClipFlowIcon();
        _subclassed = SetWindowSubclass(_window, _callback, 71, 0);
        if (_subclassed && _icon != IntPtr.Zero && _menuWindow != IntPtr.Zero) AddIcon();
    }
    private NotifyIconData IconIdentity() => new()
    {
        Size = (uint)Marshal.SizeOf<NotifyIconData>(), Window = _window, Id = IconId,
        Tip = "", Info = "", InfoTitle = ""
    };
    private NotifyIconData Data()
    {
        var data = IconIdentity();
        data.Flags = 1 | 2 | 4 | 0x80;
        data.Callback = CallbackMessage;
        data.Icon = _icon;
        data.Tip = Tooltip;
        return data;
    }
    private string Tooltip
    {
        get
        {
            var (ready, recording) = _recordingState();
            return $"ClipFlow V{AppInfo.Version}\n{L(!ready ? "RecordingUnavailable" : recording ? "TrayRecording" : "TrayPaused")}";
        }
    }
    internal void RefreshTooltip()
    {
        if (!IsAvailable || _disposed) return;
        var data = Data();
        data.Flags = 4 | 0x80; // NIF_TIP | NIF_SHOWTIP
        if (Shell_NotifyIcon(1, ref data))
        {
#if DEBUG
            TooltipForTest = data.Tip;
#endif
        }
    }
    internal void ShowNotice(string title, string message, bool error)
    {
        if (!IsAvailable || _disposed) return;
        var data = IconIdentity();
        data.Flags = 0x10; // NIF_INFO
        data.InfoTitle = title.Length > 63 ? title[..63] : title;
        data.Info = message.Length > 255 ? message[..255] : message;
        data.InfoFlags = error ? 2u : 1u; // NIIF_WARNING / NIIF_INFO
        if (Shell_NotifyIcon(1, ref data))
        {
#if DEBUG
            LastNoticeForTest = data.Info;
#endif
        }
    }
    private void AddIcon()
    {
        if (_disposed || !_subclassed || _icon == IntPtr.Zero || _menuWindow == IntPtr.Zero) return;
        var data = Data();
        IsAvailable = Shell_NotifyIcon(0, ref data);
        if (IsAvailable)
        {
            data.Version = 4;
            _version4 = Shell_NotifyIcon(4, ref data);
#if DEBUG
            TooltipForTest = data.Tip;
#endif
        }
    }
    private IntPtr WindowProc(IntPtr hwnd, uint message, UIntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr data)
    {
        // Never allow a managed exception to cross the unmanaged callback boundary.
        try
        {
            if (message == NonClientDestroy) Dispose();
            if (!_disposed && _taskbarCreated != 0 && message == _taskbarCreated) { AddIcon(); return IntPtr.Zero; }
            if (!_disposed && message == CallbackMessage)
            {
                var notification = (uint)lParam.ToInt64() & 0xFFFF;
                if (_version4 && ((ulong)lParam.ToInt64() >> 16 & 0xFFFF) != IconId) return IntPtr.Zero;
                if (notification is 0x400 or 0x401 or 0x203) _open(); // select, keyboard select, double-click
                else if (notification == 0x7B || (!_version4 && notification == 0x205))
                    QueueMenu(wParam);
                return IntPtr.Zero;
            }
            if (!_disposed && message == ShowMenuMessage)
            {
                _menuQueued = false;
                if (!_opening) _ = DrainMenuRequestsAsync();
                return IntPtr.Zero;
            }
            if (!_disposed && message == 0x111)
            {
                var command = (uint)wParam.ToUInt64() & 0xFFFF;
                if (command == OpenCommand) { _open(); return IntPtr.Zero; }
                if (command == SettingsCommand) { _openSettings(); return IntPtr.Zero; }
                if (command == ExitCommand) { _exit(); return IntPtr.Zero; }
                if (command == ToggleRecordingCommand) { if (_recordingState().Ready) _toggleRecording(); return IntPtr.Zero; }
                if (command == ToggleStartupCommand) { if (_startupState().CanChange) _toggleStartup(); return IntPtr.Zero; }
            }
        }
        catch (Exception ex) { LifecycleLog.Write("Handle tray notification", ex); }
        return DefSubclassProc(hwnd, message, wParam, lParam);
    }
    private IntPtr CreateMenu()
    {
        var state = _recordingState();
        var startup = _startupState();
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return menu;
        AppendMenu(menu, 0x3, 0, VersionLabel); // Disabled information row.
        AppendMenu(menu, 0x800, 0, null);
        AppendMenu(menu, 0, OpenCommand, L("OpenClipFlow"));
        AppendMenu(menu, state.Ready ? 0u : 0x3u, ToggleRecordingCommand,
            !state.Ready ? L("RecordingUnavailable") : state.Recording ? L("PauseRecording") : L("ResumeRecording"));
        AppendMenu(menu, (startup.CanChange ? 0u : 0x3u) | (startup.Enabled ? 0x8u : 0u), ToggleStartupCommand, L("LaunchAtSignIn"));
        AppendMenu(menu, 0x800, 0, null);
        AppendMenu(menu, 0, SettingsCommand, L("Settings"));
        AppendMenu(menu, 0x800, 0, null);
        AppendMenu(menu, 0, ExitCommand, L("Exit"));
        return menu;
    }
    private void QueueMenu(UIntPtr coordinates)
    {
        var packed = coordinates.ToUInt64();
        var point = new Point { X = (short)(packed & 0xFFFF), Y = (short)(packed >> 16 & 0xFFFF) };
        if (!_version4 || (point.X == -1 && point.Y == -1)) GetCursorPos(out point);

        // Do not restart an in-flight ShowAt for duplicate Shell callbacks.
        var sameAnchor = Math.Abs(point.X - _menuPoint.X) <= 4 && Math.Abs(point.Y - _menuPoint.Y) <= 4;
        if (sameAnchor && _menuOpen && (_opening || _fluentMenu is { IsMenuOpen: true, HasForeground: true })) return;
        _menuPoint = point;
        _menuGeneration++;
        // Finish the current ShowAt before processing the latest coordinates.
        // Canceling from the Shell callback can synchronously reenter the open loop.
        if (_opening) return;
        if (_fluentMenu is { } active) SetForegroundWindow(active.NativeHandle);
        ScheduleMenu();
    }
    private void ScheduleMenu()
    {
        if (!_menuQueued && !_disposed)
            _menuQueued = PostMessage(_window, ShowMenuMessage, UIntPtr.Zero, IntPtr.Zero);
    }
    private void ShowMenu()
    {
        if (_menuOpen || _disposed) return;
        var menu = CreateMenu();
        if (menu == IntPtr.Zero) return;
        _menuOpen = true;
#if DEBUG
        LastMenuCommandForTest = 0;
#endif
        uint command;
        try
        {
            ShowWindow(_menuWindow, 4); // SW_SHOWNOACTIVATE; no taskbar/Alt+Tab entry.
            SetForegroundWindow(_menuWindow);
            // Dispatch after the menu loop ends, so Exit cannot destroy an active menu owner.
            command = TrackPopupMenuEx(menu, 0x2 | 0x80 | 0x100, _menuPoint.X, _menuPoint.Y, _menuWindow, IntPtr.Zero);
#if DEBUG
            LastMenuCommandForTest = command;
#endif
            PostMessage(_menuWindow, 0, UIntPtr.Zero, IntPtr.Zero);
        }
        finally
        {
            ShowWindow(_menuWindow, 0);
            DestroyMenu(menu);
            _menuOpen = false;
        }
        if (_disposed) return;
        if (command is OpenCommand or ExitCommand or ToggleRecordingCommand or ToggleStartupCommand or SettingsCommand)
            PostMessage(_window, 0x111, new UIntPtr(command), IntPtr.Zero);
        else { var data = IconIdentity(); Shell_NotifyIcon(3, ref data); }
    }
    private async Task DrainMenuRequestsAsync()
    {
        _opening = true;
        var generation = _menuGeneration;
        try { await ShowFluentMenuAsync(generation, _menuPoint); }
        finally
        {
            _opening = false;
            if (generation != _menuGeneration) ScheduleMenu();
        }
    }
    private async Task ShowFluentMenuAsync(long generation, Point point, bool retry = true)
    {
        if (_disposed || generation != _menuGeneration) return;
        _menuOpen = true;
#if DEBUG
        LastMenuCommandForTest = 0;
        LastMenuErrorForTest = null;
#endif
        try
        {
            if (_fluentMenu is null)
            {
                var current = new TrayMenuWindow(command =>
                {
#if DEBUG
                    LastMenuCommandForTest = command;
#endif
                    if (!_disposed) PostMessage(_window, 0x111, new UIntPtr(command), IntPtr.Zero);
                });
                _fluentMenu = current;
                current.Dismissed += () => { if (ReferenceEquals(_fluentMenu, current)) _menuOpen = false; };
            }
            var menu = _fluentMenu;
            menu.Dismiss();
            _menuOpen = true;
            // Refresh startup state in the background so the right-click menu appears immediately.
            _ = RefreshStartupForOpenMenuAsync(menu, generation);
            await menu.ShowAsync(point.X, point.Y, _theme(), _recordingState(), _startupState());
            if (generation != _menuGeneration || _disposed) return;
            if (!menu.IsMenuOpen) _menuOpen = false;
        }
        catch (OperationCanceledException) when (generation != _menuGeneration || _disposed)
        {
            if (generation == _menuGeneration) _menuOpen = false;
        }
        catch (Exception ex)
        {
            if (_disposed || generation != _menuGeneration) return;
            LifecycleLog.Write("Show tray menu", ex);
#if DEBUG
            LastMenuErrorForTest = ex.ToString();
#endif
            var failed = _fluentMenu;
            _fluentMenu = null;
            LifecycleLog.TryRun("Close failed tray menu", () => failed?.Shutdown());
            _menuOpen = false;
            if (retry)
            {
                await ShowFluentMenuAsync(generation, _menuPoint, false);
                return;
            }
            // Reserve the modal fallback for a genuinely unavailable WinUI platform.
            if (ex is NotSupportedException or NotImplementedException && !_disposed && generation == _menuGeneration)
                LifecycleLog.TryRun("Show native tray menu", ShowMenu);
        }
    }

    private async Task RefreshStartupForOpenMenuAsync(TrayMenuWindow menu, long generation)
    {
        try
        {
            await _refreshStartup();
            if (!_disposed && generation == _menuGeneration && ReferenceEquals(_fluentMenu, menu) && menu.IsMenuOpen)
                menu.UpdateItems(_recordingState(), _startupState());
        }
        catch (Exception ex) { LifecycleLog.Write("Refresh tray startup state", ex); }
    }
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        IsAvailable = false;
        if (_subclassed) { RemoveWindowSubclass(_window, _callback, 71); _subclassed = false; }
        LifecycleLog.TryRun("Close tray menu window", () => _fluentMenu?.Shutdown());
        var data = IconIdentity();
        Shell_NotifyIcon(2, ref data); // NIM_DELETE identifies the icon by HWND and ID.
        if (_menuWindow != IntPtr.Zero) DestroyWindow(_menuWindow);
        if (_icon != IntPtr.Zero) DestroyIcon(_icon);
    }
    private static IntPtr CreateClipFlowIcon()
    {
        // A small antialiased, transparent version of the two overlapping clipboard outlines.
        const int size = 32, samples = 4;
        var bytes = new byte[40 + size * size * 4 + size * 4];
        void Write(int offset, int value) => BitConverter.GetBytes(value).CopyTo(bytes, offset);
        Write(0, 40); Write(4, size); Write(8, size * 2);
        bytes[12] = 1; bytes[14] = 32; Write(20, size * size * 4);
        static double Distance(double x, double y, double cx, double cy, double w, double h)
        {
            var dx = Math.Abs(x - cx) - (w / 2 - 3);
            var dy = Math.Abs(y - cy) - (h / 2 - 3);
            return Math.Sqrt(Math.Max(dx, 0) * Math.Max(dx, 0) + Math.Max(dy, 0) * Math.Max(dy, 0)) + Math.Min(Math.Max(dx, dy), 0) - 3;
        }
        for (var y = 0; y < size; y++) for (var x = 0; x < size; x++)
        {
            var coverage = 0;
            for (var sy = 0; sy < samples; sy++) for (var sx = 0; sx < samples; sx++)
            {
                var px = x + (sx + .5) / samples; var py = y + (sy + .5) / samples;
                var front = Distance(px, py, 21, 13, 16, 22);
                var back = Distance(px, py, 12, 21, 16, 20);
                if (Math.Abs(front) < 1 || (front > 1 && Math.Abs(back) < 1)) coverage++;
            }
            var alpha = coverage * 255 / (samples * samples);
            var offset = 40 + ((size - y - 1) * size + x) * 4;
            bytes[offset] = (byte)(235 * alpha / 255);
            bytes[offset + 1] = (byte)(158 * alpha / 255);
            bytes[offset + 2] = (byte)(24 * alpha / 255);
            bytes[offset + 3] = (byte)alpha;
        }
        return CreateIconFromResourceEx(bytes, (uint)bytes.Length, true, 0x30000, size, size, 0);
    }
#if DEBUG
    internal static void CheckWindowDestructionForTest()
    {
        var window = CreateWindowEx(0x80, "STATIC", "ClipFlow subclass test", 0x80000000,
            -32000, -32000, 1, 1, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (window == IntPtr.Zero) throw new InvalidOperationException("Could not create the test window.");
        try
        {
            using var tray = new TrayService(window, () => { }, () => { }, () => { }, () => { },
                () => (true, false), () => new(false, false, "StartupUnavailable"),
                () => Task.CompletedTask, () => { }, () => ThemeMode.System);
            using var hotkey = new HotkeyService(window, () => { });
            if (!tray._subclassed || !hotkey.AttachedForTest || !DestroyWindow(window))
                throw new InvalidOperationException("Could not destroy a window with both subclasses attached.");
            window = IntPtr.Zero;
            if (tray._subclassed || hotkey.AttachedForTest || tray.IsAvailable)
                throw new InvalidOperationException("A subclass survived WM_NCDESTROY.");
        }
        finally { if (window != IntPtr.Zero) DestroyWindow(window); }
    }

    internal string TooltipForTest { get; private set; } = "";
    internal string LastNoticeForTest { get; private set; } = "";
    internal uint LastMenuCommandForTest { get; private set; }
    internal string? LastMenuErrorForTest { get; private set; }
    internal async Task<(int X, int Y, IntPtr Window)> MenuItemCenterForTestAsync(uint position)
    {
        if (_fluentMenu?.IsMenuOpen == true)
        {
            var menu = _fluentMenu;
            var result = new TaskCompletionSource<(int X, int Y, IntPtr Window)>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!menu.DispatcherQueue.TryEnqueue(async () =>
            {
                try { result.SetResult(await menu.CommandCenterAsync(position switch { 2 => OpenCommand, 3 => ToggleRecordingCommand, 4 => ToggleStartupCommand, 5 => SettingsCommand, _ => ExitCommand })); }
                catch (Exception ex) { result.SetException(ex); }
            })) throw new InvalidOperationException("标准托盘菜单窗口已关闭。");
            return await result.Task.WaitAsync(TimeSpan.FromSeconds(2));
        }
        throw new InvalidOperationException("标准托盘菜单项尚未显示。");
    }
    internal IntPtr MenuOwnerForTest => _fluentMenu?.NativeHandle ?? _menuWindow;
    internal bool FluentMenuOpenForTest => _fluentMenu?.IsMenuOpen == true;
    internal bool MenuHasFocusForTest
    {
        get { GetWindowThreadProcessId(GetForegroundWindow(), out var process); return FluentMenuOpenForTest && process == Environment.ProcessId; }
    }
    internal (double Width, double Height, bool HostTransparent) CheckLayoutForTest() => _fluentMenu!.CheckLayoutForTest();
    internal bool StandardMenuForTest => _fluentMenu?.UsesStandardMenu == true;
    internal void CancelMenuForTest() => _fluentMenu?.DispatcherQueue.TryEnqueue(() => _fluentMenu.Dismiss());
    internal bool MenuOpenForTest => _menuOpen;
    internal void RequestMenuForTest()
    {
        GetCursorPos(out var point);
        RequestMenuAtForTest(point.X, point.Y);
    }
    internal void RequestMenuAtForTest(int x, int y)
    {
        var packed = (uint)(ushort)x | ((uint)(ushort)y << 16);
        PostMessage(_window, CallbackMessage, new UIntPtr(packed), new IntPtr(0x7B | (IconId << 16)));
    }
    internal void RequestLegacyRightButtonForTest() => PostMessage(_window, CallbackMessage, UIntPtr.Zero, new IntPtr(0x205 | (IconId << 16)));
    internal bool HasShellIcon()
    {
        var identifier = new IconIdentifier { Size = (uint)Marshal.SizeOf<IconIdentifier>(), Window = _window, Id = IconId };
        return Shell_NotifyIconGetRect(ref identifier, out _) == 0;
    }
    internal void RequestRestoreForTest() => PostMessage(_window, CallbackMessage, UIntPtr.Zero, new IntPtr(0x400 | (IconId << 16)));
    internal void RequestExitForTest() => PostMessage(_window, 0x111, new UIntPtr(ExitCommand), IntPtr.Zero);
    internal void RequestStartupToggleForTest() => PostMessage(_window, 0x111, new UIntPtr(ToggleStartupCommand), IntPtr.Zero);
    internal void RecreateForTest()
    {
        var data = Data();
        if (!Shell_NotifyIcon(2, ref data) || HasShellIcon())
            throw new InvalidOperationException("Could not remove the shell tray icon before testing taskbar recreation.");
        PostMessage(_window, _taskbarCreated, UIntPtr.Zero, IntPtr.Zero);
    }
    internal string[] FluentMenuLabelsForTest()
    {
        var menu = _fluentMenu ?? throw new InvalidOperationException("标准托盘菜单尚未初始化。");
        menu.UpdateItems(_recordingState(), _startupState());
        return menu.MenuLabelsForTest;
    }
    internal string[] MenuLabelsForTest()
    {
        var menu = CreateMenu();
        try
        {
            return new[] { 0u, 2u, 3u, 4u, 6u, 8u }.Select(position =>
            {
                var text = new System.Text.StringBuilder(128);
                GetMenuString(menu, position, text, text.Capacity, 0x400);
                return text.ToString();
            }).ToArray();
        }
        finally { DestroyMenu(menu); }
    }
    [StructLayout(LayoutKind.Sequential)] private struct IconIdentifier { public uint Size; public IntPtr Window; public uint Id; public Guid Guid; }
    [DllImport("shell32")] private static extern int Shell_NotifyIconGetRect(ref IconIdentifier identifier, out Rect rect);
    [DllImport("user32", CharSet = CharSet.Unicode, EntryPoint = "GetMenuStringW")] private static extern int GetMenuString(IntPtr menu, uint item, System.Text.StringBuilder text, int count, uint flags);
#endif
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct NotifyIconData
    {
        public uint Size; public IntPtr Window; public uint Id, Flags, Callback; public IntPtr Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags; public Guid Guid; public IntPtr BalloonIcon;
    }
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate IntPtr SubclassProc(IntPtr hwnd, uint message, UIntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr data);
    [DllImport("shell32", CharSet = CharSet.Unicode, EntryPoint = "Shell_NotifyIconW")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool Shell_NotifyIcon(uint command, ref NotifyIconData data);
    [DllImport("comctl32")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowSubclass(IntPtr hwnd, SubclassProc callback, UIntPtr id, UIntPtr data);
    [DllImport("comctl32")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool RemoveWindowSubclass(IntPtr hwnd, SubclassProc callback, UIntPtr id);
    [DllImport("comctl32")] private static extern IntPtr DefSubclassProc(IntPtr hwnd, uint message, UIntPtr wParam, IntPtr lParam);
    [DllImport("user32", CharSet = CharSet.Unicode, EntryPoint = "RegisterWindowMessageW")] private static extern uint RegisterWindowMessage(string name);
    [DllImport("user32")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32")] private static extern IntPtr CreatePopupMenu();
    [DllImport("user32", CharSet = CharSet.Unicode, EntryPoint = "AppendMenuW")] private static extern bool AppendMenu(IntPtr menu, uint flags, UIntPtr id, string? text);
    [DllImport("user32")] private static extern bool DestroyMenu(IntPtr menu);
    [DllImport("user32")] private static extern uint TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr hwnd, IntPtr parameters);
    [DllImport("user32", CharSet = CharSet.Unicode, EntryPoint = "CreateWindowExW")] private static extern IntPtr CreateWindowEx(uint exStyle, string className, string title, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);
    [DllImport("user32")] private static extern bool ShowWindow(IntPtr hwnd, int command);
    [DllImport("user32")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32")] private static extern bool PostMessage(IntPtr hwnd, uint message, UIntPtr wParam, IntPtr lParam);
    [DllImport("user32")] private static extern IntPtr CreateIconFromResourceEx(byte[] data, uint length, [MarshalAs(UnmanagedType.Bool)] bool icon, uint version, int width, int height, uint flags);
    [DllImport("user32")] private static extern bool DestroyIcon(IntPtr icon);
    [DllImport("user32", CharSet = CharSet.Unicode, EntryPoint = "LoadImageW")] private static extern IntPtr LoadImage(IntPtr instance, string path, uint type, int width, int height, uint flags);
    [DllImport("user32")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32")] private static extern int GetSystemMetricsForDpi(int index, uint dpi);
    [DllImport("user32")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
}
