using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using ClipFlow.Core;
using ClipFlow.Services;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Shapes;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.ApplicationModel;
using Windows.ApplicationModel.Activation;
using Windows.Foundation;
using Windows.Foundation.Collections;
using Path = System.IO.Path;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace ClipFlow
{
    /// <summary>
    /// Provides application-specific behavior to supplement the default Application class.
    /// </summary>
    public partial class App : Application
    {
        private Window? _window;
        private Microsoft.Windows.AppLifecycle.AppInstance? _instance;

        /// <summary>
        /// Initializes the singleton application object.  This is the first line of authored code
        /// executed, and as such is the logical equivalent of main() or WinMain().
        /// </summary>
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
                    File.WriteAllText(System.IO.Path.Combine(testRoot, "unhandled-error.txt"), args.Exception.ToString());
                }
                catch { }
            };
#endif
            InitializeComponent();
        }

        /// <summary>
        /// Invoked when the application is launched.
        /// </summary>
        /// <param name="args">Details about the launch request and process.</param>
        protected override async void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
        {
#if DEBUG
            if (Environment.GetEnvironmentVariable("CLIPFLOW_TEST_DATA_ROOT") is { } previewRoot
                && Environment.GetEnvironmentVariable("CLIPFLOW_SELF_TEST") == "preview-controls")
            {
                try
                {
                    UiLanguage.Apply(AppLanguage.SimplifiedChinese);
                    await Diagnostics.PreviewControlsScenario.RunAsync(previewRoot);
                }
                finally { Exit(); }
                return;
            }
#endif
            try
            {
#if DEBUG
                // Only the separately registered acceptance identity accepts diagnostic activation arguments.
                var activationData = Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent().GetActivatedEventArgs().Data;
                var activationArguments = activationData is Windows.ApplicationModel.Activation.LaunchActivatedEventArgs launch ? launch.Arguments : args.Arguments;
                const string testPrefix = "--clipflow-test=";
                if (activationArguments.StartsWith(testPrefix, StringComparison.Ordinal)
                    && Windows.ApplicationModel.Package.Current.Id.Name == "OpticsValley.ClipFlow.StartupAcceptance")
                {
                    var payload = System.Text.Json.JsonSerializer.Deserialize<AcceptanceLaunch>(System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(activationArguments[testPrefix.Length..])))!;
                    var root = Path.GetFullPath(payload.Root);
                    var allowed = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..")) + Path.DirectorySeparatorChar;
                    if (!root.StartsWith(allowed, StringComparison.OrdinalIgnoreCase) || payload.Mode is not ("startup-check" or "background-check"))
                        throw new InvalidDataException("验收激活参数不属于当前独立包。");
                    Environment.SetEnvironmentVariable("CLIPFLOW_TEST_DATA_ROOT", root);
                    Environment.SetEnvironmentVariable("CLIPFLOW_SELF_TEST", payload.Mode);
                    Environment.SetEnvironmentVariable("CLIPFLOW_TEST_DESKTOP_SCREENSHOTS", payload.CaptureDesktopScreenshots ? "1" : null);
                    if (payload.Mode == "background-check")
                    {
                        var fixture = new ClipFlow.Core.HistoryStore(root);
                        await fixture.InitializeAsync();
                        await fixture.SaveSettingsAsync(new ClipFlow.Core.AppSettings(Backdrop: ClipFlow.Core.BackdropLevel.Subtle));
                    }
                }
#endif
                var key = "ClipFlow.CurrentUser";
#if DEBUG
                // Isolated tests must never activate or alter the user's normal instance.
                var testRoot = Environment.GetEnvironmentVariable("CLIPFLOW_TEST_DATA_ROOT");
                if (testRoot is not null) key += "." + ClipFlow.Core.ContentIdentity.TextHash(testRoot);
#endif
                var current = Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent().GetActivatedEventArgs();
                var startupActivation = current.Kind == Microsoft.Windows.AppLifecycle.ExtendedActivationKind.StartupTask
                    || Environment.GetCommandLineArgs().Skip(1).Contains(StartupService.BackgroundArgument, StringComparer.Ordinal);
                _instance = Microsoft.Windows.AppLifecycle.AppInstance.FindOrRegisterForKey(key);
                if (!_instance.IsCurrent)
                {
                    if (!startupActivation) await _instance.RedirectActivationToAsync(current);
                    Exit();
                    return;
                }
                var dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
                var restoreRequested = false;
                _instance.Activated += (_, activation) =>
                {
                    if (activation.Kind != Microsoft.Windows.AppLifecycle.ExtendedActivationKind.StartupTask)
                        dispatcher.TryEnqueue(() =>
                        {
                            if (_window is MainWindow window) window.RestoreWindow();
                            else restoreRequested = true;
                        });
                };
                await InitializeLanguageAsync();
                _window = new MainWindow();
#if DEBUG
                var backgroundTest = Environment.GetEnvironmentVariable("CLIPFLOW_SELF_TEST") == "background-check"
                    && Environment.GetEnvironmentVariable("CLIPFLOW_TEST_DATA_ROOT") is not null;
                startupActivation |= backgroundTest;
#endif
                if (startupActivation && !restoreRequested)
                {
                    await ((MainWindow)_window).StartInBackgroundAsync();
#if DEBUG
                    if (backgroundTest) await ((MainWindow)_window).CheckBackgroundForTestAsync();
#endif
                }
                else _window.Activate();
            }
            catch
            {
                if (_instance is { IsCurrent: false }) { Exit(); return; }
                // Registration failure must not prevent access to the local history.
                if (_window is null)
                {
                    UiLanguage.Apply(AppLanguage.System);
                    _window = new MainWindow();
                    _window.Activate();
                }
            }
        }
        private async Task InitializeLanguageAsync()
        {
            var language = await new HistoryStore(LocalDataPath.GetRoot()).ReadLanguageAsync();
            UiLanguage.Apply(language);
        }

#if DEBUG
        private sealed record AcceptanceLaunch(string Mode, string Root, bool CaptureDesktopScreenshots = false);
#endif
    }
}
