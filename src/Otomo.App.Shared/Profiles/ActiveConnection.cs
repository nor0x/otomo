using Otomo.App.Shared.Bridge;
using Otomo.App.Shared.WebHost;

namespace Otomo.App.Shared.Profiles;

/// <summary>
/// The active connection (glossary): the server the app talks to now, as <c>NativeBridge.getConnection()</c> returns
/// it. None until a server profile is active; the embedded server manager (NA-05) and the profile store (NA-07) set it.
/// Switching profiles reloads the SPA, so the web host reads it when it serves the page (D38) and on every navigation.
/// </summary>
public sealed class ActiveConnection
{
    private volatile NativeConnection? _current;

    /// <summary>The connection, or null without an active profile.</summary>
    public NativeConnection? Current => _current;

    /// <summary>The server's origin (<c>http(s)://host[:port]</c>), or null without an active profile.</summary>
    public string? ServerOrigin => _current is { } c && Uri.TryCreate(c.BaseUrl, UriKind.Absolute, out var url) ? WebOrigin.Of(url) : null;

    /// <summary>Makes <paramref name="connection"/> the active one; its base URL must be an absolute http or https URL.</summary>
    public void Set(NativeConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (!Uri.TryCreate(connection.BaseUrl, UriKind.Absolute, out var url) || WebOrigin.Of(url) is null)
        {
            throw new ArgumentException("The base URL must be an absolute http or https URL.", nameof(connection));
        }
        _current = connection;
    }

    public void Clear() => _current = null;

    /// <summary>Clears the connection only while it belongs to <paramref name="profileId"/> (the embedded server stopping must not end a remote one).</summary>
    public void ClearIfProfile(string profileId)
    {
        var current = _current;
        if (current?.ProfileId == profileId)
        {
            Interlocked.CompareExchange(ref _current, null, current);
        }
    }
}
