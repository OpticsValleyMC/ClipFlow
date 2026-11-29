using System.Runtime.InteropServices;
using ClipFlow.Core;
using Windows.ApplicationModel.DataTransfer;

namespace ClipFlow.Diagnostics;

internal static class ClipboardFixture
{
    internal static async Task<string> ReadTextAsync() =>
        await ReadAsync(async view => await view.GetTextAsync());

    internal static Task<T> ReadAsync<T>(Func<DataPackageView, Task<T>> read) =>
        RetryPolicy.RunAsync(() => read(Clipboard.GetContent()), IsBusy);

    internal static Task WriteAsync(DataPackage data, bool allowed = true) => RetryPolicy.RunAsync(() =>
    {
        if (!Clipboard.SetContentWithOptions(data, new ClipboardContentOptions { IsAllowedInHistory = allowed, IsRoamable = false }))
            throw new COMException("Clipboard is busy.", unchecked((int)0x800401D0));
        Clipboard.Flush();
        return Task.FromResult(true);
    }, IsBusy);

    private static bool IsBusy(Exception error) => error.HResult is unchecked((int)0x800401D0)
        or unchecked((int)0x80070005) or unchecked((int)0x8000000A);
}
