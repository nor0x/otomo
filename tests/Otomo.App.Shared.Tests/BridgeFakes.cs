using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Otomo.App.Shared.Bridge;
using Otomo.App.Shared.Files;
using Otomo.App.Shared.Lifecycle;
using Otomo.App.Shared.Platform;
using Otomo.App.Shared.Profiles;

namespace Otomo.App.Shared.Tests;

/// <summary>A dispatcher over a <see cref="NativeBridgeTarget"/> whose platform services record their calls.</summary>
internal sealed class BridgeFakes : IDisposable
{
    public BridgeFakes()
    {
        Uploader = new ServerFileUploader(new HttpClient(Server), Platform, NullLogger<ServerFileUploader>.Instance);
        Downloader = new ServerFileDownloader(new HttpClient(Server), Platform, NullLogger<ServerFileDownloader>.Instance);
        AppLock = new AppLock(Authenticator, Preferences, Time, NullLogger<AppLock>.Instance);
        AppLock.InitializeAsync(CancellationToken.None).GetAwaiter().GetResult();
        Target = new NativeBridgeTarget(Connection, Launcher, Profiles, Notifications, Badge, Picker, Uploader, Share, Scanner, Downloader, AppLock, DesktopSettings, themeColor: ThemeColor);
        Dispatcher = new NativeBridgeDispatcher(Target, NullLogger<NativeBridgeDispatcher>.Instance, AppLock);
    }

    public FakeDesktopSettings DesktopSettings { get; } = new();
    public FakeAuthenticator Authenticator { get; } = new();
    public FakePreferences Preferences { get; } = new();
    public SplitTime Time { get; } = new();
    public AppLock AppLock { get; }

    public ActiveConnection Connection { get; } = new();
    public FakeLauncher Launcher { get; } = new();
    public FakeProfiles Profiles { get; } = new();
    public FakeNotifications Notifications { get; } = new();
    public FakeBadge Badge { get; } = new();
    public FakeThemeColor ThemeColor { get; } = new();
    public FakePicker Picker { get; } = new();
    public FakeServer Server { get; } = new();
    public FakeShare Share { get; } = new();
    public FakeScanner Scanner { get; } = new();
    public TestPlatform Platform { get; } = new();
    public ServerFileUploader Uploader { get; }
    public ServerFileDownloader Downloader { get; }
    public NativeBridgeTarget Target { get; }
    public NativeBridgeDispatcher Dispatcher { get; }

    /// <summary>Dispatches <paramref name="request"/> with the bridge key added, as the injected script sends it.</summary>
    public Task<string> Call(string request, CancellationToken ct) =>
        Dispatcher.DispatchAsync(request.StartsWith("{\"", StringComparison.Ordinal) ? $"{{\"key\":\"{Dispatcher.Key}\",{request[1..]}" : request, ct);

    public void Dispose()
    {
        Downloader.Dispose();
        Server.Dispose();
    }

    public sealed class TestPlatform : INativePlatform
    {
        public string Name => NativePlatformNames.Linux;
    }

    public sealed class FakeLauncher : IExternalLauncher
    {
        public List<Uri> Opened { get; } = [];
        public Exception? Failure { get; set; }

        public Task OpenAsync(Uri url, CancellationToken ct)
        {
            if (Failure is not null)
            {
                throw Failure;
            }
            Opened.Add(url);
            return Task.CompletedTask;
        }
    }

    public sealed class FakeProfiles : IServerProfiles
    {
        public List<NativeServerProfile> Saved { get; } = [];
        public List<(Uri Url, string Code, string Name, bool AllowPrivateHttp)> Paired { get; } = [];
        public List<string> Switched { get; } = [];
        public List<string> Removed { get; } = [];

        public Task<IReadOnlyList<NativeServerProfile>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<NativeServerProfile>>(Saved);

        public Task<NativeServerProfile> AddByPairingAsync(Uri baseUrl, string code, string name, bool allowPrivateHttp, CancellationToken ct)
        {
            Paired.Add((baseUrl, code, name, allowPrivateHttp));
            return Task.FromResult(new NativeServerProfile("p1", name, baseUrl.ToString(), false));
        }

        public Task SwitchAsync(string profileId, CancellationToken ct)
        {
            Switched.Add(profileId);
            return Task.CompletedTask;
        }

        public Task RemoveAsync(string profileId, CancellationToken ct)
        {
            Removed.Add(profileId);
            return Task.CompletedTask;
        }
    }

    public sealed class FakeNotifications : ILocalNotifications
    {
        public List<LocalNotification> Shown { get; } = [];

        public Task ShowAsync(LocalNotification notification, CancellationToken ct)
        {
            Shown.Add(notification);
            return Task.CompletedTask;
        }
    }

    public sealed class FakeThemeColor : IThemeColor
    {
        public List<ThemeColor> Colors { get; } = [];

        public Task SetAsync(ThemeColor color, CancellationToken ct)
        {
            Colors.Add(color);
            return Task.CompletedTask;
        }
    }

    public sealed class FakeBadge : IAppBadge
    {
        public List<int> Counts { get; } = [];

        public Task SetCountAsync(int count, CancellationToken ct)
        {
            Counts.Add(count);
            return Task.CompletedTask;
        }
    }

    public sealed class FakePicker : INativeFilePicker
    {
        public List<FilePickRequest> Requests { get; } = [];
        public List<PickedFile> Files { get; } = [];

        public Task<IReadOnlyList<PickedFile>> PickAsync(FilePickRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult<IReadOnlyList<PickedFile>>([.. Files]);
        }

        public void Add(string name, string content, string? contentType = null) =>
            Files.Add(new PickedFile(name, contentType, _ => Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(content)))));
    }

    public sealed class FakeShare : IShareSheet
    {
        public List<ShareContent> Shared { get; } = [];

        public Task ShareAsync(ShareContent content, CancellationToken ct)
        {
            Shared.Add(content);
            return Task.CompletedTask;
        }
    }

    public sealed class FakeScanner : IQrCodeScanner
    {
        public string? Text { get; set; }

        public Task<string?> ScanAsync(CancellationToken ct) => Task.FromResult(Text);
    }

    /// <summary>
    /// Answers uploads like <c>POST /api/files</c> and downloads like <c>GET /api/files/{id}</c> (a file named
    /// <see cref="DownloadName"/>), and records what it got.
    /// </summary>
    public sealed class FakeServer : HttpMessageHandler
    {
        public const string DownloadName = "report.pdf";
        public const string DownloadContent = "%PDF-1.7 report";

        public List<Upload> Uploads { get; } = [];
        public List<Download> Downloads { get; } = [];
        public Func<HttpRequestMessage, HttpResponseMessage>? Respond { get; set; }

        public sealed record Upload(Uri Url, string? Authorization, string? Client, string FileName, string? ContentType, string Content, string Origin);

        public sealed record Download(Uri Url, string? Authorization, string? Client);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Respond is not null)
            {
                return Respond(request);
            }
            if (request.Method == HttpMethod.Get)
            {
                Downloads.Add(new Download(request.RequestUri!, request.Headers.Authorization?.ToString(),
                    request.Headers.TryGetValues("X-Otomo-Client", out var c) ? c.Single() : null));
                var content = new StringContent(DownloadContent, Encoding.UTF8, "application/pdf");
                content.Headers.ContentDisposition = new System.Net.Http.Headers.ContentDispositionHeaderValue("attachment") { FileName = DownloadName };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }
            var form = (MultipartFormDataContent)request.Content!;
            var parts = form.ToList();
            var file = parts.Single(p => p.Headers.ContentDisposition?.Name?.Trim('"') == "file");
            var origin = parts.Single(p => p.Headers.ContentDisposition?.Name?.Trim('"') == "origin");
            var name = file.Headers.ContentDisposition!.FileNameStar ?? file.Headers.ContentDisposition.FileName!.Trim('"');
            var upload = new Upload(request.RequestUri!, request.Headers.Authorization?.ToString(),
                request.Headers.TryGetValues("X-Otomo-Client", out var client) ? client.Single() : null,
                name, file.Headers.ContentType?.MediaType,
                await file.ReadAsStringAsync(cancellationToken), await origin.ReadAsStringAsync(cancellationToken));
            Uploads.Add(upload);
            var json = $$"""{"id":"{{Guid.CreateVersion7()}}","fileName":{{System.Text.Json.JsonSerializer.Serialize(name)}},"mimeType":"{{upload.ContentType}}","sizeBytes":{{upload.Content.Length}},"origin":"ChatUpload","createdAt":"2026-12-15T10:00:00+00:00"}""";
            return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }
}

/// <summary>Records <c>setDesktopSettings</c> calls; answers like a desktop with the settings last set.</summary>
internal sealed class FakeDesktopSettings : EmbeddedServer.IDesktopSettings
{
    public List<EmbeddedServer.DesktopSettings> Set { get; } = [];
    public EmbeddedServer.DesktopSettings Current { get; set; } = EmbeddedServer.DesktopSettings.Default;

    public Task<EmbeddedServer.DesktopSettingsState> GetAsync(CancellationToken ct) => Task.FromResult(State());

    public Task<EmbeddedServer.DesktopSettingsState> SetAsync(EmbeddedServer.DesktopSettings settings, CancellationToken ct)
    {
        Set.Add(settings);
        Current = settings;
        return Task.FromResult(State());
    }

    private EmbeddedServer.DesktopSettingsState State() => new(
        true, Current.KeepServerRunning, Current.AllowOtherDevices, Current.Port, Current.PublicBaseUrl,
        Current.AllowOtherDevices ? "on" : "off", [new("lan", "192.168.1.10", "wlan0")]);
}
