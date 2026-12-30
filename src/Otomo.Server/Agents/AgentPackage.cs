using System.IO.Compression;
using System.Text;
using Otomo.Core;
using Otomo.Core.Agents;
using YamlDotNet.Core;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Otomo.Server.Agents;

// The agent package format (spec 05 §5.2): agent.yaml + instructions.md, plus optional embedded skills, output type
// and sandbox template. References are by name or provider kind, never by ID, and nothing secret is included.

/// <summary><c>agent.yaml</c>, schema <c>otomo.agent/v1</c>. Missing sections use the <see cref="AgentConfig"/> defaults.</summary>
public sealed class AgentManifest
{
    public const string SchemaV1 = "otomo.agent/v1";

    public string Schema { get; set; } = SchemaV1;
    public string Name { get; set; } = "";
    public string? Slug { get; set; }
    public string? Description { get; set; }
    public AppearanceYaml? Appearance { get; set; }
    public ModelYaml? Model { get; set; }
    public HarnessYaml? Harness { get; set; }
    public ToolsYaml? Tools { get; set; }
    public List<string>? Skills { get; set; }
    public List<McpYaml>? McpServers { get; set; }
    public KnowledgeYaml? Knowledge { get; set; }
    public string? OutputType { get; set; }
    public SandboxYaml? Sandbox { get; set; }
    public BrowserYaml? Browser { get; set; }
    public ApprovalYaml? Approval { get; set; }
    public ContextYaml? Context { get; set; }
    public LimitsYaml? Limits { get; set; }
    public DelegationYaml? Delegation { get; set; }
    public WorkspaceControlYaml? WorkspaceControl { get; set; }
    public Dictionary<string, string>? Variables { get; set; }
}

public sealed class AppearanceYaml
{
    /// <summary>The face (spec 23 §4.1); an imported agent keeps it.</summary>
    public string? AvatarSeed { get; set; }

    public string? Color { get; set; }

    /// <summary>Read from older packages and kept; no longer written (D65).</summary>
    public string? Emoji { get; set; }
}

/// <summary>A model by provider kind; import picks a connection of that kind offering the model.</summary>
public sealed class ModelRefYaml
{
    public ProviderKind ProviderKind { get; set; }
    public string ModelId { get; set; } = "";
}

public sealed class ModelYaml
{
    public ModelRefYaml? Primary { get; set; }
    public List<ModelRefYaml>? Fallbacks { get; set; }
    public double? Temperature { get; set; }
    public int? MaxOutputTokens { get; set; }
    public ReasoningEffort? ReasoningEffort { get; set; }
}

public sealed class HarnessYaml
{
    public HarnessKind Kind { get; set; }
    public ExternalCliYaml? ExternalCli { get; set; }
}

/// <summary>External CLI settings without the API key secret.</summary>
public sealed class ExternalCliYaml
{
    public ExternalCliKind Cli { get; set; }
    public string? Model { get; set; }
    public string? CliVersion { get; set; }
    public ExternalCliAuth Auth { get; set; }
    public ExternalPermissionMode PermissionMode { get; set; }
    public List<string>? ExtraArgs { get; set; }
}

public sealed class ToolsYaml
{
    public List<string>? EnabledBuiltins { get; set; }
    public Dictionary<string, ToolApprovalOverride>? Overrides { get; set; }
}

/// <summary>An MCP binding by server name; server definitions are not exported (they may hold secrets).</summary>
public sealed class McpYaml
{
    public string Name { get; set; } = "";
    public List<string>? AllowedTools { get; set; }
}

public sealed class KnowledgeYaml
{
    public bool? AutoRetrieve { get; set; }
    public int? AutoRetrieveTopK { get; set; }
    public bool? AllowWrite { get; set; }
}

public sealed class SandboxYaml
{
    public bool? Enabled { get; set; }

    /// <summary>Sandbox template name; empty means the workspace default.</summary>
    public string? Template { get; set; }
    public ResourcesYaml? Resources { get; set; }
    public int? IdleSuspendMinutes { get; set; }

    /// <summary>Names of the agent's secret variables (spec 32 §6.6); their secrets are never part of a package.</summary>
    public List<string>? SecretEnv { get; set; }
}

public sealed class ResourcesYaml
{
    public double? CpuLimit { get; set; }
    public int? MemoryMb { get; set; }
    public int? DiskGb { get; set; }
    public int? PidsLimit { get; set; }
}

public sealed class BrowserYaml
{
    public BrowserMode? Mode { get; set; }
}

public sealed class ApprovalYaml
{
    public ApprovalMode? Mode { get; set; }
    public List<string>? Allow { get; set; }
    public List<string>? Block { get; set; }
    public ModelRefYaml? AutoApproverModel { get; set; }
    public int? TimeoutMinutes { get; set; }
}

public sealed class ContextYaml
{
    public int? CompactAtPercent { get; set; }
    public int? KeepRecentTurns { get; set; }
    public int? MaxToolResultChars { get; set; }
}

public sealed class LimitsYaml
{
    public int? MaxSteps { get; set; }
    public int? MaxDurationMinutes { get; set; }
    public decimal? MaxCostUsd { get; set; }
}

public sealed class DelegationYaml
{
    public bool? Enabled { get; set; }

    /// <summary>Agent slugs.</summary>
    public List<string>? AllowedAgents { get; set; }
    public int? MaxDepth { get; set; }
}

public sealed class WorkspaceControlYaml
{
    public bool? Enabled { get; set; }
}

/// <summary><c>output-type.yaml</c>: an embedded custom output type (spec 14), without its template file.</summary>
public sealed class OutputTypeYaml
{
    public string Name { get; set; } = "";
    public OutputKind Kind { get; set; }
    public string? Description { get; set; }
    public string? Contract { get; set; }
    public string? JsonSchema { get; set; }
}

/// <summary><c>sandbox-template.yaml</c>: an embedded sandbox template (spec 09), without secret references.</summary>
public sealed class SandboxTemplateYaml
{
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string? BaseImage { get; set; }
    public string? DockerfileFragment { get; set; }
    public string? SetupScript { get; set; }
    public string? StartupScript { get; set; }
    public Dictionary<string, string>? EnvVars { get; set; }
    public List<RepoYaml>? Repos { get; set; }
}

public sealed class RepoYaml
{
    public string Url { get; set; } = "";
    public string? Branch { get; set; }
    public string Path { get; set; } = "";
}

/// <summary>An agent package in memory.</summary>
public sealed class AgentPackage
{
    public const long MaxPackageBytes = 50L * 1024 * 1024;
    private const long MaxUncompressedBytes = 100L * 1024 * 1024;
    private const int MaxEntries = 2000;

    public AgentManifest Manifest { get; init; } = new();
    public string Instructions { get; init; } = "";

    /// <summary>Embedded skills by folder name: path inside the skill folder → content.</summary>
    public Dictionary<string, Dictionary<string, byte[]>> Skills { get; init; } = new(StringComparer.Ordinal);
    public OutputTypeYaml? OutputType { get; init; }
    public SandboxTemplateYaml? SandboxTemplate { get; init; }

    private static readonly IDeserializer Deserializer = new DeserializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .IgnoreUnmatchedProperties()
        .Build();

    private static readonly ISerializer Serializer = new SerializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitNull | DefaultValuesHandling.OmitEmptyCollections)
        .DisableAliases()
        .WithNewLine("\n")
        .Build();

    public static string ToYaml(object value) => Serializer.Serialize(value);

    /// <summary>Parses YAML into a fixed type. Custom tags and anchors to other types are rejected by the typed parser.</summary>
    public static T FromYaml<T>(string yaml, string fileName)
    {
        try
        {
            return Deserializer.Deserialize<T>(yaml) ?? throw Invalid($"{fileName} is empty.");
        }
        catch (YamlException ex)
        {
            throw Invalid($"{fileName} is not valid: {ex.Message}");
        }
    }

    /// <summary>Writes <c>&lt;slug&gt;/agent.yaml</c>, <c>instructions.md</c> and the embedded items.</summary>
    public byte[] ToZip()
    {
        var root = string.IsNullOrWhiteSpace(Manifest.Slug) ? "agent" : Manifest.Slug;
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write(zip, $"{root}/agent.yaml", Encoding.UTF8.GetBytes(ToYaml(Manifest)));
            Write(zip, $"{root}/instructions.md", Encoding.UTF8.GetBytes(Instructions));
            foreach (var (skill, files) in Skills)
            {
                foreach (var (path, content) in files)
                {
                    Write(zip, $"{root}/skills/{skill}/{path}", content);
                }
            }
            if (OutputType is not null)
            {
                Write(zip, $"{root}/output-type.yaml", Encoding.UTF8.GetBytes(ToYaml(OutputType)));
            }
            if (SandboxTemplate is not null)
            {
                Write(zip, $"{root}/sandbox-template.yaml", Encoding.UTF8.GetBytes(ToYaml(SandboxTemplate)));
            }
        }
        return buffer.ToArray();

        static void Write(ZipArchive zip, string path, byte[] content)
        {
            var entry = zip.CreateEntry(path, CompressionLevel.Optimal);
            using var stream = entry.Open();
            stream.Write(content);
        }
    }

    /// <summary>
    /// Reads a package zip (spec 05 §8: untrusted input). Files may sit at the zip root or in one top-level folder.
    /// Absolute paths, <c>..</c> segments, too many entries and oversized content are rejected with <c>invalid_package</c>.
    /// </summary>
    public static async Task<AgentPackage> ReadZipAsync(Stream stream, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        try
        {
            await using var zip = await ZipArchive.CreateAsync(stream, ZipArchiveMode.Read, leaveOpen: true, entryNameEncoding: null, ct);
            if (zip.Entries.Count > MaxEntries)
            {
                throw Invalid($"The package has more than {MaxEntries} files.");
            }
            long total = 0;
            foreach (var entry in zip.Entries)
            {
                var path = entry.FullName.Replace('\\', '/');
                if (path.StartsWith('/') || path.Contains(':', StringComparison.Ordinal) || path.Split('/').Any(s => s is ".." or "."))
                {
                    throw Invalid($"The package contains an unsafe path: {entry.FullName}");
                }
                if (path.EndsWith('/'))
                {
                    continue; // folder entry
                }
                total += entry.Length;
                if (total > MaxUncompressedBytes)
                {
                    throw Invalid("The package is too large when unpacked.");
                }
                await using var content = await entry.OpenAsync(ct);
                using var copy = new MemoryStream();
                await content.CopyToAsync(copy, ct);
                if (copy.Length != entry.Length)
                {
                    throw Invalid($"The package entry {entry.FullName} is corrupt.");
                }
                files[path] = copy.ToArray();
            }
        }
        catch (InvalidDataException ex)
        {
            throw Invalid("The file is not a valid zip archive: " + ex.Message);
        }
        return FromFiles(files);
    }

    /// <summary>Builds a package from relative paths (zip entries or embedded template resources).</summary>
    public static AgentPackage FromFiles(IReadOnlyDictionary<string, byte[]> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        var manifestPath = files.Keys.Where(p => p == "agent.yaml" || (p.EndsWith("/agent.yaml", StringComparison.Ordinal) && p.Count(c => c == '/') == 1))
            .OrderBy(p => p.Length).FirstOrDefault() ?? throw Invalid("The package has no agent.yaml.");
        var root = manifestPath[..^"agent.yaml".Length];
        string? Text(string name) => files.TryGetValue(root + name, out var bytes) ? Encoding.UTF8.GetString(bytes) : null;

        var manifest = FromYaml<AgentManifest>(Text("agent.yaml")!, "agent.yaml");
        if (manifest.Schema != AgentManifest.SchemaV1)
        {
            throw Invalid($"Unsupported package schema '{manifest.Schema}'; this server reads {AgentManifest.SchemaV1}.", "unsupported_package_schema");
        }
        if (string.IsNullOrWhiteSpace(manifest.Name))
        {
            throw Invalid("agent.yaml needs a name.");
        }

        var skills = new Dictionary<string, Dictionary<string, byte[]>>(StringComparer.Ordinal);
        foreach (var (path, content) in files)
        {
            if (!path.StartsWith(root + "skills/", StringComparison.Ordinal))
            {
                continue;
            }
            var rest = path[(root.Length + "skills/".Length)..];
            var slash = rest.IndexOf('/', StringComparison.Ordinal);
            if (slash <= 0)
            {
                continue;
            }
            var skill = rest[..slash];
            if (!skills.TryGetValue(skill, out var skillFiles))
            {
                skills[skill] = skillFiles = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            }
            skillFiles[rest[(slash + 1)..]] = content;
        }

        var outputType = Text("output-type.yaml") is { } outputYaml ? FromYaml<OutputTypeYaml>(outputYaml, "output-type.yaml") : null;
        var template = Text("sandbox-template.yaml") is { } templateYaml ? FromYaml<SandboxTemplateYaml>(templateYaml, "sandbox-template.yaml") : null;
        return new AgentPackage
        {
            Manifest = manifest,
            Instructions = Text("instructions.md") ?? "",
            Skills = skills,
            OutputType = outputType,
            SandboxTemplate = template,
        };
    }

    private static OtomoException Invalid(string message, string code = "invalid_package") => OtomoException.Validation(code, message);
}
