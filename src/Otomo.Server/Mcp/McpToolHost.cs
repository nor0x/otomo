using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Durable;
using Otomo.Runtime.Tools;
using Otomo.Sandbox;

namespace Otomo.Server.Mcp;

/// <summary>
/// The tool host of an MCP call: no durable task, so memos just run (an MCP call is not rerun after a crash; the CLI
/// sees a failed call) and there is no commit to join. The tools offered on the bridge use neither the task nor <see cref="Tx"/>.
/// </summary>
internal sealed class McpToolHost(IServiceProvider services, Guid agentId) : IToolHost
{
    public IServiceProvider Services => services;

    public Guid TaskId => Guid.Empty;

    public TimeProvider Time => services.GetRequiredService<TimeProvider>();

    public CommitBuilder Tx => throw new NotSupportedException("Tools called through otomo's MCP server have no durable commit.");

    public Task<ISandboxSession> GetSandboxAsync(CancellationToken ct) =>
        (services.GetService<ISandboxManager>() ?? throw new OtomoException("sandbox_unavailable", "This server has no sandbox provider.", 503))
            .GetSessionAsync(agentId, ct);

    public Task<T> MemoAsync<T>(string key, Func<CancellationToken, Task<T>> compute, CancellationToken ct) => compute(ct);

    public void ReportProgress(string message)
    {
        // The CLI's tool card shows the call; there is no otomo tool call to report progress on.
    }
}
