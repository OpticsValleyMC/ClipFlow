using System.Diagnostics;
using System.Text;

namespace ClipFlow.Services;

internal static class LifecycleLog
{
    internal const string FileName = "lifecycle-errors.log";
    private const int MaxFileBytes = 512 * 1024;
    private const int MaxEntryChars = 16 * 1024;
    private static readonly object _writeLock = new();
    private static readonly Encoding _utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    internal static void Write(string operation, Exception exception)
    {
        // Keep exception messages and clipboard contents out of the local log.
        var entry = $"{DateTimeOffset.UtcNow:O} {operation}: {exception.GetType().FullName} (0x{exception.HResult:X8}){Environment.NewLine}{exception.StackTrace}";
        if (entry.Length > MaxEntryChars) entry = entry[..MaxEntryChars] + " [truncated]";
        entry += Environment.NewLine;
        var entryBytes = _utf8.GetByteCount(entry);
        try
        {
            var root = LocalDataPath.GetRoot();
            lock (_writeLock)
            {
                Directory.CreateDirectory(root);
                var log = new FileInfo(Path.Combine(root, FileName));
                if (log.Exists)
                {
                    if (log.Length > MaxFileBytes)
                    {
                        // Reset an oversized log left by a build without rotation.
                        File.WriteAllText(log.FullName, entry, _utf8);
                        return;
                    }

                    if (log.Length + entryBytes > MaxFileBytes)
                        File.Move(log.FullName, log.FullName + ".old", overwrite: true);
                }
                File.AppendAllText(log.FullName, entry, _utf8);
            }
        }
        catch (Exception storageError)
        {
            Trace.TraceError("{0}\nLog storage failed: {1} (0x{2:X8})", entry, storageError.GetType().Name, storageError.HResult);
        }
    }

    internal static void TryRun(string operation, Action action)
    {
        try { action(); }
        catch (Exception ex) { Write(operation, ex); }
    }
}
