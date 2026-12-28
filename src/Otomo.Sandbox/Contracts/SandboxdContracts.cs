using System.Text.Json;
using System.Text.Json.Serialization;

// The sandboxd wire contracts (spec 09 §5.2), API version v1. This file is compiled into Otomo.Sandbox (the server's
// client) and linked as source into Otomo.Sandboxd, so both sides use the same records and the same source-generated
// JSON context (Native AOT friendly). Keep it free of other dependencies.

namespace Otomo.Sandbox.Contracts;

public static class SandboxdApi
{
    public const string Version = "v1";

    /// <summary>sandboxd's port inside the container.</summary>
    public const int Port = 7000;

    /// <summary>The host bridge listener inside the container (spec 09 §5.4).</summary>
    public const int BridgePort = 7001;

    /// <summary>The working folder; relative paths resolve against it.</summary>
    public const string WorkspacePath = "/home/agent/workspace";

    public const string HomePath = "/home/agent";

    /// <summary>The tmpfs for session secrets of external CLI agents (spec 30 §6.4); not on the volume.</summary>
    public const string SessionSecretsPath = "/run/otomo/secrets";

    /// <summary>Where the token is copied into the container.</summary>
    public const string TokenPath = "/run/otomo/token";

    /// <summary>Response header of <c>GET /v1/files/content</c>: the file's full size.</summary>
    public const string TotalSizeHeader = "X-Total-Size";

    /// <summary>Response header of <c>GET /v1/files/list</c>: <c>true</c> when the 5,000-entry limit was hit.</summary>
    public const string TruncatedHeader = "X-Truncated";

    public const int DefaultExecTimeoutSeconds = 120;
    public const int MaxExecTimeoutSeconds = 3600;
    public const int DefaultMaxOutputBytes = 1024 * 1024;
    public const int MaxListEntries = 5000;
    public const int DefaultSearchResults = 200;

    /// <summary>Terminal session names: <c>[a-z0-9-]{1,32}</c>.</summary>
    public const string DefaultTerminalSession = "main";
}

/// <summary>Error body of every sandboxd error response.</summary>
public sealed record SandboxdError(string ErrorCode, string Message);

public sealed record HealthInfo(string Version, long UptimeSeconds, string[] Capabilities);

public sealed record ExecRequest
{
    public required string Command { get; init; }
    public string? Cwd { get; init; }
    public Dictionary<string, string>? Env { get; init; }

    /// <summary>
    /// Variables sandboxd reads from files inside the container for this command only (spec 28 §5.2): variable → path.
    /// The values are never logged or returned.
    /// </summary>
    public Dictionary<string, string>? EnvFiles { get; init; }

    /// <summary>Default 120, max 3600.</summary>
    public int? TimeoutSeconds { get; init; }
    public string? Stdin { get; init; }

    /// <summary>Per stream; default 1 MB.</summary>
    public int? MaxOutputBytes { get; init; }
}

public sealed record ExecResult(int ExitCode, string Stdout, string Stderr, long DurationMs, bool TimedOut, bool Truncated);

public sealed record ProcessStartSpec
{
    public required string Command { get; init; }
    public string[]? Args { get; init; }

    /// <summary>Runs <see cref="Command"/> with <c>bash -lc</c>; <see cref="Args"/> are ignored.</summary>
    public bool Shell { get; init; }
    public string? Cwd { get; init; }
    public Dictionary<string, string>? Env { get; init; }

    /// <summary>
    /// Variables sandboxd reads from files inside the container for this process only (spec 28 §5.2): variable → path.
    /// The values are never logged, never returned (process listings show the command only) and never kept by sandboxd.
    /// </summary>
    public Dictionary<string, string>? EnvFiles { get; init; }
    public string? Stdin { get; init; }
    public string? Name { get; init; }
}

public static class ProcessStatuses
{
    public const string Running = "running";
    public const string Exited = "exited";
}

/// <summary>A detached process; its output is in <c>~/.otomo/proc/&lt;processId&gt;/stdout|stderr</c>.</summary>
public sealed record ProcessInfo(
    string ProcessId,
    string? Name,
    int Pid,
    string Status,
    int? ExitCode,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    string Command);

public enum ProcessStream { Stdout, Stderr }

public sealed record SignalRequest(string Signal);

public static class FileTypes
{
    public const string File = "file";
    public const string Dir = "dir";
    public const string Symlink = "symlink";
}

/// <summary><c>Mode</c> is the octal permission string, e.g. <c>0644</c>.</summary>
public sealed record FileStat(string Path, string Type, long Size, string Mode, DateTimeOffset ModifiedAt);

public sealed record EditRequest(string Path, string OldText, string NewText, bool ReplaceAll);

public sealed record EditResult(int Replacements);

public sealed record SearchRequest
{
    public required string Pattern { get; init; }
    public string? Path { get; init; }
    public string? Glob { get; init; }
    public int? MaxResults { get; init; }
    public bool? CaseSensitive { get; init; }
}

public sealed record SearchMatch(string Path, int Line, string Text);

public sealed record SearchResult(SearchMatch[] Matches, bool Truncated);

public sealed record ListeningPort(int Port, string? Process);

public sealed record TerminalSessionInfo(string Session, string Command, DateTimeOffset CreatedAt, bool Attached);

/// <summary>Text frames of the terminal WebSocket (spec 09 §5.3): <c>resize</c> (client → server) and <c>exit</c>.</summary>
public sealed record TerminalControl
{
    public required string Type { get; init; }
    public int? Cols { get; init; }
    public int? Rows { get; init; }
    public int? Code { get; init; }
}

/// <summary>The first text frame of <c>GET /v1/stdio</c>: environment variables for the process.</summary>
public sealed record StdioStart(Dictionary<string, string>? Env);

/// <summary>
/// A host bridge frame (spec 09 §5.4). Text frames carry this JSON header; a binary frame carries body bytes of the
/// message with the ID announced by the text frame <c>{ type: "body", id }</c> just before it.
/// Types: <c>request</c> (sandboxd → server: method, path, headers), <c>response</c> (server → sandboxd: status,
/// headers), <c>body</c>, <c>end</c> (no more body for this ID), <c>abort</c> (either side gave up on the exchange).
/// </summary>
public sealed record BridgeFrame
{
    public required string Type { get; init; }
    public required string Id { get; init; }
    public string? Method { get; init; }
    public string? Path { get; init; }
    public int? Status { get; init; }
    public Dictionary<string, string[]>? Headers { get; init; }
}

// ---- browser (spec 10 §5.1) -----------------------------------------------------------------------------------------
// sandboxd forwards /v1/browser/* to the otomo-browser service over a Unix socket. Everything a page returns (titles,
// snapshots, evaluate results, file names) is untrusted data.

public static class BrowserModes
{
    public const string Headless = "headless";
    public const string Headful = "headful";
}

public static class BrowserActions
{
    public const string Click = "click";
    public const string Type = "type";
    public const string Fill = "fill";
    public const string Press = "press";
    public const string Select = "select";
    public const string Hover = "hover";
    public const string Scroll = "scroll";
    public const string Check = "check";
    public const string Upload = "upload";
}

public static class BrowserApi
{
    /// <summary>The browser profile on the sandbox volume (cookies, logins).</summary>
    public const string ProfilePath = "/home/agent/.otomo/browser/profile";

    /// <summary>Where downloads land, relative to the workspace.</summary>
    public const string DownloadsFolder = "downloads";

    /// <summary>The virtual display of the headful browser and the live view.</summary>
    public const int ScreenWidth = 1280;
    public const int ScreenHeight = 800;

    /// <summary>First byte of a binary frame of <c>GET /v1/screen</c>: a JPEG image follows.</summary>
    public const byte JpegFrame = 1;

    public const int MaxEvaluateBytes = 100 * 1024;
    public const int DefaultSnapshotChars = 15_000;
}

public sealed record BrowserStartRequest(string Mode);

/// <summary><c>Status</c>: <c>started</c> or <c>running</c> (it already ran in that mode).</summary>
public sealed record BrowserStartResult(string Status);

public sealed record BrowserTab(string Id, string Url, string Title, bool Active);

public sealed record BrowserState(bool Running, string? Mode, BrowserTab[] Tabs);

public sealed record BrowserNavigateRequest
{
    public required string Url { get; init; }
    public string? TabId { get; init; }

    /// <summary><c>load</c> (default), <c>domcontentloaded</c>, <c>networkidle</c> or <c>commit</c>.</summary>
    public string? WaitUntil { get; init; }
}

public sealed record BrowserNavigateResult(string Url, string Title, int? Status);

public sealed record BrowserSnapshotRequest
{
    public string? TabId { get; init; }
    public int? MaxChars { get; init; }
}

/// <summary>An accessibility tree in YAML-like text; interactive nodes carry <c>[ref=eN]</c>.</summary>
public sealed record BrowserSnapshotResult(string Url, string Title, string? TabId, string Snapshot, bool Truncated);

public sealed record BrowserActRequest
{
    public required string Action { get; init; }
    public string? Ref { get; init; }
    public string? Text { get; init; }
    public string? Key { get; init; }
    public string? Value { get; init; }
    public string? TabId { get; init; }

    /// <summary>For <c>scroll</c> without a ref: <c>up</c>, <c>down</c>, <c>left</c>, <c>right</c>, and pixels.</summary>
    public string? Direction { get; init; }
    public int? Amount { get; init; }

    /// <summary>For <c>upload</c>: files under <c>/home/agent</c>.</summary>
    public string[]? Paths { get; init; }
}

/// <summary><c>Ok</c> false: the action could not be done and <c>Note</c> says why (the model can retry with a new ref).</summary>
public sealed record BrowserActResult(bool Ok, string? Note, string Url, string? TabId);

public sealed record BrowserScreenshotRequest
{
    public string? TabId { get; init; }
    public bool? FullPage { get; init; }
    public string? Ref { get; init; }
}

public sealed record BrowserTabsRequest
{
    /// <summary><c>new</c>, <c>close</c>, <c>activate</c> or <c>list</c>.</summary>
    public required string Op { get; init; }
    public string? TabId { get; init; }
    public string? Url { get; init; }
}

public sealed record BrowserTabsResult(BrowserTab[] Tabs);

public sealed record BrowserEvaluateRequest
{
    public required string Expression { get; init; }
    public string? TabId { get; init; }
}

/// <summary><c>Result</c>: the value as JSON text, cut at 100 KB (<c>Truncated</c>); <c>Error</c> when the page threw.</summary>
public sealed record BrowserEvaluateResult(bool Ok, string? Result, bool? Truncated, long? TotalBytes, string? Error);

public sealed record BrowserDownloadRequest
{
    public string? Ref { get; init; }
    public string? Url { get; init; }
    public string? TabId { get; init; }
}

/// <summary>An absolute path under <c>/home/agent/workspace/downloads/</c>.</summary>
public sealed record BrowserDownloadResult(string Path, long Size);

/// <summary>
/// A text frame from the live view client (spec 10 §5.3): <c>mouse</c> (x, y, button, action down|up|move|wheel, deltaY),
/// <c>key</c> (key, action down|up) or <c>text</c> (text).
/// </summary>
public sealed record ScreenInput
{
    public required string Type { get; init; }
    public double? X { get; init; }
    public double? Y { get; init; }
    public int? Button { get; init; }
    public string? Action { get; init; }
    public double? DeltaY { get; init; }
    public string? Key { get; init; }
    public string? Text { get; init; }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web,
    UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(SandboxdError))]
[JsonSerializable(typeof(HealthInfo))]
[JsonSerializable(typeof(ExecRequest))]
[JsonSerializable(typeof(ExecResult))]
[JsonSerializable(typeof(ProcessStartSpec))]
[JsonSerializable(typeof(ProcessInfo))]
[JsonSerializable(typeof(ProcessInfo[]))]
[JsonSerializable(typeof(SignalRequest))]
[JsonSerializable(typeof(FileStat))]
[JsonSerializable(typeof(FileStat[]))]
[JsonSerializable(typeof(EditRequest))]
[JsonSerializable(typeof(EditResult))]
[JsonSerializable(typeof(SearchRequest))]
[JsonSerializable(typeof(SearchResult))]
[JsonSerializable(typeof(ListeningPort[]))]
[JsonSerializable(typeof(TerminalSessionInfo[]))]
[JsonSerializable(typeof(TerminalControl))]
[JsonSerializable(typeof(StdioStart))]
[JsonSerializable(typeof(BridgeFrame))]
[JsonSerializable(typeof(BrowserStartRequest))]
[JsonSerializable(typeof(BrowserStartResult))]
[JsonSerializable(typeof(BrowserState))]
[JsonSerializable(typeof(BrowserNavigateRequest))]
[JsonSerializable(typeof(BrowserNavigateResult))]
[JsonSerializable(typeof(BrowserSnapshotRequest))]
[JsonSerializable(typeof(BrowserSnapshotResult))]
[JsonSerializable(typeof(BrowserActRequest))]
[JsonSerializable(typeof(BrowserActResult))]
[JsonSerializable(typeof(BrowserScreenshotRequest))]
[JsonSerializable(typeof(BrowserTabsRequest))]
[JsonSerializable(typeof(BrowserTabsResult))]
[JsonSerializable(typeof(BrowserEvaluateRequest))]
[JsonSerializable(typeof(BrowserEvaluateResult))]
[JsonSerializable(typeof(BrowserDownloadRequest))]
[JsonSerializable(typeof(BrowserDownloadResult))]
[JsonSerializable(typeof(ScreenInput))]
public sealed partial class SandboxdJsonContext : JsonSerializerContext;
