using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Otomo.Core;
using Otomo.Speech;
using Shouldly;

namespace Otomo.Providers.Tests;

/// <summary>Hosted transcription on provider connections (spec 29 §5.3, SP-03).</summary>
public sealed class SpeechToTextTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly byte[] Wav = SpeechAudio.Encode(new short[16_000]);

    private static JsonObject Transcription(string text) => new()
    {
        ["status"] = 200,
        ["body"] = new JsonObject
        {
            ["text"] = text,
            ["usage"] = new JsonObject { ["type"] = "tokens", ["input_tokens"] = 20, ["output_tokens"] = 4, ["total_tokens"] = 24 },
        },
    };

    private static async Task<SpeechToTextResponse> TranscribeAsync(ProviderTestHost host, Guid connectionId, string modelId, string? language = null)
    {
        var client = await host.Factory.GetSpeechToTextClientAsync(new ModelRef(connectionId, modelId), new ModelCallContext(ModelPurpose.Transcription), Ct);
        using var audio = new MemoryStream(Wav);
        return await client.GetTextAsync(audio, new SpeechToTextOptions { SpeechLanguage = language }, Ct);
    }

    [Theory]
    [InlineData(ProviderKind.OpenAI, null, "https://api.openai.com/v1/audio/transcriptions")]
    [InlineData(ProviderKind.OpenAICompatible, "http://localhost:8000/v1", "http://localhost:8000/v1/audio/transcriptions")]
    public async Task Transcribes_through_audio_transcriptions_with_the_model_and_the_wav(ProviderKind kind, string? baseUrl, string url)
    {
        await using var host = ProviderTestHost.Create();
        host.Http.Add("POST", new Uri(url).AbsolutePath, Transcription("Hello otomo."));
        var connection = await host.AddConnectionAsync(kind, baseUrl);

        var response = await TranscribeAsync(host, connection.Id, "gpt-4o-mini-transcribe", "de");

        response.Text.ShouldBe("Hello otomo.");
        var request = host.Http.Requests.ShouldHaveSingleItem();
        request.Uri.ToString().ShouldBe(url);
        request.Headers["Authorization"].ShouldBe("Bearer sk-test-key-1234567890");
        request.Headers["Content-Type"].ShouldStartWith("multipart/form-data");
        request.Body.ShouldNotBeNull();
        request.Body.ShouldContain("gpt-4o-mini-transcribe");
        request.Body.ShouldContain("RIFF");
        request.Body.ShouldContain("name=language");
    }

    [Fact]
    public async Task A_transcription_writes_a_usage_record_with_its_purpose()
    {
        await using var host = ProviderTestHost.Create();
        host.Http.Add("POST", "/v1/audio/transcriptions", Transcription("Hi."));
        var connection = await host.AddConnectionAsync(ProviderKind.OpenAI);

        await TranscribeAsync(host, connection.Id, "gpt-4o-transcribe");

        var usage = host.Store.Usage.ShouldHaveSingleItem();
        (usage.Purpose, usage.ConnectionId, usage.ModelId).ShouldBe((ModelPurpose.Transcription, connection.Id, "gpt-4o-transcribe"));
    }

    [Fact]
    public async Task Updating_a_connections_key_makes_the_next_transcription_use_the_new_key()
    {
        await using var host = ProviderTestHost.Create();
        host.Http.Add("POST", "/v1/audio/transcriptions", Transcription("one")).Add("POST", "/v1/audio/transcriptions", Transcription("two"));
        var connection = await host.AddConnectionAsync(ProviderKind.OpenAICompatible, "http://localhost:8000/v1", apiKey: "first-key-0000");
        await TranscribeAsync(host, connection.Id, "whisper-1");

        await host.Secrets.UpdateValueAsync(connection.ApiKeySecretId!.Value, "second-key-0000", Ct);
        host.Factory.Evict(connection.Id);
        await TranscribeAsync(host, connection.Id, "whisper-1");

        host.Http.Requests.Select(r => r.Headers["Authorization"]).ShouldBe(["Bearer first-key-0000", "Bearer second-key-0000"]);
    }

    [Fact]
    public async Task A_provider_failure_becomes_a_model_call_exception()
    {
        await using var host = ProviderTestHost.Create();
        host.Http.Add("POST", "/v1/audio/transcriptions", new JsonObject
        {
            ["status"] = 401,
            ["body"] = new JsonObject { ["error"] = new JsonObject { ["message"] = "Incorrect API key provided.", ["code"] = "invalid_api_key" } },
        });
        var connection = await host.AddConnectionAsync(ProviderKind.OpenAI);

        var error = await Should.ThrowAsync<ModelCallException>(() => TranscribeAsync(host, connection.Id, "whisper-1"));

        error.Kind.ShouldBe(ModelCallErrorKind.AuthFailed);
        host.Store.Usage.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(ProviderKind.Anthropic)]
    [InlineData(ProviderKind.Ollama)]
    [InlineData(ProviderKind.OpenRouter)]
    public async Task Kinds_without_transcription_refuse_with_speech_not_supported(ProviderKind kind)
    {
        await using var host = ProviderTestHost.Create();
        var connection = await host.AddConnectionAsync(kind, kind == ProviderKind.Ollama ? "http://localhost:11434" : null);

        var error = await Should.ThrowAsync<OtomoException>(() => TranscribeAsync(host, connection.Id, "any"));

        error.ErrorCode.ShouldBe("speech_not_supported");
        SpeechSupport.Offers(kind).ShouldBeFalse();
    }

    [Fact]
    public async Task The_fake_provider_answers_its_configured_transcript()
    {
        await using var host = ProviderTestHost.Create(settings: new()
        {
            ["Otomo:Testing:EnableFakeProvider"] = "true",
            ["Otomo:Testing:FakeTranscript"] = "Scripted words.",
        });
        var connection = await host.AddConnectionAsync(ProviderKind.Fake, apiKey: null);

        (await TranscribeAsync(host, connection.Id, "whisper")).Text.ShouldBe("Scripted words.");
        host.Store.Usage.ShouldHaveSingleItem().Purpose.ShouldBe(ModelPurpose.Transcription);
    }
}
