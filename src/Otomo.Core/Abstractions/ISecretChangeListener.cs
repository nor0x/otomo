namespace Otomo.Core.Abstractions;

/// <summary>
/// Told after a secret's value was replaced or the secret was deleted, so copies of the old value held in memory (e.g. the
/// redaction registrations of agent secret variables, spec 32 §6.5) can be dropped. Must not throw or block.
/// </summary>
public interface ISecretChangeListener
{
    void SecretChanged(Guid secretId);
}
