using Shouldly;

namespace Otomo.OpenUi.Tests;

/// <summary>
/// The program cases of the OpenUI 1.0 fixtures (spec 27 §5.3, D76). grammar, entry and errors are the parser's;
/// state, evaluation, streaming and actions also pass here (the tree at stream end), which keeps the evaluator used
/// for state defaults honest. Editing cases need the merge of language.md §7, which otomo does not offer.
/// </summary>
public sealed class ConformanceTests
{
    public static TheoryData<string, string> Cases()
    {
        var data = new TheoryData<string, string>();
        foreach (var area in new[] { "grammar", "entry", "errors", "state", "evaluation", "streaming", "actions" })
        {
            foreach (var name in Fixtures.Cases(area).Where(name => Fixtures.Program(area, name) is not null))
            {
                data.Add(area, name);
            }
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Case_matches_its_expected_result(string area, string name)
    {
        var expected = Fixtures.Expected(area, name);
        var result = OpenUiParser.Parse(Fixtures.Program(area, name)!, Fixtures.Library);
        var actual = Fixtures.Evaluate(result);

        var diffs = new List<string>();
        if (!Fixtures.Same(expected["root"], actual.Root))
        {
            diffs.Add($"root: expected {Fixtures.Format(expected["root"])}, got {Fixtures.Format(actual.Root)}");
        }
        if (!Fixtures.ErrorsMatch(expected["errors"]!.AsArray(), actual.Errors))
        {
            diffs.Add($"errors: expected {Fixtures.Format(expected["errors"])}, got [{string.Join(", ", actual.Errors.Select(e => $"{e.Code}@{e.StatementId}"))}]");
        }
        if (!Fixtures.SameSet(expected["unresolved"], result.Unresolved))
        {
            diffs.Add($"unresolved: expected {Fixtures.Format(expected["unresolved"])}, got [{string.Join(", ", result.Unresolved)}]");
        }
        if (!Fixtures.SameSet(expected["orphans"], result.Orphans))
        {
            diffs.Add($"orphans: expected {Fixtures.Format(expected["orphans"])}, got [{string.Join(", ", result.Orphans)}]");
        }
        if (expected["incomplete"]!.GetValue<bool>() != result.Incomplete)
        {
            diffs.Add($"incomplete: expected {expected["incomplete"]}, got {result.Incomplete}");
        }
        if (expected["state"] is { } state)
        {
            var actualState = Fixtures.Summarize(result.State.ToDictionary(s => s.Key, s => s.Value));
            if (!Fixtures.Same(state, actualState))
            {
                diffs.Add($"state: expected {Fixtures.Format(state)}, got {Fixtures.Format(actualState)}");
            }
        }
        if (name.Contains("-roundtrip-", StringComparison.Ordinal) && actual.Tree is { } tree)
        {
            var text = Fixtures.Serialize(tree);
            var again = Fixtures.Evaluate(OpenUiParser.Parse(text, Fixtures.Library)).Root;
            if (!Fixtures.Same(expected["root"], again))
            {
                diffs.Add($"roundtrip: {text} parses to {Fixtures.Format(again)}");
            }
        }

        diffs.ShouldBeEmpty();
    }
}
