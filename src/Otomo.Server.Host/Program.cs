using Otomo.Server;
using Otomo.Server.Backups;
using Otomo.Server.Hosting;

// `otomo-server restore …` restores a backup offline (spec 20 §6.4) and exits without starting the server.
if (args is ["restore", .. var restoreArgs])
{
    return await RestoreCommand.RunAsync(restoreArgs, Console.Out, Console.Error, CancellationToken.None);
}

// `otomo-server install-service …` writes a systemd unit for a bare-metal install (spec 22 §5.3, D54) and exits.
if (args is ["install-service", .. var serviceArgs])
{
    return await InstallServiceCommand.RunAsync(serviceArgs, Console.Out, Console.Error, CancellationToken.None);
}

var builder = OtomoServer.CreateBuilder(args);
var app = OtomoServer.Build(builder);
await app.RunAsync();
return 0;

/// <summary>Entry point; public so integration tests can use <c>WebApplicationFactory&lt;Program&gt;</c>.</summary>
public partial class Program;
