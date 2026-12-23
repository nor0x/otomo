using System.Net;
using Otomo.Core;
using Otomo.Core.Entries;
using Otomo.Runtime;
using Otomo.Sandbox.Fake;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>Workspace images in messages on the real server (spec 06 §9.1): the stored copy, who may load it, and guest messages.</summary>
public sealed class MessageImageServerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_guests_image_is_in_its_answer_and_the_guest_message_and_loads_only_with_a_sign_in()
    {
        var models = new ScriptedModels();
        var scripts = new AgentScripts(models);
        await using var app = SandboxTestApp.Create(models);
        var client = await app.AuthenticatedClientAsync();
        await AddConnectionAsync(app);
        var host = await AgentScripts.CreateAgentAsync(client, "host", "Host");
        var artist = await AgentScripts.CreateAgentAsync(client, "artist", "Artist", SandboxTestApp.SandboxConfig());
        var sandbox = (FakeSandboxSession)await app.Manager().GetSessionAsync(artist.Id, Ct);
        sandbox.AddFile("chart.png", FakeSandboxBrowser.Png);
        scripts.Script("artist", Turns.Text("Done: ![chart](chart.png) ![gone](gone.png)"));
        var thread = await CreateThreadAsync(client, host.Id);

        var response = await client.PostAsJsonAsync($"/api/threads/{thread.Id}/submissions",
            new { requestId = Guid.NewGuid().ToString("N"), text = $"@{artist.Slug} draw a chart", parseMentions = true }, OtomoJson.Options, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        EntryDto? message = null;
        await WaitUntilAsync(async () => (message = (await EntriesAsync(client, thread.Id)).Items.FirstOrDefault(e => e.Type == EntryTypes.GuestMessage)) is not null,
            "the guest message");

        var guest = EntryJson.Read<GuestMessagePayload>(System.Text.Json.Nodes.JsonNode.Parse(message!.Payload.GetRawText()))!;
        var image = guest.Images.ShouldHaveSingleItem();
        image.Source.ShouldBe("chart.png");
        var answer = (await EntriesAsync(client, guest.GuestThreadId)).Items.Single(e => e.Type == EntryTypes.AssistantMessage);
        answer.Payload.GetProperty("images")[0].GetProperty("file").GetProperty("fileId").GetGuid().ShouldBe(image.File.FileId);

        var file = await client.GetAsync($"/api/files/{image.File.FileId}", Ct);
        file.StatusCode.ShouldBe(HttpStatusCode.OK);
        file.Content.Headers.ContentType!.MediaType.ShouldBe("image/png");
        (await file.Content.ReadAsByteArrayAsync(Ct)).ShouldBe(FakeSandboxBrowser.Png);
        using var anonymous = app.CreateWebClient();
        (await anonymous.GetAsync($"/api/files/{image.File.FileId}", Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }
}
