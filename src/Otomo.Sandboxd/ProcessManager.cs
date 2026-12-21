using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using Otomo.Sandbox.Contracts;

namespace Otomo.Sandboxd;

/// <summary>
/// Detached processes (spec 09 §5.2). Each one runs in its own process group, independent of the HTTP request that
/// started it; its stdout and stderr go to <c>~/.otomo/proc/&lt;id&gt;/stdout|stderr</c> and its state to
/// <c>meta.json</c>, so output can be read from any offset, also after the process ended.
/// </summary>
public sealed class ProcessManager(Launcher launcher, TimeProvider time, ILogger<ProcessManager> log) : IDisposable
{
    private readonly ConcurrentDictionary<string, ManagedProcess> _processes = new(StringComparer.Ordinal);
    private bool _loaded;

    public ProcessInfo Start(ProcessStartSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (string.IsNullOrWhiteSpace(spec.Command))
        {
            throw SandboxdException.BadRequest("invalid_request", "command is required.");
        }
        var argv = spec.Shell ? Launcher.Shell(spec.Command) : [spec.Command, .. spec.Args ?? []];
        var info = launcher.Create(argv, spec.Cwd, spec.Env, spec.EnvFiles);
        var id = "p" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        var dir = Path.Combine(launcher.Options.ProcessDir, id);
        Directory.CreateDirectory(dir);

        Process process;
        try
        {
            process = Process.Start(info) ?? throw new SandboxdException("The process could not be started.");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw SandboxdException.BadRequest("start_failed", ex.Message);
        }
        var display = spec.Shell ? spec.Command : string.Join(' ', argv);
        var managed = new ManagedProcess(id, dir, process,
            new ProcessInfo(id, spec.Name, process.Id, ProcessStatuses.Running, null, time.GetUtcNow(), null, display), time, log);
        _processes[id] = managed;
        managed.Begin(spec.Stdin);
        return managed.Info;
    }

    public IReadOnlyList<ProcessInfo> List()
    {
        LoadPrevious();
        return [.. _processes.Values.Select(p => p.Info).OrderBy(p => p.StartedAt)];
    }

    public ProcessInfo Get(string id) => Find(id).Info;

    public async Task WriteStdinAsync(string id, Stream body, bool close, CancellationToken ct) =>
        await Find(id).WriteStdinAsync(body, close, ct);

    public void Signal(string id, string signal)
    {
        var number = Native.ParseSignal(signal)
            ?? throw SandboxdException.BadRequest("invalid_signal", "signal must be SIGINT, SIGTERM, SIGKILL or SIGHUP.");
        Find(id).Signal(number);
    }

    /// <summary>Copies a stream's output from <paramref name="offset"/>; with <paramref name="follow"/> until the process ended.</summary>
    public async Task CopyOutputAsync(string id, ProcessStream stream, long offset, bool follow, Stream destination, CancellationToken ct)
    {
        var managed = Find(id);
        var path = Path.Combine(managed.Directory, stream == ProcessStream.Stdout ? "stdout" : "stderr");
        await using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        file.Seek(Math.Min(offset, file.Length), SeekOrigin.Begin);
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var finished = managed.OutputComplete;
            int read;
            while ((read = await file.ReadAsync(buffer, ct)) > 0)
            {
                await destination.WriteAsync(buffer.AsMemory(0, read), ct);
                await destination.FlushAsync(ct);
            }
            if (!follow || finished)
            {
                return;
            }
            await managed.WaitForOutputAsync(TimeSpan.FromMilliseconds(500), ct);
        }
    }

    /// <summary>
    /// <c>GET /v1/stdio</c> (WebSocket): starts a process and bridges its stdin/stdout as binary frames; stderr goes to the
    /// process log. The first text frame may carry environment variables. Closing the socket kills the process.
    /// </summary>
    public async Task RunStdioAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            throw SandboxdException.BadRequest("websocket_required", "This endpoint needs a WebSocket.");
        }
        var command = Http.RequiredQuery(context, "command");
        var args = context.Request.Query["args"].Where(a => a is not null).Select(a => a!).ToArray();
        var cwd = Http.Query(context, "cwd");
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        var ct = context.RequestAborted;

        Dictionary<string, string>? env = null;
        var first = await WebSocketFrames.ReceiveMessageAsync(socket, ct);
        if (first is { Type: WebSocketMessageType.Text } text)
        {
            env = JsonSerializer.Deserialize(text.Data, SandboxdJsonContext.Default.StdioStart)?.Env;
        }
        ProcessInfo info;
        try
        {
            info = Start(new ProcessStartSpec { Command = command, Args = args, Cwd = cwd, Env = env, Name = "stdio" });
        }
        catch (SandboxdException ex)
        {
            await socket.CloseAsync(WebSocketCloseStatus.InternalServerError, ex.Message.Length > 120 ? ex.Message[..120] : ex.Message, ct);
            return;
        }
        var managed = Find(info.ProcessId);
        try
        {
            if (first is { Type: WebSocketMessageType.Binary } initial)
            {
                await managed.WriteStdinAsync(new MemoryStream(initial.Data), close: false, ct);
            }
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var output = Task.Run(async () =>
            {
                await using var sink = new WebSocketBinaryStream(socket);
                await CopyOutputAsync(info.ProcessId, ProcessStream.Stdout, 0, follow: true, sink, stop.Token);
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "exited", CancellationToken.None);
            }, stop.Token);
            while (true)
            {
                var message = await WebSocketFrames.ReceiveMessageAsync(socket, stop.Token);
                if (message is null)
                {
                    break;
                }
                if (message.Type == WebSocketMessageType.Binary)
                {
                    await managed.WriteStdinAsync(new MemoryStream(message.Data), close: false, stop.Token);
                }
            }
            await stop.CancelAsync();
            try
            {
                await output;
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException)
            {
                // Closing.
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException)
        {
            // The client went away.
        }
        finally
        {
            managed.Signal(Native.SIGKILL);
        }
    }

    private ManagedProcess Find(string id)
    {
        LoadPrevious();
        return _processes.TryGetValue(id, out var p) ? p : throw SandboxdException.NotFound("process_not_found", $"Process '{id}' does not exist.");
    }

    /// <summary>Processes of an earlier sandboxd run are listed from their <c>meta.json</c> (ended, output kept).</summary>
    private void LoadPrevious()
    {
        if (_loaded)
        {
            return;
        }
        _loaded = true;
        if (!Directory.Exists(launcher.Options.ProcessDir))
        {
            return;
        }
        foreach (var dir in Directory.EnumerateDirectories(launcher.Options.ProcessDir))
        {
            var meta = Path.Combine(dir, "meta.json");
            try
            {
                if (!File.Exists(meta) || JsonSerializer.Deserialize(File.ReadAllText(meta), SandboxdJsonContext.Default.ProcessInfo) is not { } info)
                {
                    continue;
                }
                if (info.Status == ProcessStatuses.Running)
                {
                    info = info with { Status = ProcessStatuses.Exited, EndedAt = info.EndedAt ?? info.StartedAt };
                }
                _processes.TryAdd(info.ProcessId, ManagedProcess.Ended(info, dir, time, log));
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                log.LogWarning("Skipping unreadable process folder {Dir}: {Error}", dir, ex.Message);
            }
        }
    }

    public void Dispose()
    {
        foreach (var p in _processes.Values)
        {
            p.Dispose();
        }
    }
}

internal sealed class ManagedProcess : IDisposable
{
    private readonly Process? _process;
    private readonly TimeProvider _time;
    private readonly ILogger _log;
    private readonly SemaphoreSlim _stdinLock = new(1, 1);
    private readonly Lock _gate = new();
    private TaskCompletionSource _outputChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _outputComplete;
    private bool _stdinClosed;

    public ManagedProcess(string id, string directory, Process? process, ProcessInfo info, TimeProvider time, ILogger log)
    {
        Id = id;
        Directory = directory;
        _process = process;
        Info = info;
        _time = time;
        _log = log;
    }

    public static ManagedProcess Ended(ProcessInfo info, string directory, TimeProvider time, ILogger log) =>
        new(info.ProcessId, directory, null, info, time, log) { _outputComplete = true, _stdinClosed = true };

    public string Id { get; }
    public string Directory { get; }
    public ProcessInfo Info { get; private set; }

    /// <summary>The process ended and all its output is in the files.</summary>
    public bool OutputComplete => _outputComplete;

    public void Begin(string? stdin)
    {
        var process = _process!;
        SaveMeta();
        var stdout = PumpAsync(process.StandardOutput.BaseStream, Path.Combine(Directory, "stdout"));
        var stderr = PumpAsync(process.StandardError.BaseStream, Path.Combine(Directory, "stderr"));
        if (!string.IsNullOrEmpty(stdin))
        {
            _ = WriteStdinAsync(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(stdin)), close: false, CancellationToken.None);
        }
        _ = Task.Run(async () =>
        {
            await process.WaitForExitAsync();
            // Background children may keep the pipes open: their later output still lands in the files.
            try
            {
                await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(2), _time);
            }
            catch (TimeoutException)
            {
                // Reported as ended; the pumps keep writing.
            }
            lock (_gate)
            {
                Info = Info with { Status = ProcessStatuses.Exited, ExitCode = process.ExitCode, EndedAt = _time.GetUtcNow() };
            }
            SaveMeta();
            _outputComplete = true;
            Pulse();
        });
    }

    public async Task WriteStdinAsync(Stream body, bool close, CancellationToken ct)
    {
        if (_process is null || _outputComplete)
        {
            throw SandboxdException.Conflict("process_exited", "The process has ended.");
        }
        await _stdinLock.WaitAsync(ct);
        try
        {
            if (_stdinClosed)
            {
                throw SandboxdException.Conflict("stdin_closed", "The process's input is closed.");
            }
            try
            {
                await body.CopyToAsync(_process.StandardInput.BaseStream, ct);
                await _process.StandardInput.BaseStream.FlushAsync(ct);
                if (close)
                {
                    _process.StandardInput.Close();
                    _stdinClosed = true;
                }
            }
            catch (IOException)
            {
                _stdinClosed = true;
                throw SandboxdException.Conflict("stdin_closed", "The process does not read its input any more.");
            }
        }
        finally
        {
            _stdinLock.Release();
        }
    }

    public void Signal(int signal)
    {
        if (_process is null || _outputComplete)
        {
            return;
        }
        Native.SignalGroup(_process.Id, signal);
    }

    public async Task WaitForOutputAsync(TimeSpan max, CancellationToken ct)
    {
        Task changed;
        lock (_gate)
        {
            changed = _outputChanged.Task;
        }
        try
        {
            await changed.WaitAsync(max, _time, ct);
        }
        catch (TimeoutException)
        {
            // Poll again.
        }
    }

    private async Task PumpAsync(Stream source, string path)
    {
        try
        {
            await using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[16 * 1024];
            int read;
            while ((read = await source.ReadAsync(buffer)) > 0)
            {
                await file.WriteAsync(buffer.AsMemory(0, read));
                await file.FlushAsync();
                Pulse();
            }
        }
        catch (IOException ex)
        {
            _log.LogWarning("Output of process {ProcessId} stopped: {Error}", Id, ex.Message);
        }
    }

    private void Pulse()
    {
        TaskCompletionSource previous;
        lock (_gate)
        {
            previous = _outputChanged;
            _outputChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        previous.TrySetResult();
    }

    private void SaveMeta()
    {
        ProcessInfo info;
        lock (_gate)
        {
            info = Info;
        }
        try
        {
            var path = Path.Combine(Directory, "meta.json");
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(info, SandboxdJsonContext.Default.ProcessInfo));
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (IOException ex)
        {
            _log.LogWarning("Could not write meta.json of process {ProcessId}: {Error}", Id, ex.Message);
        }
    }

    public void Dispose()
    {
        _process?.Dispose();
        _stdinLock.Dispose();
    }
}

internal static class ProcessEndpoints
{
    public static void Map(RouteGroupBuilder v1)
    {
        v1.MapPost("/processes", async c =>
        {
            var processes = c.Service<ProcessManager>();
            var spec = await Http.ReadJsonAsync(c, SandboxdJsonContext.Default.ProcessStartSpec);
            await Http.WriteJsonAsync(c, processes.Start(spec), SandboxdJsonContext.Default.ProcessInfo, 201);
        });
        v1.MapGet("/processes", c =>
        {
            var processes = c.Service<ProcessManager>();
            return Http.WriteJsonAsync(c, processes.List().ToArray(), SandboxdJsonContext.Default.ProcessInfoArray);
        });
        v1.MapGet("/processes/{id}", c =>
        {
            var processes = c.Service<ProcessManager>();
            var id = c.Route("id");
            return Http.WriteJsonAsync(c, processes.Get(id), SandboxdJsonContext.Default.ProcessInfo);
        });
        v1.MapGet("/processes/{id}/output", async c =>
        {
            var processes = c.Service<ProcessManager>();
            var id = c.Route("id");
            var stream = (Http.Query(c, "stream") ?? "stdout").ToLowerInvariant() switch
            {
                "stdout" => ProcessStream.Stdout,
                "stderr" => ProcessStream.Stderr,
                _ => throw SandboxdException.BadRequest("invalid_request", "stream must be stdout or stderr."),
            };
            processes.Get(id);
            c.Response.ContentType = "application/octet-stream";
            await c.Response.StartAsync(c.RequestAborted);
            await processes.CopyOutputAsync(id, stream, Http.QueryLong(c, "offset", 0), Http.QueryBool(c, "follow"), c.Response.Body, c.RequestAborted);
        });
        v1.MapPost("/processes/{id}/stdin", async c =>
        {
            var processes = c.Service<ProcessManager>();
            var id = c.Route("id");
            await processes.WriteStdinAsync(id, c.Request.Body, Http.QueryBool(c, "close"), c.RequestAborted);
            c.Response.StatusCode = 204;
        });
        v1.MapPost("/processes/{id}/signal", async c =>
        {
            var processes = c.Service<ProcessManager>();
            var id = c.Route("id");
            var request = await Http.ReadJsonAsync(c, SandboxdJsonContext.Default.SignalRequest);
            processes.Signal(id, request.Signal);
            c.Response.StatusCode = 204;
        });
    }
}
