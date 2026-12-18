using Otomo.TestKit;

// A standalone OpenAI-compatible mock server for Playwright (spec 04 MP-10): the e2e tests add a connection
// pointing at it, test it and list its models. Usage: Otomo.MockProvider [url] [mcpPort], default http://127.0.0.1:5291.
// With mcpPort, the HTTP MCP fixture (spec 13 MC-09) also listens at http://127.0.0.1:<mcpPort>/mcp.
var url = args.Length > 0 ? args[0] : "http://127.0.0.1:5291";
await using var server = await MockOpenAIServer.StartAsync(url, new MockOpenAIState(), CancellationToken.None);
Console.WriteLine($"Mock OpenAI-compatible provider listening at {server.BaseUrl}");
await using var mcp = args.Length > 1 && int.TryParse(args[1], out var mcpPort) ? await McpHttpFixture.StartAsync(mcpPort, CancellationToken.None) : null;
if (mcp is not null)
{
    Console.WriteLine($"MCP fixture listening at {mcp.Endpoint}");
}

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stop.Cancel();
};
AppDomain.CurrentDomain.ProcessExit += (_, _) => stop.Cancel();
try
{
    await Task.Delay(Timeout.Infinite, stop.Token);
}
catch (OperationCanceledException)
{
    // Stopped.
}
