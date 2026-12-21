using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Otomo.Core;
using Otomo.Server.Endpoints;
using Otomo.Server.Speech;
using Otomo.Speech;
using Otomo.TestKit;
using Serilog.Core;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>Speech to text (spec 28): settings and readiness (SP-02), local models (SP-04) and transcriptions (SP-06).</summary>
public sealed class SpeechEndpointTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly byte[] OneSecond = SpeechAudio.Encode(new short[16_000]);

    private sealed record Server(OtomoAppFactory App, HttpClient Client, FakeLocalSpeechEngine Engine) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.DisposeAsync();
        }
    }

    private static async Task<Server> StartAsync(Dictionary<string, string?>? settings = null, CollectingSink? sink = null)
    {
        var engine = new FakeLocalSpeechEngine();
        var all = new Dictionary<string, string?> { ["Otomo:Testing:EnableFakeProvider"] = "true" };
        foreach (var (key, value) in settings ?? [])
        {
            all[key] = value;
        }
        var app = new OtomoAppFactory(all)
        {
            ExtraServices = services =>
            {
                services.RemoveAll<ILocalSpeechEngine>();
                services.AddSingleton<ILocalSpeechEngine>(engine);
                if (sink is not null)
                {
                    services.AddSingleton<ILogEventSink>(sink);
                }
            },
        };
        return new Server(app, await app.AuthenticatedClientAsync(), engine);
    }

    private static async Task<(SpeechSettingsDto Dto, int Stamp)> GetAsync(HttpClient client)
    {
        var response = await client.GetAsync("/api/speech/settings", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return ((await response.Content.ReadFromJsonAsync<SpeechSettingsDto>(OtomoJson.Options, Ct))!, OutputTypeEndpointTests.Stamp(response));
    }

    private static async Task<HttpResponseMessage> PutAsync(HttpClient client, object body, int? stamp = null)
    {
        stamp ??= (await GetAsync(client)).Stamp;
        var request = new HttpRequestMessage(HttpMethod.Put, "/api/speech/settings") { Content = JsonContent.Create(body, options: OtomoJson.Options) };
        if (stamp != -1)
        {
            request.Headers.IfMatch.Add(new EntityTagHeaderValue($"\"{stamp}\""));
        }
        return await client.SendAsync(request, Ct);
    }

    private static async Task<SpeechSettingsDto> SaveAsync(HttpClient client, object body)
    {
        var response = await PutAsync(client, body);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<SpeechSettingsDto>(OtomoJson.Options, Ct))!;
    }

    private static async Task<Guid> AddConnectionAsync(HttpClient client, string kind, string name = "Speech")
    {
        var response = await client.PostAsJsonAsync("/api/providers", new { name, kind, apiKey = kind == "Fake" ? null : "sk-test-1234567890" }, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<IdOnly>(OtomoJson.Options, Ct))!.Id;
    }

    private sealed record IdOnly(Guid Id);

    /// <summary>A model file of the catalog's size counts as downloaded (spec 28 §4.3); a sparse file is enough.</summary>
    private static void PlaceModel(OtomoAppFactory app, string id)
    {
        var model = LocalSpeechModelCatalog.BuiltIn.Find(id)!;
        var folder = Path.Combine(app.DataDir, "speech", "models");
        Directory.CreateDirectory(folder);
        using var file = File.Create(Path.Combine(folder, model.FileName));
        file.SetLength(model.SizeBytes);
    }

    private static Task<HttpResponseMessage> TranscribeAsync(HttpClient client, byte[] wav, string? language = null)
    {
        var form = new MultipartFormDataContent();
        var audio = new ByteArrayContent(wav);
        audio.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(audio, "audio", "recording.wav");
        if (language is not null)
        {
            form.Add(new StringContent(language), "language");
        }
        return client.PostAsync("/api/speech/transcriptions", form, Ct);
    }

    private static async Task<TranscriptionDto> TranscriptOfAsync(HttpClient client, byte[] wav, string? language = null)
    {
        var response = await TranscribeAsync(client, wav, language);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<TranscriptionDto>(OtomoJson.Options, Ct))!;
    }

    // SP-02

    [Fact]
    public async Task Speech_is_off_by_default_and_saved_with_the_workspace_etag()
    {
        await using var s = await StartAsync();
        var (initial, stamp) = await GetAsync(s.Client);
        (initial.Mode, initial.LocalModel, initial.Ready, initial.NotReadyReason).ShouldBe((SpeechMode.Off, "base", false, "speech_off"));
        initial.LocalAvailable.ShouldBeTrue();
        initial.MaxAudioSeconds.ShouldBe(300);

        (await PutAsync(s.Client, new { mode = "Local", localModel = "small" }, -1)).StatusCode.ShouldBe((HttpStatusCode)428);
        var saved = await PutAsync(s.Client, new { mode = "Local", localModel = "small", language = "de" }, stamp);
        saved.StatusCode.ShouldBe(HttpStatusCode.OK);
        var (after, newStamp) = await GetAsync(s.Client);
        (after.Mode, after.LocalModel, after.Language).ShouldBe((SpeechMode.Local, "small", "de"));
        newStamp.ShouldNotBe(stamp);
        await (await PutAsync(s.Client, new { mode = "Off" }, stamp)).ShouldBeProblemAsync(HttpStatusCode.PreconditionFailed, "concurrency_conflict");
    }

    [Fact]
    public async Task Settings_are_validated()
    {
        await using var s = await StartAsync();
        var anthropic = await AddConnectionAsync(s.Client, "Anthropic", "Claude");
        await (await PutAsync(s.Client, new { mode = "Local", localModel = "huge" })).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "speech_model_unknown");
        await (await PutAsync(s.Client, new { mode = "Local", language = "German" })).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_language");
        await (await PutAsync(s.Client, new { mode = "Hosted" })).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "speech_model_missing");
        await (await PutAsync(s.Client, new { mode = "Hosted", hostedModel = new { connectionId = anthropic, modelId = "claude" } }))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "speech_not_supported");
        await (await PutAsync(s.Client, new { mode = "Hosted", hostedModel = new { connectionId = Guid.CreateVersion7(), modelId = "whisper-1" } }))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "provider_not_found");
        await (await PutAsync(s.Client, new { mode = "Hosted", hostedModel = new { connectionId = anthropic, modelId = " " } }))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_model_id");
    }

    [Fact]
    public async Task Readiness_follows_the_mode_the_model_and_the_connection()
    {
        await using var s = await StartAsync();
        var local = await SaveAsync(s.Client, new { mode = "Local", localModel = "tiny" });
        (local.Ready, local.NotReadyReason).ShouldBe((false, "speech_model_missing"));

        PlaceModel(s.App, "tiny");
        (await GetAsync(s.Client)).Dto.Ready.ShouldBeTrue();

        s.Engine.IsAvailable = false;
        var unavailable = (await GetAsync(s.Client)).Dto;
        (unavailable.Ready, unavailable.NotReadyReason, unavailable.LocalAvailable).ShouldBe((false, "speech_local_unavailable", false));

        var fake = await AddConnectionAsync(s.Client, "Fake");
        var hosted = await SaveAsync(s.Client, new { mode = "Hosted", hostedModel = new { connectionId = fake, modelId = "whisper" } });
        hosted.Ready.ShouldBeTrue();
        hosted.HostedModel.ShouldBe(new ModelRef(fake, "whisper"));

        await using (var db = s.App.CreateDbContext())
        {
            var connection = db.ProviderConnections.Single(c => c.Id == fake);
            connection.Enabled = false;
            await db.SaveChangesAsync(Ct);
        }
        var disabled = (await GetAsync(s.Client)).Dto;
        (disabled.Ready, disabled.NotReadyReason).ShouldBe((false, "provider_disabled"));
    }

    [Fact]
    public async Task Saving_the_workspace_keeps_the_speech_settings_and_a_used_connection_cannot_be_deleted()
    {
        await using var s = await StartAsync();
        var fake = await AddConnectionAsync(s.Client, "Fake");
        await SaveAsync(s.Client, new { mode = "Hosted", hostedModel = new { connectionId = fake, modelId = "whisper" }, language = "en" });

        var (workspace, stamp) = await WorkspaceSettingsTests.GetAsync(s.Client);
        var saved = await WorkspaceSettingsTests.PutAsync(s.Client, new { name = "Renamed", settings = new { retentionDays = 20 } }, stamp);
        saved.StatusCode.ShouldBe(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(Ct));
        workspace.Settings.Speech.Mode.ShouldBe(SpeechMode.Hosted);
        var after = (await GetAsync(s.Client)).Dto;
        (after.Mode, after.Language, after.HostedModel?.ConnectionId).ShouldBe((SpeechMode.Hosted, "en", fake));

        var problem = await (await s.Client.DeleteAsync($"/api/providers/{fake}", Ct)).ShouldBeProblemAsync(HttpStatusCode.Conflict, "in_use");
        problem.Detail.ShouldNotBeNull().ShouldContain("voice input");
    }

    // SP-04

    [Fact]
    public async Task Local_models_are_listed_and_the_selected_one_cannot_be_deleted()
    {
        await using var s = await StartAsync();
        PlaceModel(s.App, "tiny");
        PlaceModel(s.App, "base");
        var models = (await s.Client.GetFromJsonAsync<LocalSpeechModelDto[]>("/api/speech/models", OtomoJson.Options, Ct))!;
        models.Select(m => (m.Id, m.State)).ShouldBe(
        [
            ("tiny", LocalSpeechModelState.Ready),
            ("base", LocalSpeechModelState.Ready),
            ("small", LocalSpeechModelState.NotDownloaded),
            ("medium", LocalSpeechModelState.NotDownloaded),
            ("large-v3-turbo", LocalSpeechModelState.NotDownloaded),
        ]);

        await SaveAsync(s.Client, new { mode = "Local", localModel = "tiny" });
        await (await s.Client.DeleteAsync("/api/speech/models/tiny", Ct)).ShouldBeProblemAsync(HttpStatusCode.Conflict, "speech_model_in_use");
        (await s.Client.DeleteAsync("/api/speech/models/base", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        s.Engine.Unloaded.ShouldHaveSingleItem().ShouldEndWith("ggml-base.bin");
        File.Exists(Path.Combine(s.App.DataDir, "speech", "models", "ggml-base.bin")).ShouldBeFalse();

        (await s.Client.PostAsync("/api/speech/models/tiny/download", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await (await s.Client.PostAsync("/api/speech/models/huge/download", null, Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "speech_model_unknown");
        await (await s.Client.DeleteAsync("/api/speech/models/huge", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "speech_model_unknown");
    }

    [Fact]
    public async Task A_download_is_accepted_and_fetched_from_the_configured_base_url()
    {
        await using var mirror = await MockHttpServer.StartAsync(Ct);
        mirror.StatusFor["/mirror/ggml-tiny.bin"] = 404;
        await using var s = await StartAsync(new() { ["Otomo:Speech:ModelBaseUrl"] = mirror.Url("mirror/") });

        var response = await s.Client.PostAsync("/api/speech/models/tiny/download", null, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        LocalSpeechModelDto? status = null;
        for (var i = 0; i < 200 && status?.State is null or LocalSpeechModelState.Downloading; i++)
        {
            await Task.Delay(20, Ct);
            status = (await s.Client.GetFromJsonAsync<LocalSpeechModelDto[]>("/api/speech/models", OtomoJson.Options, Ct))!.Single(m => m.Id == "tiny");
        }
        (status!.State, status.Error).ShouldBe((LocalSpeechModelState.Failed, "The download failed with HTTP 404."));
        mirror.Requests.ShouldContain(r => r.Path == "/mirror/ggml-tiny.bin");
    }

    // SP-06

    [Fact]
    public async Task Transcribes_with_the_hosted_fake_provider()
    {
        await using var s = await StartAsync();
        var fake = await AddConnectionAsync(s.Client, "Fake");
        await SaveAsync(s.Client, new { mode = "Hosted", hostedModel = new { connectionId = fake, modelId = "whisper" } });

        var transcript = await TranscriptOfAsync(s.Client, OneSecond);

        transcript.ShouldBe(new TranscriptionDto("This is a fake transcript.", 1000, "hosted"));
    }

    [Fact]
    public async Task Transcribes_with_the_local_engine_and_the_requests_language_wins()
    {
        await using var s = await StartAsync();
        PlaceModel(s.App, "base");
        await SaveAsync(s.Client, new { mode = "Local", language = "de" });

        (await TranscriptOfAsync(s.Client, OneSecond)).ShouldBe(new TranscriptionDto(FakeLocalSpeechEngine.DefaultTranscript, 1000, "local"));
        await TranscriptOfAsync(s.Client, OneSecond, language: "fr");

        s.Engine.Calls.Select(c => (Path.GetFileName(c.ModelPath), c.Bytes, c.Language)).ShouldBe(
        [
            ("ggml-base.bin", OneSecond.Length, "de"),
            ("ggml-base.bin", OneSecond.Length, "fr"),
        ]);
    }

    [Fact]
    public async Task Transcriptions_answer_readiness_and_audio_errors()
    {
        await using var s = await StartAsync(new() { ["Otomo:Speech:MaxAudioSeconds"] = "5" });
        await (await TranscribeAsync(s.Client, OneSecond)).ShouldBeProblemAsync(HttpStatusCode.Conflict, "speech_off");
        await SaveAsync(s.Client, new { mode = "Local" });
        await (await TranscribeAsync(s.Client, OneSecond)).ShouldBeProblemAsync(HttpStatusCode.Conflict, "speech_model_missing");
        PlaceModel(s.App, "base");

        await (await TranscribeAsync(s.Client, "not audio at all"u8.ToArray())).ShouldBeProblemAsync(HttpStatusCode.UnsupportedMediaType, "unsupported_audio");
        await (await TranscribeAsync(s.Client, SpeechAudio.Encode(new short[1000]))).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "audio_too_short");
        await (await TranscribeAsync(s.Client, SpeechAudio.Encode(new short[16_000 * 6]))).ShouldBeProblemAsync(HttpStatusCode.RequestEntityTooLarge, "audio_too_long");
        await (await TranscribeAsync(s.Client, OneSecond, language: "english")).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_language");
        await (await s.Client.PostAsync("/api/speech/transcriptions", new MultipartFormDataContent { { new StringContent("x"), "other" } }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "audio_missing");
        s.Engine.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_transcription_logs_no_transcript_text()
    {
        var sink = new CollectingSink();
        await using var s = await StartAsync(sink: sink);
        PlaceModel(s.App, "base");
        await SaveAsync(s.Client, new { mode = "Local" });
        s.Engine.Transcript = "the secret launch code is banana";

        (await TranscriptOfAsync(s.Client, OneSecond)).Text.ShouldBe("the secret launch code is banana");

        var logged = sink.Events.Select(e => e.RenderMessage() + " " + string.Join(" ", e.Properties.Values)).ToList();
        logged.ShouldContain(l => l.Contains("Transcribed", StringComparison.Ordinal));
        logged.ShouldNotContain(l => l.Contains("banana", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_microphone_is_allowed_for_the_spa_only()
    {
        await using var s = await StartAsync();
        var response = await s.Client.GetAsync("/api/speech/settings", Ct);
        var policy = response.Headers.GetValues("Permissions-Policy").Single();
        policy.ShouldContain("microphone=(self)");
        policy.ShouldContain("camera=()");
    }
}
