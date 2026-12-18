using System.Text.RegularExpressions;

namespace Otomo.App.Shared.EmbeddedServer;

/// <summary>
/// The last lines the embedded server wrote, for the splash and error screens (spec 21 §5.4). Thread-safe. Anything
/// that looks like an otomo token (<c>ote_…</c>, <c>otd_…</c>, <c>ots_…</c>) is masked before a line is kept: the
/// server never logs one, and this keeps it so even if a line did.
/// </summary>
internal sealed partial class RecentOutput(int capacity)
{
    public const int MaxLineLength = 2000;

    private readonly Lock _lock = new();
    private readonly Queue<string> _lines = new(capacity);

    public void Add(string line)
    {
        var masked = TokenPattern().Replace(line, m => m.Value[..4] + "…");
        if (masked.Length > MaxLineLength)
        {
            masked = masked[..MaxLineLength] + "…";
        }
        lock (_lock)
        {
            if (_lines.Count == capacity)
            {
                _lines.Dequeue();
            }
            _lines.Enqueue(masked);
        }
    }

    public IReadOnlyList<string> Snapshot()
    {
        lock (_lock)
        {
            return [.. _lines];
        }
    }

    [GeneratedRegex("ot[eds]_[A-Za-z0-9_-]{8,}")]
    private static partial Regex TokenPattern();
}
