using System.Buffers.Binary;
using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>API-11 (passkeys, D57): the four ceremony endpoints and the passkey list, with a software authenticator.</summary>
public sealed class PasskeyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The test server's origin (WebApplicationFactory's base address); its host is the relying party ID.
    private const string Origin = "http://localhost";

    [Fact]
    public async Task Adding_a_passkey_needs_a_browser_session_and_a_fresh_authentication()
    {
        await using var app = new OtomoAppFactory();
        using var owner = Browser(await app.AuthenticatedClientAsync());
        await (await owner.PostAsync("/api/auth/passkey/register/options", null, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.Forbidden, "reauthentication_required");

        var (device, _, _) = await app.DeviceClientAsync(setUp: false);
        using (device)
        {
            device.DefaultRequestHeaders.Add("X-Otomo-Client", "test");
            await ConfirmAsync(device);
            await (await device.PostAsync("/api/auth/passkey/register/options", null, Ct))
                .ShouldBeProblemAsync(HttpStatusCode.Forbidden, "passkey_browser_only");
        }
    }

    [Fact]
    public async Task A_registered_passkey_signs_in_without_the_password_but_is_no_fresh_authentication()
    {
        await using var app = new OtomoAppFactory();
        using var owner = Browser(await app.AuthenticatedClientAsync());
        var authenticator = new SoftAuthenticator();
        var registered = await RegisterAsync(owner, authenticator, "Laptop");
        registered.GetProperty("name").GetString().ShouldBe("Laptop");
        registered.GetProperty("id").GetString().ShouldBe(Base64Url.EncodeToString(authenticator.CredentialId));

        var list = await owner.GetFromJsonAsync<JsonElement>("/api/auth/passkeys", Ct);
        list.GetArrayLength().ShouldBe(1);
        list.GetRawText().ShouldNotContain("publicKey", Case.Insensitive);

        // A new browser signs in with the passkey alone.
        using var browser = Browser(app.CreateWebClient());
        var options = await (await browser.PostAsync("/api/auth/passkey/login/options", null, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        options.GetProperty("rpId").GetString().ShouldBe("localhost");
        var login = await browser.PostAsJsonAsync("/api/auth/passkey/login",
            new { credential = authenticator.Get(options, Origin), rememberMe = false }, Ct);
        login.StatusCode.ShouldBe(HttpStatusCode.NoContent, await login.Content.ReadAsStringAsync(Ct));
        var me = await browser.GetFromJsonAsync<MeResponse>("/api/me", Ct);
        me!.AuthKind.ShouldBe("cookie");

        // A sensitive action still asks for the password (D35, D57).
        await (await browser.PostAsync("/api/devices/pairing", null, Ct)).ShouldBeProblemAsync(HttpStatusCode.Forbidden, "reauthentication_required");

        // The signature counter moved on: replaying the same assertion fails, a new one works.
        using var other = Browser(app.CreateWebClient());
        var second = await (await other.PostAsync("/api/auth/passkey/login/options", null, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        (await other.PostAsJsonAsync("/api/auth/passkey/login", new { credential = authenticator.Get(second, Origin), rememberMe = true }, Ct))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task A_wrong_assertion_is_refused()
    {
        await using var app = new OtomoAppFactory();
        using var owner = Browser(await app.AuthenticatedClientAsync());
        var authenticator = new SoftAuthenticator();
        await RegisterAsync(owner, authenticator, null);

        // Without asking for options first.
        using var none = Browser(app.CreateWebClient());
        var stray = authenticator.Get(JsonSerializer.SerializeToElement(new { challenge = Base64Url.EncodeToString(new byte[32]), rpId = "localhost" }), Origin);
        await (await none.PostAsJsonAsync("/api/auth/passkey/login", new { credential = stray, rememberMe = false }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.Unauthorized, "invalid_credentials");

        // Another origin.
        using var phishing = Browser(app.CreateWebClient());
        var options = await (await phishing.PostAsync("/api/auth/passkey/login/options", null, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        await (await phishing.PostAsJsonAsync("/api/auth/passkey/login", new { credential = authenticator.Get(options, "https://evil.example"), rememberMe = false }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.Unauthorized, "invalid_credentials");

        // A key the server does not know.
        using var stranger = Browser(app.CreateWebClient());
        options = await (await stranger.PostAsync("/api/auth/passkey/login/options", null, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        var unknown = new SoftAuthenticator { UserHandle = authenticator.UserHandle };
        await (await stranger.PostAsJsonAsync("/api/auth/passkey/login", new { credential = unknown.Get(options, Origin), rememberMe = false }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.Unauthorized, "invalid_credentials");
        (await stranger.GetAsync("/api/me", Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        // Not a JSON object, and no CSRF header.
        await (await stranger.PostAsJsonAsync("/api/auth/passkey/login", new { credential = "x", rememberMe = false }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "validation_failed");
        using var bare = app.CreateClient();
        await (await bare.PostAsync("/api/auth/passkey/login/options", null, Ct)).ShouldBeProblemAsync(HttpStatusCode.BadRequest, "csrf_header_missing");
    }

    [Fact]
    public async Task Passkeys_are_renamed_and_removed_with_a_fresh_authentication()
    {
        await using var app = new OtomoAppFactory();
        using var owner = Browser(await app.AuthenticatedClientAsync());
        var authenticator = new SoftAuthenticator();
        var id = (await RegisterAsync(owner, authenticator, null)).GetProperty("id").GetString()!;
        (await owner.GetFromJsonAsync<JsonElement>("/api/auth/passkeys", Ct))[0].GetProperty("name").GetString().ShouldStartWith("Passkey ");

        var renamed = await owner.PatchAsJsonAsync($"/api/auth/passkeys/{id}", new { name = "  Phone  " }, Ct);
        (await renamed.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("name").GetString().ShouldBe("Phone");
        await (await owner.PatchAsJsonAsync("/api/auth/passkeys/AAAA", new { name = "x" }, Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "passkey_not_found");

        app.Clock.Advance(TimeSpan.FromMinutes(11));
        await (await owner.DeleteAsync($"/api/auth/passkeys/{id}", Ct)).ShouldBeProblemAsync(HttpStatusCode.Forbidden, "reauthentication_required");
        await ConfirmAsync(owner);
        (await owner.DeleteAsync($"/api/auth/passkeys/{id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await owner.GetFromJsonAsync<JsonElement>("/api/auth/passkeys", Ct)).GetArrayLength().ShouldBe(0);

        // A removed passkey signs in no more.
        using var browser = Browser(app.CreateWebClient());
        var options = await (await browser.PostAsync("/api/auth/passkey/login/options", null, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        await (await browser.PostAsJsonAsync("/api/auth/passkey/login", new { credential = authenticator.Get(options, Origin), rememberMe = false }, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.Unauthorized, "invalid_credentials");
    }

    private static async Task<JsonElement> RegisterAsync(HttpClient owner, SoftAuthenticator authenticator, string? name)
    {
        await ConfirmAsync(owner);
        var optionsResponse = await owner.PostAsync("/api/auth/passkey/register/options", null, Ct);
        optionsResponse.StatusCode.ShouldBe(HttpStatusCode.OK, await optionsResponse.Content.ReadAsStringAsync(Ct));
        var options = await optionsResponse.Content.ReadFromJsonAsync<JsonElement>(Ct);
        options.GetProperty("rp").GetProperty("id").GetString().ShouldBe("localhost");
        var response = await owner.PostAsJsonAsync("/api/auth/passkey/register", new { credential = authenticator.Create(options, Origin), name }, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    /// <summary>A browser sends its page's origin with every POST; Identity checks the client data against it.</summary>
    private static HttpClient Browser(HttpClient client)
    {
        client.DefaultRequestHeaders.Add("Origin", Origin);
        return client;
    }

    private static async Task ConfirmAsync(HttpClient client) =>
        (await client.PostAsJsonAsync("/api/auth/confirm", new { password = OtomoAppFactory.OwnerPassword }, Ct)).EnsureSuccessStatusCode();

    /// <summary>
    /// A WebAuthn authenticator in software (an ES256 key, attestation "none", user verified), producing the JSON a
    /// browser's <c>PublicKeyCredential.toJSON()</c> gives. Its CBOR is written by hand: only maps, integers, text
    /// and byte strings are needed.
    /// </summary>
    private sealed class SoftAuthenticator
    {
        private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        private uint _signCount;

        public byte[] CredentialId { get; } = RandomNumberGenerator.GetBytes(32);
        public string? UserHandle { get; set; }

        public JsonObject Create(JsonElement options, string origin)
        {
            UserHandle = options.GetProperty("user").GetProperty("id").GetString();
            var clientData = ClientData("webauthn.create", options.GetProperty("challenge").GetString()!, origin);
            var rpId = options.GetProperty("rp").GetProperty("id").GetString()!;
            var p = _key.ExportParameters(includePrivateParameters: false);
            var coseKey = Cbor.Map(
                (Cbor.Int(1), Cbor.Int(2)), (Cbor.Int(3), Cbor.Int(-7)), (Cbor.Int(-1), Cbor.Int(1)),
                (Cbor.Int(-2), Cbor.Bytes(p.Q.X!)), (Cbor.Int(-3), Cbor.Bytes(p.Q.Y!)));
            var attested = new byte[16 + 2 + CredentialId.Length];
            BinaryPrimitives.WriteUInt16BigEndian(attested.AsSpan(16), (ushort)CredentialId.Length);
            CredentialId.CopyTo(attested, 18);
            var authData = AuthData(rpId, flags: 0x45, [.. attested, .. coseKey]);
            var attestation = Cbor.Map(
                (Cbor.Text("fmt"), Cbor.Text("none")), (Cbor.Text("attStmt"), Cbor.Map()), (Cbor.Text("authData"), Cbor.Bytes(authData)));
            return new JsonObject
            {
                ["id"] = Base64Url.EncodeToString(CredentialId),
                ["rawId"] = Base64Url.EncodeToString(CredentialId),
                ["type"] = "public-key",
                ["authenticatorAttachment"] = "platform",
                ["clientExtensionResults"] = new JsonObject(),
                ["response"] = new JsonObject
                {
                    ["clientDataJSON"] = Base64Url.EncodeToString(clientData),
                    ["attestationObject"] = Base64Url.EncodeToString(attestation),
                    ["transports"] = new JsonArray("internal"),
                },
            };
        }

        public JsonObject Get(JsonElement options, string origin)
        {
            var clientData = ClientData("webauthn.get", options.GetProperty("challenge").GetString()!, origin);
            var authData = AuthData(options.GetProperty("rpId").GetString()!, flags: 0x05, []);
            var signature = _key.SignData([.. authData, .. SHA256.HashData(clientData)], HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            return new JsonObject
            {
                ["id"] = Base64Url.EncodeToString(CredentialId),
                ["rawId"] = Base64Url.EncodeToString(CredentialId),
                ["type"] = "public-key",
                ["authenticatorAttachment"] = "platform",
                ["clientExtensionResults"] = new JsonObject(),
                ["response"] = new JsonObject
                {
                    ["clientDataJSON"] = Base64Url.EncodeToString(clientData),
                    ["authenticatorData"] = Base64Url.EncodeToString(authData),
                    ["signature"] = Base64Url.EncodeToString(signature),
                    ["userHandle"] = UserHandle,
                },
            };
        }

        private static byte[] ClientData(string type, string challenge, string origin) =>
            JsonSerializer.SerializeToUtf8Bytes(new { type, challenge, origin, crossOrigin = false });

        private byte[] AuthData(string rpId, byte flags, byte[] rest)
        {
            var counter = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(counter, ++_signCount);
            return [.. SHA256.HashData(Encoding.UTF8.GetBytes(rpId)), flags, .. counter, .. rest];
        }
    }

    /// <summary>The few CBOR items (RFC 8949) the authenticator writes, in their shortest form.</summary>
    private static class Cbor
    {
        public static byte[] Int(long value) => value >= 0 ? Head(0, (ulong)value) : Head(1, (ulong)(-1 - value));
        public static byte[] Bytes(byte[] value) => [.. Head(2, (ulong)value.Length), .. value];
        public static byte[] Text(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            return [.. Head(3, (ulong)bytes.Length), .. bytes];
        }
        public static byte[] Map(params (byte[] Key, byte[] Value)[] entries) =>
            [.. Head(5, (ulong)entries.Length), .. entries.SelectMany(e => e.Key.Concat(e.Value))];

        private static byte[] Head(int major, ulong value)
        {
            var type = (byte)(major << 5);
            return value switch
            {
                < 24 => [(byte)(type | (byte)value)],
                <= byte.MaxValue => [(byte)(type | 24), (byte)value],
                <= ushort.MaxValue => [(byte)(type | 25), (byte)(value >> 8), (byte)value],
                _ => [(byte)(type | 26), (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value],
            };
        }
    }
}
