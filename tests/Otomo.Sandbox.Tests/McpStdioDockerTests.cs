using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Otomo.Mcp;
using Otomo.Sandbox.Contracts;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Sandbox.Tests;

/// <summary>MC-02: an MCP server runs inside a real sandbox (base image) over sandboxd <c>/v1/stdio</c> (spec 13 §5.1, §9.1).</summary>
[Trait("Category", "Docker")]
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class McpStdioDockerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_stdio_mcp_server_runs_in_the_sandbox_with_its_own_secret_env()
    {
        await using var fixture = await DockerProviderFixture.CreateAsync();
        var session = await fixture.StartAsync(fixture.NewSandbox(), ct: Ct);
        var script = await File.ReadAllBytesAsync(Path.Combine(RepoPaths.Root, "tests", "fixtures", "mcp", "stdio-server.mjs"), Ct);
        await session.WriteFileAsync("~/mcp/stdio-server.mjs", new MemoryStream(script), "0755", Ct);

        var spec = new StdioSpec("node", ["/home/agent/mcp/stdio-server.mjs"], new Dictionary<string, string> { ["FIXTURE_TOKEN"] = "s3cret-value" });
        var client = await McpClient.CreateAsync(new SandboxStdioClientTransport(session, spec, "fixture"), cancellationToken: Ct);
        await using (client)
        {
            client.ServerInfo!.Name.ShouldBe("otomo-stdio-fixture");
            var tools = await client.ListToolsAsync(cancellationToken: Ct);
            tools.Select(t => t.Name).ShouldBe(["echo", "env_length", "fail"]);
            tools[0].ProtocolTool.Annotations!.ReadOnlyHint.ShouldBe(true);

            var echo = await client.CallToolAsync("echo", new Dictionary<string, object?> { ["text"] = "hello from the host" }, cancellationToken: Ct);
            echo.Content.OfType<TextContentBlock>().Single().Text.ShouldBe("hello from the host");
            (echo.IsError ?? false).ShouldBeFalse();

            // The secret reaches this process only, not the sandbox's global environment.
            var length = await client.CallToolAsync("env_length", new Dictionary<string, object?> { ["name"] = "FIXTURE_TOKEN" }, cancellationToken: Ct);
            length.Content.OfType<TextContentBlock>().Single().Text.ShouldBe("12");
            var shell = await session.ExecAsync(new ExecRequest { Command = "printenv FIXTURE_TOKEN || echo unset" }, Ct);
            shell.Stdout.Trim().ShouldBe("unset");

            (await client.CallToolAsync("fail", cancellationToken: Ct)).IsError.ShouldBe(true);
        }

        // Closing the session kills the process.
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while ((await session.ListProcessesAsync(Ct)).Any(p => p.Name == "stdio" && p.Status == ProcessStatuses.Running))
        {
            DateTime.UtcNow.ShouldBeLessThan(deadline, "the stdio process should end when the client disconnects");
            await Task.Delay(200, Ct);
        }
    }
}
