using System.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using Otomo.App.Shared.Platform;

namespace Otomo.App.WinUI;

/// <summary>
/// Writes <see cref="WindowsProtocolRegistration"/> under <c>HKEY_CURRENT_USER</c> at every start of the unpackaged app
/// (D62): the copy started last handles <c>otomo://</c> links. The MSIX build (<c>OTOMO_MSIX</c>) declares the protocol in
/// its manifest and never calls this.
/// </summary>
internal static partial class WindowsProtocolRegistrar
{
    public static void Register(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        var logger = services.GetService<ILoggerFactory>()?.CreateLogger(typeof(WindowsProtocolRegistrar).FullName!);
        if (Environment.ProcessPath is not { Length: > 0 } executable)
        {
            return;
        }
        try
        {
            foreach (var group in WindowsProtocolRegistration.Values(executable).GroupBy(v => v.SubKey))
            {
                var path = group.Key.Length == 0 ? WindowsProtocolRegistration.KeyPath : $@"{WindowsProtocolRegistration.KeyPath}\{group.Key}";
                using var key = Registry.CurrentUser.CreateSubKey(path);
                foreach (var value in group)
                {
                    key.SetValue(value.Name, value.Data, RegistryValueKind.String);
                }
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException or ArgumentException)
        {
            if (logger is not null)
            {
                LogRegistrationFailed(logger, ex);
            }
        }
    }

    /// <summary>
    /// The uninstaller's hook (spec 24 §6.4): removes the <c>otomo://</c> key when its command starts this executable, so
    /// another copy that registered itself later keeps its links.
    /// </summary>
    public static void UnregisterIfOurs()
    {
        if (Environment.ProcessPath is not { Length: > 0 } executable)
        {
            return;
        }
        try
        {
            using var command = Registry.CurrentUser.OpenSubKey($@"{WindowsProtocolRegistration.KeyPath}\shell\open\command");
            if (command?.GetValue("") is string value && value.StartsWith($"\"{executable}\"", StringComparison.OrdinalIgnoreCase))
            {
                Registry.CurrentUser.DeleteSubKeyTree(WindowsProtocolRegistration.KeyPath, throwOnMissingSubKey: false);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException or ArgumentException)
        {
            // Uninstalling goes on; the key then points at a file that is gone, which Windows reports when a link is opened.
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not register this app for otomo:// links")]
    private static partial void LogRegistrationFailed(ILogger logger, Exception exception);
}
