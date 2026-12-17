namespace Otomo.Knowledge;

/// <summary>Where the knowledge graph lives (spec 11 §4.1, D7): a SQLite file or a PostgreSQL database with pgvector.</summary>
public enum KnowledgeBackend { Sqlite, Postgres }

/// <summary><c>Otomo:Knowledge:*</c> (spec 11 §8).</summary>
public sealed class KnowledgeOptions
{
    public const string Section = "Otomo:Knowledge";

    /// <summary>Null means the same backend as the main database.</summary>
    public KnowledgeBackend? Backend { get; set; }

    /// <summary>
    /// PostgreSQL only: the knowledge database's connection string. Null means database <c>otomo_knowledge</c> on the main
    /// database's server, created on first use.
    /// </summary>
    public string? ConnectionString { get; set; }

    /// <summary>Largest document (upload, URL or agent file) that is ingested.</summary>
    public int MaxDocumentMb { get; set; } = 200;

    /// <summary><c>auto</c> (OCR when the backend is available), <c>on</c> or <c>off</c>.</summary>
    public string Ocr { get; set; } = "auto";

    public int GraphExtractionParallelism { get; set; } = 4;

    /// <summary>Extraction of one document is cancelled after this long (spec 11 §8: 5 minutes).</summary>
    public int ExtractionTimeoutMinutes { get; set; } = 5;

    public long MaxDocumentBytes => (long)Math.Max(1, MaxDocumentMb) * 1024 * 1024;
}

/// <summary>The resolved connection of the knowledge graph store.</summary>
/// <param name="Backend">SQLite or PostgreSQL.</param>
/// <param name="SqliteFile">SQLite: the database file (<c>DataDir/knowledge.db</c>).</param>
/// <param name="IndexDirectory">SQLite: the folder of the per-graph HNSW index files (<c>DataDir/knowledge.hnsw</c>).</param>
/// <param name="PostgresConnectionString">PostgreSQL: the knowledge database.</param>
/// <param name="LiteGraphBackupsDirectory">
/// LiteGraph's backups folder, which its client creates when it opens (default <c>./backups/</c>, relative to the working
/// directory, which is read-only for a service): <c>DataDir/backups</c>, otomo's own. otomo never uses LiteGraph's
/// backups, so nothing is written there.
/// </param>
public sealed record KnowledgeGraphConnection(
    KnowledgeBackend Backend, string? SqliteFile, string? IndexDirectory, string? PostgresConnectionString, string LiteGraphBackupsDirectory)
{
    public static KnowledgeGraphConnection Sqlite(string dataDir) =>
        new(KnowledgeBackend.Sqlite, Path.Combine(dataDir, "knowledge.db"), Path.Combine(dataDir, "knowledge.hnsw"), null, BackupsDirectory(dataDir));

    public static KnowledgeGraphConnection Postgres(string connectionString, string dataDir) =>
        new(KnowledgeBackend.Postgres, null, null, connectionString, BackupsDirectory(dataDir));

    private static string BackupsDirectory(string dataDir) => Path.Combine(dataDir, "backups");
}
