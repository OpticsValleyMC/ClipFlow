using static ClipFlow.Core.LocalizedStrings;
using ClipFlow.Core;
using ClipFlow.Services;
using ClipFlow.ViewModels;
using ClipFlow.Views;
using Microsoft.UI.Input;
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
    private readonly InputNonClientPointerSource _nonClientInput;
    private readonly ThemeService _themes;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _feedbackTimer;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _shortcutRetry;
    private readonly TrayService _tray;
    private readonly HotkeyService _hotkey;
    private QuickHistoryWindow? _quickHistory;
    private Window? _imageWindow;
    private string? _imageWindowRecordId;
#if DEBUG
    internal Window? ImageWindowForTest => _imageWindow;
    internal void OpenImageWindowForTest(RecordViewModel item, string path, BitmapImage bitmap, bool activate = false) => OpenImageWindow(item, path, bitmap, activate);
#endif
    private Task? _exitTask;
    private bool _exiting, _allowClose, _isActive;
    private ContentDialog? _activeDialog;
    public MainWindow()
    {
        InitializeComponent();
        PageHeader.SizeChanged += (_, args) => SettingsContent.SetHeaderHeight(20 + args.NewSize.Height + 16);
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
                AppWindow.Changed += (_, _) => UpdateCaptionState();
            }
            SetTitleBar(AppTitleBar);
        }
        else
        {
            AppTitleBar.Visibility = Visibility.Collapsed;
            Root.RowDefinitions[0].Height = new GridLength(0);
        }
        _nonClientInput = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
        _nonClientInput.EnteredMoveSize += OnEnteredMoveSize;
        _nonClientInput.ExitedMoveSize += OnExitedMoveSize;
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
        _viewModel.AppearanceChanged += settings =>
        {
            _themes.ApplySettings(settings);
            if (_imageWindow?.Content is ImageDetailView viewer) viewer.RequestedTheme = Root.RequestedTheme;
        };
        _viewModel.Notice += ShowNotice;
        _viewModel.LanguageChanged += RefreshLanguage;
        _viewModel.HistoryChanged += OnHistoryChanged;
        _viewModel.ConfirmClear = ConfirmClearAsync;
        _viewModel.DetailRequested = ShowDetailAsync;
        SettingsContent.ShowDialog = ShowModalDialogAsync;
        Root.DataContext = _viewModel;
        Navigation.SelectedItem = RecentItem;
        Root.Loaded += OnLoaded;
        _tray = new TrayService(WinRT.Interop.WindowNative.GetWindowHandle(this), RestoreWindow, OpenSettingsFromTray, () => _ = ExitAsync(),
            () => _viewModel.ToggleRecordingCommand.Execute(null), () => (_viewModel.IsReady, _viewModel.RecordingEnabled),
            () => _viewModel.StartupStatus,
            _viewModel.RefreshStartupAsync, () => _ = _viewModel.TrySetStartupAsync(!_viewModel.StartupEnabled), () => _viewModel.Settings.Theme);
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
        AppWindow.Closing += OnClosing;
        Closed += (_, _) => ReleaseWindowResources();
        Activated += (_, args) =>
        {
            _isActive = args.WindowActivationState != WindowActivationState.Deactivated;
            AppTitleBar.Opacity = _isActive ? 1 : .7;
            if (_isActive && !_exiting)
            {
                HistoryContent.RefreshShortDates();
                _ = RefreshStartupOnActivationAsync();
            }
            RefreshShortcutCheck();
        };
    }

    private void OnEnteredMoveSize(InputNonClientPointerSource sender, EnteredMoveSizeEventArgs args)
    {
        if (args.MoveSizeOperation != MoveSizeOperation.Move) HistoryContent.BeginGridResize();
    }

    private void OnExitedMoveSize(InputNonClientPointerSource sender, ExitedMoveSizeEventArgs args) =>
        HistoryContent.EndGridResize();

    private async Task RefreshStartupOnActivationAsync()
    {
        try { await _viewModel.RefreshStartupAsync(); }
        catch (Exception ex) { LifecycleLog.Write("Refresh startup on window activation", ex); }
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
        if (_isActive && _activeDialog is OobeDialog setup) { setup.UseCurrentShortcut(); return; }
        if (_quickHistory?.IsShowing == true) { _quickHistory.Dismiss(); return; }
        try
        {
            var pasteTarget = PasteTarget.Capture();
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
        try { await OnLoadedAsync(); }
        catch (Exception ex)
        {
            LifecycleLog.Write("Load main window", ex);
#if DEBUG
            if (Environment.GetEnvironmentVariable("CLIPFLOW_TEST_DATA_ROOT") is not null)
            {
                Environment.ExitCode = 1;
                await ExitAsync();
                return;
            }
#endif
            if (!_exiting) LifecycleLog.TryRun("Show initialization failure", () => ShowNotice(L("AppStartupFailed"), true));
        }
    }

    private async Task OnLoadedAsync()
    {
        if (_exiting) return;
        await InitializeWindowAsync();
        if (_exiting) return;
        if (_viewModel.IsReady && !_tray.IsAvailable) ShowNotice(L("TrayUnavailable"), true);
        if (_viewModel.ShouldShowOobe && _activeDialog is null)
        {
            try
            {
                var dialog = new OobeDialog(_viewModel) { XamlRoot = Root.XamlRoot, RequestedTheme = Root.RequestedTheme };
                _activeDialog = dialog;
                await dialog.ShowAndCompleteAsync();
            }
            catch (IOException ex) { _viewModel.ReportError(ex); }
            finally { _activeDialog = null; }
        }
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
            try { await Diagnostics.StartupScenario.CheckNativeAsync(_viewModel, this, Root, _tray); }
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
        else if (Environment.GetEnvironmentVariable("CLIPFLOW_SELF_TEST") == "tray-rapid-check" && Environment.GetEnvironmentVariable("CLIPFLOW_TEST_DATA_ROOT") is not null)
        {
            try { await Diagnostics.TrayScenario.CheckRapidMenuAsync(_viewModel, this, _tray); }
            finally { await ExitAsync(); }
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
        if (!_exiting) await _viewModel.RefreshStartupAsync();
    }
    internal async Task StartInBackgroundAsync()
    {
        Root.Loaded -= OnLoaded;
        try
        {
            // A newly constructed window stays hidden until it is activated.
            await InitializeWindowAsync();
        }
        catch (Exception ex)
        {
            LifecycleLog.Write("Initialize ClipFlow in the background", ex);
            if (!_exiting)
            {
                RestoreWindow();
                ShowNotice(L("AppStartupFailed"), true);
            }
            return;
        }
        if (!_exiting && (!_tray.IsAvailable || !_viewModel.IsReady))
        {
            RestoreWindow();
            if (_viewModel.IsReady) ShowNotice(L("TrayUnavailable"), true);
        }
    }
#if DEBUG
    internal async Task CheckBackgroundForTestAsync()
    {
        try { await Diagnostics.StartupScenario.CheckBackgroundAsync(_viewModel, this, _tray, _themes); }
        finally { await ExitAsync(); }
    }

    internal async Task CheckCloseWithoutTrayForTestAsync(string root)
    {
        var report = new List<string>();
        var reportPath = Path.Combine(root, "close-without-tray-results.txt");
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var closing = false;
        var activeCopy = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await InitializeWindowAsync();
            _tray.Dispose();
            var rejectStateRead = false;
            using (var testTray = new TrayService(hwnd, () => { }, () => { }, () => { }, () => { },
                () => rejectStateRead ? throw new InvalidOperationException("The view model is no longer usable.") : (true, true),
                () => _viewModel.StartupStatus, () => Task.CompletedTask, () => { }, () => ThemeMode.System))
            {
                rejectStateRead = true;
                testTray.Dispose();
                if (testTray.IsAvailable || testTray.HasShellIcon()) throw new InvalidOperationException("The test tray icon survived disposal.");
            }
            report.Add("PASS: tray disposal deletes the shell icon without reading view model state");
            await Diagnostics.ViewLifecycleScenario.RunAsync(Root, _viewModel, report);

            // Issue 11: standalone image window closes and releases source on same-ID delete or clear, while surviving unrelated deletes.
            var samplePng = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aP3sAAAAASUVORK5CYII=");
            var firstImg = await _viewModel.Store.SaveAsync(new CapturedContent(ContentKind.Image, null,
                ContentIdentity.ImageHash([1, 2, 3, 255], 1, 1), Width: 1, Height: 1, ImagePng: samplePng, ThumbnailPng: samplePng), 500);
            var secondImg = await _viewModel.Store.SaveAsync(new CapturedContent(ContentKind.Image, null,
                ContentIdentity.ImageHash([4, 5, 6, 255], 1, 1), Width: 1, Height: 1, ImagePng: samplePng, ThumbnailPng: samplePng), 500);
            await _viewModel.InitializeAsync();
            var firstImgVm = _viewModel.Records.Single(r => r.Id == firstImg.Id);
            var secondImgVm = _viewModel.Records.Single(r => r.Id == secondImg.Id);
            var preview = CreateImagePreview(firstImgVm);
            var detail = (ImageDetailView)preview.Content;
            var shown = preview.ShowAsync();
            try
            {
                for (var i = 0; !detail.IsLoaded && i < 80; i++) await Task.Delay(25);
                await detail.LoadTask.WaitAsync(TimeSpan.FromSeconds(5));
                await Task.Delay(250);
                var image = (Image)detail.FindName("OriginalImage");
                var failure = (TextBlock)detail.FindName("Failure");
                if (image.Source is not BitmapImage { PixelWidth: 1 } || image.ActualWidth <= 0 ||
                    !((Button)detail.FindName("CopyButton")).IsEnabled)
                    throw new InvalidOperationException($"Blank image dialog, loaded={detail.IsLoaded}, width={image.ActualWidth}, error={failure.Visibility} {failure.Text}");
                report.Add("PASS: dialog displays its decoded image and enables actions");
            }
            finally { preview.Hide(); await shown; }
            OpenImageWindowForTest(firstImgVm, _viewModel.Store.ResolveFile(firstImg.ImagePath!), new BitmapImage());
            if (_imageWindow is null) throw new InvalidOperationException("Standalone image preview did not open.");
            await _viewModel.DeleteAsync(secondImgVm);
            if (_imageWindow is null) throw new InvalidOperationException("Deleting a different image closed the standalone preview.");
            var standaloneViewer = (ImageDetailView)_imageWindow.Content;
            if (((Image)standaloneViewer.FindName("OriginalImage")).Source is null)
                throw new InvalidOperationException("Standalone preview had no image source before delete.");
            await _viewModel.DeleteAsync(firstImgVm);
            if (_imageWindow is not null || ((Image)standaloneViewer.FindName("OriginalImage")).Source is not null)
                throw new InvalidOperationException("Deleting the previewed image left the standalone window or image source alive.");
            OpenImageWindowForTest(firstImgVm, _viewModel.Store.ResolveFile(firstImg.ImagePath!), new BitmapImage());
            if (_imageWindow is not null)
                throw new InvalidOperationException("Opening a standalone preview for an already-deleted record should be ignored.");
            var thirdImg = await _viewModel.Store.SaveAsync(new CapturedContent(ContentKind.Image, null,
                ContentIdentity.ImageHash([7, 8, 9, 255], 1, 1), Width: 1, Height: 1, ImagePng: samplePng, ThumbnailPng: samplePng), 500);
            await _viewModel.InitializeAsync();
            var thirdImgVm = _viewModel.Records.Single(r => r.Id == thirdImg.Id);
            OpenImageWindowForTest(thirdImgVm, _viewModel.Store.ResolveFile(thirdImg.ImagePath!), new BitmapImage());
            var clearedViewer = (ImageDetailView)_imageWindow!.Content;
            if (((Image)clearedViewer.FindName("OriginalImage")).Source is null)
                throw new InvalidOperationException("Standalone preview had no image source before clear.");
            _viewModel.ConfirmClear = _ => Task.FromResult(true);
            _viewModel.ClearHistoryCommand.Execute(null);
            for (var attempt = 0; (_imageWindow is not null || _viewModel.Records.Count > 0) && attempt < 80; attempt++) await Task.Delay(25);
            if (_imageWindow is not null || ((Image)clearedViewer.FindName("OriginalImage")).Source is not null)
                throw new InvalidOperationException("Clearing history left the standalone image preview open.");
            report.Add("PASS: standalone image preview survives unrelated deletes and closes and releases its image on same-ID delete or clear");

            var record = await _viewModel.Store.SaveAsync(ClipboardFormats.FromText("pending-copy-on-close")!, 10);
            var item = new RecordViewModel(record, _viewModel);
            var copy = _viewModel.CopyForTestAsync(item, () => activeCopy.Task);
            Closed += (_, _) =>
            {
                try
                {
                    using var reader = new HistoryStore(root);
                    reader.InitializeAsync().GetAwaiter().GetResult();
                    var saved = reader.FindAsync(record.Id).GetAwaiter().GetResult();
                    if (!closing || !copy.IsCompletedSuccessfully || saved is null || saved.CopiedAt <= record.CopiedAt)
                        throw new InvalidOperationException("The close bypassed shutdown or lost the last copy timestamp.");
                    report.Add("PASS: repeated native close requests wait for the active copy and commit its history update");
                    report.Add("SUCCESS");
                }
                catch (Exception ex) { report.Add("FAIL: " + ex); }
                File.WriteAllLines(reportPath, report);
            };
            if (!PostMessage(hwnd, 0x10, UIntPtr.Zero, IntPtr.Zero) || !PostMessage(hwnd, 0x10, UIntPtr.Zero, IntPtr.Zero))
                throw new InvalidOperationException("Could not request the native window close.");
            for (int attempt = 0; !_exiting && attempt < 100; attempt++) await Task.Delay(20);
            if (!_exiting || _allowClose || copy.IsCompleted) throw new InvalidOperationException("Closing did not wait for the active copy.");
            closing = true;
            activeCopy.SetResult(true);
        }
        catch (Exception ex)
        {
            report.Add("FAIL: " + ex);
            File.WriteAllLines(reportPath, report);
            activeCopy.TrySetResult(false);
            await ExitAsync();
        }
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
    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowClose) return;
        args.Cancel = true;
        if (_exiting) return;
        if (_tray.IsAvailable)
            LifecycleLog.TryRun("Hide main window to tray", sender.Hide);
        else if (!DispatcherQueue.TryEnqueue(() => _ = ExitAsync()))
            _ = ExitAsync();
    }

    internal Task ExitAsync()
    {
        if (_exitTask is { } exit) return exit;
        if (_exiting) return Task.CompletedTask;
        return _exitTask = ExitCoreAsync();
    }

    private async Task ExitCoreAsync()
    {
        _exiting = true;
        LifecycleLog.TryRun("Stop shortcut retry", _shortcutRetry.Stop);
        LifecycleLog.TryRun("Dismiss quick history", () => _quickHistory?.Dismiss());
        try { await _viewModel.ShutdownAsync(); }
        catch (Exception ex) { LifecycleLog.Write("Flush history on exit", ex); }
        finally
        {
            // Remove the subclass while its HWND still exists.
            LifecycleLog.TryRun("Release tray before closing", _tray.Dispose);
            _allowClose = true;
            LifecycleLog.TryRun("Close main window", Close);
            LifecycleLog.TryRun("Exit application", () => Application.Current.Exit());
        }
    }

    private void ReleaseWindowResources()
    {
        _exiting = true;
        _nonClientInput.EnteredMoveSize -= OnEnteredMoveSize;
        _nonClientInput.ExitedMoveSize -= OnExitedMoveSize;
        _viewModel.HistoryChanged -= OnHistoryChanged;
        LifecycleLog.TryRun("Close image preview", CloseImageWindow);
        LifecycleLog.TryRun("Stop shortcut retry", _shortcutRetry.Stop);
        LifecycleLog.TryRun("Release global shortcut", _hotkey.Dispose);
        LifecycleLog.TryRun("Close quick history window", () => _quickHistory?.Shutdown());
        LifecycleLog.TryRun("Release tray", _tray.Dispose);
        LifecycleLog.TryRun("Stop feedback timer", _feedbackTimer.Stop);
        if (!_allowClose) LifecycleLog.TryRun("Release history after forced close", _viewModel.Dispose);
    }
    [System.Runtime.InteropServices.DllImport("user32")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [System.Runtime.InteropServices.DllImport("user32")] private static extern bool IsWindowVisible(IntPtr hwnd);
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
        if (error && !_exiting && !IsWindowVisible(WinRT.Interop.WindowNative.GetWindowHandle(this)))
            _tray.ShowNotice("ClipFlow", message, error: true);
    }
    private async Task<ContentDialogResult> ShowModalDialogAsync(Func<ContentDialog> create)
    {
        if (_exiting || _activeDialog is not null) return ContentDialogResult.None;
        var dialog = create();
        _activeDialog = dialog;
        try { return await dialog.ShowAsync(); }
        finally { _activeDialog = null; }
    }
    private async Task<bool> ConfirmClearAsync(bool allData) =>
        await ShowModalDialogAsync(() => new ContentDialog
        {
            XamlRoot = Root.XamlRoot, RequestedTheme = Root.RequestedTheme,
            Title = allData ? L("ConfirmClearAllTitle") : L("ConfirmClearHistoryTitle"),
            Content = allData ? L("ConfirmClearAll") : L("ConfirmClearHistory"),
            PrimaryButtonText = L("Clear"), CloseButtonText = L("Cancel"), DefaultButton = ContentDialogButton.Close
        }) == ContentDialogResult.Primary;
    private async Task ShowDetailAsync(RecordViewModel item)
    {
        var action = await ShowModalDialogAsync(() => CreateDetailDialog(item));
        if (action == ContentDialogResult.None) return;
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
            Title = item.Record.Kind == ContentKind.Text && item.WebLink is null ? L("FullText") : item.KindLabel,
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
        dialog.Closed += (_, _) => viewer.ReleaseImage();
        var openRequested = false;
        viewer.OpenWindowRequested += bitmap =>
        {
            if (openRequested || _exiting || !_viewModel.HasRecord(item.Id)) return;
            openRequested = true;
            var invalidated = false;
            void TrackInvalidation(HistoryChange change)
            {
                if (change.Cleared || change.RemovedIds.Contains(item.Id, StringComparer.Ordinal))
                    invalidated = true;
            }
            _viewModel.HistoryChanged += TrackInvalidation;
            dialog.Closed += (_, _) =>
            {
                if (!DispatcherQueue.TryEnqueue(() =>
                {
                    _viewModel.HistoryChanged -= TrackInvalidation;
                    if (_exiting || invalidated || !_viewModel.HasRecord(item.Id)) return;
                    try { OpenImageWindow(item, path, bitmap); }
                    catch (Exception ex) { _viewModel.ReportError(ex); }
                }))
                {
                    _viewModel.HistoryChanged -= TrackInvalidation;
                }
            };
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

    private void OnHistoryChanged(HistoryChange change)
    {
        if (_imageWindow is null || _imageWindowRecordId is not { } id) return;
        if (change.Cleared || change.RemovedIds.Contains(id, StringComparer.Ordinal))
            CloseImageWindow();
    }

    private void CloseImageWindow()
    {
        var window = _imageWindow;
        _imageWindow = null;
        _imageWindowRecordId = null;
        if (window is null) return;
        if (window.Content is ImageDetailView viewer) viewer.ReleaseImage();
        window.Close();
    }

    private void OpenImageWindow(RecordViewModel item, string path, BitmapImage bitmap, bool activate = true)
    {
        if (_exiting || !_viewModel.HasRecord(item.Id)) return;
        var viewer = new ImageDetailView(path, item, () => _viewModel.CopyAsync(item), () => SaveImageAsync(path), bitmap)
            { RequestedTheme = Root.RequestedTheme, IsTabStop = true };
        var displayPath = item.ImagePathLabel;
        var title = Path.GetFileName(string.IsNullOrEmpty(displayPath) ? path : displayPath);
        var window = new Window { Title = title, Content = viewer };
        viewer.CloseRequested += window.Close;
        viewer.Loaded += (_, _) => viewer.Focus(FocusState.Programmatic);
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_imageWindow, window))
            {
                _imageWindow = null;
                _imageWindowRecordId = null;
            }
        };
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
            CloseImageWindow();
            _imageWindow = window;
            _imageWindowRecordId = item.Id;
            if (activate) window.Activate();
        }
        catch
        {
            window.Close();
            throw;
        }
    }

    internal static void ValidateImageExportDestination(HistoryStore store, string destinationPath)
    {
        if (store.IsInsideStorage(destinationPath))
            throw new InvalidDataException(L("SaveImageInsideStorage"));
    }

    private async Task SaveImageAsync(string path)
    {
        var source = await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
        var picker = new Windows.Storage.Pickers.FileSavePicker
        {
            SuggestedFileName = "ClipFlow",
            SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.PicturesLibrary
        };
        picker.FileTypeChoices.Add("PNG", [".png"]);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        var destination = await picker.PickSaveFileAsync();
        if (destination is null) return;
        ValidateImageExportDestination(_viewModel.Store, destination.Path);
        if (!string.Equals(source.Path, destination.Path, StringComparison.OrdinalIgnoreCase))
            await source.CopyAndReplaceAsync(destination);
    }
}
