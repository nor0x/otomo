using System.Net;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>API-04 (device tokens) and API-06 (pairing).</summary>
public sealed class DeviceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Device_token_authenticates_and_updates_last_seen()
    {
        await using var app = new OtomoAppFactory();
        var (client, _, deviceId) = await app.DeviceClientAsync();
        using (client)
        {
            var me = await client.GetFromJsonAsync<MeResponse>("/api/me", Ct);
            me!.AuthKind.ShouldBe("device");

            DateTimeOffset? firstSeen;
            await using (var db = app.CreateDbContext())
            {
                firstSeen = (await db.Devices.SingleAsync(d => d.Id == deviceId, Ct)).LastSeenAt;
            }
            firstSeen.ShouldNotBeNull();

            app.Clock.Advance(TimeSpan.FromMinutes(2));
            (await client.GetAsync("/api/me", Ct)).EnsureSuccessStatusCode();
            await using (var db = app.CreateDbContext())
            {
                (await db.Devices.SingleAsync(d => d.Id == deviceId, Ct)).LastSeenAt.ShouldBe(firstSeen.Value.AddMinutes(2));
            }
        }
    }

    [Fact]
    public async Task Revoked_token_is_rejected_and_the_list_marks_the_current_device()
    {
        await using var app = new OtomoAppFactory();
        var (client, _, deviceId) = await app.DeviceClientAsync();
        using (client)
        {
            var list = await client.GetFromJsonAsync<DevicePage>("/api/devices", Ct);
            list!.Items.Single().IsCurrent.ShouldBeTrue();
            list.NextCursor.ShouldBeNull();

            (await client.DeleteAsync($"/api/devices/{deviceId}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
            await (await client.GetAsync("/api/me", Ct)).ShouldBeProblemAsync(HttpStatusCode.Unauthorized, "unauthenticated");
        }
    }

    [Fact]
    public async Task Unknown_device_returns_not_found()
    {
        await using var app = new OtomoAppFactory();
        using var client = await app.AuthenticatedClientAsync();
        await (await client.DeleteAsync($"/api/devices/{Guid.NewGuid()}", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "device_not_found");
    }

    [Fact]
    public async Task Device_list_pages_with_a_cursor()
    {
        await using var app = new OtomoAppFactory();
        using var owner = await app.AuthenticatedClientAsync();
        for (var i = 0; i < 3; i++)
        {
            app.Clock.Advance(TimeSpan.FromSeconds(1));
            await app.DeviceClientAsync(setUp: false);
        }
        var first = await owner.GetFromJsonAsync<DevicePage>("/api/devices?limit=2", Ct);
        first!.Items.Length.ShouldBe(2);
        first.NextCursor.ShouldNotBeNull();
        var second = await owner.GetFromJsonAsync<DevicePage>($"/api/devices?limit=2&cursor={first.NextCursor}", Ct);
        second!.Items.Length.ShouldBe(1);
        second.NextCursor.ShouldBeNull();
        first.Items.Concat(second.Items).Select(d => d.Id).Distinct().Count().ShouldBe(3);

        await (await owner.GetAsync("/api/devices?limit=500", Ct)).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_limit");
        await (await owner.GetAsync("/api/devices?cursor=garbage", Ct)).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_cursor");
    }

    [Fact]
    public async Task Pairing_code_is_single_use()
    {
        await using var app = new OtomoAppFactory();
        using var owner = await app.AuthenticatedClientAsync();
        await ConfirmAsync(owner);
        var pairing = await (await owner.PostAsync("/api/devices/pairing", null, Ct)).Content.ReadFromJsonAsync<PairingResponse>(Ct);
        pairing!.Code.ShouldMatch("^[A-Z2-9]{4}-[A-Z2-9]{4}$");
        pairing.QrPayload.ShouldStartWith("otomo://pair?url=");

        using var phone = app.CreateWebClient();
        var paired = await phone.PostAsJsonAsync("/api/devices/pair", new { code = pairing.Code.ToLowerInvariant(), deviceName = "Pixel", platform = "Android" }, Ct);
        paired.StatusCode.ShouldBe(HttpStatusCode.OK);
        var token = (await paired.Content.ReadFromJsonAsync<DeviceTokenResponse>(Ct))!.Token;
        token.ShouldStartWith("otd_");

        await (await phone.PostAsJsonAsync("/api/devices/pair", new { code = pairing.Code, deviceName = "Pixel", platform = "Android" }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_code");
    }

    [Fact]
    public async Task Pairing_code_expires_after_five_minutes()
    {
        await using var app = new OtomoAppFactory();
        using var owner = await app.AuthenticatedClientAsync();
        await ConfirmAsync(owner);
        var pairing = await (await owner.PostAsync("/api/devices/pairing", null, Ct)).Content.ReadFromJsonAsync<PairingResponse>(Ct);

        app.Clock.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));
        using var phone = app.CreateWebClient();
        await (await phone.PostAsJsonAsync("/api/devices/pair", new { code = pairing!.Code, deviceName = "Pixel", platform = "Android" }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_code");
    }

    [Fact]
    public async Task Creating_a_pairing_code_needs_a_fresh_authentication()
    {
        await using var app = new OtomoAppFactory();
        using var owner = await app.AuthenticatedClientAsync();
        // Signing in is not a fresh authentication (D35, D56).
        await (await owner.PostAsync("/api/devices/pairing", null, Ct)).ShouldBeProblemAsync(HttpStatusCode.Forbidden, "reauthentication_required");

        await ConfirmAsync(owner);
        (await owner.PostAsync("/api/devices/pairing", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        app.Clock.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));
        await (await owner.PostAsync("/api/devices/pairing", null, Ct)).ShouldBeProblemAsync(HttpStatusCode.Forbidden, "reauthentication_required");

        // A device token confirms the password for its own device only.
        var (device, _, _) = await app.DeviceClientAsync(setUp: false);
        using (device)
        {
            await (await device.PostAsync("/api/devices/pairing", null, Ct)).ShouldBeProblemAsync(HttpStatusCode.Forbidden, "reauthentication_required");
            await ConfirmAsync(device);
            (await device.PostAsync("/api/devices/pairing", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task The_device_list_filters_active_and_revoked_devices()
    {
        await using var app = new OtomoAppFactory();
        using var owner = await app.AuthenticatedClientAsync();
        var ids = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            app.Clock.Advance(TimeSpan.FromSeconds(1));
            var (client, _, id) = await app.DeviceClientAsync(setUp: false);
            client.Dispose();
            ids.Add(id);
        }
        (await owner.DeleteAsync($"/api/devices/{ids[1]}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var active = await owner.GetFromJsonAsync<DevicePage>("/api/devices?revoked=false", Ct);
        active!.Items.Select(d => d.Id).ShouldBe([ids[2], ids[0]]);
        active.Items.ShouldAllBe(d => d.RevokedAt == null && !d.IsCurrent);
        var revoked = await owner.GetFromJsonAsync<DevicePage>("/api/devices?revoked=true", Ct);
        revoked!.Items.Select(d => d.Id).ShouldBe([ids[1]]);
        revoked.Items.Single().RevokedAt.ShouldBe(app.Clock.GetUtcNow());
        (await owner.GetFromJsonAsync<DevicePage>("/api/devices", Ct))!.Items.Length.ShouldBe(3);

        // Revoking again keeps the first revocation time.
        app.Clock.Advance(TimeSpan.FromMinutes(1));
        (await owner.DeleteAsync($"/api/devices/{ids[1]}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await owner.GetFromJsonAsync<DevicePage>("/api/devices?revoked=true", Ct))!.Items.Single().RevokedAt
            .ShouldBe(revoked.Items.Single().RevokedAt);
    }

    private static async Task ConfirmAsync(HttpClient client) =>
        (await client.PostAsJsonAsync("/api/auth/confirm", new { password = OtomoAppFactory.OwnerPassword }, Ct)).EnsureSuccessStatusCode();
}

public sealed record DevicePage(DeviceItem[] Items, string? NextCursor);

public sealed record DeviceItem(Guid Id, string Name, string Platform, DateTimeOffset CreatedAt, DateTimeOffset? LastSeenAt, DateTimeOffset? RevokedAt, bool IsCurrent);

public sealed record PairingResponse(string Code, DateTimeOffset ExpiresAt, string QrPayload);
