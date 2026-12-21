using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Speech.Tests;

/// <summary>Marker filtering, the local queue and the live Whisper check (spec 28 §6.2, SP-05).</summary>
public sealed class LocalSpeechEngineTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(new[] { " Hello there.", " How are you?" }, "Hello there. How are you?")]
    [InlineData(new[] { "[BLANK_AUDIO]" }, "")]
    [InlineData(new[] { " [ Silence ]", " (music playing)", " Okay." }, "Okay.")]
    [InlineData(new[] { " *laughs* That is funny." }, "That is funny.")]
    [InlineData(new[] { " I said (quietly) yes." }, "I said (quietly) yes.")]
    [InlineData(new[] { "   ", "" }, "")]
    public void Clean_joins_segments_and_drops_non_speech_markers(string[] segments, string expected) =>
        TranscriptText.Clean(segments).ShouldBe(expected);

    [Fact]
    public async Task The_queue_runs_one_at_a_time_and_refuses_beyond_the_waiting_limit()
    {
        using var queue = new LocalSpeechQueue(Options.Create(new SpeechOptions { LocalConcurrency = 1 }));
        var gate = new TaskCompletionSource();
        var running = 0;
        var maxRunning = 0;
        async Task<int> Work(CancellationToken ct)
        {
            var now = Interlocked.Increment(ref running);
            maxRunning = Math.Max(maxRunning, now);
            await gate.Task.WaitAsync(ct);
            Interlocked.Decrement(ref running);
            return now;
        }

        var tasks = Enumerable.Range(0, 1 + SpeechOptions.MaxWaiting).Select(_ => queue.RunAsync(Work, Ct)).ToList();
        await Task.Delay(50, Ct);
        var busy = await Should.ThrowAsync<OtomoException>(() => queue.RunAsync(Work, Ct));
        (busy.ErrorCode, busy.StatusCode).ShouldBe(("speech_busy", 503));

        gate.SetResult();
        await Task.WhenAll(tasks);
        maxRunning.ShouldBe(1);
        // After the queue drained, a new request runs.
        (await queue.RunAsync(_ => Task.FromResult(7), Ct)).ShouldBe(7);
    }

    [Fact]
    public async Task A_waiting_request_that_is_cancelled_leaves_the_queue()
    {
        using var queue = new LocalSpeechQueue(Options.Create(new SpeechOptions()));
        var gate = new TaskCompletionSource<int>();
        var first = queue.RunAsync(_ => gate.Task, Ct);
        using var cancel = new CancellationTokenSource();
        var waiting = queue.RunAsync(_ => Task.FromResult(1), cancel.Token);
        await cancel.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => waiting);
        gate.SetResult(2);
        (await first).ShouldBe(2);
    }

    /// <summary>Runs only with <c>OTOMO_TEST_WHISPER_MODEL</c> set to a ggml model file (e.g. ggml-tiny.bin).</summary>
    [Fact]
    public async Task Whisper_transcribes_the_fixture_when_a_model_is_given()
    {
        var model = Environment.GetEnvironmentVariable("OTOMO_TEST_WHISPER_MODEL");
        Assert.SkipWhen(string.IsNullOrEmpty(model) || !File.Exists(model), "OTOMO_TEST_WHISPER_MODEL does not point at a ggml model.");
        using var engine = new WhisperLocalSpeechEngine(Options.Create(new SpeechOptions()), NullLogger<WhisperLocalSpeechEngine>.Instance);
        engine.IsAvailable.ShouldBeTrue();
        await using var wav = File.OpenRead(Path.Combine(RepoPaths.Root, "tests", "fixtures", "speech", "jfk.wav"));

        var text = await engine.TranscribeAsync(model!, wav, "en", Ct);

        text.ToLowerInvariant().ShouldContain("ask not what your country can do for you");
        engine.Unload(model!);
    }
}
