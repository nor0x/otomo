using System.Text;
using System.Text.RegularExpressions;
using Microsoft.ML.Tokenizers;
using Otomo.Core;

namespace Otomo.Knowledge.Chunking;

/// <summary>Token counts for chunking: <c>o200k_base</c>, the encoding the context builder budgets with (spec 06 §5.5).</summary>
public static class TokenCounter
{
    private static readonly Lazy<Tokenizer> Tokenizer = new(() => TiktokenTokenizer.CreateForEncoding("o200k_base"));

    public static int Count(string? text) => string.IsNullOrEmpty(text) ? 0 : Tokenizer.Value.CountTokens(text);
}

/// <summary>A piece of a document's markdown, ready to embed.</summary>
/// <param name="Index">Position in the document, from 0.</param>
/// <param name="Text">The chunk's markdown (page markers removed).</param>
/// <param name="Headings">The heading path the chunk sits under, outermost first.</param>
/// <param name="Page">The page the chunk starts on, for paged documents.</param>
/// <param name="CharStart">Start offset in the extracted markdown (with <c>\n</c> line ends).</param>
/// <param name="CharEnd">End offset (exclusive) in the extracted markdown.</param>
/// <param name="TokenCount"><c>o200k_base</c> tokens of <paramref name="Text"/>.</param>
public sealed record TextChunk(int Index, string Text, string[] Headings, int? Page, int CharStart, int CharEnd, int TokenCount);

/// <summary>
/// The markdown chunker of spec 11 §6.1 phase 2. Deterministic: the same markdown and settings always give the same chunks.
/// Splits on headings (keeping the heading path), then packs paragraphs, list items and sentences to
/// <see cref="ChunkingSettings.TargetTokens"/>, splitting a sentence at word boundaries when it is needed to reach the
/// target. Chunks of a section overlap by whole sentences up to <see cref="ChunkingSettings.OverlapTokens"/>. Code blocks
/// and tables stay whole when they are at most twice the target; larger ones are split by lines.
/// <c>&lt;!-- PAGE n --&gt;</c> markers (from extraction) set the page and are not part of chunk text.
/// </summary>
public static partial class MarkdownChunker
{
    /// <summary>Chunks are packed to at most this share above the target (the acceptance range is ±15 %).</summary>
    private const double Upper = 1.10;

    /// <summary>A chunk is closed early only once it has reached this share of the target.</summary>
    private const double Lower = 0.90;

    private enum AtomKind { Heading, Text, Block }

    /// <summary>The smallest unit packed into chunks: a heading, sentence, list item, line, or whole code block/table.</summary>
    private sealed record Atom(AtomKind Kind, int Start, int End, int Tokens, int? Page, int HeadingLevel = 0, string? Title = null);

    public static IReadOnlyList<TextChunk> Chunk(string markdown, ChunkingSettings settings)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        ArgumentNullException.ThrowIfNull(settings);
        var text = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var target = Math.Max(16, settings.TargetTokens);
        var overlap = Math.Clamp(settings.OverlapTokens, 0, target / 2);
        var packer = new Packer(text, target, overlap, settings.SplitOnHeadings);
        foreach (var atom in Atoms(text, target))
        {
            packer.Add(atom);
        }
        return packer.Finish();
    }

    // ---- packing -------------------------------------------------------------------------------------------------

    private sealed class Packer(string text, int target, int overlap, bool splitOnHeadings)
    {
        private readonly int _max = (int)(target * Upper);
        private readonly int _min = (int)(target * Lower);
        private readonly List<TextChunk> _chunks = [];
        private readonly List<Atom> _current = [];
        private readonly List<string?> _path = [];
        private int _overlapCount; // leading atoms of _current carried over from the previous chunk
        private string[] _headings = [];
        private int? _page;

        private int Tokens => _current.Count == 0 ? 0 : _current.Sum(a => a.Tokens) + _current.Count - 1;

        private bool HasNew => _current.Count > _overlapCount;

        private bool OnlyHeadings => _current.Skip(_overlapCount).All(a => a.Kind == AtomKind.Heading);

        public void Add(Atom atom)
        {
            var queue = new Queue<Atom>();
            queue.Enqueue(atom);
            while (queue.TryDequeue(out var next))
            {
                Place(next, queue);
            }
        }

        private void Place(Atom atom, Queue<Atom> queue)
        {
            if (atom.Kind == AtomKind.Heading)
            {
                if (splitOnHeadings && HasNew && !OnlyHeadings)
                {
                    Flush(carryOverlap: false);
                }
                else if (splitOnHeadings && !HasNew)
                {
                    DropOverlap();
                }
                SetHeading(atom.HeadingLevel, atom.Title!);
            }

            var join = _current.Count == 0 ? 0 : 1;
            if (Tokens + join + atom.Tokens <= _max)
            {
                Append(atom);
                return;
            }

            if (atom.Kind == AtomKind.Block)
            {
                if (!HasNew)
                {
                    DropOverlap();
                }
                else if (Tokens >= _min || Tokens + 1 + atom.Tokens > 2 * target)
                {
                    Flush(carryOverlap: false);
                }
                Append(atom);
                if (Tokens > _max)
                {
                    Flush(carryOverlap: false);
                }
                return;
            }

            if (HasNew && Tokens >= _min)
            {
                Flush(carryOverlap: true);
                queue.Enqueue(atom);
                return;
            }

            // Fill the chunk up to the target with the start of this atom; the rest goes on into the next chunk.
            var budget = Math.Max(1, target - Tokens - join);
            var (head, rest) = SplitAtWords(atom, budget, force: !HasNew);
            if (head is null)
            {
                Flush(carryOverlap: true);
                queue.Enqueue(atom);
                return;
            }
            Append(head);
            Flush(carryOverlap: true);
            if (rest is not null)
            {
                queue.Enqueue(rest);
            }
        }

        private void SetHeading(int level, string title)
        {
            while (_path.Count < level)
            {
                _path.Add(null);
            }
            _path.RemoveRange(level, _path.Count - level);
            _path[level - 1] = title;
        }

        private void Append(Atom atom)
        {
            var first = !HasNew;
            _current.Add(atom);
            if (first || OnlyHeadings)
            {
                _headings = [.. _path.Where(h => h is not null).Select(h => h!)];
            }
            if (first)
            {
                _page = atom.Page;
            }
        }

        private void DropOverlap()
        {
            _current.RemoveRange(0, _overlapCount);
            _overlapCount = 0;
        }

        private void Flush(bool carryOverlap)
        {
            if (!HasNew)
            {
                return;
            }
            var start = _current[0].Start;
            var end = _current[^1].End;
            var chunkText = ChunkText(text, start, end);
            _chunks.Add(new TextChunk(_chunks.Count, chunkText, _headings, _page, start, end, TokenCounter.Count(chunkText)));

            var carried = new List<Atom>();
            if (carryOverlap && overlap > 0)
            {
                var sum = 0;
                for (var i = _current.Count - 1; i >= 0; i--)
                {
                    var a = _current[i];
                    if (a.Kind != AtomKind.Text || sum + a.Tokens + (carried.Count == 0 ? 0 : 1) > overlap)
                    {
                        break;
                    }
                    sum += a.Tokens + (carried.Count == 0 ? 0 : 1);
                    carried.Insert(0, a);
                }
                if (carried.Count == _current.Count)
                {
                    carried.Clear(); // a chunk made only of overlap would repeat it
                }
            }
            _current.Clear();
            _current.AddRange(carried);
            _overlapCount = carried.Count;
        }

        public List<TextChunk> Finish()
        {
            Flush(carryOverlap: false);
            return _chunks;
        }

        /// <summary>The longest word-boundary prefix of <paramref name="atom"/> within <paramref name="budget"/> tokens.</summary>
        private (Atom? Head, Atom? Remainder) SplitAtWords(Atom atom, int budget, bool force)
        {
            var cuts = new List<int>();
            for (var i = atom.Start + 1; i < atom.End; i++)
            {
                if (char.IsWhiteSpace(text[i]) && !char.IsWhiteSpace(text[i - 1]))
                {
                    cuts.Add(i);
                }
            }
            int lo = 0, hi = cuts.Count - 1, best = -1;
            while (lo <= hi)
            {
                var mid = (lo + hi) / 2;
                if (TokenCounter.Count(text[atom.Start..cuts[mid]]) <= budget)
                {
                    best = mid;
                    lo = mid + 1;
                }
                else
                {
                    hi = mid - 1;
                }
            }
            if (best < 0)
            {
                if (!force)
                {
                    return (null, null);
                }
                if (cuts.Count == 0)
                {
                    return (atom, null); // one word longer than the budget: it goes whole
                }
                best = 0;
            }
            var cut = cuts[best];
            var restStart = cut;
            while (restStart < atom.End && char.IsWhiteSpace(text[restStart]))
            {
                restStart++;
            }
            var head = atom with { End = cut, Tokens = TokenCounter.Count(text[atom.Start..cut]) };
            var rest = restStart >= atom.End ? null : atom with { Start = restStart, Tokens = TokenCounter.Count(text[restStart..atom.End]) };
            return (head, rest);
        }
    }

    /// <summary>The source span without page markers, with at most one blank line between blocks.</summary>
    private static string ChunkText(string text, int start, int end)
    {
        var span = PageMarkerLine().Replace(text[start..end], "\n");
        return BlankLines().Replace(span, "\n\n").Trim('\n');
    }

    // ---- parsing ---------------------------------------------------------------------------------------------------

    private static IEnumerable<Atom> Atoms(string text, int target)
    {
        var lines = Lines(text);
        int? page = null;
        var i = 0;
        while (i < lines.Count)
        {
            var (start, end) = lines[i];
            var line = text[start..end];
            if (line.Trim().Length == 0)
            {
                i++;
                continue;
            }
            if (PageMarkerExact().Match(line.Trim()) is { Success: true } marker)
            {
                page = int.Parse(marker.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                i++;
                continue;
            }
            if (Heading().Match(line) is { Success: true } heading)
            {
                yield return new Atom(AtomKind.Heading, start, end, TokenCounter.Count(line), page, heading.Groups[1].Length, heading.Groups[2].Value.Trim());
                i++;
                continue;
            }
            if (Fence().Match(line) is { Success: true } fence)
            {
                var fenceMarker = fence.Groups[1].Value;
                var j = i + 1;
                while (j < lines.Count && !IsClosingFence(text[lines[j].Start..lines[j].End], fenceMarker))
                {
                    j++;
                }
                var last = Math.Min(j, lines.Count - 1);
                foreach (var atom in BlockAtoms(text, i, last, lines, page, target))
                {
                    yield return atom;
                }
                i = last + 1;
                continue;
            }
            if (line.TrimStart().StartsWith('|'))
            {
                var j = i;
                while (j + 1 < lines.Count && text[lines[j + 1].Start..lines[j + 1].End].TrimStart().StartsWith('|'))
                {
                    j++;
                }
                foreach (var atom in BlockAtoms(text, i, j, lines, page, target))
                {
                    yield return atom;
                }
                i = j + 1;
                continue;
            }

            // A paragraph or list: non-blank lines up to the next blank line or block start.
            var k = i;
            while (k + 1 < lines.Count && StartsParagraphLine(text[lines[k + 1].Start..lines[k + 1].End]))
            {
                k++;
            }
            var isList = ListItem().IsMatch(line);
            if (isList)
            {
                var itemStart = start;
                for (var m = i + 1; m <= k + 1; m++)
                {
                    if (m == k + 1 || ListItem().IsMatch(text[lines[m].Start..lines[m].End]))
                    {
                        var itemEnd = lines[m - 1].End;
                        yield return TextAtom(text, itemStart, itemEnd, page);
                        if (m <= k)
                        {
                            itemStart = lines[m].Start;
                        }
                    }
                }
            }
            else
            {
                foreach (var atom in Sentences(text, start, lines[k].End, page))
                {
                    yield return atom;
                }
            }
            i = k + 1;
        }
    }

    private static bool StartsParagraphLine(string line) =>
        line.Trim().Length > 0 && !Heading().IsMatch(line) && !Fence().IsMatch(line) && !line.TrimStart().StartsWith('|')
        && !PageMarkerExact().IsMatch(line.Trim());

    private static bool IsClosingFence(string line, string marker)
    {
        var trimmed = line.Trim();
        return trimmed.Length >= marker.Length && trimmed.All(c => c == marker[0]);
    }

    /// <summary>A code block or table over lines <paramref name="first"/>..<paramref name="last"/>: whole up to 2× target, else by lines.</summary>
    private static IEnumerable<Atom> BlockAtoms(string text, int first, int last, List<(int Start, int End)> lines, int? page, int target)
    {
        var start = lines[first].Start;
        var end = lines[last].End;
        var tokens = TokenCounter.Count(text[start..end]);
        if (tokens <= 2 * target)
        {
            yield return new Atom(AtomKind.Block, start, end, tokens, page);
            yield break;
        }
        for (var i = first; i <= last; i++)
        {
            var (s, e) = lines[i];
            if (e > s && text[s..e].Trim().Length > 0)
            {
                yield return TextAtom(text, s, e, page);
            }
        }
    }

    private static IEnumerable<Atom> Sentences(string text, int start, int end, int? page)
    {
        var paragraph = text[start..end];
        var from = 0;
        foreach (Match m in SentenceBreak().Matches(paragraph))
        {
            yield return TextAtom(text, start + from, start + m.Index, page);
            from = m.Index + m.Length;
        }
        if (from < paragraph.Length)
        {
            yield return TextAtom(text, start + from, end, page);
        }
    }

    private static Atom TextAtom(string text, int start, int end, int? page) =>
        new(AtomKind.Text, start, end, TokenCounter.Count(text[start..end]), page);

    private static List<(int Start, int End)> Lines(string text)
    {
        var lines = new List<(int, int)>();
        var start = 0;
        for (var i = 0; i <= text.Length; i++)
        {
            if (i == text.Length || text[i] == '\n')
            {
                lines.Add((start, i));
                start = i + 1;
            }
        }
        return lines;
    }

    [GeneratedRegex(@"^ {0,3}(#{1,6})[ \t]+(.*?)[ \t]*#*[ \t]*$", RegexOptions.CultureInvariant)]
    private static partial Regex Heading();

    [GeneratedRegex(@"^ {0,3}(`{3,}|~{3,})", RegexOptions.CultureInvariant)]
    private static partial Regex Fence();

    [GeneratedRegex(@"^\s*(?:[-*+]|\d{1,9}[.)])[ \t]+", RegexOptions.CultureInvariant)]
    private static partial Regex ListItem();

    /// <summary>Whitespace after sentence-ending punctuation (optionally closed by a quote or bracket) before a new sentence.</summary>
    [GeneratedRegex(@"(?<=[.!?…][""'”’)\]]?)\s+(?=[\p{Lu}\p{N}""'“‘(\[])|(?<=[。！？])\s*(?=\S)", RegexOptions.CultureInvariant)]
    private static partial Regex SentenceBreak();

    [GeneratedRegex(@"^<!-- PAGE (\d+) -->$", RegexOptions.CultureInvariant)]
    private static partial Regex PageMarkerExact();

    [GeneratedRegex(@"^[ \t]*<!-- PAGE \d+ -->[ \t]*$", RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex PageMarkerLine();

    [GeneratedRegex(@"\n[ \t]*(?:\n[ \t]*)+\n", RegexOptions.CultureInvariant)]
    private static partial Regex BlankLines();

    internal static string Describe(IEnumerable<TextChunk> chunks)
    {
        var sb = new StringBuilder();
        foreach (var c in chunks)
        {
            sb.Append(System.Globalization.CultureInfo.InvariantCulture,
                $"=== chunk {c.Index} · tokens {c.TokenCount} · page {(c.Page?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-")} · chars {c.CharStart}-{c.CharEnd} · headings: {string.Join(" > ", c.Headings)}\n");
            sb.Append(c.Text).Append("\n\n");
        }
        return sb.ToString();
    }
}
