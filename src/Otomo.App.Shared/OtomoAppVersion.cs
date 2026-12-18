using System.Reflection;

namespace Otomo.App.Shared;

/// <summary>The app's version as <c>NativeBridge</c> reports it (<c>window.__OTOMO_NATIVE__.version</c>).</summary>
public static class OtomoAppVersion
{
    /// <summary>
    /// The informational version (<c>Version</c> of <c>Directory.Build.props</c>, plus the commit when the build knows
    /// it). Read from this assembly, which every head builds from the same props.
    /// </summary>
    public static string Informational { get; } =
        typeof(OtomoAppVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(OtomoAppVersion).Assembly.GetName().Version?.ToString()
        ?? "0.0.0";
}
