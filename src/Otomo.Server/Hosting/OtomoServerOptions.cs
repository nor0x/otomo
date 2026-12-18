namespace Otomo.Server.Hosting;

public enum OtomoHostMode { Server, Embedded }

/// <summary>Configuration section <c>Otomo</c> (spec 00 §6, spec 03 §8).</summary>
public sealed class OtomoServerOptions
{
    public const string Section = "Otomo";

    public string? DataDir { get; set; }
    public string Urls { get; set; } = "http://127.0.0.1:5280";
    public string? PublicBaseUrl { get; set; }
    public OtomoHostMode Mode { get; set; } = OtomoHostMode.Server;

    /// <summary>
    /// Folder with the built SPA to serve. Not configured (null): in server mode the <c>wwwroot</c> folder beside the
    /// executable if it has an <c>index.html</c> (the server archive, D53), otherwise no UI. Empty: no UI.
    /// </summary>
    public string? SpaRoot { get; set; }

    /// <summary>Embedded mode: exit when this process ends.</summary>
    public int? ParentPid { get; set; }

    public AuthOptions Auth { get; set; } = new();
    public CorsOptions Cors { get; set; } = new();
    public FilesOptions Files { get; set; } = new();
    public ApiOptions Api { get; set; } = new();
    public ProxyOptions Proxy { get; set; } = new();
    public SandboxFeatureOptions Sandbox { get; set; } = new();
    public UpdateOptions Updates { get; set; } = new();
    public HomeOptions Home { get; set; } = new();

    public sealed class AuthOptions
    {
        /// <summary>When set, <c>POST /api/setup</c> requires the header <c>X-Otomo-Setup-Token</c>.</summary>
        public string? SetupToken { get; set; }

        /// <summary>Embedded mode only.</summary>
        public string? EmbeddedToken { get; set; }

        /// <summary>Requests per minute and IP for login, token, setup and pairing.</summary>
        public int RateLimitPerMinute { get; set; } = 10;
    }

    public sealed class CorsOptions
    {
        public string[] AllowedOrigins { get; set; } = [];
    }

    public sealed class FilesOptions
    {
        public int MaxUploadMb { get; set; } = 100;
    }

    public sealed class ApiOptions
    {
        /// <summary>Serve the API reference outside Development.</summary>
        public bool ExposeDocs { get; set; }
    }

    public sealed class ProxyOptions
    {
        /// <summary>Honor <c>X-Forwarded-*</c> headers (behind a reverse proxy).</summary>
        public bool Trusted { get; set; }
    }

    public sealed class SandboxFeatureOptions
    {
        /// <summary><c>Docker</c> or <c>None</c> (spec 09).</summary>
        public string Provider { get; set; } = "Docker";
    }

    /// <summary>Home designs and packs (spec 26 §5.2).</summary>
    public sealed class HomeOptions
    {
        /// <summary>URLs of gallery indexes (spec 26 §6.9); empty: no gallery.</summary>
        public string[] GalleryIndexes { get; set; } = [];

        /// <summary>Whether packs may be imported from URLs, by the user or an agent.</summary>
        public bool AllowUrlImport { get; set; } = true;

        /// <summary>The largest pack, unpacked size counted (25 MB).</summary>
        public long MaxPackBytes { get; set; } = 25L * 1024 * 1024;
    }

    /// <summary>The server update notice (spec 25 §5.1, D69).</summary>
    public sealed class UpdateOptions
    {
        /// <summary>Whether the server looks for newer releases; <c>false</c>: it never contacts GitHub for this.</summary>
        public bool Check { get; set; } = true;

        /// <summary>The repository whose releases count; null: the build's <c>OtomoUpdateRepository</c>.</summary>
        public string? Repository { get; set; }

        /// <summary>Replaces GitHub's releases API with a URL that answers the same way (tests, mirrors).</summary>
        public string? ReleasesUrl { get; set; }
    }

    /// <summary>The folder name of the SPA in a server archive (D53).</summary>
    public const string BundledSpaFolder = "wwwroot";

    /// <summary>
    /// D53: the SPA root to use when <see cref="SpaRoot"/> is not configured — <c>wwwroot</c> in
    /// <paramref name="baseDirectory"/> (the executable's folder) if it has an <c>index.html</c>, in server mode only.
    /// </summary>
    public static string? DefaultSpaRoot(OtomoHostMode mode, string baseDirectory)
    {
        ArgumentNullException.ThrowIfNull(baseDirectory);
        if (mode != OtomoHostMode.Server)
        {
            return null;
        }
        var folder = Path.Combine(baseDirectory, BundledSpaFolder);
        return File.Exists(Path.Combine(folder, "index.html")) ? Path.GetFullPath(folder) : null;
    }

    /// <summary>The data folder: configured, else the platform app-data folder in embedded mode, else <c>./data</c>.</summary>
    public string ResolveDataDir()
    {
        if (!string.IsNullOrWhiteSpace(DataDir))
        {
            return Path.GetFullPath(DataDir);
        }
        if (Mode == OtomoHostMode.Embedded)
        {
            var appData = Environment.GetFolderPath(OperatingSystem.IsMacOS()
                ? Environment.SpecialFolder.ApplicationData
                : Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(appData, "otomo");
        }
        return Path.GetFullPath("data");
    }
}

/// <summary>Options a hosting app (the desktop app, spec 21) passes to <see cref="OtomoServer.CreateBuilder"/>.</summary>
public sealed class OtomoHostOptions
{
    public string? DataDir { get; set; }
    public string? Urls { get; set; }
    public OtomoHostMode Mode { get; set; } = OtomoHostMode.Server;
    public string? EmbeddedToken { get; set; }
    public string? SpaRoot { get; set; }
}
