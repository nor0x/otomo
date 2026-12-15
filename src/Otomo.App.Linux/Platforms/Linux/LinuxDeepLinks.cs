using System.Reflection;
using Otomo.App.Shared.WebHost;

namespace Otomo.App.Linux;

/// <summary>
/// <c>otomo://</c> links on Linux (spec 21 §6.5, D37, D42). The GTK4 backend creates its <c>Gtk.Application</c> without
/// <c>HandlesOpen</c>, so the app takes a link from its arguments itself:
/// <list type="bullet">
/// <item><see cref="TakeLink"/> removes it from the arguments GTK sees (GTK refuses arguments it cannot open).</item>
/// <item>When another instance owns the app ID's bus name, <see cref="ForwardToRunningInstance"/> activates
/// <c>app.deep-link</c> on it through a <c>Gio.Application</c> with <c>IsLauncher</c>, and this process ends. A link the
/// app refuses is not sent: the process ends with exit code 2.</item>
/// <item>Otherwise the app starts and <see cref="AddActions"/> hands the link to <see cref="DeepLinkRouter"/>, which
/// delivers it once the page has loaded.</item>
/// </list>
/// Clicked notifications activate the same action. Any program of the user can activate it, so the router's checks
/// (<see cref="DeepLink.Parse"/>) are the gate; the action only brings the window forward besides.
/// </summary>
internal static class LinuxDeepLinks
{
    /// <summary><c>app.deep-link</c>: a string parameter, the <c>otomo://</c> link.</summary>
    public const string DeepLinkAction = "deep-link";

    /// <summary><c>app.show</c>: brings the window forward (a clicked notification without a route).</summary>
    public const string ShowAction = "show";

    /// <summary>The application ID the backend uses (its assembly metadata <c>MauiApplicationId</c>, NA-02).</summary>
    public static string ApplicationId =>
        Assembly.GetEntryAssembly()?.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "MauiApplicationId")?.Value is { Length: > 0 } id ? id : "io.otomo.app";

    /// <summary>
    /// Takes the <c>otomo:</c> arguments out of <paramref name="args"/> (arguments of other kinds stay). Returns the last
    /// one that is a link the app accepts, or null; <paramref name="hadLink"/> says whether there was any.
    /// </summary>
    public static string? TakeLink(ref string[] args, out bool hadLink)
    {
        string? link = null;
        List<string> rest = [];
        foreach (var arg in args)
        {
            if (arg.StartsWith(DeepLink.Scheme + ":", StringComparison.OrdinalIgnoreCase))
            {
                link = DeepLink.Parse(arg) is null ? link : arg;
            }
            else
            {
                rest.Add(arg);
            }
        }
        hadLink = rest.Count != args.Length;
        args = [.. rest];
        return link;
    }

    /// <summary>Whether another instance owns <paramref name="applicationId"/>'s bus name. False without a session bus.</summary>
    public static bool IsRunning(string applicationId)
    {
        try
        {
            Gio.Module.Initialize();
            var bus = Gio.Functions.BusGetSync(Gio.BusType.Session, null);
            var reply = bus.CallSync("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "NameHasOwner",
                GLib.Variant.NewTuple([GLib.Variant.NewString(applicationId)]), GLib.VariantType.New("(b)"), Gio.DBusCallFlags.NoAutoStart, 5000, null);
            return reply.GetChildValue(0).GetBoolean();
        }
        catch (GLib.GException)
        {
            return false;
        }
    }

    /// <summary>
    /// Sends <paramref name="link"/> to the instance that owns <paramref name="applicationId"/>'s bus name
    /// (<see cref="IsRunning"/>); returns whether it did.
    /// </summary>
    public static bool ForwardToRunningInstance(string applicationId, string link)
    {
        try
        {
            Gio.Module.Initialize();
            var launcher = Gio.Application.New(applicationId, Gio.ApplicationFlags.IsLauncher);
            if (!launcher.Register(null) || !launcher.GetIsRemote())
            {
                return false;
            }
            launcher.ActivateAction(DeepLinkAction, GLib.Variant.NewString(link));
            launcher.GetDbusConnection()?.FlushSync(null);
            return true;
        }
        catch (GLib.GException)
        {
            return false;
        }
    }

    /// <summary>
    /// Adds <c>app.deep-link</c> and <c>app.show</c> to the running GTK application and opens <paramref name="startupLink"/>
    /// (the link the app was started with) through <paramref name="router"/>. GTK thread.
    /// </summary>
    public static void AddActions(Gtk.Application app, DeepLinkRouter router, string? startupLink)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(router);
        var deepLink = Gio.SimpleAction.New(DeepLinkAction, GLib.VariantType.New("s"));
        deepLink.OnActivate += (_, e) =>
        {
            router.Open(e.Parameter?.GetString(out nuint _));
            GtkThread.Present();
        };
        app.AddAction(deepLink);
        var show = Gio.SimpleAction.New(ShowAction, null);
        show.OnActivate += (_, _) => GtkThread.Present();
        app.AddAction(show);
        if (startupLink is not null)
        {
            router.Open(startupLink);
        }
    }
}
