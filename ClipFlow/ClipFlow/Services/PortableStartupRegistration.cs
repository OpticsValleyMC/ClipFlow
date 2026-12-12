using Microsoft.Win32;
using Windows.ApplicationModel;

namespace ClipFlow.Services;

internal sealed class PortableStartupRegistration(string executablePath, string runKey, string approvalKey) : IStartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovalKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    internal const string ValueName = "ClipFlow Portable";
    private const int MaxCommandLength = 260;
    private const string CommandSuffix = "\" " + StartupService.BackgroundArgument;
    private readonly string _command = $"\"{executablePath}{CommandSuffix}";

    internal PortableStartupRegistration(string executablePath) : this(executablePath, RunKey, ApprovalKey) { }

    public StartupTaskState State
    {
        get
        {
            using var run = Registry.CurrentUser.OpenSubKey(runKey);
            var command = run?.GetValue(ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
            if (!MatchesExecutable(command)) return StartupTaskState.Disabled;

            // Windows owns this value. Never change its approval flags.
            using var approval = Registry.CurrentUser.OpenSubKey(approvalKey);
            if (approval?.GetValue(ValueName) is byte[] { Length: > 0 } state
                && (state[0] & 1) != 0) return StartupTaskState.DisabledByUser;

            return StartupTaskState.Enabled;
        }
    }

    private bool MatchesExecutable(string? command) =>
        command is not null && command.Equals(_command, StringComparison.OrdinalIgnoreCase)
        && command.EndsWith(CommandSuffix, StringComparison.Ordinal)
        && File.Exists(command[1..^CommandSuffix.Length]);

    public Task<StartupTaskState> EnableAsync()
    {
        if (_command.Length > MaxCommandLength) throw new IOException("The portable startup command exceeds the Windows Run key limit.");
        using var run = Registry.CurrentUser.CreateSubKey(runKey);
        run.SetValue(ValueName, _command, RegistryValueKind.String);
        return Task.FromResult(State);
    }

    public void Disable()
    {
        using var run = Registry.CurrentUser.OpenSubKey(runKey, writable: true);
        if (run is not null && MatchesExecutable(run.GetValue(ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string))
            run.DeleteValue(ValueName, throwOnMissingValue: false);
    }
}
