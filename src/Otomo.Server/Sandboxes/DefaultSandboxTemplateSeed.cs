using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Persistence;
using Otomo.Persistence.Startup;
using Otomo.Sandbox;

namespace Otomo.Server.Sandboxes;

/// <summary>The built-in template <c>default</c> (spec 09 §5.5): the full image, nothing else. Updated in place on every start.</summary>
public sealed class DefaultSandboxTemplateSeed(IOptions<SandboxOptions> options) : ISeedContributor
{
    public const string Name = "default";

    public int Order => 10;

    public Task SeedAsync(OtomoDbContext db, CancellationToken ct)
    {
        var desired = new SandboxTemplate
        {
            Id = WellKnownIds.DefaultSandboxTemplate,
            WorkspaceId = WellKnownIds.DefaultWorkspace,
            Name = Name,
            Description = "Debian with a browser, office tools, Python and Node.js (the otomo full image).",
            BaseImage = options.Value.BaseImage,
            IsBuiltIn = true,
        };
        desired.Revision = desired.ComputeRevision();
        return SeedHelpers.UpsertBuiltInAsync(db, desired, (d, e) =>
        {
            e.Name = d.Name;
            e.Description = d.Description;
            e.BaseImage = d.BaseImage;
            e.DockerfileFragment = null;
            e.SetupScript = null;
            e.StartupScript = null;
            e.EnvVars = [];
            e.SecretEnvVars = [];
            e.Repos = [];
            e.IsBuiltIn = true;
            var revision = e.ComputeRevision();
            if (e.Revision != revision)
            {
                e.Revision = revision;
            }
        }, ct);
    }
}
