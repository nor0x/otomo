using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Agents;
using Otomo.Durable;
using Otomo.Persistence;
using Otomo.Runtime;
using Otomo.Runtime.Tasks;
using Otomo.Runtime.Tools;
using Otomo.Runtime.Tools.Browser;
using Otomo.Sandbox;

namespace Otomo.Server.Mcp;

/// <summary>
/// The browser tools of spec 10 §5.2 on otomo's MCP server, for agents whose browser is on (D79): external CLI agents
/// drive the same sandbox browser as native agents, with the same lease, approval keys and results. The gate sees each
/// call with the tool's own descriptor; the call runs the native tool code outside a durable task.
/// </summary>
internal static class McpBrowserTools
{
    public static readonly IReadOnlyList<OtomoMcpTool> Tools = [.. BrowserToolProvider.CreateAll().Select(ToMcp)];

    /// <summary>Like the native registry: the browser is on and the server has a sandbox provider.</summary>
    public static bool OfferedTo(AgentConfig config, IServiceProvider services) =>
        config.Browser.Mode != BrowserMode.Off && config.Sandbox.Enabled && services.GetService<ISandboxManager>() is not null;

    private static OtomoMcpTool ToMcp(BrowserTool tool)
    {
        var d = tool.Descriptor;
        return new OtomoMcpTool(d.Name, d.Description, d.InputSchema, d.Risk, ForAgents: true, (call, ct) => RunAsync(tool, call, ct))
        {
            Descriptor = d,
            OfferedTo = OfferedTo,
        };
    }

    private static async Task<object> RunAsync(BrowserTool tool, OtomoMcpCall call, CancellationToken ct)
    {
        if (ToolTaskDefinition.Validate(tool.Descriptor.InputSchema, call.Arguments) is { } problems)
        {
            throw OtomoException.Validation("invalid_arguments", problems);
        }
        var caller = (OtomoMcpCaller.Agent)call.Caller;
        var services = call.Services;
        var store = services.GetRequiredService<IRuntimeStore>();
        var agent = await store.GetAgentAsync(caller.Identity.AgentId, ct) ?? throw OtomoException.NotFound("agent_not_found", "The agent does not exist.");
        var config = (await store.GetAgentVersionAsync(agent.CurrentVersionId, ct))?.Config ?? new AgentConfig();
        var run = caller.RunId is { } runId ? await services.GetRequiredService<OtomoDbContext>().Runs.AsNoTracking().FirstOrDefaultAsync(r => r.Id == runId, ct) : null;
        var invocation = new ToolInvocation(Guid.CreateVersion7(), run?.Id ?? Guid.Empty, run?.ThreadId ?? Guid.Empty, agent.Id, config, call.Arguments,
            new Host(services, agent.Id));
        var result = await tool.ExecuteAsync(invocation, ct);
        return await ToCallResultAsync(services, result, ct);
    }

    /// <summary>Text and JSON become text blocks, images (screenshots) image blocks with the stored PNG.</summary>
    internal static async Task<CallToolResult> ToCallResultAsync(IServiceProvider services, ToolResult result, CancellationToken ct)
    {
        var blocks = new List<ContentBlock>();
        foreach (var content in result.Content)
        {
            switch (content)
            {
                case { Type: "image", File: { } file }:
                    var (stored, stream) = await services.GetRequiredService<IFileService>().OpenAsync(file.FileId, ct);
                    await using (stream)
                    {
                        using var buffer = new MemoryStream();
                        await stream.CopyToAsync(buffer, ct);
                        blocks.Add(ImageContentBlock.FromBytes(buffer.ToArray(), stored.MimeType));
                    }
                    break;
                case { Type: "json", Json: { } json }:
                    blocks.Add(new TextContentBlock { Text = json.GetRawText() });
                    break;
                case { Text: { } text }:
                    blocks.Add(new TextContentBlock { Text = text });
                    break;
            }
        }
        return new CallToolResult { Content = blocks, IsError = result.Status == ToolResultStatus.Error ? true : null };
    }

    /// <summary>
    /// The tool host of an MCP call: no durable task, so memos just run (an MCP call is not rerun after a crash; the CLI
    /// sees a failed call) and there is no commit to join. Browser tools use neither the task nor <see cref="Tx"/>.
    /// </summary>
    private sealed class Host(IServiceProvider services, Guid agentId) : IToolHost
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
}
