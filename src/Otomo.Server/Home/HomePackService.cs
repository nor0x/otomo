using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entities;
using Otomo.Persistence;
using Otomo.Server.Api;
using Otomo.Server.Hosting;
using Otomo.Server.Preferences;

namespace Otomo.Server.Home;

/// <summary>
/// Home packs (spec 26 §4, HD-02): the built-in pack from the assembly, the workspace's local pack (created on first
/// use) and installed packs. Every save is a new immutable version whose files are blobs referenced by
/// <see cref="FileObject"/>s; the last <see cref="KeepVersions"/> versions are kept. Only the local pack is written
/// through the API; installed packs change by installing them again (HD-10).
/// </summary>
public sealed partial class HomePackService(
    OtomoDbContext db,
    IBlobStore blobs,
    IEventPublisher events,
    IOptions<OtomoServerOptions> options)
{
    public const string UpdatedEvent = "home.pack.updated";

    /// <summary>Versions kept per pack; older ones are deleted on the next save, never the current one.</summary>
    public const int KeepVersions = 50;

    private long MaxPackBytes => options.Value.Home.MaxPackBytes;

    /// <summary>A pack at one version: the built-in pack has no row and no stored files.</summary>
    /// <summary>
    /// A pack at one version: the built-in pack has no row and no stored files. <see cref="Draft"/> holds unsaved files
    /// laid over the stored ones (the editor's preview, §6.4); a path mapped to null is deleted.
    /// </summary>
    private sealed record Snapshot(Guid Id, string Key, HomePackKind Kind, int Number, JsonElement Manifest, IReadOnlyList<HomePackFile>? Stored, HomePack? Row)
    {
        public bool IsBuiltIn => Row is null;

        public IReadOnlyDictionary<string, byte[]?>? Draft { get; init; }
    }

    // ---- Reading ----

    /// <summary>The built-in pack first, then the stored packs, most recently changed first.</summary>
    public async Task<CursorPage<HomePackSummaryDto>> ListAsync(PageRequest page, CancellationToken ct)
    {
        await EnsureLocalAsync(ct);
        var query = db.HomePacks.AsNoTracking();
        if (page.After is { } after)
        {
            var key = new DateTimeOffset(after.SortKey, TimeSpan.Zero);
            query = query.Where(p => p.UpdatedAt < key || (p.UpdatedAt == key && p.Id.CompareTo(after.Id) < 0));
        }
        var rows = await query.OrderByDescending(p => p.UpdatedAt).ThenByDescending(p => p.Id).Take(page.Limit + 1).ToListAsync(ct);
        var ids = rows.Select(r => r.Id).ToList();
        var manifests = (await db.HomePackVersions.AsNoTracking()
                .Where(v => ids.Contains(v.PackId) && db.HomePacks.Any(p => p.Id == v.PackId && p.CurrentVersionNumber == v.Number))
                .Select(v => new { v.PackId, v.Manifest })
                .ToListAsync(ct))
            .ToDictionary(v => v.PackId, v => v.Manifest);
        var result = page.ToPage(rows, r => Cursor.From(r.UpdatedAt, r.Id), r => Summary(r.Id, r.Key, r.Kind, r.Title, r.Author, r.Version,
            r.CurrentVersionNumber, manifests.GetValueOrDefault(r.Id), r.UpdatedAt));
        if (page.After is null)
        {
            var builtIn = BuiltIn();
            var summary = Summary(builtIn.Id, builtIn.Key, builtIn.Kind, Text(builtIn.Manifest, "title"), Author(builtIn.Manifest),
                Text(builtIn.Manifest, "version"), builtIn.Number, builtIn.Manifest, null);
            result = result with { Items = [summary, .. result.Items] };
        }
        return result;
    }

    /// <summary>A pack with its current manifest, items and files, and its concurrency stamp (0 for the built-in pack).</summary>
    public async Task<(HomePackDto Pack, int Stamp)> GetAsync(Guid id, CancellationToken ct)
    {
        var snapshot = await SnapshotAsync(id, null, ct);
        var files = snapshot.Stored is { } stored
            ? stored.Select(f => new HomePackFileDto(f.Path, f.MediaType, f.SizeBytes, f.Sha256)).ToList()
            : BuiltInHomePack.FileList.Select(f => new HomePackFileDto(f.Path, f.MediaType, f.SizeBytes, f.Sha256)).ToList();
        var row = snapshot.Row;
        var dto = new HomePackDto(snapshot.Id, snapshot.Key, snapshot.Kind, row?.Title ?? Text(snapshot.Manifest, "title"),
            row?.Author ?? Author(snapshot.Manifest), row?.Version ?? Text(snapshot.Manifest, "version"), snapshot.Number,
            snapshot.Manifest, ItemsOf(snapshot), files, UpdateAvailable(row), row?.Source, row?.UpdatedAt);
        return (dto, row?.ConcurrencyStamp ?? 0);
    }

    /// <summary>The concurrency stamp of a pack, for <c>If-Match</c>.</summary>
    public async Task<int> StampAsync(Guid id, CancellationToken ct)
    {
        if (id == WellKnownIds.BuiltInHomePack)
        {
            return 0;
        }
        return await db.HomePacks.AsNoTracking().Where(p => p.Id == id).Select(p => (int?)p.ConcurrencyStamp).FirstOrDefaultAsync(ct)
            ?? throw PackNotFound(id.ToString());
    }

    /// <summary>The kept versions of a pack, newest first.</summary>
    public async Task<IReadOnlyList<HomePackVersionDto>> VersionsAsync(Guid id, CancellationToken ct)
    {
        if (id == WellKnownIds.BuiltInHomePack)
        {
            return [new HomePackVersionDto(BuiltInHomePack.VersionNumber, null, null, null, DateTimeOffset.UnixEpoch,
                BuiltInHomePack.FileList.Count, BuiltInHomePack.FileList.Sum(f => f.SizeBytes))];
        }
        await RowAsync(id, tracking: false, ct);
        var versions = await db.HomePackVersions.AsNoTracking().Where(v => v.PackId == id).OrderByDescending(v => v.Number).ToListAsync(ct);
        return [.. versions.Select(v => new HomePackVersionDto(v.Number, v.ChangeNote, v.CreatedByUserId, v.CreatedByAgentId, v.CreatedAt,
            v.Files.Length, v.Files.Sum(f => f.SizeBytes)))];
    }

    /// <summary>One file of a version (<paramref name="version"/> is a number or <c>current</c>). HTML is never served here.</summary>
    public async Task<(Stream Content, string MediaType)> OpenFileAsync(Guid id, string version, string path, CancellationToken ct)
    {
        int? number = version == "current" ? null
            : int.TryParse(version, out var n) && n > 0 ? n
            : throw OtomoException.Validation("invalid_version", "The version is a number or 'current'.");
        if (path.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
        {
            throw OtomoException.Forbidden("not_served", "Block documents are served only through the block frame endpoint (spec 26 §5.6).");
        }
        var snapshot = await SnapshotAsync(id, number, ct);
        if (snapshot.IsBuiltIn)
        {
            return BuiltInHomePack.Files.TryGetValue(path, out var bytes)
                ? (new MemoryStream(bytes, writable: false), HomePackPaths.MediaType(path))
                : throw FileNotFound(path);
        }
        var file = snapshot.Stored!.FirstOrDefault(f => f.Path == path) ?? throw FileNotFound(path);
        return (await blobs.OpenReadAsync(file.Sha256, ct), file.MediaType);
    }

    // ---- Writing the local pack ----

    /// <summary>
    /// Applies changes to the local pack and saves them as a new version. <paramref name="ifMatch"/> is the stamp the
    /// writer saw. The local pack's <c>pack.json</c> follows its files and cannot be written.
    /// </summary>
    public async Task<(HomePackWriteResultDto Result, int Stamp)> WriteAsync(
        Guid id, WriteHomeFilesRequest request, int ifMatch, HomeActor actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var changes = Decode(request.Files);
        var pack = await WritableAsync(id, ct);
        if (pack.ConcurrencyStamp != ifMatch)
        {
            throw Conflict();
        }
        var current = await CurrentVersionAsync(pack, ct);
        var files = await ReadAllAsync(current.Files, ct);
        foreach (var (path, bytes) in changes)
        {
            if (bytes is null)
            {
                files.Remove(path);
            }
            else
            {
                files[path] = bytes;
            }
        }
        var (version, validation) = await CommitAsync(pack, files, current.Files, Note(request.ChangeNote, changes.Count), actor, ct);
        return (new HomePackWriteResultDto(version.Number, validation.Warnings, validation.Removed), pack.ConcurrencyStamp);
    }

    /// <summary>
    /// Checks a pack with changes applied, as <see cref="WriteAsync"/> would, and saves nothing (spec 26 §6.3). Works on
    /// every pack, so an installed or built-in pack can be checked too; with no changes it checks the pack as it is.
    /// </summary>
    public async Task<HomePackValidationDto> ValidateAsync(Guid id, WriteHomeFilesRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var changes = Decode(request.Files, allowEmpty: true);
        var snapshot = await SnapshotAsync(id, null, ct);
        var files = snapshot.IsBuiltIn ? new Dictionary<string, byte[]>(BuiltInHomePack.Files, StringComparer.Ordinal) : await ReadAllAsync(snapshot.Stored!, ct);
        foreach (var (path, bytes) in changes)
        {
            if (bytes is null)
            {
                files.Remove(path);
            }
            else
            {
                files[path] = bytes;
            }
        }
        if (snapshot.Kind == HomePackKind.Local)
        {
            files.Remove(HomePackPaths.Manifest);
            files[HomePackPaths.Manifest] = HomePackValidator.LocalManifest(files);
        }
        var validation = await ValidateFilesAsync(files, ct);
        return new HomePackValidationDto(validation.IsValid, validation.Errors, validation.Warnings, validation.Removed);
    }

    /// <summary>Saves the files of an earlier version of the local pack as a new version.</summary>
    public async Task<(HomePackWriteResultDto Result, int Stamp)> RestoreAsync(Guid id, int number, HomeActor actor, CancellationToken ct)
    {
        var pack = await WritableAsync(id, ct);
        var current = await CurrentVersionAsync(pack, ct);
        var old = await db.HomePackVersions.AsNoTracking().FirstOrDefaultAsync(v => v.PackId == id && v.Number == number, ct)
            ?? throw OtomoException.NotFound("version_not_found", $"The pack has no version {number} (only the last {KeepVersions} are kept).");
        var files = await ReadAllAsync(old.Files, ct);
        var (version, validation) = await CommitAsync(pack, files, current.Files, $"Restored version {number}", actor, ct);
        return (new HomePackWriteResultDto(version.Number, validation.Warnings, validation.Removed), pack.ConcurrencyStamp);
    }

    /// <summary>
    /// Copies a design into the local pack (spec 26 §6.4 "clone to customize") with its template, CSS and preview, the
    /// theme and script blocks it uses from its own pack, and the assets those files name. Names already taken in the
    /// local pack get a suffix; an explicit <c>newName</c> that is taken is <c>409 name_taken</c>.
    /// </summary>
    public async Task<CloneHomeDesignResultDto> CloneAsync(CloneHomeDesignRequest request, HomeActor actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var reference = HomeRef.Parse(request.Ref);
        if (request.NewName is { } wanted && !HomeRef.IsName(wanted))
        {
            throw OtomoException.Validation("invalid_name", "A name has 1 to 40 characters: lowercase letters, digits and '-'.");
        }
        var source = await SnapshotByKeyAsync(reference.PackKey, ct);
        var sourceFiles = source.IsBuiltIn ? new Dictionary<string, byte[]>(BuiltInHomePack.Files) : await ReadAllAsync(source.Stored!, ct);
        var designFile = $"designs/{reference.Name}.json";
        if (!ItemsOf(source).Any(i => i.Kind == "design" && i.Name == reference.Name) || !sourceFiles.TryGetValue(designFile, out var designBytes))
        {
            throw OtomoException.NotFound("item_not_found", $"{reference.PackKey} has no design '{reference.Name}'.");
        }

        var pack = await EnsureLocalAsync(ct);
        var current = await CurrentVersionAsync(pack, ct);
        var local = await ReadAllAsync(current.Files, ct);
        var copy = new CloneCopy(source, sourceFiles, local);

        var designName = request.NewName ?? reference.Name;
        if (local.ContainsKey($"designs/{designName}.json"))
        {
            designName = request.NewName is null
                ? Unique(designName, n => local.ContainsKey($"designs/{n}.json"))
                : throw OtomoException.Conflict("name_taken", $"The local pack already has a design '{designName}'.");
        }
        var design = JsonNode.Parse(designBytes)!.AsObject();
        if (design["theme"]?.GetValue<string>() is { } theme && HomeRef.TryParse(theme, source.Key, out var themeRef))
        {
            design["theme"] = themeRef.PackKey == source.Key ? copy.Theme(themeRef.Name) : themeRef.ToString();
        }
        var layout = design["layout"]!.AsObject();
        if (layout["kind"]!.GetValue<string>() == "template")
        {
            var template = $"designs/{designName}.liquid";
            copy.Text(layout["template"]!.GetValue<string>(), template, text => ScriptRef().Replace(text, m => "script:" + copy.BlockRef(m.Value[7..])));
            layout["template"] = template;
            if (layout["css"]?.GetValue<string>() is { } css)
            {
                copy.Text(css, $"designs/{designName}.css", text => text);
                layout["css"] = $"designs/{designName}.css";
            }
        }
        else
        {
            foreach (var block in layout["blocks"]!.AsArray().Select(b => b!.AsObject()))
            {
                if (block["type"]!.GetValue<string>() is { } type && type.StartsWith("script:", StringComparison.Ordinal))
                {
                    block["type"] = "script:" + copy.BlockRef(type[7..]);
                }
            }
        }
        copy.Changes[$"designs/{designName}.json"] = JsonSerializer.SerializeToUtf8Bytes(design, HomePackValidator.Indented);
        if (PreviewOf(source.Manifest, reference.Name) is { } preview && sourceFiles.TryGetValue(preview, out var previewBytes))
        {
            copy.Changes[$"previews/{designName}{preview[preview.LastIndexOf('.')..]}"] = previewBytes;
        }
        copy.Assets();

        foreach (var (path, bytes) in copy.Changes)
        {
            local[path] = bytes;
        }
        var (version, _) = await CommitAsync(pack, local, current.Files, $"Copied {reference}", actor, ct);
        return new CloneHomeDesignResultDto(new HomeRef(HomeRef.LocalKey, designName).ToString(), version.Number);
    }

    // ---- Installed packs ----

    /// <summary>
    /// Stores an imported pack (spec 26 §6.9; the import endpoints are HD-10): a new installed pack, or a new version of
    /// the installed pack with the same key.
    /// </summary>
    public async Task<HomePack> InstallAsync(IReadOnlyDictionary<string, byte[]> files, HomePackSource source, HomeActor actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(files);
        var validation = await ValidateFilesAsync(files, ct);
        validation.ThrowIfInvalid();
        var manifest = JsonElement.Parse(files[HomePackPaths.Manifest]);
        var key = $"{manifest.GetProperty("author").GetProperty("id").GetString()}/{manifest.GetProperty("name").GetString()}";
        if (key is HomeRef.LocalKey or HomeRef.BuiltInKey)
        {
            throw new OtomoException("reserved_key", $"The pack key {key} is reserved.");
        }
        var pack = await db.HomePacks.FirstOrDefaultAsync(p => p.Key == key, ct);
        IReadOnlyList<HomePackFile> previous = [];
        if (pack is null)
        {
            pack = new HomePack { Key = key, Kind = HomePackKind.Installed };
            db.HomePacks.Add(pack);
        }
        else
        {
            previous = (await CurrentVersionAsync(pack, ct)).Files;
        }
        pack.Source = source;
        await CommitAsync(pack, new Dictionary<string, byte[]>(files), previous, $"Installed {Text(manifest, "version")}", actor, ct);
        return pack;
    }

    /// <summary>
    /// Deletes an installed pack with its versions and files. Home preferences that chose one of its designs fall back
    /// to the default design.
    /// </summary>
    public async Task DeleteAsync(Guid id, CancellationToken ct)
    {
        if (id == WellKnownIds.BuiltInHomePack)
        {
            throw ReadOnly("The built-in pack cannot be deleted.");
        }
        var pack = await RowAsync(id, tracking: true, ct);
        if (pack.Kind != HomePackKind.Installed)
        {
            throw ReadOnly("The local pack cannot be deleted; delete its designs instead.");
        }
        var fileIds = (await db.HomePackVersions.AsNoTracking().Where(v => v.PackId == id).Select(v => v.Files).ToListAsync(ct))
            .SelectMany(f => f).Select(f => f.FileId).ToHashSet();
        db.Files.RemoveRange(await db.Files.Where(f => fileIds.Contains(f.Id)).ToListAsync(ct));
        db.HomePacks.Remove(pack);

        var prefix = pack.Key + "#";
        // The pack's designs leave the home preference and its theme leaves appearance.appTheme (spec 26 §6.7).
        var preferences = await db.UserPreferences.Where(p => p.Key == PreferenceSchemas.Home || p.Key == PreferenceSchemas.Appearance).ToListAsync(ct);
        var changedKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var preference in preferences)
        {
            if (JsonNode.Parse(preference.Value.GetRawText()) is not JsonObject value)
            {
                continue;
            }
            var reset = false;
            foreach (var property in preference.Key == PreferenceSchemas.Home ? ["designId", "phoneDesignId"] : new[] { "appTheme" })
            {
                if (value[property] is JsonValue chosen && chosen.TryGetValue<string>(out var design) && design.StartsWith(prefix, StringComparison.Ordinal))
                {
                    value[property] = null;
                    reset = true;
                }
            }
            if (reset)
            {
                preference.Value = JsonSerializer.SerializeToElement(value);
                changedKeys.Add(preference.Key);
            }
        }
        await db.SaveChangesAsync(ct);
        await events.PublishAsync("workspace", UpdatedEvent, new { packId = id, version = (int?)null, deleted = true }, ct);
        foreach (var key in changedKeys)
        {
            await events.PublishAsync("workspace", PreferenceService.UpdatedEvent, new { key }, ct);
        }
    }

    // ---- Internals ----

    /// <summary>The workspace's local pack, created with an empty first version when it does not exist yet.</summary>
    public async Task<HomePack> EnsureLocalAsync(CancellationToken ct)
    {
        var pack = await db.HomePacks.FirstOrDefaultAsync(p => p.Key == HomeRef.LocalKey, ct);
        if (pack is not null)
        {
            return pack;
        }
        pack = new HomePack { Key = HomeRef.LocalKey, Kind = HomePackKind.Local };
        db.HomePacks.Add(pack);
        try
        {
            await CommitAsync(pack, [], [], "Created", default, ct);
            return pack;
        }
        catch (DbUpdateException)
        {
            // Created at the same time by another request: the unique key let only one in.
            db.ChangeTracker.Clear();
            return await db.HomePacks.FirstAsync(p => p.Key == HomeRef.LocalKey, ct);
        }
    }

    /// <summary>
    /// Validates and saves a pack's complete file set as its next version. For the local pack, <c>pack.json</c> is made
    /// from the files. Files whose content did not change keep their <see cref="FileObject"/>.
    /// </summary>
    private async Task<(HomePackVersion Version, HomePackValidation Validation)> CommitAsync(
        HomePack pack, Dictionary<string, byte[]> files, IReadOnlyList<HomePackFile> previous, string? changeNote, HomeActor actor, CancellationToken ct)
    {
        if (pack.Kind == HomePackKind.Local)
        {
            files.Remove(HomePackPaths.Manifest);
            files[HomePackPaths.Manifest] = HomePackValidator.LocalManifest(files);
        }
        var validation = await ValidateFilesAsync(files, ct);
        validation.ThrowIfInvalid();
        var manifest = JsonElement.Parse(files[HomePackPaths.Manifest]);

        var byPath = previous.ToDictionary(f => f.Path, StringComparer.Ordinal);
        var bySha = previous.GroupBy(f => f.Sha256).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var stored = new List<HomePackFile>(files.Count);
        foreach (var (path, bytes) in files.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var mediaType = HomePackPaths.MediaType(path);
            if (byPath.TryGetValue(path, out var same) && same.Sha256 == sha)
            {
                stored.Add(same);
            }
            else if (bySha.TryGetValue(sha, out var moved))
            {
                stored.Add(new HomePackFile(path, moved.FileId, mediaType, bytes.Length, sha));
            }
            else
            {
                using var content = new MemoryStream(bytes, writable: false);
                var blob = await blobs.PutAsync(content, ct);
                var file = new FileObject
                {
                    BlobHash = blob.Sha256,
                    FileName = path[(path.LastIndexOf('/') + 1)..],
                    MimeType = mediaType,
                    SizeBytes = blob.SizeBytes,
                    Origin = FileOrigin.HomePack,
                };
                db.Files.Add(file);
                var added = new HomePackFile(path, file.Id, mediaType, bytes.Length, sha);
                stored.Add(added);
                bySha[sha] = added;
            }
        }

        var number = pack.CurrentVersionNumber + 1;
        var version = new HomePackVersion
        {
            PackId = pack.Id,
            Number = number,
            Manifest = manifest,
            Files = [.. stored],
            ChangeNote = changeNote,
            CreatedByUserId = actor.UserId,
            CreatedByAgentId = actor.AgentId,
        };
        db.HomePackVersions.Add(version);
        pack.CurrentVersionNumber = number;
        pack.Title = Text(manifest, "title");
        pack.Author = Author(manifest);
        pack.Version = Text(manifest, "version");
        await PruneAsync(pack, stored, ct);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw Conflict();
        }
        await events.PublishAsync("workspace", UpdatedEvent, new { packId = pack.Id, version = number }, ct);
        return (version, validation);
    }

    /// <summary>Removes versions beyond <see cref="KeepVersions"/> and the files only they used.</summary>
    private async Task PruneAsync(HomePack pack, IReadOnlyList<HomePackFile> newest, CancellationToken ct)
    {
        var cutoff = pack.CurrentVersionNumber - KeepVersions;
        if (cutoff < 1 || db.Entry(pack).State == EntityState.Added)
        {
            return;
        }
        var versions = await db.HomePackVersions.Where(v => v.PackId == pack.Id).ToListAsync(ct);
        var old = versions.Where(v => v.Number <= cutoff).ToList();
        if (old.Count == 0)
        {
            return;
        }
        var kept = versions.Except(old).SelectMany(v => v.Files).Concat(newest).Select(f => f.FileId).ToHashSet();
        var unused = old.SelectMany(v => v.Files).Select(f => f.FileId).Where(f => !kept.Contains(f)).ToHashSet();
        db.HomePackVersions.RemoveRange(old);
        db.Files.RemoveRange(await db.Files.Where(f => unused.Contains(f.Id)).ToListAsync(ct));
    }

    private Task<HomePackValidation> ValidateFilesAsync(IReadOnlyDictionary<string, byte[]> files, CancellationToken ct) =>
        HomePackValidator.ValidateAsync(files, MaxPackBytes, ResolveAsync, homeData: null, ct);

    /// <summary>The items of a stored pack (local or installed) by key, for references from other packs.</summary>
    private async Task<HomePackItems?> ResolveAsync(string key, CancellationToken ct)
    {
        var pack = await db.HomePacks.AsNoTracking().FirstOrDefaultAsync(p => p.Key == key, ct);
        if (pack is null)
        {
            return null;
        }
        var manifest = await db.HomePackVersions.AsNoTracking()
            .Where(v => v.PackId == pack.Id && v.Number == pack.CurrentVersionNumber)
            .Select(v => v.Manifest)
            .FirstOrDefaultAsync(ct);
        return manifest.ValueKind == JsonValueKind.Object ? HomePackItems.Of(manifest) : null;
    }

    private async Task<HomePack> WritableAsync(Guid id, CancellationToken ct)
    {
        if (id == WellKnownIds.BuiltInHomePack)
        {
            throw ReadOnly("The built-in pack cannot be changed. Copy a design to customize it (POST /api/home/designs/clone).");
        }
        var pack = await RowAsync(id, tracking: true, ct);
        return pack.Kind == HomePackKind.Local
            ? pack
            : throw ReadOnly($"{pack.Key} is installed and cannot be changed. Copy a design to customize it (POST /api/home/designs/clone).");
    }

    private async Task<HomePackVersion> CurrentVersionAsync(HomePack pack, CancellationToken ct) =>
        await db.HomePackVersions.AsNoTracking().FirstAsync(v => v.PackId == pack.Id && v.Number == pack.CurrentVersionNumber, ct);

    private async Task<HomePack> RowAsync(Guid id, bool tracking, CancellationToken ct)
    {
        var query = tracking ? db.HomePacks : db.HomePacks.AsNoTracking();
        return await query.FirstOrDefaultAsync(p => p.Id == id, ct) ?? throw PackNotFound(id.ToString());
    }

    private async Task<Snapshot> SnapshotAsync(Guid id, int? number, CancellationToken ct)
    {
        if (id == WellKnownIds.BuiltInHomePack)
        {
            return number is null or BuiltInHomePack.VersionNumber ? BuiltIn() : throw VersionNotFound(number.Value);
        }
        var pack = await RowAsync(id, tracking: false, ct);
        var wanted = number ?? pack.CurrentVersionNumber;
        var version = await db.HomePackVersions.AsNoTracking().FirstOrDefaultAsync(v => v.PackId == id && v.Number == wanted, ct)
            ?? throw VersionNotFound(wanted);
        return new Snapshot(pack.Id, pack.Key, pack.Kind, version.Number, version.Manifest, version.Files, pack);
    }

    private async Task<Snapshot> SnapshotByKeyAsync(string key, CancellationToken ct)
    {
        if (key == HomeRef.BuiltInKey)
        {
            return BuiltIn();
        }
        var pack = key == HomeRef.LocalKey
            ? await EnsureLocalAsync(ct)
            : await db.HomePacks.AsNoTracking().FirstOrDefaultAsync(p => p.Key == key, ct) ?? throw PackNotFound(key);
        return await SnapshotAsync(pack.Id, null, ct);
    }

    private static Snapshot BuiltIn() =>
        new(WellKnownIds.BuiltInHomePack, HomeRef.BuiltInKey, HomePackKind.BuiltIn, BuiltInHomePack.VersionNumber, BuiltInHomePack.Manifest, null, null);

    private async Task<Dictionary<string, byte[]>> ReadAllAsync(IReadOnlyList<HomePackFile> files, CancellationToken ct)
    {
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            await using var stream = await blobs.OpenReadAsync(file.Sha256, ct);
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, ct);
            result[file.Path] = buffer.ToArray();
        }
        return result;
    }

    /// <summary>Request changes as bytes: a string is UTF-8 text, <c>{ base64 }</c> binary, <c>null</c> a deletion.</summary>
    private static Dictionary<string, byte[]?> Decode(Dictionary<string, JsonElement>? files, bool allowEmpty = false)
    {
        if (files is not { Count: > 0 } && allowEmpty)
        {
            return [];
        }
        if (files is not { Count: > 0 })
        {
            throw OtomoException.Validation("no_changes", "Name at least one file to write or delete.");
        }
        var result = new Dictionary<string, byte[]?>(StringComparer.Ordinal);
        foreach (var (path, value) in files)
        {
            if (path == HomePackPaths.Manifest)
            {
                throw new OtomoException("managed_file", "The local pack's pack.json is kept by the server from its files.");
            }
            if (HomePackPaths.Problem(path) is { } problem)
            {
                throw HomePackValidation.Exception([new HomePackIssue(path, "invalid_path", problem)], []);
            }
            result[path] = value.ValueKind switch
            {
                JsonValueKind.Null => null,
                JsonValueKind.String => Encoding.UTF8.GetBytes(value.GetString()!),
                JsonValueKind.Object when value.TryGetProperty("base64", out var base64) && base64.ValueKind == JsonValueKind.String => FromBase64(path, base64.GetString()!),
                _ => throw OtomoException.Validation("invalid_file", $"{path}: a file is a string, {{ \"base64\": \"…\" }} or null."),
            };
        }
        return result;
    }

    private static byte[] FromBase64(string path, string value)
    {
        try
        {
            return Convert.FromBase64String(value);
        }
        catch (FormatException)
        {
            throw OtomoException.Validation("invalid_file", $"{path}: base64 is not valid.");
        }
    }

    private static string? Note(string? note, int changes)
    {
        var text = note?.Trim();
        return string.IsNullOrEmpty(text) ? $"Changed {changes} file{(changes == 1 ? "" : "s")}" : text.Length > 500 ? text[..500] : text;
    }

    private static List<HomePackItemDto> ItemsOf(Snapshot snapshot)
    {
        var items = new List<HomePackItemDto>();
        foreach (var (property, kind) in new[] { ("themes", "theme"), ("designs", "design"), ("blocks", "block") })
        {
            if (!snapshot.Manifest.TryGetProperty(property, out var list))
            {
                continue;
            }
            foreach (var item in list.EnumerateArray())
            {
                var name = item.GetProperty("name").GetString()!;
                var preview = item.TryGetProperty("preview", out var p) ? $"/api/home/packs/{snapshot.Id}/versions/{snapshot.Number}/files/{p.GetString()}" : null;
                items.Add(new HomePackItemDto(kind, name, new HomeRef(snapshot.Key, name).ToString(),
                    item.TryGetProperty("title", out var title) ? title.GetString()! : name, item.GetProperty("file").GetString()!, preview));
            }
        }
        return items;
    }

    private static string? PreviewOf(JsonElement manifest, string design) =>
        manifest.TryGetProperty("designs", out var designs)
            ? designs.EnumerateArray().Where(d => d.GetProperty("name").GetString() == design)
                .Select(d => d.TryGetProperty("preview", out var p) ? p.GetString() : null).FirstOrDefault()
            : null;

    private static HomePackSummaryDto Summary(
        Guid id, string key, HomePackKind kind, string title, string author, string version, int number, JsonElement? manifest, DateTimeOffset? updatedAt)
    {
        int Count(string property) => manifest is { } m && m.TryGetProperty(property, out var list) ? list.GetArrayLength() : 0;
        IReadOnlyList<string> tags = manifest is { } value && value.TryGetProperty("tags", out var t) ? [.. t.EnumerateArray().Select(e => e.GetString()!)] : [];
        return new HomePackSummaryDto(id, key, kind, title, author, version, number, Count("themes"), Count("designs"), Count("blocks"), tags, updatedAt);
    }

    private static string Text(JsonElement manifest, string property) =>
        manifest.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

    private static string Author(JsonElement manifest) =>
        manifest.GetProperty("author") is var author && author.TryGetProperty("name", out var name) && name.GetString() is { Length: > 0 } text
            ? text
            : author.GetProperty("id").GetString()!;

    private static string Unique(string name, Func<string, bool> taken)
    {
        for (var n = 2; ; n++)
        {
            var suffix = $"-{n}";
            var candidate = (name.Length + suffix.Length > 40 ? name[..(40 - suffix.Length)] : name) + suffix;
            if (!taken(candidate))
            {
                return candidate;
            }
        }
    }

    private static OtomoException PackNotFound(string what) => OtomoException.NotFound("pack_not_found", $"There is no home pack {what}.");

    private static OtomoException VersionNotFound(int number) =>
        OtomoException.NotFound("version_not_found", $"The pack has no version {number} (only the last {KeepVersions} are kept).");

    private static OtomoException FileNotFound(string path) => OtomoException.NotFound("file_not_found", $"The pack version has no file {path}.");

    private static OtomoException ReadOnly(string message) => OtomoException.Conflict("pack_read_only", message);

    private static OtomoException Conflict() =>
        new("concurrency_conflict", "The pack was changed by someone else. Reload it and try again.", 412);

    /// <summary><c>script:</c> followed by a bare name or a full reference, in templates.</summary>
    [GeneratedRegex(@"script:(?:[a-z0-9][a-z0-9-]{0,39}/[a-z0-9][a-z0-9-]{0,39}#)?[a-z0-9][a-z0-9-]{0,39}")]
    private static partial Regex ScriptRef();

    /// <summary>A path under <c>assets/</c>, with or without the <c>asset:</c> prefix.</summary>
    [GeneratedRegex(@"assets/[A-Za-z0-9._-]+(?:/[A-Za-z0-9._-]+)*")]
    private static partial Regex AssetPath();

    /// <summary>
    /// The files a clone adds to the local pack: themes and script blocks from the source pack under free names (or the
    /// local item when it is the same), and the assets named by the copied files.
    /// </summary>
    private sealed class CloneCopy(Snapshot source, IReadOnlyDictionary<string, byte[]> from, IReadOnlyDictionary<string, byte[]> local)
    {
        private readonly Dictionary<string, string> _themes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _blocks = new(StringComparer.Ordinal);
        private bool SameAsLocal => source.Key == HomeRef.LocalKey;

        public Dictionary<string, byte[]> Changes { get; } = new(StringComparer.Ordinal);

        /// <summary>The local name of a theme of the source pack, copying it when needed.</summary>
        public string Theme(string name)
        {
            if (SameAsLocal)
            {
                return name;
            }
            if (_themes.TryGetValue(name, out var done))
            {
                return done;
            }
            var file = $"themes/{name}.json";
            var theme = JsonNode.Parse(from[file])!.AsObject();
            var css = theme["css"]?.GetValue<string>();
            var target = Free(name, n => $"themes/{n}.json", n => Same($"themes/{n}.json", from[file]) && (css is null || Same($"themes/{n}.css", from[css])));
            _themes[name] = target;
            if (!local.ContainsKey($"themes/{target}.json"))
            {
                if (css is not null)
                {
                    Changes[$"themes/{target}.css"] = from[css];
                    theme["css"] = $"themes/{target}.css";
                }
                Changes[$"themes/{target}.json"] = JsonSerializer.SerializeToUtf8Bytes(theme, HomePackValidator.Indented);
            }
            return target;
        }

        /// <summary>A script block reference as the local pack sees it: copied blocks by bare name, others as full references.</summary>
        public string BlockRef(string value)
        {
            if (!HomeRef.TryParse(value, source.Key, out var reference) || reference.PackKey != source.Key)
            {
                return reference?.ToString() ?? value;
            }
            if (SameAsLocal)
            {
                return reference.Name;
            }
            if (_blocks.TryGetValue(reference.Name, out var done))
            {
                return done;
            }
            var folder = $"blocks/{reference.Name}/";
            var files = from.Where(f => f.Key.StartsWith(folder, StringComparison.Ordinal)).ToList();
            var target = Free(reference.Name, n => $"blocks/{n}/block.json",
                n => files.All(f => Same($"blocks/{n}/{f.Key[folder.Length..]}", f.Value)));
            _blocks[reference.Name] = target;
            foreach (var (path, bytes) in files)
            {
                Changes[$"blocks/{target}/{path[folder.Length..]}"] = bytes;
            }
            return target;
        }

        /// <summary>Copies a text file of the source pack to <paramref name="to"/>, changed by <paramref name="rewrite"/>.</summary>
        public void Text(string path, string to, Func<string, string> rewrite) =>
            Changes[to] = Encoding.UTF8.GetBytes(rewrite(Encoding.UTF8.GetString(from[path])));

        /// <summary>
        /// Copies the assets the copied text files name. An asset whose path holds different content in the local pack
        /// moves to <c>assets/&lt;author&gt;-&lt;pack&gt;/…</c>, and the copied files are changed to match.
        /// </summary>
        public void Assets()
        {
            if (SameAsLocal)
            {
                return;
            }
            var renames = new Dictionary<string, string>(StringComparer.Ordinal);
            var texts = Changes.Where(c => HomePackPaths.IsText(c.Key)).ToList();
            foreach (var path in texts.SelectMany(t => AssetPath().Matches(Encoding.UTF8.GetString(t.Value)).Select(m => m.Value)).Distinct())
            {
                if (!from.TryGetValue(path, out var bytes) || Same(path, bytes))
                {
                    continue;
                }
                var target = local.ContainsKey(path) ? $"assets/{source.Key.Replace('/', '-')}/{path["assets/".Length..]}" : path;
                Changes[target] = bytes;
                if (target != path)
                {
                    renames[path] = target;
                }
            }
            if (renames.Count == 0)
            {
                return;
            }
            foreach (var (path, bytes) in texts)
            {
                var text = AssetPath().Replace(Encoding.UTF8.GetString(bytes), m => renames.GetValueOrDefault(m.Value, m.Value));
                Changes[path] = Encoding.UTF8.GetBytes(text);
            }
        }

        private bool Same(string path, byte[] bytes) =>
            (local.TryGetValue(path, out var existing) || Changes.TryGetValue(path, out existing)) && existing.AsSpan().SequenceEqual(bytes);

        /// <summary>The name itself when free or holding the same item, else the first free name with a suffix.</summary>
        private string Free(string name, Func<string, string> fileOf, Func<string, bool> same)
        {
            if (!local.ContainsKey(fileOf(name)) || same(name))
            {
                return name;
            }
            return Unique(name, n => local.ContainsKey(fileOf(n)) && !same(n));
        }
    }
}
