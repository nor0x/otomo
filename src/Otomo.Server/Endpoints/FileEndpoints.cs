using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entities;
using Otomo.Server.Hosting;

namespace Otomo.Server.Endpoints;

internal static class FileEndpoints
{
    // Types a browser may render in place. Everything else (HTML, SVG, scripts) is always a download.
    private static readonly string[] InlineTypes = ["image/png", "image/jpeg", "image/gif", "image/webp", "application/pdf", "text/plain", "audio/", "video/"];

    public static void MapFileEndpoints(this IEndpointRouteBuilder app)
    {
        var files = app.MapGroup("/api/files").WithTags("Files");
        files.MapPost("", UploadAsync)
            .DisableAntiforgery() // CSRF is covered by the X-Otomo-Client check (spec 03 §5.5).
            .WithName("Files_Upload")
            .Accepts<IFormFile>("multipart/form-data")
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .WithMetadata(new RequestSizeLimitAttribute(long.MaxValue), new RequestFormLimitsAttribute { MultipartBodyLengthLimit = long.MaxValue });
        files.MapGet("/{id:guid}", DownloadAsync)
            .WithName("Files_Get")
            .Produces(StatusCodes.Status200OK, contentType: "application/octet-stream")
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    private static async Task<Created<FileDto>> UploadAsync(
        HttpRequest request, IFileService files, IOptions<OtomoServerOptions> options, CancellationToken ct)
    {
        var maxBytes = (long)options.Value.Files.MaxUploadMb * 1024 * 1024;
        if (request.ContentLength > maxBytes + (64 * 1024))
        {
            throw TooLarge(options.Value.Files.MaxUploadMb);
        }
        if (!request.HasFormContentType)
        {
            throw new OtomoException("unsupported_media_type", "Upload files as multipart/form-data.", 415);
        }
        var form = await request.ReadFormAsync(ct);
        var file = form.Files.GetFile("file") ?? throw OtomoException.Validation("file_missing", "The form needs a 'file' field.");
        if (file.Length > maxBytes)
        {
            throw TooLarge(options.Value.Files.MaxUploadMb);
        }
        var origin = FileOrigin.ChatUpload;
        if (form.TryGetValue("origin", out var originValue) && !Enum.TryParse(originValue.ToString(), ignoreCase: true, out origin))
        {
            throw OtomoException.Validation("invalid_origin", "origin is not a known file origin.");
        }

        await using var stream = file.OpenReadStream();
        var saved = await files.CreateAsync(stream, file.FileName, file.ContentType, origin, ct);
        return TypedResults.Created($"/api/files/{saved.Id}", ToDto(saved));
    }

    private static async Task<IResult> DownloadAsync(Guid id, bool? download, HttpContext http, IFileService files, CancellationToken ct)
    {
        var (file, content) = await files.OpenAsync(id, ct);
        var headers = http.Response.Headers;
        headers.XContentTypeOptions = "nosniff";
        // Uploaded content is untrusted: never let it run as a page of this origin.
        headers.ContentSecurityPolicy = "sandbox; default-src 'none'; img-src 'self'; media-src 'self'";

        var inline = download != true && InlineTypes.Any(t => file.MimeType.StartsWith(t, StringComparison.OrdinalIgnoreCase));
        var disposition = new ContentDispositionHeaderValue(inline ? "inline" : "attachment");
        disposition.SetHttpFileName(file.FileName);
        headers.ContentDisposition = disposition.ToString();

        var etag = new EntityTagHeaderValue($"\"{file.BlobHash}\"");
        return TypedResults.Stream(content, file.MimeType, entityTag: etag, enableRangeProcessing: true);
    }

    internal static FileDto ToDto(FileObject f) => new(f.Id, f.FileName, f.MimeType, f.SizeBytes, f.Origin, f.CreatedAt);

    private static OtomoException TooLarge(int maxMb) =>
        new("file_too_large", $"Files can be at most {maxMb} MB.", 413);
}
