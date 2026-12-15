using Otomo.App.Shared.Platform;

namespace Otomo.App.Shared;

/// <summary>
/// The page of the app's window. A placeholder until NA-03 puts the web host here (spec 21 §5.2): it shows the product
/// name and the head's platform, so a head can be checked to start.
/// </summary>
public sealed class MainPage : ContentPage
{
    public MainPage(INativePlatform platform)
    {
        ArgumentNullException.ThrowIfNull(platform);
        Title = "otomo";
        Content = new VerticalStackLayout
        {
            Spacing = 8,
            HorizontalOptions = LayoutOptions.Center,
            VerticalOptions = LayoutOptions.Center,
            Children =
            {
                new Label { Text = "otomo", FontSize = 32, HorizontalTextAlignment = TextAlignment.Center },
                new Label { Text = platform.Name, HorizontalTextAlignment = TextAlignment.Center, AutomationId = "platform" },
            },
        };
    }
}
