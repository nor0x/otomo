using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Server.Api;
using Otomo.Server.Speech;
using Otomo.Speech;

namespace Otomo.Server.Endpoints;

/// <summary>A local speech model and its download (spec 28 §5.2).</summary>
public sealed record LocalSpeechModelDto(string Id, string FileName, long SizeBytes, LocalSpeechModelState State, long DownloadedBytes, string? Error);

/// <summary>One transcription (spec 28 §5.2): <c>engine</c> is <c>local</c> or <c>hosted</c>.</summary>
public sealed record TranscriptionDto(string Text, int DurationMs, string Engine);

/// <summary>Speech to text (spec 28 §5.2): settings, local models and transcriptions.</summary>
internal static class SpeechEndpoints
{
    public static void MapSpeechEndpoints(this IEndpointRouteBuilder app)
    {
        var speech = app.MapGroup("/api/speech").WithTags("Speech");
        speech.MapGet("/settings", GetSettingsAsync).WithName("Speech_GetSettings");
        speech.MapPut("/settings", SaveSettingsAsync).WithName("Speech_SaveSettings")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status412PreconditionFailed)
            .ProducesProblem(StatusCodes.Status428PreconditionRequired);
        speech.MapGet("/models", ListModels).WithName("Speech_ListModels");
        speech.MapPost("/models/{id}/download", Download).WithName("Speech_DownloadModel")
            .Produces<LocalSpeechModelDto>(StatusCodes.Status202Accepted).ProducesProblem(StatusCodes.Status404NotFound);
        speech.MapDelete("/models/{id}", DeleteModelAsync).WithName("Speech_DeleteModel")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        speech.MapPost("/transcriptions", TranscribeAsync).WithName("Speech_Transcribe")
            .DisableAntiforgery() // CSRF is covered by the X-Otomo-Client check (spec 03 §5.5).
            .Accepts<IFormFile>("multipart/form-data")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge).ProducesProblem(StatusCodes.Status415UnsupportedMediaType)
            .ProducesProblem(StatusCodes.Status502BadGateway).ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            // The limit is checked below from Otomo:Speech:MaxAudioSeconds (spec 28 §5.1).
            .WithMetadata(new RequestSizeLimitAttribute(long.MaxValue), new RequestFormLimitsAttribute { MultipartBodyLengthLimit = long.MaxValue });
    }

    private static async Task<Ok<SpeechSettingsDto>> GetSettingsAsync(SpeechSettingsService service, HttpResponse response, CancellationToken ct)
    {
        var (workspace, dto) = await service.GetAsync(ct);
        ETags.Set(response, workspace.ConcurrencyStamp);
        return TypedResults.Ok(dto);
    }

    private static async Task<Ok<SpeechSettingsDto>> SaveSettingsAsync(
        SpeechSettingsRequest request, SpeechSettingsService service, HttpRequest http, HttpResponse response, CancellationToken ct)
    {
        var (current, _) = await service.GetAsync(ct);
        var stamp = ETags.RequireIfMatch(http, current.ConcurrencyStamp);
        var (workspace, dto) = await service.SaveAsync(request, stamp, ct);
        ETags.Set(response, workspace.ConcurrencyStamp);
        return TypedResults.Ok(dto);
    }

    private static Ok<LocalSpeechModelDto[]> ListModels(ILocalSpeechModels models) =>
        TypedResults.Ok(models.List().Select(ToDto).ToArray());

    private static Results<Ok<LocalSpeechModelDto>, Accepted<LocalSpeechModelDto>> Download(string id, ILocalSpeechModels models)
    {
        var status = models.StartDownload(id);
        return status.State == LocalSpeechModelState.Ready
            ? TypedResults.Ok(ToDto(status))
            : TypedResults.Accepted($"/api/speech/models", ToDto(status));
    }

    private static async Task<NoContent> DeleteModelAsync(
        string id, ILocalSpeechModels models, ILocalSpeechEngine engine, SpeechSettingsService service, CancellationToken ct)
    {
        var model = models.Get(id).Model;
        var settings = await service.GetSettingsAsync(ct);
        if (settings.Mode == SpeechMode.Local && settings.LocalModel == model.Id)
        {
            throw OtomoException.Conflict("speech_model_in_use", "Voice input uses this model. Choose another model or turn voice input off first.");
        }
        if (models.PathOf(model.Id) is { } path)
        {
            engine.Unload(path);
        }
        await models.DeleteAsync(model.Id, ct);
        return TypedResults.NoContent();
    }

    /// <summary>Audio and text are neither stored nor logged (spec 28 §6.4).</summary>
    private static async Task<Ok<TranscriptionDto>> TranscribeAsync(
        HttpRequest request, SpeechSettingsService service, ISpeechTranscriber transcriber, IOptions<SpeechOptions> options, CancellationToken ct)
    {
        var o = options.Value;
        if (request.ContentLength > o.MaxRequestBytes)
        {
            throw TooLong(o.MaxAudioSeconds);
        }
        if (!request.HasFormContentType)
        {
            throw new OtomoException("unsupported_media_type", "Send the recording as multipart/form-data.", 415);
        }
        var form = await request.ReadFormAsync(ct);
        var file = form.Files.GetFile("audio") ?? throw OtomoException.Validation("audio_missing", "The form needs an 'audio' field.");
        if (file.Length > o.MaxRequestBytes)
        {
            throw TooLong(o.MaxAudioSeconds);
        }
        string? language = null;
        if (form.TryGetValue("language", out var value) && !string.IsNullOrWhiteSpace(value.ToString()))
        {
            language = value.ToString().Trim();
            if (language.Length != 2 || !language.All(char.IsAsciiLetterLower))
            {
                throw OtomoException.Validation("invalid_language", "The language must be an ISO 639-1 code such as en or de.");
            }
        }
        var bytes = new byte[file.Length];
        await using (var stream = file.OpenReadStream())
        {
            await stream.ReadExactlyAsync(bytes, ct);
        }
        var audio = SpeechAudio.Parse(bytes);
        var settings = await service.GetSettingsAsync(ct);
        var transcript = await transcriber.TranscribeAsync(settings, audio, language, ct);
        return TypedResults.Ok(new TranscriptionDto(transcript.Text, (int)transcript.Duration.TotalMilliseconds, transcript.Engine));
    }

    private static LocalSpeechModelDto ToDto(LocalSpeechModelStatus status) =>
        new(status.Model.Id, status.Model.FileName, status.Model.SizeBytes, status.State, status.DownloadedBytes, status.Error);

    private static OtomoException TooLong(int maxSeconds) =>
        new("audio_too_long", $"Recordings can be at most {maxSeconds} seconds long.", 413);
}
