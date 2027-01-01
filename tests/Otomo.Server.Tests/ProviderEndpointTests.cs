using System.Net;
using System.Net.Http.Headers;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Entities;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>MP-09: provider and model endpoints against a mock OpenAI-compatible server.</summary>
public sealed class ProviderEndpointTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Key = "sk-mock-secret-value-1234";

    private static async Task<(HttpResponseMessage Response, ProviderDto Dto)> CreateAsync(HttpClient client, MockOpenAIServer mock, string name = "Local LLM", string? apiKey = Key)
    {
        var response = await client.PostAsJsonAsync("/api/providers",
            new { name, kind = "OpenAICompatible", baseUrl = mock.BaseUrl.ToString(), apiKey, extraHeaders = new Dictionary<string, string> { ["X-Team"] = "blue" } }, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (response, (await response.Content.ReadFromJsonAsync<ProviderDto>(Ct))!);
    }

    [Fact]
    public async Task Create_stores_the_key_as_a_secret_and_discovers_models()
    {
        await using var mock = await MockOpenAIServer.StartAsync(ct: Ct);
        mock.State.RequiredApiKey = Key;
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();

        var (response, dto) = await CreateAsync(client, mock);

        response.Headers.Location!.ToString().ShouldBe($"/api/providers/{dto.Id}");
        response.Headers.ETag.ShouldNotBeNull();
        dto.HasApiKey.ShouldBeTrue();
        dto.ApiKeyHint.ShouldBe("1234");
        dto.ModelCount.ShouldBe(2);
        dto.ExtraHeaderNames.ShouldBe(["X-Team"]);
        (await response.Content.ReadAsStringAsync(Ct)).ShouldNotContain(Key);
        await using var db = app.CreateDbContext();
        var secret = await db.Secrets.SingleAsync(Ct);
        secret.Name.ShouldBe("PROVIDER_LOCAL_LLM_API_KEY");
        (await db.ProviderConnections.SingleAsync(Ct)).ApiKeySecretId.ShouldBe(secret.Id);

        var list = await client.GetFromJsonAsync<List<ProviderDto>>("/api/providers", Ct);
        list!.ShouldHaveSingleItem().Name.ShouldBe("Local LLM");
    }

    [Fact]
    public async Task Test_call_lists_models_sends_one_completion_and_records_the_result()
    {
        await using var mock = await MockOpenAIServer.StartAsync(ct: Ct);
        mock.State.RequiredApiKey = Key;
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();
        var (created, dto) = await CreateAsync(client, mock);

        var result = await (await client.PostAsJsonAsync($"/api/providers/{dto.Id}/test", new { modelId = "mock-chat" }, Ct))
            .Content.ReadFromJsonAsync<TestResult>(Ct);

        result!.Ok.ShouldBeTrue(result.Error);
        result.ModelsFound.ShouldBe(2);
        result.Error.ShouldBeNull();
        mock.State.ChatCallCount.ShouldBe(1);
        using var get = await client.GetAsync($"/api/providers/{dto.Id}", Ct);
        var after = (await get.Content.ReadFromJsonAsync<ProviderDto>(Ct))!;
        after.LastTestedAt.ShouldNotBeNull();
        get.Headers.ETag.ShouldBe(created.Headers.ETag); // recording a test does not change the ETag
        await using var db = app.CreateDbContext();
        var usage = await db.UsageRecords.SingleAsync(Ct);
        (usage.ModelId, usage.InputTokens, usage.OutputTokens).ShouldBe(("mock-chat", 10, 2));
    }

    [Fact]
    public async Task Failed_test_reports_the_classified_error_without_secrets()
    {
        await using var mock = await MockOpenAIServer.StartAsync(ct: Ct);
        mock.State.RequiredApiKey = "another-key";
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();
        var (_, dto) = await CreateAsync(client, mock);
        dto.ModelCount.ShouldBe(0); // discovery failed at creation; the connection still exists

        var result = (await (await client.PostAsJsonAsync($"/api/providers/{dto.Id}/test", new { }, Ct)).Content.ReadFromJsonAsync<TestResult>(Ct))!;

        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull();
        result.Error.ShouldContain("rejected the API key");
        result.Error.ShouldNotContain(Key);
        (await client.GetFromJsonAsync<ProviderDto>($"/api/providers/{dto.Id}", Ct))!.LastTestError.ShouldBe(result.Error);
    }

    [Fact]
    public async Task Update_needs_if_match_and_a_new_key_is_used_by_the_next_call()
    {
        await using var mock = await MockOpenAIServer.StartAsync(ct: Ct);
        mock.State.RequiredApiKey = Key;
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();
        var (created, dto) = await CreateAsync(client, mock);
        var ok = await client.PostAsJsonAsync($"/api/providers/{dto.Id}/test", new { modelId = "mock-chat" }, Ct);
        (await ok.Content.ReadFromJsonAsync<TestResult>(Ct))!.Ok.ShouldBeTrue();

        var body = new { name = "Renamed", kind = "OpenAICompatible", baseUrl = mock.BaseUrl.ToString(), apiKey = "sk-rotated-key-99999" };
        await (await client.PutAsJsonAsync($"/api/providers/{dto.Id}", body, Ct)).ShouldBeProblemAsync(HttpStatusCode.PreconditionRequired, "if_match_required");
        using (var stale = new HttpRequestMessage(HttpMethod.Put, $"/api/providers/{dto.Id}") { Content = JsonContent.Create(body) })
        {
            stale.Headers.IfMatch.Add(new EntityTagHeaderValue("\"99\""));
            await (await client.SendAsync(stale, Ct)).ShouldBeProblemAsync(HttpStatusCode.PreconditionFailed, "concurrency_conflict");
        }
        using var put = new HttpRequestMessage(HttpMethod.Put, $"/api/providers/{dto.Id}") { Content = JsonContent.Create(body) };
        put.Headers.IfMatch.Add(created.Headers.ETag!);
        using var updated = await client.SendAsync(put, Ct);
        updated.StatusCode.ShouldBe(HttpStatusCode.OK, await updated.Content.ReadAsStringAsync(Ct));
        var after = (await updated.Content.ReadFromJsonAsync<ProviderDto>(Ct))!;
        after.Name.ShouldBe("Renamed");
        after.ApiKeyHint.ShouldBe("9999");
        after.ExtraHeaderNames.ShouldBe(["X-Team"]); // omitted headers are kept

        mock.State.RequiredApiKey = "sk-rotated-key-99999";
        var result = (await (await client.PostAsJsonAsync($"/api/providers/{dto.Id}/test", new { modelId = "mock-chat" }, Ct)).Content.ReadFromJsonAsync<TestResult>(Ct))!;
        result.Ok.ShouldBeTrue(result.Error);
    }

    [Fact]
    public async Task Deleting_a_referenced_connection_is_refused()
    {
        await using var mock = await MockOpenAIServer.StartAsync(ct: Ct);
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();
        var (_, dto) = await CreateAsync(client, mock);
        await using (var db = app.CreateDbContext())
        {
            var agent = new Agent { Name = "Writer", Slug = "writer" };
            var version = new AgentVersion { AgentId = agent.Id, Number = 1, Config = new AgentConfig { Model = new() { Primary = new ModelRef(dto.Id, "mock-chat") } } };
            agent.CurrentVersionId = version.Id;
            db.Agents.Add(agent);
            await db.SaveChangesAsync(Ct);
            db.AgentVersions.Add(version);
            await db.SaveChangesAsync(Ct);
        }

        var problem = await (await client.DeleteAsync($"/api/providers/{dto.Id}", Ct)).ShouldBeProblemAsync(HttpStatusCode.Conflict, "in_use");
        problem.Detail.ShouldNotBeNull().ShouldContain("agent Writer");

        await using (var db = app.CreateDbContext())
        {
            await db.AgentVersions.ExecuteDeleteAsync(Ct);
            await db.Agents.ExecuteDeleteAsync(Ct);
            var workspace = await db.Workspaces.SingleAsync(Ct);
            workspace.Settings = workspace.Settings with { DefaultModel = new ModelRef(dto.Id, "mock-chat") };
            await db.SaveChangesAsync(Ct);
        }
        (await (await client.DeleteAsync($"/api/providers/{dto.Id}", Ct)).ShouldBeProblemAsync(HttpStatusCode.Conflict, "in_use"))
            .Detail.ShouldNotBeNull().ShouldContain("workspace default model");

        await using (var db = app.CreateDbContext())
        {
            var workspace = await db.Workspaces.SingleAsync(Ct);
            workspace.Settings = workspace.Settings with { DefaultModel = null };
            await db.SaveChangesAsync(Ct);
        }
        (await client.DeleteAsync($"/api/providers/{dto.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await using (var db = app.CreateDbContext())
        {
            (await db.ProviderConnections.CountAsync(Ct)).ShouldBe(0);
            (await db.Secrets.CountAsync(Ct)).ShouldBe(0);
            (await db.ModelInfos.CountAsync(Ct)).ShouldBe(0);
        }
    }

    [Fact]
    public async Task Models_can_be_listed_filtered_refreshed_and_overridden()
    {
        await using var mock = await MockOpenAIServer.StartAsync(ct: Ct);
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();
        var (_, dto) = await CreateAsync(client, mock);

        var models = await client.GetFromJsonAsync<List<ModelDto>>($"/api/models?connectionId={dto.Id}", Ct);
        models!.Select(m => m.ModelId).ShouldBe(["mock-chat", "mock-embed"]);
        (await client.GetFromJsonAsync<List<ModelDto>>("/api/models?capability=embedding", Ct))!.ShouldHaveSingleItem().ModelId.ShouldBe("mock-embed");
        await (await client.GetAsync("/api/models?capability=telepathy", Ct)).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_capability");

        // A model the server cannot list, with a slash in its ID, added manually.
        using var put = await client.PutAsJsonAsync($"/api/models/{dto.Id}/vendor/custom-model",
            new { displayName = "Custom", contextWindow = 32000, supportsTools = true, inputPricePerMTokUsd = 0.5, outputPricePerMTokUsd = 1.5 }, Ct);
        put.StatusCode.ShouldBe(HttpStatusCode.OK, await put.Content.ReadAsStringAsync(Ct));
        var custom = (await put.Content.ReadFromJsonAsync<ModelDto>(Ct))!;
        (custom.ModelId, custom.Source, custom.InputPricePerMTokUsd, custom.ContextWindow).ShouldBe(("vendor/custom-model", "Manual", 0.5m, 32000));

        using var hide = await client.PutAsJsonAsync($"/api/models/{dto.Id}/mock-embed", new { hidden = true }, Ct);
        (await hide.Content.ReadFromJsonAsync<ModelDto>(Ct))!.Hidden.ShouldBeTrue();
        (await client.GetFromJsonAsync<List<ModelDto>>($"/api/models?connectionId={dto.Id}", Ct))!.Select(m => m.ModelId)
            .ShouldBe(["mock-chat", "vendor/custom-model"]);
        (await client.GetFromJsonAsync<List<ModelDto>>($"/api/models?connectionId={dto.Id}&includeHidden=true", Ct))!.Count.ShouldBe(3);

        mock.State.Models.Remove("mock-chat");
        var refresh = await (await client.PostAsync($"/api/providers/{dto.Id}/refresh-models", null, Ct)).Content.ReadFromJsonAsync<RefreshDto>(Ct);
        refresh.ShouldBe(new RefreshDto(0, 0, 1));
        // Manual rows stay as the user set them; the vanished model is hidden, not deleted.
        (await client.GetFromJsonAsync<List<ModelDto>>($"/api/models?connectionId={dto.Id}", Ct))!.Select(m => m.ModelId).ShouldBe(["vendor/custom-model"]);
    }

    [Fact]
    public async Task Validation_rejects_bad_requests_and_the_fake_kind()
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();

        await (await client.PostAsJsonAsync("/api/providers", new { name = "Local", kind = "Ollama" }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "base_url_required");
        await (await client.PostAsJsonAsync("/api/providers", new { name = "Local", kind = "Ollama", baseUrl = "ftp://x" }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_base_url");
        await (await client.PostAsJsonAsync("/api/providers", new { name = "", kind = "OpenAI" }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "validation_failed");
        await (await client.PostAsJsonAsync("/api/providers", new { name = "Scripted", kind = "Fake" }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "provider_kind_unavailable");
        await (await client.GetAsync($"/api/providers/{Guid.NewGuid()}", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "provider_not_found");
    }

    [Fact]
    public async Task Mistral_needs_no_base_url_and_works_through_a_custom_one()
    {
        await using var mock = await MockOpenAIServer.StartAsync(ct: Ct);
        mock.State.RequiredApiKey = Key;
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();

        // A custom URL (a proxy in front of Mistral); without one the connection uses https://api.mistral.ai/v1.
        var response = await client.PostAsJsonAsync("/api/providers", new { name = "Mistral", kind = "Mistral", baseUrl = mock.BaseUrl.ToString(), apiKey = Key }, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var dto = (await response.Content.ReadFromJsonAsync<ProviderDto>(Ct))!;
        var models = (await client.GetFromJsonAsync<List<ModelDto>>($"/api/models?connectionId={dto.Id}", Ct))!;
        models.Select(m => m.ModelId).ShouldBe(["mock-chat", "mock-embed"], ignoreOrder: true);

        var result = (await (await client.PostAsJsonAsync($"/api/providers/{dto.Id}/test", new { modelId = "mock-chat" }, Ct)).Content.ReadFromJsonAsync<TestResult>(Ct))!;
        result.Ok.ShouldBeTrue(result.Error);
    }

    [Fact]
    public async Task Fake_kind_works_when_enabled()
    {
        await using var app = new OtomoAppFactory(new() { ["Otomo:Testing:EnableFakeProvider"] = "true" });
        using var client = await app.AuthenticatedClientAsync();

        var response = await client.PostAsJsonAsync("/api/providers", new { name = "Scripted", kind = "Fake" }, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var dto = (await response.Content.ReadFromJsonAsync<ProviderDto>(Ct))!;
        dto.ModelCount.ShouldBeGreaterThanOrEqualTo(2);

        var result = (await (await client.PostAsJsonAsync($"/api/providers/{dto.Id}/test", new { modelId = "echo" }, Ct)).Content.ReadFromJsonAsync<TestResult>(Ct))!;
        result.Ok.ShouldBeTrue(result.Error);
    }

    [Fact]
    public async Task Endpoints_require_authentication()
    {
        await using var app = new OtomoAppFactory();
        using var owner = await app.AuthenticatedClientAsync();
        using var anonymous = app.CreateWebClient();
        (await anonymous.GetAsync("/api/providers", Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await anonymous.GetAsync("/api/models", Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    private sealed record ProviderDto(
        Guid Id, string Name, string Kind, string? BaseUrl, bool HasApiKey, string? ApiKeyHint, List<string> ExtraHeaderNames,
        bool Enabled, DateTimeOffset? LastTestedAt, string? LastTestError, int ModelCount);

    private sealed record TestResult(bool Ok, long LatencyMs, string? Error, int ModelsFound);

    private sealed record RefreshDto(int Added, int Updated, int Removed);

    private sealed record ModelDto(
        Guid ConnectionId, string ModelId, string DisplayName, int? ContextWindow, bool SupportsTools, bool IsEmbedding,
        decimal? InputPricePerMTokUsd, string Source, bool Hidden);
}
