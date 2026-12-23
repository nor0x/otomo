using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Otomo.Sandbox;
using Otomo.Sandbox.Contracts;

namespace Otomo.ExternalHarness;

/// <summary>
/// Checks of the images in CLI tool results (spec 08 §9.1). Tool output is untrusted (D16): the type comes from the bytes,
/// never from what the output says, and a file is read only from the workspace or Claude Code's own tool results.
/// </summary>
public static partial class CliToolImages
{
    /// <summary>Largest image stored from a result (as for MCP tools, spec 13).</summary>
    public const int MaxBytes = 10 * 1024 * 1024;

    /// <summary>Images stored per result; further ones stay placeholders.</summary>
    public const int MaxPerResult = 20;

    private const string ClaudeProjects = SandboxdApi.HomePath + "/.claude/projects/";

    /// <summary>The bytes of the base64 string <paramref name="name"/>; null when it is missing, not base64 or too large.</summary>
    public static byte[]? Decode(JsonElement source, string name) =>
        source.ValueKind == JsonValueKind.Object && source.TryGetProperty(name, out var data) && data.ValueKind == JsonValueKind.String
            && data.TryGetBytesFromBase64(out var bytes) && bytes.Length is > 0 and <= MaxBytes ? bytes : null;

    /// <summary>The path of a text block that only says where an image is (<c>[Image: source: /path]</c>), else null.</summary>
    public static string? SourcePath(string text) => Source().Match(text) is { Success: true } match ? match.Groups["path"].Value : null;

    /// <summary>Whether otomo reads an image from this sandbox path: in the workspace, or a tool result Claude Code kept.</summary>
    public static bool IsReadable(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.Split('/').Any(s => s is "." or ".."))
        {
            return false;
        }
        return path.StartsWith(SandboxdApi.WorkspacePath + "/", StringComparison.Ordinal)
            || (path.StartsWith(ClaudeProjects, StringComparison.Ordinal) && path[ClaudeProjects.Length..].Contains("/tool-results/", StringComparison.Ordinal));
    }

    /// <summary>
    /// The bytes of a file at an <see cref="IsReadable"/> path. Null when it is too large or no file, or when it or a folder
    /// on the way from the home folder is a symbolic link: a link could lead out of the folders otomo may read.
    /// </summary>
    public static async Task<byte[]?> ReadAsync(ISandboxSession sandbox, string path, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sandbox);
        if (!IsReadable(path))
        {
            return null;
        }
        var segments = path[(SandboxdApi.HomePath.Length + 1)..].Split('/');
        for (var i = 1; i <= segments.Length; i++)
        {
            var stat = await sandbox.StatAsync(SandboxdApi.HomePath + "/" + string.Join('/', segments[..i]), ct);
            if (stat.Type != (i < segments.Length ? FileTypes.Dir : FileTypes.File) || stat.Size > MaxBytes)
            {
                return null;
            }
        }
        return (await sandbox.ReadFileAsync(path, 0, MaxBytes, ct)).Data;
    }

    /// <summary>The image type of the bytes; null when they are not an image a browser shows safely (SVG is not one).</summary>
    public static (string MimeType, string Extension)? TypeOf(ReadOnlySpan<byte> bytes) =>
        bytes.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]) ? ("image/png", "png")
        : bytes.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]) ? ("image/jpeg", "jpg")
        : bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8) ? ("image/gif", "gif")
        : bytes.Length > 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8) ? ("image/webp", "webp")
        : null;

    /// <summary>A CLI's call ID as part of a memo key: its hash, because the CLI chooses its length.</summary>
    internal static string KeyOf(string callId) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(callId)))[..32];

    [GeneratedRegex(@"^\s*\[Image: source: (?<path>/[^\]\r\n]+)\]\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex Source();
}
