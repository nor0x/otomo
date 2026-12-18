namespace Otomo.App.Linux;

/// <summary>
/// Runs GTK and GLib work on the GTK main thread: bridge calls continue on the thread pool, and GTK must only be used
/// from its own thread.
/// </summary>
internal static class GtkThread
{
    // GLib's default priority (G_PRIORITY_DEFAULT).
    private const int DefaultPriority = 0;

    public static Task<T> RunAsync<T>(Func<Task<T>> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        GLib.Functions.IdleAdd(DefaultPriority, () =>
        {
            _ = StartAsync();
            return false;
        });
        return done.Task;

        async Task StartAsync()
        {
            try
            {
                done.TrySetResult(await work());
            }
#pragma warning disable CA1031 // Handed to the caller.
            catch (Exception e)
#pragma warning restore CA1031
            {
                done.TrySetException(e);
            }
        }
    }

    public static Task RunAsync(Action work) => RunAsync(() =>
    {
        work();
        return Task.FromResult(true);
    });

    /// <summary>The GTK application the backend runs, if it runs.</summary>
    public static Gtk.Application? Application => Gio.Application.GetDefault() as Gtk.Application;

    /// <summary>The app's window, the parent of its dialogs. GTK thread only.</summary>
    public static Gtk.Window? Window => Application?.GetActiveWindow();

    /// <summary>Brings the app's window to the front. GTK thread only.</summary>
    public static void Present() => Window?.Present();
}
