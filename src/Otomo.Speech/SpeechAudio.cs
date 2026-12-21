using System.Buffers.Binary;
using Otomo.Core;

namespace Otomo.Speech;

/// <summary>
/// One recording in the format of spec 29 §5.1: WAV, PCM 16-bit little-endian, mono, 16,000 Hz. The whole file stays
/// in memory (at most a few MB, bounded by <see cref="SpeechOptions.MaxAudioSeconds"/>) and is never stored.
/// </summary>
public sealed class SpeechAudio
{
    public const int SampleRate = 16_000;
    public const int BytesPerSecond = SampleRate * 2;

    /// <summary>Shorter recordings are refused (<c>audio_too_short</c>).</summary>
    public static readonly TimeSpan MinDuration = TimeSpan.FromMilliseconds(200);

    private readonly byte[] _wav;

    private SpeechAudio(byte[] wav, int dataOffset, int dataLength)
    {
        _wav = wav;
        DataOffset = dataOffset;
        DataLength = dataLength;
    }

    /// <summary>Where the samples start in the file.</summary>
    public int DataOffset { get; }

    /// <summary>Length of the samples in bytes.</summary>
    public int DataLength { get; }

    public TimeSpan Duration => TimeSpan.FromSeconds((double)DataLength / BytesPerSecond);

    /// <summary>The whole WAV file, read-only.</summary>
    public Stream OpenRead() => new MemoryStream(_wav, writable: false);

    /// <summary>
    /// Checks the RIFF header and finds the samples; anything but 16 kHz mono 16-bit PCM is <c>415 unsupported_audio</c>.
    /// </summary>
    public static SpeechAudio Parse(byte[] wav)
    {
        ArgumentNullException.ThrowIfNull(wav);
        var span = wav.AsSpan();
        if (span.Length < 12 || !span[..4].SequenceEqual("RIFF"u8) || !span[8..12].SequenceEqual("WAVE"u8))
        {
            throw Unsupported("The recording is not a WAV file.");
        }
        var fmtFound = false;
        var position = 12;
        while (position + 8 <= span.Length)
        {
            var id = span.Slice(position, 4);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(position + 4, 4));
            var body = position + 8;
            if (id.SequenceEqual("fmt "u8))
            {
                if (size < 16 || body + 16 > span.Length)
                {
                    throw Unsupported("The WAV file's format chunk is truncated.");
                }
                var format = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(body, 2));
                var channels = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(body + 2, 2));
                var rate = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(body + 4, 4));
                var bits = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(body + 14, 2));
                if (format != 1 || channels != 1 || rate != SampleRate || bits != 16)
                {
                    throw Unsupported($"The recording must be 16-bit PCM, mono, {SampleRate} Hz (it is format {format}, {channels} channels, {rate} Hz, {bits} bits).");
                }
                fmtFound = true;
            }
            else if (id.SequenceEqual("data"u8))
            {
                if (!fmtFound)
                {
                    throw Unsupported("The WAV file has no format chunk before its samples.");
                }
                if (size > (uint)(span.Length - body))
                {
                    throw Unsupported("The WAV file is truncated.");
                }
                return new SpeechAudio(wav, body, (int)size & ~1);
            }
            if (size > (uint)(span.Length - body))
            {
                break;
            }
            position = body + (int)size + (int)(size & 1); // chunks are padded to an even length
        }
        throw Unsupported("The WAV file has no samples.");
    }

    /// <summary>Refuses recordings shorter than <see cref="MinDuration"/> or longer than <paramref name="maxSeconds"/>.</summary>
    public void CheckDuration(int maxSeconds)
    {
        if (Duration < MinDuration)
        {
            throw OtomoException.Validation("audio_too_short", "The recording is too short to transcribe.");
        }
        if (Duration > TimeSpan.FromSeconds(maxSeconds))
        {
            throw new OtomoException("audio_too_long", $"Recordings can be at most {maxSeconds} seconds long.", 413);
        }
    }

    /// <summary>A WAV file of 16 kHz mono 16-bit PCM around <paramref name="samples"/> (tests, the live check).</summary>
    public static byte[] Encode(ReadOnlySpan<short> samples)
    {
        var data = samples.Length * 2;
        var wav = new byte[44 + data];
        var span = wav.AsSpan();
        "RIFF"u8.CopyTo(span);
        BinaryPrimitives.WriteUInt32LittleEndian(span[4..], (uint)(36 + data));
        "WAVE"u8.CopyTo(span[8..]);
        "fmt "u8.CopyTo(span[12..]);
        BinaryPrimitives.WriteUInt32LittleEndian(span[16..], 16);
        BinaryPrimitives.WriteUInt16LittleEndian(span[20..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(span[22..], 1);
        BinaryPrimitives.WriteUInt32LittleEndian(span[24..], SampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(span[28..], BytesPerSecond);
        BinaryPrimitives.WriteUInt16LittleEndian(span[32..], 2);
        BinaryPrimitives.WriteUInt16LittleEndian(span[34..], 16);
        "data"u8.CopyTo(span[36..]);
        BinaryPrimitives.WriteUInt32LittleEndian(span[40..], (uint)data);
        for (var i = 0; i < samples.Length; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(span[(44 + (i * 2))..], samples[i]);
        }
        return wav;
    }

    private static OtomoException Unsupported(string message) => new("unsupported_audio", message, 415);
}
