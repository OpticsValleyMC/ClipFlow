using System.Runtime.InteropServices;
using ClipFlow.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using ClipFlow.Services;
using ClipFlow.ViewModels;
using ClipFlow.Views;
using Windows.ApplicationModel.DataTransfer;

namespace ClipFlow.Diagnostics;

internal static class TrayScenario
{
    internal static async Task RunAsync(MainViewModel vm, MainWindow window, TrayService tray)
    {
        var report = new List<string>();
        var path = Path.Combine(vm.Store.RootPath, "tray-results.txt");
        void Assert(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        async Task WaitAsync(Func<bool> condition)
        {
            for (var i = 0; i < 60; i++) { if (condition()) return; await Task.Delay(100); }
            throw new TimeoutException("托盘行为超时。");
        }
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
            if (GetForegroundWindow() != hwnd && Environment.GetEnvironmentVariable("CLIPFLOW_SELF_TEST") == "tray-check")
            {
                using var panel = new TrayOverlapPanel(true);
                await panel.ActivateFixtureAsync();
            }
            Assert(tray.IsAvailable && tray.HasShellIcon(), "Shell 未注册托盘图标。");
            window.RestoreWindow(); await Task.Delay(250);
            await NativeWindowCapture.SaveAsync(hwnd, Path.Combine(vm.Store.RootPath, "tray-start.png"));
            if (Environment.GetEnvironmentVariable("CLIPFLOW_SELF_TEST") == "tray-check")
            {
                await CheckLiveLanguageAsync(vm, (FrameworkElement)window.Content, Assert, WaitAsync);
                window.RestoreWindow();
                await Task.Delay(250);
                report.Add("PASS: changing the language keeps the current window, refreshes settings and the open history panel, and saves the preference");
            }
            Assert(tray.MenuLabelsForTest().SequenceEqual(new[] { AppInfo.VersionLabel, LocalizedStrings.L("OpenClipFlow"), vm.RecordingButton, LocalizedStrings.L("LaunchAtSignIn"), LocalizedStrings.L("Settings"), LocalizedStrings.L("Exit") }), "托盘菜单内容不匹配。");
            Assert(tray.TooltipForTest == $"ClipFlow V{AppInfo.Version}\n{LocalizedStrings.L("TrayRecording")}", "托盘悬浮提示没有显示版本和记录状态。");
            report.Add("PASS: Shell icon registered; native menu contains app/version, open, recording toggle, exit");
            await vm.UpdateSettingsAsync(settings => settings with { RecordingEnabled = true });
            SendMessage(hwnd, 0x10, UIntPtr.Zero, IntPtr.Zero);
            await WaitAsync(() => !IsWindowVisible(hwnd));
            var marker = "ClipFlow background capture " + Guid.NewGuid();
            var package = new DataPackage(); package.SetText(marker);
            await ClipboardFixture.WriteAsync(package);
            await WaitAsync(() => vm.Records.Any(record => record.Preview == marker));
            report.Add("PASS: system close hides window; real clipboard capture continues while hidden");
            // Exercise a checked startup row without changing the user's or
            // package's actual startup registration.
            var checkedMenu = new TrayMenuWindow(_ => { });
            try
            {
                var startupState = new StartupSnapshot(true, true, "StartupEnabledHelp");
                var firstShow = checkedMenu.ShowAsync(400, 400, vm.Settings.Theme, (true, true), startupState);
                await checkedMenu.ShowAsync(400, 400, vm.Settings.Theme, (true, false), startupState);
                await firstShow;
                Assert(checkedMenu.IsMenuOpen, "A duplicate request interrupted the first tray menu.");
                checkedMenu.Dismiss();
                await checkedMenu.ShowAsync(400, 400, vm.Settings.Theme, (true, true), startupState);
                await Task.Delay(250);
                Assert(checkedMenu.IsMenuOpen && checkedMenu.StartupCheckAlignedForTest, "开机勾选标记未与其他菜单图标对齐。");
                await checkedMenu.CommandCenterAsync(TrayService.ToggleStartupCommand);
                report.Add("PASS: tray icons and the startup checkmark share the left column with no extra gutter");
                if (Environment.GetEnvironmentVariable("CLIPFLOW_SELF_TEST") == "tray-check")
                {
                    var language = vm.Settings.Language;
                    try
                    {
                        await vm.ChangeLanguageAsync(AppLanguage.English);
                        await WaitAsync(() => checkedMenu.IsMenuOpen && checkedMenu.OpenLabelForTest == "Open ClipFlow");
                        await vm.ChangeLanguageAsync(AppLanguage.TraditionalChinese);
                        await WaitAsync(() => checkedMenu.IsMenuOpen && checkedMenu.OpenLabelForTest == "開啟 ClipFlow");
                        await vm.ChangeLanguageAsync(AppLanguage.SimplifiedChinese);
                        await WaitAsync(() => checkedMenu.IsMenuOpen && checkedMenu.OpenLabelForTest == "打开 ClipFlow");
                        Assert(checkedMenu.StartupCheckAlignedForTest, "Changing language displaced the left-aligned menu icons.");
                        report.Add("PASS: the open tray menu switches between English, Traditional Chinese, and Simplified Chinese in place");
                    }
                    finally { await vm.ChangeLanguageAsync(language); }
                }
            }
            finally { checkedMenu.Shutdown(); }
            var thread = GetWindowThreadProcessId(hwnd, out _);
            async Task CheckMenuAsync(bool mainVisible, uint selectedCommand = 0, uint selectedPosition = 2, bool altF4 = false, bool overflow = false)
            {
                using var panel = overflow ? new TrayOverlapPanel() : null;
                var menuCheck = Task.Run(async () =>
                {
                    bool ActiveMenu()
                    {
                        return tray.FluentMenuOpenForTest && IsWindowVisible(tray.MenuOwnerForTest);
                    }
                    var clicked = false;
                    try
                    {
                        for (var i = 0; i < 40 && (!ActiveMenu() || !tray.MenuHasFocusForTest); i++) await Task.Delay(50);
                        Assert(ActiveMenu(), "标准 MenuFlyout 未显示。" + tray.LastMenuErrorForTest);
                        Assert(tray.StandardMenuForTest, "托盘菜单必须使用标准菜单控件，不能使用按钮拼装菜单。");
                        Assert(tray.MenuHasFocusForTest, "WinUI 菜单及其弹出窗口未获得前台焦点。");
                        // A fleeting popup is not a pass. It must survive Shell follow-up messages.
                        tray.RequestLegacyRightButtonForTest();
                        tray.RequestMenuForTest();
                        for (var i = 0; i < 20; i++)
                        {
                            await Task.Delay(50);
                            Assert(ActiveMenu(), "托盘菜单闪退或被重复回调关闭。");
                            Assert(IsWindowVisible(hwnd) == mainVisible, "弹出托盘菜单改变了主窗口可见性。");
                        }
                        if (overflow)
                        {
                            // These screen hit tests include the bottom Exit row,
                            // which was covered by the Shell overflow in the report.
                            foreach (var position in new[] { 2u, 3u, 4u, 5u, 6u })
                                await tray.MenuItemCenterForTestAsync(position);
                        }
                        if (selectedCommand != 0)
                        {
                            // Click the actual native row, using its screen rectangle.
                            Assert(tray.MenuHasFocusForTest, "鼠标测试前菜单失去焦点，停止输入。");
                            var center = await tray.MenuItemCenterForTestAsync(selectedPosition);
                            await NativePointer.ClickAsync(center.Window, center.X, center.Y, () => tray.MenuHasFocusForTest);
                            clicked = true;
                            await Task.Delay(250);
                        }
                        else
                        {
                            await NativeKeyboard.SendAsync(() => tray.MenuHasFocusForTest,
                                altF4 ? [(ushort)0x12, (ushort)0x73] : [(ushort)0x1B]);
                            await Task.Delay(150);
                            Assert(!ActiveMenu(), "Esc / Alt+F4 没有关闭托盘菜单。");
                            clicked = true;
                        }
                    }
                    finally
                    {
                        if (!clicked || ActiveMenu()) tray.CancelMenuForTest();
                    }
                });
                tray.RequestMenuForTest();
                await menuCheck;
                await WaitAsync(() => !tray.MenuOpenForTest);
                if (selectedCommand != 0) Assert(tray.LastMenuCommandForTest == selectedCommand,
                    $"菜单未返回 {selectedCommand:X} 命令，实际值 {tray.LastMenuCommandForTest:X}。");
                Assert(!IsWindowVisible(tray.MenuOwnerForTest), "菜单结束后辅助窗口未隐藏。");
            }
            for (var cycle = 0; cycle < 16; cycle++)
            {
                for (var click = 0; click < 8; click++) tray.RequestMenuForTest();
                await WaitAsync(() => tray.StandardMenuForTest && tray.MenuHasFocusForTest);
                await Task.Delay(25);
                Assert(tray.StandardMenuForTest && tray.LastMenuErrorForTest is null, "Rapid reopen lost the Fluent menu.");
                tray.CancelMenuForTest();
                await WaitAsync(() => !tray.MenuOpenForTest);
            }
            report.Add("PASS: 128 tray callbacks across 16 reopen cycles keep the Fluent menu active");
            await CheckMenuAsync(false, overflow: true);
            report.Add("PASS: every menu row, including Exit, remains above an overlapping topmost tray-panel fixture");
            // Rapid right-click stress: 15 fast bursts with alternating dismiss/reopen and cursor jitter must stay Fluent and responsive.
            for (var burst = 0; burst < 15; burst++)
            {
                if (burst % 3 == 2) tray.CancelMenuForTest();
                tray.RequestMenuAtForTest(420 + (burst % 4) * 12, 420 + (burst % 3) * 10);
                await Task.Delay(burst % 2 == 0 ? 35 : 65);
            }
            await WaitAsync(() => tray.FluentMenuOpenForTest && tray.MenuHasFocusForTest);
            Assert(tray.StandardMenuForTest && tray.LastMenuErrorForTest is null,
                "高频反复右键导致托盘菜单超时、卡死或回退旧版菜单: " + tray.LastMenuErrorForTest);
            tray.CancelMenuForTest();
            await WaitAsync(() => !tray.MenuOpenForTest && !IsWindowVisible(tray.MenuOwnerForTest));
            report.Add("PASS: 15 rapid right-click bursts reopen the Fluent tray menu cleanly without stalling or falling back");
            await CheckMenuAsync(false, altF4: true);
            report.Add("PASS: standard MenuFlyout survives duplicate callbacks; Escape and Alt+F4 dismiss it and allow reopening");
            Assert(tray.FluentMenuLabelsForTest()[2] == LocalizedStrings.L("PauseRecording"), "开启记录时标准托盘菜单标签错误。");
            await CheckMenuAsync(false, TrayService.ToggleRecordingCommand, 3);
            await WaitAsync(() => !vm.RecordingEnabled);
            Assert(!IsWindowVisible(hwnd) && tray.FluentMenuLabelsForTest()[2] == LocalizedStrings.L("ResumeRecording"), "托盘暂停未同步状态或打开了窗口。");
            Assert(tray.TooltipForTest.EndsWith("\n" + LocalizedStrings.L("TrayPaused"), StringComparison.Ordinal), "暂停后托盘悬浮提示未更新。");
            Assert(!(await vm.Store.LoadSettingsAsync()).RecordingEnabled, "托盘暂停状态未持久化。");
            var countBeforePause = (await vm.Store.LoadAsync()).Count;
            var paused = new DataPackage(); paused.SetText("paused tray fixture " + Guid.NewGuid());
            await ClipboardFixture.WriteAsync(paused);
            await Task.Delay(600);
            Assert((await vm.Store.LoadAsync()).Count == countBeforePause, "托盘暂停期间仍保存了内容。");
            await CheckMenuAsync(false, TrayService.ToggleRecordingCommand, 3);
            await WaitAsync(() => vm.RecordingEnabled);
            Assert(!IsWindowVisible(hwnd) && tray.FluentMenuLabelsForTest()[2] == LocalizedStrings.L("PauseRecording")
                && (await vm.Store.LoadSettingsAsync()).RecordingEnabled, "托盘继续记录未生效或未持久化。");
            await vm.UpdateSettingsAsync(settings => settings with { RecordingEnabled = false });
            Assert(tray.FluentMenuLabelsForTest()[2] == LocalizedStrings.L("ResumeRecording"), "界面修改状态后标准托盘菜单标签未同步。");
            await vm.UpdateSettingsAsync(settings => settings with { RecordingEnabled = true });
            Assert(tray.TooltipForTest.EndsWith("\n" + LocalizedStrings.L("TrayRecording"), StringComparison.Ordinal), "继续后托盘悬浮提示未更新。");
            report.Add("PASS: real mouse clicks pause/resume while hidden; capture stops, settings persist, UI/menu labels stay synchronized");
            await CheckMenuAsync(false, TrayService.SettingsCommand, 5);
            await WaitAsync(() => IsWindowVisible(hwnd) && vm.SettingsVisibility == Visibility.Visible);
            report.Add("PASS: the tray Settings item opens the Settings page from a hidden main window");
            SendMessage(hwnd, 0x10, UIntPtr.Zero, IntPtr.Zero);
            await WaitAsync(() => !IsWindowVisible(hwnd));
            await CheckMenuAsync(false, TrayService.OpenCommand);
            await WaitAsync(() => IsWindowVisible(hwnd));
            report.Add("PASS: real mouse click on native Open menu item restores the hidden main window");
            await CheckMenuAsync(true);
            report.Add("PASS: visible-window popup stays open and closes without changing main window visibility");
            SendMessage(hwnd, 0x10, UIntPtr.Zero, IntPtr.Zero);
            await WaitAsync(() => !IsWindowVisible(hwnd));
            tray.RequestRestoreForTest();
            await WaitAsync(() => IsWindowVisible(hwnd));
            report.Add("PASS: tray selection callback restores hidden window");
            SendMessage(hwnd, 0x10, UIntPtr.Zero, IntPtr.Zero);
            await WaitAsync(() => !IsWindowVisible(hwnd));
            // A second process must redirect to the hidden instance and exit, not start another recorder.
            using (var second = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false }))
            {
                Assert(second is not null, "无法启动第二进程。");
                try
                {
                    await WaitAsync(() => second!.HasExited && IsWindowVisible(hwnd));
                    Assert(second!.ExitCode == 0, "第二进程未正常退出。");
                }
                finally
                {
                    if (!second!.HasExited)
                    {
                        try { second.Kill(); }
                        catch (InvalidOperationException) when (second.HasExited) { }
                        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        await second.WaitForExitAsync(cleanup.Token);
                    }
                }
            }
            report.Add("PASS: relaunch restores the hidden instance and avoids a second recorder");
            tray.RecreateForTest();
            await WaitAsync(() => tray.IsAvailable && tray.HasShellIcon());
            Assert(tray.IsAvailable && tray.HasShellIcon(), "任务栏重建后图标不可用。");
            report.Add("PASS: taskbar recreation callback preserves icon availability");
            report.Add("SUCCESS");
        }
        catch (Exception ex) { report.Add("FAIL: " + ex); }
        await File.WriteAllLinesAsync(path, report);
    }

    internal static async Task CheckRapidMenuAsync(MainViewModel vm, MainWindow window, TrayService tray)
    {
        var report = new List<string>();
        var path = Path.Combine(vm.Store.RootPath, "tray-rapid-results.txt");
        void Assert(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        async Task WaitAsync(Func<bool> condition, int timeoutMs = 4000, string error = "托盘快速右键验收超时。")
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                if (condition()) return;
                await Task.Delay(15);
            }
            throw new TimeoutException(error);
        }
        try
        {
            using var background = NativeWindowCapture.Enabled ? new TrayOverlapPanel(true) : null;
            if (background is not null) await background.ActivateFixtureAsync();
            (double Width, double Height, bool HostTransparent)? first = null;
            void CheckLayout()
            {
                var current = tray.CheckLayoutForTest();
                first ??= current;
                Assert(current.HostTransparent, "托盘辅助窗口仍可见或遮挡鼠标。");
                Assert(Math.Abs(current.Width - first.Value.Width) < 1 && Math.Abs(current.Height - first.Value.Height) < 1,
                    $"托盘菜单项尺寸变化 {first} -> {current}");
            }
            // 1. Sequential rapid right-click + dismiss cycles (measuring latency on 2nd+ clicks).
            var openTimings = new List<long>();
            for (var i = 0; i < 8; i++)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                tray.RequestMenuAtForTest(420 + i * 8, 420 + (i % 3) * 8);
                await WaitAsync(() => tray.FluentMenuOpenForTest, 2000, $"第 {i + 1} 次右键未弹出 Fluent 菜单。Error={tray.LastMenuErrorForTest}");
                sw.Stop();
                openTimings.Add(sw.ElapsedMilliseconds);
                if (background is not null && i is 0 or 7)
                {
                    await Task.Delay(250);
                    await NativeWindowCapture.SaveAsync(background.Handle, Path.Combine(vm.Store.RootPath, $"tray-layout-{i}.png"), tray.MenuOwnerForTest);
                }
                CheckLayout();
                Assert(tray.StandardMenuForTest, "未使用标准 MenuFlyout。");
                Assert(tray.LastMenuErrorForTest is null, $"第 {i + 1} 次右键出现异常/回退: {tray.LastMenuErrorForTest}");
                tray.CancelMenuForTest();
                await WaitAsync(() => !tray.MenuOpenForTest, 2000, $"第 {i + 1} 次关闭菜单超时。");
                await Task.Delay(20);
            }
            report.Add($"PASS: 8 consecutive open/dismiss cycles stayed Fluent with zero errors (ms: {string.Join(',', openTimings)})");

            // 2. High-frequency rapid right-click burst (20 clicks at 25-60ms intervals, with interleaved cancel & cursor movement).
            var menuOwner = tray.MenuOwnerForTest;
            var burstSw = System.Diagnostics.Stopwatch.StartNew();
            for (var burst = 0; burst < 20; burst++)
            {
                if (burst % 3 == 1) tray.CancelMenuForTest();
                tray.RequestMenuAtForTest(400 + (burst % 5) * 16, 400 + (burst % 4) * 12);
                await Task.Delay(burst % 2 == 0 ? 25 : 55);
            }
            await WaitAsync(() => tray.FluentMenuOpenForTest, 2500, $"20 次高频连点后菜单未显示。Error={tray.LastMenuErrorForTest}");
            burstSw.Stop();
            Assert(tray.MenuOwnerForTest == menuOwner, "Rapid clicks forced a slow window rebuild.");
            CheckLayout();
            Assert(tray.StandardMenuForTest && tray.LastMenuErrorForTest is null,
                $"高频连点期间触发了超时或旧版菜单回退: {tray.LastMenuErrorForTest}");
            report.Add($"PASS: 20 rapid right-click bursts resolved cleanly to Fluent menu without fallback ({burstSw.ElapsedMilliseconds} ms total)");

            // 3. Re-click immediately after dismiss without waiting for hide timer (0ms gap).
            for (var i = 0; i < 6; i++)
            {
                tray.CancelMenuForTest();
                tray.RequestMenuAtForTest(460 + i * 10, 440);
                await Task.Delay(30);
            }
            await WaitAsync(() => tray.FluentMenuOpenForTest, 2500, $"0ms 间隔关闭并重开失败。Error={tray.LastMenuErrorForTest}");
            Assert(tray.StandardMenuForTest && tray.LastMenuErrorForTest is null,
                $"0ms 间隔重开出现错误: {tray.LastMenuErrorForTest}");
            CheckLayout();
            Assert(tray.MenuOwnerForTest == menuOwner, "Immediate reopen forced a slow window rebuild.");
            report.Add($"PASS: owner is transparent and click-through and compact rows stay {first!.Value.Width:F1} x {first.Value.Height:F1} DIPs");
            tray.CancelMenuForTest();
            await WaitAsync(() => !tray.MenuOpenForTest && !IsWindowVisible(tray.MenuOwnerForTest), 2000, "关闭后托盘宿主窗口未隐藏。");
            report.Add("PASS: zero-gap dismiss-and-reopen bursts keep Fluent menu responsive and hide host window on dismiss");
            report.Add("SUCCESS");
        }
        catch (Exception ex) { report.Add("FAIL: " + ex); }
        await File.WriteAllLinesAsync(path, report);
    }

    private static async Task CheckLiveLanguageAsync(MainViewModel vm, FrameworkElement root, Action<bool, string> assert,
        Func<Func<bool>, Task> wait)
    {
        var navigation = (NavigationView)root.FindName("Navigation");
        var previousItem = navigation.SelectedItem;
        var previousLanguage = vm.Settings.Language;
        var settingsItem = navigation.FooterMenuItems.OfType<NavigationViewItem>().Single(item => Equals(item.Tag, "settings"));
        var settings = (FrameworkElement)root.FindName("SettingsContent");
        var language = (ComboBox)settings.FindName("LanguageBox");
        var quick = new QuickHistoryWindow(vm);
        try
        {
            navigation.SelectedItem = settingsItem;
            await wait(() => vm.PageTitle == "设置" && language.IsEnabled);
            await quick.ShowAsync(PasteTarget.Capture());
            var search = (TextBox)((FrameworkElement)quick.Content).FindName("SearchBox");
            language.SelectedIndex = (int)AppLanguage.English;
            await wait(() => language.IsEnabled && vm.PageTitle == "Settings" && Equals(settingsItem.Content, "Settings")
                && search.PlaceholderText == "Search clipboard" && AutomationProperties.GetName(language) == "Display language");
            assert(quick.IsOpen && ReferenceEquals(navigation.SelectedItem, settingsItem)
                && await vm.Store.ReadLanguageAsync() == AppLanguage.English, "Language selection lost the current window, page, or preference.");
            language.SelectedIndex = (int)AppLanguage.TraditionalChinese;
            await wait(() => language.IsEnabled && vm.PageTitle == "設定" && Equals(settingsItem.Content, "設定")
                && search.PlaceholderText == "搜尋剪貼簿" && AutomationProperties.GetName(language) == "顯示語言");
            language.SelectedIndex = (int)AppLanguage.SimplifiedChinese;
            await wait(() => language.IsEnabled && vm.PageTitle == "设置" && search.PlaceholderText == "搜索剪贴板");
        }
        finally
        {
            quick.Shutdown();
            await vm.ChangeLanguageAsync(previousLanguage);
            navigation.SelectedItem = previousItem;
        }
    }
    [DllImport("user32")] private static extern IntPtr SendMessage(IntPtr hwnd, uint message, UIntPtr wParam, IntPtr lParam);
    [DllImport("user32")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32")] private static extern IntPtr GetForegroundWindow();
    [StructLayout(LayoutKind.Sequential)] private struct GuiThreadInfo
    {
        public uint Size, Flags;
        public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public int Left, Top, Right, Bottom;
    }
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint process);
    [DllImport("user32")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [DllImport("user32")] private static extern bool PostMessage(IntPtr hwnd, uint message, UIntPtr wParam, IntPtr lParam);
}
