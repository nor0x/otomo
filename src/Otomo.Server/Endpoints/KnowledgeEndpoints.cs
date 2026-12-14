using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entities;
using Otomo.Knowledge;
using Otomo.Knowledge.Graph;
using Otomo.Persistence;
using Otomo.Runtime.Knowledge;
using Otomo.Server.Api;
using Otomo.Server.Knowledge;

namespace Otomo.Server.Endpoints;

public sealed record KnowledgeBaseDto(
    Guid Id,
    string Name,
    string Description,
    ModelRef EmbeddingModel,
    int EmbeddingDimensions,
    ModelRef? PendingEmbeddingModel,
    int? PendingEmbeddingDimensions,
    ChunkingSettings Chunking,
    GraphExtractionSettings GraphExtraction,
    KnowledgeBaseStatus Status,
    int DocumentCount,
    int ChunkCount,
    IReadOnlyList<string> UsedBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record CreateKnowledgeBaseRequest(
    [property: Required, StringLength(100)] string Name,
    [property: StringLength(500)] string? Description,
    ModelRef? EmbeddingModel,
    int? EmbeddingDimensions,
    ChunkingSettings? Chunking,
    GraphExtractionSettings? GraphExtraction);

public sealed record UpdateKnowledgeBaseRequest(
    [property: Required, StringLength(100)] string Name,
    [property: StringLength(500)] string? Description,
    ModelRef? EmbeddingModel,
    int? EmbeddingDimensions,
    ChunkingSettings? Chunking,
    GraphExtractionSettings? GraphExtraction);

public sealed record KnowledgeDocumentDto(
    Guid Id,
    Guid KnowledgeBaseId,
    string Title,
    KnowledgeSourceKind SourceKind,
    string? SourceUri,
    Guid? FileId,
    string? FileName,
    string? MimeType,
    long? SizeBytes,
    KnowledgeDocumentStatus Status,
    string? ErrorMessage,
    int ChunkCount,
    DateTimeOffset? IndexedAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record AddKnowledgeUrlRequest([property: Required, StringLength(2000)] string Url);

public sealed record AddKnowledgeTextRequest([property: Required, StringLength(300)] string Title, [property: Required] string Markdown);

public sealed record KnowledgeChunkDto(Guid Id, int Index, string Text, string[] Headings, int? Page, int TokenCount, int CharStart, int CharEnd);

public sealed record KnowledgeSearchRequest([property: Required, StringLength(2000)] string Query, int? TopK, RetrievalMode? Mode);

public sealed record KnowledgeGraphNodeDto(Guid Id, string Name, string Type, string Description, int MentionCount);

public sealed record KnowledgeGraphEdgeDto(Guid Id, Guid Source, Guid Target, string Type, string? Description, double Weight);

public sealed record KnowledgeGraphDto(IReadOnlyList<KnowledgeGraphNodeDto> Nodes, IReadOnlyList<KnowledgeGraphEdgeDto> Edges, bool Truncated);

public sealed record KnowledgeRelationDto(Guid Id, string Type, string? Description, double Weight, bool Outgoing, Guid EntityId, string EntityName);

public sealed record KnowledgeEntityChunkDto(Guid ChunkId, Guid DocumentId, string? DocumentTitle, string Text, int? Page, string[] Headings);

public sealed record KnowledgeEntityDto(
    Guid Id, string Name, string Type, string Description, int MentionCount, IReadOnlyList<KnowledgeRelationDto> Relations, IReadOnlyList<KnowledgeEntityChunkDto> Chunks);

/// <summary>Knowledge bases (spec 11 §5.2, KN-08). The ETag of a base is its concurrency stamp.</summary>
internal static class KnowledgeEndpoints
{
    public static void MapKnowledgeEndpoints(this IEndpointRouteBuilder app)
    {
        var bases = app.MapGroup("/api/knowledge-bases").WithTags("Knowledge");
        bases.MapGet("", ListAsync).WithName("Knowledge_List");
        bases.MapPost("", CreateAsync).WithValidation().WithName("Knowledge_Create").ProducesProblem(StatusCodes.Status400BadRequest);
        bases.MapGet("/{id:guid}", GetAsync).WithName("Knowledge_Get").ProducesProblem(StatusCodes.Status404NotFound);
        bases.MapPut("/{id:guid}", UpdateAsync).WithValidation().WithName("Knowledge_Update")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed).ProducesProblem(StatusCodes.Status428PreconditionRequired);
        bases.MapDelete("/{id:guid}", DeleteAsync).WithName("Knowledge_Delete")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);

        bases.MapGet("/{id:guid}/documents", ListDocumentsAsync).WithName("Knowledge_ListDocuments").ProducesProblem(StatusCodes.Status404NotFound);
        bases.MapPost("/{id:guid}/documents", UploadAsync).WithName("Knowledge_Upload")
            .DisableAntiforgery() // CSRF is covered by the X-Otomo-Client check (spec 03 §5.5).
            .Accepts<IFormFileCollection>("multipart/form-data")
            .WithMetadata(new RequestSizeLimitAttribute(long.MaxValue), new RequestFormLimitsAttribute { MultipartBodyLengthLimit = long.MaxValue })
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status413PayloadTooLarge);
        bases.MapPost("/{id:guid}/documents/url", AddUrlAsync).WithValidation().WithName("Knowledge_AddUrl")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound);
        bases.MapPost("/{id:guid}/documents/text", AddTextAsync).WithValidation().WithName("Knowledge_AddText")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound);
        bases.MapGet("/{id:guid}/documents/{docId:guid}", GetDocumentAsync).WithName("Knowledge_GetDocument").ProducesProblem(StatusCodes.Status404NotFound);
        bases.MapDelete("/{id:guid}/documents/{docId:guid}", DeleteDocumentAsync).WithName("Knowledge_DeleteDocument").ProducesProblem(StatusCodes.Status404NotFound);
        bases.MapPost("/{id:guid}/documents/{docId:guid}/reingest", ReingestAsync).WithName("Knowledge_Reingest").ProducesProblem(StatusCodes.Status404NotFound);
        bases.MapGet("/{id:guid}/documents/{docId:guid}/chunks", ChunksAsync).WithName("Knowledge_Chunks").ProducesProblem(StatusCodes.Status404NotFound);

        bases.MapPost("/{id:guid}/search", SearchAsync).WithValidation().WithName("Knowledge_Search")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound);
        bases.MapGet("/{id:guid}/graph", GraphAsync).WithName("Knowledge_Graph").ProducesProblem(StatusCodes.Status404NotFound);
        bases.MapGet("/{id:guid}/graph/entities/{entityId:guid}", EntityAsync).WithName("Knowledge_Entity").ProducesProblem(StatusCodes.Status404NotFound);
        bases.MapPost("/{id:guid}/reindex", ReindexAsync).WithName("Knowledge_Reindex")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
    }

    private static async Task<Ok<List<KnowledgeBaseDto>>> ListAsync(OtomoDbContext db, CancellationToken ct)
    {
        var bases = await db.KnowledgeBases.AsNoTracking().OrderBy(k => k.Name).ToListAsync(ct);
        var usage = await UsageAsync(db, ct);
        return TypedResults.Ok(bases.Select(k => ToDto(k, usage.GetValueOrDefault(k.Id) ?? [])).ToList());
    }

    private static async Task<Created<KnowledgeBaseDto>> CreateAsync(
        CreateKnowledgeBaseRequest request, HttpResponse response, KnowledgeService service, CancellationToken ct)
    {
        var kb = await service.CreateBaseAsync(new KnowledgeBaseSettings(
            request.Name, request.Description, request.EmbeddingModel, request.EmbeddingDimensions, request.Chunking, request.GraphExtraction), ct);
        ETags.Set(response, kb.ConcurrencyStamp);
        return TypedResults.Created($"/api/knowledge-bases/{kb.Id}", ToDto(kb, []));
    }

    private static async Task<Ok<KnowledgeBaseDto>> GetAsync(Guid id, HttpResponse response, OtomoDbContext db, CancellationToken ct)
    {
        var kb = await FindAsync(db, id, ct);
        ETags.Set(response, kb.ConcurrencyStamp);
        return TypedResults.Ok(ToDto(kb, (await UsageAsync(db, ct)).GetValueOrDefault(id) ?? []));
    }

    private static async Task<Ok<KnowledgeBaseDto>> UpdateAsync(
        Guid id, UpdateKnowledgeBaseRequest request, HttpRequest http, HttpResponse response, KnowledgeService service, OtomoDbContext db, CancellationToken ct)
    {
        var current = await FindAsync(db, id, ct);
        var stamp = ETags.RequireIfMatch(http, current.ConcurrencyStamp);
        var kb = await service.UpdateBaseAsync(id, new KnowledgeBaseSettings(
            request.Name, request.Description, request.EmbeddingModel, request.EmbeddingDimensions, request.Chunking, request.GraphExtraction), stamp, ct);
        ETags.Set(response, kb.ConcurrencyStamp);
        return TypedResults.Ok(ToDto(kb, (await UsageAsync(db, ct)).GetValueOrDefault(id) ?? []));
    }

    private static async Task<NoContent> DeleteAsync(Guid id, KnowledgeService service, CancellationToken ct)
    {
        await service.DeleteBaseAsync(id, ct);
        return TypedResults.NoContent();
    }

    private static async Task<Ok<CursorPage<KnowledgeDocumentDto>>> ListDocumentsAsync(
        Guid id, KnowledgeDocumentStatus? status, int? limit, string? cursor, OtomoDbContext db, CancellationToken ct)
    {
        await FindAsync(db, id, ct);
        var page = PageRequest.From(limit, cursor);
        var query = db.KnowledgeDocuments.AsNoTracking().Where(d => d.KnowledgeBaseId == id);
        if (status is { } s)
        {
            query = query.Where(d => d.Status == s);
        }
        if (page.After is { } after)
        {
            // Newest first.
            var afterTime = new DateTimeOffset(after.SortKey, TimeSpan.Zero);
            query = query.Where(d => d.CreatedAt < afterTime || (d.CreatedAt == afterTime && d.Id.CompareTo(after.Id) < 0));
        }
        var rows = await query.OrderByDescending(d => d.CreatedAt).ThenByDescending(d => d.Id).Take(page.Limit + 1).ToListAsync(ct);
        var files = await FilesAsync(db, rows, ct);
        return TypedResults.Ok(page.ToPage(rows, d => Cursor.From(d.CreatedAt, d.Id), d => ToDto(d, files.GetValueOrDefault(d.FileId))));
    }

    /// <summary>Multipart field <c>files</c> (one or more): each file becomes a document; duplicates return the existing one.</summary>
    private static async Task<Accepted<List<KnowledgeDocumentDto>>> UploadAsync(
        Guid id, HttpRequest request, KnowledgeService service, IFileService fileService, OtomoDbContext db, IOptions<KnowledgeOptions> options, CancellationToken ct)
    {
        await FindAsync(db, id, ct);
        if (!request.HasFormContentType)
        {
            throw new OtomoException("unsupported_media_type", "Upload documents as multipart/form-data.", 415);
        }
        var form = await request.ReadFormAsync(ct);
        var uploads = form.Files.Where(f => f.Name is "files" or "file").ToList();
        if (uploads.Count == 0)
        {
            throw OtomoException.Validation("file_missing", "The form needs one or more 'files' fields.");
        }
        var max = options.Value.MaxDocumentBytes;
        if (uploads.FirstOrDefault(f => f.Length > max) is { } large)
        {
            throw new OtomoException("payload_too_large", $"{large.FileName} is larger than {options.Value.MaxDocumentMb} MB.", 413);
        }
        var documents = new List<KnowledgeDocument>();
        foreach (var upload in uploads)
        {
            await using var stream = upload.OpenReadStream();
            var name = Path.GetFileName(upload.FileName);
            var file = await fileService.CreateAsync(stream, name.Length == 0 ? "document" : name,
                MimeTypes.Resolve(upload.ContentType, name), FileOrigin.Knowledge, ct);
            documents.Add(await service.AddFileAsync(id, file.Id, null, ct));
        }
        var files = await FilesAsync(db, documents, ct);
        return TypedResults.Accepted((string?)null, documents.Select(d => ToDto(d, files.GetValueOrDefault(d.FileId))).ToList());
    }

    private static async Task<Accepted<KnowledgeDocumentDto>> AddUrlAsync(Guid id, AddKnowledgeUrlRequest request, KnowledgeService service, CancellationToken ct)
    {
        var document = await service.AddUrlAsync(id, request.Url, ct);
        return TypedResults.Accepted($"/api/knowledge-bases/{id}/documents/{document.Id}", ToDto(document, null));
    }

    private static async Task<Accepted<KnowledgeDocumentDto>> AddTextAsync(
        Guid id, AddKnowledgeTextRequest request, KnowledgeService service, OtomoDbContext db, CancellationToken ct)
    {
        var document = await service.AddTextAsync(id, request.Title, request.Markdown, KnowledgeSourceKind.Upload, ct);
        var files = await FilesAsync(db, [document], ct);
        return TypedResults.Accepted($"/api/knowledge-bases/{id}/documents/{document.Id}", ToDto(document, files.GetValueOrDefault(document.FileId)));
    }

    private static async Task<Ok<KnowledgeDocumentDto>> GetDocumentAsync(Guid id, Guid docId, KnowledgeService service, OtomoDbContext db, CancellationToken ct)
    {
        var document = await service.GetDocumentAsync(id, docId, ct);
        var files = await FilesAsync(db, [document], ct);
        return TypedResults.Ok(ToDto(document, files.GetValueOrDefault(document.FileId)));
    }

    private static async Task<NoContent> DeleteDocumentAsync(Guid id, Guid docId, KnowledgeService service, CancellationToken ct)
    {
        await service.DeleteDocumentAsync(id, docId, ct);
        return TypedResults.NoContent();
    }

    private static async Task<Accepted<KnowledgeDocumentDto>> ReingestAsync(Guid id, Guid docId, KnowledgeService service, OtomoDbContext db, CancellationToken ct)
    {
        var document = await service.ReingestAsync(id, docId, ct);
        var files = await FilesAsync(db, [document], ct);
        return TypedResults.Accepted($"/api/knowledge-bases/{id}/documents/{docId}", ToDto(document, files.GetValueOrDefault(document.FileId)));
    }

    private static async Task<Ok<List<KnowledgeChunkDto>>> ChunksAsync(Guid id, Guid docId, KnowledgeService service, CancellationToken ct)
    {
        var chunks = await service.GetChunkNodesAsync(id, docId, ct);
        return TypedResults.Ok(chunks.Select(c => new KnowledgeChunkDto(
            c.Id, c.Data.Index, c.Data.Text, c.Data.Headings, c.Data.Page, c.Data.TokenCount, c.Data.CharStart, c.Data.CharEnd)).ToList());
    }

    private static async Task<Ok<KnowledgeSearchResult>> SearchAsync(Guid id, KnowledgeSearchRequest request, KnowledgeService service, OtomoDbContext db, CancellationToken ct)
    {
        await FindAsync(db, id, ct);
        var topK = Math.Clamp(request.TopK ?? 8, 1, 50);
        return TypedResults.Ok(await service.SearchAsync(new KnowledgeQuery(request.Query, [id], topK, request.Mode ?? RetrievalMode.Auto), ct));
    }

    private static async Task<Ok<KnowledgeGraphDto>> GraphAsync(Guid id, string? entity, int? depth, int? limit, KnowledgeService service, CancellationToken ct)
    {
        var (nodes, edges, truncated) = await service.GetGraphAsync(id, entity, depth ?? 1, limit ?? 200, ct);
        return TypedResults.Ok(new KnowledgeGraphDto([.. nodes.Select(ToNode)], [.. edges.Select(ToEdge)], truncated));
    }

    private static async Task<Ok<KnowledgeEntityDto>> EntityAsync(Guid id, Guid entityId, KnowledgeService service, CancellationToken ct)
    {
        var detail = await service.GetEntityAsync(id, entityId, ct);
        var node = ToNode(detail.Entity);
        var names = detail.RelatedEntities.ToDictionary(n => n.Id, n => n.Name);
        var relations = detail.Relations.Select(r =>
        {
            var edge = ToEdge(r);
            var outgoing = r.From == entityId;
            var other = outgoing ? r.To : r.From;
            return new KnowledgeRelationDto(r.Id, edge.Type, edge.Description, edge.Weight, outgoing, other, names.GetValueOrDefault(other, ""));
        }).OrderByDescending(r => r.Weight).ToList();
        var chunks = detail.Chunks.Select(c =>
        {
            var data = c.Chunk.Data.Deserialize<ChunkNodeData>(OtomoJson.Options)!;
            return new KnowledgeEntityChunkDto(c.Chunk.Id, data.DocumentId, c.Document?.Title, data.Text, data.Page, data.Headings);
        }).Where(c => c.DocumentTitle is not null).ToList();
        return TypedResults.Ok(new KnowledgeEntityDto(node.Id, node.Name, node.Type, node.Description, node.MentionCount, relations, chunks));
    }

    private static async Task<Accepted<KnowledgeBaseDto>> ReindexAsync(Guid id, KnowledgeService service, OtomoDbContext db, CancellationToken ct)
    {
        await service.ReindexAsync(id, ct);
        var kb = await FindAsync(db, id, ct);
        return TypedResults.Accepted($"/api/knowledge-bases/{id}", ToDto(kb, (await UsageAsync(db, ct)).GetValueOrDefault(id) ?? []));
    }

    // Helpers

    private static async Task<KnowledgeBase> FindAsync(OtomoDbContext db, Guid id, CancellationToken ct) =>
        await db.KnowledgeBases.AsNoTracking().FirstOrDefaultAsync(k => k.Id == id, ct)
        ?? throw OtomoException.NotFound("knowledge_base_not_found", "The knowledge base does not exist.");

    private static KnowledgeBaseDto ToDto(KnowledgeBase k, IReadOnlyList<string> usedBy) => new(
        k.Id, k.Name, k.Description, k.EmbeddingModel, k.EmbeddingDimensions, k.PendingEmbeddingModel, k.PendingEmbeddingDimensions,
        k.Chunking, k.GraphExtraction, k.Status, k.DocumentCount, k.ChunkCount, usedBy, k.CreatedAt, k.UpdatedAt);

    internal static KnowledgeDocumentDto ToDto(KnowledgeDocument d, FileObject? file) => new(
        d.Id, d.KnowledgeBaseId, d.Title, d.SourceKind, d.SourceUri, d.FileId == Guid.Empty ? null : d.FileId, file?.FileName, file?.MimeType, file?.SizeBytes,
        d.Status, d.ErrorMessage, d.ChunkCount, d.IndexedAt, d.CreatedAt, d.UpdatedAt);

    private static KnowledgeGraphNodeDto ToNode(GraphNode node)
    {
        var data = node.Data.Deserialize<EntityNodeData>(OtomoJson.Options);
        return new KnowledgeGraphNodeDto(node.Id, data?.Name ?? node.Name, data?.Type ?? node.Label, data?.Description ?? "", data?.MentionCount ?? 0);
    }

    private static KnowledgeGraphEdgeDto ToEdge(GraphEdge edge)
    {
        var data = edge.Data;
        string? Str(string name) => data.ValueKind == JsonValueKind.Object && data.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var weight = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("weight", out var w) && w.TryGetDouble(out var x) ? x : 1;
        return new KnowledgeGraphEdgeDto(edge.Id, edge.From, edge.To, Str("type") ?? edge.Type, Str("description"), weight);
    }

    private static async Task<Dictionary<Guid, FileObject>> FilesAsync(OtomoDbContext db, IReadOnlyList<KnowledgeDocument> documents, CancellationToken ct)
    {
        var ids = documents.Select(d => d.FileId).Where(f => f != Guid.Empty).Distinct().ToList();
        return ids.Count == 0 ? [] : await db.Files.AsNoTracking().Where(f => ids.Contains(f.Id)).ToDictionaryAsync(f => f.Id, ct);
    }

    /// <summary>Knowledge base ID → names of the agents whose current version uses it.</summary>
    private static async Task<Dictionary<Guid, List<string>>> UsageAsync(OtomoDbContext db, CancellationToken ct)
    {
        var current = await (
            from agent in db.Agents.AsNoTracking()
            join version in db.AgentVersions.AsNoTracking() on agent.CurrentVersionId equals version.Id
            select new { agent.Name, version.Config }).ToListAsync(ct);
        var usage = new Dictionary<Guid, List<string>>();
        foreach (var agent in current.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase))
        {
            foreach (var id in agent.Config.Knowledge.KnowledgeBaseIds.Distinct())
            {
                if (!usage.TryGetValue(id, out var names))
                {
                    usage[id] = names = [];
                }
                names.Add(agent.Name);
            }
        }
        return usage;
    }
}
