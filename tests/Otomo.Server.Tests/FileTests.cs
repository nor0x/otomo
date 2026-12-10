using System.Net;
using System.Net.Http.Headers;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>API-09: upload, download with Range, size limit, safe headers.</summary>
public sealed class FileTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static MultipartFormDataContent Form(byte[] bytes, string name, string mime)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue(mime);
        return new MultipartFormDataContent { { content, "file", name } };
    }

    [Fact]
    public async Task Upload_and_download_round_trip_with_range()
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();
        var bytes = "hello, otomo files"u8.ToArray();

        var upload = await client.PostAsync("/api/files", Form(bytes, "notes.txt", "text/plain"), Ct);
        upload.StatusCode.ShouldBe(HttpStatusCode.Created, await upload.Content.ReadAsStringAsync(Ct));
        var file = (await upload.Content.ReadFromJsonAsync<FileResponse>(Ct))!;
        file.SizeBytes.ShouldBe(bytes.Length);
        file.FileName.ShouldBe("notes.txt");

        var download = await client.GetAsync($"/api/files/{file.Id}", Ct);
        (await download.Content.ReadAsByteArrayAsync(Ct)).ShouldBe(bytes);
        download.Headers.GetValues("X-Content-Type-Options").ShouldContain("nosniff");
        download.Content.Headers.ContentDisposition!.DispositionType.ShouldBe("inline");

        using var range = new HttpRequestMessage(HttpMethod.Get, $"/api/files/{file.Id}");
        range.Headers.Range = new RangeHeaderValue(0, 4);
        var partial = await client.SendAsync(range, Ct);
        partial.StatusCode.ShouldBe(HttpStatusCode.PartialContent);
        (await partial.Content.ReadAsStringAsync(Ct)).ShouldBe("hello");
    }

    [Fact]
    public async Task Html_is_always_a_download()
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();
        var upload = await client.PostAsync("/api/files", Form("<script>alert(1)</script>"u8.ToArray(), "x.html", "text/html"), Ct);
        var file = (await upload.Content.ReadFromJsonAsync<FileResponse>(Ct))!;
        var download = await client.GetAsync($"/api/files/{file.Id}", Ct);
        download.Content.Headers.ContentDisposition!.DispositionType.ShouldBe("attachment");
        download.Headers.GetValues("Content-Security-Policy").Single().ShouldStartWith("sandbox");
    }

    [Fact]
    public async Task Too_large_upload_is_rejected()
    {
        await using var app = new OtomoAppFactory(new() { ["Otomo:Files:MaxUploadMb"] = "1" });
        using var client = await app.AuthenticatedClientAsync();
        var upload = await client.PostAsync("/api/files", Form(new byte[(1024 * 1024) + 1], "big.bin", "application/octet-stream"), Ct);
        await upload.ShouldBeProblemAsync(HttpStatusCode.RequestEntityTooLarge, "file_too_large");
    }

    [Fact]
    public async Task Unknown_file_is_not_found_and_anonymous_is_unauthorized()
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();
        (await client.GetAsync($"/api/files/{Guid.NewGuid()}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        using var anonymous = app.CreateWebClient();
        await (await anonymous.GetAsync($"/api/files/{Guid.NewGuid()}", Ct)).ShouldBeProblemAsync(HttpStatusCode.Unauthorized, "unauthenticated");
    }
}

public sealed record FileResponse(Guid Id, string FileName, string MimeType, long SizeBytes, string Origin, DateTimeOffset CreatedAt);
