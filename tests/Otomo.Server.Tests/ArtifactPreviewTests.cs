using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Sandbox.Fake;
using Otomo.Sandbox.Tests;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>OT-07: the PDF preview of office artifacts, converted with LibreOffice inside the agent's sandbox.</summary>
public sealed class ArtifactPreviewTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static ScriptedModels PublishDocx()
    {
        var models = new ScriptedModels();
        models.Script(Turns.Tool("publish_artifact", new { title = "Q3 report", kind = "docx", paths = new[] { "report.docx" } }), Turns.Text("Published."));
        return models;
    }

    internal static async Task<Core.Entities.ArtifactVersion> WaitForVersionAsync(OtomoAppFactory app, Func<Core.Entities.ArtifactVersion, bool> condition, string what, TimeSpan? timeout = null)
    {
        Core.Entities.ArtifactVersion? version = null;
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (DateTime.UtcNow < deadline)
        {
            await using var db = app.CreateDbContext();
            version = await db.ArtifactVersions.AsNoTracking().FirstOrDefaultAsync(Ct);
            if (version is not null && condition(version))
            {
                return version;
            }
            await Task.Delay(100, Ct);
        }
        throw new TimeoutException($"Waited for {what}; version: {version?.Id}, preview: {version?.PreviewFileId}");
    }

    [Fact]
    public async Task With_office_convert_the_pdf_is_stored_as_the_versions_preview()
    {
        string? command = null;
        var models = PublishDocx();
        await using var app = SandboxTestApp.Create(models);
        using var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var agentId = await CreateAgentAsync(client, SandboxTestApp.SandboxConfig(), "Writer");
        var session = (FakeSandboxSession)await app.Manager().GetSessionAsync(agentId, Ct);
        session.AddFile("report.docx", "PK fake docx");
        session.Capabilities = ["shell", "office-gen", "office-convert"];
        session.OnExec(request =>
        {
            if (!request.Command.StartsWith("soffice ", StringComparison.Ordinal))
            {
                return null;
            }
            command = request.Command;
            session.ReadText(request.Cwd + "/input.docx").ShouldBe("PK fake docx");
            session.AddFile(request.Cwd + "/input.pdf", "%PDF-1.7 preview");
            return new Sandbox.Contracts.ExecResult(0, "convert input.docx -> input.pdf", "", 900, false, false);
        });
        var thread = await CreateThreadAsync(client, agentId);
        await WaitForRunAsync(client, (await SubmitAsync(client, thread.Id, "Write the report.")).RunId, RunStatus.Completed);

        var version = await WaitForVersionAsync(app, v => v.PreviewFileId is not null, "the preview");
        command.ShouldNotBeNull().ShouldContain("--headless");
        command.ShouldContain("-env:UserInstallation=file:///home/agent/.otomo/preview/");
        command.ShouldContain("--convert-to pdf");
        command.ShouldNotContain("report.docx", customMessage: "nothing from the artifact reaches the command line");
        await using var db = app.CreateDbContext();
        var file = await db.Files.SingleAsync(f => f.Id == version.PreviewFileId, Ct);
        (file.FileName, file.MimeType, file.Origin).ShouldBe(("report.pdf", "application/pdf", FileOrigin.Artifact));
        await using var blob = await app.Services.GetRequiredService<IBlobStore>().OpenReadAsync(file.BlobHash, Ct);
        (await new StreamReader(blob).ReadToEndAsync(Ct)).ShouldBe("%PDF-1.7 preview");
        session.FileExists($"~/.otomo/preview/{version.Id:N}/input.pdf").ShouldBeFalse("the scratch folder is removed");
    }

    [Theory]
    [InlineData(false, "")] // the base image cannot convert
    [InlineData(true, "<html>not a pdf</html>")]
    [InlineData(true, null)] // soffice fails
    public async Task Without_a_pdf_there_is_no_preview_and_the_run_is_not_affected(bool capability, string? output)
    {
        var models = PublishDocx();
        await using var app = SandboxTestApp.Create(models);
        using var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var agentId = await CreateAgentAsync(client, SandboxTestApp.SandboxConfig(), "Writer");
        var session = (FakeSandboxSession)await app.Manager().GetSessionAsync(agentId, Ct);
        session.AddFile("report.docx", "PK fake docx");
        if (capability)
        {
            session.Capabilities = ["shell", "office-gen", "office-convert"];
        }
        var converted = 0;
        session.OnExec(request =>
        {
            if (!request.Command.StartsWith("soffice ", StringComparison.Ordinal))
            {
                return null;
            }
            converted++;
            if (output is null)
            {
                return new Sandbox.Contracts.ExecResult(1, "", "Error: source file could not be loaded", 300, false, false);
            }
            session.AddFile(request.Cwd + "/input.pdf", output);
            return new Sandbox.Contracts.ExecResult(0, "", "", 300, false, false);
        });
        var thread = await CreateThreadAsync(client, agentId);
        await WaitForRunAsync(client, (await SubmitAsync(client, thread.Id, "Write the report.")).RunId, RunStatus.Completed);

        var storage = app.Services.GetRequiredService<Durable.IDurableStorage>();
        await WaitUntilAsync(async () => (await storage.ListTasksAsync(new Durable.TaskQuery(Limit: 500), Ct))
            .Any(t => t.Kind == Otomo.Runtime.Artifacts.ArtifactPreviewTaskDefinition.KindName && t.Status == Durable.DurableTaskStatus.Completed), "the preview task to end");
        converted.ShouldBe(capability ? 1 : 0);
        await using (var db = app.CreateDbContext())
        {
            (await db.ArtifactVersions.SingleAsync(Ct)).PreviewFileId.ShouldBeNull();
            (await db.Files.CountAsync(f => f.MimeType == "application/pdf", Ct)).ShouldBe(0);
        }
    }
}

/// <summary>OT-07 against the real engine: LibreOffice in the full image converts a .docx made with python-docx.</summary>
[Trait("Category", "Docker")]
[Collection(DockerServerCollection.Name)]
public sealed class ArtifactPreviewDockerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact(Timeout = 300_000)]
    public async Task A_real_docx_is_converted_by_libreoffice_in_the_full_image()
    {
        await DockerTestEngine.RequireAsync();
        Assert.SkipUnless(await DockerTestEngine.ImageExistsAsync(DockerTestEngine.FullImage),
            $"{DockerTestEngine.FullImage} is not built (./scripts/dev.sh builds it).");
        var network = "otomo-test-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
        await using var app = Create(ArtifactPreviewTests.PublishDocx(), settings: new()
        {
            ["Otomo:Sandbox:Provider"] = "Docker",
            ["Otomo:Sandbox:BaseImage"] = DockerTestEngine.FullImage,
            ["Otomo:Sandbox:SharedNetwork"] = network,
        });
        app.UseSystemClock = true;
        var (client, agentId, sandboxId) = await SandboxTestApp.SetUpAsync(app, name: "Writer");
        var manager = app.Manager();
        try
        {
            var session = await manager.GetSessionAsync(agentId, TestContext.Current.CancellationToken);
            var made = await session.ExecAsync(new Sandbox.Contracts.ExecRequest
            {
                Command = "cd ~/workspace && python3 -c \"import docx; d = docx.Document(); d.add_heading('Q3 report', 0); d.add_paragraph('Revenue grew.'); d.save('report.docx')\"",
                TimeoutSeconds = 60,
            }, Ct);
            made.ExitCode.ShouldBe(0, made.Stderr);
            var thread = await CreateThreadAsync(client, agentId);
            await WaitForRunAsync(client, (await SubmitAsync(client, thread.Id, "Write the report.")).RunId, RunStatus.Completed);

            var version = await ArtifactPreviewTests.WaitForVersionAsync(app, v => v.PreviewFileId is not null, "the LibreOffice preview", TimeSpan.FromMinutes(3));
            await using var db = app.CreateDbContext();
            var file = await db.Files.SingleAsync(f => f.Id == version.PreviewFileId, Ct);
            file.SizeBytes.ShouldBeGreaterThan(1000);
            await using var blob = await app.Services.GetRequiredService<IBlobStore>().OpenReadAsync(file.BlobHash, Ct);
            var head = new byte[5];
            await blob.ReadExactlyAsync(head, Ct);
            head.ShouldBe("%PDF-"u8.ToArray());
        }
        finally
        {
            await manager.DeleteDataAsync(sandboxId, CancellationToken.None);
            await DockerTestEngine.TryRunAsync(["network", "rm", network], TimeSpan.FromSeconds(30), CancellationToken.None);
        }
    }
}
