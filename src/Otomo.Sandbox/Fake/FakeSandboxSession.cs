using System.Collections.Concurrent;
using System.Formats.Tar;
using System.IO.Pipelines;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Otomo.Core;

using Otomo.Sandbox.Contracts;

namespace Otomo.Sandbox.Fake;

/// <summary>
/// An in-memory <see cref="ISandboxSession"/> (spec 09 §5.1): a virtual file system rooted at <c>/home/agent</c>, scripted
/// exec and process results, a line-echo terminal, scripted ports. Errors use sandboxd's error codes and statuses, so
/// the same contract tests run against it and the real sandboxd.
/// </summary>
public sealed class FakeSandboxSession : ISandboxSession
{
    private readonly ConcurrentDictionary<string, Node> _nodes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, FakeProcess> _processes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _terminals = new(StringComparer.Ordinal);
    private readonly List<Func<ExecRequest, ExecResult?>> _execHandlers = [];
    private readonly List<Func<ProcessStartSpec, ExecResult?>> _processHandlers = [];
    private readonly TimeProvider _time;
    private int _processCounter;

    public FakeSandboxSession(Guid sandboxId, TimeProvider? time = null)
    {
        SandboxId = sandboxId;
        _time = time ?? TimeProvider.System;
        AddDirectory("/");
        AddDirectory("/home");
        AddDirectory(SandboxdApi.HomePath);
        AddDirectory(SandboxdApi.WorkspacePath);
    }

    public Guid SandboxId { get; }

    /// <summary>The scripted browser (spec 10).</summary>
    public FakeSandboxBrowser Browser { get; } = new();

    ISandboxBrowser ISandboxSession.Browser => Browser;

    /// <summary>Called on every session call (the manager's <c>Touch</c>).</summary>
    public Action? OnActivity { get; set; }

    public string[] Capabilities { get; set; } = ["shell", "office-gen"];

    /// <summary>Every exec request, in order.</summary>
    public ConcurrentQueue<ExecRequest> ExecCalls { get; } = new();

    /// <summary>Every archive upload: the destination and the entry names, in order.</summary>
    public ConcurrentQueue<(string Path, IReadOnlyList<string> Entries)> ArchiveUploads { get; } = new();

    public ConcurrentQueue<ProcessStartSpec> ProcessCalls { get; } = new();

    /// <summary>Every file read or downloaded (resolved path), so tests can prove a file's content was never requested.</summary>
    public ConcurrentQueue<string> FileReads { get; } = new();

    /// <summary>Terminal sessions opened, with the command each was asked to run (null: a login shell).</summary>
    public ConcurrentQueue<(string Session, string? Command)> TerminalCommands { get; } = new();

    /// <summary>Environment files a terminal session was started with (spec 28 §5.2), by session.</summary>
    public ConcurrentDictionary<string, Dictionary<string, string>> TerminalEnvFiles { get; } = new();

    /// <summary>Called when a terminal session opens, with the command it runs (null: a shell).</summary>
    public Action<string, string?>? OnTerminal { get; set; }

    /// <summary>Stdin writes and closes of processes, in order.</summary>
    public ConcurrentQueue<(string ProcessId, string Text, bool Close)> StdinWrites { get; } = new();

    /// <summary>Signals sent to processes, in order.</summary>
    public ConcurrentQueue<(string ProcessId, string Signal)> Signals { get; } = new();

    /// <summary>Keeps processes running on SIGINT (like a CLI that ignores it), so SIGKILL is needed.</summary>
    public bool IgnoreSigint { get; set; }

    /// <summary>Listening ports reported by <see cref="ListPortsAsync"/>; preview requests to them get a small HTML page.</summary>
    public List<ListeningPort> Ports { get; } = [];

    /// <summary>
    /// Runs a <c>/v1/stdio</c> process: gets the spec and a duplex stream (reads are the process's stdin, writes its
    /// stdout) and returns when the process exits. Null: every command fails to start, like a missing binary.
    /// </summary>
    public Func<StdioSpec, Stream, CancellationToken, Task>? StdioHandler { get; set; }

    /// <summary>Every <c>/v1/stdio</c> start, in order (with its environment, for assertions).</summary>
    public ConcurrentQueue<StdioSpec> StdioCalls { get; } = new();

    /// <summary>Stdio processes that are still running.</summary>
    public int RunningStdioProcesses => _runningStdio;

    private int _runningStdio;

    /// <summary>Answers port preview requests; null falls back to the default page or 502.</summary>
    public Func<int, HttpRequestMessage, HttpResponseMessage?>? ProxyHandler { get; set; }

    /// <summary>Thrown by every call when set (an unreachable sandbox).</summary>
    public OtomoException? Failure { get; set; }

    // ---- scripting -------------------------------------------------------------------------------------------------

    /// <summary>Answers exec requests the handler returns a result for; the latest handler wins.</summary>
    public FakeSandboxSession OnExec(Func<ExecRequest, ExecResult?> handler)
    {
        lock (_execHandlers)
        {
            _execHandlers.Insert(0, handler);
        }
        return this;
    }

    /// <summary>Exec requests whose command contains <paramref name="fragment"/> answer with this output.</summary>
    public FakeSandboxSession OnExec(string fragment, string stdout, int exitCode = 0, string stderr = "") =>
        OnExec(r => r.Command.Contains(fragment, StringComparison.Ordinal) ? new ExecResult(exitCode, stdout, stderr, 5, false, false) : null);

    /// <summary>Processes the handler returns a result for end at once with that output.</summary>
    public FakeSandboxSession OnProcess(Func<ProcessStartSpec, ExecResult?> handler)
    {
        lock (_processHandlers)
        {
            _processHandlers.Insert(0, handler);
        }
        return this;
    }

    public void AddFile(string path, string content, string mode = "0644") => AddFile(path, Encoding.UTF8.GetBytes(content), mode);

    /// <summary>Whether a file or folder exists (for scripting; records no access).</summary>
    public bool Exists(string path) => _nodes.ContainsKey(Resolve(path));

    /// <summary>Removes a file (for scripting; records no access).</summary>
    public void RemoveFile(string path) => _nodes.TryRemove(Resolve(path), out _);

    public void AddFile(string path, byte[] content, string mode = "0644")
    {
        var full = Resolve(path);
        EnsureParents(full);
        _nodes[full] = new Node(false, content, Convert.ToInt32(mode, 8), _time.GetUtcNow(), null);
    }

    /// <summary>
    /// Copies the files under <paramref name="path"/> from <paramref name="source"/> (for the provider's emulation of a
    /// volume mounted into two sandboxes, spec 28 §6.5); files this session already has are kept.
    /// </summary>
    public void CopyFrom(FakeSandboxSession source, string path)
    {
        ArgumentNullException.ThrowIfNull(source);
        var prefix = Resolve(path).TrimEnd('/') + "/";
        foreach (var (key, node) in source._nodes)
        {
            if (key.StartsWith(prefix, StringComparison.Ordinal) && !node.IsDir && !_nodes.ContainsKey(key))
            {
                EnsureParents(key);
                _nodes[key] = node;
            }
        }
    }

    /// <summary>A symbolic link: <see cref="StatAsync"/> reports it as <c>symlink</c> and archives contain it as a link entry.</summary>
    public void AddSymlink(string path, string target)
    {
        var full = Resolve(path);
        EnsureParents(full);
        _nodes[full] = new Node(false, [], Convert.ToInt32("777", 8), _time.GetUtcNow(), target);
    }

    /// <summary>Replaces <see cref="DownloadArchiveAsync"/> for a path (return null to use the normal archive), e.g. a crafted tar.</summary>
    public Func<string, Stream?>? OnDownloadArchive { get; set; }

    public void AddDirectory(string path)
    {
        var full = Resolve(path);
        if (full != "/")
        {
            EnsureParents(full);
        }
        _nodes.TryAdd(full, new Node(true, [], Convert.ToInt32("755", 8), _time.GetUtcNow(), null));
    }

    public bool FileExists(string path) => _nodes.TryGetValue(Resolve(path), out var n) && !n.IsDir;

    public string ReadText(string path) => Encoding.UTF8.GetString(Get(Resolve(path)).Data);

    /// <summary>The Unix mode of a file or folder.</summary>
    public int ModeOf(string path) => Get(Resolve(path)).Mode;

    // ---- ISandboxSession -------------------------------------------------------------------------------------------

    public Task<HealthInfo> HealthAsync(CancellationToken ct)
    {
        // Like sandboxd: a health check is not activity.
        if (Failure is { } failure)
        {
            throw failure;
        }
        return Task.FromResult(new HealthInfo("fake", 1, Capabilities));
    }

    public Task<ExecResult> ExecAsync(ExecRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        Begin();
        if (request.TimeoutSeconds is < 1 or > SandboxdApi.MaxExecTimeoutSeconds)
        {
            throw new OtomoException("invalid_request", "timeoutSeconds is out of range.", 400);
        }
        if (request.Cwd is { } cwd && !(_nodes.TryGetValue(Resolve(cwd), out var dir) && dir.IsDir))
        {
            throw new OtomoException("cwd_not_found", $"The working directory '{Resolve(cwd)}' does not exist.", 400);
        }
        ExecCalls.Enqueue(request);
        ExecResult? result;
        lock (_execHandlers)
        {
            result = _execHandlers.Select(h => h(request)).FirstOrDefault(r => r is not null);
        }
        result ??= PrintEnv(request) ?? new ExecResult(0, "", "", 1, false, false);
        var max = request.MaxOutputBytes ?? SandboxdApi.DefaultMaxOutputBytes;
        if (Encoding.UTF8.GetByteCount(result.Stdout) > max || Encoding.UTF8.GetByteCount(result.Stderr) > max)
        {
            result = result with { Stdout = Cap(result.Stdout, max), Stderr = Cap(result.Stderr, max), Truncated = true };
        }
        return Task.FromResult(result);
    }

    /// <summary>
    /// <c>printenv NAME</c> without a scripted handler prints the command's own variable, like a real shell: the e2e tests
    /// use it to see that a command gets a session secret (spec 30 SS-08).
    /// </summary>
    private static ExecResult? PrintEnv(ExecRequest request)
    {
        var parts = request.Command.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts is ["printenv", var name] && request.Env?.TryGetValue(name, out var value) == true
            ? new ExecResult(0, value + "\n", "", 1, false, false)
            : null;
    }

    public Task<ProcessInfo> StartProcessAsync(ProcessStartSpec spec, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(spec);
        Begin();
        // Like sandboxd: every env file must exist (its content is not looked at).
        foreach (var (name, path) in spec.EnvFiles ?? [])
        {
            if (!(_nodes.TryGetValue(Resolve(path), out var file) && !file.IsDir))
            {
                throw new OtomoException("env_file_missing", $"The env file for {name} does not exist.", 400);
            }
        }
        ExecResult? scripted;
        lock (_processHandlers)
        {
            scripted = _processHandlers.Select(h => h(spec)).FirstOrDefault(r => r is not null);
        }
        var id = "p" + Interlocked.Increment(ref _processCounter).ToString("x16", System.Globalization.CultureInfo.InvariantCulture);
        var now = _time.GetUtcNow();
        var command = spec.Shell ? spec.Command : string.Join(' ', new[] { spec.Command }.Concat(spec.Args ?? []));
        var process = new FakeProcess(new ProcessInfo(id, spec.Name, 1000 + _processCounter, ProcessStatuses.Running, null, now, null, command));
        if (scripted is not null)
        {
            process.Stdout.Append(scripted.Stdout);
            process.Stderr.Append(scripted.Stderr);
            process.Info = process.Info with { Status = ProcessStatuses.Exited, ExitCode = scripted.ExitCode, EndedAt = now };
        }
        if (spec.Stdin is not null)
        {
            process.Stdin.Append(spec.Stdin);
        }
        _processes[id] = process;
        // Recorded last: a test that waits for the call then finds the process listed.
        ProcessCalls.Enqueue(spec);
        return Task.FromResult(process.Info);
    }

    /// <summary>Appends output to a running fake process, as if it printed it now.</summary>
    public void AppendProcessOutput(string processId, string stdout, string stderr = "")
    {
        var p = _processes[processId];
        lock (p)
        {
            p.Stdout.Append(stdout);
            p.Stderr.Append(stderr);
        }
    }

    /// <summary>The stdin a fake process received so far.</summary>
    public string ProcessStdin(string processId) => _processes[processId].Stdin.ToString();

    /// <summary>Ends a running fake process with output (for processes without a script).</summary>
    public void CompleteProcess(string processId, int exitCode, string stdout = "", string stderr = "")
    {
        var p = _processes[processId];
        p.Stdout.Append(stdout);
        p.Stderr.Append(stderr);
        p.Info = p.Info with { Status = ProcessStatuses.Exited, ExitCode = exitCode, EndedAt = _time.GetUtcNow() };
    }

    public Task<ProcessInfo> GetProcessAsync(string processId, CancellationToken ct)
    {
        Begin();
        return Task.FromResult(FindProcess(processId).Info);
    }

    public Task<IReadOnlyList<ProcessInfo>> ListProcessesAsync(CancellationToken ct)
    {
        Begin();
        return Task.FromResult<IReadOnlyList<ProcessInfo>>([.. _processes.Values.Select(p => p.Info).OrderBy(p => p.StartedAt)]);
    }

    public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadProcessOutputAsync(string processId, ProcessStream stream, long offset, bool follow,
        [EnumeratorCancellation] CancellationToken ct)
    {
        Begin();
        var p = FindProcess(processId);
        var position = offset;
        while (true)
        {
            byte[] bytes;
            var exited = p.Info.Status == ProcessStatuses.Exited;
            lock (p)
            {
                bytes = Encoding.UTF8.GetBytes((stream == ProcessStream.Stdout ? p.Stdout : p.Stderr).ToString());
            }
            if (position < bytes.Length)
            {
                yield return bytes.AsMemory((int)position);
                position = bytes.Length;
            }
            if (!follow || exited)
            {
                yield break;
            }
            await Task.Delay(20, ct);
        }
    }

    public async Task WriteProcessStdinAsync(string processId, Stream input, bool close, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        Begin();
        var p = FindProcess(processId);
        if (p.Info.Status == ProcessStatuses.Exited)
        {
            throw new OtomoException("process_exited", "The process has ended.", 409);
        }
        using var reader = new StreamReader(input);
        var text = await reader.ReadToEndAsync(ct);
        StdinWrites.Enqueue((processId, text, close));
        p.Stdin.Append(text);
    }

    public Task SignalProcessAsync(string processId, string signal, CancellationToken ct)
    {
        Begin();
        var number = signal switch { "SIGINT" => 2, "SIGTERM" => 15, "SIGKILL" => 9, "SIGHUP" => 1, _ => 0 };
        if (number == 0)
        {
            throw new OtomoException("invalid_signal", "signal must be SIGINT, SIGTERM, SIGKILL or SIGHUP.", 400);
        }
        var p = FindProcess(processId);
        Signals.Enqueue((processId, signal));
        if (p.Info.Status == ProcessStatuses.Running && !(IgnoreSigint && number == 2))
        {
            p.Info = p.Info with { Status = ProcessStatuses.Exited, ExitCode = 128 + number, EndedAt = _time.GetUtcNow() };
        }
        return Task.CompletedTask;
    }

    public Task<FileStat> StatAsync(string path, CancellationToken ct)
    {
        Begin();
        var full = Resolve(path);
        return Task.FromResult(Stat(full, Get(full)));
    }

    public Task<FileListing> ListAsync(string path, int depth, string? glob, CancellationToken ct)
    {
        Begin();
        var root = Resolve(path);
        if (!_nodes.TryGetValue(root, out var node))
        {
            throw new OtomoException("file_not_found", $"'{root}' does not exist.", 404);
        }
        if (!node.IsDir)
        {
            throw new OtomoException("not_a_directory", $"'{root}' is not a directory.", 400);
        }
        var matcher = glob is null ? null : GlobRegex(glob);
        var prefix = root == "/" ? "/" : root + "/";
        var entries = _nodes
            .Where(kv => kv.Key.StartsWith(prefix, StringComparison.Ordinal) && kv.Key != root)
            .Select(kv => (Path: kv.Key, Node: kv.Value, Relative: kv.Key[prefix.Length..]))
            .Where(e => e.Relative.Count(c => c == '/') < Math.Max(1, depth))
            .Where(e => matcher is null || matcher.IsMatch(glob!.Contains('/', StringComparison.Ordinal) ? e.Relative : Path.GetFileName(e.Relative)))
            .OrderBy(e => e.Relative.Count(c => c == '/')).ThenBy(e => !e.Node.IsDir).ThenBy(e => e.Path, StringComparer.Ordinal)
            .ToList();
        var truncated = entries.Count > SandboxdApi.MaxListEntries;
        return Task.FromResult(new FileListing([.. entries.Take(SandboxdApi.MaxListEntries).Select(e => Stat(e.Path, e.Node))], truncated));
    }

    public Task<FileContent> ReadFileAsync(string path, long offset, long? limit, CancellationToken ct)
    {
        Begin();
        var full = Resolve(path);
        FileReads.Enqueue(full);
        var node = Get(full);
        if (node.IsDir)
        {
            throw new OtomoException("is_directory", $"'{full}' is a directory.", 400);
        }
        var start = (int)Math.Min(offset, node.Data.Length);
        var count = (int)Math.Min(limit ?? long.MaxValue, node.Data.Length - start);
        return Task.FromResult(new FileContent(node.Data.AsSpan(start, count).ToArray(), start, node.Data.Length));
    }

    public async Task WriteFileAsync(string path, Stream content, string? mode, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        Begin();
        var full = Resolve(path);
        if (_nodes.TryGetValue(full, out var existing) && existing.IsDir)
        {
            throw new OtomoException("is_directory", $"'{full}' is a directory.", 400);
        }
        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, ct);
        EnsureParents(full);
        var unixMode = mode is null ? existing?.Mode ?? Convert.ToInt32("644", 8) : Convert.ToInt32(mode, 8);
        _nodes[full] = new Node(false, buffer.ToArray(), unixMode, _time.GetUtcNow(), null);
    }

    public Task<EditResult> EditFileAsync(string path, string oldText, string newText, bool replaceAll, CancellationToken ct)
    {
        Begin();
        if (string.IsNullOrEmpty(oldText))
        {
            throw new OtomoException("invalid_request", "oldText must not be empty.", 400);
        }
        var full = Resolve(path);
        var node = Get(full);
        var text = Encoding.UTF8.GetString(node.Data);
        var count = Regex.Count(text, Regex.Escape(oldText));
        if (count == 0)
        {
            throw new OtomoException("not_found", "oldText was not found in the file.", 409);
        }
        if (count > 1 && !replaceAll)
        {
            throw new OtomoException("ambiguous", $"oldText occurs {count} times; make it unique or set replaceAll.", 409);
        }
        var index = text.IndexOf(oldText, StringComparison.Ordinal);
        var updated = replaceAll ? text.Replace(oldText, newText, StringComparison.Ordinal) : string.Concat(text.AsSpan(0, index), newText, text.AsSpan(index + oldText.Length));
        _nodes[full] = node with { Data = Encoding.UTF8.GetBytes(updated), Modified = _time.GetUtcNow() };
        return Task.FromResult(new EditResult(replaceAll ? count : 1));
    }

    public Task DeleteFileAsync(string path, bool recursive, CancellationToken ct)
    {
        Begin();
        var full = Resolve(path);
        var node = Get(full);
        var children = _nodes.Keys.Where(k => k.StartsWith(full + "/", StringComparison.Ordinal)).ToList();
        if (node.IsDir && children.Count > 0 && !recursive)
        {
            throw new OtomoException("directory_not_empty", $"'{full}' is not empty; set recursive=true.", 409);
        }
        foreach (var key in children.Append(full))
        {
            _nodes.TryRemove(key, out _);
        }
        return Task.CompletedTask;
    }

    public Task<SearchResult> SearchAsync(SearchRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        Begin();
        Regex pattern;
        try
        {
            var ignoreCase = request.CaseSensitive switch { true => false, false => true, null => !request.Pattern.Any(char.IsUpper) };
            pattern = new Regex(request.Pattern, ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None);
        }
        catch (ArgumentException ex)
        {
            throw new OtomoException("search_failed", ex.Message, 400);
        }
        var root = Resolve(request.Path);
        var glob = request.Glob is null ? null : GlobRegex(request.Glob);
        var max = request.MaxResults ?? SandboxdApi.DefaultSearchResults;
        var matches = new List<SearchMatch>();
        var truncated = false;
        foreach (var (file, node) in _nodes.Where(kv => !kv.Value.IsDir && (kv.Key == root || kv.Key.StartsWith(root + "/", StringComparison.Ordinal))).OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (glob is not null && !glob.IsMatch(Path.GetFileName(file)))
            {
                continue;
            }
            var lines = Encoding.UTF8.GetString(node.Data).Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                if (!pattern.IsMatch(lines[i]))
                {
                    continue;
                }
                if (matches.Count >= max)
                {
                    truncated = true;
                    break;
                }
                matches.Add(new SearchMatch(file, i + 1, lines[i].TrimEnd('\r')));
            }
        }
        return Task.FromResult(new SearchResult([.. matches], truncated));
    }

    public Task<Stream> DownloadArchiveAsync(string path, CancellationToken ct)
    {
        Begin();
        var full = Resolve(path);
        FileReads.Enqueue(full);
        var node = Get(full);
        if (OnDownloadArchive?.Invoke(full) is { } crafted)
        {
            return Task.FromResult(crafted);
        }
        var stream = new MemoryStream();
        using (var writer = new TarWriter(stream, TarEntryFormat.Pax, leaveOpen: true))
        {
            var items = node.IsDir
                ? _nodes.Where(kv => kv.Key.StartsWith(full + "/", StringComparison.Ordinal)).OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => (Name: kv.Key[(full.Length + 1)..], kv.Value))
                : [(Path.GetFileName(full), node)];
            foreach (var (name, item) in items)
            {
                if (item.LinkTarget is { } target)
                {
                    writer.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, name) { LinkName = target, Mode = (UnixFileMode)item.Mode });
                    continue;
                }
                var entry = new PaxTarEntry(item.IsDir ? TarEntryType.Directory : TarEntryType.RegularFile, item.IsDir ? name + "/" : name)
                {
                    Mode = (UnixFileMode)item.Mode,
                };
                if (!item.IsDir)
                {
                    entry.DataStream = new MemoryStream(item.Data);
                }
                writer.WriteEntry(entry);
            }
        }
        stream.Position = 0;
        return Task.FromResult<Stream>(stream);
    }

    public async Task UploadArchiveAsync(string path, Stream tar, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tar);
        Begin();
        var dest = Resolve(path);
        var staged = new List<(string Path, Node Node)>();
        await using var reader = new TarReader(tar, leaveOpen: true);
        while (await reader.GetNextEntryAsync(copyData: true, ct) is { } entry)
        {
            if (entry.EntryType is TarEntryType.GlobalExtendedAttributes or TarEntryType.ExtendedAttributes)
            {
                continue;
            }
            var name = entry.Name.Replace('\\', '/');
            var target = Resolve(name.StartsWith('/') ? name : dest + "/" + name);
            if (name.StartsWith('/') || !(target == dest || target.StartsWith(dest + "/", StringComparison.Ordinal)))
            {
                throw new OtomoException("archive_entry_outside_path", $"The entry '{entry.Name}' is outside the destination.", 400);
            }
            if (entry.EntryType == TarEntryType.Directory)
            {
                staged.Add((target, new Node(true, [], (int)entry.Mode, _time.GetUtcNow(), null)));
            }
            else if (entry.DataStream is { } data)
            {
                using var buffer = new MemoryStream();
                await data.CopyToAsync(buffer, ct);
                staged.Add((target, new Node(false, buffer.ToArray(), (int)entry.Mode, _time.GetUtcNow(), null)));
            }
        }
        ArchiveUploads.Enqueue((path, [.. staged.Select(e => e.Path)]));
        AddDirectory(dest);
        foreach (var (target, node) in staged)
        {
            EnsureParents(target);
            _nodes[target] = node;
        }
    }

    public Task<IReadOnlyList<ListeningPort>> ListPortsAsync(CancellationToken ct)
    {
        Begin();
        return Task.FromResult<IReadOnlyList<ListeningPort>>([.. Ports]);
    }

    public Task<IReadOnlyList<TerminalSessionInfo>> ListTerminalsAsync(CancellationToken ct)
    {
        Begin();
        return Task.FromResult<IReadOnlyList<TerminalSessionInfo>>([.. _terminals.Select(t => new TerminalSessionInfo(t.Key, "bash -l", t.Value, false)).OrderBy(t => t.CreatedAt)]);
    }

    public Task KillTerminalAsync(string session, CancellationToken ct)
    {
        Begin();
        if (!_terminals.TryRemove(session, out _))
        {
            throw new OtomoException("terminal_not_found", $"Terminal '{session}' does not exist.", 404);
        }
        return Task.CompletedTask;
    }

    /// <summary>A line-echo shell: prints a prompt, echoes keys, answers <c>echo …</c> and reports other commands.</summary>
    public Task<WebSocket> ConnectTerminalAsync(string session, int cols, int rows, string? command, IReadOnlyDictionary<string, string>? envFiles, CancellationToken ct)
    {
        Begin();
        if (envFiles is not null)
        {
            TerminalEnvFiles[session] = new Dictionary<string, string>(envFiles);
        }
        TerminalCommands.Enqueue((session, command));
        OnTerminal?.Invoke(session, command);
        _terminals.TryAdd(session, _time.GetUtcNow());
        var (client, server) = InMemoryWebSocketPair.Create();
        _ = Task.Run(() => RunEchoTerminalAsync(session, server), CancellationToken.None);
        return Task.FromResult(client);
    }

    public Task<HttpResponseMessage> ProxyAsync(int port, HttpRequestMessage request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        Begin();
        if (ProxyHandler?.Invoke(port, request) is { } scripted)
        {
            return Task.FromResult(scripted);
        }
        if (Ports.All(p => p.Port != port))
        {
            throw new OtomoException("port_unreachable", $"Nothing answers on port {port}.", 502);
        }
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($"<!doctype html><title>Fake app</title><h1>Fake app on port {port}</h1><p>{WebUtility.HtmlEncode(request.RequestUri?.ToString())}</p>", Encoding.UTF8, "text/html"),
        };
        response.Headers.TryAddWithoutValidation("Set-Cookie", "fake=1; Path=/");
        return Task.FromResult(response);
    }

    /// <summary>The sandbox side of the host bridge; tests send bridge frames through it (null until connected).</summary>
    public WebSocket? BridgeSandboxSide { get; private set; }

    public Task<WebSocket> ConnectBridgeAsync(CancellationToken ct)
    {
        // Like SandboxdClient: the bridge is otomo's own traffic, not activity, so its (re)connects never keep a sandbox
        // from going idle.
        if (Failure is { } failure)
        {
            throw failure;
        }
        var (client, server) = InMemoryWebSocketPair.Create();
        BridgeSandboxSide = server;
        return Task.FromResult(client);
    }

    public Task<WebSocket> ConnectProxyWebSocketAsync(int port, string pathAndQuery, IReadOnlyList<string> subProtocols, CancellationToken ct) =>
        throw new OtomoException("port_unreachable", "The fake sandbox has no WebSocket apps.", 502);

    public Task<WebSocket> ConnectStdioAsync(StdioSpec spec, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(spec);
        Begin();
        StdioCalls.Enqueue(spec);
        var (client, server) = InMemoryWebSocketPair.Create();
        var handler = StdioHandler;
        _ = Task.Run(async () =>
        {
            Interlocked.Increment(ref _runningStdio);
            using var stop = new CancellationTokenSource();
            try
            {
                if (handler is null)
                {
                    await server.CloseOutputAsync(WebSocketCloseStatus.InternalServerError, $"{spec.Command}: command not found", CancellationToken.None);
                    return;
                }
                await using var stream = WebSocketStream.Create(server, WebSocketMessageType.Binary, ownsWebSocket: false);
                await handler(spec, stream, stop.Token);
                await server.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "exited", CancellationToken.None);
            }
            catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException)
            {
                // The client went away: the process is killed.
            }
            finally
            {
                Interlocked.Decrement(ref _runningStdio);
                server.Dispose();
            }
        }, CancellationToken.None);
        return Task.FromResult(client);
    }

    // ---- internals ------------------------------------------------------------------------------------------------

    private async Task RunEchoTerminalAsync(string session, WebSocket socket)
    {
        const string prompt = "agent@sandbox:~/workspace$ ";
        var line = new StringBuilder();
        var buffer = new byte[4096];
        try
        {
            await SendTextAsync(socket, $"\u001b[1mfake terminal '{session}'\u001b[0m\r\n{prompt}");
            while (socket.State == WebSocketState.Open)
            {
                var result = await socket.ReceiveAsync(buffer, CancellationToken.None);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }
                if (result.MessageType == WebSocketMessageType.Text)
                {
                    continue; // resize
                }
                foreach (var ch in Encoding.UTF8.GetString(buffer, 0, result.Count))
                {
                    if (ch == '\r')
                    {
                        var cmd = line.ToString().Trim();
                        line.Clear();
                        if (cmd == "exit")
                        {
                            await SendTextAsync(socket, "\r\n");
                            await socket.SendAsync("{\"type\":\"exit\",\"code\":0}"u8.ToArray(), WebSocketMessageType.Text, true, CancellationToken.None);
                            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "exited", CancellationToken.None);
                            _terminals.TryRemove(session, out _);
                            return;
                        }
                        var output = cmd.Length == 0 ? "" : cmd.StartsWith("echo ", StringComparison.Ordinal) ? cmd[5..] + "\r\n" : $"fake: {cmd}\r\n";
                        await SendTextAsync(socket, "\r\n" + output + prompt);
                    }
                    else if (ch == '\u007f')
                    {
                        if (line.Length > 0)
                        {
                            line.Length--;
                            await SendTextAsync(socket, "\b \b");
                        }
                    }
                    else if (!char.IsControl(ch))
                    {
                        line.Append(ch);
                        await SendTextAsync(socket, ch.ToString());
                    }
                }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException)
        {
            // Client gone.
        }
    }

    private static Task SendTextAsync(WebSocket socket, string text) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Binary, true, CancellationToken.None);

    private void Begin()
    {
        if (Failure is { } failure)
        {
            throw failure;
        }
        OnActivity?.Invoke();
    }

    private FakeProcess FindProcess(string id) =>
        _processes.TryGetValue(id, out var p) ? p : throw new OtomoException("process_not_found", $"Process '{id}' does not exist.", 404);

    private Node Get(string full) =>
        _nodes.TryGetValue(full, out var node) ? node : throw new OtomoException("file_not_found", $"'{full}' does not exist.", 404);

    private void EnsureParents(string full)
    {
        // Sandbox paths are POSIX paths on every host OS: Path.GetDirectoryName would give "\home\agent" on Windows.
        for (var dir = PosixParent(full); !string.IsNullOrEmpty(dir); dir = PosixParent(dir))
        {
            _nodes.TryAdd(dir, new Node(true, [], Convert.ToInt32("755", 8), _time.GetUtcNow(), null));
            if (dir == "/")
            {
                break;
            }
        }
    }

    /// <summary>The parent of a resolved POSIX path: "/" for a top-level entry, null for "/".</summary>
    private static string? PosixParent(string full)
    {
        if (full == "/")
        {
            return null;
        }
        var slash = full.LastIndexOf('/');
        return slash <= 0 ? "/" : full[..slash];
    }

    private static FileStat Stat(string full, Node node) =>
        new(full, node.LinkTarget is not null ? FileTypes.Symlink : node.IsDir ? FileTypes.Dir : FileTypes.File, node.IsDir ? 0 : node.Data.Length, "0" + Convert.ToString(node.Mode, 8).PadLeft(3, '0'), node.Modified);

    public static string Resolve(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return SandboxdApi.WorkspacePath;
        }
        var combined = path == "~" ? SandboxdApi.HomePath
            : path.StartsWith("~/", StringComparison.Ordinal) ? SandboxdApi.HomePath + "/" + path[2..]
            : path.StartsWith('/') ? path
            : SandboxdApi.WorkspacePath + "/" + path;
        var parts = new List<string>();
        foreach (var part in combined.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == "..")
            {
                if (parts.Count > 0)
                {
                    parts.RemoveAt(parts.Count - 1);
                }
            }
            else if (part != ".")
            {
                parts.Add(part);
            }
        }
        return "/" + string.Join('/', parts);
    }

    private static Regex GlobRegex(string glob)
    {
        var pattern = Regex.Escape(glob).Replace(@"\*\*/", "(?:.*/)?", StringComparison.Ordinal).Replace(@"\*\*", ".*", StringComparison.Ordinal)
            .Replace(@"\*", "[^/]*", StringComparison.Ordinal).Replace(@"\?", "[^/]", StringComparison.Ordinal);
        pattern = Regex.Replace(pattern, @"\\\{([^}]*)}", m => "(?:" + m.Groups[1].Value.Replace(",", "|", StringComparison.Ordinal) + ")");
        return new Regex("^" + pattern + "$");
    }

    private static string Cap(string text, int maxBytes)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return bytes.Length <= maxBytes ? text : Encoding.UTF8.GetString(bytes, 0, maxBytes);
    }

    private sealed record Node(bool IsDir, byte[] Data, int Mode, DateTimeOffset Modified, string? LinkTarget);

    private sealed class FakeProcess(ProcessInfo info)
    {
        public ProcessInfo Info { get; set; } = info;
        public StringBuilder Stdout { get; } = new();
        public StringBuilder Stderr { get; } = new();
        public StringBuilder Stdin { get; } = new();
    }
}

/// <summary>Two connected WebSockets over in-memory pipes.</summary>
public static class InMemoryWebSocketPair
{
    public static (WebSocket Client, WebSocket Server) Create()
    {
        var toServer = new Pipe();
        var toClient = new Pipe();
        var client = WebSocket.CreateFromStream(new DuplexStream(toClient.Reader.AsStream(), toServer.Writer.AsStream()), isServer: false, null, TimeSpan.Zero);
        var server = WebSocket.CreateFromStream(new DuplexStream(toServer.Reader.AsStream(), toClient.Writer.AsStream()), isServer: true, null, TimeSpan.Zero);
        return (client, server);
    }

    private sealed class DuplexStream(Stream read, Stream write) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => write.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => write.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => read.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => read.ReadAsync(buffer, cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => read.ReadAsync(buffer, offset, count, cancellationToken);
        public override void Write(byte[] buffer, int offset, int count) => write.Write(buffer, offset, count);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await write.WriteAsync(buffer, cancellationToken);
            await write.FlushAsync(cancellationToken);
        }

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            await WriteAsync(buffer.AsMemory(offset, count), cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                read.Dispose();
                write.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
