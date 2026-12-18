using Android.App;
using Android.Content;
using AndroidX.Core.App;
using Microsoft.Extensions.Logging;
using Otomo.App.Shared.Platform;
using Otomo.App.Shared.WebHost;

namespace Otomo.App;

/// <summary>
/// Local notifications on Android (spec 21 §6.4, §9.1 NA-08): <c>NotificationCompat</c> (AndroidX Core, which MAUI
/// already brings) on the channel <see cref="ChannelId"/>.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Shown only with the permission (<see cref="NotificationPermissionGate"/>: Android 13+ asks for
/// <c>POST_NOTIFICATIONS</c> on the next return to the foreground, never from the background).</item>
/// <item>A click starts <see cref="MainActivity"/> with <c>otomo://open?route=…</c> as a <c>VIEW</c> intent: the same
/// path as a link from another app, checked again there (<see cref="DeepLinkRouter"/>, D42). Without a route the click
/// only brings the app forward.</item>
/// <item>A notification for the same route replaces the previous one (<see cref="LocalNotificationIds"/> as its tag).</item>
/// <item>The log says that a notification was sent, never its title, text or route.</item>
/// </list>
/// </remarks>
internal sealed partial class AndroidLocalNotifications(NotificationPermissionGate gate, ILogger<AndroidLocalNotifications> logger) : ILocalNotifications
{
    /// <summary>The app's one notification channel; its name shows in the system's settings for the app.</summary>
    internal const string ChannelId = "otomo";

    private const int NotificationId = 1;

    public async Task ShowAsync(LocalNotification notification, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(notification);
        if (!await gate.AllowsAsync(ct).ConfigureAwait(false))
        {
            LogNotAllowed(logger);
            return;
        }
        ct.ThrowIfCancellationRequested();
        var context = Platform.AppContext;
        if (NotificationManagerCompat.From(context) is not { } manager)
        {
            return;
        }
        var channel = new NotificationChannelCompat.Builder(ChannelId, NotificationManagerCompat.ImportanceDefault);
        channel.SetName("Notifications");
        channel.SetDescription("Replies, approvals and finished runs from your agents");
        manager.CreateNotificationChannel(channel.Build());
        // The AndroidX builders return themselves, typed as nullable: no chaining.
        var builder = new NotificationCompat.Builder(context, ChannelId);
        builder.SetSmallIcon(Resource.Drawable.otomo_notification);
        builder.SetContentTitle(notification.Title);
        builder.SetContentIntent(ClickIntent(context, notification.Route));
        builder.SetAutoCancel(true);
        builder.SetPriority(NotificationCompat.PriorityDefault);
        if (notification.Body.Length > 0)
        {
            builder.SetContentText(notification.Body);
            var style = new NotificationCompat.BigTextStyle();
            style.BigText(notification.Body);
            builder.SetStyle(style);
        }
        try
        {
            manager.Notify(LocalNotificationIds.For(notification.Route), NotificationId, builder.Build());
            LogSent(logger);
        }
        catch (Java.Lang.SecurityException)
        {
            // The permission was taken away between the check and now.
            LogNotAllowed(logger);
        }
    }

    private static PendingIntent? ClickIntent(Context context, string? route)
    {
        var intent = new Intent(context, typeof(MainActivity));
        if (DeepLink.OpenLink(route) is { } link)
        {
            intent.SetAction(Intent.ActionView);
            intent.SetData(Android.Net.Uri.Parse(link));
        }
        else
        {
            intent.SetAction(Intent.ActionMain);
            intent.AddCategory(Intent.CategoryLauncher);
        }
        intent.AddFlags(ActivityFlags.NewTask);
        // The data URI is part of the intent's identity, so each route keeps its own PendingIntent.
        return PendingIntent.GetActivity(context, 0, intent, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Sent a notification")]
    private static partial void LogSent(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "No notification shown: notifications are not allowed")]
    private static partial void LogNotAllowed(ILogger logger);
}

/// <summary>
/// <c>POST_NOTIFICATIONS</c> through MAUI Essentials' <c>Permissions</c>; below Android 13 it is always granted (the
/// user may still turn notifications off in the system settings, which then shows nothing).
/// </summary>
internal sealed class AndroidNotificationPermission : INotificationPermission
{
    public async Task<bool> IsGrantedAsync(CancellationToken ct) =>
        await Permissions.CheckStatusAsync<Permissions.PostNotifications>().WaitAsync(ct).ConfigureAwait(false) == PermissionStatus.Granted;

    public async Task<bool> RequestAsync(CancellationToken ct) =>
        await MainThread.InvokeOnMainThreadAsync(Permissions.RequestAsync<Permissions.PostNotifications>).WaitAsync(ct).ConfigureAwait(false)
            == PermissionStatus.Granted;
}
