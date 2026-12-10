namespace Otomo.Persistence;

public enum DatabaseProvider { Sqlite, Postgres }

/// <summary>Configuration section <c>Otomo:Database</c>.</summary>
public sealed class DatabaseOptions
{
    public const string Section = "Otomo:Database";

    public DatabaseProvider Provider { get; set; } = DatabaseProvider.Sqlite;

    /// <summary>Defaults to <c>Data Source={DataDir}/otomo.db</c> for SQLite. Required for PostgreSQL.</summary>
    public string? ConnectionString { get; set; }
}
