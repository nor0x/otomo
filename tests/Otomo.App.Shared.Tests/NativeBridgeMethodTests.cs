using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Otomo.App.Shared.Bridge;
using Otomo.App.Shared.Platform;
using Shouldly;

namespace Otomo.App.Shared.Tests;

/// <summary>Each bridge method through the dispatcher, as the page calls it: argument checks, results as JSON, error codes.</summary>
public sealed class NativeBridgeMethodTests : IDisposable
{
    private readonly BridgeFakes _fakes = new();

    public void Dispose() => _fakes.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<string> Call(string request) => _fakes.Call(request, Ct);

    private static JsonElement Result(string reply)
    {
        var root = JsonElement.Parse(reply);
        root.TryGetProperty("error", out var error).ShouldBeFalse(error.ToString());
        return root.GetProperty("result");
    }

    private static string ErrorCode(string reply) => JsonElement.Parse(reply).GetProperty("error").GetProperty("code").GetString()!;

    private void Connect() => _fakes.Connection.Set(new NativeConnection("https://otomo.example/base/", "otd_secret", "p1"));

    [Fact]
    public void The_dispatcher_knows_every_method_maui_bridge_forwards()
    {
        NativeBridgeDispatcher.Methods.ShouldBe(
        [
            "getConnection", "listProfiles", "addProfileByPairing", "switchProfile", "removeProfile", "scanQrCode",
            "notify", "setBadgeCount", "setThemeColor", "pickAndUploadFiles", "share", "openExternal", "getAppLock", "setAppLock",
            "getDesktopSettings", "setDesktopSettings", "getAppUpdate", "checkForAppUpdate", "setAppUpdateAutomatic", "applyAppUpdate",
        ], ignoreOrder: true);
    }

    [Theory]
    [InlineData("getConnection")]
    [InlineData("listProfiles")]
    [InlineData("addProfileByPairing")]
    [InlineData("switchProfile")]
    [InlineData("removeProfile")]
    [InlineData("scanQrCode")]
    [InlineData("notify")]
    [InlineData("setBadgeCount")]
    [InlineData("setThemeColor")]
    [InlineData("pickAndUploadFiles")]
    [InlineData("share")]
    [InlineData("openExternal")]
    [InlineData("getAppLock")]
    [InlineData("setAppLock")]
    [InlineData("getDesktopSettings")]
    [InlineData("setDesktopSettings")]
    [InlineData("getAppUpdate")]
    [InlineData("checkForAppUpdate")]
    [InlineData("setAppUpdateAutomatic")]
    [InlineData("applyAppUpdate")]
    public async Task Every_method_answers_with_a_result_or_a_known_error_code(string method)
    {
        var reply = JsonElement.Parse(await Call($$$"""{"method":"{{{method}}}","args":{}}"""));

        if (reply.TryGetProperty("error", out var error))
        {
            NativeBridgeErrorCodes.All.ShouldContain(error.GetProperty("code").GetString());
            error.GetProperty("code").GetString().ShouldNotBe(NativeBridgeErrorCodes.UnknownMethod);
        }
        else
        {
            reply.TryGetProperty("result", out _).ShouldBeTrue();
        }
    }

    [Fact]
    public async Task ListProfiles_returns_the_profiles_in_the_typescript_shape()
    {
        _fakes.Profiles.Saved.Add(new NativeServerProfile("local", "This computer", "http://127.0.0.1:5391", true));

        var reply = await Call("""{"method":"listProfiles"}""");

        reply.ShouldBe("""{"result":[{"id":"local","name":"This computer","baseUrl":"http://127.0.0.1:5391","isLocal":true}]}""");
    }

    [Fact]
    public async Task AddProfileByPairing_passes_the_confirmation_for_a_private_http_address()
    {
        Result(await Call("""{"method":"addProfileByPairing","args":{"url":"http://192.168.1.20:5280","code":"K7QP-M3XD","name":"NAS","allowPrivateHttp":true}}"""));

        _fakes.Profiles.Paired.ShouldBe([(new Uri("http://192.168.1.20:5280"), "K7QP-M3XD", "NAS", true)]);
    }

    [Fact]
    public async Task AddProfileByPairing_passes_checked_values_and_returns_the_profile()
    {
        var result = Result(await Call("""{"method":"addProfileByPairing","args":{"url":"https://otomo.example:8443/otomo","code":"K7QP-M3XD","name":"  Home server "}}"""));

        _fakes.Profiles.Paired.ShouldBe([(new Uri("https://otomo.example:8443/otomo"), "K7QP-M3XD", "Home server", false)]);
        result.GetProperty("id").GetString().ShouldBe("p1");
        result.GetProperty("name").GetString().ShouldBe("Home server");
        result.GetProperty("isLocal").GetBoolean().ShouldBeFalse();
    }

    [Theory]
    [InlineData("""{"url":"ftp://otomo.example","code":"K7QP-M3XD","name":"x"}""")]
    [InlineData("""{"url":"javascript:alert(1)","code":"K7QP-M3XD","name":"x"}""")]
    [InlineData("""{"url":"/relative","code":"K7QP-M3XD","name":"x"}""")]
    [InlineData("""{"url":"https://user:pw@otomo.example","code":"K7QP-M3XD","name":"x"}""")]
    [InlineData("""{"url":"https://otomo.example/?next=1","code":"K7QP-M3XD","name":"x"}""")]
    [InlineData("""{"url":"https://otomo.example/#x","code":"K7QP-M3XD","name":"x"}""")]
    [InlineData("""{"url":"https://otomo.example","code":"K7","name":"x"}""")]
    [InlineData("""{"url":"https://otomo.example","code":"K7QP M3XD","name":"x"}""")]
    [InlineData("""{"url":"https://otomo.example","code":"K7QP-M3XD","name":""}""")]
    [InlineData("""{"url":"https://otomo.example","code":"K7QP-M3XD","name":"   "}""")]
    [InlineData("""{"url":"https://otomo.example","code":"K7QP-M3XD","name":"a\nb"}""")]
    [InlineData("""{"url":"https://otomo.example","code":"K7QP-M3XD"}""")]
    [InlineData("""{"url":42,"code":"K7QP-M3XD","name":"x"}""")]
    public async Task AddProfileByPairing_refuses_bad_arguments(string args)
    {
        ErrorCode(await Call($$$"""{"method":"addProfileByPairing","args":{{{args}}}}""")).ShouldBe(NativeBridgeErrorCodes.InvalidArgument);
        _fakes.Profiles.Paired.ShouldBeEmpty();
    }

    [Fact]
    public async Task AddProfileByPairing_refuses_long_names_and_urls()
    {
        var name = new string('n', NativeBridgeTarget.MaxProfileNameLength + 1);
        ErrorCode(await Call($$$"""{"method":"addProfileByPairing","args":{"url":"https://otomo.example","code":"K7QP-M3XD","name":"{{{name}}}"}}"""))
            .ShouldBe(NativeBridgeErrorCodes.InvalidArgument);
        var url = "https://otomo.example/" + new string('p', 2048);
        ErrorCode(await Call($$$"""{"method":"addProfileByPairing","args":{"url":"{{{url}}}","code":"K7QP-M3XD","name":"x"}}"""))
            .ShouldBe(NativeBridgeErrorCodes.InvalidArgument);
    }

    [Theory]
    [InlineData("switchProfile")]
    [InlineData("removeProfile")]
    public async Task Profile_ids_are_checked_before_the_store_sees_them(string method)
    {
        Result(await Call($$$"""{"method":"{{{method}}}","args":{"profileId":"0193f1c2-7d3e-7000-8000-000000000001"}}""")).ValueKind.ShouldBe(JsonValueKind.Null);
        Result(await Call($$$"""{"method":"{{{method}}}","args":{"profileId":"local"}}""")).ValueKind.ShouldBe(JsonValueKind.Null);
        foreach (var bad in new[] { "\"\"", "\"../x\"", "\"a b\"", "42", "null", $"\"{new string('a', 65)}\"" })
        {
            ErrorCode(await Call($$$"""{"method":"{{{method}}}","args":{"profileId":{{{bad}}}}}""")).ShouldBe(NativeBridgeErrorCodes.InvalidArgument, bad);
        }
        (method == "switchProfile" ? _fakes.Profiles.Switched : _fakes.Profiles.Removed)
            .ShouldBe(["0193f1c2-7d3e-7000-8000-000000000001", "local"]);
    }

    [Fact]
    public async Task ScanQrCode_returns_the_text_or_null()
    {
        Result(await Call("""{"method":"scanQrCode"}""")).ValueKind.ShouldBe(JsonValueKind.Null);

        _fakes.Scanner.Text = "otomo://pair?url=aHR0cHM6Ly9vdG9tby5leGFtcGxl&code=K7QP-M3XD";
        Result(await Call("""{"method":"scanQrCode"}""")).GetString().ShouldBe(_fakes.Scanner.Text);

        _fakes.Scanner.Text = new string('x', NativeBridgeTarget.MaxScannedTextLength + 1);
        Result(await Call("""{"method":"scanQrCode"}""")).ValueKind.ShouldBe(JsonValueKind.Null);
    }

    [Fact]
    public async Task Desktop_platforms_have_no_qr_scanner_and_no_badge()
    {
        (await new NoQrCodeScanner().ScanAsync(Ct)).ShouldBeNull();
        await new NoAppBadge().SetCountAsync(3, Ct);
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => new NoAppBadge().SetCountAsync(-1, Ct));
    }

    [Fact]
    public async Task Notify_passes_title_body_and_route()
    {
        Result(await Call("""{"method":"notify","args":{"title":"Approval needed","body":"Shell: npm test\nin /work","route":"/inbox?agent=1"}}"""))
            .ValueKind.ShouldBe(JsonValueKind.Null);
        Result(await Call("""{"method":"notify","args":{"title":"Done"}}""")).ValueKind.ShouldBe(JsonValueKind.Null);

        _fakes.Notifications.Shown.ShouldBe(
        [
            new LocalNotification("Approval needed", "Shell: npm test\nin /work", "/inbox?agent=1"),
            new LocalNotification("Done", "", null),
        ]);
    }

    [Theory]
    [InlineData("""{"body":"x"}""")]
    [InlineData("""{"title":"","body":"x"}""")]
    [InlineData("""{"title":"a\nb","body":"x"}""")]
    [InlineData("""{"title":"x","body":"\u0007"}""")]
    [InlineData("""{"title":"x","route":"//evil.example"}""")]
    [InlineData("""{"title":"x","route":"/\\evil.example"}""")]
    [InlineData("""{"title":"x","route":"https://evil.example"}""")]
    [InlineData("""{"title":"x","route":"javascript:alert(1)"}""")]
    [InlineData("""{"title":"x","route":"inbox"}""")]
    [InlineData("""{"title":"x","route":""}""")]
    [InlineData("""{"title":"x","route":42}""")]
    [InlineData("""{"title":7}""")]
    public async Task Notify_refuses_bad_arguments(string args)
    {
        ErrorCode(await Call($$$"""{"method":"notify","args":{{{args}}}}""")).ShouldBe(NativeBridgeErrorCodes.InvalidArgument);
        _fakes.Notifications.Shown.ShouldBeEmpty();
    }

    [Fact]
    public async Task Notify_refuses_long_titles_and_bodies()
    {
        var title = new string('t', NativeBridgeTarget.MaxNotificationTitleLength + 1);
        var body = new string('b', NativeBridgeTarget.MaxNotificationBodyLength + 1);
        ErrorCode(await Call($$$"""{"method":"notify","args":{"title":"{{{title}}}"}}""")).ShouldBe(NativeBridgeErrorCodes.InvalidArgument);
        ErrorCode(await Call($$$"""{"method":"notify","args":{"title":"x","body":"{{{body}}}"}}""")).ShouldBe(NativeBridgeErrorCodes.InvalidArgument);
        _fakes.Notifications.Shown.ShouldBeEmpty();
    }

    [Fact]
    public async Task SetBadgeCount_takes_a_non_negative_integer()
    {
        Result(await Call("""{"method":"setBadgeCount","args":{"count":3}}""")).ValueKind.ShouldBe(JsonValueKind.Null);
        Result(await Call("""{"method":"setBadgeCount","args":{"count":0}}""")).ValueKind.ShouldBe(JsonValueKind.Null);
        foreach (var bad in new[] { "-1", "1.5", "\"3\"", "null", "true", "2147483648" })
        {
            ErrorCode(await Call($$$"""{"method":"setBadgeCount","args":{"count":{{{bad}}}}}""")).ShouldBe(NativeBridgeErrorCodes.InvalidArgument, bad);
        }
        ErrorCode(await Call("""{"method":"setBadgeCount","args":3}""")).ShouldBe(NativeBridgeErrorCodes.InvalidArgument);
        _fakes.Badge.Counts.ShouldBe([3, 0]);
    }

    [Fact]
    public async Task SetThemeColor_takes_a_lowercase_hex_color_and_whether_it_is_dark()
    {
        Result(await Call("""{"method":"setThemeColor","args":{"color":"#0b1d2a","dark":true}}""")).ValueKind.ShouldBe(JsonValueKind.Null);
        foreach (var bad in new[] { "\"red\"", "\"#0B1D2A\"", "\"#0b1d2\"", "\"0b1d2a0\"", "\"#0b1d2a;\"", "null", "7" })
        {
            ErrorCode(await Call($$$"""{"method":"setThemeColor","args":{"color":{{{bad}}},"dark":false}}""")).ShouldBe(NativeBridgeErrorCodes.InvalidArgument, bad);
        }
        ErrorCode(await Call("""{"method":"setThemeColor","args":{"color":"#ffffff"}}""")).ShouldBe(NativeBridgeErrorCodes.InvalidArgument);
        _fakes.ThemeColor.Colors.ShouldBe([new ThemeColor(0x0b, 0x1d, 0x2a, true)]);
    }

    [Fact]
    public async Task PickAndUploadFiles_needs_an_active_connection_before_any_dialog()
    {
        ErrorCode(await Call("""{"method":"pickAndUploadFiles","args":{"multiple":true}}""")).ShouldBe(NativeBridgeErrorCodes.NotConnected);
        _fakes.Picker.Requests.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"multiple":"yes"}""")]
    [InlineData("""{"multiple":null}""")]
    [InlineData("""{"multiple":true,"accept":"image/*"}""")]
    [InlineData("""{"multiple":true,"accept":[null]}""")]
    [InlineData("""{"multiple":true,"accept":[""]}""")]
    [InlineData("""{"multiple":true,"accept":["pdf"]}""")]
    [InlineData("""{"multiple":true,"accept":["<script>"]}""")]
    [InlineData("""{"multiple":true,"accept":["image/*,text/plain"]}""")]
    [InlineData("""{"multiple":true,"accept":["*/*"]}""")]
    [InlineData("""{"multiple":true,"accept":[".p df"]}""")]
    public async Task PickAndUploadFiles_refuses_bad_arguments(string args)
    {
        Connect();

        ErrorCode(await Call($$$"""{"method":"pickAndUploadFiles","args":{{{args}}}}""")).ShouldBe(NativeBridgeErrorCodes.InvalidArgument);
        _fakes.Picker.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task PickAndUploadFiles_refuses_more_than_fifty_accept_entries()
    {
        Connect();
        var accept = string.Join(",", Enumerable.Repeat("\".txt\"", NativeBridgeTarget.MaxAcceptEntries + 1));

        ErrorCode(await Call($$$"""{"method":"pickAndUploadFiles","args":{"multiple":true,"accept":[{{{accept}}}]}}""")).ShouldBe(NativeBridgeErrorCodes.InvalidArgument);
    }

    [Fact]
    public async Task PickAndUploadFiles_uploads_each_picked_file_to_the_active_server()
    {
        Connect();
        _fakes.Picker.Add("notes.md", "# Notes");
        _fakes.Picker.Add("photo.PNG", "png bytes");
        _fakes.Picker.Add("data.bin", "raw", "application/x-custom");

        var result = Result(await Call("""{"method":"pickAndUploadFiles","args":{"multiple":true,"accept":["image/*",".md","text/markdown"]}}"""));

        _fakes.Picker.Requests.Single().Multiple.ShouldBeTrue();
        _fakes.Picker.Requests.Single().Accept.ShouldBe(["image/*", ".md", "text/markdown"]);
        _fakes.Server.Uploads.Select(u => (u.Url.ToString(), u.Authorization, u.Client, u.FileName, u.ContentType, u.Content, u.Origin)).ShouldBe(
        [
            ("https://otomo.example/base/api/files", "Bearer otd_secret", "linux", "notes.md", "text/markdown", "# Notes", "ChatUpload"),
            ("https://otomo.example/base/api/files", "Bearer otd_secret", "linux", "photo.PNG", "image/png", "png bytes", "ChatUpload"),
            ("https://otomo.example/base/api/files", "Bearer otd_secret", "linux", "data.bin", "application/x-custom", "raw", "ChatUpload"),
        ]);
        result.GetArrayLength().ShouldBe(3);
        var first = result[0];
        first.GetProperty("fileName").GetString().ShouldBe("notes.md");
        first.GetProperty("mimeType").GetString().ShouldBe("text/markdown");
        first.GetProperty("sizeBytes").GetInt64().ShouldBe(7);
        first.GetProperty("origin").GetString().ShouldBe("ChatUpload");
        first.GetProperty("createdAt").GetString().ShouldBe("2026-12-15T10:00:00+00:00");
        Guid.Parse(first.GetProperty("id").GetString()!).ShouldNotBe(Guid.Empty);
    }

    [Fact]
    public async Task PickAndUploadFiles_without_multiple_uploads_one_file_and_a_dismissed_dialog_none()
    {
        Connect();
        Result(await Call("""{"method":"pickAndUploadFiles","args":{"multiple":false}}""")).GetArrayLength().ShouldBe(0);

        _fakes.Picker.Add("a.txt", "a");
        _fakes.Picker.Add("b.txt", "b");
        Result(await Call("""{"method":"pickAndUploadFiles","args":{"multiple":false,"accept":null}}""")).GetArrayLength().ShouldBe(1);

        _fakes.Server.Uploads.Select(u => u.FileName).ShouldBe(["a.txt"]);
        _fakes.Picker.Requests.Select(r => r.Multiple).ShouldBe([false, false]);
    }

    [Fact]
    public async Task A_refused_upload_answers_upload_failed_with_the_servers_error_code_only()
    {
        Connect();
        _fakes.Picker.Add("big.zip", "zip");
        _fakes.Server.Respond = _ => new HttpResponseMessage(HttpStatusCode.RequestEntityTooLarge)
        {
            Content = new StringContent("""{"title":"Too large","detail":"Files can be at most 1 MB. otd_leak","errorCode":"file_too_large"}""",
                System.Text.Encoding.UTF8, "application/problem+json"),
        };

        var reply = await Call("""{"method":"pickAndUploadFiles","args":{"multiple":true}}""");

        ErrorCode(reply).ShouldBe(NativeBridgeErrorCodes.UploadFailed);
        reply.ShouldContain("file_too_large");
        reply.ShouldContain("413");
        reply.ShouldNotContain("otd_");
    }

    [Theory]
    [InlineData(HttpStatusCode.Found)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.OK)]
    public async Task Redirects_errors_and_answers_without_a_file_are_upload_failures(HttpStatusCode status)
    {
        Connect();
        _fakes.Picker.Add("a.txt", "a");
        _fakes.Server.Respond = _ => new HttpResponseMessage(status)
        {
            Content = new StringContent(status == HttpStatusCode.OK ? """{"id":"not a guid"}""" : "<html>nope</html>"),
            Headers = { Location = new Uri("https://elsewhere.example/api/files") },
        };

        ErrorCode(await Call("""{"method":"pickAndUploadFiles","args":{"multiple":true}}""")).ShouldBe(NativeBridgeErrorCodes.UploadFailed);
    }

    [Fact]
    public async Task An_unreachable_server_is_an_upload_failure()
    {
        Connect();
        _fakes.Picker.Add("a.txt", "a");
        _fakes.Server.Respond = _ => throw new HttpRequestException(HttpRequestError.ConnectionError, "refused https://otomo.example otd_secret");

        var reply = await Call("""{"method":"pickAndUploadFiles","args":{"multiple":true}}""");

        ErrorCode(reply).ShouldBe(NativeBridgeErrorCodes.UploadFailed);
        reply.ShouldNotContain("otd_secret");
    }

    [Fact]
    public void The_upload_url_keeps_the_base_path_and_drops_query_and_fragment()
    {
        Files.ServerFileUploader.FilesUrl("http://127.0.0.1:5391").ToString().ShouldBe("http://127.0.0.1:5391/api/files");
        Files.ServerFileUploader.FilesUrl("https://otomo.example/base/").ToString().ShouldBe("https://otomo.example/base/api/files");
        Files.ServerFileUploader.FilesUrl("https://otomo.example/base?x=1#y").ToString().ShouldBe("https://otomo.example/base/api/files");
    }

    [Fact]
    public async Task The_embedded_connection_without_a_profile_token_still_sends_the_client_header()
    {
        _fakes.Connection.Set(new NativeConnection("http://127.0.0.1:5391", null, "local"));
        _fakes.Picker.Add("a.txt", "a");

        Result(await Call("""{"method":"pickAndUploadFiles","args":{"multiple":true}}""")).GetArrayLength().ShouldBe(1);

        _fakes.Server.Uploads.Single().Authorization.ShouldBeNull();
        _fakes.Server.Uploads.Single().Client.ShouldBe("linux");
    }

    [Fact]
    public async Task Share_passes_checked_content()
    {
        Connect();
        var fileId = Guid.CreateVersion7();

        Result(await Call("""{"method":"share","args":{"title":"Report","text":"See\nthis","url":"https://otomo.example/x"}}""")).ValueKind.ShouldBe(JsonValueKind.Null);
        Result(await Call($$$"""{"method":"share","args":{"fileId":"{{{fileId}}}"}}""")).ValueKind.ShouldBe(JsonValueKind.Null);

        _fakes.Share.Shared.Count.ShouldBe(2);
        _fakes.Share.Shared[0].ShouldBe(new ShareContent("Report", "See\nthis", new Uri("https://otomo.example/x"), null));
        // A file is downloaded from the active server with its token and shared as a file (D42), never as a link.
        var shared = _fakes.Share.Shared[1];
        shared.Url.ShouldBeNull();
        shared.File.ShouldNotBeNull();
        shared.File.FileName.ShouldBe(BridgeFakes.FakeServer.DownloadName);
        shared.File.ContentType.ShouldBe("application/pdf");
        (await File.ReadAllTextAsync(shared.File.Path, Ct)).ShouldBe(BridgeFakes.FakeServer.DownloadContent);
        var download = _fakes.Server.Downloads.Single();
        download.Url.ToString().ShouldBe($"https://otomo.example/base/api/files/{fileId}?download=true");
        download.Authorization.ShouldBe("Bearer otd_secret");
        download.Client.ShouldBe("linux");
    }

    [Fact]
    public async Task Share_of_a_missing_file_answers_not_found_and_opens_no_sheet()
    {
        Connect();
        _fakes.Server.Respond = _ => new HttpResponseMessage(System.Net.HttpStatusCode.NotFound)
        {
            Content = new StringContent("""{"errorCode":"not_found","detail":"otd_secret"}""", System.Text.Encoding.UTF8, "application/problem+json"),
        };

        var answer = await Call($$$"""{"method":"share","args":{"fileId":"{{{Guid.CreateVersion7()}}}"}}""");

        ErrorCode(answer).ShouldBe(NativeBridgeErrorCodes.NotFound);
        answer.ShouldNotContain("otd_secret");
        _fakes.Share.Shared.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"title":null,"text":null}""")]
    [InlineData("""{"url":"javascript:alert(1)"}""")]
    [InlineData("""{"url":"mailto:a@example.com"}""")]
    [InlineData("""{"url":"/relative"}""")]
    [InlineData("""{"title":"a\nb"}""")]
    [InlineData("""{"title":""}""")]
    [InlineData("""{"text":"\u0000"}""")]
    [InlineData("""{"fileId":"x"}""")]
    [InlineData("""{"fileId":"00000000-0000-0000-0000-000000000000"}""")]
    [InlineData("""{"fileId":42}""")]
    public async Task Share_refuses_bad_arguments(string args)
    {
        Connect();

        ErrorCode(await Call($$$"""{"method":"share","args":{{{args}}}}""")).ShouldBe(NativeBridgeErrorCodes.InvalidArgument);
        _fakes.Share.Shared.ShouldBeEmpty();
    }

    [Fact]
    public async Task Share_refuses_long_text_and_needs_a_connection_for_a_file()
    {
        var text = new string('t', NativeBridgeTarget.MaxShareTextLength + 1);
        ErrorCode(await Call($$$"""{"method":"share","args":{"text":"{{{text}}}"}}""")).ShouldBe(NativeBridgeErrorCodes.InvalidArgument);
        ErrorCode(await Call($$$"""{"method":"share","args":{"fileId":"{{{Guid.CreateVersion7()}}}"}}""")).ShouldBe(NativeBridgeErrorCodes.NotConnected);
        Result(await Call("""{"method":"share","args":{"text":"no connection needed"}}""")).ValueKind.ShouldBe(JsonValueKind.Null);
        _fakes.Share.Shared.Count.ShouldBe(1);
    }

    [Fact]
    public async Task The_stand_ins_answer_like_a_platform_that_does_nothing()
    {
        await new LocalNotificationsStub(NullLogger<LocalNotificationsStub>.Instance).ShowAsync(new LocalNotification("t", "b", "/inbox"), Ct);
        await new NoAppBadge().SetCountAsync(3, Ct);
    }

    [Fact]
    public async Task GetAppLock_reports_whether_the_device_can_lock_and_whether_it_does()
    {
        Result(await Call("""{"method":"getAppLock"}""")).GetRawText().ShouldBe("""{"available":true,"enabled":false}""");
        _fakes.Authenticator.Available = false;
        Result(await Call("""{"method":"getAppLock"}""")).GetRawText().ShouldBe("""{"available":false,"enabled":false}""");
    }

    [Fact]
    public async Task SetAppLock_asks_for_the_credential_and_answers_cancelled_or_unsupported()
    {
        Result(await Call("""{"method":"setAppLock","args":{"enabled":true}}""")).ValueKind.ShouldBe(JsonValueKind.Null);
        _fakes.Preferences.Values[Lifecycle.AppLock.EnabledKey].ShouldBe("true");
        _fakes.Authenticator.Prompts.ShouldBe(["Turn on the app lock"]);

        _fakes.Authenticator.Answers.Enqueue(DeviceAuthenticationResult.Cancelled);
        ErrorCode(await Call("""{"method":"setAppLock","args":{"enabled":false}}""")).ShouldBe(NativeBridgeErrorCodes.Cancelled);
        _fakes.Preferences.Values.ShouldContainKey(Lifecycle.AppLock.EnabledKey);

        await _fakes.AppLock.SetEnabledAsync(false, Ct);
        _fakes.Authenticator.Available = false;
        ErrorCode(await Call("""{"method":"setAppLock","args":{"enabled":true}}""")).ShouldBe(NativeBridgeErrorCodes.Unsupported);
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"enabled":"true"}""")]
    [InlineData("""{"enabled":1}""")]
    public async Task SetAppLock_needs_a_boolean(string args)
    {
        ErrorCode(await Call($$$"""{"method":"setAppLock","args":{{{args}}}}""")).ShouldBe(NativeBridgeErrorCodes.InvalidArgument);
        _fakes.Authenticator.Prompts.ShouldBeEmpty();
    }

    [Fact]
    public async Task While_locked_calls_that_act_answer_locked_and_reading_calls_go_on()
    {
        Connect();
        await _fakes.AppLock.SetEnabledAsync(true, Ct);
        _fakes.AppLock.OnBackground();
        _fakes.Time.Advance(TimeSpan.FromMinutes(6));
        await _fakes.AppLock.OnForegroundAsync(Ct);
        _fakes.AppLock.State.ShouldBe(Lifecycle.AppLockState.Locked);

        foreach (var method in NativeBridgeDispatcher.RefusedWhileLocked)
        {
            ErrorCode(await Call($$$"""{"method":"{{{method}}}","args":{"url":"https://otomo.example","enabled":false}}""")).ShouldBe(NativeBridgeErrorCodes.Locked, method);
        }
        _fakes.Launcher.Opened.ShouldBeEmpty();
        _fakes.Preferences.Values.ShouldContainKey(Lifecycle.AppLock.EnabledKey);
        Result(await Call("""{"method":"getConnection"}""")).GetProperty("token").GetString().ShouldBe("otd_secret");
        Result(await Call("""{"method":"listProfiles"}"""));
        Result(await Call("""{"method":"notify","args":{"title":"t","body":"b"}}"""));
        Result(await Call("""{"method":"setBadgeCount","args":{"count":2}}"""));
        Result(await Call("""{"method":"getAppLock"}""")).GetProperty("enabled").GetBoolean().ShouldBeTrue();
        ErrorCode(await Call("""{"method":"nope"}""")).ShouldBe(NativeBridgeErrorCodes.UnknownMethod);

        await _fakes.AppLock.UnlockAsync(automatic: false, Ct);
        Result(await Call("""{"method":"openExternal","args":{"url":"https://otomo.example"}}"""));
        _fakes.Launcher.Opened.Count.ShouldBe(1);
    }

    [Fact]
    public async Task GetDesktopSettings_returns_the_typescript_shape()
    {
        var reply = await Call("""{"method":"getDesktopSettings"}""");

        reply.ShouldBe("""{"result":{"available":true,"keepServerRunning":false,"allowOtherDevices":false,"port":5280,"publicBaseUrl":null,"sharing":"off","addresses":[{"kind":"lan","address":"192.168.1.10","interfaceName":"wlan0"}]}}""");
    }

    [Fact]
    public async Task SetDesktopSettings_passes_checked_values_and_returns_the_new_state()
    {
        var result = Result(await Call("""{"method":"setDesktopSettings","args":{"keepServerRunning":true,"allowOtherDevices":true,"port":5281,"publicBaseUrl":"http://192.168.1.10:5281"}}"""));

        _fakes.DesktopSettings.Set.ShouldBe([new EmbeddedServer.DesktopSettings(true, true, 5281, "http://192.168.1.10:5281")]);
        result.GetProperty("sharing").GetString().ShouldBe("on");
        Result(await Call("""{"method":"setDesktopSettings","args":{"keepServerRunning":false,"allowOtherDevices":false,"port":5280,"publicBaseUrl":null}}"""));
        _fakes.DesktopSettings.Set[^1].ShouldBe(EmbeddedServer.DesktopSettings.Default);
    }

    [Theory]
    [InlineData("""{"allowOtherDevices":false,"port":5280}""")]
    [InlineData("""{"keepServerRunning":false,"port":5280}""")]
    [InlineData("""{"keepServerRunning":false,"allowOtherDevices":false}""")]
    [InlineData("""{"keepServerRunning":false,"allowOtherDevices":false,"port":80}""")]
    [InlineData("""{"keepServerRunning":false,"allowOtherDevices":false,"port":65536}""")]
    [InlineData("""{"keepServerRunning":false,"allowOtherDevices":false,"port":5280.5}""")]
    [InlineData("""{"keepServerRunning":"yes","allowOtherDevices":false,"port":5280}""")]
    [InlineData("""{"keepServerRunning":false,"allowOtherDevices":false,"port":5280,"publicBaseUrl":"file:///etc"}""")]
    [InlineData("""{"keepServerRunning":false,"allowOtherDevices":false,"port":5280,"publicBaseUrl":"http://u:p@10.0.0.1:5280"}""")]
    [InlineData("""{"keepServerRunning":false,"allowOtherDevices":false,"port":5280,"publicBaseUrl":"https://h.example/?a=1"}""")]
    [InlineData("""{"keepServerRunning":false,"allowOtherDevices":false,"port":5280,"publicBaseUrl":"https://h.example/#x"}""")]
    public async Task SetDesktopSettings_refuses_bad_arguments(string args)
    {
        ErrorCode(await Call($$"""{"method":"setDesktopSettings","args":{{args}}}""")).ShouldBe(NativeBridgeErrorCodes.InvalidArgument);
        _fakes.DesktopSettings.Set.ShouldBeEmpty();
    }

    [Fact]
    public async Task GetAppUpdate_returns_the_typescript_shape_and_mobile_has_none()
    {
        var reply = await Call("""{"method":"getAppUpdate"}""");

        reply.ShouldStartWith("""{"result":{"support":"unavailable","currentVersion":""");
        reply.ShouldEndWith(""","automatic":false,"status":"idle","availableVersion":null,"progress":null,"checkedAt":null,"releaseUrl":null,"releaseNotes":null}}""");
        ErrorCode(await Call("""{"method":"checkForAppUpdate"}""")).ShouldBe(NativeBridgeErrorCodes.Unsupported);
        ErrorCode(await Call("""{"method":"applyAppUpdate"}""")).ShouldBe(NativeBridgeErrorCodes.Unsupported);
        ErrorCode(await Call("""{"method":"setAppUpdateAutomatic","args":{"enabled":true}}""")).ShouldBe(NativeBridgeErrorCodes.Unsupported);
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"enabled":"yes"}""")]
    public async Task SetAppUpdateAutomatic_refuses_bad_arguments(string args) =>
        ErrorCode(await Call($$"""{"method":"setAppUpdateAutomatic","args":{{args}}}""")).ShouldBe(NativeBridgeErrorCodes.InvalidArgument);

    [Fact]
    public void Installing_an_update_is_refused_while_locked_and_reading_its_state_is_not()
    {
        NativeBridgeDispatcher.RefusedWhileLocked.ShouldContain("applyAppUpdate");
        NativeBridgeDispatcher.RefusedWhileLocked.ShouldNotContain("getAppUpdate");
    }

    [Fact]
    public void The_methods_refused_while_locked_are_bridge_methods()
    {
        NativeBridgeDispatcher.RefusedWhileLocked.ShouldBeSubsetOf(NativeBridgeDispatcher.Methods);
        NativeBridgeDispatcher.RefusedWhileLocked.ShouldNotContain("getConnection");
        NativeBridgeDispatcher.RefusedWhileLocked.ShouldNotContain("notify");
    }

    [Fact]
    public void Error_codes_are_unique_snake_case()
    {
        NativeBridgeErrorCodes.All.Distinct().Count().ShouldBe(NativeBridgeErrorCodes.All.Count);
        NativeBridgeErrorCodes.All.ShouldAllBe(c => System.Text.RegularExpressions.Regex.IsMatch(c, "^[a-z]+(_[a-z]+)*$"));
    }
}
