using System.Text.Json;
using Otomo.App.Shared.Bridge;
using Otomo.App.Shared.Profiles;
using Shouldly;

namespace Otomo.App.Shared.Tests;

public sealed class ServerProfileStoreTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<NativeServerProfile> Pair(ProfileFakes f, string url = "https://otomo.example", string code = "K7QP-M3XD", string name = "Home", bool allowPrivateHttp = false) =>
        f.Store.AddByPairingAsync(new Uri(url), code, name, allowPrivateHttp, Ct);

    private static JsonElement Stored(ProfileFakes f) =>
        JsonElement.Parse(f.Preferences.Values[ServerProfileStore.PreferencesKey]);

    [Fact]
    public async Task Desktop_lists_the_local_profile_first_and_mobile_has_none()
    {
        using var desktop = new ProfileFakes();
        (await desktop.Store.ListAsync(Ct)).ShouldBe([new NativeServerProfile("local", "This computer", "http://127.0.0.1:5391", true)]);

        using var mobile = new ProfileFakes(desktop: false);
        (await mobile.Store.ListAsync(Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Pairing_stores_the_token_in_secure_storage_and_the_profile_in_preferences_and_switches_to_it()
    {
        using var f = new ProfileFakes();

        var profile = await Pair(f, "https://otomo.example/otomo/", name: "Home server");

        var request = f.Server.Requests.Single();
        request.Url.ShouldBe(new Uri("https://otomo.example/otomo/api/devices/pair"));
        request.Client.ShouldBe("linux");
        request.Authorization.ShouldBeNull();
        using (var body = JsonDocument.Parse(request.Body!))
        {
            body.RootElement.GetProperty("code").GetString().ShouldBe("K7QP-M3XD");
            body.RootElement.GetProperty("platform").GetString().ShouldBe("Linux");
            body.RootElement.GetProperty("deviceName").GetString().ShouldBe(Environment.MachineName);
        }

        profile.ShouldBe(new NativeServerProfile(profile.Id, "Home server", "https://otomo.example/otomo", false));
        Guid.TryParse(profile.Id, out _).ShouldBeTrue();
        var device = f.Server.Devices.Keys.Single();
        var token = f.Server.TokenOf(device);
        f.Tokens.Values[ServerProfileStore.TokenKey(profile.Id)].ShouldBe(token);
        f.Preferences.Values[ServerProfileStore.PreferencesKey].ShouldNotContain(token);

        var stored = Stored(f);
        stored.GetProperty("active").GetString().ShouldBe(profile.Id);
        var saved = stored.GetProperty("profiles")[0];
        saved.GetProperty("kind").GetString().ShouldBe("Remote");
        saved.GetProperty("deviceId").GetGuid().ShouldBe(device);
        saved.GetProperty("createdAt").GetDateTimeOffset().ShouldBe(f.Time.GetUtcNow());

        f.Connection.Current.ShouldBe(new NativeConnection("https://otomo.example/otomo", token, profile.Id));
        f.Local!.Releases.ShouldBe(1);
        f.Changes.ShouldHaveSingleItem().Kind.ShouldBe(ActiveProfileKind.Remote);
        (await f.Store.ListAsync(Ct)).Select(p => p.Id).ShouldBe(["local", profile.Id]);
    }

    [Theory]
    [InlineData("http://127.0.0.1:5999")]
    [InlineData("http://localhost:5999")]
    [InlineData("http://[::1]:5999")]
    public async Task Http_to_loopback_pairs_without_confirmation(string url)
    {
        using var f = new ProfileFakes();
        (await Pair(f, url)).BaseUrl.ShouldBe(url);
    }

    [Theory]
    [InlineData("http://192.168.1.20:5280")]
    [InlineData("http://10.0.0.5")]
    [InlineData("http://100.101.102.103:5280")]
    [InlineData("http://[fd7a:115c:a1e0::1]:5280")]
    public async Task Http_to_a_private_address_needs_the_users_confirmation(string url)
    {
        using var f = new ProfileFakes();

        var refused = await Should.ThrowAsync<NativeBridgeException>(() => Pair(f, url));

        refused.Code.ShouldBe(NativeBridgeErrorCodes.ConfirmationRequired);
        f.Server.Requests.ShouldBeEmpty("nothing is sent before the user confirmed");
        (await Pair(f, url, allowPrivateHttp: true)).BaseUrl.ShouldBe(url);
    }

    [Theory]
    [InlineData("http://otomo.example")]
    [InlineData("http://nas.local:5280")]
    [InlineData("http://8.8.8.8")]
    [InlineData("ftp://192.168.1.20")]
    public async Task Other_http_urls_are_refused_even_when_confirmed(string url)
    {
        using var f = new ProfileFakes();

        (await Should.ThrowAsync<NativeBridgeException>(() => Pair(f, url, allowPrivateHttp: true))).Code.ShouldBe(NativeBridgeErrorCodes.InvalidArgument);
        f.Server.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task Without_secure_storage_pairing_is_unsupported_and_the_server_is_never_asked()
    {
        using var f = new ProfileFakes();
        f.Tokens.Unavailable = true;

        var refused = await Should.ThrowAsync<NativeBridgeException>(() => Pair(f));

        refused.Code.ShouldBe(NativeBridgeErrorCodes.Unsupported);
        refused.Message.ShouldContain("org.freedesktop.secrets");
        f.Server.Requests.ShouldBeEmpty();
        f.Preferences.Values.ShouldBeEmpty("no plain-file fallback, and no profile without its token");
        f.Connection.Current.ShouldBeNull();
    }

    [Fact]
    public async Task A_token_that_cannot_be_stored_is_revoked_on_the_server()
    {
        using var f = new ProfileFakes();
        f.Tokens.WritesFail = true;

        (await Should.ThrowAsync<NativeBridgeException>(() => Pair(f))).Code.ShouldBe(NativeBridgeErrorCodes.Unsupported);

        var device = f.Server.Devices.Single();
        device.Value.Revoked.ShouldBeTrue();
        f.Server.Requests.Last().Authorization.ShouldBe($"Bearer {device.Value.Token}");
        f.Preferences.Values.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_wrong_code_answers_pairing_failed_with_the_status_and_error_code_only()
    {
        using var f = new ProfileFakes();

        var refused = await Should.ThrowAsync<NativeBridgeException>(() => Pair(f, code: "ZZZZ-ZZZZ"));

        refused.Code.ShouldBe(NativeBridgeErrorCodes.PairingFailed);
        refused.Message.ShouldBe("The server refused the pairing: invalid_code (HTTP 400).");
        f.Tokens.Values.ShouldBeEmpty();
        f.Preferences.Values.ShouldBeEmpty();
        f.Changes.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_unreachable_server_answers_pairing_failed()
    {
        using var f = new ProfileFakes();
        f.Server.Unreachable = true;

        var refused = await Should.ThrowAsync<NativeBridgeException>(() => Pair(f));

        refused.Code.ShouldBe(NativeBridgeErrorCodes.PairingFailed);
        refused.Message.ShouldBe("The server could not be reached.");
    }

    [Theory]
    [InlineData("""{"deviceId":"0198f4a2-0000-7000-8000-000000000001","token":"ote_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"}""")]
    [InlineData("""{"deviceId":"0198f4a2-0000-7000-8000-000000000001","token":"otd_short"}""")]
    [InlineData("""{"deviceId":"00000000-0000-0000-0000-000000000000","token":"otd_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"}""")]
    [InlineData("""{"token":"otd_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"}""")]
    [InlineData("""<html>login</html>""")]
    public async Task An_answer_that_is_not_a_device_token_is_refused(string answer)
    {
        using var f = new ProfileFakes();
        f.Server.RespondToPair = _ => FakePairingServer.Json(System.Net.HttpStatusCode.OK, answer);

        (await Should.ThrowAsync<NativeBridgeException>(() => Pair(f))).Code.ShouldBe(NativeBridgeErrorCodes.PairingFailed);
        f.Tokens.Values.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_redirect_is_not_followed()
    {
        using var f = new ProfileFakes();
        f.Server.RespondToPair = _ => new HttpResponseMessage(System.Net.HttpStatusCode.TemporaryRedirect) { Headers = { Location = new Uri("https://evil.example/api/devices/pair") } };

        var refused = await Should.ThrowAsync<NativeBridgeException>(() => Pair(f));

        refused.Message.ShouldBe("The server refused the pairing (HTTP 307).");
        f.Server.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Pairing_the_same_server_again_renews_its_profile_and_revokes_the_old_device()
    {
        using var f = new ProfileFakes();
        var first = await Pair(f, "https://otomo.example/", name: "Home");
        var oldDevice = f.Server.Devices.Keys.Single();

        var second = await Pair(f, "https://otomo.example", code: "ABCD-2345", name: "Home again");

        second.Id.ShouldBe(first.Id);
        second.Name.ShouldBe("Home again");
        var newDevice = f.Server.Devices.Keys.Single(k => k != oldDevice);
        f.Server.Devices[oldDevice].Revoked.ShouldBeTrue();
        f.Server.Devices[newDevice].Revoked.ShouldBeFalse();
        f.Tokens.Values[ServerProfileStore.TokenKey(first.Id)].ShouldBe(f.Server.TokenOf(newDevice));
        (await f.Store.ListAsync(Ct)).Count(p => !p.IsLocal).ShouldBe(1);
    }

    [Fact]
    public async Task Switching_to_local_clears_the_connection_and_back_to_a_remote_releases_the_server_again()
    {
        using var f = new ProfileFakes();
        var remote = await Pair(f);
        var token = f.Connection.Current!.Token;

        await f.Store.SwitchAsync("local", Ct);

        f.Connection.Current.ShouldBeNull("the embedded server sets it once it runs");
        f.Changes.Last().Kind.ShouldBe(ActiveProfileKind.Local);
        Stored(f).GetProperty("active").GetString().ShouldBe("local");

        f.Time.Advance(TimeSpan.FromMinutes(1));
        await f.Store.SwitchAsync(remote.Id, Ct);

        f.Connection.Current.ShouldBe(new NativeConnection("https://otomo.example", token, remote.Id));
        f.Local!.Releases.ShouldBe(2);
        f.Changes.Last().Kind.ShouldBe(ActiveProfileKind.Remote);
        Stored(f).GetProperty("profiles")[0].GetProperty("lastUsedAt").GetDateTimeOffset().ShouldBe(f.Time.GetUtcNow());
    }

    [Fact]
    public async Task Switching_to_an_unknown_profile_or_to_local_on_mobile_is_not_found()
    {
        using var f = new ProfileFakes(desktop: false);

        (await Should.ThrowAsync<NativeBridgeException>(() => f.Store.SwitchAsync("missing", Ct))).Code.ShouldBe(NativeBridgeErrorCodes.NotFound);
        (await Should.ThrowAsync<NativeBridgeException>(() => f.Store.SwitchAsync("local", Ct))).Code.ShouldBe(NativeBridgeErrorCodes.NotFound);
        f.Changes.ShouldBeEmpty();
    }

    [Fact]
    public async Task Switching_to_a_profile_whose_token_is_gone_asks_to_pair_again()
    {
        using var f = new ProfileFakes();
        var remote = await Pair(f);
        await f.Store.SwitchAsync("local", Ct);
        f.Tokens.Values.Clear();

        var refused = await Should.ThrowAsync<NativeBridgeException>(() => f.Store.SwitchAsync(remote.Id, Ct));

        refused.Code.ShouldBe(NativeBridgeErrorCodes.NotFound);
        refused.Message.ShouldContain("pair it again");
        f.Connection.Current.ShouldBeNull();
    }

    [Fact]
    public async Task Removing_a_profile_revokes_the_device_deletes_the_token_and_falls_back_to_local_on_desktop()
    {
        using var f = new ProfileFakes();
        var remote = await Pair(f);
        var device = f.Server.Devices.Keys.Single();

        await f.Store.RemoveAsync(remote.Id, Ct);

        f.Server.Devices[device].Revoked.ShouldBeTrue();
        f.Tokens.Values.ShouldBeEmpty();
        Stored(f).GetProperty("profiles").GetArrayLength().ShouldBe(0);
        Stored(f).GetProperty("active").GetString().ShouldBe("local");
        f.Connection.Current.ShouldBeNull();
        f.Changes.Last().Kind.ShouldBe(ActiveProfileKind.Local);
        (await Should.ThrowAsync<NativeBridgeException>(() => f.Store.RemoveAsync(remote.Id, Ct))).Code.ShouldBe(NativeBridgeErrorCodes.NotFound);
    }

    [Fact]
    public async Task Removing_the_active_profile_on_mobile_leaves_no_profile()
    {
        using var f = new ProfileFakes(desktop: false);
        var remote = await Pair(f);

        await f.Store.RemoveAsync(remote.Id, Ct);

        f.Connection.Current.ShouldBeNull();
        f.Changes.Last().Kind.ShouldBe(ActiveProfileKind.None);
        Stored(f).TryGetProperty("active", out var active).ShouldBeTrue();
        active.ValueKind.ShouldBe(JsonValueKind.Null);
    }

    [Fact]
    public async Task Removing_an_inactive_profile_keeps_the_active_one_and_works_when_the_server_is_gone()
    {
        using var f = new ProfileFakes();
        var first = await Pair(f, "https://one.example");
        var second = await Pair(f, "https://two.example", code: "ABCD-2345");
        f.Changes.Clear();
        f.Server.Unreachable = true;

        await f.Store.RemoveAsync(first.Id, Ct);

        f.Connection.Current!.ProfileId.ShouldBe(second.Id);
        f.Changes.ShouldBeEmpty();
        f.Tokens.Values.Keys.ShouldBe([ServerProfileStore.TokenKey(second.Id)]);
    }

    [Fact]
    public async Task The_local_profile_cannot_be_removed()
    {
        using var f = new ProfileFakes();
        (await Should.ThrowAsync<NativeBridgeException>(() => f.Store.RemoveAsync("local", Ct))).Code.ShouldBe(NativeBridgeErrorCodes.InvalidArgument);
    }

    [Fact]
    public async Task At_startup_the_last_active_remote_profile_becomes_the_connection_without_releasing_the_local_server()
    {
        using var f = new ProfileFakes();
        var remote = await Pair(f);
        var token = f.Connection.Current!.Token;

        var store = f.NextAppRun();
        (await store.ActivateStartupProfileAsync(Ct)).ShouldBe(ActiveProfileKind.Remote);

        f.Connection.Current.ShouldBe(new NativeConnection("https://otomo.example", token, remote.Id));
        f.Local!.Releases.ShouldBe(1, "only the pairing released it; at startup nothing runs yet");
    }

    [Fact]
    public async Task At_startup_local_wins_on_desktop_and_none_on_mobile_when_no_remote_was_active()
    {
        using var desktop = new ProfileFakes();
        (await desktop.Store.ActivateStartupProfileAsync(Ct)).ShouldBe(ActiveProfileKind.Local);
        await Pair(desktop);
        await desktop.Store.SwitchAsync("local", Ct);
        (await desktop.NextAppRun().ActivateStartupProfileAsync(Ct)).ShouldBe(ActiveProfileKind.Local);
        desktop.Connection.Current.ShouldBeNull();

        using var mobile = new ProfileFakes(desktop: false);
        (await mobile.Store.ActivateStartupProfileAsync(Ct)).ShouldBe(ActiveProfileKind.None);
    }

    [Fact]
    public async Task At_startup_an_unreadable_token_falls_back_without_a_connection()
    {
        using var f = new ProfileFakes();
        await Pair(f);
        f.Tokens.Unavailable = true;

        (await f.NextAppRun().ActivateStartupProfileAsync(Ct)).ShouldBe(ActiveProfileKind.Local);

        f.Connection.Current.ShouldBeNull();
        f.Log.Lines.ShouldContain(l => l.Contains("could not be read", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"version":1,"active":"x","profiles":[{"id":"../x","name":"a","kind":"Remote","baseUrl":"https://a.example","createdAt":"2026-12-15T09:00:00Z"}]}""")]
    [InlineData("""{"version":1,"active":"p","profiles":[{"id":"p","name":"a","kind":"Remote","baseUrl":"http://8.8.8.8","createdAt":"2026-12-15T09:00:00Z"}]}""")]
    [InlineData("""{"version":1,"active":"local","profiles":[{"id":"local","name":"a","kind":"Remote","baseUrl":"https://a.example","createdAt":"2026-12-15T09:00:00Z"}]}""")]
    public async Task Broken_or_invalid_preferences_count_as_no_profiles(string json)
    {
        using var f = new ProfileFakes();
        f.Preferences.Values[ServerProfileStore.PreferencesKey] = json;

        (await f.Store.ListAsync(Ct)).ShouldBe([new NativeServerProfile("local", "This computer", "http://127.0.0.1:5391", true)]);
        (await f.Store.ActivateStartupProfileAsync(Ct)).ShouldBe(ActiveProfileKind.Local);
    }

    [Fact]
    public async Task No_token_or_pairing_code_reaches_a_log_or_the_preferences()
    {
        using var f = new ProfileFakes();
        var remote = await Pair(f);
        await f.Store.SwitchAsync("local", Ct);
        await f.Store.SwitchAsync(remote.Id, Ct);
        await Should.ThrowAsync<NativeBridgeException>(() => Pair(f, code: "WRNG-CODE"));
        await f.Store.RemoveAsync(remote.Id, Ct);

        var token = f.Server.Devices.Values.Single().Token;
        var everything = string.Join('\n', f.LogLines.Concat(f.Preferences.Values.Values));
        everything.ShouldNotContain(token);
        everything.ShouldNotContain("K7QP-M3XD");
        everything.ShouldNotContain("WRNG-CODE");
        everything.ShouldNotContain("secret detail", Case.Insensitive);
    }
}
