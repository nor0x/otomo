// otomo-sandboxd: the daemon inside each sandbox container (spec 09 §5.2). It runs as the sandbox user (`agent`) and
// gives the otomo server exec, processes, files, terminals, ports, the host bridge and the browser (spec 10) over HTTP +
// WebSocket. Every request on the API listener needs the per-sandbox bearer token.

using System.Diagnostics;
using System.Reflection;
using Otomo.Sandbox.Contracts;
using Otomo.Sandboxd;

SandboxdOptions options;
SandboxdToken token;
try
{
    options = SandboxdOptions.Parse(args);
    token = SandboxdToken.FromFile(options.TokenFile);
}
catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
{
    await Console.Error.WriteLineAsync("otomo-sandboxd: " + ex.Message);
    return 2;
}

Directory.CreateDirectory(options.Workspace);
Directory.CreateDirectory(options.ProcessDir);

var builder = WebApplication.CreateSlimBuilder([]);
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(o => o.SingleLine = true);
builder.Logging.SetMinimumLevel(LogLevel.Information);
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.WebHost.ConfigureKestrel(k =>
{
    k.Limits.MaxRequestBodySize = null;
    k.Listen(options.Listen);
    if (options.BridgeListen is { } bridge)
    {
        k.Listen(bridge);
    }
});
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.TypeInfoResolverChain.Insert(0, SandboxdJsonContext.Default));
builder.Services.AddSingleton(options);
builder.Services.AddSingleton(token);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<Launcher>();
builder.Services.AddSingleton<ExecRunner>();
builder.Services.AddSingleton<ProcessManager>();
builder.Services.AddSingleton<FileApi>();
builder.Services.AddSingleton<TerminalManager>();
builder.Services.AddSingleton<PortsReader>();
builder.Services.AddSingleton<PortProxy>();
builder.Services.AddSingleton<BridgeHost>();
builder.Services.AddSingleton<BrowserHost>();
builder.Services.AddSingleton<ScreenHost>();

var app = builder.Build();
var startedAt = Stopwatch.GetTimestamp();
var version = typeof(SandboxdOptions).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

app.UseWebSockets();

// The bridge listener (127.0.0.1:7001) is for processes in the sandbox: it forwards to the server, never to this API.
if (options.BridgeListen is { } bridgeEndPoint)
{
    app.UseWhen(c => c.Connection.LocalPort == bridgeEndPoint.Port,
        branch => branch.Run(c => c.RequestServices.GetRequiredService<BridgeHost>().ForwardAsync(c)));
}
app.UseMiddleware<TokenAuthMiddleware>();

var v1 = app.MapGroup("/v1");
v1.MapGet("/health", c => Http.WriteJsonAsync(c,
    new HealthInfo(version, (long)Stopwatch.GetElapsedTime(startedAt).TotalSeconds, options.Capabilities),
    SandboxdJsonContext.Default.HealthInfo));

v1.MapPost("/exec", async c =>
{
    var exec = c.Service<ExecRunner>();
    var request = await Http.ReadJsonAsync(c, SandboxdJsonContext.Default.ExecRequest);
    await Http.WriteJsonAsync(c, await exec.RunAsync(request, c.RequestAborted), SandboxdJsonContext.Default.ExecResult);
});

ProcessEndpoints.Map(v1);
FileEndpoints.Map(v1);
TerminalEndpoints.Map(v1);
v1.MapGet("/ports", c => Http.WriteJsonAsync(c, c.Service<PortsReader>().Read(), SandboxdJsonContext.Default.ListeningPortArray));
v1.Map("/proxy/{port:int}/{**path}", c => c.Service<PortProxy>().ForwardAsync(c, int.Parse(c.Route("port"), System.Globalization.CultureInfo.InvariantCulture), c.Request.RouteValues["path"] as string));
v1.MapGet("/bridge", c => c.Service<BridgeHost>().AcceptServerAsync(c));
v1.MapGet("/stdio", c => c.Service<ProcessManager>().RunStdioAsync(c));
BrowserEndpoints.Map(v1);
ScreenEndpoints.Map(v1);

app.Lifetime.ApplicationStopping.Register(() =>
{
    app.Services.GetRequiredService<ScreenHost>().Dispose();
    app.Services.GetRequiredService<BrowserHost>().Dispose();
    app.Services.GetRequiredService<ProcessManager>().Dispose();
});
await app.RunAsync();
return 0;
