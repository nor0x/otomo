using System.Net;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Protocol;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Runtime.Tools.Browser;
using Otomo.Sandbox.Fake;
using Otomo.Server.Mcp;
using Shouldly;
using static Otomo.Server.Tests.OtomoMcpServerTests;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>EH-11 (D79): the browser tools of spec 10 on otomo's MCP server, for external CLI agents, with the fake sandbox.</summary>
public sealed class McpBrowserToolTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AgentConfig Browser(ApprovalPolicy approval, BrowserMode mode = BrowserMode.Headless) =>
        BrowserEndpointTests.BrowserConfig(mode) with { Approval = approval };

    private static async Task<(HttpClient Client, Guid AgentId, FakeSandboxBrowser Browser)> SetUpAsync(OtomoAppFactory app, AgentConfig config, string name = "Surfer")
    {
        var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var agentId = await CreateAgentAsync(client, config, name, approvals: true);
        var session = (FakeSandboxSession)await app.Manager().GetSessionAsync(agentId, Ct);
        return (client, agentId, session.Browser);
    }

    private static Dictionary<string, object?> Args(params (string Key, object? Value)[] pairs) => pairs.ToDictionary(p => p.Key, p => p.Value);

    [Fact]
    public async Task Browser_tools_are_offered_only_to_agents_whose_browser_is_on()
    {
        await using var app = SandboxTestApp.Create(new ScriptedModels());
        var (client, surfer, _) = await SetUpAsync(app, Browser(new ApprovalPolicy { Mode = ApprovalMode.Never }));
        var plain = await CreateAgentAsync(client, SandboxTestApp.SandboxConfig(), "Plain");

        using (var http = BridgeClient(app, surfer))
        await using (var agent = await ConnectAsync(http))
        {
            var tools = await agent.ListToolsAsync(cancellationToken: Ct);
            tools.Select(t => t.Name).ShouldBe([.. OtomoMcpServer.ToolNames(agent: true), .. BrowserToolNames.All], ignoreOrder: true);
            tools.Single(t => t.Name == BrowserToolNames.Snapshot).ProtocolTool.Annotations!.ReadOnlyHint.ShouldBe(true);
            tools.Single(t => t.Name == BrowserToolNames.Click).ProtocolTool.Annotations!.ReadOnlyHint.ShouldBe(false);
        }

        using (var http = BridgeClient(app, plain))
        await using (var agent = await ConnectAsync(http))
        {
            (await agent.ListToolsAsync(cancellationToken: Ct)).Select(t => t.Name).ShouldBe(OtomoMcpServer.ToolNames(agent: true), ignoreOrder: true);
            var refused = await agent.CallToolAsync(BrowserToolNames.Snapshot, cancellationToken: Ct);
            (refused.IsError, Text(refused)).ShouldBe((true, "Error (tool_not_available): There is no tool 'browser_snapshot' for you."));
        }

        // Users never get them.
        await using (var user = await ConnectAsync(client))
        {
            (await user.ListToolsAsync(cancellationToken: Ct)).Select(t => t.Name).ShouldNotContain(BrowserToolNames.Navigate);
        }
    }

    [Fact]
    public async Task A_call_drives_the_sandbox_browser_in_the_agents_mode_and_screenshots_come_back_as_images()
    {
        await using var app = SandboxTestApp.Create(new ScriptedModels());
        var (_, agentId, browser) = await SetUpAsync(app, Browser(new ApprovalPolicy { Mode = ApprovalMode.Never }, BrowserMode.Headful));
        browser.AddPage("https://example.com/", "Example", "- heading \"Example Domain\" [level=1] [ref=e1]");
        using var http = BridgeClient(app, agentId);
        await using var agent = await ConnectAsync(http);

        var page = await agent.CallToolAsync(BrowserToolNames.Navigate, Args(("url", "https://example.com/")), cancellationToken: Ct);
        (page.IsError ?? false).ShouldBeFalse(Text(page));
        Text(page).ShouldContain("Page: Example — https://example.com/ (tab t1)");
        Text(page).ShouldContain("Example Domain");
        Text(page).ShouldContain("untrusted");
        (browser.Running, browser.Mode).ShouldBe((true, "headful"));
        browser.Calls.Select(c => c.Op).ShouldContain("navigate");

        var shot = await agent.CallToolAsync(BrowserToolNames.Screenshot, cancellationToken: Ct);
        (shot.IsError ?? false).ShouldBeFalse(Text(shot));
        Text(shot).ShouldStartWith("Screenshot of https://example.com/ saved as screenshot-");
        var image = shot.Content.OfType<ImageContentBlock>().Single();
        image.MimeType.ShouldBe("image/png");
        image.DecodedData.ToArray().ShouldBe(FakeSandboxBrowser.Png);
        await using (var db = app.CreateDbContext())
        {
            (await db.Files.CountAsync(f => f.Origin == FileOrigin.ToolOutput && f.MimeType == "image/png", Ct)).ShouldBe(1);
        }

        // The tool's schema is checked before anything runs; a page the service refuses is an error result.
        var invalid = await agent.CallToolAsync(BrowserToolNames.Navigate, Args(("url", 5)), cancellationToken: Ct);
        Text(invalid).ShouldStartWith("Error (invalid_arguments)");
        var script = await agent.CallToolAsync(BrowserToolNames.Navigate, Args(("url", "javascript:alert(1)")), cancellationToken: Ct);
        (script.IsError, Text(script)).ShouldBe((true, "Error (invalid_url): The URL is not valid. Use an absolute http(s) URL."));
    }

    [Fact]
    public async Task Approval_keys_block_lists_and_evaluates_always_ask_apply_like_native_calls()
    {
        await using var app = SandboxTestApp.Create(new ScriptedModels());
        var (_, agentId, browser) = await SetUpAsync(app, Browser(new ApprovalPolicy
        {
            Mode = ApprovalMode.Ask,
            Allow = ["browser_navigate(*.github.com)", "browser_evaluate"],
            Block = ["browser_*(*.evil.com)"],
        }));
        using var http = BridgeClient(app, agentId);
        await using var agent = await ConnectAsync(http);

        var allowed = await agent.CallToolAsync(BrowserToolNames.Navigate, Args(("url", "https://docs.github.com/en")), cancellationToken: Ct);
        (allowed.IsError ?? false).ShouldBeFalse(Text(allowed));
        var blocked = await agent.CallToolAsync(BrowserToolNames.Navigate, Args(("url", "https://login.evil.com/")), cancellationToken: Ct);
        Text(blocked).ShouldStartWith("Error (denied)");
        var tab = await agent.CallToolAsync(BrowserToolNames.Tabs, Args(("op", "new"), ("url", "https://www.evil.com/")), cancellationToken: Ct);
        Text(tab).ShouldStartWith("Error (denied)");
        // Not allowed by a rule: "ask", which needs one of the agent's runs.
        var other = await agent.CallToolAsync(BrowserToolNames.Navigate, Args(("url", "https://example.com/")), cancellationToken: Ct);
        Text(other).ShouldStartWith("Error (approval_required)");
        // browser_evaluate asks over allow rules (spec 10 §8).
        var evaluate = await agent.CallToolAsync(BrowserToolNames.Evaluate, Args(("expression", "document.title")), cancellationToken: Ct);
        Text(evaluate).ShouldStartWith("Error (approval_required)");

        browser.Calls.Count(c => c.Op == "navigate").ShouldBe(1);
        browser.Calls.ShouldNotContain(c => c.Op == "evaluate" || c.Op == "tabs");
    }

    [Fact]
    public async Task Calls_fail_with_browser_taken_over_while_the_user_drives()
    {
        await using var app = SandboxTestApp.Create(new ScriptedModels());
        var (client, agentId, browser) = await SetUpAsync(app, Browser(new ApprovalPolicy { Mode = ApprovalMode.Never }, BrowserMode.Headful));
        await using (var db = app.CreateDbContext())
        {
            var sandboxId = (await db.Agents.FindAsync([agentId], Ct))!.SandboxId!.Value;
            (await client.PostAsync($"/api/sandboxes/{sandboxId}/browser/takeover", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }
        using var http = BridgeClient(app, agentId);
        await using var agent = await ConnectAsync(http);

        var result = await agent.CallToolAsync(BrowserToolNames.Snapshot, cancellationToken: Ct);
        (result.IsError, Text(result)).ShouldBe((true, $"Error (browser_taken_over): {BrowserTool.TakenOverMessage}"));
        browser.Calls.ShouldNotContain(c => c.Op == "snapshot");
    }
}
