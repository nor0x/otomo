using System.Buffers.Binary;
using Otomo.Core;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Speech.Tests;

/// <summary>The audio format of spec 29 §5.1 (SP-02).</summary>
public sealed class SpeechAudioTests
{
    private static byte[] Wav(int samples) => SpeechAudio.Encode(new short[samples]);

    private static byte[] With(byte[] wav, int offset, Action<Span<byte>> change)
    {
        var copy = (byte[])wav.Clone();
        change(copy.AsSpan(offset));
        return copy;
    }

    [Fact]
    public void A_16_kHz_mono_16_bit_file_parses_with_its_duration()
    {
        var audio = SpeechAudio.Parse(Wav(24_000));

        (audio.DataOffset, audio.DataLength).ShouldBe((44, 48_000));
        audio.Duration.ShouldBe(TimeSpan.FromSeconds(1.5));
    }

    [Fact]
    public void The_fixture_parses()
    {
        var audio = SpeechAudio.Parse(File.ReadAllBytes(Path.Combine(RepoPaths.Root, "tests", "fixtures", "speech", "jfk.wav")));
        audio.Duration.TotalSeconds.ShouldBe(11, tolerance: 0.01);
    }

    [Fact]
    public void Chunks_before_the_samples_are_skipped()
    {
        var wav = Wav(16_000);
        // fmt, then a LIST chunk of 3 bytes (padded to 4), then data.
        var list = new byte[] { (byte)'L', (byte)'I', (byte)'S', (byte)'T', 3, 0, 0, 0, 1, 2, 3, 0 };
        var withList = wav[..36].Concat(list).Concat(wav[36..]).ToArray();
        SpeechAudio.Parse(withList).DataOffset.ShouldBe(44 + list.Length);
    }

    public static TheoryData<string, byte[]> Unsupported() => new()
    {
        { "not RIFF", "hello world, not audio"u8.ToArray() },
        { "stereo", With(Wav(100), 22, s => BinaryPrimitives.WriteUInt16LittleEndian(s, 2)) },
        { "44.1 kHz", With(Wav(100), 24, s => BinaryPrimitives.WriteUInt32LittleEndian(s, 44_100)) },
        { "8-bit", With(Wav(100), 34, s => BinaryPrimitives.WriteUInt16LittleEndian(s, 8)) },
        { "float", With(Wav(100), 20, s => BinaryPrimitives.WriteUInt16LittleEndian(s, 3)) },
        { "truncated", Wav(16_000)[..1000] },
        { "no data chunk", Wav(100)[..36] },
    };

    [Theory]
    [MemberData(nameof(Unsupported))]
    public void Anything_else_is_unsupported_audio(string name, byte[] wav)
    {
        var error = Should.Throw<OtomoException>(() => SpeechAudio.Parse(wav), name);
        (error.ErrorCode, error.StatusCode).ShouldBe(("unsupported_audio", 415));
    }

    [Theory]
    [InlineData(1_000, "audio_too_short", 400)]
    [InlineData(16_000 * 11, "audio_too_long", 413)]
    public void Durations_outside_the_limits_are_refused(int samples, string code, int status)
    {
        var error = Should.Throw<OtomoException>(() => SpeechAudio.Parse(Wav(samples)).CheckDuration(maxSeconds: 10));
        (error.ErrorCode, error.StatusCode).ShouldBe((code, status));
    }

    [Fact]
    public void A_duration_at_the_limit_is_fine() => SpeechAudio.Parse(Wav(16_000 * 10)).CheckDuration(maxSeconds: 10);
}
