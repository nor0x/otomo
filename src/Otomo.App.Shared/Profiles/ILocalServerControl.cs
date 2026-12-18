namespace Otomo.App.Shared.Profiles;

/// <summary>
/// What the profile store needs of the desktop's embedded server (the profile <c>local</c>):
/// <see cref="EmbeddedServer.EmbeddedServerManager"/> implements it. Mobile heads have none (D2).
/// </summary>
public interface ILocalServerControl
{
    /// <summary>The embedded server's URL while it runs, else null.</summary>
    Uri? BaseUrl { get; }

    /// <summary>
    /// Another profile becomes active (spec 21 §9.1, D41): the server stops, or one the user keeps running is left
    /// running without supervision for the next start; a server recorded from an earlier app run is left alone.
    /// </summary>
    Task ReleaseAsync(CancellationToken ct);
}
