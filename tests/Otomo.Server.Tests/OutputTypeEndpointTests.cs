using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Outputs;
using Otomo.Server.Endpoints;
using Otomo.Server.Outputs;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>OT-01: output types over HTTP — seeded built-ins (read-only), CRUD with ETags, copy, templates, usage checks.</summary>
public sealed class OutputTypeEndpointTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static async Task<(OutputTypeDto Type, int Version)> CreateAsync(HttpClient client, object body)
    {
        var response = await client.PostAsJsonAsync("/api/output-types", body, OtomoJson.Options, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await ReadAsync(response), Stamp(response));
    }

    internal static async Task<OutputTypeDto> ReadAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<OutputTypeDto>(OtomoJson.Options, Ct))!;

    internal static int Stamp(HttpResponseMessage response) => int.Parse(response.Headers.ETag!.Tag.Trim('"'), System.Globalization.CultureInfo.InvariantCulture);

    private static HttpRequestMessage WithEtag(HttpMethod method, string url, int version, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(method, url) { Content = content };
        request.Headers.IfMatch.Add(new EntityTagHeaderValue($"\"{version}\""));
        return request;
    }

    internal static MultipartFormDataContent ZipForm(byte[] zip, string name = "template.zip")
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(zip);
        file.Headers.ContentType = new("application/zip");
        form.Add(file, "file", name);
        return form;
    }

    internal static byte[] Zip(params (string Path, string Content)[] files)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in files)
            {
                using var stream = zip.CreateEntry(path).Open();
                stream.Write(Encoding.UTF8.GetBytes(content));
            }
        }
        return buffer.ToArray();
    }

    [Fact]
    public async Task Built_in_output_types_are_seeded_and_read_only()
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();

        var types = (await client.GetFromJsonAsync<List<OutputTypeDto>>("/api/output-types", OtomoJson.Options, Ct))!;
        types.Where(t => t.IsBuiltIn).Select(t => t.Name).ShouldBe(
            ["Chart", "Code project", "Excel workbook", "HTML page", "Interactive UI", "Markdown document", "PDF report", "PowerPoint deck", "Structured JSON", "Word document"]);
        foreach (var builtIn in BuiltInOutputTypes.All)
        {
            var type = types.Single(t => t.Id == builtIn.Id);
            (type.Kind, type.Contract, type.Validation.Delivery).ShouldBe((builtIn.Kind, builtIn.Contract, builtIn.Validation.Delivery));
        }
        var docx = types.Single(t => t.Id == WellKnownIds.BuiltInOutputTypes["docx"]);
        docx.SkillId.ShouldBe(WellKnownIds.BuiltInSkills["docx"]);
        docx.Validation.AllowedMimeTypes.ShouldBe([OutputKinds.MimeTypeOf(OutputKind.Docx)!]);
        types.Single(t => t.Name == "Markdown document").Validation.Delivery.ShouldBe(OutputDelivery.Message);

        var get = await client.GetAsync($"/api/output-types/{docx.Id}", Ct);
        var version = Stamp(get);
        var update = await client.SendAsync(WithEtag(HttpMethod.Put, $"/api/output-types/{docx.Id}", version,
            JsonContent.Create(new { name = "Mine", kind = "Docx" })), Ct);
        await update.ShouldBeProblemAsync(HttpStatusCode.Conflict, "output_type_read_only");
        await (await client.DeleteAsync($"/api/output-types/{docx.Id}", Ct)).ShouldBeProblemAsync(HttpStatusCode.Conflict, "output_type_read_only");
        var template = await client.SendAsync(WithEtag(HttpMethod.Post, $"/api/output-types/{docx.Id}/template", version, ZipForm(Zip(("a.txt", "x")))), Ct);
        await template.ShouldBeProblemAsync(HttpStatusCode.Conflict, "output_type_read_only");

        var meta = await client.GetFromJsonAsync<JsonElement>("/api/meta", Ct);
        meta.GetProperty("features").GetProperty("outputTypes").GetString().ShouldBe("available");
    }

    [Fact]
    public async Task Custom_types_are_created_edited_with_etags_and_validated()
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();

        var schema = """{ "type": "object", "required": ["title"], "properties": { "title": { "type": "string" } } }""";
        var (type, version) = await CreateAsync(client, new
        {
            name = "Release notes",
            kind = "Json",
            contract = "Summarize the release.",
            jsonSchema = schema,
            validation = new { delivery = "Message", validateJsonSchema = true, maxRetries = 1, allowedMimeTypes = new[] { "Application/JSON " } },
        });
        (type.IsBuiltIn, type.Slug, type.Validation.MaxRetries).ShouldBe((false, "release-notes", 1));
        type.Validation.AllowedMimeTypes.ShouldBe(["application/json"]);

        var put = await client.SendAsync(WithEtag(HttpMethod.Put, $"/api/output-types/{type.Id}", version,
            JsonContent.Create(new { name = "Release notes v2", kind = "Json", jsonSchema = schema, validation = new { delivery = "Message", validateJsonSchema = true } })), Ct);
        put.StatusCode.ShouldBe(HttpStatusCode.OK, await put.Content.ReadAsStringAsync(Ct));
        (await ReadAsync(put)).Name.ShouldBe("Release notes v2");
        var stale = await client.SendAsync(WithEtag(HttpMethod.Put, $"/api/output-types/{type.Id}", version,
            JsonContent.Create(new { name = "Stale", kind = "Json" })), Ct);
        await stale.ShouldBeProblemAsync(HttpStatusCode.PreconditionFailed, "concurrency_conflict");
        var noEtag = await client.PutAsJsonAsync($"/api/output-types/{type.Id}", new { name = "x", kind = "Json" }, Ct);
        await noEtag.ShouldBeProblemAsync(HttpStatusCode.PreconditionRequired, "if_match_required");

        // Validation errors.
        await (await client.PostAsJsonAsync("/api/output-types", new { name = "Bad schema", kind = "Json", jsonSchema = "{ nope" }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_json_schema");
        await (await client.PostAsJsonAsync("/api/output-types", new { name = "No schema", kind = "Json", validation = new { delivery = "Message", validateJsonSchema = true } }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "json_schema_required");
        await (await client.PostAsJsonAsync("/api/output-types", new { name = "Docx in a message", kind = "Docx", validation = new { delivery = "Message" } }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_delivery");
        await (await client.PostAsJsonAsync("/api/output-types", new { name = "Retries", kind = "Markdown", validation = new { delivery = "Message", maxRetries = 9 } }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_max_retries");
        await (await client.PostAsJsonAsync("/api/output-types", new { name = "Mime", kind = "Custom", validation = new { allowedMimeTypes = new[] { "not a type" } } }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_mime_types");
        await (await client.PostAsJsonAsync("/api/output-types", new { name = "chart", kind = "Chart" }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.Conflict, "already_exists");
        await (await client.PostAsJsonAsync("/api/output-types", new { name = "Skill", kind = "Custom", skillId = Guid.CreateVersion7() }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "skill_not_found");

        // Defaults: delivery follows the kind.
        var (docx, _) = await CreateAsync(client, new { name = "Status report", kind = "Docx" });
        docx.Validation.Delivery.ShouldBe(OutputDelivery.Artifact);
        var (markdown, _) = await CreateAsync(client, new { name = "Memo", kind = "Markdown" });
        markdown.Validation.Delivery.ShouldBe(OutputDelivery.Message);
    }

    [Fact]
    public async Task Copy_makes_an_editable_custom_type()
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();
        var docxId = WellKnownIds.BuiltInOutputTypes["docx"];

        var first = await client.PostAsJsonAsync($"/api/output-types/{docxId}/copy", new { }, Ct);
        first.StatusCode.ShouldBe(HttpStatusCode.Created, await first.Content.ReadAsStringAsync(Ct));
        var copy = await ReadAsync(first);
        (copy.Name, copy.IsBuiltIn, copy.Kind, copy.SkillId).ShouldBe(("Word document (copy)", false, OutputKind.Docx, WellKnownIds.BuiltInSkills["docx"]));
        var second = await ReadAsync(await client.PostAsJsonAsync($"/api/output-types/{docxId}/copy", new { }, Ct));
        second.Name.ShouldBe("Word document (copy 2)");
        var named = await ReadAsync(await client.PostAsJsonAsync($"/api/output-types/{docxId}/copy", new { name = "Weekly status report" }, Ct));
        (named.Name, named.Slug).ShouldBe(("Weekly status report", "weekly-status-report"));

        var put = await client.SendAsync(WithEtag(HttpMethod.Put, $"/api/output-types/{copy.Id}", Stamp(await client.GetAsync($"/api/output-types/{copy.Id}", Ct)),
            JsonContent.Create(new { name = copy.Name, kind = "Docx", contract = "Use the company template." })), Ct);
        put.StatusCode.ShouldBe(HttpStatusCode.OK, await put.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Templates_are_validated_like_skill_archives()
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();
        var (type, version) = await CreateAsync(client, new { name = "Svelte app", kind = "Code", contract = "Start from {{template.path}}." });

        async Task<HttpResponseMessage> UploadAsync(byte[] zip) =>
            await client.SendAsync(WithEtag(HttpMethod.Post, $"/api/output-types/{type.Id}/template", version, ZipForm(zip)), Ct);

        await (await UploadAsync(Zip(("../escape.txt", "x")))).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_template");
        await (await UploadAsync(Zip(("/etc/passwd", "x")))).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_template");
        await (await UploadAsync(Encoding.UTF8.GetBytes("not a zip"))).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_template");
        await (await UploadAsync(Zip([.. Enumerable.Range(0, TemplateArchive.MaxFiles + 1).Select(i => ($"f{i}.txt", "x"))])))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_template");
        await (await UploadAsync(SymlinkZip())).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_template");

        // A zipped folder: the top-level folder is stripped.
        var ok = await UploadAsync(Zip(("starter/package.json", "{}"), ("starter/src/App.svelte", "<h1>hi</h1>")));
        ok.StatusCode.ShouldBe(HttpStatusCode.OK, await ok.Content.ReadAsStringAsync(Ct));
        var withTemplate = await ReadAsync(ok);
        withTemplate.Template.ShouldNotBeNull();
        withTemplate.Template.Path.ShouldBe("~/.otomo/templates/svelte-app");
        withTemplate.Template.FileName.ShouldBe("template.zip");
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<OutputTypeService>();
            var files = await service.ReadTemplateAsync(withTemplate.Template.FileId, Ct);
            files.Keys.ShouldBe(["package.json", "src/App.svelte"]);
        }

        var removed = await client.SendAsync(WithEtag(HttpMethod.Delete, $"/api/output-types/{type.Id}/template", Stamp(ok)), Ct);
        removed.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await ReadAsync(removed)).Template.ShouldBeNull();
    }

    [Fact]
    public async Task Delete_is_refused_while_an_agent_uses_the_type()
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();
        var (type, _) = await CreateAsync(client, new { name = "Memo", kind = "Markdown" });
        var (_, agent) = await AgentEndpointTests.CreateAsync(client, new { name = "Writer", config = new AgentConfig { OutputTypeId = type.Id } });

        var listed = (await client.GetFromJsonAsync<List<OutputTypeDto>>("/api/output-types", OtomoJson.Options, Ct))!.Single(t => t.Id == type.Id);
        listed.UsedBy.ShouldBe(["Writer"]);
        var problem = await (await client.DeleteAsync($"/api/output-types/{type.Id}", Ct)).ShouldBeProblemAsync(HttpStatusCode.Conflict, "in_use");
        problem.Detail.ShouldNotBeNull().ShouldContain("Writer");

        (await client.PostAsync($"/api/agents/{agent.Id}/archive", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.DeleteAsync($"/api/agents/{agent.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.DeleteAsync($"/api/output-types/{type.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.GetAsync($"/api/output-types/{type.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Agent_packages_bring_their_custom_output_type()
    {
        byte[] package;
        await using (var source = new OtomoAppFactory())
        {
            using var client = await source.AuthenticatedClientAsync();
            var (type, _) = await CreateAsync(client, new
            {
                name = "Release notes",
                kind = "Json",
                contract = "Summarize the release.",
                jsonSchema = """{ "type": "object" }""",
                validation = new { delivery = "Message", validateJsonSchema = true },
            });
            var (_, agent) = await AgentEndpointTests.CreateAsync(client, new { name = "Notes", config = new AgentConfig { OutputTypeId = type.Id } });
            package = await client.GetByteArrayAsync($"/api/agents/{agent.Id}/export", Ct);
        }

        await using var target = new OtomoAppFactory();
        using var targetClient = await target.AuthenticatedClientAsync();
        using var form = new MultipartFormDataContent { { new ByteArrayContent(package), "package", "notes.zip" } };
        var response = await targetClient.PostAsync("/api/agents/import", form, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        var result = (await response.Content.ReadFromJsonAsync<ImportAgentResultDto>(OtomoJson.Options, Ct))!;
        result.Warnings.ShouldContain("Output type 'Release notes' was imported from the package.");
        var imported = (await targetClient.GetFromJsonAsync<List<OutputTypeDto>>("/api/output-types", OtomoJson.Options, Ct))!.Single(t => t.Name == "Release notes");
        (imported.Kind, imported.Contract, imported.Validation.ValidateJsonSchema).ShouldBe((OutputKind.Json, "Summarize the release.", true));
        imported.UsedBy.ShouldBe(["Notes"]);
    }

    [Fact]
    public async Task The_contract_preview_renders_a_draft_like_the_context_builder_and_stores_nothing()
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();

        var schema = """{ "type": "object", "required": ["summary"] }""";
        var draft = new
        {
            type = new { name = "Release notes", kind = "Json", contract = "Summarize {{template.path}}.", jsonSchema = schema, validation = new { delivery = "Message", validateJsonSchema = true } },
        };
        var response = await client.PostAsJsonAsync("/api/output-types/contract-preview", draft, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var preview = (await response.Content.ReadFromJsonAsync<OutputContractPreviewDto>(OtomoJson.Options, Ct))!;
        var expected = Otomo.Runtime.Outputs.OutputContract.Render(new Otomo.Core.Entities.OutputType
        {
            Name = "Release notes",
            Kind = OutputKind.Json,
            Contract = "Summarize {{template.path}}.",
            JsonSchema = schema,
            Validation = new OutputValidation { Delivery = OutputDelivery.Message, ValidateJsonSchema = true },
        });
        preview.Text.ShouldBe(expected);
        preview.Text.ShouldContain("Summarize (no template).");
        preview.Text.ShouldContain(schema);
        (await client.GetFromJsonAsync<List<OutputTypeDto>>("/api/output-types", OtomoJson.Options, Ct))!.ShouldNotContain(t => t.Name == "Release notes");

        // A stored type with a template: the template's folder is filled in.
        var (type, version) = await CreateAsync(client, new { name = "Site", kind = "Html", contract = "Start from {{template.path}}." });
        (await client.SendAsync(WithEtag(HttpMethod.Post, $"/api/output-types/{type.Id}/template", version, ZipForm(Zip(("index.html", "<p>x</p>")))), Ct))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        var stored = await client.PostAsJsonAsync("/api/output-types/contract-preview",
            new { outputTypeId = type.Id, type = new { name = "Site", kind = "Html", contract = "Start from {{template.path}}." } }, Ct);
        var text = (await stored.Content.ReadFromJsonAsync<OutputContractPreviewDto>(OtomoJson.Options, Ct))!.Text;
        text.ShouldContain($"Start from {type.Template?.Path ?? OutputTemplates.Folder(type.Slug)}.");
        text.ShouldContain("call publish_artifact with kind \"html\"");

        await (await client.PostAsJsonAsync("/api/output-types/contract-preview", new { outputTypeId = Guid.CreateVersion7(), type = new { name = "x", kind = "Markdown" } }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.NotFound, "output_type_not_found");
    }

    private static byte[] SymlinkZip()
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("link");
            entry.ExternalAttributes = 0xA1FF << 16;
            using var stream = entry.Open();
            stream.Write("/etc/passwd"u8);
        }
        return buffer.ToArray();
    }
}
