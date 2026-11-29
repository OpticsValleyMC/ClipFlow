using System.Runtime.InteropServices;

namespace ClipFlow.Services;

internal enum ClipboardPrivacyResult { Readable, Excluded, Busy }

internal static class ClipboardPrivacy
{
    private static readonly uint Exclude = RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
    private static readonly uint History = RegisterClipboardFormat("CanIncludeInClipboardHistory");
    private static readonly uint Ignore = RegisterClipboardFormat("Clipboard Viewer Ignore");
    private static readonly uint Password = RegisterClipboardFormat("application/x-keepassxc-sensitive");
    internal static ClipboardPrivacyResult Check()
    {
        if (!OpenClipboard(IntPtr.Zero)) return ClipboardPrivacyResult.Busy;
        try
        {
            if (IsClipboardFormatAvailable(Exclude) || IsClipboardFormatAvailable(Ignore) || IsClipboardFormatAvailable(Password)) return ClipboardPrivacyResult.Excluded;
            if (!IsClipboardFormatAvailable(History)) return ClipboardPrivacyResult.Readable;
            var handle = GetClipboardData(History);
            if (handle == IntPtr.Zero || GlobalSize(handle).ToUInt64() < 4) return ClipboardPrivacyResult.Excluded;
            var pointer = GlobalLock(handle);
            if (pointer == IntPtr.Zero) return ClipboardPrivacyResult.Excluded;
            try { return Marshal.ReadInt32(pointer) == 0 ? ClipboardPrivacyResult.Excluded : ClipboardPrivacyResult.Readable; }
            finally { GlobalUnlock(handle); }
        }
        finally { CloseClipboard(); }
    }
    [DllImport("user32")] public static extern uint GetClipboardSequenceNumber();
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormat(string name);
    [DllImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool OpenClipboard(IntPtr hwnd);
    [DllImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseClipboard();
    [DllImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32")] private static extern IntPtr GetClipboardData(uint format);
    [DllImport("kernel32")] private static extern IntPtr GlobalLock(IntPtr memory);
    [DllImport("kernel32")] private static extern bool GlobalUnlock(IntPtr memory);
    [DllImport("kernel32")] private static extern UIntPtr GlobalSize(IntPtr memory);
}
