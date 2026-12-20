using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entries;
using Otomo.Durable;
using Otomo.OpenUi;
using Otomo.Persistence;
using Otomo.Runtime;
using Otomo.Runtime.Artifacts;
using Otomo.Server.Endpoints;

namespace Otomo.Server.Artifacts;

/// <summary>
/// "Save as artifact" for an <c>openui</c> block of an assistant message (spec 27 §5.7): a new <c>openui</c> artifact of the
/// thread, by the thread's agent, with the entry's run. The block is validated as an artifact program first.
/// </summary>
internal sealed class OpenUiArtifactService(
    OtomoDbContext db, DurableHarness harness, IBlobStore blobs, IOptions<ArtifactOptions> options, TimeProvider time)
{
    public const string DefaultTitle = "Interactive UI";

    public async Task<Guid> SaveBlockAsync(Guid threadId, long seq, int index, string? title, CancellationToken ct)
    {
        var thread = await db.Threads.AsNoTracking().FirstOrDefaultAsync(t => t.Id == threadId, ct)
            ?? throw OtomoException.NotFound("thread_not_found", "The thread does not exist.");
        var entries = seq > 0 ? await harness.ReadEntriesAsync(threadId, seq - 1, 1, ct) : [];
        var entry = entries.Count > 0 && entries[0].Seq == seq && entries[0].Type == EntryTypes.AssistantMessage ? entries[0] : null;
        var text = entry is null ? null : EntryJson.Read<AssistantMessagePayload>(entry.Payload)?.Text;
        var blocks = text is null ? [] : OpenUiFences.Extract(text);
        if (index < 0 || index >= blocks.Count)
        {
            throw OtomoException.NotFound("ui_block_not_found", "That message has no UI block with this index.");
        }
        var program = blocks[index].Program;
        var validation = new OpenUiValidator().Validate(program, OpenUiContext.Artifact);
        if (!validation.IsValid)
        {
            var error = new OtomoException("ui_invalid", "The UI cannot be saved as an artifact: it has errors.", 422);
            error.Details["issues"] = OpenUiErrorDto.From(validation.Errors);
            throw error;
        }

        var name = string.IsNullOrWhiteSpace(title) ? (string.IsNullOrWhiteSpace(thread.Title) ? DefaultTitle : thread.Title) : title.Trim();
        name = name.Length > ArtifactPublisher.MaxTitleLength ? name[..ArtifactPublisher.MaxTitleLength] : name;
        var request = new PublishRequest(name, OutputKind.OpenUi, [], program, null, null, null);
        var prepared = await ArtifactPublisher.PrepareAsync(request, null,
            _ => throw new OtomoException("sandbox_unavailable", "Saving a UI needs no sandbox."), blobs, options.Value, ct);
        var now = time.GetUtcNow();
        await harness.CommitAsync(tx => ArtifactPublisher.Commit(tx, prepared, new PublishContext(thread.AgentId, threadId, entry!.RunId, null), 1, now), ct);
        return prepared.ArtifactId;
    }
}
