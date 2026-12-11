using System.Reflection;
using Otomo.Core;
using Otomo.Core.Agents;

namespace Otomo.Server.Agents;

public sealed record AgentTemplateDto(string Key, string Name, string Description, AgentAppearance Appearance, AgentRequirements Requirements);

/// <summary>
/// Built-in agent templates (spec 05 §6.6): agent packages embedded under <c>AgentTemplates/&lt;key&gt;/</c> and
/// instantiated through the import path, so a template behaves exactly like an imported package.
/// </summary>
public sealed class AgentTemplates(AgentPackageService packages)
{
    /// <summary>Gallery order.</summary>
    public static readonly string[] Keys = ["assistant", "researcher", "coder", "analyst", "writer", "claude-code"];

    private static readonly Lazy<IReadOnlyDictionary<string, AgentPackage>> Packages = new(Load);

    public static IReadOnlyList<AgentTemplateDto> List() =>
    [
        .. Keys.Select(key =>
        {
            var m = Packages.Value[key].Manifest;
            return new AgentTemplateDto(key, m.Name, m.Description ?? "",
                new AgentAppearance { Emoji = m.Appearance?.Emoji ?? new AgentAppearance().Emoji, Color = m.Appearance?.Color ?? new AgentAppearance().Color },
                AgentRequirements.Compute(RequirementsConfig(m), new AgentReferenceFacts()));
        }),
    ];

    public static AgentPackage Get(string key) =>
        Packages.Value.TryGetValue(key, out var package)
            ? package
            : throw OtomoException.NotFound("template_not_found", $"There is no agent template '{key}'.");

    public Task<AgentImportResult> InstantiateAsync(
        string key, string? name, string? slug, string? description, AgentAppearance? appearance, CancellationToken ct) =>
        packages.ImportAsync(Get(key), new AgentImportOptions(name, slug, description, appearance, SourceTemplateKey: key), ct);

    /// <summary>The parts of a template that decide its requirements, without resolving any names.</summary>
    private static AgentConfig RequirementsConfig(AgentManifest m) => new()
    {
        Harness = new HarnessConfig { Kind = m.Harness?.Kind ?? HarnessKind.Native },
        Tools = new ToolSettings { EnabledBuiltins = m.Tools?.EnabledBuiltins?.ToArray() ?? BuiltinToolNames.DefaultSet },
        Browser = new BrowserSettings { Mode = m.Browser?.Mode ?? BrowserMode.Off },
    };

    private static Dictionary<string, AgentPackage> Load()
    {
        var assembly = typeof(AgentTemplates).Assembly;
        var result = new Dictionary<string, AgentPackage>(StringComparer.Ordinal);
        var resources = assembly.GetManifestResourceNames()
            .Select(n => (Name: n, Path: n.Replace('\\', '/')))
            .Where(r => r.Path.StartsWith("AgentTemplates/", StringComparison.Ordinal))
            .ToList();
        foreach (var key in Keys)
        {
            var prefix = $"AgentTemplates/{key}/";
            var files = resources.Where(r => r.Path.StartsWith(prefix, StringComparison.Ordinal))
                .ToDictionary(r => r.Path[prefix.Length..], r => Read(assembly, r.Name), StringComparer.Ordinal);
            result[key] = AgentPackage.FromFiles(files);
        }
        return result;
    }

    private static byte[] Read(Assembly assembly, string name)
    {
        using var stream = assembly.GetManifestResourceStream(name)!;
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }
}
