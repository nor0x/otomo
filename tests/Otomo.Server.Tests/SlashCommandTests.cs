using System.Net;
using System.Net.Http.Headers;
using Otomo.Server.SlashCommands;
using Shouldly;
using static Otomo.Server.Tests.RuntimeTestApp;

namespace Otomo.Server.Tests;

/// <summary>
/// Spec 20 ST-06: user-defined slash commands with ETags, names that are unique and not built-ins, and agent scope. The
/// template itself is expanded by the composer (web unit and Playwright tests).
/// </summary>
public sealed class SlashCommandTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string url, object? body, int? stamp)
    {
        using var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }
        if (stamp is { } s)
        {
            request.Headers.IfMatch.Add(new EntityTagHeaderValue($"\"{s}\""));
        }
        return await client.SendAsync(request, Ct);
    }

    private static async Task<SlashCommandDto> CreateAsync(HttpClient client, object body)
    {
        var response = await client.PostAsJsonAsync("/api/slash-commands", body, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        response.Headers.ETag!.Tag.ShouldBe("\"0\"");
        return (await response.Content.ReadFromJsonAsync<SlashCommandDto>(Ct))!;
    }

    private static async Task<IReadOnlyList<string>> NamesAsync(HttpClient client, string query = "") =>
        [.. (await client.GetFromJsonAsync<List<SlashCommandDto>>($"/api/slash-commands{query}", Ct))!.Select(c => c.Name)];

    [Fact]
    public async Task Commands_are_created_updated_and_deleted_with_etags()
    {
        await using var app = Create(new ScriptedModels());
        var client = await app.AuthenticatedClientAsync();
        var summarize = await CreateAsync(client, new { name = "Summarize", description = " Summary ", promptTemplate = "Summarize this:\n\n{{input}}" });
        (summarize.Name, summarize.Description, summarize.AgentId, summarize.Enabled).ShouldBe(("summarize", "Summary", null, true));

        var get = await client.GetAsync($"/api/slash-commands/{summarize.Id}", Ct);
        get.Headers.ETag!.Tag.ShouldBe("\"0\"");
        var url = $"/api/slash-commands/{summarize.Id}";
        var body = new { name = "summarize", description = "Short summary", promptTemplate = "Summarize in 3 bullets:\n\n{{input}}", enabled = false };
        (await SendAsync(client, HttpMethod.Put, url, body, null)).StatusCode.ShouldBe((HttpStatusCode)428);
        await (await SendAsync(client, HttpMethod.Put, url, body, 7)).ShouldBeProblemAsync(HttpStatusCode.PreconditionFailed, "concurrency_conflict");
        var updated = await SendAsync(client, HttpMethod.Put, url, body, 0);
        updated.StatusCode.ShouldBe(HttpStatusCode.OK, await updated.Content.ReadAsStringAsync(Ct));
        updated.Headers.ETag!.Tag.ShouldBe("\"1\"");
        var saved = (await updated.Content.ReadFromJsonAsync<SlashCommandDto>(Ct))!;
        (saved.PromptTemplate, saved.Enabled).ShouldBe(("Summarize in 3 bullets:\n\n{{input}}", false));

        (await SendAsync(client, HttpMethod.Delete, url, null, null)).StatusCode.ShouldBe((HttpStatusCode)428);
        (await SendAsync(client, HttpMethod.Delete, url, null, 1)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await (await client.GetAsync(url, Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "slash_command_not_found");
    }

    [Fact]
    public async Task Names_are_unique_and_never_a_built_in_command()
    {
        await using var app = Create(new ScriptedModels());
        var client = await app.AuthenticatedClientAsync();
        await CreateAsync(client, new { name = "tldr", promptTemplate = "TL;DR: {{input}}" });

        foreach (var builtin in SlashCommandService.BuiltinNames)
        {
            await (await client.PostAsJsonAsync("/api/slash-commands", new { name = builtin, promptTemplate = "x" }, Ct))
                .ShouldBeProblemAsync(HttpStatusCode.Conflict, "reserved_name");
        }
        await (await client.PostAsJsonAsync("/api/slash-commands", new { name = "TLDR", promptTemplate = "again" }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.Conflict, "name_taken");
        await (await client.PostAsJsonAsync("/api/slash-commands", new { name = "two words", promptTemplate = "x" }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_name");
        await (await client.PostAsJsonAsync("/api/slash-commands", new { name = "ok", promptTemplate = "   " }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "validation_failed");
        await (await client.PostAsJsonAsync("/api/slash-commands", new { name = "ok", promptTemplate = "x", agentId = Guid.CreateVersion7() }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.UnprocessableEntity, "agent_not_found");
        (await NamesAsync(client)).ShouldBe(["tldr"]);
    }

    [Fact]
    public async Task Agent_scoped_commands_show_only_for_their_agent()
    {
        await using var app = Create(new ScriptedModels());
        var (client, coder) = await SetUpAsync(app, name: "Coder");
        var writer = await CreateAgentAsync(client, name: "Writer");
        await CreateAsync(client, new { name = "summarize", promptTemplate = "Summarize: {{input}}" });
        await CreateAsync(client, new { name = "review", promptTemplate = "Review the diff of {{agent.name}}: {{input}}", agentId = coder });

        (await NamesAsync(client, $"?agentId={coder}")).ShouldBe(["review", "summarize"]);
        (await NamesAsync(client, $"?agentId={writer}")).ShouldBe(["summarize"]);
        (await NamesAsync(client)).ShouldBe(["review", "summarize"]);
    }
}
