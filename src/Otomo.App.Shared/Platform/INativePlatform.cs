namespace Otomo.App.Shared.Platform;

/// <summary>What a head tells the shared code about its platform. Each head implements it (spec 21 §5.1).</summary>
public interface INativePlatform
{
    /// <summary>The platform as the SPA's <c>NativeBridge.platform</c> names it (spec 19 §5.6), one of <see cref="NativePlatformNames"/>.</summary>
    string Name { get; }
}
