namespace Otomo.App.Shared.EmbeddedServer;

/// <summary>The few HTTP calls the embedded server manager makes to its server (spec 21 §5.4, spec 03 §5.1).</summary>
public interface IEmbeddedServerClient
{
    /// <summary>True when <c>GET /health/ready</c> answers with a success status; false when it fails or cannot be reached.</summary>
    Task<bool> IsReadyAsync(Uri baseUrl, CancellationToken ct);

    /// <summary>True when the server accepts <paramref name="token"/> as the owner (<c>GET /api/me</c> answers 200).</summary>
    Task<bool> AcceptsTokenAsync(Uri baseUrl, string token, CancellationToken ct);

    /// <summary>
    /// Whether the owner has a password (<c>GET /api/me</c>'s <c>hasPassword</c> with the embedded token); null when the
    /// server refused, could not be reached or answered something else.
    /// </summary>
    Task<bool?> OwnerHasPasswordAsync(Uri baseUrl, string token, CancellationToken ct);

    /// <summary>
    /// <c>POST /api/internal/shutdown</c> with the embedded token; true when the server accepted it, false when it
    /// refused it or could not be reached.
    /// </summary>
    Task<bool> RequestShutdownAsync(Uri baseUrl, string token, CancellationToken ct);
}
