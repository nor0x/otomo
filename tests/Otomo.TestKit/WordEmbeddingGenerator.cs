using System.Text;
using Microsoft.Extensions.AI;

namespace Otomo.TestKit;

/// <summary>
/// A deterministic embedding model for tests: a normalized bag of hashed, lower-cased words (stop words dropped), so texts
/// that share words are close. Counts its calls and inputs, and can be made to fail.
/// </summary>
public sealed class WordEmbeddingGenerator(int dimensions = WordEmbeddingGenerator.DefaultDimensions) : IEmbeddingGenerator<string, Embedding<float>>
{
    public const int DefaultDimensions = 64;

    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "a", "an", "and", "are", "as", "at", "be", "by", "do", "does", "for", "from", "how", "in", "is", "it", "of", "on", "or",
        "the", "to", "what", "when", "where", "which", "who", "why", "with",
    };

    private int _calls;
    private int _inputs;

    public int Dimensions => dimensions;

    /// <summary>Calls to <see cref="GenerateAsync"/>.</summary>
    public int Calls => Volatile.Read(ref _calls);

    /// <summary>Texts embedded in total.</summary>
    public int Inputs => Volatile.Read(ref _inputs);

    private Exception? _failNext;

    /// <summary>Thrown by the next call when set (then cleared).</summary>
    public Exception? FailNext
    {
        get => Volatile.Read(ref _failNext);
        set => Volatile.Write(ref _failNext, value);
    }

    /// <summary>When set, calls wait for it (to hold work that embeds at a known point).</summary>
    public TaskCompletionSource? Gate { get; set; }

    public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Gate is { } gate)
        {
            await gate.Task.WaitAsync(cancellationToken);
        }
        Interlocked.Increment(ref _calls);
        if (Interlocked.Exchange(ref _failNext, null) is { } failure)
        {
            throw failure;
        }
        var list = values.ToList();
        Interlocked.Add(ref _inputs, list.Count);
        var result = new GeneratedEmbeddings<Embedding<float>>(list.Select(v => new Embedding<float>(Vector(v, dimensions))))
        {
            Usage = new UsageDetails { InputTokenCount = list.Sum(v => Math.Max(1, v.Length / 4)) },
        };
        return result;
    }

    public static float[] Vector(string text, int dimensions = DefaultDimensions)
    {
        ArgumentNullException.ThrowIfNull(text);
        var vector = new float[dimensions];
        foreach (var word in Words(text))
        {
            var hash = 2166136261u;
            foreach (var b in Encoding.UTF8.GetBytes(word))
            {
                hash = (hash ^ b) * 16777619u;
            }
            vector[hash % (uint)dimensions] += 1f;
        }
        var length = MathF.Sqrt(vector.Sum(x => x * x));
        if (length == 0)
        {
            vector[0] = 1f;
            return vector;
        }
        return [.. vector.Select(x => x / length)];
    }

    public static IEnumerable<string> Words(string text)
    {
        var sb = new StringBuilder();
        foreach (var c in text.ToLowerInvariant().Append(' '))
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(c);
            }
            else if (sb.Length > 0)
            {
                var word = sb.ToString();
                sb.Clear();
                if (!StopWords.Contains(word))
                {
                    // Crude stemming so "otters" matches "otter".
                    yield return word.Length > 4 && word.EndsWith('s') ? word[..^1] : word;
                }
            }
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType?.IsInstanceOfType(this) == true ? this : null;

    public void Dispose()
    {
    }
}
