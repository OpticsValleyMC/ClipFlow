namespace ClipFlow.Services;

internal sealed class StartupControls(Func<bool> isShuttingDown, Action<bool> notify)
{
    private readonly StartupService _service = new();
    private Task? _refresh;
    private int _operations;
    public StartupSnapshot Snapshot { get; private set; } = new(false, false, "ReadingStartup");
    public bool CanChange => _operations == 0 && Snapshot.CanChange;

    public Task RefreshAsync()
    {
        if (isShuttingDown()) return Task.CompletedTask;
        return _refresh is { IsCompleted: false } pending ? pending : _refresh = RunAsync(_service.RefreshAsync);
    }

    public Task SetEnabledAsync(bool enabled) => isShuttingDown() || !CanChange
        ? Task.CompletedTask : RunAsync(() => _service.SetEnabledAsync(enabled));

    private async Task RunAsync(Func<Task<StartupSnapshot>> operation)
    {
        _operations++;
        try
        {
            notify(false);
            var snapshot = await operation();
            if (!isShuttingDown()) Snapshot = snapshot.DescriptionKey == "StartupReadFailed"
                ? snapshot with { Enabled = Snapshot.Enabled }
                : snapshot;
        }
        finally
        {
            _operations--;
            if (!isShuttingDown()) notify(true);
        }
    }
}
