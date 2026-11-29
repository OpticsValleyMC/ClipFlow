using ClipFlow.Core;
using ClipFlow.Services;
using ClipFlow.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Windows.UI.Core;
using static ClipFlow.Core.LocalizedStrings;

namespace ClipFlow.Views;
public sealed partial class SettingsView : UserControl
{
    private (uint Modifiers, uint Key)? _candidate;
    private bool _savingShortcut;
    internal bool IsCapturingShortcut { get; private set; }

    public SettingsView()
    {
        InitializeComponent();
        // Data items let the ComboBox generate native containers, so the selected
        // language uses the Fluent selection visual instead of a styled ComboBoxItem.
        LanguageBox.ItemsSource = new[]
        {
            UiLanguage.Label("FollowSystem"),
            new LocalizedLabel("简体中文"),
            new LocalizedLabel("繁體中文"),
            new LocalizedLabel("English")
        };
    }

    private void Shortcut_Opened(object sender, object args)
    {
        IsCapturingShortcut = true;
        _candidate = null;
        ShortcutHint.Text = "";
        ShortcutCapture.Text = (DataContext as MainViewModel)?.ShortcutLabel ?? "";
        ShortcutSaveButton.IsEnabled = false;
        ShortcutCapture.Focus(FocusState.Programmatic);
    }

    private void Shortcut_Closed(object sender, object args) => IsCapturingShortcut = false;

    private void Shortcut_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Tab) return;
        var key = args.OriginalKey == VirtualKey.None ? args.Key : args.OriginalKey;
        args.Handled = true;
        if (key == VirtualKey.Escape) { ShortcutFlyout.Hide(); return; }
        if (_savingShortcut || key is VirtualKey.Control or VirtualKey.LeftControl or VirtualKey.RightControl
            or VirtualKey.Menu or VirtualKey.LeftMenu or VirtualKey.RightMenu or VirtualKey.Shift or VirtualKey.LeftShift or VirtualKey.RightShift)
            return;

        static bool Down(VirtualKey key) =>
            (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;

        var alt = args.KeyStatus.IsMenuKeyDown || Down(VirtualKey.Menu);
        var modifiers = (alt ? 1u : 0u) | (Down(VirtualKey.Control) ? 2u : 0u) | (Down(VirtualKey.Shift) ? 4u : 0u);
        var valid = Services.HotkeyService.IsSupported(modifiers, (uint)key) &&
            !Down(VirtualKey.LeftWindows) && !Down(VirtualKey.RightWindows);
        _candidate = valid ? (modifiers, (uint)key) : null;
        if (valid) ShortcutCapture.Text = Services.HotkeyService.Label(modifiers, (uint)key);
        var paste = modifiers == 2 && key == VirtualKey.V;
        ShortcutHint.Text = paste ? L("StandardPasteShortcut") : valid ? "" : L("ShortcutInvalidKeys");
        ShortcutSaveButton.IsEnabled = valid && !paste;
    }

    private async void Shortcut_Save(object sender, RoutedEventArgs args)
    {
        if (_candidate is { } shortcut)
            await SaveShortcutAsync(shortcut.Modifiers, shortcut.Key);
    }

    private async void Shortcut_Reset(object sender, RoutedEventArgs args) =>
        await SaveShortcutAsync(1, 0x56);

    private async Task SaveShortcutAsync(uint modifiers, uint key)
    {
        if (_savingShortcut || DataContext is not MainViewModel { IsReady: true } vm) return;
        _savingShortcut = true;
        ShortcutSaveButton.IsEnabled = ShortcutResetButton.IsEnabled = false;
        try
        {
            await vm.ChangeShortcutAsync(modifiers, key);
            ShortcutFlyout.Hide();
        }
        catch (Exception ex)
        {
            ShortcutHint.Text = MainViewModel.ShortcutErrorMessage(ex);
        }
        finally
        {
            _savingShortcut = false;
            ShortcutSaveButton.IsEnabled = _candidate is { } candidate && candidate != (2u, 0x56u);
            ShortcutResetButton.IsEnabled = true;
        }
    }
    private async void Language_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || !vm.IsReady || sender is not ComboBox box
            || box.SelectedIndex < 0 || box.SelectedIndex == vm.LanguageIndex) return;

        var index = box.SelectedIndex;
        try { await vm.ChangeLanguageAsync((AppLanguage)index); }
        catch (Exception ex)
        {
            vm.ReportError(ex);
            if (box.SelectedIndex == index) box.SelectedIndex = vm.LanguageIndex;
        }
    }

    private async void Theme_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || !vm.IsReady || sender is not ComboBox box || box.SelectedIndex < 0 || box.SelectedIndex == vm.ThemeIndex) return;
        try { await vm.UpdateSettingsAsync(vm.Settings with { Theme = (ThemeMode)box.SelectedIndex }); } catch (Exception ex) { vm.ReportError(ex); }
    }
    private async void Recording_Toggled(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || !vm.IsReady || sender is not ToggleSwitch toggle || toggle.IsOn == vm.RecordingEnabled) return;
        try { await vm.UpdateSettingsAsync(vm.Settings with { RecordingEnabled = toggle.IsOn }); } catch (Exception ex) { vm.ReportError(ex); }
    }
    private async void Backdrop_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || !vm.IsReady || sender is not ComboBox box || box.SelectedIndex < 0 || box.SelectedIndex == vm.BackdropIndex) return;
        try { await vm.UpdateSettingsAsync(vm.Settings with { Backdrop = (BackdropLevel)box.SelectedIndex }); } catch (Exception ex) { vm.ReportError(ex); }
    }
    private async void Startup_Toggled(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || !vm.CanChangeStartup || sender is not ToggleSwitch toggle || toggle.IsOn == vm.StartupEnabled) return;
        try { await vm.SetStartupAsync(toggle.IsOn); } catch (Exception ex) { vm.ReportError(ex); }
    }
    private async void Limit_Changed(NumberBox sender, NumberBoxValueChangedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || !vm.IsReady || double.IsNaN(e.NewValue) || (int)e.NewValue == vm.HistoryLimit) return;
        try { await vm.UpdateSettingsAsync(vm.Settings with { HistoryLimit = (int)e.NewValue }); } catch (Exception ex) { vm.ReportError(ex); }
    }
}
