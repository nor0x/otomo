using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Otomo.Core.Abstractions;
using Otomo.Durable;

namespace Otomo.Runtime;

/// <summary>
/// Log scopes of the runtime (spec 18 §5.1): every phase execution of a runtime task runs inside a scope with the IDs
/// it works for, so every log line written during it (by any category) carries <c>AgentId</c>, <c>RunId</c>, ...
/// </summary>
public static class RuntimeLogScope
{
    public const string WorkspaceId = "WorkspaceId";
    public const string AgentId = "AgentId";
    public const string RunId = "RunId";
    public const string ThreadId = "ThreadId";
    public const string ToolCallId = "ToolCallId";
    public const string TraceId = "TraceId";

    /// <summary>Wraps each phase handler so it runs inside the scope <paramref name="values"/> returns for the task's state.</summary>
    public static IReadOnlyDictionary<string, PhaseHandler<TState>> Wrap<TState>(
        IReadOnlyDictionary<string, PhaseHandler<TState>> phases, ILogger log, Func<TState, Dictionary<string, object?>> values)
        where TState : class
    {
        ArgumentNullException.ThrowIfNull(phases);
        return phases.ToDictionary(p => p.Key, p =>
        {
            var handler = p.Value;
            return (PhaseHandler<TState>)(async (ctx, ct) =>
            {
                using var scope = Begin(log, ctx, values);
                return await handler(ctx, ct);
            });
        });
    }

    /// <summary>Opens the scope for code outside a phase handler, such as <c>OnAbortAsync</c>.</summary>
    public static IDisposable? Begin<TState>(ILogger log, TaskContext<TState> ctx, Func<TState, Dictionary<string, object?>> values)
        where TState : class
    {
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(values);
        var scope = values(ctx.State);
        if (ctx.Services.GetService<IWorkspaceContext>() is { } workspace)
        {
            scope[WorkspaceId] = workspace.WorkspaceId;
        }
        return log.BeginScope(scope);
    }
}
