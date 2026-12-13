using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Sandbox.Fake;
using Otomo.Server.Sandboxes;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>Server tests with the in-memory sandbox provider (<c>Otomo:Testing:EnableFakeSandbox</c>, spec 09 §9.1).</summary>
internal static class SandboxTestApp
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static Dictionary<string, string?> Settings(Dictionary<string, string?>? extra = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Otomo:Sandbox:Provider"] = "Docker",
            [SandboxServiceCollectionExtensions.FakeSandboxKey] = "true",
        };
        foreach (var (key, value) in extra ?? [])
        {
            settings[key] = value;
        }
        return settings;
    }

    public static OtomoAppFactory Create(Dictionary<string, string?>? extra = null) => new(Settings(extra));

    public static OtomoAppFactory Create(ScriptedModels models, Dictionary<string, string?>? extra = null) => RuntimeTestApp.Create(models, settings: Settings(extra));

    public static FakeSandboxProvider Provider(this OtomoAppFactory app) => app.Services.GetRequiredService<FakeSandboxProvider>();

    public static SandboxManager Manager(this OtomoAppFactory app) => app.Services.GetRequiredService<SandboxManager>();

    public static AgentConfig SandboxConfig(Guid? templateId = null) =>
        new()
        {
            Sandbox = new SandboxSettings { Enabled = true, TemplateId = templateId },
            Tools = new ToolSettings { EnabledBuiltins = [.. BuiltinToolNames.DefaultSet, .. BuiltinToolNames.SandboxSet] },
        };

    /// <summary>Adds the model connection and creates an agent with a sandbox (signing in unless <paramref name="client"/> is given).</summary>
    public static async Task<(HttpClient Client, Guid AgentId, Guid SandboxId)> SetUpAsync(OtomoAppFactory app, Guid? templateId = null, string name = "Builder",
        HttpClient? client = null)
    {
        client ??= await app.AuthenticatedClientAsync();
        await RuntimeTestApp.AddConnectionAsync(app);
        var agentId = await RuntimeTestApp.CreateAgentAsync(client, SandboxConfig(templateId), name);
        await using var db = app.CreateDbContext();
        var agent = await db.Agents.FindAsync([agentId], Ct);
        agent!.SandboxId.ShouldNotBeNull();
        return (client, agentId, agent.SandboxId.Value);
    }

    public static async Task<SandboxTemplateDto> CreateTemplateAsync(HttpClient client, object request)
    {
        var response = await client.PostAsJsonAsync("/api/sandbox-templates", request, OtomoJson.Options, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<SandboxTemplateDto>(OtomoJson.Options, Ct))!;
    }
}
