namespace Otomo.Server.Tests;

/// <summary>
/// Server tests against the real container engine run one at a time: two of them starting sandboxes at once (one from
/// the large full image) made the other miss its timeout.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class DockerServerCollection
{
    public const string Name = "Docker server";
}
