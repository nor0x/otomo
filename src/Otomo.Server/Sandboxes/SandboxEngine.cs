using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Otomo.Core;
using Otomo.Sandbox;

namespace Otomo.Server.Sandboxes;

/// <summary>
/// The last known state of the container engine (spec 09 §6.1), for code that cannot wait: <c>/api/meta</c> features,
/// the runtime's tool filter and agent validation. <see cref="SandboxEngineMonitor"/> refreshes it every minute.
/// </summary>
public sealed class SandboxEngine(ISandboxProvider provider)
{
    private volatile EngineStatus _current = new(provider.Kind.ToString(), EngineStatus.Unavailable, Error: "The engine has not been checked yet.");

    public EngineStatus Current => _current;

    public bool IsAvailable => _current.IsAvailable;

    public async Task<EngineStatus> RefreshAsync(CancellationToken ct)
    {
        var status = await provider.GetEngineStatusAsync(ct);
        _current = status;
        return status;
    }

    /// <summary>Throws 503 <c>sandbox_unavailable</c> unless the engine answers.</summary>
    public async Task RequireAvailableAsync(CancellationToken ct)
    {
        var status = await RefreshAsync(ct);
        if (!status.IsAvailable)
        {
            var error = new OtomoException("sandbox_unavailable", status.Status == EngineStatus.Disabled
                ? "Sandboxes are turned off on this server."
                : $"No container engine is available: {status.Error ?? "unknown error"}", 503);
            error.Details["engineStatus"] = status.Status;
            throw error;
        }
    }
}

/// <summary>Checks the engine at startup and every minute, and logs when it comes or goes.</summary>
public sealed partial class SandboxEngineMonitor(SandboxEngine engine, TimeProvider time, ILogger<SandboxEngineMonitor> log) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        // A first answer before the server takes requests, so features are right from the start.
        await CheckAsync(null, cancellationToken);
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, time);
        var last = engine.Current.Status;
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            last = await CheckAsync(last, stoppingToken);
        }
    }

    private async Task<string> CheckAsync(string? last, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var status = await engine.RefreshAsync(timeout.Token);
            if (status.Status != last)
            {
                LogStatus(status.Provider, status.Status, status.Version, status.Endpoint, status.Error);
            }
            return status.Status;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !ct.IsCancellationRequested)
        {
            LogCheckFailed(ex);
            return last ?? EngineStatus.Unavailable;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Sandbox engine {Provider}: {Status} (version {Version}, endpoint {Endpoint}) {Error}")]
    private partial void LogStatus(string provider, string status, string? version, string? endpoint, string? error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Checking the sandbox engine failed")]
    private partial void LogCheckFailed(Exception ex);
}
