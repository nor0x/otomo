using System.Collections.Frozen;
using System.Text.Json;
using Json.Schema;

namespace Otomo.Server.Home;

/// <summary>A problem found in a pack (spec 26 §6.3): the file (and JSON pointer after '#'), a code and a message.</summary>
public sealed record HomePackIssue(string Path, string Code, string Message, int? Line = null, int? Column = null);

/// <summary>The JSON Schemas of pack items (embedded from <c>Home/Schemas/</c>).</summary>
public static class HomeSchemas
{
    public const string Pack = "pack";
    public const string Theme = "theme";
    public const string Design = "design";
    public const string Block = "block";

    private static readonly FrozenDictionary<string, (string Text, JsonSchema Schema)> Schemas =
        new[] { Pack, Theme, Design, Block }.ToFrozenDictionary(k => k, Load);

    /// <summary>The schema text of an item kind.</summary>
    public static string SchemaText(string kind) => Schemas[kind].Text;

    /// <summary>Adds an issue per schema error of <paramref name="value"/>, located at <c>file#pointer</c>.</summary>
    public static void Validate(string kind, JsonElement value, string file, List<HomePackIssue> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        var result = Schemas[kind].Schema.Evaluate(value, new EvaluationOptions { OutputFormat = OutputFormat.List });
        if (result.IsValid)
        {
            return;
        }
        var before = errors.Count;
        var seen = new HashSet<(string, string)>();
        foreach (var detail in (result.Details ?? []).Prepend(result))
        {
            if (detail.Errors is not { Count: > 0 } found)
            {
                continue;
            }
            var pointer = detail.InstanceLocation.ToString();
            pointer = pointer.Length == 0 ? "/" : pointer.StartsWith('/') ? pointer : "/" + pointer.TrimStart('#', '/');
            foreach (var (keyword, message) in found)
            {
                if (seen.Add((pointer, message)))
                {
                    errors.Add(new HomePackIssue($"{file}#{pointer}", "schema", $"{message} ({keyword})"));
                }
            }
        }
        if (errors.Count == before)
        {
            errors.Add(new HomePackIssue(file, "schema", $"The file does not match the {kind} schema."));
        }
    }

    private static (string, JsonSchema) Load(string kind)
    {
        using var stream = typeof(HomeSchemas).Assembly.GetManifestResourceStream($"Otomo.Server.Home.{kind}.schema.json")
            ?? throw new InvalidOperationException($"The {kind} schema is not embedded.");
        using var reader = new StreamReader(stream);
        var text = reader.ReadToEnd();
        return (text, JsonSchema.FromText(text));
    }
}
