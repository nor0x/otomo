using System.Collections.Specialized;
using System.Runtime.CompilerServices;
using System.Text.Json;
using LiteGraph;
using LiteGraph.GraphRepositories;
using LiteGraph.GraphRepositories.Postgresql;
using LiteGraph.GraphRepositories.Sqlite;
using LiteGraph.Indexing.Vector;
using Microsoft.Extensions.Logging;
using Npgsql;
using Otomo.Core;

namespace Otomo.Knowledge.Graph;

/// <summary>
/// <see cref="IKnowledgeGraphStore"/> on an embedded <c>LiteGraphClient</c> (spec 11 §4.1): SQLite with one file-backed HNSW
/// index per graph, or PostgreSQL with pgvector. Opened on first use. LiteGraph node GUIDs are unique across graphs, so
/// every node ID belongs to exactly one graph.
/// </summary>
public sealed class LiteGraphKnowledgeStore(KnowledgeGraphConnection connection, ILogger<LiteGraphKnowledgeStore> log) : IKnowledgeGraphStore, IAsyncDisposable
{
    /// <summary>LiteGraph's limit of operations per transaction; bigger changes are split (decision D20).</summary>
    internal const int MaxTransactionOperations = 10_000;

    private const int TransactionTimeoutSeconds = 600;

    /// <summary>Vectors per bulk insert after a document's transaction.</summary>
    private const int VectorBatchSize = 500;

    /// <summary>Text relevance scores at most this many matches; broader queries fall back to matching all words.</summary>
    private const int MaxRelevanceCandidates = 20_000;

    /// <summary>
    /// LiteGraph's in-memory databases share one name, so a process has only one: stores take turns, and it only ever
    /// holds the empty schema.
    /// </summary>
    private static readonly SemaphoreSlim InMemory = new(1, 1);

    private readonly SemaphoreSlim _open = new(1, 1);

    /// <summary>Operations per transaction; lowered by tests to exercise split writes.</summary>
    internal int TransactionLimit { get; init; } = MaxTransactionOperations;
    private LiteGraphClient? _client;

    public async Task EnsureGraphAsync(Guid workspaceId, Guid graphId, int dimensions, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(dimensions, 1);
        var client = await ClientAsync(ct);
        if (!await client.Tenant.ExistsByGuid(workspaceId, ct))
        {
            try
            {
                await client.Tenant.Create(new TenantMetadata { GUID = workspaceId, Name = workspaceId.ToString() }, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (!await client.Tenant.ExistsByGuid(workspaceId, ct))
                {
                    throw;
                }
                // Created concurrently.
            }
        }
        if (await GraphExistsAsync(client, workspaceId, graphId, ct))
        {
            return;
        }
        await client.Graph.Create(new LiteGraph.Graph { TenantGUID = workspaceId, GUID = graphId, Name = graphId.ToString() }, ct);
        // SQLite gets a file-backed HNSW index per graph; on PostgreSQL pgvector searches the vectors in the database.
        if (IndexFile(graphId) is { } file)
        {
            await client.Graph.EnableVectorIndexing(workspaceId, graphId, new VectorIndexConfiguration
            {
                VectorIndexType = VectorIndexTypeEnum.HnswSqlite,
                VectorIndexFile = file,
                VectorDimensionality = dimensions,
                VectorIndexThreshold = 1,
                // Lower than LiteGraph's defaults (16/200): HnswLite inserts are slow, and recall stays good at this size.
                VectorIndexM = 12,
                VectorIndexEfConstruction = 96,
                VectorIndexEf = 64,
            }, ct);
        }
    }

    public async Task DeleteGraphAsync(Guid workspaceId, Guid graphId, CancellationToken ct)
    {
        var client = await ClientAsync(ct);
        if (await GraphExistsAsync(client, workspaceId, graphId, ct))
        {
            await client.Graph.DeleteByGuid(workspaceId, graphId, true, ct);
        }
        if (IndexFile(graphId) is { } file && Directory.Exists(Path.GetDirectoryName(file)))
        {
            // The index file and its companions (layers, WAL).
            foreach (var path in Directory.GetFiles(Path.GetDirectoryName(file)!, Path.GetFileName(file) + "*"))
            {
                try
                {
                    File.Delete(path);
                }
                catch (IOException ex)
                {
                    log.LogWarning(ex, "Could not delete the vector index file of graph {GraphId}", graphId);
                }
            }
        }
    }

    public async Task ReplaceDocumentAsync(Guid workspaceId, Guid graphId, DocumentGraph doc, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(doc);
        var client = await ClientAsync(ct);
        var documentId = doc.Document.DocumentId;
        var ops = new List<Action<TransactionRequestBuilder>>();
        await AddDocumentDeletesAsync(client, ops, workspaceId, graphId, documentId, ct);

        var tags = DocumentTags(documentId);
        var documentNode = NewNode(workspaceId, graphId, doc.DocumentNodeId, KnowledgeLabels.Document, doc.Document.Title, doc.Document, tags);
        ops.Add(tx => tx.CreateNode(documentNode));
        ChunkNode? previous = null;
        foreach (var chunk in doc.Chunks)
        {
            var node = NewNode(workspaceId, graphId, chunk.ChunkId, KnowledgeLabels.Chunk, $"chunk {chunk.Data.Index}", chunk.Data, tags);
            var hasChunk = NewEdge(workspaceId, graphId, doc.DocumentNodeId, chunk.ChunkId, KnowledgeLabels.HasChunk, null, null);
            ops.Add(tx => tx.CreateNode(node));
            ops.Add(tx => tx.CreateEdge(hasChunk));
            if (previous is not null)
            {
                var next = NewEdge(workspaceId, graphId, previous.ChunkId, chunk.ChunkId, KnowledgeLabels.Next, null, null);
                ops.Add(tx => tx.CreateEdge(next));
            }
            previous = chunk;
        }
        await ExecuteAsync(client, workspaceId, graphId, ops, ct);
        await AddVectorsAsync(client, workspaceId, graphId, KnowledgeLabels.Chunk, doc.Chunks.Select(c => (c.ChunkId, (float[]?)c.Vector)), ct);
    }

    public async Task DeleteDocumentAsync(Guid workspaceId, Guid graphId, Guid documentId, CancellationToken ct)
    {
        var client = await ClientAsync(ct);
        if (!await GraphExistsAsync(client, workspaceId, graphId, ct))
        {
            return;
        }
        var entities = await GetDocumentEntityIdsAsync(workspaceId, graphId, documentId, ct);
        var ops = new List<Action<TransactionRequestBuilder>>();
        await AddDocumentDeletesAsync(client, ops, workspaceId, graphId, documentId, ct);
        await ExecuteAsync(client, workspaceId, graphId, ops, ct);
        await PruneEntitiesAsync(workspaceId, graphId, entities, ct);
    }

    public async Task UpsertEntitiesAsync(Guid workspaceId, Guid graphId, EntityGraphPatch patch, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(patch);
        var client = await ClientAsync(ct);
        var existing = new Dictionary<Guid, Node>();
        if (patch.Entities.Count > 0)
        {
            await foreach (var node in client.Node.ReadByGuids(workspaceId, [.. patch.Entities.Select(e => e.EntityId)], true, true, ct))
            {
                if (node.GraphGUID == graphId)
                {
                    existing[node.GUID] = node;
                }
            }
        }

        var ops = new List<Action<TransactionRequestBuilder>>();
        // The document's previous mentions and relations go first: the patch is the document's whole entity graph.
        await AddDocumentEdgeDeletesAsync(client, ops, workspaceId, graphId, patch.DocumentId, ct);
        var entities = patch.Entities.DistinctBy(e => e.EntityId).ToList();
        foreach (var entity in entities)
        {
            var id = entity.EntityId;
            if (existing.TryGetValue(id, out var stored))
            {
                stored.Name = Cut(entity.Data.Name);
                stored.Data = JsonSerializer.SerializeToElement(entity.Data, OtomoJson.Options);
                ops.Add(tx => tx.UpdateNode(stored, id));
            }
            else
            {
                var node = NewNode(workspaceId, graphId, id, KnowledgeLabels.Entity, entity.Data.Name, entity.Data, null);
                ops.Add(tx => tx.CreateNode(node));
            }
        }
        var tags = DocumentTags(patch.DocumentId);
        foreach (var mention in patch.Mentions.Distinct())
        {
            var edge = NewEdge(workspaceId, graphId, mention.ChunkId, mention.EntityId, KnowledgeLabels.Mentions, null, tags);
            ops.Add(tx => tx.CreateEdge(edge));
        }
        foreach (var relation in patch.Relations)
        {
            var data = new RelationData(relation.Type, relation.Description, relation.Weight);
            var edge = NewEdge(workspaceId, graphId, relation.SourceEntityId, relation.TargetEntityId, KnowledgeLabels.Relates, data, tags);
            ops.Add(tx => tx.CreateEdge(edge));
        }
        await ExecuteAsync(client, workspaceId, graphId, ops, ct);
        foreach (var entity in entities.Where(e => e.Vector is not null && existing.ContainsKey(e.EntityId)))
        {
            await client.Vector.DeleteNodeVectors(workspaceId, graphId, entity.EntityId, ct);
        }
        await AddVectorsAsync(client, workspaceId, graphId, KnowledgeLabels.Entity, entities.Select(e => (e.EntityId, e.Vector)), ct);
        await PruneEntitiesAsync(workspaceId, graphId, [.. entities.Select(e => e.EntityId)], ct);
    }

    public async Task<IReadOnlyList<ScoredNode>> VectorSearchAsync(Guid workspaceId, Guid graphId, string label, float[] vector, int topK, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(vector);
        var client = await ClientAsync(ct);
        if (topK < 1 || !await GraphExistsAsync(client, workspaceId, graphId, ct))
        {
            return [];
        }
        var request = new VectorSearchRequest
        {
            TenantGUID = workspaceId,
            GraphGUID = graphId,
            Domain = VectorSearchDomainEnum.Node,
            SearchType = VectorSearchTypeEnum.CosineSimilarity,
            Embeddings = [.. vector],
            TopK = topK,
            Labels = [label],
        };
        var hits = new List<ScoredNode>();
        await foreach (var result in client.Vector.Search(request, ct))
        {
            if (result.Node is { } node && node.GraphGUID == graphId && hits.All(h => h.NodeId != node.GUID))
            {
                hits.Add(new ScoredNode(node.GUID, label, result.Score ?? 0, ToJson(node.Data)));
            }
        }
        return [.. hits.OrderByDescending(h => h.Score).Take(topK)];
    }

    public async Task<IReadOnlyList<ScoredNode>> KeywordSearchAsync(Guid workspaceId, Guid graphId, string label, string query, int topK, CancellationToken ct)
    {
        var words = DataQuery.SplitWords(query ?? "").Where(w => w.Length > 0).Distinct(StringComparer.Ordinal).Take(DataQuery.MaxTerms).ToList();
        var client = await ClientAsync(ct);
        if (words.Count == 0 || topK < 1 || !await GraphExistsAsync(client, workspaceId, graphId, ct))
        {
            return [];
        }
        try
        {
            return await ReadByTextAsync(client, workspaceId, graphId, label, string.Join(" OR ", words), topK, ct);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            // Too many matches to rank (or a query LiteGraph refuses): match all words instead, which narrows the set.
            log.LogDebug(ex, "Keyword search over graph {GraphId} falls back to matching all words", graphId);
            try
            {
                return await ReadByTextAsync(client, workspaceId, graphId, label, string.Join(' ', words), topK, ct);
            }
            catch (Exception inner) when (inner is InvalidOperationException or ArgumentException)
            {
                log.LogInformation(inner, "Keyword search over graph {GraphId} found too many matches to rank", graphId);
                return [];
            }
        }
    }

    public async Task<Subgraph> NeighborhoodAsync(Guid workspaceId, Guid graphId, IReadOnlyList<Guid> nodeIds, int depth, int maxNodes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(nodeIds);
        var client = await ClientAsync(ct);
        if (nodeIds.Count == 0 || maxNodes < 1 || !await GraphExistsAsync(client, workspaceId, graphId, ct))
        {
            return Subgraph.Empty;
        }
        var nodes = new Dictionary<Guid, GraphNode>();
        var edges = new Dictionary<Guid, GraphEdge>();
        foreach (var start in nodeIds.Distinct())
        {
            if (nodes.Count >= maxNodes)
            {
                break;
            }
            var result = await client.Graph.GetSubgraph(workspaceId, graphId, start, Math.Clamp(depth, 0, 3), maxNodes, maxNodes * 4, true, true, ct);
            foreach (var node in result?.Nodes ?? [])
            {
                if (node.GraphGUID == graphId && nodes.Count < maxNodes)
                {
                    nodes.TryAdd(node.GUID, ToGraphNode(node));
                }
            }
            foreach (var edge in result?.Edges ?? [])
            {
                if (edge.GraphGUID == graphId)
                {
                    edges.TryAdd(edge.GUID, ToGraphEdge(edge));
                }
            }
        }
        return new Subgraph([.. nodes.Values], [.. edges.Values.Where(e => nodes.ContainsKey(e.From) && nodes.ContainsKey(e.To))]);
    }

    public async Task<IReadOnlyList<GraphNode>> GetNodesAsync(Guid workspaceId, Guid graphId, IReadOnlyCollection<Guid> nodeIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(nodeIds);
        if (nodeIds.Count == 0)
        {
            return [];
        }
        var client = await ClientAsync(ct);
        var nodes = new List<GraphNode>();
        await foreach (var node in client.Node.ReadByGuids(workspaceId, [.. nodeIds.Distinct()], true, true, ct))
        {
            if (node.GraphGUID == graphId)
            {
                nodes.Add(ToGraphNode(node));
            }
        }
        return nodes;
    }

    public async IAsyncEnumerable<GraphNode> ListNodesAsync(Guid workspaceId, Guid graphId, string label, Guid? documentId, [EnumeratorCancellation] CancellationToken ct)
    {
        var client = await ClientAsync(ct);
        if (!await GraphExistsAsync(client, workspaceId, graphId, ct))
        {
            yield break;
        }
        var tags = documentId is { } id ? DocumentTags(id) : null;
        await foreach (var node in client.Node.ReadMany(workspaceId, graphId, null, [label], tags, null, EnumerationOrderEnum.CreatedAscending, 0, true, true, ct))
        {
            yield return ToGraphNode(node);
        }
    }

    public async Task<IReadOnlyList<GraphNode>> TopEntitiesAsync(Guid workspaceId, Guid graphId, int limit, CancellationToken ct)
    {
        var client = await ClientAsync(ct);
        if (limit < 1 || !await GraphExistsAsync(client, workspaceId, graphId, ct))
        {
            return [];
        }
        // By the mention counts the store keeps (LiteGraph's ReadMostConnected fails on PostgreSQL in 10.3.3).
        var nodes = new List<GraphNode>();
        await foreach (var node in client.Node.ReadMany(workspaceId, graphId, null, [KnowledgeLabels.Entity], null, null, EnumerationOrderEnum.CreatedAscending, 0, true, false, ct))
        {
            nodes.Add(ToGraphNode(node));
        }
        return [.. nodes.OrderByDescending(MentionCount).ThenBy(n => n.Name, StringComparer.OrdinalIgnoreCase).Take(limit)];
    }

    public async Task<IReadOnlyList<Guid>> GetDocumentEntityIdsAsync(Guid workspaceId, Guid graphId, Guid documentId, CancellationToken ct)
    {
        var client = await ClientAsync(ct);
        if (!await GraphExistsAsync(client, workspaceId, graphId, ct))
        {
            return [];
        }
        var entities = new HashSet<Guid>();
        await foreach (var chunk in client.Node.ReadMany(workspaceId, graphId, null, [KnowledgeLabels.Chunk], DocumentTags(documentId), null, EnumerationOrderEnum.CreatedAscending, 0, false, false, ct))
        {
            await foreach (var edge in client.Edge.ReadEdgesFromNode(workspaceId, graphId, chunk.GUID, [KnowledgeLabels.Mentions], null, null, EnumerationOrderEnum.CreatedAscending, 0, false, false, ct))
            {
                entities.Add(edge.To);
            }
        }
        return [.. entities];
    }

    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<Guid>>> GetMentioningChunksAsync(
        Guid workspaceId, Guid graphId, IReadOnlyCollection<Guid> entityIds, int maxPerEntity, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entityIds);
        var result = new Dictionary<Guid, IReadOnlyList<Guid>>();
        var client = await ClientAsync(ct);
        if (entityIds.Count == 0 || maxPerEntity < 1 || !await GraphExistsAsync(client, workspaceId, graphId, ct))
        {
            return result;
        }
        foreach (var entity in entityIds.Distinct())
        {
            var chunks = new List<Guid>();
            await foreach (var edge in client.Edge.ReadEdgesToNode(workspaceId, graphId, entity, [KnowledgeLabels.Mentions], null, null, EnumerationOrderEnum.CreatedAscending, 0, false, false, ct))
            {
                if (edge.GraphGUID == graphId && !chunks.Contains(edge.From))
                {
                    chunks.Add(edge.From);
                }
                if (chunks.Count >= maxPerEntity)
                {
                    break;
                }
            }
            result[entity] = chunks;
        }
        return result;
    }

    public async Task<EntityGraphPatch> GetDocumentEntityGraphAsync(Guid workspaceId, Guid graphId, Guid documentId, CancellationToken ct)
    {
        var client = await ClientAsync(ct);
        if (!await GraphExistsAsync(client, workspaceId, graphId, ct))
        {
            return new EntityGraphPatch(documentId, [], [], []);
        }
        var mentions = new List<MentionEdge>();
        await foreach (var chunk in client.Node.ReadMany(workspaceId, graphId, null, [KnowledgeLabels.Chunk], DocumentTags(documentId), null, EnumerationOrderEnum.CreatedAscending, 0, false, false, ct))
        {
            await foreach (var edge in client.Edge.ReadEdgesFromNode(workspaceId, graphId, chunk.GUID, [KnowledgeLabels.Mentions], null, null, EnumerationOrderEnum.CreatedAscending, 0, false, false, ct))
            {
                mentions.Add(new MentionEdge(chunk.GUID, edge.To));
            }
        }
        var entities = new List<EntityNode>();
        var ids = mentions.Select(m => m.EntityId).Distinct().ToList();
        if (ids.Count > 0)
        {
            await foreach (var node in client.Node.ReadByGuids(workspaceId, ids, true, true, ct))
            {
                if (node.GraphGUID == graphId && ToJson(node.Data).Deserialize<EntityNodeData>(OtomoJson.Options) is { } data)
                {
                    entities.Add(new EntityNode(node.GUID, data, null));
                }
            }
        }
        var relations = new List<RelationEdge>();
        await foreach (var edge in client.Edge.ReadMany(workspaceId, graphId, null, [KnowledgeLabels.Relates], DocumentTags(documentId), null, EnumerationOrderEnum.CreatedAscending, 0, true, false, ct))
        {
            var data = ToJson(edge.Data);
            var type = data.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
            var description = data.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "";
            var weight = data.TryGetProperty("weight", out var w) && w.TryGetDouble(out var x) ? x : 1;
            relations.Add(new RelationEdge(edge.From, edge.To, type, description, weight));
        }
        return new EntityGraphPatch(documentId, entities, mentions, relations);
    }

    public async Task<IReadOnlyList<GraphEdge>> GetRelationsAsync(Guid workspaceId, Guid graphId, IReadOnlyCollection<Guid> entityIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entityIds);
        var client = await ClientAsync(ct);
        if (entityIds.Count == 0 || !await GraphExistsAsync(client, workspaceId, graphId, ct))
        {
            return [];
        }
        var edges = new Dictionary<Guid, GraphEdge>();
        foreach (var entity in entityIds.Distinct())
        {
            await foreach (var edge in client.Edge.ReadEdgesFromNode(workspaceId, graphId, entity, [KnowledgeLabels.Relates], null, null, EnumerationOrderEnum.CreatedAscending, 0, true, false, ct))
            {
                edges.TryAdd(edge.GUID, ToGraphEdge(edge));
            }
            await foreach (var edge in client.Edge.ReadEdgesToNode(workspaceId, graphId, entity, [KnowledgeLabels.Relates], null, null, EnumerationOrderEnum.CreatedAscending, 0, true, false, ct))
            {
                edges.TryAdd(edge.GUID, ToGraphEdge(edge));
            }
        }
        return [.. edges.Values];
    }

    public async Task PruneEntitiesAsync(Guid workspaceId, Guid graphId, IReadOnlyCollection<Guid> entityIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entityIds);
        if (entityIds.Count == 0)
        {
            return;
        }
        var client = await ClientAsync(ct);
        var ops = new List<Action<TransactionRequestBuilder>>();
        await foreach (var node in client.Node.ReadByGuids(workspaceId, [.. entityIds.Distinct()], true, true, ct))
        {
            if (node.GraphGUID != graphId || !node.Labels.Contains(KnowledgeLabels.Entity))
            {
                continue;
            }
            var mentions = 0;
            await foreach (var _ in client.Edge.ReadEdgesToNode(workspaceId, graphId, node.GUID, [KnowledgeLabels.Mentions], null, null, EnumerationOrderEnum.CreatedAscending, 0, false, false, ct))
            {
                mentions++;
            }
            var id = node.GUID;
            if (mentions == 0)
            {
                ops.Add(tx => tx.DeleteNode(id));
                continue;
            }
            var data = ToJson(node.Data).Deserialize<EntityNodeData>(OtomoJson.Options);
            if (data is not null && data.MentionCount != mentions)
            {
                node.Data = JsonSerializer.SerializeToElement(data with { MentionCount = mentions }, OtomoJson.Options);
                ops.Add(tx => tx.UpdateNode(node, id));
            }
        }
        await ExecuteAsync(client, workspaceId, graphId, ops, ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (_client is not null)
        {
            await _client.DisposeAsync();
            _client = null;
        }
        _open.Dispose();
    }

    private async Task<LiteGraphClient> ClientAsync(CancellationToken ct)
    {
        if (_client is { } client)
        {
            return client;
        }
        await _open.WaitAsync(ct);
        try
        {
            if (_client is not null)
            {
                return _client;
            }
            GraphRepositoryBase repository;
            if (connection.Backend == KnowledgeBackend.Postgres)
            {
                var connectionString = connection.PostgresConnectionString
                    ?? throw new InvalidOperationException("The PostgreSQL knowledge backend needs a connection string.");
                await EnsurePostgresDatabaseAsync(connectionString, ct);
                repository = new PostgresqlGraphRepository(new DatabaseSettings { Type = DatabaseTypeEnum.Postgresql, ConnectionString = connectionString });
            }
            else
            {
                var file = connection.SqliteFile ?? throw new InvalidOperationException("The SQLite knowledge backend needs a file.");
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
                if (connection.IndexDirectory is { } indexes)
                {
                    Directory.CreateDirectory(indexes);
                }
                if (!File.Exists(file))
                {
                    await CreateSqliteFileAsync(file, ct);
                }
                repository = new SqliteGraphRepository(file, false);
            }
            var opened = NewClient(repository);
            await opened.InitializeRepositoryAsync(ct);
            _client = opened;
            log.LogInformation("Knowledge graph store opened ({Backend})", connection.Backend);
            return opened;
        }
        finally
        {
            _open.Release();
        }
    }

    /// <summary>
    /// Its backups folder (which the client creates) is in the data folder: by default LiteGraph creates ./backups/ in the
    /// working directory, which is read-only for the server image (/app) and the systemd unit (/opt/otomo).
    /// </summary>
    private LiteGraphClient NewClient(GraphRepositoryBase repository) =>
        new(repository, new LoggingSettings { Enable = false }, new CachingSettings { Enable = false },
            new StorageSettings { BackupsDirectory = connection.LiteGraphBackupsDirectory }, true)
        {
            MaxRelevanceCandidates = MaxRelevanceCandidates,
        };

    /// <summary>
    /// Creates the empty database. LiteGraph commits each of its about 190 schema statements on its own, and each commit
    /// waits for the disk: 20 seconds and more on a slow or busy one, with the first document waiting. So the schema is
    /// built in memory and saved as one file, which gets its name when it is complete.
    /// </summary>
    private async Task CreateSqliteFileAsync(string file, CancellationToken ct)
    {
        var building = file + ".new";
        await InMemory.WaitAsync(ct);
        try
        {
            File.Delete(building); // left by a crash
            using (var client = NewClient(new SqliteGraphRepository(building, true)))
            {
                await client.InitializeRepositoryAsync(ct);
                await client.FlushAsync(ct);
            }
            File.Move(building, file);
        }
        finally
        {
            InMemory.Release();
        }
    }

    /// <summary>Creates the knowledge database on the server if it does not exist yet (D7: same server, own database).</summary>
    private static async Task EnsurePostgresDatabaseAsync(string connectionString, CancellationToken ct)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        var database = builder.Database ?? throw new InvalidOperationException("The knowledge connection string names no database.");
        builder.Database = "postgres";
        await using var connection = new NpgsqlConnection(builder.ConnectionString);
        await connection.OpenAsync(ct);
        await using (var exists = new NpgsqlCommand("SELECT 1 FROM pg_database WHERE datname = @name", connection))
        {
            exists.Parameters.AddWithValue("name", database);
            if (await exists.ExecuteScalarAsync(ct) is not null)
            {
                return;
            }
        }
        var quoted = "\"" + database.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        try
        {
            await using var create = new NpgsqlCommand("CREATE DATABASE " + quoted, connection);
            await create.ExecuteNonQueryAsync(ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.DuplicateDatabase)
        {
            // Created concurrently.
        }
    }

    private string? IndexFile(Guid graphId) =>
        connection.Backend == KnowledgeBackend.Sqlite && connection.IndexDirectory is { } dir ? Path.Combine(dir, graphId.ToString("N") + ".hnsw") : null;

    /// <summary>
    /// Adds deletes of a document's tagged nodes (their edges and vectors go with them) and relation edges. LiteGraph has no
    /// delete-by-tag operation, so the tagged set is read first; only the document's own ingestion task writes it (D20).
    /// </summary>
    private static async Task AddDocumentDeletesAsync(LiteGraphClient client, List<Action<TransactionRequestBuilder>> ops, Guid workspaceId, Guid graphId, Guid documentId, CancellationToken ct)
    {
        var tags = DocumentTags(documentId);
        await AddDocumentEdgeDeletesAsync(client, ops, workspaceId, graphId, documentId, ct);
        await foreach (var node in client.Node.ReadMany(workspaceId, graphId, null, null, tags, null, EnumerationOrderEnum.CreatedAscending, 0, false, false, ct))
        {
            var id = node.GUID;
            ops.Add(tx => tx.DeleteNode(id));
        }
    }

    /// <summary>The document's <c>MENTIONS</c> and <c>RELATES</c> edges (tagged with it), so a rerun of a write replaces them.</summary>
    private static async Task AddDocumentEdgeDeletesAsync(LiteGraphClient client, List<Action<TransactionRequestBuilder>> ops, Guid workspaceId, Guid graphId, Guid documentId, CancellationToken ct)
    {
        var tags = DocumentTags(documentId);
        foreach (var label in new[] { KnowledgeLabels.Mentions, KnowledgeLabels.Relates })
        {
            await foreach (var edge in client.Edge.ReadMany(workspaceId, graphId, null, [label], tags, null, EnumerationOrderEnum.CreatedAscending, 0, false, false, ct))
            {
                var id = edge.GUID;
                ops.Add(tx => tx.DeleteEdge(id));
            }
        }
    }

    /// <summary>
    /// Runs the operations in one transaction, or, past LiteGraph's limit, in consecutive transactions in order (D20).
    /// Callers order deletes before inserts and nodes before their edges, so a rerun after a partial write starts clean.
    /// </summary>
    private async Task ExecuteAsync(LiteGraphClient client, Guid workspaceId, Guid graphId, List<Action<TransactionRequestBuilder>> ops, CancellationToken ct)
    {
        foreach (var batch in ops.Chunk(TransactionLimit))
        {
            var tx = client.Transaction.CreateRequestBuilder().WithMaxOperations(MaxTransactionOperations).WithTimeoutSeconds(TransactionTimeoutSeconds);
            foreach (var op in batch)
            {
                op(tx);
            }
            var result = await client.Transaction.Execute(workspaceId, graphId, tx.Build(), ct);
            if (!result.Success)
            {
                throw new OtomoException("knowledge_store_error", $"The knowledge graph rejected the change: {result.Error}", 500);
            }
        }
    }

    /// <summary>LiteGraph throws for an unknown tenant; a workspace without a tenant has no graphs.</summary>
    private static async Task<bool> GraphExistsAsync(LiteGraphClient client, Guid workspaceId, Guid graphId, CancellationToken ct) =>
        await client.Tenant.ExistsByGuid(workspaceId, ct) && await client.Graph.ExistsByGuid(workspaceId, graphId, ct);

    private static async Task<IReadOnlyList<ScoredNode>> ReadByTextAsync(LiteGraphClient client, Guid workspaceId, Guid graphId, string label, string query, int topK, CancellationToken ct)
    {
        var hits = new List<ScoredNode>();
        await foreach (var node in client.Node.ReadMany(workspaceId, graphId, null, [label], null, null, query, EnumerationOrderEnum.Relevance, 0, true, false, ct))
        {
            hits.Add(new ScoredNode(node.GUID, label, node.TextScore ?? 0, ToJson(node.Data)));
            if (hits.Count >= topK)
            {
                break;
            }
        }
        return hits;
    }

    private static int MentionCount(GraphNode node) =>
        node.Data.ValueKind == JsonValueKind.Object && node.Data.TryGetProperty("mentionCount", out var count) && count.TryGetInt32(out var value) ? value : 0;

    private static NameValueCollection DocumentTags(Guid documentId) => new() { [KnowledgeLabels.DocumentIdTag] = documentId.ToString() };

    /// <summary>
    /// Bulk-inserts node vectors after the transaction that created the nodes: LiteGraph updates the HNSW index about ten
    /// times faster this way than for vectors inside a transaction (D20). A rerun deletes the nodes, and their vectors, first.
    /// </summary>
    private static async Task AddVectorsAsync(LiteGraphClient client, Guid workspaceId, Guid graphId, string label, IEnumerable<(Guid NodeId, float[]? Vector)> vectors, CancellationToken ct)
    {
        var metadata = vectors.Where(v => v.Vector is { Length: > 0 }).Select(v => new VectorMetadata
        {
            TenantGUID = workspaceId,
            GraphGUID = graphId,
            NodeGUID = v.NodeId,
            Model = label,
            Dimensionality = v.Vector!.Length,
            Content = "",
            Vectors = [.. v.Vector],
        });
        foreach (var batch in metadata.Chunk(VectorBatchSize))
        {
            await client.Vector.CreateMany(workspaceId, [.. batch], ct);
        }
    }

    private static string Cut(string name) => name.Length <= 200 ? name : name[..200];

    private static Node NewNode(Guid workspaceId, Guid graphId, Guid id, string label, string name, object data, NameValueCollection? tags) => new()
    {
        TenantGUID = workspaceId,
        GraphGUID = graphId,
        GUID = id,
        Name = Cut(name),
        Labels = [label],
        Data = JsonSerializer.SerializeToElement(data, data.GetType(), OtomoJson.Options),
        Tags = tags ?? new NameValueCollection(),
    };

    private static Edge NewEdge(Guid workspaceId, Guid graphId, Guid from, Guid to, string type, object? data, NameValueCollection? tags) => new()
    {
        TenantGUID = workspaceId,
        GraphGUID = graphId,
        GUID = Guid.CreateVersion7(),
        From = from,
        To = to,
        Name = type,
        Labels = [type],
        Data = data is null ? null : JsonSerializer.SerializeToElement(data, data.GetType(), OtomoJson.Options),
        Tags = tags ?? new NameValueCollection(),
    };

    private static GraphNode ToGraphNode(Node node) =>
        new(node.GUID, node.Labels?.FirstOrDefault() ?? "", node.Name ?? "", ToJson(node.Data));

    private static GraphEdge ToGraphEdge(Edge edge) =>
        new(edge.GUID, edge.From, edge.To, edge.Labels?.FirstOrDefault() ?? edge.Name ?? "", ToJson(edge.Data));

    private static JsonElement ToJson(object? data) => data switch
    {
        JsonElement element => element.Clone(),
        null => JsonElement.Parse("{}"),
        string text => JsonElement.Parse(text),
        _ => JsonSerializer.SerializeToElement(data, data.GetType(), OtomoJson.Options),
    };

    private sealed record RelationData(string Type, string Description, double Weight);
}
