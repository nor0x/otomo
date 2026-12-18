using System.Text;
using System.Text.Json;
using AngleSharp.Html.Parser;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Entities;

namespace Otomo.Server.Home;

/// <summary>
/// A script block a design uses (spec 26 §4.5, §5.6), as the host needs it: its manifest's data scopes, intents,
/// storage and background, the URL of its frame document and the URLs of its pack's assets. <c>type</c> is the block
/// type as the design writes it (<c>script:radar</c> or <c>script:nor0x/synthwave#radar</c>).
/// </summary>
public sealed record HomeResolvedScriptBlockDto(
    string Type,
    string Ref,
    string Title,
    IReadOnlyList<string> Data,
    IReadOnlyList<string> Intents,
    bool Storage,
    string Background,
    string FrameUrl,
    IReadOnlyDictionary<string, string> Assets);

/// <summary>A script block's stored value for the current user; <c>null</c> when it stored nothing.</summary>
public sealed record HomeBlockStorageDto(JsonElement? Value);

/// <summary>A value for a script block to store: JSON of at most 64 KB.</summary>
public sealed record SetHomeBlockStorageRequest(JsonElement? Value);

public sealed partial class HomePackService
{
    /// <summary>The Content-Security-Policy of a frame document (spec 26 §5.6): scripts and styles inline only, no network.</summary>
    public const string FramePolicy =
        "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data: blob:; font-src data: blob:; " +
        "media-src data: blob:; connect-src 'none'; form-action 'none'; base-uri 'none'";

    private static readonly Lazy<string> Sdk = new(() =>
    {
        using var stream = typeof(HomePackService).Assembly.GetManifestResourceStream("Otomo.Server.Home.otomo-block.js")
            ?? throw new InvalidOperationException("The script block SDK is not embedded.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    });

    /// <summary>The script blocks a grid layout or a template uses, by the type the design writes.</summary>
    private async Task<Dictionary<string, HomeResolvedScriptBlockDto>> ScriptBlocksAsync(
        Snapshot pack, JsonElement layout, string? template, CancellationToken ct)
    {
        var types = new HashSet<string>(StringComparer.Ordinal);
        if (layout.TryGetProperty("blocks", out var blocks) && blocks.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in blocks.EnumerateArray())
            {
                if (block.TryGetProperty("type", out var type) && type.GetString() is { } value && value.StartsWith("script:", StringComparison.Ordinal))
                {
                    types.Add(value);
                }
            }
        }
        if (template is not null)
        {
            foreach (System.Text.RegularExpressions.Match match in ScriptRef().Matches(template))
            {
                types.Add(match.Value);
            }
        }

        var result = new Dictionary<string, HomeResolvedScriptBlockDto>(StringComparer.Ordinal);
        foreach (var type in types)
        {
            if (!HomeRef.TryParse(type["script:".Length..], pack.Key, out var reference))
            {
                continue;
            }
            Snapshot blockPack;
            try
            {
                blockPack = reference.PackKey == pack.Key ? pack : await SnapshotByKeyAsync(reference.PackKey, ct);
            }
            catch (OtomoException ex) when (ex.ErrorCode == "pack_not_found")
            {
                // A missing pack shows the block's "not found" frame; the rest of the design renders.
                continue;
            }
            if (ItemFile(blockPack, "blocks", reference.Name) is not { } file || !HasFile(blockPack, file))
            {
                continue;
            }
            var manifest = await ReadJsonAsync(blockPack, file, ct);
            result[type] = new HomeResolvedScriptBlockDto(
                type, reference.ToString(),
                Text(manifest, "title") ?? reference.Name,
                Strings(manifest, "data"), Strings(manifest, "intents"),
                manifest.TryGetProperty("storage", out var storage) && storage.ValueKind == JsonValueKind.True,
                Text(manifest, "background") == "theme" ? "theme" : "transparent",
                $"/api/home/blocks/{blockPack.Id}/{blockPack.Number}/{reference.Name}/frame",
                AssetsOf(blockPack));
        }
        return result;

        static string? Text(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        static string[] Strings(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
                ? [.. value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!)]
                : [];
    }

    /// <summary>
    /// The frame document of a script block (spec 26 §5.6): its entry HTML with the scripts and style sheets of its own
    /// folder inlined, other external scripts and style sheets removed (the frame has no network), and the SDK and a
    /// Content-Security-Policy <c>meta</c> first in the head (the policy also holds where the document is shown as
    /// <c>srcdoc</c>).
    /// </summary>
    public async Task<string> ScriptBlockFrameAsync(Guid packId, int number, string name, CancellationToken ct)
    {
        var pack = await SnapshotAsync(packId, number, ct);
        var reference = new HomeRef(pack.Key, name);
        var file = ItemFile(pack, "blocks", name) is { } f && HasFile(pack, f) ? f : throw ItemNotFound(reference);
        var manifest = await ReadJsonAsync(pack, file, ct);
        var folder = file[..(file.LastIndexOf('/') + 1)];
        var entry = manifest.TryGetProperty("entry", out var e) && e.GetString() is { } entryPath ? folder + entryPath : throw ItemNotFound(reference);
        if (!HasFile(pack, entry))
        {
            throw ItemNotFound(reference);
        }

        var parser = new HtmlParser();
        using var document = parser.ParseDocument(await ReadTextAsync(pack, entry, ct));
        foreach (var script in document.QuerySelectorAll("script[src]").ToList())
        {
            var path = Local(folder, script.GetAttribute("src"));
            script.RemoveAttribute("src");
            if (path is null || !HasFile(pack, path))
            {
                script.Remove();
                continue;
            }
            script.TextContent = Escape(await ReadTextAsync(pack, path, ct), "</script");
        }
        foreach (var link in document.QuerySelectorAll("link").ToList())
        {
            var path = link.GetAttribute("rel")?.Equals("stylesheet", StringComparison.OrdinalIgnoreCase) == true ? Local(folder, link.GetAttribute("href")) : null;
            if (path is not null && HasFile(pack, path))
            {
                var style = document.CreateElement("style");
                style.TextContent = Escape(await ReadTextAsync(pack, path, ct), "</style");
                link.Replace(style);
            }
            else
            {
                link.Remove();
            }
        }
        foreach (var element in document.QuerySelectorAll("base, meta[http-equiv]").ToList())
        {
            element.Remove();
        }

        var head = document.Head!;
        var policy = document.CreateElement("meta");
        policy.SetAttribute("http-equiv", "Content-Security-Policy");
        policy.SetAttribute("content", FramePolicy);
        var sdk = document.CreateElement("script");
        sdk.TextContent = Escape(Sdk.Value, "</script");
        var charset = document.CreateElement("meta");
        charset.SetAttribute("charset", "utf-8");
        head.Prepend(charset, policy, sdk);
        return "<!DOCTYPE html>\n" + document.DocumentElement.OuterHtml;

        static string? Local(string folder, string? url)
        {
            if (string.IsNullOrWhiteSpace(url) || url.Contains(':', StringComparison.Ordinal) || url.StartsWith('/') || url.Contains('\\', StringComparison.Ordinal))
            {
                return null;
            }
            var path = folder + url.TrimStart('.', '/');
            return path.Contains("..", StringComparison.Ordinal) ? null : path;
        }

        static string Escape(string text, string closing) =>
            text.Replace(closing, "<\\" + closing[1..], StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>What a script block stored for the current user (spec 26 §5.6).</summary>
    public async Task<HomeBlockStorageDto> GetBlockStorageAsync(Guid userId, string instance, CancellationToken ct)
    {
        CheckInstance(instance);
        var row = await db.HomeBlockStorage.AsNoTracking().FirstOrDefaultAsync(s => s.UserId == userId && s.Instance == instance, ct);
        return new HomeBlockStorageDto(row?.Value);
    }

    /// <summary>Stores a script block's value for the current user; <c>null</c> removes it.</summary>
    public async Task SetBlockStorageAsync(Guid userId, string instance, JsonElement? value, CancellationToken ct)
    {
        CheckInstance(instance);
        var row = await db.HomeBlockStorage.FirstOrDefaultAsync(s => s.UserId == userId && s.Instance == instance, ct);
        if (value is not { } json || json.ValueKind == JsonValueKind.Null)
        {
            if (row is not null)
            {
                db.HomeBlockStorage.Remove(row);
                await db.SaveChangesAsync(ct);
            }
            return;
        }
        if (Encoding.UTF8.GetByteCount(json.GetRawText()) > HomeBlockStorageLimits.MaxValueBytes)
        {
            throw OtomoException.Validation("storage_too_large", "A block stores at most 64 KB.");
        }
        if (row is null)
        {
            db.HomeBlockStorage.Add(new HomeBlockStorage { UserId = userId, Instance = instance, Value = json.Clone(), CreatedByUserId = userId });
        }
        else
        {
            row.Value = json.Clone();
        }
        await db.SaveChangesAsync(ct);
    }

    private static void CheckInstance(string instance)
    {
        if (string.IsNullOrWhiteSpace(instance) || instance.Length > HomeBlockStorageLimits.MaxInstanceLength)
        {
            throw OtomoException.Validation("invalid_instance", $"A block instance is 1 to {HomeBlockStorageLimits.MaxInstanceLength} characters.");
        }
    }
}
