using ClipFlow.Core;
using Microsoft.UI.Dispatching;
using static ClipFlow.Core.LocalizedStrings;

namespace ClipFlow.Services;

internal sealed class ClipboardHistoryMonitor : IDisposable
{
    private readonly HistorySession _session;
    private readonly ClipboardService _clipboard;
    private readonly DispatcherQueueTimer _cleanupTimer;
    private readonly Func<bool> _isReady;
    private readonly Func<HistoryChange, Task> _publish;
    private readonly Action<Exception> _reportError;
    private readonly Action<string> _notice;
    private bool _stopping, _cleanupReported;

    public ClipboardHistoryMonitor(DispatcherQueue dispatcher, HistorySession session, Func<bool> isReady,
        Func<HistoryChange, Task> publish, Action<Exception> reportError, Action<string> notice)
    {
        _session = session;
        _isReady = isReady;
        _publish = publish;
        _reportError = reportError;
        _notice = notice;
        _clipboard = new ClipboardService(dispatcher, SaveCaptureAsync);
        _clipboard.Notice += notice;
        _cleanupTimer = dispatcher.CreateTimer();
        _cleanupTimer.Interval = TimeSpan.FromSeconds(30);
        _cleanupTimer.IsRepeating = false;
        _cleanupTimer.Tick += (_, _) => _ = RetryPendingCleanupAsync();
    }

    public void Start(bool enabled) => _clipboard.Start(enabled);
    public void SetEnabled(bool enabled) => _clipboard.SetEnabled(enabled);
    public Task SuspendAndDrainAsync() => _clipboard.SuspendAndDrainAsync();
    public void Resume() => _clipboard.Resume();
    public Task<PreparedClipboardCopy?> PrepareCopyAsync(ClipboardRecord record, Func<bool>? requested, CancellationToken cancellationToken) =>
        _clipboard.PrepareCopyAsync(record, _session.Store, requested, cancellationToken);
    public Task<ClipboardCopyResult> WritePreparedCopyAsync(PreparedClipboardCopy prepared, Func<bool>? requested, CancellationToken cancellationToken) =>
        _clipboard.WritePreparedCopyAsync(prepared, requested, cancellationToken);

#if DEBUG
    internal ClipboardService ClipboardForTest => _clipboard;
    internal int CaptureGeneration => _clipboard.CaptureGeneration;
    internal Task SaveCaptureForTestAsync(ClipboardCapture capture)
    {
        var generation = CaptureGeneration;
        return SaveCaptureAsync(capture, () => CaptureGeneration == generation, CancellationToken.None);
    }
#endif

    private async Task SaveCaptureAsync(ClipboardCapture capture, Func<bool> isCurrent, CancellationToken token)
    {
        bool CanSave() => !_stopping && isCurrent() && _isReady() && _session.EffectiveRecordingEnabled;
        var content = capture.Content;
        if (capture.EncodeImage is { } encode)
        {
            try
            {
                var reused = await _session.RunAsync(async () =>
                {
                    if (!CanSave()) return false;
                    var change = await _session.Store.TryReuseImageAsync(content.Hash, _session.Settings.HistoryLimit, token, content.Formats?.Image);
                    if (change is null) return false;
                    await _publish(change);
                    ReportPendingCleanup();
                    return true;
                });
                if (reused || !CanSave()) return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { _reportError(ex); return; }

            content = (await AsyncRead.AwaitReadAsync(Task.Run(() => encode(token), token), token)) with { Formats = content.Formats };
        }
        await _session.RunAsync(async () =>
        {
            if (!CanSave()) return;
            token.ThrowIfCancellationRequested();
            try { await _publish(await _session.Store.SaveChangeAsync(content, _session.Settings.HistoryLimit)); }
            catch (Exception ex) { _reportError(ex); }
            ReportPendingCleanup();
        });
    }

    public void ReportPendingCleanup()
    {
        var pending = _session.Store.CleanupPending;
        if (pending && !_cleanupReported) _notice(L("CleanupDeferred"));
        _cleanupReported = pending;
        _cleanupTimer.Stop();
        if (pending && !_stopping) _cleanupTimer.Start();
    }

    private async Task RetryPendingCleanupAsync()
    {
        try
        {
            await _session.RunAsync(async () =>
            {
                if (_stopping || !_isReady() || !_session.Store.CleanupPending) return;
                try { await _session.Store.RetryPendingCleanupAsync(); }
                catch (Exception ex) { LifecycleLog.Write("Retry deferred storage cleanup", ex); }
                if (!_stopping) ReportPendingCleanup();
            });
        }
        catch (Exception ex) { LifecycleLog.Write("Update deferred cleanup status", ex); }
    }

    public void StopCapturing()
    {
        _stopping = true;
        _cleanupTimer.Stop();
    }

    public void Dispose()
    {
        StopCapturing();
        _clipboard.Dispose();
    }
}
