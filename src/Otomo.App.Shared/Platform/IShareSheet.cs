namespace Otomo.App.Shared.Platform;

/// <summary>What to share (<c>NativeBridge.share</c>), checked by the bridge: at least one of the four is set.</summary>
/// <param name="Title">A title, up to 200 characters.</param>
/// <param name="Text">Text, up to 10,000 characters.</param>
/// <param name="Url">An absolute http or https URL.</param>
/// <param name="FileId">A file on the active server (glossary: active connection), which then exists.</param>
public sealed record ShareContent(string? Title, string? Text, Uri? Url, Guid? FileId);

/// <summary>The platform's share sheet (spec 19 §5.6). Each head implements it in NA-08, which decides what a file share sends.</summary>
public interface IShareSheet
{
    Task ShareAsync(ShareContent content, CancellationToken ct);
}
