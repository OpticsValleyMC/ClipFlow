using System.Runtime.InteropServices;

namespace ClipFlow.Diagnostics;

internal static class NativeKeyboard
{
    internal static Task ChordAsync(IntPtr target, params ushort[] keys) =>
        SendAsync(() => GetForegroundWindow() == target, keys);

    internal static Task PressAsync(ushort key, IntPtr target = default) =>
        SendAsync(() => target == IntPtr.Zero || GetForegroundWindow() == target, key);

    internal static async Task SendAsync(Func<bool> isTarget, params ushort[] keys)
    {
        GetWindowThreadProcessId(GetForegroundWindow(), out var owner);
        if (owner != Environment.ProcessId || !isTarget() || new[] { 0x10, 0x11, 0x12, 0x5B, 0x5C }.Any(key => GetAsyncKeyState(key) < 0))
            throw new InvalidOperationException("测试窗口失去焦点或用户正在按住组合键，停止键盘输入。");
        var inputs = keys.Select(key => new Input { Type = 1, Data = new Data { Keyboard = new Keyboard { Key = key } } })
            .Concat(keys.AsEnumerable().Reverse().Select(key => new Input { Type = 1, Data = new Data { Keyboard = new Keyboard { Key = key, Flags = 2 } } })).ToArray();
        var size = Marshal.SizeOf<Input>();
        var sent = (int)SendInput((uint)inputs.Length, inputs, size);
        if (sent != inputs.Length)
        {
            var held = Math.Min(sent, inputs.Length - sent);
            if (held > 0) SendInput((uint)held, inputs[^held..], size);
            throw new IOException("键盘输入未送达测试窗口。");
        }
        await Task.Delay(keys.Length > 1 ? 100 : 60);
    }
    [StructLayout(LayoutKind.Sequential)] private struct Input { public uint Type; public Data Data; }
    [StructLayout(LayoutKind.Explicit)] private struct Data { [FieldOffset(0)] public Keyboard Keyboard; [FieldOffset(0)] public Mouse Mouse; }
    [StructLayout(LayoutKind.Sequential)] private struct Keyboard { public ushort Key, Scan; public uint Flags, Time; public UIntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct Mouse { public int X, Y; public uint Data, Flags, Time; public UIntPtr Extra; }
    [DllImport("user32")] private static extern uint SendInput(uint count, Input[] inputs, int size);
    [DllImport("user32")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32")] private static extern short GetAsyncKeyState(int key);
}
