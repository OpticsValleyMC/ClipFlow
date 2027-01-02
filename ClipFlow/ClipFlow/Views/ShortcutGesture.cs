using ClipFlow.Services;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Windows.UI.Core;
using static ClipFlow.Core.LocalizedStrings;

namespace ClipFlow.Views;

internal readonly record struct ShortcutGesture(uint Modifiers, uint Key, string? Error)
{
    internal static ShortcutGesture? Capture(KeyRoutedEventArgs args)
    {
        var key = args.OriginalKey == VirtualKey.None ? args.Key : args.OriginalKey;
        if (key is VirtualKey.Tab or VirtualKey.Escape or VirtualKey.Enter) return null;
        args.Handled = true;
        if (key is VirtualKey.Control or VirtualKey.LeftControl or VirtualKey.RightControl
            or VirtualKey.Menu or VirtualKey.LeftMenu or VirtualKey.RightMenu
            or VirtualKey.Shift or VirtualKey.LeftShift or VirtualKey.RightShift) return null;

        static bool Down(VirtualKey key) =>
            (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;

        var alt = args.KeyStatus.IsMenuKeyDown || Down(VirtualKey.Menu);
        var modifiers = (alt ? 1u : 0u) | (Down(VirtualKey.Control) ? 2u : 0u) | (Down(VirtualKey.Shift) ? 4u : 0u);
        var supported = HotkeyService.IsSupported(modifiers, (uint)key)
            && !Down(VirtualKey.LeftWindows) && !Down(VirtualKey.RightWindows);
        return new(modifiers, (uint)key, !supported ? L("ShortcutInvalidKeys")
            : modifiers == 2 && key == VirtualKey.V ? L("StandardPasteShortcut") : null);
    }
}
