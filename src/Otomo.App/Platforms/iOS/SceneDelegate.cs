using Foundation;

namespace Otomo.App;

/// <summary>
/// The UIKit scene of the app's window: apps built with the iOS 27 SDK must use the scene lifecycle (MT7199). MAUI's
/// default scene delegate creates the window; Info.plist names it in UIApplicationSceneManifest.
/// </summary>
[Register("SceneDelegate")]
public sealed class SceneDelegate : MauiUISceneDelegate
{
}
