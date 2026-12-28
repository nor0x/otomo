using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Sandbox;
using Otomo.Server.Sandboxes;
using Shouldly;

namespace Otomo.Server.Tests;

using Sandbox = Otomo.Core.Entities.Sandbox;

/// <summary>SB-11: reconciliation and <see cref="SandboxReaper"/> with the fake provider and the fake clock.</summary>
public sealed class SandboxReaperTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SandboxReaper Reaper(OtomoAppFactory app) => app.Services.GetRequiredService<SandboxReaper>();

    /// <summary>The tests drive reconcile and sweep themselves; the hosted loop would run them too when the fake clock moves.</summary>
    private static OtomoAppFactory Create(Dictionary<string, string?>? extra = null)
    {
        var app = SandboxTestApp.Create(extra);
        app.ExtraServices = services => services.Remove(services.Single(d => d.ImplementationType == typeof(SandboxReaperService)));
        return app;
    }

    private static async Task<Sandbox> RowAsync(OtomoAppFactory app, Guid sandboxId)
    {
        await using var db = app.CreateDbContext();
        return await db.Sandboxes.AsNoTracking().FirstAsync(s => s.Id == sandboxId, Ct);
    }

    [Fact]
    public async Task Idle_sandboxes_are_suspended_after_the_agents_idle_minutes()
    {
        await using var app = Create();
        var (_, agentId, sandboxId) = await SandboxTestApp.SetUpAsync(app);
        await app.Manager().GetSessionAsync(agentId, Ct);

        app.Clock.Advance(TimeSpan.FromMinutes(29));
        await Reaper(app).SweepAsync(Ct);
        (await RowAsync(app, sandboxId)).Status.ShouldBe(SandboxStatus.Running);

        app.Clock.Advance(TimeSpan.FromMinutes(2));
        await Reaper(app).SweepAsync(Ct);
        (await RowAsync(app, sandboxId)).Status.ShouldBe(SandboxStatus.Suspended);
        app.Provider().RunningSandboxes.ShouldBeEmpty();
        app.Provider().HasContainer(sandboxId).ShouldBeTrue();

        // The next use starts it again.
        await app.Manager().GetSessionAsync(agentId, Ct);
        (await RowAsync(app, sandboxId)).Status.ShouldBe(SandboxStatus.Running);
    }

    [Fact]
    public async Task Attached_terminals_and_active_runs_keep_a_sandbox_running()
    {
        await using var app = Create();
        var (client, agentId, sandboxId) = await SandboxTestApp.SetUpAsync(app);
        await app.Manager().GetSessionAsync(agentId, Ct);

        using (app.Manager().Attach(sandboxId))
        {
            app.Clock.Advance(TimeSpan.FromHours(2));
            await Reaper(app).SweepAsync(Ct);
            (await RowAsync(app, sandboxId)).Status.ShouldBe(SandboxStatus.Running);
        }

        var thread = await RuntimeTestApp.CreateThreadAsync(client, agentId);
        await using (var db = app.CreateDbContext())
        {
            var agent = await db.Agents.FirstAsync(a => a.Id == agentId, Ct);
            db.Runs.Add(new Core.Entities.Run
            {
                AgentId = agentId,
                AgentVersionId = agent.CurrentVersionId,
                ThreadId = thread.Id,
                SubmissionId = Guid.CreateVersion7(),
                Status = RunStatus.Running,
                DurableTaskId = Guid.CreateVersion7(),
            });
            await db.SaveChangesAsync(Ct);
        }
        app.Clock.Advance(TimeSpan.FromHours(2));
        await Reaper(app).SweepAsync(Ct);
        (await RowAsync(app, sandboxId)).Status.ShouldBe(SandboxStatus.Running);

        await using (var db = app.CreateDbContext())
        {
            await db.Runs.ExecuteUpdateAsync(u => u.SetProperty(r => r.Status, RunStatus.Completed), Ct);
        }
        await Reaper(app).SweepAsync(Ct);
        (await RowAsync(app, sandboxId)).Status.ShouldBe(SandboxStatus.Suspended);
    }

    [Fact]
    public async Task Auto_rebuild_replaces_the_container_of_an_outdated_sandbox_when_it_goes_idle()
    {
        await using var app = Create(new() { ["Otomo:Sandbox:AutoRebuild"] = "true" });
        using var owner = await app.AuthenticatedClientAsync();
        var template = await SandboxTestApp.CreateTemplateAsync(owner, new { name = "Auto", setupScript = "echo one" });
        var (_, agentId, sandboxId) = await SandboxTestApp.SetUpAsync(app, template.Id, client: owner);
        await app.Manager().GetSessionAsync(agentId, Ct);

        await using (var db = app.CreateDbContext())
        {
            var row = await db.SandboxTemplates.FirstAsync(t => t.Id == template.Id, Ct);
            row.SetupScript = "echo two";
            row.Revision = row.ComputeRevision();
            await db.SaveChangesAsync(Ct);
        }
        app.Clock.Advance(TimeSpan.FromMinutes(31));
        await Reaper(app).SweepAsync(Ct);

        (await RowAsync(app, sandboxId)).Status.ShouldBe(SandboxStatus.Suspended);
        app.Provider().HasContainer(sandboxId).ShouldBeFalse();
        await app.Manager().GetSessionAsync(agentId, Ct);
        var revision = (await RowAsync(app, sandboxId)).TemplateRevision;
        revision.ShouldNotBe(template.Revision);
        app.Provider().Session(sandboxId).FileExists($"~/.otomo/setup-{revision}.done").ShouldBeTrue();
    }

    [Fact]
    public async Task Without_auto_rebuild_an_outdated_sandbox_keeps_its_container()
    {
        await using var app = Create();
        using var owner = await app.AuthenticatedClientAsync();
        var template = await SandboxTestApp.CreateTemplateAsync(owner, new { name = "Manual", setupScript = "echo one" });
        var (_, agentId, sandboxId) = await SandboxTestApp.SetUpAsync(app, template.Id, client: owner);
        await app.Manager().GetSessionAsync(agentId, Ct);
        await using (var db = app.CreateDbContext())
        {
            var row = await db.SandboxTemplates.FirstAsync(t => t.Id == template.Id, Ct);
            row.SetupScript = "echo two";
            row.Revision = row.ComputeRevision();
            await db.SaveChangesAsync(Ct);
        }

        app.Clock.Advance(TimeSpan.FromMinutes(31));
        await Reaper(app).SweepAsync(Ct);

        app.Provider().HasContainer(sandboxId).ShouldBeTrue();
        await app.Manager().GetSessionAsync(agentId, Ct);
        (await RowAsync(app, sandboxId)).TemplateRevision.ShouldBe(template.Revision);
    }

    [Fact]
    public async Task Reconciliation_follows_the_engine_and_removes_orphans()
    {
        await using var app = Create();
        using var owner = await app.AuthenticatedClientAsync();
        var (_, gone, goneId) = await SandboxTestApp.SetUpAsync(app, name: "Gone", client: owner);
        var (_, exited, exitedId) = await SandboxTestApp.SetUpAsync(app, name: "Exited", client: owner);
        var (_, adopted, adoptedId) = await SandboxTestApp.SetUpAsync(app, name: "Adopted", client: owner);
        var (_, _, neverId) = await SandboxTestApp.SetUpAsync(app, name: "Never", client: owner);
        foreach (var agent in new[] { gone, exited, adopted })
        {
            await app.Manager().GetSessionAsync(agent, Ct);
        }
        var orphan = Guid.CreateVersion7();
        app.Provider().AddOrphan(orphan, WellKnownIds.DefaultWorkspace);
        app.Provider().KillContainer(goneId, remove: true);
        app.Provider().KillContainer(exitedId);
        // A server restart: the container still runs but the manager has no session for it.
        await app.Manager().ForgetAsync(adoptedId);
        var startups = app.Provider().Session(adoptedId).ExecCalls.Count;

        await Reaper(app).ReconcileAsync(Ct);

        (await RowAsync(app, goneId)).Status.ShouldBe(SandboxStatus.Stopped);
        (await RowAsync(app, exitedId)).Status.ShouldBe(SandboxStatus.Suspended);
        (await RowAsync(app, adoptedId)).Status.ShouldBe(SandboxStatus.Running);
        (await RowAsync(app, neverId)).Status.ShouldBe(SandboxStatus.None);
        app.Manager().IsLive(adoptedId).ShouldBeTrue();
        app.Manager().IsLive(exitedId).ShouldBeFalse();
        // Adopting runs no startup script again; it only empties the session secrets folder (spec 30 §6.4).
        app.Provider().Session(adoptedId).ExecCalls.Skip(startups).ShouldAllBe(c => c.Command.Contains(Otomo.Sandbox.Contracts.SandboxdApi.SessionSecretsPath));
        app.Provider().HasContainer(orphan).ShouldBeFalse();
    }

    [Fact]
    public async Task Template_images_unused_for_seven_days_are_pruned()
    {
        await using var app = Create();
        using var owner = await app.AuthenticatedClientAsync();
        var template = await SandboxTestApp.CreateTemplateAsync(owner, new { name = "Images", dockerfileFragment = "RUN echo hi" });
        var (_, agentId, _) = await SandboxTestApp.SetUpAsync(app, template.Id, client: owner);
        await app.Manager().GetSessionAsync(agentId, Ct);
        var oldTag = SandboxNames.TemplateImage(template.Id, "0123456789abcdef");
        app.Provider().AddImage(new ObservedImage(oldTag, template.Id, "0123456789abcdef", app.Clock.GetUtcNow()));

        await Reaper(app).SweepAsync(Ct);
        app.Clock.Advance(TimeSpan.FromDays(6));
        await app.Manager().GetSessionAsync(agentId, Ct); // keeps the sandbox busy so it is not suspended
        await Reaper(app).SweepAsync(Ct);
        (await app.Provider().ListTemplateImagesAsync(Ct)).Select(i => i.ImageTag).ShouldBe([template.ImageTag, oldTag], ignoreOrder: true);

        app.Clock.Advance(TimeSpan.FromDays(1));
        await Reaper(app).SweepAsync(Ct);
        (await app.Provider().ListTemplateImagesAsync(Ct)).Select(i => i.ImageTag).ShouldBe([template.ImageTag]);
    }
}
