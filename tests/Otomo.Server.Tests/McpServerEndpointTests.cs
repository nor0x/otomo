using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Agents;
using Otomo.Persistence;
using Otomo.Server.Mcp;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>MC-01: MCP server definitions over HTTP with write-only secrets, ETags, usage checks and JSON import.</summary>
public sealed class McpServerEndpointTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(T Body, int Version)> OkAsync<T>(HttpResponseMessage response, HttpStatusCode status = HttpStatusCode.OK)
    {
        var text = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.ShouldBe(status, text);
        var version = response.Headers.ETag is { } tag ? int.Parse(tag.Tag.Trim('"'), System.Globalization.CultureInfo.InvariantCulture) : 0;
        return (JsonSerializer.Deserialize<T>(text, OtomoJson.Options)!, version);
    }

    private static async Task<string> ErrorCodeAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        response.StatusCode.ShouldBe(status, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errorCode").GetString()!;
    }

    private static Task<HttpResponseMessage> PutAsync(HttpClient client, Guid id, object body, int? version)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, $"/api/mcp-servers/{id}") { Content = JsonContent.Create(body, options: OtomoJson.Options) };
        if (version is { } v)
        {
            request.Headers.IfMatch.Add(new EntityTagHeaderValue($"\"{v}\""));
        }
        return client.SendAsync(request, Ct);
    }

    private static async Task<string> RevealAsync(OtomoAppFactory app, Guid secretId)
    {
        using var scope = app.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ISecretStore>().RevealAsync(secretId, "test", Ct);
    }

    private static async Task<int> SecretCountAsync(OtomoAppFactory app)
    {
        using var scope = app.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<OtomoDbContext>().Secrets.CountAsync(Ct);
    }

    [Fact]
    public async Task Secrets_are_write_only_and_owned_by_the_server()
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();

        var (created, version) = await OkAsync<McpServerDto>(await client.PostAsJsonAsync("/api/mcp-servers", new
        {
            name = "github",
            transport = "Stdio",
            command = "npx",
            args = new[] { "-y", "@modelcontextprotocol/server-github" },
            env = new Dictionary<string, string> { ["LOG_LEVEL"] = "info" },
            secretEnv = new Dictionary<string, object> { ["GITHUB_TOKEN"] = new { value = "ghp_supersecretvalue1234" } },
        }, OtomoJson.Options, Ct), HttpStatusCode.Created);
        (created.Name, created.Transport, created.Command, created.Status, created.ToolCount).ShouldBe(("github", McpTransport.Stdio, "npx", "unknown", 0));
        created.Env.ShouldContainKeyAndValue("LOG_LEVEL", "info");
        var secret = created.SecretEnv.ShouldHaveSingleItem();
        (secret.Name, secret.Hint).ShouldBe(("GITHUB_TOKEN", "1234"));
        (await RevealAsync(app, secret.SecretId)).ShouldBe("ghp_supersecretvalue1234");

        // No response ever contains the value.
        (await client.GetStringAsync("/api/mcp-servers", Ct)).ShouldNotContain("supersecret");
        (await client.GetStringAsync($"/api/mcp-servers/{created.Id}", Ct)).ShouldNotContain("supersecret");

        // ETags: missing → 428, stale → 412.
        var keep = new
        {
            name = "github",
            transport = "Stdio",
            command = "npx",
            args = new[] { "-y", "@modelcontextprotocol/server-github" },
            secretEnv = new Dictionary<string, object> { ["GITHUB_TOKEN"] = new { } },
        };
        (await ErrorCodeAsync(await PutAsync(client, created.Id, keep, null), HttpStatusCode.PreconditionRequired)).ShouldNotBeNullOrEmpty();
        (await PutAsync(client, created.Id, keep, version + 5)).StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);

        // {} keeps the secret; a new value updates the same secret.
        var (kept, v2) = await OkAsync<McpServerDto>(await PutAsync(client, created.Id, keep, version));
        kept.SecretEnv.ShouldHaveSingleItem().SecretId.ShouldBe(secret.SecretId);
        kept.Env.ShouldBeEmpty();
        var (updated, v3) = await OkAsync<McpServerDto>(await PutAsync(client, created.Id, new
        {
            name = "github",
            transport = "Stdio",
            command = "npx",
            args = new[] { "-y", "@modelcontextprotocol/server-github" },
            secretEnv = new Dictionary<string, object> { ["GITHUB_TOKEN"] = new { value = "ghp_rotatedvalue98765" } },
        }, v2));
        updated.SecretEnv.ShouldHaveSingleItem().SecretId.ShouldBe(secret.SecretId);
        (await RevealAsync(app, secret.SecretId)).ShouldBe("ghp_rotatedvalue98765");

        // Leaving the key out removes it and deletes the secret the server owned.
        var before = await SecretCountAsync(app);
        var (removed, _) = await OkAsync<McpServerDto>(await PutAsync(client, created.Id, new { name = "github", transport = "Stdio", command = "npx" }, v3));
        removed.SecretEnv.ShouldBeEmpty();
        (await SecretCountAsync(app)).ShouldBe(before - 1);
    }

    [Fact]
    public async Task Http_servers_take_headers_and_a_bearer_token()
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();
        var (server, version) = await OkAsync<McpServerDto>(await client.PostAsJsonAsync("/api/mcp-servers", new
        {
            name = "remote",
            transport = "Http",
            url = "http://127.0.0.1:9/mcp",
            headers = new Dictionary<string, string> { ["X-Team"] = "blue" },
            secretHeaders = new Dictionary<string, object> { ["X-Api-Key"] = new { value = "key-abcdefghijkl" } },
            auth = "Bearer",
            bearerToken = new { value = "bearer-token-0123456789" },
            defaultApproval = "AlwaysAsk",
        }, OtomoJson.Options, Ct), HttpStatusCode.Created);
        (server.Url, server.Auth, server.HasBearerToken, server.DefaultApproval).ShouldBe(("http://127.0.0.1:9/mcp", McpAuth.Bearer, true, ToolApprovalOverride.AlwaysAsk));
        server.Headers.ShouldContainKeyAndValue("X-Team", "blue");
        server.SecretHeaders.ShouldHaveSingleItem().Name.ShouldBe("X-Api-Key"); // the bearer token is not listed as a header
        (await client.GetStringAsync($"/api/mcp-servers/{server.Id}", Ct)).ShouldNotContain("bearer-token");

        using (var scope = app.Services.CreateScope())
        {
            var entity = await scope.ServiceProvider.GetRequiredService<OtomoDbContext>().McpServers.SingleAsync(s => s.Id == server.Id, Ct);
            (await RevealAsync(app, entity.SecretHeaders[McpServerService.BearerHeader])).ShouldBe("bearer-token-0123456789");
        }

        // Bearer needs a token; switching to None drops it.
        (await ErrorCodeAsync(await client.PostAsJsonAsync("/api/mcp-servers", new { name = "nobearer", transport = "Http", url = "https://x.example/mcp", auth = "Bearer" }, OtomoJson.Options, Ct),
            HttpStatusCode.BadRequest)).ShouldBe("secret_required");
        var (plain, _) = await OkAsync<McpServerDto>(await PutAsync(client, server.Id, new { name = "remote", transport = "Http", url = "http://127.0.0.1:9/mcp" }, version));
        (plain.HasBearerToken, plain.SecretHeaders.Count).ShouldBe((false, 0));
    }

    [Theory]
    [InlineData("""{ "name": "bad name", "transport": "Stdio", "command": "x" }""", "invalid_name")]
    [InlineData("""{ "name": "mcp__x", "transport": "Stdio" }""", "command_required")]
    [InlineData("""{ "name": "s", "transport": "Stdio", "command": "x", "auth": "Bearer" }""", "invalid_auth")]
    [InlineData("""{ "name": "s", "transport": "Stdio", "command": "x", "env": { "BAD-NAME": "1" } }""", "invalid_name")]
    [InlineData("""{ "name": "h", "transport": "Http", "url": "ftp://x.example" }""", "invalid_url")]
    [InlineData("""{ "name": "h", "transport": "Http", "url": "https://user:pw@x.example/mcp" }""", "invalid_url")]
    [InlineData("""{ "name": "h", "transport": "Http", "url": "https://x.example/mcp", "headers": { "Mcp-Session-Id": "1" } }""", "invalid_header")]
    [InlineData("""{ "name": "h", "transport": "Http", "url": "https://x.example/mcp", "auth": "Bearer", "bearerToken": { "value": "t" }, "headers": { "Authorization": "x" } }""", "invalid_header")]
    [InlineData("""{ "name": "h", "transport": "Http", "url": "https://x.example/mcp", "secretHeaders": { "X-Key": { "secretId": "01900000-0000-7000-8000-00000000dead" } } }""", "secret_not_found")]
    public async Task Invalid_definitions_are_rejected(string json, string errorCode)
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();
        var response = await client.PostAsync("/api/mcp-servers", new StringContent(json, System.Text.Encoding.UTF8, "application/json"), Ct);
        (await ErrorCodeAsync(response, HttpStatusCode.BadRequest)).ShouldBe(errorCode);
    }

    [Fact]
    public async Task Names_are_unique_and_bound_servers_cannot_be_deleted()
    {
        await using var app = SandboxTestApp.Create();
        using var client = await app.AuthenticatedClientAsync();
        await RuntimeTestApp.AddConnectionAsync(app);
        var body = new { name = "fs", transport = "Stdio", command = "node", secretEnv = new Dictionary<string, object> { ["API_TOKEN"] = new { value = "token-value-123456" } } };
        var (server, _) = await OkAsync<McpServerDto>(await client.PostAsJsonAsync("/api/mcp-servers", body, OtomoJson.Options, Ct), HttpStatusCode.Created);
        (await ErrorCodeAsync(await client.PostAsJsonAsync("/api/mcp-servers", body, OtomoJson.Options, Ct), HttpStatusCode.Conflict)).ShouldBe("already_exists");

        var agentId = await RuntimeTestApp.CreateAgentAsync(client, SandboxTestApp.SandboxConfig() with { McpServers = [new McpBinding(server.Id)] }, "Coder");
        var (bound, _) = await OkAsync<McpServerDto>(await client.GetAsync($"/api/mcp-servers/{server.Id}", Ct));
        bound.UsedBy.ShouldBe(["Coder"]);
        (await ErrorCodeAsync(await client.DeleteAsync($"/api/mcp-servers/{server.Id}", Ct), HttpStatusCode.Conflict)).ShouldBe("in_use");

        (await client.PostAsync($"/api/agents/{agentId}/archive", null, Ct)).EnsureSuccessStatusCode();
        (await client.DeleteAsync($"/api/agents/{agentId}", Ct)).EnsureSuccessStatusCode();
        var before = await SecretCountAsync(app);
        (await client.DeleteAsync($"/api/mcp-servers/{server.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await SecretCountAsync(app)).ShouldBe(before - 1);
        (await client.GetAsync($"/api/mcp-servers/{server.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Desktop_app_json_is_imported_with_secrets_split_out()
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();
        const string json = """
        {
          "mcpServers": {
            "github": {
              "command": "npx",
              "args": ["-y", "@modelcontextprotocol/server-github"],
              "env": { "GITHUB_PERSONAL_ACCESS_TOKEN": "ghp_importedsecret0001", "LOG_LEVEL": "debug" }
            },
            "remote docs": {
              "url": "http://127.0.0.1:9/docs",
              "headers": { "Authorization": "Bearer imported-bearer-0002", "X-Region": "eu" }
            },
            "vars": { "command": "uvx", "args": ["mcp-server-fetch"], "env": { "API_KEY": "${input:key}" } },
            "broken": { "args": [] },
            "notanobject": 5
          }
        }
        """;
        var (result, _) = await OkAsync<McpImportResult>(await client.PostAsJsonAsync("/api/mcp-servers/import", new { json }, OtomoJson.Options, Ct));
        result.Created.Select(s => s.Name).ShouldBe(["github", "remote-docs", "vars"]);

        var github = result.Created[0];
        (github.Transport, github.Command).ShouldBe((McpTransport.Stdio, "npx"));
        github.Env.ShouldBe(new Dictionary<string, string> { ["LOG_LEVEL"] = "debug" });
        github.SecretEnv.ShouldHaveSingleItem().Name.ShouldBe("GITHUB_PERSONAL_ACCESS_TOKEN");

        var remote = result.Created[1];
        (remote.Transport, remote.Auth, remote.HasBearerToken).ShouldBe((McpTransport.Http, McpAuth.Bearer, true));
        remote.Headers.ShouldBe(new Dictionary<string, string> { ["X-Region"] = "eu" });

        result.Created[2].Env.ShouldBeEmpty();
        result.Warnings.ShouldContain(w => w.StartsWith("remote docs: imported as 'remote-docs'", StringComparison.Ordinal));
        result.Warnings.ShouldContain(w => w.StartsWith("vars: API_KEY", StringComparison.Ordinal));
        result.Warnings.ShouldContain(w => w.StartsWith("broken:", StringComparison.Ordinal));
        result.Warnings.ShouldContain(w => w.StartsWith("notanobject:", StringComparison.Ordinal));

        var text = await client.GetStringAsync("/api/mcp-servers", Ct);
        text.ShouldNotContain("importedsecret");
        text.ShouldNotContain("imported-bearer");

        // Importing again makes new names instead of failing.
        var (again, _) = await OkAsync<McpImportResult>(await client.PostAsJsonAsync("/api/mcp-servers/import", new { json = """{ "github": { "command": "npx" } }""" }, OtomoJson.Options, Ct));
        again.Created.ShouldHaveSingleItem().Name.ShouldBe("github-2");
        (await ErrorCodeAsync(await client.PostAsJsonAsync("/api/mcp-servers/import", new { json = "{ nope" }, OtomoJson.Options, Ct), HttpStatusCode.BadRequest)).ShouldBe("invalid_json");
    }
}
