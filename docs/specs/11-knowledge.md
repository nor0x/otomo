# 11 — Knowledge (RAG + GraphRAG)

## 1. Goal & scope

Give agents their own knowledge: knowledge bases of documents that are extracted (xberg), chunked, embedded and stored in LiteGraph as a graph with vectors, plus entities and relations extracted by a model (GraphRAG). Agents search it with a tool or get relevant chunks injected automatically.

**In scope:** LiteGraph setup and graph layout, the ingestion pipeline as a durable task, chunking, embeddings, entity/relation extraction and entity resolution, hybrid retrieval (vector + keyword + graph), the `knowledge_search` and `knowledge_add` tools, auto-retrieval, reindexing, endpoints, the knowledge UI (documents, search playground, graph explorer).

**Out of scope:** web crawling of whole sites (later); syncing external sources such as Google Drive (later, likely via MCP).

## 2. Depends on

- 02 (`KnowledgeBase`, `KnowledgeDocument`, `FileObject`), 04 (embedding generators, chat models for extraction), 06 (tools, context builder hook), 07 (durable tasks).

## 3. Concepts

Knowledge base, knowledge document, chunk, entity (glossary). A knowledge base can be attached to many agents (`AgentConfig.Knowledge.KnowledgeBaseIds`). "An agent's own knowledge" is simply a knowledge base attached only to that agent; the agent editor offers "Create a knowledge base for this agent".

## 4. Data model

### 4.1 LiteGraph layout
- Embedded `LiteGraphClient` (NuGet `LiteGraph`), backend per D7: SQLite file `DataDir/knowledge.db` with a file-backed HNSW index, or PostgreSQL + pgvector (database `otomo_knowledge` on the same server).
- **Tenant** = workspace (`TenantGUID = WorkspaceId`). **Graph** = knowledge base (`GraphGUID = KnowledgeBase.GraphId`).
- Nodes (label → `Data` JSON):

| Label | Data | Vector |
|---|---|---|
| `Document` | `{ documentId, title, sourceKind, sourceUri, mimeType, pages? }` | — |
| `Chunk` | `{ documentId, index, text, headings: string[], page?, charStart, charEnd, tokenCount }` | embedding of `headings + text` |
| `Entity` | `{ name, normalizedName, type, description, mentionCount }` | embedding of `name: description` |

- Edges: `Document -HAS_CHUNK-> Chunk`, `Chunk -NEXT-> Chunk`, `Chunk -MENTIONS-> Entity`, `Entity -RELATES {type, description, weight}-> Entity`.
- Tags on all nodes: `documentId`, so deleting a document removes its nodes by tag.

> Implementer note: confirm LiteGraph's current API for vector indexes per graph, full-text search over `Data`, tag queries and transactions at implementation time, and wrap it in `IKnowledgeGraphStore` so the rest of otomo does not depend on LiteGraph types.

### 4.2 Settings records

```csharp
public sealed record ChunkingSettings(int TargetTokens = 800, int OverlapTokens = 100, bool SplitOnHeadings = true);
public sealed record GraphExtractionSettings(bool Enabled = false, ModelRef? Model = null,
    string[] EntityTypes = default!);  // default: Person, Organization, Location, Product, Concept, Event, Technology
```

## 5. Contracts

```csharp
public interface IKnowledgeGraphStore      // thin wrapper over LiteGraph
{
    Task EnsureGraphAsync(Guid workspaceId, Guid graphId, int dimensions, CancellationToken ct);
    Task DeleteGraphAsync(Guid workspaceId, Guid graphId, CancellationToken ct);
    Task ReplaceDocumentAsync(Guid workspaceId, Guid graphId, DocumentGraph doc, CancellationToken ct);  // delete by tag + insert, one transaction
    Task DeleteDocumentAsync(Guid workspaceId, Guid graphId, Guid documentId, CancellationToken ct);
    Task UpsertEntitiesAsync(Guid workspaceId, Guid graphId, EntityGraphPatch patch, CancellationToken ct);
    Task<IReadOnlyList<ScoredNode>> VectorSearchAsync(Guid workspaceId, Guid graphId, string label, float[] vector, int topK, CancellationToken ct);
    Task<IReadOnlyList<ScoredNode>> KeywordSearchAsync(Guid workspaceId, Guid graphId, string label, string query, int topK, CancellationToken ct);
    Task<Subgraph> NeighborhoodAsync(Guid workspaceId, Guid graphId, IReadOnlyList<Guid> nodeIds, int depth, int maxNodes, CancellationToken ct);
}

public interface IKnowledgeService
{
    Task<KnowledgeDocument> AddFileAsync(Guid knowledgeBaseId, Guid fileId, string? title, CancellationToken ct);
    Task<KnowledgeDocument> AddUrlAsync(Guid knowledgeBaseId, string url, CancellationToken ct);
    Task<KnowledgeDocument> AddTextAsync(Guid knowledgeBaseId, string title, string markdown, KnowledgeSourceKind kind, CancellationToken ct);
    Task<KnowledgeSearchResult> SearchAsync(KnowledgeQuery query, CancellationToken ct);
    Task ReindexAsync(Guid knowledgeBaseId, CancellationToken ct);
}

public sealed record KnowledgeQuery(string Text, IReadOnlyList<Guid> KnowledgeBaseIds, int TopK = 8,
    RetrievalMode Mode = RetrievalMode.Auto);   // Auto, Vector, Keyword, Graph
public sealed record KnowledgeHit(Guid KnowledgeBaseId, string KnowledgeBaseName, Guid DocumentId, string DocumentTitle,
    Guid ChunkId, string Text, double Score, int? Page, string[] Headings);
public sealed record KnowledgeSearchResult(IReadOnlyList<KnowledgeHit> Hits, IReadOnlyList<EntitySummary> Entities);
```

### 5.1 Tools

| Tool | Args | Result |
|---|---|---|
| `knowledge_search` | `{ query, knowledgeBaseIds?: string[], topK?: 1–20, mode?: auto\|vector\|keyword\|graph }` | hits with `[n]` citation numbers, document titles, pages, plus related entities; the description tells the model to cite as `[n]` |
| `knowledge_add` | `{ knowledgeBaseId?, title, content?, sandboxPath? }` | `{ documentId, status }` — only if `AllowWrite`; `sandboxPath` uploads a file from the sandbox |

`knowledgeBaseIds` must be a subset of the agent's attached bases (others are ignored with a note).

### 5.2 Endpoints

| Method & path | Notes |
|---|---|
| `GET/POST /api/knowledge-bases`, `GET/PUT/DELETE /api/knowledge-bases/{id}` | CRUD; delete → 409 if attached to an agent's current version |
| `GET /api/knowledge-bases/{id}/documents` | paged, filter by status |
| `POST /api/knowledge-bases/{id}/documents` | multipart, many files → `202` list of documents |
| `POST /api/knowledge-bases/{id}/documents/url` | `{ url }` |
| `POST /api/knowledge-bases/{id}/documents/text` | `{ title, markdown }` |
| `DELETE /api/knowledge-bases/{id}/documents/{docId}` · `POST .../{docId}/reingest` | |
| `GET /api/knowledge-bases/{id}/documents/{docId}/chunks` | for inspection |
| `POST /api/knowledge-bases/{id}/search` | `KnowledgeQuery` → `KnowledgeSearchResult` (playground) |
| `GET /api/knowledge-bases/{id}/graph` | `?entity=<name>&depth=1&limit=200` → `{ nodes, edges }` for the explorer |
| `POST /api/knowledge-bases/{id}/reindex` | `202` |

## 6. Behavior

### 6.1 Ingestion task (`otomo.knowledge.ingest`, one per document)
Phases (each commits `KnowledgeDocument.Status` via projection and emits `knowledge.document`):

1. **`extract`** — open the file blob, run `XbergConverter.ExtractAsync` with markdown output, page metadata, OCR enabled for images and scanned PDFs when the OCR backend is available. Store the extracted markdown as a blob (`FileObject` origin `Knowledge`) and keep its ID in state, so a rerun skips extraction. URLs: fetch through the same SSRF-guarded fetcher as `web_fetch` first.
2. **`chunk`** — markdown-aware chunker (own implementation, deterministic): split on headings (keeping the heading path), then paragraphs and sentences to `TargetTokens` with `OverlapTokens`; code blocks and tables are kept whole when ≤ 2× target. Token counts with the same tokenizer as spec 06. Store chunk list as a blob; state keeps its ID.
3. **`embed`** — batches of 64 through `IEmbeddingGenerator` (purpose `Embedding`); each batch result is memoized (`ctx.MemoAsync("embed:<batch>")`) so a rerun does not pay twice.
4. **`write`** — `ReplaceDocumentAsync` (idempotent: deletes previous nodes for the document first).
5. **`graph`** (if enabled) — per chunk, call the extraction model with structured output (JSON schema: `entities[{name, type, description}]`, `relations[{source, target, type, description}]`), prompt in `Otomo.Knowledge/Prompts/extract-graph.md`, parallelism 4, memoized per chunk. Entity resolution within the knowledge base: normalize (`lower`, trim, collapse whitespace, strip punctuation) + same type → same entity; descriptions are merged (keep up to 3, then summarize with the model when they exceed 1,000 characters). Embed new/changed entities. `UpsertEntitiesAsync`.
6. **`finalize`** — `Status = Ready`, `ChunkCount`, `IndexedAt`; update KB counters.

Errors → `Failed` with `ErrorMessage`; "Reingest" restarts the task. Duplicate uploads (same `ContentHash` in the same KB) return the existing document.

### 6.2 Retrieval (`Mode = Auto`)
1. Embed the query (using each KB's embedding model; KBs with different models are searched separately).
2. Vector search on `Chunk` nodes (topK × 3) and keyword search (topK × 3) per KB.
3. Merge with Reciprocal Rank Fusion (k = 60).
4. If graph extraction is enabled: vector search `Entity` nodes (top 5); fetch their 1-hop neighborhood; boost chunks that `MENTIONS` those entities (+0.2 RRF-equivalent); return entity summaries (name, type, description, top relations) as `Entities`.
5. Deduplicate overlapping neighbor chunks, return topK.
`Vector`, `Keyword`, `Graph` modes run only their step (Graph = entity search + chunks mentioning the entities).

### 6.3 Auto-retrieval
If `Knowledge.AutoRetrieve`, the context builder (spec 06 §5.5 step 3) calls `SearchAsync` with the latest user message (top `AutoRetrieveTopK`) and injects `<knowledge>` blocks with citation numbers. Results are memoized per run step so reruns are consistent.

### 6.4 Reindex
Changing a KB's embedding model sets `Status = NeedsReindex`; search keeps working on the old vectors until "Reindex" runs a task that re-embeds stored chunk texts and entities into a new graph, then swaps `GraphId` and deletes the old graph.

## 7. UI

- **Knowledge** page: list of knowledge bases (documents, chunks, status, attached agents).
- **Knowledge base detail**: documents table (status chips with live updates, size, chunks, actions), drop zone for files, "Add URL", "Add text"; **Search playground** (query, mode, results with scores and highlighted text, entities); **Graph explorer** (force-directed graph of entities and relations with search, click to expand, side panel with entity details and source chunks; use `cytoscape.js` or `sigma.js`); **Settings** (embedding model, chunking, graph extraction toggle, model, entity types).
- Chat: `knowledge_search` tool cards list hits with titles; assistant `[n]` citations link to a chunk preview popover.

## 8. Configuration & security

| Key | Default |
|---|---|
| `Otomo:Knowledge:Backend` | same as database |
| `Otomo:Knowledge:MaxDocumentMb` | 200 |
| `Otomo:Knowledge:Ocr` | `auto` (enable if the OCR backend is available) |
| `Otomo:Knowledge:GraphExtractionParallelism` | 4 |

Document content is untrusted (D16): chunks are injected as data and cannot grant permissions. xberg runs in the server process: keep it updated, enforce size limits and timeouts (5 minutes per document), and run extraction with archive-bomb limits enabled.

## 9. Tasks

| ID | Task | Acceptance criteria |
|---|---|---|
| KN-01 | `IKnowledgeGraphStore` over embedded LiteGraph for SQLite and PostgreSQL; graph/vector index setup | Integration tests: insert document graph, vector + keyword search, delete by tag — on both backends |
| KN-02 | xberg extraction wrapper with limits; markdown output + page metadata; native runtime check per platform (linux-x64/arm64, osx-arm64, win-x64) | Fixture PDFs/DOCX/HTML extract to expected markdown; unsupported platform reports `knowledge: unavailable` in `/api/meta` |
| KN-03 | Deterministic markdown chunker | Golden tests; chunk sizes within ±15 % of target except whole code blocks |
| KN-04 | Ingestion task phases 1–4 + 6 with memoized embeddings, status projection and events | Crash test during `embed` does not re-embed completed batches |
| KN-05 | Graph extraction phase with structured output, entity resolution, description merging | Fixture document with known entities yields the expected entity set (fake chat client) |
| KN-06 | Retrieval (Auto/Vector/Keyword/Graph) with RRF and graph boost | Ranking tests on a fixture corpus |
| KN-07 | `knowledge_search`, `knowledge_add` tools; auto-retrieval in context builder | Tool tests; context golden test with injected knowledge |
| KN-08 | Endpoints §5.2 incl. graph endpoint | Integration tests |
| KN-09 | Reindex flow with graph swap | Search works during reindex; old graph removed after |
| KN-10 | UI: list, detail, upload, playground, graph explorer, settings; citations in chat | Playwright: upload a fixture file, wait for Ready, search finds it |

## 10. Tests

- Fixture corpus `tests/fixtures/knowledge/` (a few PDFs, DOCX, HTML, markdown) with expected extraction and retrieval results.
- Retrieval quality smoke test: 20 question → expected-document pairs; assert hit@5 ≥ 0.8 with a real embedding model (manual/nightly, not in PR CI).

## 11. Open questions / later

- Global/community summaries (Microsoft GraphRAG "global search") over entity communities using LiteGraph's community detection.
- Rerankers (cross-encoder or LLM reranking).
- Connectors that keep a knowledge base in sync with a folder in the sandbox, a git repo or a cloud drive.
