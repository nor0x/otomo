using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entries;
using Otomo.Runtime.Artifacts;
using Otomo.Sandbox;
using Otomo.Sandbox.Contracts;

namespace Otomo.Runtime.Messages;

/// <summary>
/// Images of the agent's workspace that an assistant message shows with markdown (<c>![chart](chart.png)</c>, spec 06 §9.1):
/// when the message is sealed they are copied into otomo's files, so the UI shows them without the sandbox, also after it is
/// gone. The text is untrusted (D16): a path is read only inside the workspace and never through a symbolic link, and the
/// type comes from the bytes. An image that cannot be copied stays text.
/// </summary>
public static partial class MessageImages
{
    /// <summary>Largest image copied (as for tool results, spec 13).</summary>
    public const int MaxBytes = 10 * 1024 * 1024;

    /// <summary>Different images looked for per message; further ones stay text.</summary>
    public const int MaxPerMessage = 20;

    /// <summary>The answer is sealed without the images that are not copied by then (e.g. a sandbox that does not start).</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    // Linear time: the text comes from the model.
    private static readonly Regex Image = new(
        @"!\[(?:\\.|[^\[\]\\]|\[[^\[\]]*\])*\]\([ \t]*(?:<(?<src>[^<>\r\n]+)>|(?<src>(?:\\.|[^\s()<>\\]|\([^\s()]*\))+))(?:\s+(?:""[^""]*""|'[^']*'|\([^()]*\)))?\s*\)",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);

    private static readonly Regex CodeSpan = new("`[^`\n]*`", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);

    private static readonly Regex Escape = new(@"\\([!-/:-@\[-`{-~])", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);

    /// <summary>The workspace images a markdown text shows, outside code: what the text says and the file's absolute path.</summary>
    public static IReadOnlyList<(string Source, string Path)> References(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!text.Contains("![", StringComparison.Ordinal))
        {
            return [];
        }
        var found = new List<(string Source, string Path)>();
        foreach (Match match in Image.Matches(CodeSpan.Replace(WithoutFences(text), "")))
        {
            var source = Escape.Replace(match.Groups["src"].Value, "$1");
            if (PathOf(source) is { } path && !found.Exists(f => f.Source == source))
            {
                found.Add((source, path));
                if (found.Count == MaxPerMessage)
                {
                    break;
                }
            }
        }
        return found;
    }

    /// <summary>The absolute path of an image destination in the workspace; null for URLs and for paths anywhere else.</summary>
    public static string? PathOf(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        const string file = "file://";
        var path = source.StartsWith(file + "/", StringComparison.OrdinalIgnoreCase) ? source[file.Length..] : source;
        if (path.Contains('%', StringComparison.Ordinal))
        {
            path = Uri.UnescapeDataString(path); // before the checks, so an encoded ".." is seen
        }
        if (path.Contains(':', StringComparison.Ordinal))
        {
            return null; // a URL
        }
        try
        {
            return ArtifactPaths.Resolve(path);
        }
        catch (OtomoException)
        {
            return null;
        }
    }

    /// <summary>The image type of the bytes; null when they are not an image a browser shows safely (SVG is not one).</summary>
    public static string? TypeOf(ReadOnlySpan<byte> bytes) =>
        bytes.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]) ? "image/png"
        : bytes.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]) ? "image/jpeg"
        : bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8) ? "image/gif"
        : bytes.Length > 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8) ? "image/webp"
        : null;

    /// <summary>A memo key for the images of one message of a task, the same in a rerun: the CLI's message ID and its text.</summary>
    public static string MemoKey(string messageId, string text) =>
        "message-images:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(messageId + "\n" + text)))[..32];

    /// <summary>
    /// Copies the workspace images of <paramref name="text"/> into otomo's files. Never fails the run: an image that is
    /// missing, too large, no image or behind a link is left out. Call it through <c>MemoAsync</c>, once per message.
    /// </summary>
    public static async Task<MessageImage[]> StoreAsync(IServiceProvider services, Guid agentId, string text, TimeProvider time, ILogger log, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(log);
        var references = References(text);
        if (references.Count == 0 || services.GetService<IFileService>() is not { } files || services.GetService<ISandboxManager>() is not { } sandboxes)
        {
            return [];
        }
        var images = new List<MessageImage>();
        using var timeout = new CancellationTokenSource(Timeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            var sandbox = await sandboxes.GetSessionAsync(agentId, linked.Token);
            foreach (var (source, path) in references)
            {
                try
                {
                    if (await CopyAsync(sandbox, files, path, linked.Token) is { } file)
                    {
                        images.Add(new MessageImage(source, file));
                    }
                }
                catch (Exception ex) when (ex is OtomoException or IOException)
                {
                    LogImageFailed(log, agentId, CodeOf(ex));
                }
            }
        }
        catch (Exception ex) when (ex is OtomoException or IOException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            LogImageFailed(log, agentId, CodeOf(ex));
        }
        return [.. images];
    }

    private static async Task<FileRef?> CopyAsync(ISandboxSession sandbox, IFileService files, string path, CancellationToken ct)
    {
        var stat = await ArtifactPaths.CheckNoLinksAsync(sandbox, path, ct);
        if (stat.Type != FileTypes.File || stat.Size is <= 0 or > MaxBytes)
        {
            return null; // also a fifo or device, which has no size and could block the read
        }
        var data = (await sandbox.ReadFileAsync(path, 0, MaxBytes, ct)).Data;
        if (TypeOf(data) is not { } type)
        {
            return null;
        }
        using var content = new MemoryStream(data, writable: false);
        var file = await files.CreateAsync(content, path[(path.LastIndexOf('/') + 1)..], type, FileOrigin.ToolOutput, ct);
        return new FileRef(file.Id, file.FileName, file.MimeType, file.SizeBytes);
    }

    /// <summary>The text without fenced code blocks; an unclosed fence runs to the end.</summary>
    private static string WithoutFences(string text)
    {
        var sb = new StringBuilder(text.Length);
        var fence = "";
        foreach (var line in text.Split('\n'))
        {
            var start = line.TrimStart();
            var length = start.Length > 0 && start[0] is '`' or '~' ? start.Length - start.TrimStart(start[0]).Length : 0;
            if (fence.Length == 0)
            {
                // The info string of a backtick fence has no backticks (CommonMark).
                if (length >= 3 && !(start[0] == '`' && start[length..].Contains('`', StringComparison.Ordinal)))
                {
                    fence = start[..length];
                    continue;
                }
                sb.Append(line).Append('\n');
            }
            else if (length >= fence.Length && start[0] == fence[0] && start[length..].Trim().Length == 0)
            {
                fence = "";
            }
        }
        return sb.ToString();
    }

    private static string CodeOf(Exception ex) => ex is OtomoException o ? o.ErrorCode : ex.GetType().Name;

    [LoggerMessage(Level = LogLevel.Information, Message = "An image in a message of agent {AgentId} is not shown: {Code}")]
    private static partial void LogImageFailed(ILogger logger, Guid agentId, string code);
}
