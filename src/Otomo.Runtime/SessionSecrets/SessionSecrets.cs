using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Otomo.Runtime.SessionSecrets;

// Session secrets (spec 30, D87): values a user gave an agent for one conversation. They live only in this process's
// memory, are zeroed when they end, and never appear in the database, the harness, entries, events, logs or context.

/// <summary>Configuration section <c>Otomo:SessionSecrets</c> (spec 30 §4).</summary>
public sealed class SessionSecretOptions
{
    public const string Section = "Otomo:SessionSecrets";

    /// <summary>The lifetime when neither the agent nor the user chooses one.</summary>
    public int DefaultTtlMinutes { get; set; } = 480;
    public int MaxTtlMinutes { get; set; } = 1440;

    /// <summary>UTF-8 bytes of one value.</summary>
    public int MaxValueBytes { get; set; } = 16_384;

    /// <summary>Session secrets of one thread, across its agents.</summary>
    public int MaxPerThread { get; set; } = 20;

    /// <summary>Shorter values are used but can't be redacted reliably (spec 30 §6.6).</summary>
    public int MinRedactableLength { get; set; } = 8;

    /// <summary>How long an agent secret variable's value stays registered for redaction after its last use (spec 32 §6.5).</summary>
    public int AgentSecretRedactionHours { get; set; } = 24;
}

/// <summary>What the agent, the API and the UI may know about a session secret: everything but the value.</summary>
public sealed record SessionSecretInfo(
    string Name,
    Guid ThreadId,
    Guid AgentId,
    Guid ProvidedByUserId,
    DateTimeOffset ProvidedAt,
    DateTimeOffset ExpiresAt,
    string[] AllowedHosts);

/// <summary>
/// A session secret's value in a pinned buffer that is zeroed when the secret ends. <see cref="ToString"/> gives
/// <c>[secret:NAME]</c>, and JSON serialization throws, so the value can't be logged or stored by accident.
/// </summary>
[JsonConverter(typeof(SessionSecretValueJsonConverter))]
public sealed class SessionSecretValue
{
    private readonly byte[] _bytes;

    internal SessionSecretValue(string name, ReadOnlySpan<byte> value)
    {
        Name = name;
        _bytes = GC.AllocateUninitializedArray<byte>(value.Length, pinned: true);
        value.CopyTo(_bytes);
    }

    public string Name { get; }

    /// <summary>True once the secret ended; the buffer is all zeros then.</summary>
    public bool IsCleared { get; private set; }

    /// <summary>The value as UTF-8 bytes, for the places of use only (spec 30 §6.3–§6.5).</summary>
    public ReadOnlySpan<byte> Bytes => _bytes;

    /// <summary>The value as text, for the places of use only (spec 30 §6.3–§6.5). Fails once the secret ended.</summary>
    public string Reveal()
    {
        ObjectDisposedException.ThrowIf(IsCleared, this);
        return Encoding.UTF8.GetString(_bytes);
    }

    internal void Clear()
    {
        CryptographicOperations.ZeroMemory(_bytes);
        IsCleared = true;
    }

    public override string ToString() => SessionSecretText.Marker(Name);
}

/// <summary>Refuses to write a <see cref="SessionSecretValue"/> as JSON, and never reads one.</summary>
public sealed class SessionSecretValueJsonConverter : JsonConverter<SessionSecretValue>
{
    public override SessionSecretValue Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        throw new JsonException("Session secret values can't be read from JSON.");

    public override void Write(Utf8JsonWriter writer, SessionSecretValue value, JsonSerializerOptions options) =>
        throw new InvalidOperationException("Session secret values must never be serialized.");
}

public static class SessionSecretText
{
    /// <summary>What replaces a value in text (spec 30 §6.6).</summary>
    public static string Marker(string name) => $"[secret:{name}]";
}

/// <summary>
/// The session secrets of this server process (spec 30 §5), keyed by (thread, agent, name). A singleton; empty after a
/// restart.
/// </summary>
public interface ISessionSecretStore
{
    /// <summary>
    /// Stores a value; replaces the secret with the same key. Throws <c>409 too_many_secrets</c> when the thread already
    /// has <see cref="SessionSecretOptions.MaxPerThread"/> other secrets, and <c>400 invalid_secret_value</c> for an empty
    /// or too long value.
    /// </summary>
    void Set(SessionSecretInfo info, ReadOnlySpan<byte> value);

    /// <summary>The value of an unexpired secret.</summary>
    bool TryGet(Guid threadId, Guid agentId, string name, out SessionSecretValue value);

    /// <summary>The unexpired secrets of a thread, of one agent or all, ordered by agent and name.</summary>
    IReadOnlyList<SessionSecretInfo> List(Guid threadId, Guid? agentId = null);

    /// <summary>Forgets a secret; false when there was none.</summary>
    bool Remove(Guid threadId, Guid agentId, string name);

    /// <summary>Forgets every secret of a thread (deleted or archived).</summary>
    void RemoveThread(Guid threadId);

    /// <summary>Name → value of the agent's unexpired secrets in the thread, for the environment of one command.</summary>
    IReadOnlyDictionary<string, string> EnvFor(Guid threadId, Guid agentId);

    /// <summary>
    /// Raised after a secret was provided, forgotten or expired (<see cref="SessionSecretEvents"/>), outside the store's lock;
    /// e.g. to delete the files of external CLI agents (spec 30 §6.4). Handlers must not throw or block.
    /// </summary>
    event EventHandler<SessionSecretChange>? Changed;
}

/// <summary>A change of the store: <see cref="Type"/> is one of <see cref="SessionSecretEvents"/>.</summary>
public sealed record SessionSecretChange(string Type, SessionSecretInfo Info);

/// <summary>Realtime events about session secrets, on the thread's topic. Their data is a <see cref="SessionSecretInfo"/>.</summary>
public static class SessionSecretEvents
{
    public const string Provided = "sessionSecret.provided";
    public const string Forgotten = "sessionSecret.forgotten";
    public const string Expired = "sessionSecret.expired";
}
