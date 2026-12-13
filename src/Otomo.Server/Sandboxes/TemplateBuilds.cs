using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entities;
using Otomo.Sandbox;
using Otomo.Server.Realtime;

namespace Otomo.Server.Sandboxes;

/// <summary>Build events on the workspace topic: one per log line, then the result.</summary>
public sealed record TemplateBuildLogEvent(Guid TemplateId, string Line);

public sealed record TemplateBuildFinishedEvent(Guid TemplateId, bool Ok, string ImageTag, bool Built, string? ErrorCode, string? Error);

/// <summary>
/// Template image prebuilds (<c>POST /api/sandbox-templates/{id}/build</c>, spec 09 §6.2): one at a time per template, in
/// the background. Lines go to the log (category <c>Sandbox.Build</c>) and to the UI as <c>sandboxTemplate.buildLog</c>.
/// Provisioning builds the same image on demand; a prebuild only saves the wait.
/// </summary>
public sealed partial class TemplateBuilds(ISandboxProvider provider, IServiceScopeFactory scopes, ILoggerFactory loggers, IHostApplicationLifetime lifetime)
{
    public const string BuildLogEvent = "sandboxTemplate.buildLog";
    public const string BuildFinishedEvent = "sandboxTemplate.buildFinished";

    private readonly ConcurrentDictionary<Guid, Task> _running = new();
    private readonly ILogger _log = loggers.CreateLogger("Sandbox.Build");

    public bool IsBuilding(Guid templateId) => _running.ContainsKey(templateId);

    /// <summary>Starts a build of the template as it is now; false when one is already running.</summary>
    public bool Start(SandboxTemplate template)
    {
        ArgumentNullException.ThrowIfNull(template);
        var snapshot = new SandboxTemplate
        {
            Id = template.Id,
            WorkspaceId = template.WorkspaceId,
            Name = template.Name,
            BaseImage = template.BaseImage,
            DockerfileFragment = template.DockerfileFragment,
            Revision = template.Revision,
        };
        var started = false;
        _running.GetOrAdd(template.Id, _ =>
        {
            started = true;
            return Task.Run(() => RunAsync(snapshot), CancellationToken.None);
        });
        return started;
    }

    private async Task RunAsync(SandboxTemplate template)
    {
        var ct = lifetime.ApplicationStopping;
        await using var scope = scopes.CreateAsyncScope();
        var events = scope.ServiceProvider.GetRequiredService<IEventPublisher>();
        using var logScope = _log.BeginScope(new Dictionary<string, object> { ["SandboxTemplateId"] = template.Id });
        var lines = new BlockingProgress(line =>
        {
            LogLine(template.Id, line);
            _ = PublishAsync(events, BuildLogEvent, new TemplateBuildLogEvent(template.Id, line));
        });
        TemplateBuildFinishedEvent result;
        try
        {
            var built = await provider.BuildTemplateImageAsync(template, lines, ct);
            result = new TemplateBuildFinishedEvent(template.Id, true, built.ImageTag, built.Built, null, null);
            LogBuilt(template.Id, built.ImageTag, built.Built);
        }
        catch (OtomoException ex)
        {
            result = new TemplateBuildFinishedEvent(template.Id, false, "", false, ex.ErrorCode, ex.Message);
            LogFailed(template.Id, ex.ErrorCode, ex.Message);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            result = new TemplateBuildFinishedEvent(template.Id, false, "", false, "cancelled", "The server is stopping.");
        }
        finally
        {
            _running.TryRemove(template.Id, out _);
        }
        await PublishAsync(events, BuildFinishedEvent, result);
    }

    private static async Task PublishAsync(IEventPublisher events, string type, object data)
    {
        try
        {
            await events.PublishAsync(Topics.Workspace, type, data, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Events are hints for the UI.
        }
    }

    /// <summary>Reports synchronously (Progress&lt;T&gt; posts to the thread pool and would reorder lines).</summary>
    private sealed class BlockingProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Template {TemplateId} build: {Line}")]
    private partial void LogLine(Guid templateId, string line);

    [LoggerMessage(Level = LogLevel.Information, Message = "Template {TemplateId} image {ImageTag} ready (built: {Built}).")]
    private partial void LogBuilt(Guid templateId, string imageTag, bool built);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Template {TemplateId} build failed: {ErrorCode} {Error}")]
    private partial void LogFailed(Guid templateId, string errorCode, string error);
}
