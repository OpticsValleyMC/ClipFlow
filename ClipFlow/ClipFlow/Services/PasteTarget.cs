using System.Runtime.InteropServices;

namespace ClipFlow.Services;

internal enum PasteOutcome { Pasted, Failed, ClipboardChanged }

// Snapshot before activating the picker. Never paste into whichever unrelated
// window happens to be foreground after an asynchronous clipboard operation.
internal sealed class PasteTarget
{
    private readonly IntPtr _window, _focus;
    private readonly uint _process;
    private PasteTarget(IntPtr window, IntPtr focus, uint process) { _window = window; _focus = focus; _process = process; }
    internal bool IsForeground => GetForegroundWindow() == _window;
    internal static PasteTarget Capture()
    {
        var window = GetForegroundWindow();
        var thread = GetWindowThreadProcessId(window, out var process);
        var info = new GuiThreadInfo { Size = (uint)Marshal.SizeOf<GuiThreadInfo>() };
        GetGUIThreadInfo(thread, ref info);
        return new(window, info.Focus, process);
    }
    internal Task<PasteOutcome> PasteAsync(IntPtr picker, Func<bool> requested, uint expectedSequence)
    {
        uint thread = 0;
        return PasteCoreAsync(
            requested,
            expectedSequence,
            ClipboardPrivacy.GetClipboardSequenceNumber,
            ModifiersHeld,
            () => GetForegroundWindow() == picker,
            () =>
            {
                if (!IsWindow(_window) || _focus == IntPtr.Zero || !IsWindow(_focus)) return false;
                thread = GetWindowThreadProcessId(_window, out var process);
                return thread != 0 && process == _process && SetForegroundWindow(_window);
            },
            () =>
            {
                if (!requested() || ModifiersHeld()) return FocusStatus.Lost;
                var foreground = GetForegroundWindow();
                if (foreground != IntPtr.Zero && foreground != picker && foreground != _window) return FocusStatus.Lost;
                if (GetWindowThreadProcessId(_window, out var owner) != thread || owner != _process || !IsWindow(_focus))
                    return FocusStatus.Lost;
                var info = new GuiThreadInfo { Size = (uint)Marshal.SizeOf<GuiThreadInfo>() };
                return foreground == _window && GetGUIThreadInfo(thread, ref info) && info.Focus == _focus
                    ? FocusStatus.Ready : FocusStatus.Waiting;
            },
            SendPasteChord,
            () => SettleTargetFocusAsync(_window));
    }

    private static async Task SettleTargetFocusAsync(IntPtr window)
    {
        // Wait for the target window's UI thread to pump WM_ACTIVATE / WM_SETFOCUS and settle input focus.
        await Task.Run(() => SendMessageTimeout(window, 0, UIntPtr.Zero, IntPtr.Zero, 0x2, 150, out _));
        await Task.Delay(60);
    }

    internal static async Task<PasteOutcome> PasteCoreAsync(
        Func<bool> requested,
        uint expectedSequence,
        Func<uint> getSequence,
        Func<bool> modifiersHeld,
        Func<bool> pickerForeground,
        Func<bool> activateTarget,
        Func<FocusStatus> probeFocus,
        Func<bool> sendInput,
        Func<Task>? settleFocus = null)
    {
        if (getSequence() != expectedSequence) return PasteOutcome.ClipboardChanged;
        for (var i = 0; i < 40 && modifiersHeld(); i++)
        {
            if (getSequence() != expectedSequence) return PasteOutcome.ClipboardChanged;
            if (!requested() || !pickerForeground()) return PasteOutcome.Failed;
            await Task.Delay(25);
        }
        if (getSequence() != expectedSequence) return PasteOutcome.ClipboardChanged;
        if (!requested() || modifiersHeld() || !pickerForeground() || !activateTarget()) return PasteOutcome.Failed;

        FocusStatus CheckReady()
        {
            if (getSequence() != expectedSequence) return FocusStatus.ClipboardChanged;
            return probeFocus();
        }

        var status = await WaitForFocusStatusAsync(CheckReady);
        if (status == FocusStatus.ClipboardChanged) return PasteOutcome.ClipboardChanged;
        if (status != FocusStatus.Ready) return PasteOutcome.Failed;

        if (settleFocus is not null) await settleFocus();

        status = CheckReady();
        if (status == FocusStatus.ClipboardChanged) return PasteOutcome.ClipboardChanged;
        if (status != FocusStatus.Ready) return PasteOutcome.Failed;

        return sendInput() ? PasteOutcome.Pasted : PasteOutcome.Failed;
    }

    private static bool SendPasteChord()
    {
        var inputs = new[] { Key(0x11), Key(0x56), Key(0x56, 2), Key(0x11, 2) };
        var size = Marshal.SizeOf<Input>();
        var sent = (int)SendInput((uint)inputs.Length, inputs, size);
        if (sent == inputs.Length) return true;

        // The release half of the chord is in reverse order, so its tail releases only held keys.
        var held = KeysStillDown(sent);
        if (held > 0) SendInput((uint)held, inputs[^held..], size);
        return false;
    }

    internal static int KeysStillDown(int sent) => sent switch { 1 or 3 => 1, 2 => 2, _ => 0 };
    internal enum FocusStatus { Waiting, Ready, Lost, ClipboardChanged }
    internal static async Task<bool> WaitForFocusAsync(Func<FocusStatus> probe) =>
        await WaitForFocusStatusAsync(probe) == FocusStatus.Ready;

    internal static async Task<FocusStatus> WaitForFocusStatusAsync(Func<FocusStatus> probe)
    {
        var deadline = Environment.TickCount64 + 750;
        while (Environment.TickCount64 < deadline)
        {
            var status = probe();
            if (status != FocusStatus.Waiting) return status;
            await Task.Delay(15);
        }
        return FocusStatus.Waiting;
    }
    private static bool ModifiersHeld() => new[] { 0x11, 0x12, 0x10, 0x5B, 0x5C, 0x0D }.Any(key => (GetAsyncKeyState(key) & 0x8000) != 0);
    private static Input Key(ushort key, uint flags = 0) => new()
    {
        Type = 1,
        Data = new InputData
        {
            Keyboard = new KeyboardInput { Key = key, Scan = (ushort)MapVirtualKey(key, 0), Flags = flags }
        }
    };
    [StructLayout(LayoutKind.Sequential)] private struct Input { public uint Type; public InputData Data; }
    [StructLayout(LayoutKind.Explicit)] private struct InputData { [FieldOffset(0)] public KeyboardInput Keyboard; [FieldOffset(0)] public MouseInput Mouse; }
    [StructLayout(LayoutKind.Sequential)] private struct KeyboardInput { public ushort Key, Scan; public uint Flags, Time; public UIntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct MouseInput { public int X, Y; public uint Data, Flags, Time; public UIntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct GuiThreadInfo { public uint Size, Flags; public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret; public int Left, Top, Right, Bottom; }
    [DllImport("user32")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [DllImport("user32")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32")] private static extern bool IsWindow(IntPtr window);
    [DllImport("user32")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32")] private static extern uint SendInput(uint count, Input[] inputs, int size);
    [DllImport("user32")] private static extern uint MapVirtualKey(uint code, uint mapType);
    [DllImport("user32", EntryPoint = "SendMessageTimeoutW")] private static extern IntPtr SendMessageTimeout(
        IntPtr window, uint message, UIntPtr wParam, IntPtr lParam, uint flags, uint timeout, out UIntPtr result);
}
