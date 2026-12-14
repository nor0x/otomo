using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Agents;
using Otomo.Core.Entities;
using Otomo.Core.Entries;
using Otomo.Durable;
using Otomo.Runtime.Approvals;
using Otomo.Runtime.Tools;
using Otomo.Runtime.Tools.Browser;
using Otomo.Sandbox;
using Otomo.Sandbox.Contracts;
using Otomo.Sandbox.Fake;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Runtime.Tests;

/// <summary>BR-03: the browser tools with the fake sandbox browser serving the fixture snapshots (tests/fixtures/web/snapshots).</summary>
public sealed class BrowserToolTests
{
    private const string FormUrl = "https://forms.example.com/contact";
    private const string TableUrl = "https://data.example.com/table";

    private static string Golden(string name) => File.ReadAllText(Path.Combine(RepoPaths.Root, "tests", "fixtures", "web", "snapshots", name + ".yaml"));

    internal sealed class MemoryFiles : IFileService
    {
        public Dictionary<Guid, (FileObject File, byte[] Bytes)> Files { get; } = [];

        public async Task<FileObject> CreateAsync(Stream content, string fileName, string mimeType, FileOrigin origin, CancellationToken ct)
        {
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, ct);
            var file = new FileObject { FileName = fileName, MimeType = mimeType, SizeBytes = buffer.Length, Origin = origin };
            Files[file.Id] = (file, buffer.ToArray());
            return file;
        }

        public Task<FileObject> GetAsync(Guid fileId, CancellationToken ct) => Task.FromResult(Files[fileId].File);

        public Task<(FileObject File, Stream Content)> OpenAsync(Guid fileId, CancellationToken ct) =>
            Task.FromResult<(FileObject, Stream)>((Files[fileId].File, new MemoryStream(Files[fileId].Bytes)));
    }

    private static RuntimeFixture Fixture(FakeSandboxManager sandboxes, MemoryFiles? files = null, bool vision = false)
    {
        var f = new RuntimeFixture(services =>
        {
            services.AddSingleton<IRuntimeEnvironment, SandboxToolTests.SandboxEnvironment>();
            services.AddSingleton<ISandboxManager>(sandboxes);
            services.AddSingleton<IFileService>(files ?? new MemoryFiles());
        });
        f.Models.Infos[RuntimeFixture.Primary.ModelId] = new ModelInfo
        {
            ConnectionId = RuntimeFixture.ConnectionId,
            ModelId = RuntimeFixture.Primary.ModelId,
            SupportsTools = true,
            SupportsVision = vision,
            ContextWindow = 200_000,
        };
        return f;
    }

    private static AgentConfig BrowserConfig(BrowserMode mode = BrowserMode.Headless) => new()
    {
        Model = new ModelSelection { Primary = RuntimeFixture.Primary },
        Sandbox = new SandboxSettings { Enabled = true },
        Browser = new BrowserSettings { Mode = mode },
    };

    private static FakeSandboxManager Sandboxes(Agent agent, out FakeSandboxBrowser browser, FakeSandboxManager? sandboxes = null)
    {
        sandboxes ??= new FakeSandboxManager();
        browser = sandboxes.For(agent.Id).Browser;
        browser.AddPage(FormUrl, "Contact us", Golden("form")).AddPage(TableUrl, "Quarterly numbers", Golden("table"));
        return sandboxes;
    }

    /// <summary>Runs one turn of tool calls and returns the tool results in call order.</summary>
    private static async Task<List<ToolResultPayload>> RunToolsAsync(RuntimeFixture f, Agent agent, params (string Name, object Args)[] calls)
    {
        var thread = await f.CreateThreadAsync(agent);
        f.Models.Script(RuntimeFixture.Primary, Turns.Tools(calls), Turns.Text("done"));
        await f.StartAsync();
        (await f.WaitForEndAsync((await f.SubmitAsync(thread, "go")).TaskId!.Value)).Status.ShouldBe(DurableTaskStatus.Completed);
        var entries = await f.EntriesAsync(thread);
        var order = entries.OfType(EntryTypes.AssistantMessage).SelectMany(e => e.Payload<AssistantMessagePayload>().ToolCalls).Select(c => c.ToolCallId).ToList();
        return [.. entries.OfType(EntryTypes.ToolResult).Select(e => e.Payload<ToolResultPayload>()).OrderBy(r => order.IndexOf(r.ToolCallId))];
    }

    private static string TextOf(ToolResultPayload result) => string.Join('\n', result.Content.Where(c => c.Type == "text").Select(c => c.Text));

    private static async Task<Dictionary<string, ToolDescriptor>> DescriptorsAsync() =>
        (await new BrowserToolProvider().GetToolsAsync(null!, default)).ToDictionary(t => t.Descriptor.Name, t => t.Descriptor);

    [Fact]
    public async Task Descriptors_follow_the_tool_table()
    {
        var tools = await DescriptorsAsync();
        tools.Keys.ShouldBe(BrowserToolNames.All, ignoreOrder: true);
        tools.Values.ShouldAllBe(d => d.Needs == (ToolNeeds.Sandbox | ToolNeeds.Browser) && d.Source == ToolSource.Builtin);
        var expected = new Dictionary<string, (ToolRisk, ToolReplay)>
        {
            ["browser_navigate"] = (ToolRisk.External, ToolReplay.Safe),
            ["browser_snapshot"] = (ToolRisk.ReadOnly, ToolReplay.Safe),
            ["browser_click"] = (ToolRisk.External, ToolReplay.Interrupted),
            ["browser_type"] = (ToolRisk.External, ToolReplay.Interrupted),
            ["browser_press"] = (ToolRisk.External, ToolReplay.Interrupted),
            ["browser_select"] = (ToolRisk.External, ToolReplay.Interrupted),
            ["browser_scroll"] = (ToolRisk.ReadOnly, ToolReplay.Safe),
            ["browser_screenshot"] = (ToolRisk.ReadOnly, ToolReplay.Safe),
            ["browser_tabs"] = (ToolRisk.External, ToolReplay.Safe),
            ["browser_evaluate"] = (ToolRisk.External, ToolReplay.Interrupted),
            ["browser_download"] = (ToolRisk.External, ToolReplay.Safe),
            ["browser_upload"] = (ToolRisk.External, ToolReplay.Interrupted),
        };
        foreach (var (name, (risk, replay)) in expected)
        {
            (tools[name].Risk, tools[name].Replay).ShouldBe((risk, replay), name);
        }
        tools["browser_evaluate"].DefaultApproval.ShouldBe(ToolApprovalOverride.AlwaysAsk);
        tools.Values.Where(d => d.Name != "browser_evaluate").ShouldAllBe(d => d.DefaultApproval == ToolApprovalOverride.Inherit);

        // Approval keys: the URL host for navigate, tabs and download; the first path for upload.
        static JsonElement A(object value) => JsonSerializer.SerializeToElement(value);
        tools["browser_navigate"].KeyOf(A(new { url = "https://Docs.GitHub.com/en/get-started?x=1" })).ShouldBe("docs.github.com");
        tools["browser_navigate"].KeyOf(A(new { url = "not a url" })).ShouldBeNull();
        tools["browser_tabs"].KeyOf(A(new { op = "new", url = "https://evil.example/x" })).ShouldBe("evil.example");
        tools["browser_tabs"].KeyOf(A(new { op = "list" })).ShouldBeNull();
        tools["browser_download"].KeyOf(A(new { url = "http://files.example.org:8080/a.zip" })).ShouldBe("files.example.org");
        tools["browser_upload"].KeyOf(A(new { @ref = "e3", paths = new[] { "report.pdf", "b.txt" } })).ShouldBe("report.pdf");
    }

    [Fact]
    public async Task Browser_tools_are_declared_only_when_the_browser_is_on_and_a_sandbox_is_available()
    {
        var sandboxes = new FakeSandboxManager();
        await using var f = Fixture(sandboxes);
        var on = f.CreateAgent(BrowserConfig(), "Browser");
        var off = f.CreateAgent(BrowserConfig(BrowserMode.Off), "NoBrowser");
        f.Models.Script(RuntimeFixture.Primary, Turns.Text("one"), Turns.Text("two"));
        await f.StartAsync();
        foreach (var agent in new[] { on, off })
        {
            var thread = await f.CreateThreadAsync(agent);
            (await f.WaitForEndAsync((await f.SubmitAsync(thread, "hi")).TaskId!.Value)).Status.ShouldBe(DurableTaskStatus.Completed);
        }
        var requests = f.Models.For(RuntimeFixture.Primary).Requests;
        BrowserToolNames.All.ShouldAllBe(n => requests[0].Options!.Tools!.Any(t => t.Name == n));
        requests[1].Options!.Tools!.Select(t => t.Name).ShouldNotContain(n => n.StartsWith("browser_", StringComparison.Ordinal));

        // Without a sandbox provider the registry hides them too.
        var registry = new ToolRegistry([new BrowserToolProvider()], new NoSandboxEnvironment(), NullLogger<ToolRegistry>.Instance);
        (await registry.ResolveAsync(on.Id, BrowserConfig(), TestContext.Current.CancellationToken)).Tools.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(BrowserMode.Headless, BrowserModes.Headless)]
    [InlineData(BrowserMode.Headful, BrowserModes.Headful)]
    public async Task Navigate_starts_the_browser_in_the_agents_mode_and_returns_the_page_snapshot(BrowserMode mode, string expected)
    {
        await using var f = Fixture(new FakeSandboxManager());
        var agent = f.CreateAgent(BrowserConfig(mode));
        Sandboxes(agent, out var browser, (FakeSandboxManager)f.Services.GetRequiredService<ISandboxManager>());

        var result = (await RunToolsAsync(f, agent, ("browser_navigate", new { url = FormUrl }))).Single();

        result.Status.ShouldBe(ToolResultStatus.Ok);
        browser.Calls.First().ShouldBe(("start", (object?)expected));
        browser.Mode.ShouldBe(expected);
        var text = TextOf(result);
        text.ShouldStartWith($"Opened {FormUrl} (HTTP 200).");
        text.ShouldContain($"Page: Contact us — {FormUrl} (tab t1)");
        text.ShouldContain("untrusted");
        text.ShouldContain(Golden("form").Trim());
        // The model sees it wrapped as tool output.
        var request = f.Models.For(RuntimeFixture.Primary).Requests[^1];
        request.Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single().Result!.ToString()!
            .ShouldStartWith("<tool_output tool=\"browser_navigate\">");
    }

    [Fact]
    public async Task Actions_return_the_page_after_them_and_snapshots_are_cut_at_15000_characters()
    {
        await using var f = Fixture(new FakeSandboxManager());
        var agent = f.CreateAgent(BrowserConfig());
        Sandboxes(agent, out var browser, (FakeSandboxManager)f.Services.GetRequiredService<ISandboxManager>());
        var huge = string.Join('\n', Enumerable.Range(1, 2000).Select(i => $"- row \"Row {i}\" [ref=e{i}]"));
        browser.AddPage("https://big.example.com/", "Big", huge);
        // A click that navigates: the act result moves the tab, the snapshot follows.
        browser.ActHandler = request => request.Action == BrowserActions.Click
            ? new BrowserActResult(true, "Opened a new tab t1.", TableUrl, "t1")
            : null;

        var results = await RunToolsAsync(f, agent,
            ("browser_navigate", new { url = FormUrl }),
            ("browser_type", new { @ref = "e6", text = "Ada", submit = true }),
            ("browser_click", new { @ref = "e20" }),
            ("browser_navigate", new { url = "https://big.example.com/" }),
            ("browser_press", new { key = "Escape" }),
            ("browser_select", new { @ref = "e12", value = "sales" }),
            ("browser_scroll", new { direction = "down", amount = 400 }));

        results.ShouldAllBe(r => r.Status == ToolResultStatus.Ok);
        TextOf(results[1]).ShouldStartWith("Typed into e6 and pressed Enter.");
        TextOf(results[2]).ShouldStartWith("Clicked e20. Opened a new tab t1.");
        TextOf(results[3]).Length.ShouldBeLessThan(BrowserTool.MaxSnapshotChars + 500);
        TextOf(results[3]).ShouldContain("[truncated");
        TextOf(results[4]).ShouldStartWith("Pressed Escape.");
        TextOf(results[5]).ShouldStartWith("Selected 'sales' in e12.");
        TextOf(results[6]).ShouldStartWith("Scrolled down.");

        var acts = browser.Calls.Where(c => c.Op == "act").Select(c => (BrowserActRequest)c.Request!).ToList();
        acts.Select(a => (a.Action, a.Ref, a.Text, a.Key, a.Value, a.Direction, a.Amount)).ShouldBe(
        [
            (BrowserActions.Fill, "e6", "Ada", null, null, null, null),
            (BrowserActions.Press, "e6", null, "Enter", null, null, null),
            (BrowserActions.Click, "e20", null, null, null, null, null),
            (BrowserActions.Press, null, null, "Escape", null, null, null),
            (BrowserActions.Select, "e12", null, null, "sales", null, null),
            (BrowserActions.Scroll, null, null, null, null, "down", 400),
        ]);
        browser.Calls.Where(c => c.Op == "snapshot").Select(c => ((BrowserSnapshotRequest)c.Request!).MaxChars).ShouldAllBe(m => m == 15_000);
    }

    [Fact]
    public async Task Failed_actions_and_service_errors_are_error_results()
    {
        await using var f = Fixture(new FakeSandboxManager());
        var agent = f.CreateAgent(BrowserConfig());
        Sandboxes(agent, out var browser, (FakeSandboxManager)f.Services.GetRequiredService<ISandboxManager>());
        browser.ActHandler = _ => new BrowserActResult(false, "There is no element 'e99' on the page. Take a new snapshot and use a current ref.", FormUrl, "t1");

        var results = await RunToolsAsync(f, agent,
            ("browser_click", new { @ref = "e99" }),
            ("browser_navigate", new { url = "javascript:alert(1)" }),
            ("browser_download", new { }));

        results[0].Status.ShouldBe(ToolResultStatus.Error);
        TextOf(results[0]).ShouldBe("Error (action_failed): There is no element 'e99' on the page. Take a new snapshot and use a current ref.");
        TextOf(results[1]).ShouldStartWith("Error (invalid_url)");
        TextOf(results[2]).ShouldBe("Error (invalid_arguments): Give either ref or url.");
    }

    [Fact]
    public async Task An_image_without_a_browser_fails_with_browser_unavailable()
    {
        await using var f = Fixture(new FakeSandboxManager());
        var agent = f.CreateAgent(BrowserConfig());
        Sandboxes(agent, out var browser, (FakeSandboxManager)f.Services.GetRequiredService<ISandboxManager>());
        browser.Available = false;

        var result = (await RunToolsAsync(f, agent, ("browser_snapshot", new { }))).Single();

        result.Status.ShouldBe(ToolResultStatus.Error);
        TextOf(result).ShouldStartWith("Error (browser_unavailable): This sandbox's image has no browser.");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Screenshots_are_stored_as_tool_output_files_and_reach_vision_models_as_images(bool vision)
    {
        var files = new MemoryFiles();
        await using var f = Fixture(new FakeSandboxManager(), files, vision);
        var agent = f.CreateAgent(BrowserConfig());
        Sandboxes(agent, out var browser, (FakeSandboxManager)f.Services.GetRequiredService<ISandboxManager>());

        var results = await RunToolsAsync(f, agent, ("browser_navigate", new { url = TableUrl }), ("browser_screenshot", new { fullPage = true }));

        var shot = results[1];
        shot.Status.ShouldBe(ToolResultStatus.Ok);
        var stored = files.Files.Values.ShouldHaveSingleItem();
        stored.File.Origin.ShouldBe(FileOrigin.ToolOutput);
        stored.File.MimeType.ShouldBe("image/png");
        stored.Bytes.ShouldBe(FakeSandboxBrowser.Png);
        shot.Content.Select(c => c.Type).ShouldBe(["text", "image"]);
        shot.Content[0].Text.ShouldBe($"Screenshot of {TableUrl} saved as {stored.File.FileName}.");
        shot.Content[1].File!.FileId.ShouldBe(stored.File.Id);
        ((BrowserScreenshotRequest)browser.Calls.Single(c => c.Op == "screenshot").Request!).FullPage.ShouldBe(true);

        var request = f.Models.For(RuntimeFixture.Primary).Requests[^1];
        var images = request.Messages.SelectMany(m => m.Contents).OfType<DataContent>().ToList();
        if (vision)
        {
            var image = images.ShouldHaveSingleItem();
            image.MediaType.ShouldBe("image/png");
            image.Data.ToArray().ShouldBe(FakeSandboxBrowser.Png);
            request.Messages.Single(m => m.Contents.OfType<DataContent>().Any()).Role.ShouldBe(ChatRole.User);
        }
        else
        {
            images.ShouldBeEmpty();
            request.Texts().ShouldContain($"saved as {stored.File.FileName}");
        }
    }

    [Fact]
    public async Task Tabs_evaluate_download_and_upload_pass_their_arguments_and_cap_results()
    {
        await using var f = Fixture(new FakeSandboxManager());
        var agent = f.CreateAgent(BrowserConfig());
        Sandboxes(agent, out var browser, (FakeSandboxManager)f.Services.GetRequiredService<ISandboxManager>());
        browser.EvaluateHandler = r => r.Expression == "big"
            ? new BrowserEvaluateResult(true, new string('x', BrowserApi.MaxEvaluateBytes), true, 300_000, null)
            : new BrowserEvaluateResult(false, null, null, null, "ReferenceError: nope is not defined");
        browser.DownloadHandler = r => new BrowserDownloadResult("/home/agent/workspace/downloads/report (1).csv", 1234);

        var results = await RunToolsAsync(f, agent,
            ("browser_tabs", new { op = "new", url = TableUrl }),
            ("browser_evaluate", new { expression = "big" }),
            ("browser_evaluate", new { expression = "nope" }),
            ("browser_download", new { url = "https://data.example.com/report.csv" }),
            ("browser_upload", new { @ref = "e4", paths = new[] { "notes.txt", "~/data/a.csv" } }));

        TextOf(results[0]).ShouldContain($"- t2 (active): Quarterly numbers — {TableUrl}");
        TextOf(results[1]).Length.ShouldBeLessThan(BrowserApi.MaxEvaluateBytes + 200);
        TextOf(results[1]).ShouldEndWith("[truncated at 100 KB of 300000 bytes]");
        TextOf(results[2]).ShouldBe("Error (evaluate_failed): ReferenceError: nope is not defined");
        var download = results[3].Content.Single().Json!.Value;
        download.GetProperty("path").GetString().ShouldBe("downloads/report (1).csv");
        download.GetProperty("sizeBytes").GetInt64().ShouldBe(1234);
        TextOf(results[4]).ShouldStartWith("Uploaded 2 files to e4.");
        var upload = browser.Calls.Where(c => c.Op == "act").Select(c => (BrowserActRequest)c.Request!).Single();
        (upload.Action, upload.Ref).ShouldBe((BrowserActions.Upload, "e4"));
        upload.Paths.ShouldBe(["notes.txt", "~/data/a.csv"]);
    }

    // ---- approvals (spec 15 §6.1 with the browser tools' keys) --------------------------------------------------------

    private sealed class CountingApprover(bool allow) : IAutoApprover
    {
        public int Calls { get; private set; }

        public Task<AutoApproval> ReviewAsync(ApprovalContext ctx, string? approvalKey, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new AutoApproval(allow, "looks fine"));
        }
    }

    private static async Task<GateDecision> DecideAsync(string tool, object args, ApprovalPolicy policy, IAutoApprover? approver = null) =>
        await new PolicyApprovalGate(approver ?? new CountingApprover(true), NullLogger<PolicyApprovalGate>.Instance).EvaluateAsync(
            new ApprovalContext(Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(),
                new AgentConfig { Approval = policy, Browser = new BrowserSettings { Mode = BrowserMode.Headless } },
                (await DescriptorsAsync())[tool], JsonSerializer.SerializeToElement(args), new CallerIdentity.Agent(Guid.CreateVersion7())),
            TestContext.Current.CancellationToken);

    [Theory]
    [InlineData(ApprovalMode.Ask)]
    [InlineData(ApprovalMode.Auto)]
    [InlineData(ApprovalMode.Never)]
    public async Task Block_rules_on_the_host_deny_navigate_tabs_and_download_in_every_mode(ApprovalMode mode)
    {
        var policy = new ApprovalPolicy { Mode = mode, Block = ["browser_*(*.evil.com)"], Allow = ["browser_*"] };
        (await DecideAsync("browser_navigate", new { url = "https://login.evil.com/x" }, policy)).ShouldBeOfType<GateDecision.Deny>();
        (await DecideAsync("browser_tabs", new { op = "new", url = "https://a.evil.com/" }, policy)).ShouldBeOfType<GateDecision.Deny>();
        (await DecideAsync("browser_download", new { url = "http://cdn.evil.com/m.exe" }, policy)).ShouldBeOfType<GateDecision.Deny>();
        (await DecideAsync("browser_navigate", new { url = "https://good.example.com/" }, policy)).ShouldBeOfType<GateDecision.Allow>();
    }

    [Fact]
    public async Task Allow_patterns_on_the_host_let_navigation_run_without_asking()
    {
        var policy = new ApprovalPolicy { Mode = ApprovalMode.Ask, Allow = ["browser_navigate(*.github.com)"] };
        (await DecideAsync("browser_navigate", new { url = "https://docs.github.com/en" }, policy)).ShouldBeOfType<GateDecision.Allow>();
        (await DecideAsync("browser_navigate", new { url = "https://github.com.evil.io/" }, policy)).ShouldBeOfType<GateDecision.Ask>();
        (await DecideAsync("browser_click", new { @ref = "e1" }, policy)).ShouldBeOfType<GateDecision.Ask>();
        // Read-only browser tools run without asking.
        (await DecideAsync("browser_snapshot", new { }, policy)).ShouldBeOfType<GateDecision.Allow>();
    }

    [Theory]
    [InlineData(ApprovalMode.Ask)]
    [InlineData(ApprovalMode.Auto)]
    [InlineData(ApprovalMode.Never)]
    public async Task Evaluate_always_asks_even_with_auto_approval_and_allow_rules(ApprovalMode mode)
    {
        var approver = new CountingApprover(true);
        var policy = new ApprovalPolicy { Mode = mode, Allow = ["browser_*", "browser_evaluate"] };
        (await DecideAsync("browser_evaluate", new { expression = "document.title" }, policy, approver)).ShouldBeOfType<GateDecision.Ask>();
        approver.Calls.ShouldBe(0);
        // Block rules still win.
        var blocked = policy with { Block = ["browser_evaluate(*cookie*)"] };
        (await DecideAsync("browser_evaluate", new { expression = "document.cookie" }, blocked, approver)).ShouldBeOfType<GateDecision.Deny>();
    }
}
