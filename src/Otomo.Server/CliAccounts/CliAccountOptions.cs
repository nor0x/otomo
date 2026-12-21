namespace Otomo.Server.CliAccounts;

/// <summary><c>Otomo:CliAccounts</c> (spec 28 §8).</summary>
public sealed class CliAccountOptions
{
    public const string Section = "Otomo:CliAccounts";

    /// <summary>An account sandbox stops after this many idle minutes.</summary>
    public int IdleStopMinutes { get; set; } = 5;

    /// <summary>Limit checks of one account run at most this often.</summary>
    public int CheckMinIntervalSeconds { get; set; } = 60;
}
