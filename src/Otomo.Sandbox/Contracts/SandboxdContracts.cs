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
public sealed partial class SandboxdJsonContext : JsonSerializerContext;
