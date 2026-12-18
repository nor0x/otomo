namespace Otomo.App.Shared.Platform;

/// <summary>One string value under <see cref="WindowsProtocolRegistration.KeyPath"/>; an empty name is the key's default value.</summary>
public sealed record RegistryStringValue(string SubKey, string Name, string Data);

/// <summary>
/// The <c>otomo://</c> handler of the unpackaged Windows app (spec 21 §6.5, D62): the app writes these values under
/// <c>HKEY_CURRENT_USER</c> at every start, pointing at its own executable, so the copy started last handles links. The
/// MSIX package declares the protocol in its manifest and never writes them. Only data here; the Windows head writes it.
/// </summary>
public static class WindowsProtocolRegistration
{
    /// <summary>Under <c>HKEY_CURRENT_USER</c>.</summary>
    public const string KeyPath = @"Software\Classes\otomo";

    public static IReadOnlyList<RegistryStringValue> Values(string executablePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(executablePath);
        if (executablePath.Contains('"', StringComparison.Ordinal))
        {
            throw new ArgumentException("An executable path cannot contain a double quote.", nameof(executablePath));
        }
        return
        [
            new("", "", "URL:otomo"),
            new("", "URL Protocol", ""),
            new("DefaultIcon", "", $"\"{executablePath}\",0"),
            new(@"shell\open\command", "", $"\"{executablePath}\" \"%1\""),
        ];
    }
}
