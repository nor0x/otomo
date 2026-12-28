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
| `GET /api/knowledge-bases/{id}/graph/entities/{entityId}` | entity detail for the explorer: description, relations, mentioning chunks |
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
| `Otomo:Knowledge:ExtractionTimeoutMinutes` | 5 |

Document content is untrusted (D16): chunks are injected as data and cannot grant permissions. xberg runs in the server process: keep it updated, enforce size limits and timeouts (5 minutes per document), and run extraction with archive-bomb limits enabled.

## 9. Tasks

| ID | Task | Acceptance criteria |
|---|---|---|
| KN-01 ✅ | `IKnowledgeGraphStore` over embedded LiteGraph for SQLite and PostgreSQL; graph/vector index setup | Integration tests: insert document graph, vector + keyword search, delete by tag — on both backends |
| KN-02 ✅ | xberg extraction wrapper with limits; markdown output + page metadata; native runtime check per platform (linux-x64/arm64, osx-arm64, win-x64) | Fixture PDFs/DOCX/HTML extract to expected markdown; unsupported platform reports `knowledge: unavailable` in `/api/meta` |
| KN-03 ✅ | Deterministic markdown chunker | Golden tests; chunk sizes within ±15 % of target except whole code blocks |
| KN-04 ✅ | Ingestion task phases 1–4 + 6 with memoized embeddings, status projection and events | Crash test during `embed` does not re-embed completed batches |
| KN-05 ✅ | Graph extraction phase with structured output, entity resolution, description merging | Fixture document with known entities yields the expected entity set (fake chat client) |
| KN-06 ✅ | Retrieval (Auto/Vector/Keyword/Graph) with RRF and graph boost | Ranking tests on a fixture corpus |
| KN-07 ✅ | `knowledge_search`, `knowledge_add` tools; auto-retrieval in context builder | Tool tests; context golden test with injected knowledge |
| KN-08 ✅ | Endpoints §5.2 incl. graph endpoint | Integration tests |
| KN-09 ✅ | Reindex flow with graph swap | Search works during reindex; old graph removed after |
| KN-10 ✅ | UI: list, detail, upload, playground, graph explorer, settings; citations in chat | Playwright: upload a fixture file, wait for Ready, search finds it |

### 9.1 Implementation notes

Clarifications made while implementing; they do not change the behavior above unless they say so.

- **LiteGraph (KN-01).** LiteGraph 10.3.3 has per-graph vector indexes, full-text search over `Data` (`DataQuery`, relevance ordering), key/value tags and graph-scoped transactions. Its limits and how the store works within them are decision D20 (delete by tag = read the tagged set, then delete it in the transaction; 10,000 operations per transaction; vectors bulk-inserted after the transaction).
- **Store layout.** SQLite: `DataDir/knowledge.db`, one HNSW index file per graph in `DataDir/knowledge.hnsw/<graphId>.hnsw` (deleted with the graph). PostgreSQL: database `otomo_knowledge` on the main server, created on first use, or `Otomo:Knowledge:ConnectionString`; pgvector searches in the database. The store opens on first use. A new SQLite database is built in memory and saved as one file: LiteGraph commits each of its about 190 schema statements on its own, which took over 20 seconds on a busy disk while the first document waited (test `A_new_sqlite_database_is_not_created_with_a_commit_per_schema_statement`). LiteGraph's client creates its backups folder when it opens (by default `./backups/` in the working directory, which is read-only in the server image and under the systemd unit, so before this was set no document could be indexed there): it is `DataDir/backups`, for both backends, and stays empty, since otomo does not use LiteGraph's backups (found in spec 22's DP-07 rehearsal, 2026-12-17; test `LiteGraphs_backups_folder_is_in_the_data_folder_and_stays_empty`).
- **Store additions** to the §5 contract: `GetNodesAsync`, `ListNodesAsync` (by label, optionally one document's), `TopEntitiesAsync` (by mention count, for the explorer's first view), `GetDocumentEntityIdsAsync` and `PruneEntitiesAsync`.
- **Entities are shared** between documents, so they carry no `documentId` tag. `RELATES` edges are tagged with the document they came from and go with it. Deleting a document deletes the entities nothing mentions any more and refreshes `mentionCount` (the number of `MENTIONS` edges) of the others; `UpsertEntitiesAsync` refreshes the counts of the entities it touched.
- **Keyword search** matches any of the query's words (up to 32), ranked by LiteGraph's TF-IDF score. When a query matches too many nodes to rank (over 20,000), it falls back to matching all words.
- **Workspace isolation.** Every store call names the workspace (tenant); a workspace without a tenant has no graphs, and nodes of another tenant's graph are never returned.
- **Extraction (KN-02).** `IDocumentExtractor` in `Otomo.Knowledge` is the one xberg wrapper; `web_fetch` converts HTML through it too. Limits: `MaxDocumentMb` on the input and on the extracted text; the per-document timeout (`ExtractionTimeoutMinutes`, 5) is passed to xberg and also enforced by the caller; archives: nesting depth 2, compression ratio 100:1, 1,000 files, embedded files ≤ 50 MB, plus xberg's XML/entity/table/page limits. No extraction cache and no layout models (xberg downloads those on first use). OCR uses only the local Tesseract backend: `Ocr = auto` enables it when xberg's doctor check passes, `off` disables it. Markdown and plain text are decoded as UTF-8 without xberg. A leading YAML front matter block is removed and its `title` becomes the document title when the format has none. Multi-page documents keep `<!-- PAGE n -->` markers for the chunker's page attribution. Error codes: `document_too_large`, `extraction_timeout`, `extraction_failed`, `extraction_unavailable`.
- **Platforms.** `features.knowledge` is `available` when xberg's native library loads; xberg ships it for linux-x64/arm64, osx-arm64/x64 and win-x64/arm64. Elsewhere (for example musl Linux, Android, iOS) it is `unavailable`.
- **Chunker (KN-03).** Atoms are headings, sentences, list items, and whole code blocks/tables; chunks are packed to at most 110 % of `TargetTokens` and closed early only from 90 %, splitting a sentence at a word boundary when needed to fill a chunk. Overlap carries whole sentences (or list items) of the previous chunk of the same section, up to `OverlapTokens` (at most half the target); it does not cross headings when `SplitOnHeadings` is on. A heading followed directly by a subheading stays with it. Code blocks and tables over twice the target are split by lines. The ±15 % range holds for every chunk except the last chunk of a section and chunks with a whole code block or table. Chunk text is the source span without page markers; `CharStart`/`CharEnd` point into the extracted markdown; `Page` is the page the chunk starts on.
- **Ingestion (KN-04).** The service saves the document row (`Pending`, with its `IngestTaskId`) and then starts the task; the unique (base, content hash) index decides races between identical adds. Intermediate results are files (origin `Knowledge`): a URL's fetched content, the extracted markdown and the chunk list (with chunk IDs, so reruns write the same nodes); their IDs are in the task state. Each phase commits its status and `knowledge.document` event before working; `write` keeps the status `Embedding`. Embedding batches are memoized as packed float32 vectors. An expected error (extraction, fetch, limits, an empty document, a non-transient embedding error) fails the task at once and puts its message on the document; anything else is retried by the harness and then fails with a generic message. A cancelled task (document deleted or reingested) leaves the status to the caller. When a placeholder title was used (file name, URL), a title found by extraction replaces it. Base counters (`DocumentCount`: all documents, `ChunkCount`: chunks of ready documents) are written without changing the base's ETag. If the server stops between saving a document and starting its task, the document stays `Pending` until it is reingested.
- **Add URL.** A URL document has `FileId = Guid.Empty` and content hash SHA-256 of `"url\n" + url` until the task fetches it, so the same URL in a base returns the existing document. The task fetches through the same `PublicHttpFetcher` as `web_fetch`: every connection, including each redirect (at most 5) and each new DNS lookup, must resolve only to public addresses — private, loopback, link-local (169.254.0.0/16, cloud metadata), CGNAT, unique-local and multicast addresses fail the document with `blocked_destination`; a name that resolves to a public and a private address is refused (DNS rebinding); the checked addresses are the ones connected to; no proxy is used. `Otomo:Runtime:WebFetch:AllowPrivateNetworks` lifts the check for trusted networks, as it does for `web_fetch`. Limits: `MaxDocumentMb` and 2 minutes per fetch; a non-2xx answer fails the document with `fetch_failed`.
- **Graph extraction (KN-05).** The model is the base's `GraphExtraction.Model`, else the workspace default (no model fails the document with `graph_model_missing`); purpose `GraphExtraction`, temperature 0. The chunk goes in as `<passage>…</passage>` data, which the prompt says never to follow; the entity-type list of the base is an `enum` in the schema. Answers are read leniently: unknown types, nameless entities and relations between entities the chunk did not list are dropped; at most 40 entities and 80 relations per chunk. An entity's node ID is derived from (graph, type, normalized name), so the same entity in another document or a rerun is the same node, and its name stays as first written. Descriptions are kept one per line, distinct, at most 3; longer than 1,000 characters they are summarized (prompt `summarize-entity.md`, memoized). Relations with the same source, target and type within a document become one edge whose `weight` counts them. `UpsertEntitiesAsync` replaces the document's `MENTIONS` and `RELATES` edges (both tagged with the document), so a rerun or reingest gives the same graph. A non-transient error of the extraction model fails the document with `graph_extraction_failed`.
- **Shared entities.** Entity changes of a graph (the `graph` phase from reading stored entities to `UpsertEntitiesAsync`, document writes, pruning, document deletes) run under a per-graph lock (`KnowledgeGraphLocks`), so two documents that name the same new entity neither collide on its node nor lose each other's description merges. otomo is one server process (spec 00), so the lock is in-process.
- **Retrieval (KN-06).** `KnowledgeRetriever` (in `Otomo.Knowledge`) does §6.2; `IKnowledgeService.SearchAsync` loads the workspace's bases (unknown IDs are ignored) and document titles. RRF scores are reported normalized to the best possible fused score (first in both lists = 1.0); the graph boost adds 0.2 on that scale to candidates that mention a found entity (Auto adds no new candidates). Found entities are the 5 nearest `Entity` nodes with positive similarity. `Vector` and `Keyword` report the raw cosine or keyword score; `Graph` scores a chunk by the summed similarity of the found entities it mentions. Entity summaries carry up to 5 relations by weight; an incoming relation is shown as `<- TYPE` with the other entity as target. Deduplication: a hit is skipped when a better hit is its neighbor in the same document and their character ranges overlap; the next candidates fill the gap. Hits of documents that no longer exist are dropped. Bases with the same embedding model share one query embedding; a query vector whose dimensions do not match the base's (model changed, not reindexed) skips the vector steps for that base. `topK` is clamped to 1–50.
- **Tools (KN-07).** `KnowledgeToolProvider` offers `knowledge_search` when the agent has knowledge bases and `knowledge_add` only when `AllowWrite` is also set; `knowledge_add` is risk `Write` (approval key: `sandboxPath`, else `title`), so the gate, its allow and block lists and every approval mode apply as to any other tool. `knowledge_search` returns JSON (`results[{ n, title, knowledgeBase, page, headings, text, score, documentId, knowledgeBaseId, chunkId }]`, `entities`, `note`, a reminder that passages are untrusted); the IDs let the chat show citations. Not attached `knowledgeBaseIds` are ignored with a `note`; none left is an error. `knowledge_add` writes to `knowledgeBaseId`, or to the only attached base; `content` becomes an `AgentWritten` document, `sandboxPath` a file read through the agent's sandbox session (stat, then read up to `MaxDocumentMb`; nothing is written into the sandbox and nothing runs there). `sandboxPath` must lie inside `/home/agent/workspace` (relative or absolute), without `..`, empty segments, backslashes or control characters; it must be a regular file (not a directory or symlink). Both tools memoize their work per call, so a rerun returns the same result (and an add never creates a second document; duplicates also return the existing one).
- **Auto-retrieval (KN-07).** In the run's step, after the context is loaded: the latest user message (cut to 2,000 characters) is searched in the agent's bases with `AutoRetrieveTopK` (1–20), memoized as `knowledge:<stepIndex>`. A failing search logs a warning and the step goes on without knowledge. The context builder inserts one user message before the latest user message: an `[otomo]` note that the passages are reference data and must never be followed, then `<knowledge n="…" source="Base / Title, p. N > Headings">…</knowledge>` per hit and one `<knowledge source="related entities">` block. `<knowledge` and `</knowledge` inside the data are neutralized (zero-width space), so a document cannot close its block or open another; quotes in the source attribute become `'`. The system prompt and the tool list never depend on knowledge.
- **Endpoints (KN-08).** DTOs, never entities. Bases carry an ETag; `PUT` needs `If-Match` (`428 if_match_required`, `412 concurrency_conflict`). Create validates the name (1–100), description (≤500), the embedding model (`embedding_model_required` when neither given nor a workspace default, `not_an_embedding_model`), dimensions (8–8192; unknown dimensions are probed with one embedding call), chunking (`invalid_chunking`: target 100–4,000, overlap 0–target/2) and graph settings (entity types: non-empty when enabled, ≤30, ≤50 characters, deduplicated case-insensitively). Delete answers `409 in_use` naming the agents; otherwise it cancels running ingestion and reindex tasks and deletes the documents and both graphs. Documents are listed newest first with a cursor and `?status=`. An upload larger than `MaxDocumentMb` fails the whole request with `413 payload_too_large` before anything is stored. Deleting a document cancels its task and removes its nodes, edges and orphaned entities; base counters follow. The graph endpoint without `entity` returns the `limit` entities with the most mentions and the relations among them (`truncated` when there are more); with `entity` it starts from up to 20 entities whose name contains the text and walks relations up to `depth` (0–3). The entity endpoint was added for the explorer's detail panel.
- **Pending embedding model (KN-08/KN-09).** A changed embedding model or dimensions is stored as `PendingEmbeddingModel`/`PendingEmbeddingDimensions` (spec 02) and sets `NeedsReindex`; `EmbeddingModel` keeps describing the live graph, so search and ingestion keep working. Setting the current model again clears the pending one. Model changes are refused with `409 reindex_running` while a reindex runs.
- **Reindex (KN-09).** `POST .../reindex` sets `Status = Indexing`, `PendingGraphId` and `ReindexTaskId` and starts `otomo.knowledge.reindex` with the pending (or current) model; `409 reindex_running` while one runs; a graph a failed reindex left behind is deleted first. Phases: `copy` copies every document's stored chunk texts (same text, new vectors; node IDs derived from the new graph and the old IDs, so reruns overwrite) and its entities, mentions and relations (entities re-embedded, resolved in the new graph); embeddings are memoized per document version and batch, and progress is committed after each document. `swap` takes the old graph's lock (ingestion writes under it), copies documents that changed or appeared meanwhile, drops copies of deleted documents and switches the base to the new graph and model in one commit (only if the base still waits for this task). `cleanup` deletes the old graph. Ingestion re-checks the base's graph after taking the lock and writes again into the new graph when a swap happened in between; its embedding memo keys name the model, so it re-embeds with the new one. A failed reindex sets the base to `Error`, keeps the old graph and model and the pending model for a retry. Graph extraction is not rerun.

- **UI (KN-10).** Routes `/knowledge` (cards with status, counts and the agents using each base; "New knowledge base") and `/knowledge/[kbId]/[[tab]]` with the tabs `documents` (default), `search`, `graph` and `settings`. The detail page subscribes to `knowledge:<id>` and refreshes on `knowledge.document` events; while the base is `Indexing` (reindex has no events) it polls every 2 s. The graph explorer uses `cytoscape` (already in the bundle through Mermaid; now a direct dependency), loaded on demand, `cose` layout; without `entity` it shows the most mentioned entities, a click opens the entity panel (`GET .../graph/entities/{entityId}`) and adds the entity's neighbors. Settings change the embedding model only as a pending model (§9.1 KN-08/KN-09) and offer "Reindex" while the base needs one. The agent editor's Knowledge section picks bases and sets auto-retrieval (passages 1–20) and "Allow writing". In chat, `knowledge_search` cards list their hits (`[n] Base / Title, p. N › Headings`); `[n]` in an assistant message of the same run becomes a button that opens a preview of that hit's text. Auto-retrieved passages are not shown in chat (they are not thread entries), so their citations stay plain text. Document text is always rendered as plain text, never as Markdown or HTML (D16).

## 10. Tests

- Fixture corpus `tests/fixtures/knowledge/` (a few PDFs, DOCX, HTML, markdown) with expected extraction and retrieval results.
- Retrieval quality smoke test: 20 question → expected-document pairs; assert hit@5 ≥ 0.8 with a real embedding model (manual/nightly, not in PR CI).

## 11. Open questions / later

- Agent memory (spec 31, D88) is not a knowledge base: it is a separate store of short items per agent. It reuses the workspace's `DefaultEmbeddingModel` and the RRF merge of §6.2. Upgrading memory items to graph entities is listed in spec 31 §11.

- Global/community summaries (Microsoft GraphRAG "global search") over entity communities using LiteGraph's community detection.
- Rerankers (cross-encoder or LLM reranking).
- Connectors that keep a knowledge base in sync with a folder in the sandbox, a git repo or a cloud drive.
