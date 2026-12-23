using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entries;
using Otomo.Durable;
using Otomo.Runtime.Tasks;
using Otomo.Sandbox;

namespace Otomo.Runtime.Tools.Builtin;

/// <summary>
/// Copies a thread's attachments into the sandbox at <c>uploads/&lt;name&gt;</c> (relative to the workspace), where the
/// context tells the model they are (spec 06 §9.1). Runs whenever a tool gets the sandbox; files already there are kept.
/// </summary>
public static class SandboxUploads
{
    public const string Folder = "uploads";

    /// <summary>The workspace-relative path of an attachment: <c>uploads/</c> + its file name without folders.</summary>
    public static string PathFor(FileRef file)
    {
        ArgumentNullException.ThrowIfNull(file);
        var name = file.FileName.Replace('\\', '/');
        name = name[(name.LastIndexOf('/') + 1)..].Trim();
        if (name is "" or "." or "..")
        {
            name = file.FileId.ToString("N");
        }
        return Folder + "/" + name;
    }

    public static async Task SyncAsync(ISandboxSession session, IServiceProvider services, Guid threadId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(services);
        if (services.GetService<IFileService>() is not { } files || services.GetService<IDurableStorage>() is not { } storage)
        {
            return;
        }
        var attachments = (await RunContextLoader.ReadEntriesAsync(storage, threadId, 0, ct))
            .Where(e => e.Type == EntryTypes.UserMessage)
            .SelectMany(e => EntryJson.Read<UserMessagePayload>(e.Payload)?.Attachments ?? []);
        await CopyAsync(session, files, attachments, ct);
    }

    /// <summary>
    /// Copies <paramref name="attachments"/> to <c>uploads/</c>; with two files of the same name the last one wins. A file
    /// already there with the same size is kept. Returns the files that were deleted from otomo and could not be copied.
    /// </summary>
    public static async Task<IReadOnlyList<FileRef>> CopyAsync(ISandboxSession session, IFileService files, IEnumerable<FileRef> attachments, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(attachments);
        var missing = new List<FileRef>();
        var unique = attachments
            .GroupBy(PathFor, StringComparer.Ordinal)
            .Select(g => (Path: g.Key, File: g.Last()))
            .ToList();
        foreach (var (path, file) in unique)
        {
            try
            {
                var stat = await session.StatAsync(path, ct);
                if (stat.Size == file.SizeBytes)
                {
                    continue;
                }
            }
            catch (OtomoException ex) when (ex.ErrorCode == "file_not_found")
            {
                // Not copied yet.
            }
            try
            {
                var (_, content) = await files.OpenAsync(file.FileId, ct);
                await using (content)
                {
                    await session.WriteFileAsync(path, content, null, ct);
                }
            }
            catch (OtomoException ex) when (ex.ErrorCode == "file_not_found")
            {
                // The file was deleted from otomo; the model gets a file_not_found when it looks for it.
                missing.Add(file);
            }
        }
        return missing;
    }
}
