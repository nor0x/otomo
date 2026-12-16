using System.Net;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Persistence;
using Otomo.Persistence.Startup;
using Otomo.Server.Auth;

namespace Otomo.Server.Hosting;

/// <summary>
/// Startup work that must finish before requests are served (spec 00 §4): migrate and seed,
/// create the embedded-mode owner, and warn about unsafe binds.
/// </summary>
internal sealed class StartupService(
    DatabaseInitializer database,
    IServiceScopeFactory scopes,
    SetupState setup,
    OperatorConsole console,
    IOptions<OtomoServerOptions> options,
    TimeProvider time,
    ILogger<StartupService> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var o = options.Value;
        logger.LogInformation("Starting otomo {Version} in {Mode} mode, data in {DataDir}", Endpoints.ServerInfo.Version, o.Mode, o.ResolveDataDir());
        await database.InitializeAsync(cancellationToken);

        if (o.Mode == OtomoHostMode.Embedded)
        {
            await EnsureEmbeddedOwnerAsync(cancellationToken);
            if (o.Proxy.Trusted)
            {
                logger.LogWarning("Otomo:Proxy:Trusted is ignored in embedded mode: the embedded token is accepted only from this computer");
            }
        }
        CheckBindSafety(o);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private async Task EnsureEmbeddedOwnerAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OtomoDbContext>();
        if (!await setup.NeedsSetupAsync(db, ct))
        {
            return;
        }
        var users = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
        var owner = new User { UserName = "owner", DisplayName = Environment.UserName, CreatedAt = time.GetUtcNow() };
        var result = await users.CreateAsync(owner);
        if (!result.Succeeded)
        {
            throw new InvalidOperationException("Could not create the embedded owner: " + string.Join("; ", result.Errors.Select(e => e.Description)));
        }
        db.WorkspaceMembers.Add(new WorkspaceMember { WorkspaceId = WellKnownIds.DefaultWorkspace, UserId = owner.Id, Role = WorkspaceRole.Owner });
        await db.SaveChangesAsync(ct);
        setup.MarkSetUp();
        logger.LogInformation("Created the owner for embedded mode");
    }

    private void CheckBindSafety(OtomoServerOptions o)
    {
        var urls = o.Urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var exposed = urls.Where(u => !IsLoopback(u)).ToList();
        if (exposed.Count == 0)
        {
            return;
        }
        if (exposed.Any(u => u.StartsWith("http://", StringComparison.OrdinalIgnoreCase)))
        {
            logger.LogWarning(
                "otomo listens on {Urls} over plain HTTP beyond this machine. Use HTTPS (a reverse proxy) or a private network such as Tailscale.",
                string.Join(", ", exposed));
        }
        if (o.Auth.SetupToken is null && o.Mode == OtomoHostMode.Server)
        {
            setup.GeneratedSetupToken = AuthTokens.Generate("ots_");
            // Printed on purpose: the person installing the server needs it to create the owner account. It goes to the
            // console only: log events drop token values (spec 18 §6) and are stored and exported in diagnostics.
            logger.LogWarning("A setup token was generated and printed to the console; setup requires it (X-Otomo-Setup-Token, or the setup page)");
            console.WriteLine($"otomo setup token: {setup.GeneratedSetupToken}");
        }
    }

    internal static bool IsLoopback(string url)
    {
        if (!Uri.TryCreate(url.Replace("*", "0.0.0.0", StringComparison.Ordinal).Replace("+", "0.0.0.0", StringComparison.Ordinal), UriKind.Absolute, out var uri))
        {
            return false;
        }
        return uri.IsLoopback || (IPAddress.TryParse(uri.Host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip));
    }
}
