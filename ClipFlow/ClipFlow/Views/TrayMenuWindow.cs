using static ClipFlow.Core.LocalizedStrings;
using System.Runtime.InteropServices;
using ClipFlow.Core;
using ClipFlow.Services;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.Graphics;

namespace ClipFlow.Views;

// The window only supplies a XamlRoot and activation target. WinUI owns the
// actual popup, its material, layout, check marks, focus and light dismissal.
internal sealed class TrayMenuWindow : Window
{
    // Match WinUI's mouse/keyboard padding even if Shell activation supplies no input device.
    private static readonly Thickness CompactPadding = new(11, 4, 11, 5);
    private readonly Grid _root = new();
    private MenuFlyout _menu = null!;
    private readonly Dictionary<uint, MenuFlyoutItemBase> _commands = [];
    private readonly Action<uint> _invoke;
    private AlignedToggleMenuFlyoutItem _startupItem = null!;
    private (bool Ready, bool Recording)? _lastRecording;
    private string? _startupDescription;
    private CancellationTokenSource? _show;
    private TaskCompletionSource? _popupClosed;
    private TaskCompletionSource? _popupOpened;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _hideTimer;
    private volatile bool _disposed, _open, _popupOpen, _standardMenu;
    private bool _closing, _shutdown, _commandInvoked;
    internal IntPtr NativeHandle { get; }
    internal bool IsMenuOpen => !_disposed && _open && _popupOpen;
    internal bool HasForeground
    {
        get
        {
            if (_disposed || !_open) return false;
            GetWindowThreadProcessId(GetForegroundWindow(), out var process);
            return process == Environment.ProcessId;
        }
    }
    internal event Action? Dismissed;

    internal TrayMenuWindow(Action<uint> invoke)
    {
        _invoke = invoke;
        NativeHandle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        Content = _root;
        AppWindow.SetPresenter(OverlappedPresenter.CreateForContextMenu());
        try { AppWindow.IsShownInSwitchers = false; } catch (NotImplementedException) { }
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(false, false);
            // The notification-area overflow is topmost. Its menu must share
            // that z-order band; foreground activation alone cannot raise it.
            presenter.IsAlwaysOnTop = true;
            presenter.IsResizable = false; presenter.IsMaximizable = false; presenter.IsMinimizable = false;
            presenter.PreferredMinimumWidth = 1; presenter.PreferredMinimumHeight = 1;
        }
        // A 1x1 WinUI window still gets a rounded DWM outline and shadow.
        // Make only the activation owner transparent before its first Show.
        // MenuFlyout renders in a separate popup HWND.
        const int extendedStyle = -20, layered = 0x80000;
        const uint alpha = 2;
        SetWindowLong(NativeHandle, extendedStyle, GetWindowLong(NativeHandle, extendedStyle) | layered);
        if (!SetLayeredWindowAttributes(NativeHandle, 0, 0, alpha))
        {
            var error = Marshal.GetLastWin32Error();
            Close();
            throw new System.ComponentModel.Win32Exception(error);
        }
        UiLanguage.BindLanguage(_root);
        _hideTimer = DispatcherQueue.CreateTimer();
        _hideTimer.Interval = TimeSpan.FromMilliseconds(150);
        _hideTimer.IsRepeating = false;
        _hideTimer.Tick += (_, _) =>
        {
            if (!_open && !_disposed && !_shutdown)
            {
                // Keep the close barrier. If Closed never arrives, ShowAsync will
                // retire this flyout rather than let late callbacks affect its successor.
                _popupOpen = false;
                AppWindow.Hide();
            }
        };
        BuildMenu();
        Activated += (_, args) =>
        {
            Trace("Activated: " + args.WindowActivationState);
            if (_open && _popupOpen && args.WindowActivationState == WindowActivationState.Deactivated)
            {
                GetWindowThreadProcessId(GetForegroundWindow(), out var process);
                if (process != Environment.ProcessId) Dismiss();
            }
        };
        AppWindow.Closing += (_, args) => { if (!_shutdown) { args.Cancel = true; Dismiss(); } };
        Closed += (_, _) =>
        {
            _disposed = true;
            _hideTimer?.Stop();
            _show?.Cancel();
            if (_open) { _open = false; Dismissed?.Invoke(); }
            _root.ClearValue(FrameworkElement.LanguageProperty);
            ClearMenuBindings();
        };
    }

    private void ClearMenuBindings()
    {
        foreach (var item in _commands.Values)
            item.ClearValue(item is ToggleMenuFlyoutItem ? ToggleMenuFlyoutItem.TextProperty : MenuFlyoutItem.TextProperty);
        _startupItem?.ClearValue(ToolTipService.ToolTipProperty);
    }

    private void BuildMenu()
    {
        _commandInvoked = _closing = false;
        var previous = _menu;
        var menu = new MenuFlyout { ShouldConstrainToRootBounds = false, AreOpenCloseAnimationsEnabled = false };
        _menu = menu; // Ignore even synchronous callbacks from the retiring menu.
        if (previous is not null)
        {
            try { previous.Hide(); } catch { }
            ClearMenuBindings();
            _commands.Clear();
            _lastRecording = null;
            _startupDescription = null;
        }
        _popupOpen = false;
        _popupClosed = null;
        _popupOpened = null;

        _startupItem = new AlignedToggleMenuFlyoutItem
        {
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = CompactPadding
        };
        CreateItems();
        menu.Opened += (sender, _) =>
        {
            if (!ReferenceEquals(sender, _menu)) return;
            Trace($"Opened active={_open} pending={_popupOpened is not null} disposed={_disposed}");
            _standardMenu = _menu.Items.All(item => item is MenuFlyoutItem or ToggleMenuFlyoutItem or MenuFlyoutSeparator);
            if (!_open || _disposed || _popupOpened is null) { _menu.Hide(); return; }
            _popupOpen = true;
            _popupOpened?.TrySetResult();
        };
        menu.Closing += (sender, _) =>
        {
            if (!ReferenceEquals(sender, _menu)) return;
            Trace("Closing");
            _closing = true;
            _popupOpen = false;
        };
        menu.Closed += (sender, _) =>
        {
            if (!ReferenceEquals(sender, _menu)) return;
            Trace("Closed");
            _closing = false;
            _popupOpen = false;
            _popupClosed?.TrySetResult();
            _popupClosed = null;
            if (_popupOpened is not null) HideOwner();
            else if (!_open && !_disposed && !_shutdown)
            {
                _hideTimer?.Stop();
                AppWindow.Hide();
            }
        };
    }

    private void CreateItems()
    {
        _menu.Items.Add(Align(new MenuFlyoutItem { Text = AppInfo.VersionLabel, IsEnabled = false }));
        _menu.Items.Add(new MenuFlyoutSeparator());
        var openIcon = (DataTemplate)Application.Current.Resources["OpenClipFlowTrayIconTemplate"];
        Add(TrayService.OpenCommand, "OpenClipFlow", (PathIcon)openIcon.LoadContent());
        Add(TrayService.ToggleRecordingCommand, "RecordingUnavailable", RecordingIcon.Create(false), false);
        _menu.Items.Add(new MenuFlyoutSeparator());
        UiLanguage.Bind(_startupItem, ToggleMenuFlyoutItem.TextProperty, "LaunchAtSignIn");
        _startupItem.Click += (_, _) => Select(TrayService.ToggleStartupCommand);
        _menu.Items.Add(_startupItem); _commands[TrayService.ToggleStartupCommand] = _startupItem;
        _menu.Items.Add(new MenuFlyoutSeparator());
        Add(TrayService.SettingsCommand, "Settings", "\uE713");
        _menu.Items.Add(new MenuFlyoutSeparator());
        Add(TrayService.ExitCommand, "Exit", "\uE7E8");
    }

    internal void UpdateItems((bool Ready, bool Recording) recording, StartupSnapshot startup)
    {
        if (_lastRecording != recording)
        {
            var item = (MenuFlyoutItem)_commands[TrayService.ToggleRecordingCommand];
            item.IsEnabled = recording.Ready;
            item.Icon = RecordingIcon.Create(recording.Recording);
            UiLanguage.Bind(item, MenuFlyoutItem.TextProperty,
                !recording.Ready ? "RecordingUnavailable" : recording.Recording ? "PauseRecording" : "ResumeRecording");
            _lastRecording = recording;
        }
        _startupItem.IsChecked = startup.Enabled;
        _startupItem.IsEnabled = startup.CanChange;
        if (_startupDescription != startup.DescriptionKey)
        {
            UiLanguage.Bind(_startupItem, ToolTipService.ToolTipProperty, startup.DescriptionKey);
            _startupDescription = startup.DescriptionKey;
        }
    }

    internal async Task ShowAsync(int x, int y, ThemeMode theme, (bool Ready, bool Recording) recording, StartupSnapshot startup)
    {
        if (_disposed || _shutdown || _open) return;
        _hideTimer?.Stop();
        _open = true;
        using var show = new CancellationTokenSource();
        _show = show;
        var timeout = TimeSpan.FromSeconds(2);
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnLoaded(object sender, RoutedEventArgs args) => loaded.TrySetResult();
        _root.Loaded += OnLoaded;
        try
        {
            var work = DisplayArea.GetFromPoint(new PointInt32(x, y), DisplayAreaFallback.Nearest).WorkArea;
            AppWindow.MoveAndResize(new RectInt32(Math.Clamp(x, work.X, work.X + work.Width - 1),
                Math.Clamp(y, work.Y, work.Y + work.Height - 1), 1, 1));
            AppWindow.Show();
            Activate(); SetForegroundWindow(NativeHandle);
            if (_popupClosed is { } closing)
            {
                try { await closing.Task.WaitAsync(TimeSpan.FromMilliseconds(45), show.Token); }
                catch (TimeoutException)
                {
                    // Swap in a fresh MenuFlyout on the existing warm Window instead of stalling or rebuilding the Window.
                    BuildMenu();
                }
            }
            show.Token.ThrowIfCancellationRequested();
            // A selected row can retain pointer state when the popup closes during Click.
            // Reuse the host, but start the next command with fresh rows.
            if (_commandInvoked) BuildMenu();
            _root.RequestedTheme = theme switch { ThemeMode.Light => ElementTheme.Light, ThemeMode.Dark => ElementTheme.Dark, _ => ElementTheme.Default };
            UpdateItems(recording, startup);
            if (_root.XamlRoot is null) await loaded.Task.WaitAsync(timeout, show.Token);
            show.Token.ThrowIfCancellationRequested();
            var activated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () => activated.TrySetResult()))
                throw new InvalidOperationException(L("TrayMenuDispatchFailed"));
            await activated.Task.WaitAsync(timeout, show.Token);
            show.Token.ThrowIfCancellationRequested();
            SetForegroundWindow(NativeHandle);
            await OpenFlyoutAsync(recording, startup, show.Token);
        }
        catch (OperationCanceledException) when (show.IsCancellationRequested) { }
        catch
        {
            if (ReferenceEquals(_show, show)) Dismiss();
            throw;
        }
        finally
        {
            _root.Loaded -= OnLoaded;
            if (ReferenceEquals(_show, show)) _show = null;
        }
    }

    private async Task OpenFlyoutAsync((bool Ready, bool Recording) recording, StartupSnapshot startup, CancellationToken token)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            token.ThrowIfCancellationRequested();
            Trace("ShowAt");
            var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _popupOpened = opened;
            // Hide can arrive between ShowAt and Opened. An outstanding Closed must
            // never be mistaken for the next popup's dismissal.
            _popupClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _menu.ShowAt(_root, new FlyoutShowOptions { Placement = FlyoutPlacementMode.TopEdgeAlignedLeft });
            try
            {
                await opened.Task.WaitAsync(TimeSpan.FromMilliseconds(attempt == 0 ? 220 : 450), token);
                return;
            }
            catch (TimeoutException) when (attempt == 0 && !token.IsCancellationRequested)
            {
                // A rapid re-open can leave a MenuFlyout wedged; swap to a clean MenuFlyout on the same warm host.
                BuildMenu();
                UpdateItems(recording, startup);
                SetForegroundWindow(NativeHandle);
            }
        }
    }

    private static MenuFlyoutItem Align(MenuFlyoutItem item)
    {
        item.HorizontalContentAlignment = HorizontalAlignment.Left;
        item.Padding = CompactPadding;
        // The toggle draws its checkmark in the icon slot, so the ordinary rows only need one gutter.
        item.Resources["MenuFlyoutItemPlaceholderThemeThickness"] = new Thickness(0);
        item.Resources["MenuFlyoutItemDoublePlaceholderThemeThickness"] = new Thickness(28, 0, 0, 0);
        return item;
    }

    private void Add(uint command, string textKey, string glyph) => Add(command, textKey, new FontIcon { Glyph = glyph });

    private void Add(uint command, string textKey, IconElement icon, bool enabled = true)
    {
        var item = Align(new MenuFlyoutItem { Icon = icon, IsEnabled = enabled });
        UiLanguage.Bind(item, MenuFlyoutItem.TextProperty, textKey);
        item.Click += (_, _) => Select(command);
        _menu.Items.Add(item); _commands[command] = item;
    }
    // MenuFlyout closes itself on selection. A second Hide here can race the next ShowAt.
    private void Select(uint command)
    {
        if (_disposed || _commandInvoked) return;
        _commandInvoked = true;
        Trace($"Command invoked {command:X}");
        _invoke(command);
    }
    private void HideOwner()
    {
        if (!_open || _disposed) return;
        _open = false;
        _popupOpen = false;
        _popupOpened = null;
        _show?.Cancel();
        // Keep the host pumping briefly until WinUI delivers Closed, with a safety fallback timer.
        try
        {
            if (_popupClosed is null)
            {
                _hideTimer?.Stop();
                AppWindow.Hide();
            }
            else _hideTimer?.Start();
        }
        finally { Dismissed?.Invoke(); }
    }
    internal void Dismiss()
    {
        if (!_open || _disposed) return;
        try { if (!_closing && _popupClosed is not null) _menu.Hide(); }
        finally { HideOwner(); }
    }
    internal void Shutdown()
    {
        if (_shutdown || _disposed) return;
        _shutdown = true;
        try { Dismiss(); }
        finally { Close(); }
    }

    [System.Diagnostics.Conditional("DEBUG")]
    private void Trace(string message)
    {
        var path = Environment.GetEnvironmentVariable("CLIPFLOW_TEST_DATA_ROOT");
        if (path is not null) File.AppendAllText(Path.Combine(path, "tray-menu-trace.txt"), $"{DateTime.UtcNow:O} {message}; foreground={GetForegroundWindow()}; owner={NativeHandle}\n");
    }

#if DEBUG
    internal IReadOnlyDictionary<uint, MenuFlyoutItemBase> CommandsForTest => _commands;
    internal string OpenLabelForTest => ((MenuFlyoutItem)_commands[TrayService.OpenCommand]).Text;

    internal (double Width, double Height, bool HostTransparent) CheckLayoutForTest()
    {
        var invisible = GetLayeredWindowAttributes(NativeHandle, out _, out var opacity, out var flags)
            && (flags & 2) != 0 && opacity == 0;
        GetWindowRect(NativeHandle, out var rect);
        var hit = GetAncestor(WindowFromPoint(new Point { X = rect.Left, Y = rect.Top }), 2);
        var rows = _menu.Items.Where(item => item is not MenuFlyoutSeparator).ToArray();
        var row = rows[0];
        if (rows.Any(item => item.ActualHeight <= 0 || Math.Abs(item.ActualHeight - row.ActualHeight) > 1 ||
            item.Padding != CompactPadding))
            throw new InvalidOperationException("Tray menu rows have inconsistent density.");
        return (row.ActualWidth, row.ActualHeight, invisible && hit != NativeHandle);
    }
    [DllImport("user32")] private static extern bool GetLayeredWindowAttributes(IntPtr window, out uint color, out byte alpha, out uint flags);

    internal bool StartupCheckAlignedForTest
    {
        get
        {
            var open = ((MenuFlyoutItem)_commands[TrayService.OpenCommand]).Icon;
            var check = ((ToggleMenuFlyoutItem)_commands[TrayService.ToggleStartupCommand]).Icon;
            var first = open.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(open.ActualWidth / 2, 0));
            var second = check.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(check.ActualWidth / 2, 0));
            var openItem = (MenuFlyoutItem)_commands[TrayService.OpenCommand];
            var iconInset = open.TransformToVisual(openItem).TransformPoint(new Windows.Foundation.Point(0, 0)).X;
            return Math.Abs(first.X - second.X) < 1 && iconInset is >= 0 and < 24;
        }
    }
    internal async Task<(int X, int Y, IntPtr Window)> CommandCenterAsync(uint command)
    {
        var peer = FrameworkElementAutomationPeer.CreatePeerForElement(_commands[command]);
        var bounds = peer.GetBoundingRectangle();
        if (bounds.Width <= 0 || bounds.Height <= 0) throw new InvalidOperationException("标准菜单项尚未显示");
        // The in-process peer reports physical coordinates relative to the
        // XamlRoot's owner. UIA's external provider normally maps them to screen.
        var popups = new List<IntPtr>();
        EnumThreadWindows(GetCurrentThreadId(), (window, _) =>
        {
            if (IsWindowVisible(window))
            {
                var name = new System.Text.StringBuilder(256);
                GetClassName(window, name, name.Capacity);
                Trace($"Visible window={window}; class={name}; owner={GetAncestor(window, 3)}");
                if (name.ToString().Contains("Popup", StringComparison.Ordinal) && GetAncestor(window, 3) == NativeHandle) popups.Add(window);
            }
            return true;
        }, IntPtr.Zero);
        if (popups.Count != 1 || !GetWindowRect(popups[0], out var rect)) throw new InvalidOperationException("无法唯一定位标准菜单弹出窗口");
        var center = new Point { X = (int)Math.Round(bounds.X + bounds.Width / 2), Y = (int)Math.Round(bounds.Y + bounds.Height / 2) };
        if (!ClientToScreen(NativeHandle, ref center)) throw new InvalidOperationException("无法读取标准菜单项的屏幕坐标");
        Trace($"Command {command:X}: bounds={bounds}; popup={rect.Left},{rect.Top},{rect.Right},{rect.Bottom}; point={center.X},{center.Y}; hit={GetAncestor(WindowFromPoint(center), 2)}");
        var path = Environment.GetEnvironmentVariable("CLIPFLOW_TEST_DATA_ROOT");
        if (GetAncestor(WindowFromPoint(center), 2) != popups[0]) throw new InvalidOperationException("标准菜单项被其他窗口遮挡，停止点击");
        if (path is not null && Diagnostics.NativeWindowCapture.Enabled)
        {
            var file = command == TrayService.ToggleStartupCommand ? ((ToggleMenuFlyoutItem)_commands[command]).IsChecked ? "tray-menu-startup-checked.png" : "tray-menu-startup.png"
                : _commands[command] is MenuFlyoutItem item && item.Text == L("PauseRecording") ? "tray-menu-pause.png" : "tray-menu.png";
            await Diagnostics.NativeWindowCapture.SaveAsync(popups[0], Path.Combine(path, file), NativeHandle);
        }
        return (center.X, center.Y, popups[0]);
    }
    internal string[] MenuLabelsForTest => _menu.Items.OfType<MenuFlyoutItem>().Select(item => item.Text).ToArray();
    internal bool UsesStandardMenu => IsMenuOpen && _standardMenu;
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    private delegate bool EnumWindowProc(IntPtr window, IntPtr data);
    [DllImport("user32")] private static extern bool EnumThreadWindows(uint thread, EnumWindowProc callback, IntPtr data);
    [DllImport("kernel32")] private static extern uint GetCurrentThreadId();
    [DllImport("user32")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32", CharSet = CharSet.Unicode, EntryPoint = "GetClassNameW")] private static extern int GetClassName(IntPtr window, System.Text.StringBuilder name, int count);
    [DllImport("user32")] private static extern bool GetWindowRect(IntPtr window, out Rect rect);
    [DllImport("user32")] private static extern bool ClientToScreen(IntPtr window, ref Point point);
    [DllImport("user32")] private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
#endif
    [DllImport("user32", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("user32", EntryPoint = "SetWindowLongW")] private static extern int SetWindowLong(IntPtr window, int index, int value);
    [DllImport("user32", SetLastError = true)] private static extern bool SetLayeredWindowAttributes(IntPtr window, uint color, byte alpha, uint flags);
    [DllImport("user32")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
}
