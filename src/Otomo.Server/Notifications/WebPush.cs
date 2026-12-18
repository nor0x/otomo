using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Persistence;

namespace Otomo.Server.Notifications;

/// <summary>A VAPID key pair (P-256): <see cref="PublicKey"/> is the uncompressed point, base64url.</summary>
public sealed record VapidKeys(string PublicKey, string PrivateKey);

/// <summary>An encrypted Web Push message: the body and the headers that go with it.</summary>
public sealed record WebPushMessage(byte[] Body, string Authorization);

/// <summary>
/// Web Push without a library: VAPID (RFC 8292) and <c>aes128gcm</c> message encryption (RFC 8291, RFC 8188), built on
/// the platform's P-256, HKDF and AES-GCM.
/// </summary>
public static class WebPushCrypto
{
    public const int RecordSize = 4096;

    public static VapidKeys GenerateKeys()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var p = key.ExportParameters(includePrivateParameters: true);
        return new VapidKeys(Base64Url.EncodeToString(Uncompressed(p.Q)), Base64Url.EncodeToString(p.D!));
    }

    /// <summary>Encrypts <paramref name="payload"/> for a subscription and signs the VAPID token for its push service.</summary>
    public static WebPushMessage Encrypt(
        VapidKeys vapid, string subject, Uri endpoint, string p256dh, string auth, byte[] payload, DateTimeOffset now, byte[]? salt = null)
    {
        ArgumentNullException.ThrowIfNull(vapid);
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(payload);
        var uaPublic = Base64Url.DecodeFromChars(p256dh);
        var authSecret = Base64Url.DecodeFromChars(auth);
        if (uaPublic.Length != 65 || uaPublic[0] != 0x04 || authSecret.Length < 16)
        {
            throw OtomoException.Validation("invalid_subscription", "The push subscription keys are not valid.");
        }
        salt ??= RandomNumberGenerator.GetBytes(16);

        using var ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var asPublic = Uncompressed(ephemeral.ExportParameters(false).Q);
        using var ua = ECDiffieHellman.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = Point(uaPublic) });
        var ecdhSecret = ephemeral.DeriveRawSecretAgreement(ua.PublicKey);

        var (cek, nonce) = DeriveKeys(ecdhSecret, authSecret, uaPublic, asPublic, salt);
        var plain = new byte[payload.Length + 1];
        payload.CopyTo(plain, 0);
        plain[^1] = 0x02; // last record, no padding
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(cek, 16))
        {
            aes.Encrypt(nonce, plain, cipher, tag);
        }

        var body = new byte[16 + 4 + 1 + asPublic.Length + cipher.Length + tag.Length];
        salt.CopyTo(body, 0);
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(16), RecordSize);
        body[20] = (byte)asPublic.Length;
        asPublic.CopyTo(body, 21);
        cipher.CopyTo(body, 21 + asPublic.Length);
        tag.CopyTo(body, 21 + asPublic.Length + cipher.Length);
        return new WebPushMessage(body, $"vapid t={VapidToken(vapid, subject, endpoint, now)}, k={vapid.PublicKey}");
    }

    /// <summary>The content key and nonce (RFC 8291 §3.4, RFC 8188 §2.2).</summary>
    public static (byte[] Cek, byte[] Nonce) DeriveKeys(byte[] ecdhSecret, byte[] authSecret, byte[] uaPublic, byte[] asPublic, byte[] salt)
    {
        var prkKey = HKDF.Extract(HashAlgorithmName.SHA256, ecdhSecret, authSecret);
        var keyInfo = Concat(Encoding.ASCII.GetBytes("WebPush: info\0"), uaPublic, asPublic);
        var ikm = HKDF.Expand(HashAlgorithmName.SHA256, prkKey, 32, keyInfo);
        var prk = HKDF.Extract(HashAlgorithmName.SHA256, ikm, salt);
        var cek = HKDF.Expand(HashAlgorithmName.SHA256, prk, 16, Encoding.ASCII.GetBytes("Content-Encoding: aes128gcm\0"));
        var nonce = HKDF.Expand(HashAlgorithmName.SHA256, prk, 12, Encoding.ASCII.GetBytes("Content-Encoding: nonce\0"));
        return (cek, nonce);
    }

    /// <summary>The ES256 JWT for the push service's origin, valid for 12 hours.</summary>
    public static string VapidToken(VapidKeys vapid, string subject, Uri endpoint, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(vapid);
        ArgumentNullException.ThrowIfNull(endpoint);
        var header = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new { typ = "JWT", alg = "ES256" }));
        var claims = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new
        {
            aud = endpoint.GetLeftPart(UriPartial.Authority),
            exp = now.AddHours(12).ToUnixTimeSeconds(),
            sub = subject,
        }));
        var input = Encoding.ASCII.GetBytes(header + "." + claims);
        var publicKey = Base64Url.DecodeFromChars(vapid.PublicKey);
        using var key = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = Point(publicKey),
            D = Base64Url.DecodeFromChars(vapid.PrivateKey),
        });
        var signature = key.SignData(input, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return header + "." + claims + "." + Base64Url.EncodeToString(signature);
    }

    public static ECPoint Point(byte[] uncompressed) => new() { X = uncompressed[1..33], Y = uncompressed[33..65] };

    public static byte[] Uncompressed(ECPoint q) => Concat([0x04], q.X!, q.Y!);

    private static byte[] Concat(params byte[][] parts)
    {
        var result = new byte[parts.Sum(p => p.Length)];
        var offset = 0;
        foreach (var part in parts)
        {
            part.CopyTo(result, offset);
            offset += part.Length;
        }
        return result;
    }
}

/// <summary>
/// The server's VAPID keys: generated on first use and kept as the secret <see cref="SecretName"/> (spec 15 §6.5). The
/// private key never leaves the server; only the public key is served.
/// </summary>
public sealed class VapidKeyStore(IServiceScopeFactory scopes) : IDisposable
{
    public const string SecretName = "otomo/vapid";
    private readonly SemaphoreSlim _lock = new(1, 1);
    private VapidKeys? _keys;

    public async Task<VapidKeys> GetAsync(CancellationToken ct)
    {
        if (_keys is { } cached)
        {
            return cached;
        }
        await _lock.WaitAsync(ct);
        try
        {
            if (_keys is { } again)
            {
                return again;
            }
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<OtomoDbContext>();
            var secrets = scope.ServiceProvider.GetRequiredService<ISecretStore>();
            var id = await db.Secrets.AsNoTracking().Where(s => s.Name == SecretName).Select(s => (Guid?)s.Id).FirstOrDefaultAsync(ct);
            if (id is { } existing)
            {
                _keys = JsonSerializer.Deserialize<VapidKeys>(await secrets.RevealAsync(existing, "web push", ct), OtomoJson.Options);
            }
            else
            {
                var keys = WebPushCrypto.GenerateKeys();
                await secrets.CreateAsync(SecretName, JsonSerializer.Serialize(keys, OtomoJson.Options), SecretKind.Generic, "VAPID keys for Web Push", ct);
                _keys = keys;
            }
            return _keys!;
        }
        finally
        {
            _lock.Release();
        }
    }

    public void Dispose() => _lock.Dispose();
}
