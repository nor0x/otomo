using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Sandbox.Contracts;
using Otomo.Sandbox.Docker;
using Shouldly;

namespace Otomo.Sandbox.Tests;

using Sandbox = Otomo.Core.Entities.Sandbox;

/// <summary>A provider on a test network with a temporary token folder; disposing deletes every sandbox it created.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class DockerProviderFixture : IAsyncDisposable
{
    private readonly List<Sandbox> _sandboxes = [];

    private DockerProviderFixture(SandboxOptions options)
    {
        Options = options;
        Tokens = new SandboxTokenStore(Microsoft.Extensions.Options.Options.Create(options));
        Provider = new DockerSandboxProvider(Microsoft.Extensions.Options.Options.Create(options), Tokens, TimeProvider.System, NullLogger<DockerSandboxProvider>.Instance);
    }

    public SandboxOptions Options { get; }
    public SandboxTokenStore Tokens { get; }
    public DockerSandboxProvider Provider { get; }

    public static async Task<DockerProviderFixture> CreateAsync(string connectVia = "HostPort", string? serverContainer = null, int healthTimeoutSeconds = 60)
    {
        await DockerTestEngine.RequireBaseImageAsync();
        var suffix = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
        return new DockerProviderFixture(new SandboxOptions
        {
            DataDirectory = Path.Combine(Path.GetTempPath(), "otomo-sbx-tokens-" + suffix),
            SharedNetwork = "otomo-test-" + suffix,
            ConnectVia = connectVia,
            ServerContainer = serverContainer,
            HealthTimeoutSeconds = healthTimeoutSeconds,
        });
    }

    public Sandbox NewSandbox(SandboxResources? resources = null)
    {
        var id = Guid.CreateVersion7();
        var sandbox = new Sandbox
        {
            Id = id,
            WorkspaceId = Guid.CreateVersion7(),
            AgentId = Guid.CreateVersion7(),
            TemplateId = Guid.CreateVersion7(),
            VolumeName = SandboxNames.Volume(id),
            Resources = resources ?? new SandboxResources { CpuLimit = 1, MemoryMb = 512, PidsLimit = 256 },
        };
        _sandboxes.Add(sandbox);
        return sandbox;
    }

    public static SandboxTemplate Template(string? fragment = null, string revision = "rev-test-0001") => new()
    {
        Name = "test",
        BaseImage = DockerTestEngine.BaseImage,
        DockerfileFragment = fragment,
        EnvVars = new Dictionary<string, string> { ["TEMPLATE_VAR"] = "from-template" },
        Revision = revision,
    };

    public static SandboxLaunch Launch(IReadOnlyDictionary<string, string>? env = null) =>
        new("test-agent", env ?? new Dictionary<string, string> { ["OTOMO_AGENT_SLUG"] = "test-agent" });

    public async Task<ISandboxSession> StartAsync(Sandbox sandbox, SandboxTemplate? template = null, SandboxLaunch? launch = null, CancellationToken ct = default)
    {
        var runtime = await Provider.EnsureRunningAsync(sandbox, template ?? Template(), launch ?? Launch(), null, ct);
        return Provider.OpenSession(sandbox, runtime);
    }

    public static Task<string> InspectAsync(string container, string format, CancellationToken ct) =>
        DockerTestEngine.RunAsync(["inspect", "--format", format, container], ct);

    public async ValueTask DisposeAsync()
    {
        foreach (var sandbox in _sandboxes)
        {
            try
            {
                await Provider.DeleteAsync(sandbox, CancellationToken.None);
            }
            catch (OtomoException)
            {
                // Engine gone; nothing to clean.
            }
        }
        await DockerTestEngine.TryRunAsync(["network", "rm", Options.SharedNetwork], TimeSpan.FromSeconds(30), CancellationToken.None);
        Provider.Dispose();
        if (Directory.Exists(Options.DataDirectory))
        {
            Directory.Delete(Options.DataDirectory, recursive: true);
        }
    }
}

/// <summary>SB-07: <see cref="DockerSandboxProvider"/> against the real engine (spec 09 §6.1–6.4, §8, §10).</summary>
[Trait("Category", "Docker")]
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class DockerSandboxProviderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<string> ExecAsync(ISandboxSession session, string command)
    {
        var result = await session.ExecAsync(new ExecRequest { Command = command, TimeoutSeconds = 60 }, Ct);
        result.ExitCode.ShouldBe(0, result.Stderr);
        return result.Stdout.Trim();
    }

    [Fact]
    public async Task Engine_is_detected()
    {
        await using var f = await DockerProviderFixture.CreateAsync();
        var status = await f.Provider.GetEngineStatusAsync(Ct);
        status.Status.ShouldBe(EngineStatus.Available, status.Error);
        status.Version.ShouldNotBeNullOrEmpty();
        status.Endpoint.ShouldNotBeNullOrEmpty();
    }

    [Fact]
    public async Task Unreachable_engine_is_unavailable_and_rechecked_after_a_minute()
    {
        var options = new SandboxOptions { DockerEndpoint = "unix:///tmp/otomo-no-such-docker.sock", DataDirectory = Path.GetTempPath() };
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var attempts = 0;
        using var provider = new DockerSandboxProvider(Options.Create(options), new SandboxTokenStore(Options.Create(options)), time, NullLogger<DockerSandboxProvider>.Instance,
            configured => { attempts++; return DockerSandboxProvider.EndpointCandidates(configured); });

        var status = await provider.GetEngineStatusAsync(Ct);
        status.Status.ShouldBe(EngineStatus.Unavailable);
        status.Error.ShouldNotBeNull().ShouldContain("otomo-no-such-docker.sock");
        await provider.GetEngineStatusAsync(Ct);
        attempts.ShouldBe(1);
        time.Advance(TimeSpan.FromSeconds(61));
        await provider.GetEngineStatusAsync(Ct);
        attempts.ShouldBe(2);
        (await Should.ThrowAsync<OtomoException>(() => provider.ListManagedAsync(Ct))).ErrorCode.ShouldBe("sandbox_engine_unavailable");

        var disabled = new DockerSandboxProvider(Options.Create(new SandboxOptions { Provider = "None" }), new SandboxTokenStore(Options.Create(options)), time, NullLogger<DockerSandboxProvider>.Instance);
        (await disabled.GetEngineStatusAsync(Ct)).Status.ShouldBe(EngineStatus.Disabled);
    }

    [Fact]
    public async Task Provision_exec_stop_start_and_files_persist()
    {
        await using var f = await DockerProviderFixture.CreateAsync();
        var sandbox = f.NewSandbox();
        var session = await f.StartAsync(sandbox, ct: Ct);

        (await ExecAsync(session, "whoami")).ShouldBe("agent");
        (await ExecAsync(session, "hostname")).ShouldBe("test-agent");
        (await ExecAsync(session, "echo $TEMPLATE_VAR $OTOMO_AGENT_SLUG $OTOMO_SANDBOX_ID")).ShouldBe($"from-template test-agent {sandbox.Id}");
        using (var content = new MemoryStream("kept\n"u8.ToArray()))
        {
            await session.WriteFileAsync("notes/keep.txt", content, null, Ct);
        }
        await ExecAsync(session, "echo dot > ~/.profile-marker");

        // Idempotent: a second call finds the running container.
        var again = await f.Provider.EnsureRunningAsync(sandbox, DockerProviderFixture.Template(), DockerProviderFixture.Launch(), null, Ct);
        var name = SandboxNames.Container(sandbox.Id);
        again.ContainerId.ShouldBe(await DockerProviderFixture.InspectAsync(name, "{{.Id}}", Ct));

        await f.Provider.StopAsync(sandbox, Ct);
        (await DockerProviderFixture.InspectAsync(name, "{{.State.Running}}", Ct)).ShouldBe("false");
        (await f.Provider.ListManagedAsync(Ct)).Single(c => c.SandboxId == sandbox.Id).State.ShouldBe("exited");

        session = await f.StartAsync(sandbox, ct: Ct);
        Encoding.UTF8.GetString((await session.ReadFileAsync("notes/keep.txt", 0, null, Ct)).Data).ShouldBe("kept\n");

        // Removing the container keeps the volume.
        await f.Provider.RemoveContainerAsync(sandbox, Ct);
        session = await f.StartAsync(sandbox, ct: Ct);
        (await ExecAsync(session, "cat ~/workspace/notes/keep.txt ~/.profile-marker")).ShouldBe("kept\ndot");

        await f.Provider.DeleteAsync(sandbox, Ct);
        (await DockerTestEngine.TryRunAsync(["volume", "inspect", sandbox.VolumeName], TimeSpan.FromSeconds(30), Ct)).ExitCode.ShouldNotBe(0);
        f.Tokens.Get(sandbox.Id).ShouldBeNull();
    }

    [Fact]
    public async Task Container_has_the_security_settings_and_limits()
    {
        await using var f = await DockerProviderFixture.CreateAsync();
        var sandbox = f.NewSandbox(new SandboxResources { CpuLimit = 1.5, MemoryMb = 768, PidsLimit = 300 });
        var session = await f.StartAsync(sandbox, ct: Ct);
        var name = SandboxNames.Container(sandbox.Id);

        (await DockerProviderFixture.InspectAsync(name, "{{.HostConfig.Privileged}} {{json .HostConfig.CapDrop}} {{.HostConfig.NanoCpus}} {{.HostConfig.Memory}} {{.HostConfig.PidsLimit}} {{.HostConfig.ShmSize}}", Ct))
            .ShouldBe($"false [\"ALL\"] 1500000000 {768L * 1024 * 1024} 300 {1L << 30}");
        (await DockerProviderFixture.InspectAsync(name, "{{json .HostConfig.CapAdd}}", Ct)).ShouldBe("""["CHOWN","DAC_OVERRIDE","FOWNER","SETUID","SETGID","KILL","NET_BIND_SERVICE","AUDIT_WRITE"]""");
        (await DockerProviderFixture.InspectAsync(name, "{{range .Mounts}}{{.Type}}:{{.Name}}:{{.Destination}} {{end}}", Ct)).Trim().ShouldBe($"volume:{sandbox.VolumeName}:/home/agent");
        (await DockerProviderFixture.InspectAsync(name, "{{(index (index .NetworkSettings.Ports \"7000/tcp\") 0).HostIp}}", Ct)).ShouldBe("127.0.0.1");
        (await DockerProviderFixture.InspectAsync(name, "{{index .Config.Labels \"io.otomo.managed\"}} {{index .Config.Labels \"io.otomo.sandbox-id\"}} {{index .Config.Labels \"io.otomo.template-revision\"}}", Ct))
            .ShouldBe($"true {sandbox.Id} rev-test-0001");

        // Inside: no Docker socket, the reduced capability set, the token readable only by agent and not in the environment.
        (await ExecAsync(session, "ls /var/run/docker.sock /run/docker.sock 2>/dev/null; echo none")).ShouldBe("none");
        var caps = await ExecAsync(session, "capsh --print | grep -i '^Bounding set'");
        caps.ShouldContain("cap_chown");
        caps.ShouldContain("cap_setuid");
        caps.ShouldNotContain("cap_sys_admin");
        caps.ShouldNotContain("cap_net_raw");
        caps.ShouldNotContain("cap_sys_ptrace");
        caps.ShouldNotContain("cap_mknod");
        (await ExecAsync(session, "stat -c '%a %U' /run/otomo/token")).ShouldBe("400 agent");
        var token = f.Tokens.Get(sandbox.Id).ShouldNotBeNull();
        (await ExecAsync(session, "env")).ShouldNotContain(token);
        (await DockerProviderFixture.InspectAsync(name, "{{json .Config.Env}}", Ct)).ShouldNotContain(token);
        File.GetUnixFileMode(f.Tokens.PathFor(sandbox.Id)).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    /// <summary>SS-07: session secrets of external CLI agents live on a tmpfs, not on the volume, and are gone after a stop (spec 30 §6.4).</summary>
    [Fact]
    public async Task Session_secrets_live_on_a_tmpfs_that_is_not_on_the_volume()
    {
        await using var f = await DockerProviderFixture.CreateAsync();
        var sandbox = f.NewSandbox();
        var session = await f.StartAsync(sandbox, ct: Ct);
        var root = SandboxdApi.SessionSecretsPath;
        var file = $"{root}/{Guid.CreateVersion7()}/GITHUB_TOKEN";
        const string Value = "tmpfs-sample-value-not-on-the-volume";

        (await ExecAsync(session, $"stat -f -c %T {root}")).ShouldBe("tmpfs");
        (await ExecAsync(session, $"stat -c '%a %U' {root}")).ShouldBe("700 agent");
        (await DockerProviderFixture.InspectAsync(SandboxNames.Container(sandbox.Id), "{{json .HostConfig.Tmpfs}}", Ct)).ShouldContain(root);
        using (var content = new MemoryStream(Encoding.UTF8.GetBytes(Value)))
        {
            await session.WriteFileAsync(file, content, "0600", Ct);
        }
        (await ExecAsync(session, $"stat -c '%a %U' {file}")).ShouldBe("600 agent");
        (await ExecAsync(session, $"grep -rl '{Value}' /home/agent 2>/dev/null; echo none")).ShouldBe("none");

        await f.Provider.StopAsync(sandbox, Ct);
        session = await f.StartAsync(sandbox, ct: Ct);
        (await ExecAsync(session, $"ls -A {root} | wc -l")).ShouldBe("0");
    }

    [Fact]
    public async Task Sandboxes_on_the_shared_network_cannot_reach_each_other()
    {
        await using var f = await DockerProviderFixture.CreateAsync();
        var a = f.NewSandbox();
        var b = f.NewSandbox();
        var sessionA = await f.StartAsync(a, ct: Ct);
        await f.StartAsync(b, ct: Ct);
        var ipB = await DockerProviderFixture.InspectAsync(SandboxNames.Container(b.Id), "{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}", Ct);
        ipB.ShouldNotBeNullOrEmpty();
        var probe = await sessionA.ExecAsync(new ExecRequest { Command = $"curl -s -m 3 -o /dev/null -w '%{{http_code}}' http://{ipB}:7000/v1/health", TimeoutSeconds = 30 }, Ct);
        probe.ExitCode.ShouldNotBe(0, "sandbox A reached sandbox B's sandboxd: " + probe.Stdout);
        (await DockerTestEngine.RunAsync(["network", "inspect", "--format", "{{index .Options \"com.docker.network.bridge.enable_icc\"}}", f.Options.SharedNetwork], Ct)).ShouldBe("false");
    }

    [Fact]
    public async Task Container_network_mode_connects_the_server_container_and_publishes_no_port()
    {
        // A stand-in for the server's container: it is connected to the sandbox's own network and reaches sandboxd by name.
        // The test process itself is not on that network, so its health wait times out (quickly, by configuration).
        await DockerTestEngine.RequireBaseImageAsync();
        var server = await DockerTestEngine.RunAsync(["run", "-d", "--rm", "--label", "io.otomo.test=true", "--entrypoint", "sleep", DockerTestEngine.BaseImage, "600"], Ct);
        try
        {
            await using var f = await DockerProviderFixture.CreateAsync("ContainerNetwork", server, healthTimeoutSeconds: 2);
            var sandbox = f.NewSandbox();
            var failed = await Should.ThrowAsync<SandboxProvisioningException>(() =>
                f.Provider.EnsureRunningAsync(sandbox, DockerProviderFixture.Template(), DockerProviderFixture.Launch(), null, Ct));
            failed.ErrorCode.ShouldBe(SandboxProvisioningException.HealthTimeout);

            var name = SandboxNames.Container(sandbox.Id);
            var network = SandboxNames.Network(sandbox.Id);
            (await DockerProviderFixture.InspectAsync(name, "{{json .HostConfig.PortBindings}}", Ct)).ShouldBeOneOf("{}", "null");
            (await DockerProviderFixture.InspectAsync(name, "{{range $k, $v := .NetworkSettings.Networks}}{{$k}}{{end}}", Ct)).ShouldBe(network);
            (await DockerProviderFixture.InspectAsync(server, "{{range $k, $v := .NetworkSettings.Networks}}{{$k}} {{end}}", Ct)).ShouldContain(network);
            var token = f.Tokens.Get(sandbox.Id).ShouldNotBeNull();
            string status = "";
            for (var i = 0; i < 40 && status != "200"; i++)
            {
                status = (await DockerTestEngine.TryRunAsync(["exec", server, "curl", "-s", "-o", "/dev/null", "-w", "%{http_code}", "-H", "Authorization: Bearer " + token,
                    $"http://{name}:7000/v1/health"], TimeSpan.FromSeconds(30), Ct)).Stdout;
                if (status != "200")
                {
                    await Task.Delay(250, Ct);
                }
            }
            status.ShouldBe("200");

            await f.Provider.DeleteAsync(sandbox, Ct);
            await DockerTestEngine.TryRunAsync(["network", "disconnect", "-f", network, server], TimeSpan.FromSeconds(30), CancellationToken.None);
            await DockerTestEngine.TryRunAsync(["network", "rm", network], TimeSpan.FromSeconds(30), CancellationToken.None);
        }
        finally
        {
            await DockerTestEngine.TryRunAsync(["rm", "-f", server], TimeSpan.FromSeconds(30), CancellationToken.None);
        }
    }

    [Fact]
    public async Task Container_network_mode_connects_a_new_server_container_to_an_existing_sandbox()
    {
        // `docker compose down` and `up` (or an update) replace the server's container while the sandbox's container
        // keeps running: the new server container must join the sandbox's network again (found in the DP-02 rehearsal).
        await DockerTestEngine.RequireBaseImageAsync();
        string[] standIn = ["run", "-d", "--rm", "--label", "io.otomo.test=true", "--entrypoint", "sleep", DockerTestEngine.BaseImage, "600"];
        var first = await DockerTestEngine.RunAsync(standIn, Ct);
        var second = await DockerTestEngine.RunAsync(standIn, Ct);
        try
        {
            await using var f = await DockerProviderFixture.CreateAsync("ContainerNetwork", first, healthTimeoutSeconds: 2);
            var sandbox = f.NewSandbox();
            await Should.ThrowAsync<SandboxProvisioningException>(() =>
                f.Provider.EnsureRunningAsync(sandbox, DockerProviderFixture.Template(), DockerProviderFixture.Launch(), null, Ct));
            var network = SandboxNames.Network(sandbox.Id);
            await DockerTestEngine.RunAsync(["rm", "-f", first], Ct);

            f.Options.ServerContainer = second;
            var failed = await Should.ThrowAsync<SandboxProvisioningException>(() =>
                f.Provider.EnsureRunningAsync(sandbox, DockerProviderFixture.Template(), DockerProviderFixture.Launch(), null, Ct));
            failed.ErrorCode.ShouldBe(SandboxProvisioningException.HealthTimeout);
            (await DockerProviderFixture.InspectAsync(second, "{{range $k, $v := .NetworkSettings.Networks}}{{$k}} {{end}}", Ct)).ShouldContain(network);

            await f.Provider.DeleteAsync(sandbox, Ct);
            await DockerTestEngine.TryRunAsync(["network", "disconnect", "-f", network, second], TimeSpan.FromSeconds(30), CancellationToken.None);
            await DockerTestEngine.TryRunAsync(["network", "rm", network], TimeSpan.FromSeconds(30), CancellationToken.None);
        }
        finally
        {
            await DockerTestEngine.TryRunAsync(["rm", "-f", first, second], TimeSpan.FromSeconds(30), CancellationToken.None);
        }
    }

    /// <summary>SB-09 acceptance: a changed setup script is a new revision; rebuilding reruns setup, an unchanged one does not.</summary>
    [Fact]
    public async Task Changing_the_setup_script_changes_the_revision_and_reruns_setup_on_rebuild()
    {
        await using var f = await DockerProviderFixture.CreateAsync();
        var sandbox = f.NewSandbox();
        var log = new Progress<string>();

        SandboxTemplate Template(string setup)
        {
            var t = DockerProviderFixture.Template();
            t.SetupScript = setup;
            t.Revision = t.ComputeRevision();
            return t;
        }

        var first = Template("echo \"one $(whoami)\" >> ~/setup.log");
        var session = await f.StartAsync(sandbox, first, ct: Ct);
        (await SandboxSetup.EnsureSetupAsync(session, first, new Dictionary<Guid, string>(), log, Ct)).ShouldBeTrue();
        (await SandboxSetup.EnsureSetupAsync(session, first, new Dictionary<Guid, string>(), log, Ct)).ShouldBeFalse();
        (await ExecAsync(session, "cat ~/setup.log")).ShouldBe("one agent");

        // Same revision after a restart: setup does not rerun.
        await f.Provider.StopAsync(sandbox, Ct);
        session = await f.StartAsync(sandbox, first, ct: Ct);
        (await SandboxSetup.EnsureSetupAsync(session, first, new Dictionary<Guid, string>(), log, Ct)).ShouldBeFalse();

        var second = Template("echo two >> ~/setup.log");
        second.Revision.ShouldNotBe(first.Revision);
        var runtime = await f.Provider.EnsureRunningAsync(sandbox, second, DockerProviderFixture.Launch() with { Recreate = true }, null, Ct);
        runtime.TemplateRevision.ShouldBe(second.Revision);
        session = f.Provider.OpenSession(sandbox, runtime);
        (await SandboxSetup.EnsureSetupAsync(session, second, new Dictionary<Guid, string>(), log, Ct)).ShouldBeTrue();
        (await ExecAsync(session, "cat ~/setup.log")).ShouldBe("one agent\ntwo");
        (await ExecAsync(session, $"ls ~/.otomo/setup-{second.Revision}.done")).ShouldNotBeEmpty();
    }

    /// <summary>Two installs on one engine: reconciliation and pruning only see their own objects (spec 09 §9.1).</summary>
    [Fact]
    public async Task Another_install_does_not_see_this_installs_containers()
    {
        await using var mine = await DockerProviderFixture.CreateAsync();
        await using var theirs = await DockerProviderFixture.CreateAsync();
        var sandbox = mine.NewSandbox();
        await mine.StartAsync(sandbox, ct: Ct);

        mine.Tokens.InstanceId.ShouldNotBe(theirs.Tokens.InstanceId);
        (await mine.Provider.ListManagedAsync(Ct)).ShouldContain(c => c.SandboxId == sandbox.Id);
        (await theirs.Provider.ListManagedAsync(Ct)).ShouldNotContain(c => c.SandboxId == sandbox.Id);
        (await DockerProviderFixture.InspectAsync(SandboxNames.Container(sandbox.Id), $"{{{{index .Config.Labels \"{SandboxNames.InstanceLabel}\"}}}}", Ct))
            .ShouldBe(mine.Tokens.InstanceId);
    }
}
