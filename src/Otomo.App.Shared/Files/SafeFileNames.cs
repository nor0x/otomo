using System.Text;

namespace Otomo.App.Shared.Files;

/// <summary>
/// File names that come from a server (a download's <c>Content-Disposition</c>) made safe to create on any platform:
/// no folders, no characters Windows, macOS or Linux refuse, no leading or trailing dots (no hidden files), not too
/// long. The server's names are untrusted (D16).
/// </summary>
public static class SafeFileNames
{
    public const string Fallback = "file";

    /// <summary>The longest name kept, in UTF-8 bytes (file systems allow 255).</summary>
    public const int MaxBytes = 200;

    private const string Forbidden = "<>:\"/\\|?*";

    public static string From(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return Fallback;
        }
        // The last segment of either kind of path: a name never chooses a folder.
        var last = name.Replace('\\', '/');
        last = last[(last.LastIndexOf('/') + 1)..];
        var builder = new StringBuilder(last.Length);
        foreach (var c in last)
        {
            builder.Append(char.IsControl(c) || Forbidden.Contains(c, StringComparison.Ordinal) ? '_' : c);
        }
        var safe = builder.ToString().Trim().Trim('.').Trim();
        if (safe.Length == 0)
        {
            return Fallback;
        }
        if (Encoding.UTF8.GetByteCount(safe) <= MaxBytes)
        {
            return safe;
        }
        var extension = Path.GetExtension(safe);
        if (extension.Length > 16)
        {
            extension = "";
        }
        var stem = safe[..^extension.Length];
        while (stem.Length > 0 && Encoding.UTF8.GetByteCount(stem) + Encoding.UTF8.GetByteCount(extension) > MaxBytes)
        {
            stem = stem[..^(char.IsLowSurrogate(stem[^1]) && stem.Length > 1 ? 2 : 1)];
        }
        stem = stem.TrimEnd().TrimEnd('.');
        return stem.Length == 0 ? Fallback + extension : stem + extension;
    }
}
