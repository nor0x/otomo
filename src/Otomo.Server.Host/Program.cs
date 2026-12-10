using Otomo.Server;

var builder = OtomoServer.CreateBuilder(args);
var app = OtomoServer.Build(builder);
await app.RunAsync();

/// <summary>Entry point; public so integration tests can use <c>WebApplicationFactory&lt;Program&gt;</c>.</summary>
public partial class Program;
