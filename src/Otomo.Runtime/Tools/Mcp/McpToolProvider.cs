using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entities;
using Otomo.Core.Entries;
using Otomo.Mcp;

namespace Otomo.Runtime.Tools.Mcp;

/// <summary>
/// The tools of an agent's MCP bindings (spec 13 §5.2, MC-05): each enabled server's cached tools, filtered by the
/// binding's <c>AllowedTools</c>. Context building only reads the cache; no connection is opened here.
/// </summary>
public sealed class McpToolProvider(IRuntimeStore store) : IToolProvider
{
    public async ValueTask<IReadOnlyList<IAgentTool>> GetToolsAsync(ToolProviderContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        if (ctx.Config.McpServers.Length == 0)
        {
            return [];
        }
        var servers = (await store.GetMcpServersAsync([.. ctx.Config.McpServers.Select(b => b.McpServerId)], ct)).ToDictionary(s => s.Id);
        var tools = new List<IAgentTool>();
        foreach (var binding in ctx.Config.McpServers)
        {
            if (!servers.TryGetValue(binding.McpServerId, out var server) || !server.Enabled)
            {
                continue;
            }
            var allowed = binding.AllowedTools is null ? null : new HashSet<string>(binding.AllowedTools, StringComparer.Ordinal);
            foreach (var tool in server.ToolCache)
            {
                if ((allowed is null || allowed.Contains(tool.Name)) && McpToolMapping.IsObjectSchema(tool.InputSchema))
                {
                    tools.Add(new McpAgentTool(server, tool));
                }
            }
        }
        return tools;
    }
}

/// <summary>
/// One MCP tool (spec 13 §5.2): calls it through the pooled session, retrying a failed connection once, and maps the
/// result. The result is untrusted data (D16); nothing in it changes approvals or other decisions.
/// </summary>
public sealed class McpAgentTool : IAgentTool
{
    /// <summary>Text of an embedded resource kept in the result.</summary>
    public const int MaxResourceChars = 20_000;

    /// <summary>Largest image stored from a result.</summary>
    public const int MaxImageBytes = 10 * 1024 * 1024;

    /// <summary>Longer than the default: a call may wait up to 30 minutes for an elicitation answer (spec 13 §6.4).</summary>
    public static readonly TimeSpan CallTimeout = TimeSpan.FromMinutes(40);

    private static readonly HashSet<string> ImageTypes = new(StringComparer.OrdinalIgnoreCase) { "image/png", "image/jpeg", "image/gif", "image/webp" };

    public McpAgentTool(McpServer server, McpToolInfo tool)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(tool);
        ServerId = server.Id;
        ServerName = server.Name;
        ToolName = tool.Name;
        Transport = server.Transport;
        var (risk, replay) = McpToolMapping.Classify(tool.Annotations);
        Descriptor = new ToolDescriptor(
            McpToolMapping.ToolName(server.Name, tool.Name),
            McpToolMapping.Description(server.Name, tool.Description),
            tool.InputSchema,
            ToolSource.Mcp,
            risk,
            replay,
            server.Transport == McpTransport.Stdio ? ToolNeeds.Sandbox : ToolNeeds.None,
            Timeout: CallTimeout)
        {
            DefaultApproval = server.DefaultApproval,
        };
    }

    public ToolDescriptor Descriptor { get; }

    public Guid ServerId { get; }

    public string ServerName { get; }

    /// <summary>The tool's name on the MCP server.</summary>
    public string ToolName { get; }

    public McpTransport Transport { get; }

    public async ValueTask<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        var services = invocation.Host.Services;
        if (services.GetService<IMcpConnectionFactory>() is not { } factory || services.GetService<IMcpClientPool>() is not { } pool)
        {
            return ToolResult.Error("mcp_unavailable", "MCP servers are not available on this otomo server.");
        }

        McpConnection connection;
        try
        {
            connection = await factory.CreateAsync(ServerId, invocation.AgentId, Transport == McpTransport.Stdio ? invocation.Host.GetSandboxAsync : null, ct);
        }
        catch (OtomoException ex) when (ex.ErrorCode is "mcp_server_not_found" or "mcp_server_disabled")
        {
            return ToolResult.Error("tool_not_available", $"The MCP server '{ServerName}' is no longer available.");
        }
        catch (OtomoException ex) when (ex.ErrorCode == "mcp_auth_required")
        {
            return ToolResult.Error(ex.ErrorCode, ex.Message);
        }
        if (connection.Server.ToolCache.All(t => t.Name != ToolName))
        {
            return ToolResult.Error("tool_not_available", $"The MCP server '{ServerName}' no longer offers the tool '{ToolName}'.");
        }

        var arguments = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (invocation.Arguments.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in invocation.Arguments.EnumerateObject())
            {
                arguments[property.Name] = property.Value.Clone();
            }
        }
        var elicitation = services.GetService<IMcpElicitation>();

        for (var attempt = 0; ; attempt++)
        {
            McpClientLease lease;
            try
            {
                lease = await pool.AcquireAsync(connection, ct);
            }
            catch (OtomoException ex) when (ex.ErrorCode == "mcp_unavailable" && attempt == 0)
            {
                continue;
            }
            catch (OtomoException ex) when (ex.ErrorCode is "mcp_unavailable" or "mcp_auth_required" or "sandbox_required")
            {
                return ToolResult.Error(ex.ErrorCode, ex.Message);
            }
            await using (lease)
            {
                using var registration = elicitation is null ? null
                    : lease.HandleElicitation((request, token) => elicitation.ElicitAsync(invocation, ServerName, request, token));
                try
                {
                    var result = await lease.Client.CallToolAsync(new CallToolRequestParams { Name = ToolName, Arguments = arguments }, ct);
                    return await MapAsync(result, services, ct);
                }
                catch (Exception ex) when (McpClientPool.IsAuthFailure(ex))
                {
                    lease.Invalidate();
                    services.GetService<McpServerStatus>()?.NeedsReauth(ServerId);
                    return ToolResult.Error("mcp_auth_required", $"The MCP server '{ServerName}' needs you to sign in again.");
                }
                catch (McpProtocolException ex)
                {
                    return ToolResult.Error("mcp_error", $"The MCP server '{ServerName}' answered with an error: {ex.Message}");
                }
                catch (Exception ex) when (McpClientPool.IsConnectionFailure(ex) && !ct.IsCancellationRequested)
                {
                    lease.Invalidate();
                    if (attempt > 0)
                    {
                        var error = McpClientPool.Unavailable(connection, ex);
                        return ToolResult.Error(error.ErrorCode, error.Message);
                    }
                }
            }
        }
    }

    /// <summary>Spec 13 §5.2 results: text, images (stored as files), resources, structured content, <c>isError</c>.</summary>
    private async Task<ToolResult> MapAsync(CallToolResult result, IServiceProvider services, CancellationToken ct)
    {
        var content = new List<ToolContent>();
        var files = services.GetService<IFileService>();
        var images = 0;
        foreach (var block in result.Content)
        {
            switch (block)
            {
                case TextContentBlock text:
                    content.Add(ToolContent.FromText(text.Text));
                    break;
                case ImageContentBlock image when files is not null && ImageTypes.Contains(image.MimeType) && image.DecodedData.Length <= MaxImageBytes:
                    {
                        var extension = image.MimeType.Split('/')[1].Replace("jpeg", "jpg", StringComparison.Ordinal);
                        using var stream = new MemoryStream(image.DecodedData.ToArray());
                        var file = await files.CreateAsync(stream, $"{McpToolMapping.Sanitize(ToolName)}-{++images}.{extension}", image.MimeType, FileOrigin.ToolOutput, ct);
                        content.Add(ToolContent.FromImage(new FileRef(file.Id, file.FileName, file.MimeType, file.SizeBytes)));
                        break;
                    }
                case ImageContentBlock image:
                    content.Add(ToolContent.FromText($"[An image ({image.MimeType}) was left out.]"));
                    break;
                case EmbeddedResourceBlock { Resource: TextResourceContents resource }:
                    {
                        var text = resource.Text.Length > MaxResourceChars ? resource.Text[..MaxResourceChars] + "\n[…truncated]" : resource.Text;
                        content.Add(ToolContent.FromText($"Resource {resource.Uri}:\n{text}"));
                        break;
                    }
                case EmbeddedResourceBlock { Resource: { } resource }:
                    content.Add(ToolContent.FromText($"[Binary resource {resource.Uri} ({resource.MimeType ?? "unknown type"}) was left out.]"));
                    break;
                case ResourceLinkBlock link:
                    content.Add(ToolContent.FromText($"Resource link: {link.Uri}{(string.IsNullOrEmpty(link.Name) ? "" : $" ({link.Name})")}"));
                    break;
                default:
                    content.Add(ToolContent.FromText($"[{block.Type} content was left out.]"));
                    break;
            }
        }
        if (result.StructuredContent is { } structured)
        {
            content.Add(ToolContent.FromJson(JsonSerializer.SerializeToElement(structured, McpJsonUtilities.DefaultOptions)));
        }
        if (result.IsError == true)
        {
            if (content.Count == 0)
            {
                content.Add(ToolContent.FromText("The tool reported an error."));
            }
            return new ToolResult(ToolResultStatus.Error, content) { ErrorCode = "mcp_tool_error" };
        }
        return new ToolResult(ToolResultStatus.Ok, content.Count == 0 ? [ToolContent.FromText("(no output)")] : content);
    }
}

/// <summary>
/// Turns a server's elicitation during a tool call into a question for the user (spec 13 §6.4, MC-08); implemented by the
/// server. Without it, elicitations are declined.
/// </summary>
public interface IMcpElicitation
{
    ValueTask<ElicitResult> ElicitAsync(ToolInvocation invocation, string serverName, ElicitRequestParams request, CancellationToken ct);
}
