namespace ClipFlow.Services;

internal static class AsyncRead
{
    // A provider can finish after cancellation. Exactly one path owns its result.
    internal static async Task<T> AwaitReadAsync<T>(Task<T> operation, CancellationToken token)
    {
        try { return await operation.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _ = ObserveLateResultAsync(operation);
            throw;
        }

        static async Task ObserveLateResultAsync(Task<T> pending)
        {
            try { (await pending.ConfigureAwait(false) as IDisposable)?.Dispose(); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Late read failed HRESULT={ex.HResult:X8}"); }
        }
    }
}
