using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Otomo.Server.Auth;

/// <summary>
/// Single-use pairing codes that expire after 5 minutes (spec 03 §5.6). Kept in memory only;
/// a restart invalidates open codes.
/// </summary>
public sealed class PairingService(TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    // No 0/O, 1/I/L: codes are typed by hand.
    private const string Alphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";
    private readonly ConcurrentDictionary<string, PairingCode> _codes = new(StringComparer.Ordinal);

    public PairingCode Create(Guid userId)
    {
        Prune();
        var raw = new string(Enumerable.Range(0, 8).Select(_ => Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)]).ToArray());
        var code = new PairingCode($"{raw[..4]}-{raw[4..]}", userId, time.GetUtcNow() + Lifetime);
        _codes[Normalize(code.Code)] = code;
        return code;
    }

    /// <summary>Returns the code's user and removes the code; null if unknown or expired.</summary>
    public Guid? Redeem(string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        if (!_codes.TryRemove(Normalize(code), out var entry))
        {
            return null;
        }
        return entry.ExpiresAt > time.GetUtcNow() ? entry.UserId : null;
    }

    private static string Normalize(string code) => code.Replace("-", "", StringComparison.Ordinal).Trim().ToUpperInvariant();

    private void Prune()
    {
        var now = time.GetUtcNow();
        foreach (var (key, value) in _codes)
        {
            if (value.ExpiresAt <= now)
            {
                _codes.TryRemove(key, out _);
            }
        }
    }
}

public sealed record PairingCode(string Code, Guid UserId, DateTimeOffset ExpiresAt);
