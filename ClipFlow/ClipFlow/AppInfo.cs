using System.Runtime.InteropServices;
using ClipFlow.Services;
using static ClipFlow.Core.LocalizedStrings;

namespace ClipFlow;

internal static class AppInfo
{
    public static string Version => typeof(AppInfo).Assembly.GetName().Version!.ToString(4);
    public const string Author = "OpticsValley";
    public static string VersionLabel => "ClipFlow " + Version;
    public static string AboutSubtitle => L("AboutSubtitleFormat", Version);
    public static bool IsPackaged => LocalDataPath.IsPackaged();

    public static readonly Uri ProjectHomeUri = new("https://github.com/OpticsValleyMC/ClipFlow/");
    public static readonly Uri ReportIssueUri = new("https://github.com/OpticsValleyMC/ClipFlow/issues");
    public static readonly Uri PrivacyPolicyUri = new("https://github.com/OpticsValleyMC/ClipFlow/blob/main/PRIVACY.md");
    public static readonly Uri StoreReviewUri = new("ms-windows-store://review/?ProductId=9PL1LGM11WGM");

    public static string DiagnosticSummary => FormatDiagnosticSummary(
        Version,
        RuntimeInformation.ProcessArchitecture,
        IsPackaged,
        Environment.OSVersion.Version);

    internal static string FormatDiagnosticSummary(string version, Architecture architecture, bool packaged, Version osVersion)
    {
        var arch = architecture.ToString().ToLowerInvariant();
        var distribution = packaged ? "MSIX" : "Portable";
        var osName = osVersion.Major >= 10 && osVersion.Build >= 22000
            ? "Windows 11"
            : $"Windows {osVersion.Major}";
        return $"ClipFlow {version} ({arch} / {distribution}) · {osName} ({osVersion.Major}.{osVersion.Minor}.{osVersion.Build})";
    }

    internal sealed record LicenseDocument(string FileName, string DisplayName, string Path, bool IsOverview);

    internal static IReadOnlyList<LicenseDocument> GetLicenseFiles()
    {
        var directory = System.IO.Path.Combine(AppContext.BaseDirectory, "Licenses");
        if (!Directory.Exists(directory)) return [];

        static int Rank(string name)
        {
            if (name.Equals("THIRD_PARTY_NOTICES.md", StringComparison.OrdinalIgnoreCase)) return 0;
            if (name.Equals("ClipFlow-MIT.txt", StringComparison.OrdinalIgnoreCase)) return 1;
            if (name.StartsWith("WindowsAppSDK-", StringComparison.OrdinalIgnoreCase)) return 2;
            if (name.StartsWith("WinUI-", StringComparison.OrdinalIgnoreCase)) return 3;
            if (name.StartsWith("Win2D-", StringComparison.OrdinalIgnoreCase)) return 4;
            if (name.StartsWith("dotnet-", StringComparison.OrdinalIgnoreCase)) return 5;
            if (name.StartsWith("Tensors-", StringComparison.OrdinalIgnoreCase)) return 6;
            if (name.StartsWith("Windows-", StringComparison.OrdinalIgnoreCase)) return 8;
            return 7;
        }

        return Directory.EnumerateFiles(directory)
            .Where(file => file.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
                || file.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            .Select(file =>
            {
                var fileName = System.IO.Path.GetFileName(file);
                return new LicenseDocument(
                    fileName,
                    FriendlyLicenseName(fileName),
                    file,
                    fileName.Equals("THIRD_PARTY_NOTICES.md", StringComparison.OrdinalIgnoreCase));
            })
            .OrderBy(item => Rank(item.FileName))
            .ThenBy(item => item.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    internal static string FriendlyLicenseName(string fileName)
    {
        if (fileName.Equals("THIRD_PARTY_NOTICES.md", StringComparison.OrdinalIgnoreCase))
            return L("LicenseOverviewTitle");
        if (fileName.Equals("ClipFlow-MIT.txt", StringComparison.OrdinalIgnoreCase))
            return "ClipFlow (MIT)";

        var stem = System.IO.Path.GetFileNameWithoutExtension(fileName);
        string? kind = null;
        if (stem.EndsWith("-THIRD-PARTY-NOTICES", StringComparison.OrdinalIgnoreCase))
        {
            stem = stem[..^"-THIRD-PARTY-NOTICES".Length];
            kind = L("LicenseNoticeLabel");
        }
        else if (stem.EndsWith("-NOTICE", StringComparison.OrdinalIgnoreCase))
        {
            stem = stem[..^"-NOTICE".Length];
            kind = L("LicenseNoticeLabel");
        }
        else if (stem.EndsWith("-LICENSE", StringComparison.OrdinalIgnoreCase))
        {
            stem = stem[..^"-LICENSE".Length];
            kind = L("LicenseTermLabel");
        }

        var component = stem.ToUpperInvariant() switch
        {
            "WINDOWSAPPSDK" => "Windows App SDK",
            "WINDOWSAPPSDK-ML" => "Windows App SDK ML",
            "WINUI" => "WinUI 3",
            "WIN2D" => "Win2D",
            "DOTNET" => L("DotNetRuntimeName"),
            "TENSORS" => "System.Numerics.Tensors",
            "WINDOWS-AI-MACHINELEARNING" => "Windows AI ML",
            "WINDOWS-ML" => "Windows ML",
            _ => stem.Replace('-', ' ')
        };
        return kind is null ? component : $"{component} · {kind}";
    }
}
