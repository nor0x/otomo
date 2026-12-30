using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using Otomo.Core;

namespace Otomo.Server.Workspaces;

/// <summary>A reference to a secret by name: values never travel (spec 20 §6.5). On import the name is looked up.</summary>
public sealed record SecretPlaceholder(string Secret);

public sealed record WorkspaceManifest(string Schema, DateTimeOffset ExportedAt, string ServerVersion, string WorkspaceName)
{
    public const string SchemaV1 = "otomo.workspace/v1";
}

public sealed record OutputTypePackage(
    string Name, OutputKind Kind, string? Description, string? Contract, string? JsonSchema, string? Skill, OutputValidation? Validation);

public sealed record TemplateRepoPackage(string Url, string? Branch, string Path, SecretPlaceholder? Credential);

public sealed record SandboxTemplatePackage(
    string Name, string? Description, string? BaseImage, string? DockerfileFragment, string? SetupScript, string? StartupScript,
    Dictionary<string, string>? EnvVars, Dictionary<string, SecretPlaceholder>? SecretEnvVars, TemplateRepoPackage[]? Repos);

public sealed record McpServerPackage(
    string Name, McpTransport Transport, string? Command, string[]? Args, Dictionary<string, string>? Env,
    Dictionary<string, SecretPlaceholder>? SecretEnv, string? Url, Dictionary<string, string>? Headers,
    Dictionary<string, SecretPlaceholder>? SecretHeaders, McpAuth Auth, SecretPlaceholder? BearerToken, ToolApprovalOverride DefaultApproval, bool Enabled);

public sealed record JobTriggerPackage(JobTriggerKind Kind, string? CronExpression, string? TimeZone, bool Enabled);

/// <summary>A job; its agent and output type by slug and name. Webhook tokens are never exported.</summary>
public sealed record JobPackage(
    string Name, string Agent, string? Description, string PromptTemplate, JobThreadPolicy ThreadPolicy, string? OutputType,
    JobConcurrencyPolicy ConcurrencyPolicy, int MaxAttempts, int TimeoutMinutes, bool Enabled, JobTriggerPackage[] Triggers);

public sealed record SlashCommandPackage(string Name, string? Description, string PromptTemplate, string? Agent, bool Enabled);

/// <summary>A preference document; <c>References</c> maps agent and job IDs in it to slugs and names, to remap on import.</summary>
public sealed record PreferencePackage(string Key, JsonElement Value, Dictionary<string, string>? Agents, Dictionary<string, string>? Jobs);

/// <summary>
/// The workspace configuration package (spec 20 §6.5): a zip with <c>workspace.json</c>, agents as agent packages
/// (<c>agents/&lt;slug&gt;.zip</c>, spec 05 §5.2), skills as skill zips (<c>skills/&lt;name&gt;.zip</c>), and one JSON file per output
/// type, sandbox template, MCP server and job, plus <c>slash-commands.json</c> and <c>preferences/&lt;key&gt;.json</c>. It never
/// contains secret values or webhook tokens; secret references are <see cref="SecretPlaceholder"/>s.
/// </summary>
public sealed class WorkspacePackage
{
    public const long MaxPackageBytes = 100L * 1024 * 1024;
    public const int MaxEntries = 10_000;

    /// <summary>The end-of-central-directory record: no zip is shorter.</summary>
    private const int EmptyZipLength = 22;

    public WorkspaceManifest Manifest { get; set; } = new(WorkspaceManifest.SchemaV1, DateTimeOffset.MinValue, "", "");
    public Dictionary<string, byte[]> Agents { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, byte[]> Skills { get; } = new(StringComparer.Ordinal);
    public List<OutputTypePackage> OutputTypes { get; } = [];
    public List<SandboxTemplatePackage> SandboxTemplates { get; } = [];
    public List<McpServerPackage> McpServers { get; } = [];
    public List<JobPackage> Jobs { get; } = [];
    public List<SlashCommandPackage> SlashCommands { get; } = [];
    public List<PreferencePackage> Preferences { get; } = [];

    /// <summary>Agents' secret variables by agent slug (spec 32 §6.6): name → secret placeholder.</summary>
    public Dictionary<string, Dictionary<string, SecretPlaceholder>> AgentSecretEnv { get; } = new(StringComparer.Ordinal);

    /// <summary>Home packs as pack zips by key (spec 26 §6.9): the local pack (<c>local/local</c>) and the installed ones.</summary>
    public Dictionary<string, byte[]> HomePacks { get; } = new(StringComparer.Ordinal);

    /// <summary>Where the installed home packs came from, for updates.</summary>
    public Dictionary<string, HomePackSource> HomePackSources { get; } = new(StringComparer.Ordinal);

    public byte[] ToZip()
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write(zip, "workspace.json", Json(Manifest));
            foreach (var (slug, content) in Agents)
            {
                Write(zip, $"agents/{slug}.zip", content);
            }
            foreach (var (name, content) in Skills)
            {
                Write(zip, $"skills/{name}.zip", content);
            }
            foreach (var item in OutputTypes)
            {
                Write(zip, $"output-types/{FileName(item.Name)}.json", Json(item));
            }
            foreach (var item in SandboxTemplates)
            {
                Write(zip, $"sandbox-templates/{FileName(item.Name)}.json", Json(item));
            }
            foreach (var item in McpServers)
            {
                Write(zip, $"mcp-servers/{FileName(item.Name)}.json", Json(item));
            }
            foreach (var item in Jobs)
            {
                Write(zip, $"jobs/{FileName(item.Name)}.json", Json(item));
            }
            Write(zip, "slash-commands.json", Json(SlashCommands));
            if (AgentSecretEnv.Count > 0)
            {
                Write(zip, "agent-secret-env.json", Json(AgentSecretEnv));
            }
            foreach (var item in Preferences)
            {
                Write(zip, $"preferences/{FileName(item.Key)}.json", Json(item));
            }
            foreach (var (key, content) in HomePacks)
            {
                Write(zip, $"home/{key}.zip", content);
            }
            if (HomePackSources.Count > 0)
            {
                Write(zip, "home/sources.json", Json(HomePackSources));
            }
        }
        return buffer.ToArray();
    }

    /// <summary>Reads a package (untrusted: size and entry limits, no paths outside the known folders, unknown files ignored).</summary>
    public static async Task<WorkspacePackage> ReadZipAsync(Stream stream, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (stream.CanSeek && stream.Length - stream.Position < EmptyZipLength)
        {
            throw Invalid("The file is not a zip archive.");
        }
        var package = new WorkspacePackage();
        var sawManifest = false;
        try
        {
            await using var zip = await ZipArchive.CreateAsync(stream, ZipArchiveMode.Read, leaveOpen: true, entryNameEncoding: null, ct);
            if (zip.Entries.Count > MaxEntries)
            {
                throw Invalid("The package has too many files.");
            }
            long total = 0;
            foreach (var entry in zip.Entries)
            {
                var name = entry.FullName.Replace('\\', '/');
                if (name.EndsWith('/'))
                {
                    continue;
                }
                if (name.StartsWith('/') || name.Split('/').Any(p => p is "" or "." or ".."))
                {
                    throw Invalid($"The package has an unsafe path: {entry.FullName}");
                }
                total += entry.Length;
                if (total > MaxPackageBytes)
                {
                    throw Invalid("The package is too large.");
                }
                var bytes = await ReadAsync(entry, ct);
                var parts = name.Split('/');
                switch (parts)
                {
                    case ["workspace.json"]:
                        package.Manifest = Parse<WorkspaceManifest>(bytes, name);
                        sawManifest = true;
                        break;
                    case ["agents", var file] when file.EndsWith(".zip", StringComparison.Ordinal):
                        package.Agents[file[..^4]] = bytes;
                        break;
                    case ["skills", var file] when file.EndsWith(".zip", StringComparison.Ordinal):
                        package.Skills[file[..^4]] = bytes;
                        break;
                    case ["output-types", var file] when file.EndsWith(".json", StringComparison.Ordinal):
                        package.OutputTypes.Add(Parse<OutputTypePackage>(bytes, name));
                        break;
                    case ["sandbox-templates", var file] when file.EndsWith(".json", StringComparison.Ordinal):
                        package.SandboxTemplates.Add(Parse<SandboxTemplatePackage>(bytes, name));
                        break;
                    case ["mcp-servers", var file] when file.EndsWith(".json", StringComparison.Ordinal):
                        package.McpServers.Add(Parse<McpServerPackage>(bytes, name));
                        break;
                    case ["jobs", var file] when file.EndsWith(".json", StringComparison.Ordinal):
                        package.Jobs.Add(Parse<JobPackage>(bytes, name));
                        break;
                    case ["slash-commands.json"]:
                        package.SlashCommands.AddRange(Parse<List<SlashCommandPackage>>(bytes, name));
                        break;
                    case ["agent-secret-env.json"]:
                        foreach (var (slug, map) in Parse<Dictionary<string, Dictionary<string, SecretPlaceholder>>>(bytes, name))
                        {
                            package.AgentSecretEnv[slug] = map;
                        }
                        break;
                    case ["preferences", var file] when file.EndsWith(".json", StringComparison.Ordinal):
                        package.Preferences.Add(Parse<PreferencePackage>(bytes, name));
                        break;
                    case ["home", "sources.json"]:
                        foreach (var (key, source) in Parse<Dictionary<string, HomePackSource>>(bytes, name))
                        {
                            package.HomePackSources[key] = source;
                        }
                        break;
                    case ["home", var author, var file] when file.EndsWith(".zip", StringComparison.Ordinal):
                        package.HomePacks[$"{author}/{file[..^4]}"] = bytes;
                        break;
                    default:
                        break; // from a newer server: ignored
                }
            }
        }
        catch (InvalidDataException)
        {
            throw Invalid("The file is not a zip archive.");
        }
        if (!sawManifest || package.Manifest.Schema != WorkspaceManifest.SchemaV1)
        {
            throw Invalid("The zip is not an otomo workspace package (workspace.json with schema otomo.workspace/v1).");
        }
        return package;
    }

    /// <summary>A file name for an item name: unsafe characters become <c>_</c>; the name itself is inside the file.</summary>
    private static string FileName(string name)
    {
        var safe = new string([.. name.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_')]).Trim('.');
        return safe.Length == 0 ? "item" : safe;
    }

    private static byte[] Json<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Indented);

    private static readonly JsonSerializerOptions Indented = new(OtomoJson.Options) { WriteIndented = true, NewLine = "\n" };

    private static T Parse<T>(byte[] bytes, string name)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(bytes, OtomoJson.Options) ?? throw Invalid($"{name} is empty.");
        }
        catch (JsonException ex)
        {
            throw Invalid($"{name} is not valid: {ex.Message}");
        }
    }

    private static async Task<byte[]> ReadAsync(ZipArchiveEntry entry, CancellationToken ct)
    {
        await using var data = await entry.OpenAsync(ct);
        using var copy = new MemoryStream();
        await data.CopyToAsync(copy, ct);
        if (copy.Length != entry.Length)
        {
            throw Invalid($"The package entry {entry.FullName} is corrupt.");
        }
        return copy.ToArray();
    }

    private static void Write(ZipArchive zip, string path, byte[] content)
    {
        var entry = zip.CreateEntry(path, CompressionLevel.Optimal);
        using var stream = entry.Open();
        stream.Write(content);
    }

    private static OtomoException Invalid(string message) => OtomoException.Validation("invalid_package", message);

    /// <summary>Replaces every string in <paramref name="value"/> that is a key of <paramref name="map"/> (IDs to remap).</summary>
    public static JsonElement Remap(JsonElement value, IReadOnlyDictionary<string, string> map)
    {
        ArgumentNullException.ThrowIfNull(map);
        var node = Walk(JsonNode.Parse(value.GetRawText()), map);
        return JsonSerializer.SerializeToElement(node, OtomoJson.Options);

        static JsonNode? Walk(JsonNode? node, IReadOnlyDictionary<string, string> map) => node switch
        {
            JsonObject obj => new JsonObject(obj.Select(p => KeyValuePair.Create(p.Key, Walk(p.Value, map)))),
            JsonArray array => new JsonArray([.. array.Select(n => Walk(n, map))]),
            JsonValue v when v.TryGetValue<string>(out var s) && map.TryGetValue(s, out var replacement) => JsonValue.Create(replacement),
            _ => node?.DeepClone(),
        };
    }
}
