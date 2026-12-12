using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClipFlow.Core;

public sealed record FileReference(string Path, bool IsFolder, ulong? SizeBytes = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string Name
    {
        get
        {
            var name = System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(Path));
            return string.IsNullOrEmpty(name) ? Path : name;
        }
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public string TypeLabel
    {
        get
        {
            if (IsFolder) return LocalizedStrings.L("Folder");
            var extension = System.IO.Path.GetExtension(Name);
            return extension.Length > 1 ? extension[1..].ToUpperInvariant() : LocalizedStrings.L("File");
        }
    }

    public string Describe(ulong? currentSize = null) => IsFolder ? TypeLabel :
        $"{TypeLabel} · {((currentSize ?? SizeBytes) is { } size ? ClipboardFormats.FormatFileSize(size) : LocalizedStrings.L("FileSizeUnknown"))}";
}

public sealed record ImageFileDetails(string? SourcePath = null, ulong? SourceBytes = null, ulong? LocalBytes = null);

public sealed record ClipboardFormats(IReadOnlyList<FileReference>? Files = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ImageFileDetails? Image = null)
{
    public const int MaxFiles = 256;
    public const int MaxTextLength = 2_000_000;

    public static CapturedContent FromFiles(IReadOnlyList<FileReference> files)
    {
        if (files.Count is 0 or > MaxFiles || files.Any(file => !Path.IsPathFullyQualified(file.Path)))
            throw new InvalidDataException(LocalizedStrings.L("FilePathsUnavailable"));

        var paths = string.Join('\n', files.Select(file => file.Path));
        if (paths.Length > MaxTextLength) throw new InvalidDataException(LocalizedStrings.L("FilePathsUnavailable"));
        var formats = new ClipboardFormats(Files: files.ToArray());
        // Keep the on-disk identity of older path records, including the reserved null fields.
        var identity = new
        {
            text = paths,
            formats = new { Files = files.Select(file => new { file.Path, file.IsFolder }),
                Html = (string?)null, Rtf = (string?)null, Url = (string?)null, PlainText = (string?)null }
        };
        return new CapturedContent(ContentKind.Files, paths, ContentIdentity.TextHash(JsonSerializer.Serialize(identity)), Formats: formats);
    }

    public static string FormatFileSize(ulong bytes)
    {
        if (bytes < 1024) return LocalizedStrings.L("FileSize", bytes);
        var (factor, unit) = bytes switch
        {
            >= 1UL << 40 => (1UL << 40, "TB"),
            >= 1UL << 30 => (1UL << 30, "GB"),
            >= 1UL << 20 => (1UL << 20, "MB"),
            _ => (1024UL, "KB")
        };
        return $"{((double)bytes / factor).ToString("0.#", LocalizedStrings.Culture)} {unit}";
    }

    public static CapturedContent? FromText(string? text)
    {
        if (text?.Length > MaxTextLength) throw new InvalidDataException(LocalizedStrings.L("TextTooLong"));
        return string.IsNullOrEmpty(text) ? null : new CapturedContent(ContentKind.Text, text, ContentIdentity.TextHash(text));
    }

    public static Uri? GetWebLink(string? text) => GetWebLink(text.AsSpan());

    internal static Uri? GetWebLink(ReadOnlySpan<char> text)
    {
        var candidate = text.Trim();
        // System.Uri on .NET 8 rejects strings beyond this length.
        if (candidate.Length > 65_519) return null;
        if (!candidate.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
            !candidate.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return null;

        for (var index = 0; index < candidate.Length; index++)
        {
            var character = candidate[index];
            if (char.IsWhiteSpace(character) || char.IsControl(character) || character is '\\' or '<' or '>' or '"') return null;
            if (character == '%' && (index + 2 >= candidate.Length ||
                !Uri.IsHexDigit(candidate[index + 1]) || !Uri.IsHexDigit(candidate[index + 2]))) return null;
        }

        return Uri.TryCreate(candidate.ToString(), UriKind.Absolute, out var address) &&
            address.Scheme is "http" or "https" && address.Host.Length > 0 && address.UserInfo.Length == 0 ? address : null;
    }
}
