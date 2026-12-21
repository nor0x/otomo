using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Speech.Tests;

/// <summary>Local model downloads (spec 29 §6.3, SP-04) against a mock server with a test catalog.</summary>
public sealed class LocalSpeechModelsTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly byte[] Content = RandomNumberGenerator.GetBytes(300_000);
    private static readonly string Hash = Convert.ToHexStringLower(SHA256.HashData(Content));

    private readonly string _folder = Directory.CreateTempSubdirectory("otomo-speech-").FullName;
    private MockHttpServer _server = null!;
    private ServiceProvider _services = null!;

    public async ValueTask InitializeAsync()
    {
        _server = await MockHttpServer.StartAsync(Ct);
        _server.Handlers["/models/ggml-good.bin"] = http => http.Response.Body.WriteAsync(Content, http.RequestAborted).AsTask();
        _server.Handlers["/models/ggml-bad.bin"] = http => http.Response.Body.WriteAsync(Content.Reverse().ToArray(), http.RequestAborted).AsTask();
        var services = new ServiceCollection();
        services.AddHttpClient(LocalSpeechModels.HttpClientName);
        _services = services.BuildServiceProvider();
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await _server.DisposeAsync();
        Directory.Delete(_folder, recursive: true);
    }

    private LocalSpeechModels Create() => new(
        Options.Create(new SpeechOptions { ModelsDir = _folder, ModelBaseUrl = _server.Url("models/") }),
        new LocalSpeechModelCatalog(
        [
            new("good", "ggml-good.bin", Content.Length, Hash),
            new("bad", "ggml-bad.bin", Content.Length, Hash),
            new("slow", "ggml-slow.bin", Content.Length, Hash),
            new("missing", "ggml-missing.bin", Content.Length, Hash),
        ]),
        _services.GetRequiredService<IHttpClientFactory>(),
        NullLogger<LocalSpeechModels>.Instance);

    private static async Task<LocalSpeechModelStatus> SettledAsync(LocalSpeechModels models, string id)
    {
        for (var i = 0; i < 500; i++)
        {
            var status = models.Get(id);
            if (status.State != LocalSpeechModelState.Downloading)
            {
                return status;
            }
            await Task.Delay(20, Ct);
        }
        throw new TimeoutException($"{id} is still downloading.");
    }

    [Fact]
    public async Task A_download_reaches_ready_and_the_file_is_used()
    {
        using var models = Create();
        models.Get("good").State.ShouldBe(LocalSpeechModelState.NotDownloaded);
        models.PathOf("good").ShouldBeNull();

        models.StartDownload("good").State.ShouldBe(LocalSpeechModelState.Downloading);
        var status = await SettledAsync(models, "good");

        (status.State, status.DownloadedBytes).ShouldBe((LocalSpeechModelState.Ready, Content.Length));
        models.PathOf("good").ShouldBe(Path.Combine(_folder, "ggml-good.bin"));
        File.ReadAllBytes(models.PathOf("good")!).ShouldBe(Content);
        Directory.EnumerateFiles(_folder, "*.part").ShouldBeEmpty();
        // Starting again does nothing.
        models.StartDownload("good").State.ShouldBe(LocalSpeechModelState.Ready);
        _server.Requests.Count(r => r.Path == "/models/ggml-good.bin").ShouldBe(1);
    }

    [Fact]
    public async Task A_wrong_hash_fails_and_leaves_no_file()
    {
        using var models = Create();
        models.StartDownload("bad");
        var status = await SettledAsync(models, "bad");

        status.State.ShouldBe(LocalSpeechModelState.Failed);
        status.Error.ShouldNotBeNull().ShouldStartWith("hash_mismatch");
        Directory.EnumerateFiles(_folder).ShouldBeEmpty();
        models.PathOf("bad").ShouldBeNull();
    }

    [Fact]
    public async Task An_http_error_fails_with_its_status()
    {
        _server.StatusFor["/models/ggml-missing.bin"] = 404;
        using var models = Create();
        models.StartDownload("missing");
        var status = await SettledAsync(models, "missing");
        (status.State, status.Error).ShouldBe((LocalSpeechModelState.Failed, "The download failed with HTTP 404."));
    }

    [Fact]
    public async Task Deleting_during_a_download_cancels_it()
    {
        var release = new TaskCompletionSource();
        _server.Handlers["/models/ggml-slow.bin"] = async http =>
        {
            await http.Response.Body.WriteAsync(Content.AsMemory(0, 1000), http.RequestAborted);
            await http.Response.Body.FlushAsync(http.RequestAborted);
            await release.Task.WaitAsync(http.RequestAborted);
        };
        using var models = Create();
        models.StartDownload("slow");
        for (var i = 0; i < 200 && models.Get("slow").DownloadedBytes == 0; i++)
        {
            await Task.Delay(20, Ct);
        }
        models.Get("slow").DownloadedBytes.ShouldBe(1000);

        await models.DeleteAsync("slow", Ct);

        models.Get("slow").State.ShouldBe(LocalSpeechModelState.NotDownloaded);
        Directory.EnumerateFiles(_folder).ShouldBeEmpty();
        release.SetResult();
    }

    [Fact]
    public async Task Deleting_a_downloaded_model_removes_its_file()
    {
        using var models = Create();
        models.StartDownload("good");
        await SettledAsync(models, "good");
        await models.DeleteAsync("good", Ct);
        models.Get("good").State.ShouldBe(LocalSpeechModelState.NotDownloaded);
        File.Exists(Path.Combine(_folder, "ggml-good.bin")).ShouldBeFalse();
    }

    [Fact]
    public void Leftover_part_files_are_deleted_and_files_of_the_right_size_count()
    {
        File.WriteAllBytes(Path.Combine(_folder, "ggml-good.bin.part"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(_folder, "ggml-good.bin"), Content); // copied by hand (spec 29 §6.3)
        File.WriteAllBytes(Path.Combine(_folder, "ggml-bad.bin"), [1, 2, 3]); // wrong size: not a model

        using var models = Create();
        models.List().Select(m => (m.Model.Id, m.State)).ShouldBe(
        [
            ("good", LocalSpeechModelState.Ready),
            ("bad", LocalSpeechModelState.NotDownloaded),
            ("slow", LocalSpeechModelState.NotDownloaded),
            ("missing", LocalSpeechModelState.NotDownloaded),
        ]);
        File.Exists(Path.Combine(_folder, "ggml-good.bin.part")).ShouldBeFalse();
    }

    [Fact]
    public void An_unknown_model_is_not_found()
    {
        using var models = Create();
        var error = Should.Throw<OtomoException>(() => models.StartDownload("huge"));
        (error.ErrorCode, error.StatusCode).ShouldBe(("speech_model_unknown", 404));
        models.PathOf("huge").ShouldBeNull();
    }

    [Fact]
    public void The_built_in_catalog_has_the_spec_models_with_sha_256_hashes()
    {
        LocalSpeechModelCatalog.BuiltIn.Models.Select(m => m.Id).ShouldBe(["tiny", "base", "small", "medium", "large-v3-turbo"]);
        LocalSpeechModelCatalog.BuiltIn.Models.ShouldAllBe(m => m.Sha256.Length == 64 && m.SizeBytes > 50_000_000 && m.FileName.StartsWith("ggml-"));
        LocalSpeechModelCatalog.BuiltIn.Find(Core.SpeechSettings.DefaultLocalModel).ShouldNotBeNull();
    }
}
