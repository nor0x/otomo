using Otomo.Core.Entities;

namespace Otomo.Core.Abstractions;

/// <summary>Encrypted secrets (spec 02 §5.4). Values are decrypted only at the point of use and never logged.</summary>
public interface ISecretStore
{
    Task<Secret> CreateAsync(string name, string value, SecretKind kind, string? description, CancellationToken ct);

    Task UpdateValueAsync(Guid secretId, string value, CancellationToken ct);

    /// <summary>Decrypts the value. <paramref name="purpose"/> is logged; the value never is.</summary>
    Task<string> RevealAsync(Guid secretId, string purpose, CancellationToken ct);

    /// <summary>Throws <see cref="OtomoException"/> <c>secret_in_use</c> (409) when something references the secret.</summary>
    Task DeleteAsync(Guid secretId, CancellationToken ct);
}
