namespace Otomo.Server.CliAccounts;

/// <summary><c>Otomo:CliAccounts</c> (spec 28 §8).</summary>
public sealed class CliAccountOptions
{
    public const string Section = "Otomo:CliAccounts";

    /// <summary>An account sandbox stops after this many idle minutes.</summary>
    public int IdleStopMinutes { get; set; } = 5;

    /// <summary>Limit checks of one account run at most this often.</summary>
    public int CheckMinIntervalSeconds { get; set; } = 60;

    /// <summary>Whether the server asks the npm registry for the CLIs' newest versions (spec 28 §6.12).</summary>
    public bool CheckReleases { get; set; } = true;

    /// <summary>The npm registry the release check asks; npm's public one by default.</summary>
    public string RegistryUrl { get; set; } = "https://registry.npmjs.org/";

    /// <summary>The PyPI JSON API the release check asks for CLIs published on PyPI (spec 33 §6.5); PyPI's own by default.</summary>
    public string PyPIUrl { get; set; } = "https://pypi.org/pypi/";

    /// <summary>Hours between release checks.</summary>
    public int ReleaseCheckHours { get; set; } = 24;
}
