using static ClipFlow.Core.LocalizedStrings;
using ClipFlow.Core;
using ClipFlow.Services;
using ClipFlow.ViewModels;
using ClipFlow.Views;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;

namespace ClipFlow;

public sealed partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly ThemeService _themes;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _feedbackTimer;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _shortcutRetry;
    private readonly TrayService _tray;
    private readonly HotkeyService _hotkey;
    private QuickHistoryWindow? _quickHistory;
    private Window? _imageWindow;
#if DEBUG
    internal Window? ImageWindowForTest => _imageWindow;
#endif
    private bool _exiting, _isActive;
    private bool _dialogOpen;
    public MainWindow()
    {
        InitializeComponent();
        UiLanguage.BindLanguage(Root);
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "ClipFlow.ico"));
        var customTitleBar = WindowCompatibility.UseCustomTitleBar;
        ExtendsContentIntoTitleBar = customTitleBar;
        if (customTitleBar)
        {
            if (WindowCompatibility.UseLegacyCaptionButtons)
            {
                AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Collapsed;
                LegacyCaptionButtons.Visibility = Visibility.Visible;
            }
            SetTitleBar(AppTitleBar);
        }
        else
        {
            AppTitleBar.Visibility = Visibility.Collapsed;
            Root.RowDefinitions[0].Height = new GridLength(0);
        }
        if (WindowCompatibility.UseLegacyCaptionButtons)
        {
            Application.Current.Resources["ContentControlThemeFontFamily"] = new Microsoft.UI.Xaml.Media.FontFamily("Segoe UI");
            Application.Current.Resources["SymbolThemeFontFamily"] = new Microsoft.UI.Xaml.Media.FontFamily("Segoe MDL2 Assets");
        }
        AppWindow.Changed += (_, _) => UpdateCaptionState();
        ResizeInDips(1100, 760);
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            var scale = WindowScale;
            presenter.PreferredMinimumWidth = (int)(760 * scale);
            presenter.PreferredMinimumHeight = (int)(560 * scale);
        }
        _themes = new ThemeService(this, Root);
        _feedbackTimer = DispatcherQueue.CreateTimer();
        _feedbackTimer.Interval = TimeSpan.FromSeconds(3); _feedbackTimer.IsRepeating = false;
        _feedbackTimer.Tick += (_, _) => Feedback.IsOpen = false;
        _shortcutRetry = DispatcherQueue.CreateTimer();
        _shortcutRetry.Interval = TimeSpan.FromSeconds(2);
        _shortcutRetry.Tick += (_, _) => RefreshShortcutCheck();
        Feedback.Closed += (_, _) => Feedback.Visibility = Visibility.Collapsed;
        _viewModel = new MainViewModel(DispatcherQueue);
        _viewModel.AppearanceChanged += _themes.ApplySettings;
        _viewModel.Notice += ShowNotice;
        _viewModel.LanguageChanged += RefreshLanguage;
        _viewModel.ConfirmClear = ConfirmClearAsync;
        _viewModel.DetailRequested = ShowDetailAsync;
        Root.DataContext = _viewModel;
        Navigation.SelectedItem = RecentItem;
        Navigation.RegisterPropertyChangedCallback(NavigationView.IsPaneOpenProperty, (_, _) =>
            PaneFooterText.Visibility = Navigation.IsPaneOpen ? Visibility.Visible : Visibility.Collapsed);
        Root.Loaded += OnLoaded;
        _tray = new TrayService(WinRT.Interop.WindowNative.GetWindowHandle(this), RestoreWindow, OpenSettingsFromTray, () => _ = ExitAsync(),
            () => _viewModel.ToggleRecordingCommand.Execute(null), () => (_viewModel.IsReady, _viewModel.RecordingEnabled),
            () => _viewModel.StartupStatus,
            _viewModel.RefreshStartupAsync, () => _ = _viewModel.SetStartupAsync(!_viewModel.StartupEnabled), () => _viewModel.Settings.Theme);
        _viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainViewModel.RecordingEnabled))
            {
                _tray.RefreshTooltip();
                RecordingAction.Content = RecordingIcon.CreateForHeader(_viewModel.RecordingEnabled);
            }
            if (args.PropertyName == nameof(MainViewModel.SettingsVisibility)) RefreshShortcutCheck();
        };
        RecordingAction.Content = RecordingIcon.CreateForHeader(_viewModel.RecordingEnabled);
        _hotkey = new HotkeyService(WinRT.Interop.WindowNative.GetWindowHandle(this), () => _ = ToggleQuickHistoryAsync());
        _viewModel.RegisterShortcut = _hotkey.Register;
        _viewModel.AppearanceChanged += ApplyShortcut;
        AppWindow.Closing += (_, args) =>
        {
            if (!_exiting && _tray.IsAvailable) { args.Cancel = true; AppWindow.Hide(); }
        };
        Closed += (_, _) => { _imageWindow?.Close(); _shortcutRetry.Stop(); _hotkey.Dispose(); _quickHistory?.Shutdown(); _tray.Dispose(); _feedbackTimer.Stop(); _viewModel.Dispose(); };
        Activated += (_, args) =>
        {
            _isActive = args.WindowActivationState != WindowActivationState.Deactivated;
            AppTitleBar.Opacity = _isActive ? 1 : .7;
            if (_isActive) _ = _viewModel.RefreshStartupAsync();
            RefreshShortcutCheck();
        };
    }

    private void RefreshLanguage()
    {
        _tray.RefreshTooltip();
        UpdateCaptionState();
        _quickHistory?.RefreshLanguage();
        Feedback.IsOpen = false;
    }
    private void ApplyShortcut(AppSettings settings)
    {
#if DEBUG
        // Other isolated fixtures must not steal the running user's shortcut.
        if (Environment.GetEnvironmentVariable("CLIPFLOW_SELF_TEST") is not null) return;
#endif
        _viewModel.SetShortcutConflict(!_hotkey.Register(settings.HotkeyModifiers, settings.HotkeyKey));
        if (ShouldCheckShortcut && !_shortcutRetry.IsRunning) _shortcutRetry.Start();
        else if (!ShouldCheckShortcut) _shortcutRetry.Stop();
    }
    private bool ShouldCheckShortcut => !_exiting && _isActive && _viewModel.HasShortcutConflict &&
        _viewModel.SettingsVisibility == Visibility.Visible;

    private void RefreshShortcutCheck()
    {
        if (ShouldCheckShortcut) ApplyShortcut(_viewModel.Settings);
        else _shortcutRetry.Stop();
    }
    private async Task ToggleQuickHistoryAsync()
    {
        if (_exiting || !_viewModel.IsReady || SettingsContent.IsCapturingShortcut) return;
        if (_quickHistory?.IsShowing == true) { _quickHistory.Dismiss(); return; }
        var pasteTarget = PasteTarget.Capture();
        try
        {
            _quickHistory ??= new QuickHistoryWindow(_viewModel);
            await _quickHistory.ShowAsync(pasteTarget);
        }
        catch (Exception ex)
        {
#if DEBUG
            if (Environment.GetEnvironmentVariable("CLIPFLOW_TEST_DATA_ROOT") is not null)
                await File.WriteAllTextAsync(Path.Combine(_viewModel.Store.RootPath, "picker-errors.txt"), ex.ToString());
#endif
            _viewModel.ReportError(ex);
        }
    }
    private void CaptionMinimize_Click(object sender, RoutedEventArgs e)
    {
        if (AppWindow.Presenter is OverlappedPresenter presenter) presenter.Minimize();
    }
    private void CaptionMaximize_Click(object sender, RoutedEventArgs e)
    {
        if (AppWindow.Presenter is not OverlappedPresenter presenter) return;
        if (presenter.State == OverlappedPresenterState.Maximized) presenter.Restore();
        else presenter.Maximize();
    }
    private void CaptionClose_Click(object sender, RoutedEventArgs e) =>
        PostMessage(WinRT.Interop.WindowNative.GetWindowHandle(this), 0x10, UIntPtr.Zero, IntPtr.Zero);
    private void UpdateCaptionState()
    {
        var maximized = AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized };
        CaptionMaximizeGlyph.Glyph = maximized ? "\uE923" : "\uE922";
        var label = maximized ? L("RestoreWindow") : L("MaximizeWindow");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(CaptionMaximize, label);
        ToolTipService.SetToolTip(CaptionMaximize, maximized ? L("Restore") : L("Maximize"));
    }
    [System.Runtime.InteropServices.DllImport("user32")] private static extern bool PostMessage(IntPtr hwnd, uint message, UIntPtr wParam, IntPtr lParam);
    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Root.Loaded -= OnLoaded;
        PaneFooterText.Visibility = Navigation.IsPaneOpen ? Visibility.Visible : Visibility.Collapsed;
        await InitializeWindowAsync();
        if (!_tray.IsAvailable) ShowNotice(L("TrayUnavailable"), true);
#if DEBUG
        if (Environment.GetEnvironmentVariable("CLIPFLOW_SELF_TEST") == "quick-check" && Environment.GetEnvironmentVariable("CLIPFLOW_TEST_DATA_ROOT") is not null)
        {
            await Diagnostics.QuickFeaturesScenario.RunAsync(_viewModel, this, Root, () => _quickHistory, NavigateForTest);
            await ExitAsync();
        }
        else if (Environment.GetEnvironmentVariable("CLIPFLOW_SELF_TEST") == "quick-paging-check" && Environment.GetEnvironmentVariable("CLIPFLOW_TEST_DATA_ROOT") is not null)
        {
            await Diagnostics.QuickFeaturesScenario.RunPagingAsync(_viewModel);
            await ExitAsync();
        }
        else if (Environment.GetEnvironmentVariable("CLIPFLOW_SELF_TEST") == "startup-check" && Environment.GetEnvironmentVariable("CLIPFLOW_TEST_DATA_ROOT") is not null)
        {
            NavigateForTest("settings");
            try { await Diagnostics.StartupScenario.CheckNativeAsync(_viewModel, Root, _tray); }
            finally { await ExitAsync(); }
        }
        else if (Environment.GetEnvironmentVariable("CLIPFLOW_SELF_TEST") == "chrome-check" && Environment.GetEnvironmentVariable("CLIPFLOW_TEST_DATA_ROOT") is not null)
        {
            try
            {
                RestoreWindow(); await Task.Delay(500);
                await Diagnostics.BackdropScenario.RunAsync(this, _themes, Root, _viewModel.Store.RootPath);
            }
            finally { await ExitAsync(); }
        }
        else if (Environment.GetEnvironmentVariable("CLIPFLOW_SELF_TEST") == "1" && Environment.GetEnvironmentVariable("CLIPFLOW_TEST_DATA_ROOT") is not null)
        {
            await Diagnostics.IntegrationScenario.RunAsync(_viewModel, this, Root, NavigateForTest,
                ResizeInDips, CreateDetailDialog,
                () => Diagnostics.BackdropScenario.RunAsync(this, _themes, Root, _viewModel.Store.RootPath), RestoreWindow,
                setText => Diagnostics.FeatureScenario.RunAsync(_viewModel, this, _themes, Root, setText, NavigateForTest));
            await ExitAsync();
        }
        else if (Environment.GetEnvironmentVariable("CLIPFLOW_SELF_TEST") == "restart-check" && Environment.GetEnvironmentVariable("CLIPFLOW_TEST_DATA_ROOT") is not null)
        {
            await Diagnostics.IntegrationScenario.CheckRestartAsync(_viewModel, Root, NavigateForTest);
            await ExitAsync();
        }
        else if (Environment.GetEnvironmentVariable("CLIPFLOW_SELF_TEST") == "tray-check" && Environment.GetEnvironmentVariable("CLIPFLOW_TEST_DATA_ROOT") is not null)
        {
            await Diagnostics.TrayScenario.RunAsync(_viewModel, this, _tray);
            _tray.RequestExitForTest();
        }
        else if (Environment.GetEnvironmentVariable("CLIPFLOW_SELF_TEST") == "pan-check" && Environment.GetEnvironmentVariable("CLIPFLOW_TEST_DATA_ROOT") is not null)
        {
            try { await Diagnostics.PanScenario.RunAsync(_viewModel, this, Root, CreateDetailDialog); }
            finally { await ExitAsync(); }
        }
#endif
    }
    private Task? _initialization;
    private Task InitializeWindowAsync() => _initialization ??= InitializeCoreAsync();
    private async Task InitializeCoreAsync()
    {
        await _viewModel.InitializeAsync();
        await _viewModel.RefreshStartupAsync();
    }
    internal async Task StartInBackgroundAsync()
    {
        Root.Loaded -= OnLoaded;
        if (_tray.IsAvailable) AppWindow.Hide();
        await InitializeWindowAsync();
        if (!_tray.IsAvailable) Activate();
    }
#if DEBUG
    internal async Task CheckBackgroundForTestAsync()
    {
        try { await Diagnostics.StartupScenario.CheckBackgroundAsync(_viewModel, this, _tray, _themes); }
        finally { await ExitAsync(); }
    }
#endif
    private void OpenSettingsFromTray()
    {
        Navigation.SelectedItem = Navigation.FooterMenuItems.OfType<NavigationViewItem>().First(item => Equals(item.Tag, "settings"));
        RestoreWindow();
    }

    internal void RestoreWindow()
    {
        if (_exiting) return;
        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter presenter && presenter.State == OverlappedPresenterState.Minimized)
            presenter.Restore();
        Activate();
        SetForegroundWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
    }
    private async Task ExitAsync()
    {
        if (_exiting) return;
        _exiting = true;
        _shortcutRetry.Stop();
        _quickHistory?.Dismiss();
        try { await _viewModel.ShutdownAsync(); }
        catch (Exception ex) { _viewModel.ReportError(ex); }
        finally
        {
            _tray.Dispose();
            Close();
            Application.Current.Exit();
        }
    }
    [System.Runtime.InteropServices.DllImport("user32")] private static extern bool SetForegroundWindow(IntPtr hwnd);
#if DEBUG
    private void NavigateForTest(string page)
    {
        Navigation.SelectedItem = Navigation.MenuItems.Concat(Navigation.FooterMenuItems)
            .OfType<NavigationViewItem>().First(item => item.Tag as string == page);
        _viewModel.Navigate(page);
    }
#endif
    private double WindowScale => Math.Max(1d, GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96d);
    private void ResizeInDips(int width, int height) => AppWindow.Resize(new SizeInt32((int)(width * WindowScale), (int)(height * WindowScale)));
    [System.Runtime.InteropServices.DllImport("user32")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    private void Navigation_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is NavigationViewItem item && item.Tag is string tag) _viewModel?.Navigate(tag);
    }
    private void ShowNotice(string message, bool error)
    {
        Feedback.Message = message;
        Feedback.Severity = error ? InfoBarSeverity.Error : InfoBarSeverity.Informational;
        Feedback.Visibility = Visibility.Visible;
        Feedback.IsOpen = true;
        _feedbackTimer.Stop();
        if (!error) _feedbackTimer.Start();
    }
    private async Task<bool> ConfirmClearAsync(bool allData)
    {
        if (_dialogOpen) return false;
        _dialogOpen = true;
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = Root.XamlRoot, RequestedTheme = Root.RequestedTheme,
                Title = allData ? L("ConfirmClearAllTitle") : L("ConfirmClearHistoryTitle"),
                Content = allData ? L("ConfirmClearAll") : L("ConfirmClearHistory"),
                PrimaryButtonText = L("Clear"), CloseButtonText = L("Cancel"), DefaultButton = ContentDialogButton.Close
            };
            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        finally { _dialogOpen = false; }
    }
    private async Task ShowDetailAsync(RecordViewModel item)
    {
        if (_dialogOpen) return;
        _dialogOpen = true;
        try
        {
            var dialog = CreateDetailDialog(item);
            var action = await dialog.ShowAsync();
            if (item.WebLink is { } address && action == ContentDialogResult.Primary)
            {
                try
                {
                    var options = new Windows.System.LauncherOptions { IgnoreAppUriHandlers = true };
                    if (!await Windows.System.Launcher.LaunchUriAsync(address, options))
                        ShowNotice(L("OpenWebLinkFailed"), true);
                }
                catch (System.Runtime.InteropServices.COMException) { ShowNotice(L("OpenWebLinkFailed"), true); }
            }
            else if (action == ContentDialogResult.Primary || action == ContentDialogResult.Secondary)
                await _viewModel.CopyAsync(item);
        }
        finally { _dialogOpen = false; }
    }
    private ContentDialog CreateDetailDialog(RecordViewModel item)
    {
        if (item.Record.Kind == ContentKind.Image) return CreateImagePreview(item);
        if (item.WebLink is { } address)
        {
            var preview = CreateLinkPreview(address, Root.ActualWidth, Root.ActualHeight);
            preview.XamlRoot = Root.XamlRoot;
            preview.RequestedTheme = Root.RequestedTheme;
            return preview;
        }

        FrameworkElement content = item.Record.Kind switch
        {
            ContentKind.Files => new Views.FileDetailView(item.Record.Formats?.Files ?? []),
            _ => new Views.TextDetailView(item.Record.Text ?? "")
        };
        var compact = item.Record.Kind == ContentKind.Files;
        content.Width = compact ? Math.Clamp(Root.ActualWidth - 112, 240, 408) : Math.Max(240, Math.Min(800, Root.ActualWidth - 112));
        if (!compact) content.Height = Math.Clamp(Root.ActualHeight - 230, 180, 480);
        else content.MaxHeight = Math.Clamp(Root.ActualHeight - 230, 160, 290);
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot, RequestedTheme = Root.RequestedTheme,
            Title = item.DisplayKind == ContentKind.Text ? L("FullText") : item.KindLabel,
            Content = content, CloseButtonText = L("Close"), PrimaryButtonText = L("Copy"), DefaultButton = ContentDialogButton.Close
        };
        dialog.Resources["ContentDialogMaxWidth"] = compact ? content.Width + 36 : Math.Max(320, Math.Min(900, Root.ActualWidth - 64));
        if (compact)
        {
            dialog.Resources["ContentDialogPadding"] = new Thickness(16);
            dialog.Resources["ContentDialogMinHeight"] = 0d;
        }
        return dialog;
    }

    internal static ContentDialog CreateLinkPreview(Uri address, double hostWidth, double hostHeight)
    {
        var width = Math.Clamp(hostWidth - 112, 240, 440);
        var content = new ScrollViewer
        {
            Width = width, MaxHeight = Math.Clamp(hostHeight - 200, 80, 160),
            HorizontalScrollMode = ScrollMode.Disabled,
            Content = new TextBlock
            {
                Text = address.OriginalString, TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            }
        };
        var dialog = new ContentDialog
        {
            Title = L("WebLink"), Content = content, DefaultButton = ContentDialogButton.Close,
            PrimaryButtonText = L("OpenInBrowser"), SecondaryButtonText = L("Copy"), CloseButtonText = L("Close")
        };
        dialog.Resources["ContentDialogMaxWidth"] = width + 32;
        dialog.Resources["ContentDialogMinHeight"] = 0d;
        dialog.Resources["ContentDialogPadding"] = new Thickness(16);
        return dialog;
    }

    private ContentDialog CreateImagePreview(RecordViewModel item)
    {
        var path = _viewModel.Store.ResolveFile(item.Record.ImagePath ?? "");
        var (width, height) = ImageWindowSizing.Dialog(Root.ActualWidth, Root.ActualHeight);
        var viewer = new ImageDetailView(path, item, () => _viewModel.CopyAsync(item), () => SaveImageAsync(path))
        {
            Width = Math.Max(1, width - 32), Height = Math.Max(1, height - 32)
        };
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot, RequestedTheme = Root.RequestedTheme,
            Content = viewer
        };
        AutomationProperties.SetName(dialog, L("ImagePreviewTitle"));
        StyleImagePreviewDialog(dialog, width);
        viewer.CloseRequested += dialog.Hide;
        viewer.OpenWindowRequested += bitmap =>
        {
            dialog.Closed += (_, _) => DispatcherQueue.TryEnqueue(() =>
            {
                try { OpenImageWindow(item, path, bitmap); }
                catch (Exception ex) { _viewModel.ReportError(ex); }
            });
            dialog.Hide();
        };
        return dialog;
    }

    internal static void StyleImagePreviewDialog(ContentDialog dialog, double width)
    {
        dialog.Resources["ContentDialogMaxWidth"] = width;
        dialog.Resources["ContentDialogPadding"] = new Thickness(16);
        // The built-in button separator otherwise draws a second bottom edge even with no buttons.
        dialog.Resources["ContentDialogSeparatorThickness"] = new Thickness(0);
        dialog.Resources["ContentDialogTopOverlay"] = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
    }

    private void OpenImageWindow(RecordViewModel item, string path, BitmapImage bitmap)
    {
        var viewer = new ImageDetailView(path, item, () => _viewModel.CopyAsync(item), () => SaveImageAsync(path), bitmap)
            { RequestedTheme = Root.RequestedTheme, IsTabStop = true };
        var displayPath = item.ImagePathLabel;
        var title = Path.GetFileName(string.IsNullOrEmpty(displayPath) ? path : displayPath);
        var window = new Window { Title = title, Content = viewer };
        viewer.CloseRequested += window.Close;
        viewer.Loaded += (_, _) => viewer.Focus(FocusState.Programmatic);
        window.Closed += (_, _) => { if (ReferenceEquals(_imageWindow, window)) _imageWindow = null; };
        try
        {
            var work = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
            window.AppWindow.Move(new PointInt32(work.X + 16, work.Y + 16));
            var (width, height) = ImageWindowSizing.Client(bitmap.PixelWidth, bitmap.PixelHeight,
                Math.Max(1, work.Width - 24), Math.Max(1, work.Height - 64));
            window.AppWindow.ResizeClient(new SizeInt32(width, height));
            var size = window.AppWindow.Size;
            window.AppWindow.Move(new PointInt32(work.X + Math.Max(0, (work.Width - size.Width) / 2),
                work.Y + Math.Max(0, (work.Height - size.Height) / 2)));
            _imageWindow?.Close();
            _imageWindow = window;
            window.Activate();
        }
        catch
        {
            window.Close();
            throw;
        }
    }

    private async Task SaveImageAsync(string path)
    {
        var source = await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
        var picker = new Windows.Storage.Pickers.FileSavePicker { SuggestedFileName = "ClipFlow" };
        picker.FileTypeChoices.Add("PNG", [".png"]);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        var destination = await picker.PickSaveFileAsync();
        if (destination is not null && !string.Equals(source.Path, destination.Path, StringComparison.OrdinalIgnoreCase))
            await source.CopyAndReplaceAsync(destination);
    }
}
