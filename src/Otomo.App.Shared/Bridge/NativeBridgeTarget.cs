using Otomo.App.Shared.EmbeddedServer;
using Otomo.App.Shared.Files;
using Otomo.App.Shared.Lifecycle;
using Otomo.App.Shared.Platform;
using Otomo.App.Shared.Profiles;
using Otomo.App.Shared.Updates;
using Otomo.App.Shared.WebHost;
using static Otomo.App.Shared.Bridge.NativeBridgeArguments;

namespace Otomo.App.Shared.Bridge;

/// <summary>
/// The .NET side of the SPA's <c>NativeBridge</c> (spec 19 §5.6, spec 21 §5.3): one method per bridge method that
/// <c>maui-bridge.ts</c> forwards (<c>pushState</c>, <c>subscribePush</c>, <c>unsubscribePush</c> and <c>onDeepLink</c>
/// stay in JavaScript). Each method checks its untrusted arguments (D16) and hands checked values to a platform
/// service (<c>Platform/</c>) or the profile store; failures the page should see are <see cref="NativeBridgeException"/>s.
/// </summary>
/// <remarks>
/// NA-04 builds the contract; what the platform services do is NA-07's (profiles, QR scanner) and NA-08's
/// (notifications, badge, file picker, share, external launcher; spec 21 §9.1, D42).
/// </remarks>
public sealed class NativeBridgeTarget(
    ActiveConnection connection,
    IExternalLauncher launcher,
    IServerProfiles profiles,
    ILocalNotifications notifications,
    IAppBadge badge,
    INativeFilePicker filePicker,
    ServerFileUploader uploader,
    IShareSheet shareSheet,
    IQrCodeScanner qrCodeScanner,
    ServerFileDownloader downloader,
    AppLock appLock,
    IDesktopSettings desktopSettings,
    IAppUpdates? appUpdates = null,
    IThemeColor? themeColor = null)
{
    private readonly IAppUpdates _appUpdates = appUpdates ?? new NoAppUpdates();
    private readonly IThemeColor _themeColor = themeColor ?? new NoThemeColor();

    private static readonly System.Buffers.SearchValues<char> LowerHex = System.Buffers.SearchValues.Create("0123456789abcdef");

    public const int MaxNotificationTitleLength = 200;
    public const int MaxNotificationBodyLength = 2000;
    public const int MaxProfileNameLength = 100;
    public const int MaxShareTitleLength = 200;
    public const int MaxShareTextLength = 10_000;
    public const int MaxAcceptEntries = 50;
    public const int MaxScannedTextLength = ScannedText.MaxLength;

    /// <summary>The active connection, or <see cref="NativeConnection.None"/> until a profile is active (NA-05, NA-07).</summary>
    public Task<NativeConnection> GetConnectionAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(connection.Current ?? NativeConnection.None);
    }

    /// <summary>Opens an <c>http</c>, <c>https</c> or <c>mailto</c> URL outside the app; other URLs are refused.</summary>
    public Task OpenExternalAsync(OpenExternalArgs args, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (!Uri.TryCreate(args.Url, UriKind.Absolute, out var url) || !WebNavigationPolicy.CanOpenExternally(url))
        {
            throw new NativeBridgeException("invalid_argument", "openExternal takes an absolute http, https or mailto URL.");
        }
        return launcher.OpenAsync(url, ct);
    }

    /// <summary>The saved server profiles, without tokens.</summary>
    public Task<IReadOnlyList<NativeServerProfile>> ListProfilesAsync(CancellationToken ct) => profiles.ListAsync(ct);

    /// <summary>
    /// Pairs with a server (spec 21 §6.3): <c>url</c> an absolute http or https URL without user info, query or
    /// fragment; <c>code</c> the pairing code; <c>name</c> one line of 1–100 characters; <c>allowPrivateHttp</c> true
    /// once the user confirmed an unencrypted connection to a private address. Which <c>http</c> URLs are allowed
    /// (<see cref="PairingUrlRule"/>: loopback, a confirmed private address) is the store's rule (NA-07).
    /// </summary>
    public Task<NativeServerProfile> AddProfileByPairingAsync(AddProfileByPairingArgs args, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(args);
        var url = WebUrl(args.Url, "addProfileByPairing needs an absolute http or https url of at most 2048 characters, without user info.");
        if (url.Query.Length > 0 || url.Fragment.Length > 0)
        {
            throw Invalid("addProfileByPairing needs a server url without query or fragment.");
        }
        var code = PairingCode(args.Code);
        var name = Line(args.Name, MaxProfileNameLength, "addProfileByPairing needs a name of 1 to 100 characters on one line.").Trim();
        return profiles.AddByPairingAsync(url, code, name, args.AllowPrivateHttp ?? false, ct);
    }

    /// <summary>Makes a profile active; the store reloads the app.</summary>
    public Task SwitchProfileAsync(ProfileIdArgs args, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(args);
        return profiles.SwitchAsync(ProfileId(args.ProfileId, "switchProfile"), ct);
    }

    public Task RemoveProfileAsync(ProfileIdArgs args, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(args);
        return profiles.RemoveAsync(ProfileId(args.ProfileId, "removeProfile"), ct);
    }

    /// <summary>The scanned text, or null (no scanner on this platform, or the user cancelled). Longer text than a pairing link counts as nothing scanned.</summary>
    public async Task<string?> ScanQrCodeAsync(CancellationToken ct)
    {
        var text = await qrCodeScanner.ScanAsync(ct).ConfigureAwait(false);
        return ScannedText.IsUsable(text) ? text : null;
    }

    /// <summary>Shows a local notification: <c>title</c> one line of 1–200 characters, <c>body</c> up to 2,000, <c>route</c> a <see cref="SpaRoute"/>.</summary>
    public Task NotifyAsync(NotifyArgs args, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(args);
        var title = Line(args.Title, MaxNotificationTitleLength, "notify needs a title of 1 to 200 characters on one line.");
        var body = Text(args.Body ?? "", MaxNotificationBodyLength, "notify takes a body of at most 2000 characters.");
        if (args.Route is not null && !SpaRoute.IsValid(args.Route))
        {
            throw Invalid("notify takes a route that starts with a single '/', without backslashes, spaces or control characters.");
        }
        return notifications.ShowAsync(new LocalNotification(title, body, args.Route), ct);
    }

    /// <summary>Sets the app icon's badge: <c>count</c> an integer of 0 or more.</summary>
    public Task SetBadgeCountAsync(SetBadgeCountArgs args, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Count is not { } count || count < 0)
        {
            throw Invalid("setBadgeCount needs a count that is an integer of 0 or more.");
        }
        return badge.SetCountAsync(count, ct);
    }

    /// <summary>The color behind the system bars (spec 26 §6.7): <c>color</c> exactly <c>#rrggbb</c>, <c>dark</c> a boolean.</summary>
    public Task SetThemeColorAsync(SetThemeColorArgs args, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Color is not { Length: 7 } color || color[0] != '#' || color.AsSpan(1).ContainsAnyExcept(LowerHex) || args.Dark is not { } dark)
        {
            throw Invalid("setThemeColor takes a color '#rrggbb' (lowercase) and dark: true or false.");
        }
        var value = Convert.FromHexString(color.AsSpan(1));
        return _themeColor.SetAsync(new ThemeColor(value[0], value[1], value[2], dark), ct);
    }

    /// <summary>
    /// Lets the user pick files and uploads them to the active server (spec 21 §5.3); the server's file records come
    /// back. Needs an active connection, checked before the dialog opens. A dismissed dialog gives an empty list.
    /// </summary>
    public async Task<IReadOnlyList<NativeFileDto>> PickAndUploadFilesAsync(PickAndUploadFilesArgs args, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Multiple is not { } multiple)
        {
            throw Invalid("pickAndUploadFiles needs multiple (true or false).");
        }
        var accept = args.Accept ?? [];
        if (accept.Count > MaxAcceptEntries || !accept.All(IsAcceptEntry))
        {
            throw Invalid("pickAndUploadFiles takes up to 50 accept entries, each an extension such as '.pdf' or a MIME type such as 'image/*'.");
        }
        var current = connection.Current
            ?? throw new NativeBridgeException(NativeBridgeErrorCodes.NotConnected, "Files can be uploaded only while the app is connected to a server.");

        var picked = await filePicker.PickAsync(new FilePickRequest(multiple, [.. accept.OfType<string>()]), ct).ConfigureAwait(false);
        var files = new List<NativeFileDto>();
        foreach (var file in multiple ? picked : picked.Take(1))
        {
            files.Add(await uploader.UploadAsync(current, file, ct).ConfigureAwait(false));
        }
        return files;
    }

    /// <summary>
    /// Opens the share sheet: at least one of <c>title</c> (one line, up to 200 characters), <c>text</c> (up to 10,000),
    /// <c>url</c> (absolute http or https) and <c>fileId</c> (a GUID; needs an active connection, where the file is).
    /// A file is downloaded from the active server first and shared as a file, never as a link (D42).
    /// </summary>
    public async Task ShareAsync(ShareArgs args, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Title is null && args.Text is null && args.Url is null && args.FileId is null)
        {
            throw Invalid("share needs a title, text, url or fileId.");
        }
        var title = args.Title is null ? null : Line(args.Title, MaxShareTitleLength, "share takes a title of 1 to 200 characters on one line.");
        var text = args.Text is null ? null : Text(args.Text, MaxShareTextLength, "share takes a text of at most 10000 characters.");
        var url = args.Url is null ? null : WebUrl(args.Url, "share takes an absolute http or https url of at most 2048 characters, without user info.");
        DownloadedFile? file = null;
        if (args.FileId is not null)
        {
            if (!Guid.TryParseExact(args.FileId, "D", out var id) || id == Guid.Empty)
            {
                throw Invalid("share takes a fileId that is a GUID.");
            }
            var current = connection.Current
                ?? throw new NativeBridgeException(NativeBridgeErrorCodes.NotConnected, "A file can be shared only while the app is connected to its server.");
            file = await downloader.DownloadAsync(current, id, ct).ConfigureAwait(false);
        }
        await shareSheet.ShareAsync(new ShareContent(title, text, url, file), ct).ConfigureAwait(false);
    }

    /// <summary>The app lock setting (NA-09, D43): whether this device can use it, and whether it is on.</summary>
    public Task<AppLockSetting> GetAppLockAsync(CancellationToken ct) => appLock.GetSettingAsync(ct);

    /// <summary>
    /// Turns the app lock on or off once the user passed the device credential: <c>cancelled</c> when they did not,
    /// <c>unsupported</c> when the device cannot authenticate. Turning it to what it already is asks nothing.
    /// </summary>
    public async Task SetAppLockAsync(SetAppLockArgs args, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(args);
        var enabled = args.Enabled ?? throw Invalid("setAppLock needs enabled, a boolean.");
        switch (await appLock.SetEnabledAsync(enabled, ct).ConfigureAwait(false))
        {
            case AppLockChange.Cancelled:
                throw new NativeBridgeException(NativeBridgeErrorCodes.Cancelled, "The device credential was not confirmed.");
            case AppLockChange.Unavailable:
                throw new NativeBridgeException(NativeBridgeErrorCodes.Unsupported, "This device cannot lock the app: it has no PIN, passcode or biometrics, or the platform has no app lock.");
        }
    }

    /// <summary>The desktop settings, the sharing state and this computer's addresses (NA-11, D49); <c>available: false</c> on mobile.</summary>
    public Task<DesktopSettingsState> GetDesktopSettingsAsync(CancellationToken ct) => desktopSettings.GetAsync(ct);

    /// <summary>The app update's state (spec 24 §5.2); <c>unavailable</c> on mobile.</summary>
    public Task<AppUpdateState> GetAppUpdateAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(_appUpdates.State);
    }

    /// <summary>Starts a check and the download it leads to; <c>unsupported</c> where this copy cannot update itself.</summary>
    public Task<AppUpdateState> CheckForAppUpdateAsync(CancellationToken ct) => _appUpdates.CheckNowAsync(ct);

    /// <summary>"Check for and download updates automatically": <c>enabled</c> true or false.</summary>
    public Task<AppUpdateState> SetAppUpdateAutomaticAsync(SetAppUpdateAutomaticArgs args, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Enabled is not { } enabled)
        {
            throw Invalid("setAppUpdateAutomatic needs enabled (true or false).");
        }
        return _appUpdates.SetAutomaticAsync(enabled, ct);
    }

    /// <summary>Installs the ready update: the app quits and restarts (spec 24 §6.3); <c>unsupported</c> when none is ready.</summary>
    public Task ApplyAppUpdateAsync(CancellationToken ct) => _appUpdates.ApplyAsync(ct);

    /// <summary>
    /// Replaces the desktop settings (NA-11, D48, D49): <c>keepServerRunning</c> and <c>allowOtherDevices</c> booleans,
    /// <c>port</c> an integer from 1024 to 65535, <c>publicBaseUrl</c> null or an absolute http or https URL of at most
    /// 2,048 characters without user info, query or fragment. Which addresses other devices may use, and the owner's
    /// password, are the settings service's rules.
    /// </summary>
    public Task<DesktopSettingsState> SetDesktopSettingsAsync(SetDesktopSettingsArgs args, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.KeepServerRunning is not { } keep || args.AllowOtherDevices is not { } allow)
        {
            throw Invalid("setDesktopSettings needs keepServerRunning and allowOtherDevices (true or false).");
        }
        if (args.Port is not { } port || port is < DesktopSettings.MinPort or > DesktopSettings.MaxPort)
        {
            throw Invalid("setDesktopSettings needs a port from 1024 to 65535.");
        }
        string? publicBaseUrl = null;
        if (args.PublicBaseUrl is not null)
        {
            var url = WebUrl(args.PublicBaseUrl, "setDesktopSettings takes a publicBaseUrl that is an absolute http or https url of at most 2048 characters, without user info.");
            if (url.Query.Length > 0 || url.Fragment.Length > 0)
            {
                throw Invalid("setDesktopSettings takes a publicBaseUrl without query or fragment.");
            }
            publicBaseUrl = url.OriginalString;
        }
        return desktopSettings.SetAsync(new DesktopSettings(keep, allow, port, publicBaseUrl), ct);
    }
}
