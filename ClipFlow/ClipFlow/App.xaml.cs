using ClipFlow.Core;
using ClipFlow.Services;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using System.Runtime.InteropServices;

namespace ClipFlow;

public partial class App : Application
{
    private MainWindow? _window;
    private AppInstance? _instance;
    private Mutex? _fallbackInstanceMutex;

    public App()
    {
#if DEBUG
        UnhandledException += (_, args) =>
        {
            var testRoot = Environment.GetEnvironmentVariable("CLIPFLOW_TEST_DATA_ROOT");
            if (testRoot is null) return;
            try
            {
                Directory.CreateDirectory(testRoot);
                File.WriteAllText(Path.Combine(testRoot, "unhandled-error.txt"), args.Exception.ToString());
            }
            catch (Exception ex) { LifecycleLog.Write("Write acceptance failure", ex); }
        };
#endif
        InitializeComponent();
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            await LaunchAsync(args);
        }
        catch (Exception ex)
        {
            LifecycleLog.Write("Launch ClipFlow", ex);
            Environment.ExitCode = 1;
#if DEBUG
            if (Environment.GetEnvironmentVariable("CLIPFLOW_TEST_DATA_ROOT") is null)
#endif
                LifecycleLog.TryRun("Show launch failure", () => MessageBox(IntPtr.Zero,
                    LocalizedStrings.L("AppStartupFailed"), "ClipFlow", 0x10));
            try
            {
                if (_window is { } window) await window.ExitAsync();
                else LifecycleLog.TryRun("Exit after launch failure", Exit);
            }
            finally
            {
                ReleaseFallbackInstanceMutex();
            }
        }
    }

    private async Task LaunchAsync(LaunchActivatedEventArgs args)
    {
        if (WindowCompatibility.UseLegacyCaptionButtons)
        {
            Resources["ContentControlThemeFontFamily"] = new Microsoft.UI.Xaml.Media.FontFamily("Segoe UI");
            Resources["SymbolThemeFontFamily"] = new Microsoft.UI.Xaml.Media.FontFamily("Segoe MDL2 Assets");
        }
#if DEBUG
        if (Environment.GetEnvironmentVariable("CLIPFLOW_TEST_DATA_ROOT") is { } previewRoot
            && Environment.GetEnvironmentVariable("CLIPFLOW_SELF_TEST") == "preview-controls")
        {
            UiLanguage.Apply(AppLanguage.SimplifiedChinese);
            await Diagnostics.PreviewControlsScenario.RunAsync(previewRoot);
            Exit();
            return;
        }
        if (Environment.GetEnvironmentVariable("CLIPFLOW_TEST_DATA_ROOT") is { } closeRoot
            && Environment.GetEnvironmentVariable("CLIPFLOW_SELF_TEST") == "close-without-tray")
        {
            UiLanguage.Apply(AppLanguage.SimplifiedChinese);
            _window = new MainWindow();
            await _window.CheckCloseWithoutTrayForTestAsync(closeRoot);
            return;
        }
#endif
        var current = AppInstance.GetCurrent().GetActivatedEventArgs();
#if DEBUG
        await ConfigureAcceptanceAsync(current, args);
#endif
        var key = "ClipFlow.CurrentUser";
#if DEBUG
        // Isolated tests must never activate or alter the user's normal instance.
        var testRoot = Environment.GetEnvironmentVariable("CLIPFLOW_TEST_DATA_ROOT");
        if (testRoot is not null) key += "." + ContentIdentity.TextHash(testRoot);
#endif
        var startupActivation = current.Kind == ExtendedActivationKind.StartupTask
            || Environment.GetCommandLineArgs().Skip(1).Contains(StartupService.BackgroundArgument, StringComparer.Ordinal);
        try { _instance = AppInstance.FindOrRegisterForKey(key); }
        catch (Exception ex) { LifecycleLog.Write("Register application instance", ex); }
        if (_instance is { IsCurrent: false })
        {
            try
            {
                if (!startupActivation) await _instance.RedirectActivationToAsync(current);
            }
            catch (Exception ex) { LifecycleLog.Write("Redirect activation to existing instance", ex); }
            Exit();
            return;
        }
        if (_instance is null)
        {
            var fallback = new Mutex(initiallyOwned: true, @"Local\" + key, out var createdNew);
            if (!createdNew)
            {
                fallback.Dispose();
                Exit();
                return;
            }
            _fallbackInstanceMutex = fallback;
        }

        var restoreRequested = false;
        if (_instance is not null)
        {
            var dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
            _instance.Activated += (_, activation) =>
            {
                if (activation.Kind != ExtendedActivationKind.StartupTask)
                    dispatcher.TryEnqueue(() =>
                    {
                        if (_window is { } window) LifecycleLog.TryRun("Restore existing window", window.RestoreWindow);
                        else restoreRequested = true;
                    });
            };
        }

        await InitializeLanguageAsync();
        var mainWindow = _window = new MainWindow();
        mainWindow.Closed += (_, _) => ReleaseFallbackInstanceMutex();
#if DEBUG
        var backgroundTest = Environment.GetEnvironmentVariable("CLIPFLOW_SELF_TEST") == "background-check"
            && testRoot is not null;
        startupActivation |= backgroundTest;
#endif
        if (startupActivation && !restoreRequested)
        {
            await mainWindow.StartInBackgroundAsync();
#if DEBUG
            if (backgroundTest) await mainWindow.CheckBackgroundForTestAsync();
#endif
        }
        else mainWindow.Activate();
    }

    private void ReleaseFallbackInstanceMutex()
    {
        var mutex = Interlocked.Exchange(ref _fallbackInstanceMutex, null);
        if (mutex is null) return;
        try { mutex.ReleaseMutex(); }
        catch (ApplicationException) { }
        finally { mutex.Dispose(); }
    }

    private static async Task InitializeLanguageAsync()
    {
        var language = AppLanguage.System;
        try
        {
            using var store = new HistoryStore(LocalDataPath.GetRoot());
            language = await store.ReadLanguageAsync();
        }
        catch (Exception ex) { LifecycleLog.Write("Read startup language", ex); }
        UiLanguage.Apply(language);
    }

    [DllImport("user32.dll", EntryPoint = "MessageBoxW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBox(IntPtr owner, string text, string caption, uint type);

#if DEBUG
    private static async Task ConfigureAcceptanceAsync(AppActivationArguments current, LaunchActivatedEventArgs args)
    {
        // Only the separately registered acceptance identity accepts diagnostic activation arguments.
        var arguments = current.Data is Windows.ApplicationModel.Activation.LaunchActivatedEventArgs launch ? launch.Arguments : args.Arguments;
        const string testPrefix = "--clipflow-test=";
        if (!arguments.StartsWith(testPrefix, StringComparison.Ordinal)
            || Windows.ApplicationModel.Package.Current.Id.Name != "OpticsValley.ClipFlow.StartupAcceptance") return;

        var payload = System.Text.Json.JsonSerializer.Deserialize<AcceptanceLaunch>(System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(arguments[testPrefix.Length..])))!;
        var root = Path.GetFullPath(payload.Root);
        var allowed = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..")) + Path.DirectorySeparatorChar;
        if (!root.StartsWith(allowed, StringComparison.OrdinalIgnoreCase) || payload.Mode is not ("startup-check" or "background-check"))
            throw new InvalidDataException("验收激活参数不属于当前独立包。");

        Environment.SetEnvironmentVariable("CLIPFLOW_TEST_DATA_ROOT", root);
        Environment.SetEnvironmentVariable("CLIPFLOW_SELF_TEST", payload.Mode);
        Environment.SetEnvironmentVariable("CLIPFLOW_TEST_DESKTOP_SCREENSHOTS", payload.CaptureDesktopScreenshots ? "1" : null);
        if (payload.Mode == "background-check")
        {
            using var fixture = new HistoryStore(root);
            await fixture.InitializeAsync();
            await fixture.SaveSettingsAsync(new AppSettings(Backdrop: BackdropLevel.Subtle));
        }
    }

    private sealed record AcceptanceLaunch(string Mode, string Root, bool CaptureDesktopScreenshots = false);
#endif
}
