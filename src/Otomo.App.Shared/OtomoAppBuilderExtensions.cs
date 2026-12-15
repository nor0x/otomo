using Otomo.App.Shared.Platform;

namespace Otomo.App.Shared;

public static class OtomoAppBuilderExtensions
{
    /// <summary>
    /// Registers the shared app services. A head calls it after its backend's <c>UseMauiApp…&lt;App&gt;()</c> and passes
    /// its implementation of the platform services.
    /// </summary>
    public static MauiAppBuilder AddOtomoApp<TPlatform>(this MauiAppBuilder builder)
        where TPlatform : class, INativePlatform
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddSingleton<INativePlatform, TPlatform>();
        builder.Services.AddTransient<MainPage>();
        return builder;
    }
}
