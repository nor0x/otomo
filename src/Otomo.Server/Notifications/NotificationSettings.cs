using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entities;
using Otomo.Persistence;

namespace Otomo.Server.Notifications;

/// <summary>A webhook channel kind (spec 15 §6.5).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<NotificationChannelKind>))]
public enum NotificationChannelKind { Ntfy, Gotify, Telegram, Webhook }

/// <summary>A channel as stored: the URL and token are secrets, referenced by ID.</summary>
public sealed record StoredChannel
{
    public Guid Id { get; init; }
    public string Name { get; init; } = "";
    public NotificationChannelKind Kind { get; init; }
    public bool Enabled { get; init; } = true;
    public Guid? UrlSecretId { get; init; }
    public Guid? TokenSecretId { get; init; }

    /// <summary>Scheme and host of the URL, shown instead of the URL.</summary>
    public string? UrlHint { get; init; }

    /// <summary>Telegram only.</summary>
    public string? ChatId { get; init; }
}

/// <summary>A user's notification settings (user preference <see cref="NotificationSettingsStore.Key"/>).</summary>
public sealed record StoredNotificationSettings
{
    /// <summary>Which events go to external channels; missing kinds are on.</summary>
    public Dictionary<NotificationKind, bool> Events { get; init; } = [];
    public bool WebPush { get; init; } = true;
    public List<StoredChannel> Channels { get; init; } = [];

    public bool Sends(NotificationKind kind) => Events.GetValueOrDefault(kind, true);
}

/// <summary>A channel as the API shows it: no URL and no token, only hints (secrets are write-only).</summary>
public sealed record NotificationChannelDto(Guid Id, string Name, NotificationChannelKind Kind, bool Enabled, string? UrlHint, bool HasUrl, bool HasToken, string? ChatId);

public sealed record NotificationSettingsDto(Dictionary<NotificationKind, bool> Events, bool WebPush, IReadOnlyList<NotificationChannelDto> Channels);

/// <summary>
/// A channel to save. <c>Id</c> null adds one. <c>Url</c> and <c>Token</c>: null keeps the stored value, a value replaces
/// it; <c>ClearToken</c> removes the token.
/// </summary>
public sealed record NotificationChannelInput(
    Guid? Id, string Name, NotificationChannelKind Kind, bool Enabled = true, string? Url = null, string? Token = null, bool ClearToken = false, string? ChatId = null);

public sealed record SaveNotificationSettings(Dictionary<NotificationKind, bool>? Events, bool WebPush, IReadOnlyList<NotificationChannelInput>? Channels);

/// <summary>Loads and saves notification settings; creates, replaces and deletes the channels' secrets.</summary>
public sealed class NotificationSettingsStore(OtomoDbContext db, ISecretStore secrets, TimeProvider time)
{
    public const string Key = "notifications";
    public const int MaxChannels = 20;

    public async Task<(StoredNotificationSettings Settings, UserPreference? Row)> LoadAsync(Guid userId, CancellationToken ct)
    {
        var row = await db.UserPreferences.FirstOrDefaultAsync(p => p.UserId == userId && p.Key == Key, ct);
        var settings = row is null ? new StoredNotificationSettings() : row.Value.Deserialize<StoredNotificationSettings>(OtomoJson.Options) ?? new();
        return (settings, row);
    }

    /// <summary>The settings' ETag stamp: a hash of the stored JSON (user preferences have no concurrency stamp).</summary>
    public static int Stamp(StoredNotificationSettings settings) =>
        BitConverter.ToInt32(System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(settings, OtomoJson.Options)), 0) & int.MaxValue;

    public static NotificationSettingsDto ToDto(StoredNotificationSettings s) => new(
        Enum.GetValues<NotificationKind>().ToDictionary(k => k, s.Sends),
        s.WebPush,
        [.. s.Channels.Select(c => new NotificationChannelDto(c.Id, c.Name, c.Kind, c.Enabled, c.UrlHint, c.UrlSecretId is not null, c.TokenSecretId is not null, c.ChatId))]);

    public async Task<StoredNotificationSettings> SaveAsync(Guid userId, SaveNotificationSettings input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        var (current, row) = await LoadAsync(userId, ct);
        var inputs = input.Channels ?? [];
        if (inputs.Count > MaxChannels)
        {
            throw Invalid("channels", $"At most {MaxChannels} channels.");
        }
        var channels = new List<StoredChannel>();
        var created = new List<Guid>();
        try
        {
            foreach (var (c, i) in inputs.Select((c, i) => (c, i)))
            {
                channels.Add(await SaveChannelAsync(c, i, current.Channels.FirstOrDefault(x => x.Id == c.Id), created, ct));
            }
        }
        catch
        {
            foreach (var id in created)
            {
                await secrets.DeleteAsync(id, CancellationToken.None);
            }
            throw;
        }
        var settings = new StoredNotificationSettings
        {
            Events = input.Events is null ? current.Events : new Dictionary<NotificationKind, bool>(input.Events),
            WebPush = input.WebPush,
            Channels = channels,
        };
        var value = JsonSerializer.SerializeToElement(settings, OtomoJson.Options);
        if (row is null)
        {
            db.UserPreferences.Add(new UserPreference { UserId = userId, Key = Key, Value = value });
        }
        else
        {
            row.Value = value;
            row.UpdatedAt = time.GetUtcNow();
        }
        await db.SaveChangesAsync(ct);

        // Secrets of removed channels and replaced or cleared tokens.
        var kept = channels.SelectMany(c => new[] { c.UrlSecretId, c.TokenSecretId }).OfType<Guid>().ToHashSet();
        foreach (var id in current.Channels.SelectMany(c => new[] { c.UrlSecretId, c.TokenSecretId }).OfType<Guid>().Where(id => !kept.Contains(id)))
        {
            await secrets.DeleteAsync(id, ct);
        }
        return settings;
    }

    private async Task<StoredChannel> SaveChannelAsync(NotificationChannelInput c, int index, StoredChannel? existing, List<Guid> created, CancellationToken ct)
    {
        var field = $"channels[{index}]";
        if (c.Id is not null && existing is null)
        {
            throw Invalid(field + ".id", "Unknown channel.");
        }
        if (existing is not null && existing.Kind != c.Kind)
        {
            throw Invalid(field + ".kind", "The kind of a channel cannot change; add a new channel instead.");
        }
        var name = (c.Name ?? "").Trim();
        if (name.Length is 0 or > 100)
        {
            throw Invalid(field + ".name", "The name needs 1 to 100 characters.");
        }
        var id = existing?.Id ?? Guid.CreateVersion7();
        var urlSecret = existing?.UrlSecretId;
        var hint = existing?.UrlHint;
        if (!string.IsNullOrWhiteSpace(c.Url))
        {
            if (c.Kind == NotificationChannelKind.Telegram)
            {
                throw Invalid(field + ".url", "Telegram channels have no URL; give the bot token and chat ID.");
            }
            if (!Uri.TryCreate(c.Url.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") || c.Url.Length > 2000)
            {
                throw Invalid(field + ".url", "The URL must be an absolute http or https URL.");
            }
            urlSecret = await ReplaceAsync(urlSecret, $"notifications/{id:N}/url", uri.ToString(), created, ct);
            hint = uri.GetLeftPart(UriPartial.Authority);
        }
        var tokenSecret = existing?.TokenSecretId;
        if (c.ClearToken)
        {
            tokenSecret = null;
        }
        if (!string.IsNullOrWhiteSpace(c.Token))
        {
            if (c.Token.Length > 1000)
            {
                throw Invalid(field + ".token", "The token is too long.");
            }
            tokenSecret = await ReplaceAsync(c.ClearToken ? null : tokenSecret, $"notifications/{id:N}/token", c.Token.Trim(), created, ct);
        }
        var chatId = c.Kind == NotificationChannelKind.Telegram ? c.ChatId?.Trim() : null;
        switch (c.Kind)
        {
            case NotificationChannelKind.Telegram when tokenSecret is null || string.IsNullOrEmpty(chatId):
                throw Invalid(field, "A Telegram channel needs a bot token and a chat ID.");
            case NotificationChannelKind.Gotify when urlSecret is null || tokenSecret is null:
                throw Invalid(field, "A Gotify channel needs the server URL and an application token.");
            case NotificationChannelKind.Ntfy or NotificationChannelKind.Webhook when urlSecret is null:
                throw Invalid(field + ".url", "This channel needs a URL.");
        }
        return new StoredChannel
        {
            Id = id,
            Name = name,
            Kind = c.Kind,
            Enabled = c.Enabled,
            UrlSecretId = urlSecret,
            TokenSecretId = tokenSecret,
            UrlHint = hint,
            ChatId = chatId,
        };
    }

    /// <summary>A new secret for the value (the old one is deleted after the settings are saved).</summary>
    private async Task<Guid> ReplaceAsync(Guid? old, string name, string value, List<Guid> created, CancellationToken ct)
    {
        var unique = old is null ? name : $"{name}/{Guid.CreateVersion7():N}";
        var secret = await secrets.CreateAsync(unique, value, SecretKind.Token, "Notification channel", ct);
        created.Add(secret.Id);
        return secret.Id;
    }

    private static OtomoException Invalid(string field, string message)
    {
        var error = OtomoException.Validation("invalid_notification_settings", message);
        error.Details["field"] = field;
        return error;
    }
}
