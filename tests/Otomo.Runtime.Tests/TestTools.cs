using System.Text.Json;
using Otomo.Core;
using Otomo.Runtime.Tools;

namespace Otomo.Runtime.Tests;

/// <summary>A tool made of a lambda, for tests.</summary>
internal sealed class TestTool(
    string name,
    Func<ToolInvocation, CancellationToken, ValueTask<ToolResult>> execute,
    ToolRisk risk = ToolRisk.Write,
    ToolReplay replay = ToolReplay.Safe,
    ToolNeeds needs = ToolNeeds.None,
    string? schema = null,
    ToolSource source = ToolSource.Workspace,
    Func<JsonElement, string?>? approvalKey = null) : IAgentTool
{
    public ToolDescriptor Descriptor { get; } = new(name, $"Test tool {name}.",
        JsonElement.Parse(schema ?? """{ "type": "object" }"""), source, risk, replay, needs, approvalKey);

    public ValueTask<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct) => execute(invocation, ct);

    public static TestTool Returning(string name, string text, ToolRisk risk = ToolRisk.Write) =>
        new(name, (_, _) => ValueTask.FromResult(ToolResult.Text(text)), risk);
}

internal sealed class TestToolProvider(params IAgentTool[] tools) : IToolProvider
{
    public ValueTask<IReadOnlyList<IAgentTool>> GetToolsAsync(ToolProviderContext ctx, CancellationToken ct) =>
        ValueTask.FromResult<IReadOnlyList<IAgentTool>>(tools);
}
