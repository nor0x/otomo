using System.Collections.Concurrent;
using System.Reflection;

namespace Otomo.Runtime.Context;

/// <summary>Constant prompt texts embedded from <c>Otomo.Runtime/Prompts/*.md</c>.</summary>
public static class PromptTexts
{
    private static readonly ConcurrentDictionary<string, string> Cache = new(StringComparer.Ordinal);

    public static string Preamble => Get("preamble.md");

    public static string Compaction => Get("compaction.md");

    public static string Title => Get("title.md");

    public static string Get(string fileName) => Cache.GetOrAdd(fileName, static name =>
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Otomo.Runtime.Prompts." + name)
            ?? throw new InvalidOperationException($"The prompt {name} is not embedded.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
    });
}
