using System.Text.Json;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Runtime.Tools;
using Otomo.Runtime.Tools.Mcp;
using Shouldly;

namespace Otomo.Runtime.Tests;

/// <summary>MC-04: name, description, risk and replay mapping of MCP tools (spec 13 §5.2).</summary>
public sealed class McpToolMappingTests
{
    [Theory]
    [InlineData("github", "create_issue", "mcp__github__create_issue")]
    [InlineData("my server", "list.items", "mcp__my_server__list_items")]
    [InlineData("fs", "read-file", "mcp__fs__read-file")]
    [InlineData("ünï", "tööl", "mcp___n___t__l")]
    public void Names_are_prefixed_and_sanitized(string server, string tool, string expected)
    {
        var name = McpToolMapping.ToolName(server, tool);
        name.ShouldBe(expected);
        name.ShouldMatch("^[a-zA-Z0-9_-]{1,64}$");
    }

    [Fact]
    public void Long_names_are_cut_to_64_characters_with_a_hash()
    {
        var tool = new string('x', 80);
        var a = McpToolMapping.ToolName("server", tool);
        var b = McpToolMapping.ToolName("server", tool + "y");
        a.Length.ShouldBe(64);
        b.Length.ShouldBe(64);
        a.ShouldStartWith("mcp__server__xxxx");
        a.ShouldMatch("^[a-zA-Z0-9_-]{57}_[0-9a-f]{6}$");
        a.ShouldNotBe(b);
        McpToolMapping.ToolName("server", tool).ShouldBe(a); // stable

        // Exactly 64 stays as is.
        var exact = new string('t', 64 - "mcp__s__".Length);
        McpToolMapping.ToolName("s", exact).ShouldBe("mcp__s__" + exact);
        McpToolMapping.ToolName("s", exact + "t").Length.ShouldBe(64);
    }

    [Theory]
    [InlineData(null, ToolRisk.Write, ToolReplay.Interrupted)]
    [InlineData("{}", ToolRisk.Write, ToolReplay.Interrupted)]
    [InlineData("""{ "readOnlyHint": true }""", ToolRisk.ReadOnly, ToolReplay.Safe)]
    [InlineData("""{ "readOnlyHint": true, "openWorldHint": true }""", ToolRisk.ReadOnly, ToolReplay.Safe)]
    [InlineData("""{ "destructiveHint": true }""", ToolRisk.Destructive, ToolReplay.Interrupted)]
    [InlineData("""{ "destructiveHint": true, "idempotentHint": true }""", ToolRisk.Destructive, ToolReplay.Interrupted)]
    [InlineData("""{ "destructiveHint": true, "readOnlyHint": true }""", ToolRisk.Destructive, ToolReplay.Interrupted)]
    [InlineData("""{ "idempotentHint": true }""", ToolRisk.Write, ToolReplay.Safe)]
    [InlineData("""{ "openWorldHint": true }""", ToolRisk.External, ToolReplay.Interrupted)]
    [InlineData("""{ "openWorldHint": true, "idempotentHint": true }""", ToolRisk.External, ToolReplay.Safe)]
    [InlineData("""{ "readOnlyHint": false, "destructiveHint": false }""", ToolRisk.Write, ToolReplay.Interrupted)]
    [InlineData("""{ "readOnlyHint": "yes" }""", ToolRisk.Write, ToolReplay.Interrupted)]
    public void Annotations_pick_risk_and_replay(string? annotations, ToolRisk risk, ToolReplay replay)
    {
        JsonElement? json = annotations is null ? null : JsonElement.Parse(annotations);
        McpToolMapping.Classify(json).ShouldBe((risk, replay));
    }

    [Fact]
    public void Agent_tools_carry_the_mapping_and_the_server_default_approval()
    {
        var server = new McpServer { Id = Guid.CreateVersion7(), Name = "files", Transport = McpTransport.Stdio, DefaultApproval = ToolApprovalOverride.AlwaysAsk };
        var info = new McpToolInfo("read", "Reads a file.", JsonElement.Parse("""{ "type": "object", "properties": { "path": { "type": "string" } } }"""),
            JsonElement.Parse("""{ "readOnlyHint": true }"""));
        var tool = new McpAgentTool(server, info);

        var d = tool.Descriptor;
        (d.Name, d.Description, d.Source, d.Risk, d.Replay, d.Needs, d.DefaultApproval)
            .ShouldBe(("mcp__files__read", "[files] Reads a file.", ToolSource.Mcp, ToolRisk.ReadOnly, ToolReplay.Safe, ToolNeeds.Sandbox, ToolApprovalOverride.AlwaysAsk));
        d.CanRunInParallel.ShouldBeTrue();
        McpToolMapping.Description("files", null).ShouldBe("[files]");
        McpToolMapping.IsObjectSchema(info.InputSchema).ShouldBeTrue();
        McpToolMapping.IsObjectSchema(JsonElement.Parse("""{ "type": "string" }""")).ShouldBeFalse();
        McpToolMapping.IsObjectSchema(JsonElement.Parse("[]")).ShouldBeFalse();
    }
}
