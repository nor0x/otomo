using Microsoft.Extensions.Logging.Abstractions;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Runtime.Tools;
using Shouldly;

namespace Otomo.Runtime.Tests;

/// <summary>RT-04: the registry offers only the tools an agent's config and the environment allow.</summary>
public sealed class ToolRegistryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Environment(bool sandbox) : IRuntimeEnvironment
    {
        public bool SandboxAvailable => sandbox;
    }

    private static TestTool Builtin(string name, ToolNeeds needs = ToolNeeds.None) =>
        new(name, (_, _) => ValueTask.FromResult(ToolResult.Text(name)), needs: needs, source: ToolSource.Builtin);

    private static readonly IAgentTool[] Tools =
    [
        Builtin("ask_user"),
        Builtin("update_plan"),
        Builtin("web_fetch"),
        Builtin("shell", ToolNeeds.Sandbox),
        Builtin("read_file", ToolNeeds.Sandbox),
        Builtin("browser_open", ToolNeeds.Browser),
        Builtin("knowledge_search", ToolNeeds.Knowledge),
        TestTool.Returning("mcp_lookup", "x"),
    ];

    private static async Task<string[]> NamesAsync(AgentConfig config, bool sandboxAvailable, params IToolProvider[] extra)
    {
        var registry = new ToolRegistry([new TestToolProvider(Tools), .. extra], new Environment(sandboxAvailable), NullLogger<ToolRegistry>.Instance);
        return [.. (await registry.ResolveAsync(Guid.CreateVersion7(), config, Ct)).Names];
    }

    private static AgentConfig WithSandbox(bool enabled, BrowserMode browser = BrowserMode.Off) => new()
    {
        Sandbox = new SandboxSettings { Enabled = enabled },
        Browser = new BrowserSettings { Mode = browser },
        Tools = new ToolSettings { EnabledBuiltins = [.. BuiltinToolNames.DefaultSet, .. BuiltinToolNames.SandboxSet] },
    };

    [Fact]
    public async Task Sandbox_tools_are_absent_when_the_sandbox_provider_is_None()
    {
        var names = await NamesAsync(WithSandbox(enabled: true, BrowserMode.Headless), sandboxAvailable: false);
        names.ShouldBe(["ask_user", "update_plan", "web_fetch", "mcp_lookup"]);
    }

    [Fact]
    public async Task Sandbox_tools_need_the_agents_sandbox_and_an_available_provider()
    {
        (await NamesAsync(WithSandbox(enabled: false), sandboxAvailable: true)).ShouldNotContain("shell");
        (await NamesAsync(WithSandbox(enabled: true), sandboxAvailable: true)).ShouldContain("shell");
        (await NamesAsync(WithSandbox(enabled: true), sandboxAvailable: true)).ShouldNotContain("browser_open");
        (await NamesAsync(WithSandbox(enabled: true, BrowserMode.Headless), sandboxAvailable: true)).ShouldContain("browser_open");
    }

    [Fact]
    public async Task Configurable_builtins_follow_EnabledBuiltins_and_ask_user_is_always_offered()
    {
        var config = new AgentConfig { Tools = new ToolSettings { EnabledBuiltins = ["web_fetch"] } };
        (await NamesAsync(config, sandboxAvailable: false)).ShouldBe(["ask_user", "web_fetch", "mcp_lookup"]);
    }

    [Fact]
    public async Task Knowledge_tools_need_a_knowledge_base()
    {
        (await NamesAsync(new AgentConfig(), false)).ShouldNotContain("knowledge_search");
        var config = new AgentConfig { Knowledge = new KnowledgeSettings { KnowledgeBaseIds = [Guid.CreateVersion7()] } };
        (await NamesAsync(config, false)).ShouldContain("knowledge_search");
    }

    [Fact]
    public async Task A_duplicate_tool_name_keeps_the_first_tool()
    {
        var names = await NamesAsync(new AgentConfig(), false, new TestToolProvider(TestTool.Returning("mcp_lookup", "second")));
        names.Count(n => n == "mcp_lookup").ShouldBe(1);
    }

    [Fact]
    public async Task Declarations_carry_name_description_and_schema()
    {
        var registry = new ToolRegistry([new TestToolProvider(Tools)], new Environment(false), NullLogger<ToolRegistry>.Instance);
        var set = await registry.ResolveAsync(Guid.CreateVersion7(), new AgentConfig(), Ct);
        var declaration = set.ToDeclarations().OfType<Microsoft.Extensions.AI.AIFunctionDeclaration>().Single(d => d.Name == "mcp_lookup");
        declaration.Description.ShouldBe("Test tool mcp_lookup.");
        declaration.JsonSchema.GetProperty("type").GetString().ShouldBe("object");
        set.Find("shell").ShouldBeNull();
    }
}
