using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Sandbox.Contracts;
using Otomo.Sandbox.Docker;
using Otomo.Sandbox.Fake;
using Shouldly;

namespace Otomo.Sandbox.Tests;

/// <summary>SB-09: first-time setup per revision, repo cloning with a one-shot askpass helper, startup scripts.</summary>
public sealed class SandboxSetupTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Lines : IProgress<string>
    {
        public List<string> All { get; } = [];

        public void Report(string value) => All.Add(value);
    }

    private static SandboxTemplate Template(string? setup = "echo setting up", string? startup = null, params TemplateRepo[] repos)
    {
        var template = new SandboxTemplate { Name = "t", BaseImage = "otomo-sandbox-base:dev", SetupScript = setup, StartupScript = startup, Repos = repos };
        template.Revision = template.ComputeRevision();
        return template;
    }

    [Fact]
    public void Revision_covers_content_but_not_name_or_description()
    {
        var a = Template();
        var renamed = Template();
        renamed.Name = "other";
        renamed.Description = "changed";
        renamed.ComputeRevision().ShouldBe(a.Revision);

        Template("echo something else").Revision.ShouldNotBe(a.Revision);
        Template("echo setting up\r\n").Revision.ShouldBe(Template("echo setting up\n").Revision);

        var env1 = Template();
        env1.EnvVars = new() { ["A"] = "1", ["B"] = "2" };
        var env2 = Template();
        env2.EnvVars = new() { ["B"] = "2", ["A"] = "1" };
        env1.ComputeRevision().ShouldBe(env2.ComputeRevision());
        env1.ComputeRevision().ShouldNotBe(a.Revision);
        a.Revision.Length.ShouldBe(64);
    }

    [Fact]
    public async Task Setup_runs_once_per_revision_and_writes_the_marker()
    {
        var session = new FakeSandboxSession(Guid.CreateVersion7());
        var template = Template();
        var log = new Lines();

        (await SandboxSetup.EnsureSetupAsync(session, template, new Dictionary<Guid, string>(), log, Ct)).ShouldBeTrue();
        session.FileExists($"~/.otomo/setup-{template.Revision}.done").ShouldBeTrue();
        session.ExecCalls.Count(c => c.Command.Contains($"setup-{template.Revision}.sh", StringComparison.Ordinal)).ShouldBe(1);

        (await SandboxSetup.EnsureSetupAsync(session, template, new Dictionary<Guid, string>(), log, Ct)).ShouldBeFalse();
        session.ExecCalls.Count.ShouldBe(1);

        var changed = Template("echo new setup");
        (await SandboxSetup.EnsureSetupAsync(session, changed, new Dictionary<Guid, string>(), log, Ct)).ShouldBeTrue();
        session.ReadText($"~/.otomo/setup-{changed.Revision}.sh").ShouldBe("echo new setup");
    }

    [Fact]
    public async Task A_failing_setup_script_throws_setup_failed_and_writes_no_marker()
    {
        var session = new FakeSandboxSession(Guid.CreateVersion7());
        session.OnExec("setup-", "", exitCode: 3, stderr: "boom");
        var template = Template("exit 3");

        var ex = await Should.ThrowAsync<SandboxProvisioningException>(() =>
            SandboxSetup.EnsureSetupAsync(session, template, new Dictionary<Guid, string>(), new Lines(), Ct));
        ex.ErrorCode.ShouldBe(SandboxProvisioningException.SetupFailed);
        ex.Message.ShouldContain("exit code 3");
        ex.Message.ShouldContain("boom");
        session.FileExists($"~/.otomo/setup-{template.Revision}.done").ShouldBeFalse();
    }

    [Fact]
    public async Task Repos_are_cloned_with_a_one_shot_askpass_helper_and_the_token_never_reaches_the_log()
    {
        const string token = "ghp_supersecret_token_123";
        var secretId = Guid.CreateVersion7();
        var session = new FakeSandboxSession(Guid.CreateVersion7());
        session.OnExec("git clone", $"Cloning into 'app'... remote said {token}", exitCode: 0);
        var template = Template(null, null, new TemplateRepo("https://example.com/org/app.git", "main", "app", secretId),
            new TemplateRepo("https://example.com/org/public.git", null, "", null));
        var log = new Lines();

        await SandboxSetup.EnsureSetupAsync(session, template, new Dictionary<Guid, string> { [secretId] = token }, log, Ct);

        var clones = session.ExecCalls.Where(c => c.Command.Contains("git clone", StringComparison.Ordinal)).ToList();
        clones.Count.ShouldBe(2);
        clones[0].Command.ShouldContain("--branch 'main' -- 'https://example.com/org/app.git' 'app'");
        clones[0].Command.ShouldNotContain(token);
        clones[0].Env!["OTOMO_GIT_TOKEN"].ShouldBe(token);
        clones[0].Env!["GIT_ASKPASS"].ShouldStartWith(SandboxdApi.HomePath + "/.otomo/askpass-");
        clones[1].Command.ShouldContain("'public'");
        clones[1].Env!.ShouldNotContainKey("OTOMO_GIT_TOKEN");

        // The helper is gone afterwards and held no secret itself.
        (await session.ListAsync("~/.otomo", 1, null, Ct)).Entries.ShouldNotContain(e => e.Path.Contains("askpass-", StringComparison.Ordinal));
        log.All.ShouldNotBeEmpty();
        log.All.ShouldAllBe(l => !l.Contains(token));
    }

    [Fact]
    public async Task Startup_failures_are_logged_but_not_fatal()
    {
        var session = new FakeSandboxSession(Guid.CreateVersion7());
        session.OnExec("startup.sh", "", exitCode: 1);
        var log = new Lines();

        var result = await SandboxSetup.RunStartupAsync(session, Template(null, "exit 1"), log, Ct);

        result!.ExitCode.ShouldBe(1);
        log.All.ShouldContain(l => l.Contains("exit code 1", StringComparison.Ordinal));
        (await SandboxSetup.RunStartupAsync(session, Template(null, null), log, Ct)).ShouldBeNull();
    }
}
