using System.Text.RegularExpressions;

namespace Otomo.Sandbox;

/// <summary>Engine object names and labels (spec 09 §6.2–6.4).</summary>
public static partial class SandboxNames
{
    public const string ManagedLabel = "io.otomo.managed";
    public const string SandboxIdLabel = "io.otomo.sandbox-id";
    public const string WorkspaceIdLabel = "io.otomo.workspace-id";
    public const string TemplateRevisionLabel = "io.otomo.template-revision";
    public const string TemplateIdLabel = "io.otomo.template-id";
    public const string CapabilitiesLabel = "io.otomo.capabilities";

    /// <summary>The hash of a container's account mounts (spec 28 §6.5).</summary>
    public const string MountsLabel = "io.otomo.mounts";

    /// <summary>The otomo install that owns an object, so installs that share an engine leave each other alone (spec 09 §9.1).</summary>
    public const string InstanceLabel = "io.otomo.instance";

    /// <summary>
    /// 12 hex digits of the ID. Taken from its end: the start of a version-7 ID is its timestamp, so IDs created in the
    /// same millisecond share it (spec 09 §9.1).
    /// </summary>
    public static string Short(Guid id, int length = 12) => id.ToString("N")[^length..];

    public static string Container(Guid sandboxId) => "otomo-sbx-" + Short(sandboxId);

    public static string Volume(Guid sandboxId) => "otomo-sbx-" + sandboxId.ToString("N");

    public static string Network(Guid sandboxId) => Container(sandboxId) + "-net";

    /// <summary>The account volume of a CLI account (spec 28 §4.4).</summary>
    public static string AccountVolume(Guid accountId) => "otomo-cliacct-" + accountId.ToString("N");

    /// <summary><c>otomo-tpl-&lt;templateId:8&gt;:&lt;revision:12&gt;</c>.</summary>
    public static string TemplateImage(Guid templateId, string revision) =>
        $"otomo-tpl-{Short(templateId, 8)}:{(revision.Length > 12 ? revision[..12] : revision)}";

    /// <summary>A valid host name from an agent slug (lowercase letters, digits and dashes, at most 63).</summary>
    public static string Hostname(string slug)
    {
        var name = InvalidHostChars().Replace((slug ?? "").ToLowerInvariant(), "-").Trim('-');
        name = name.Length > 63 ? name[..63].TrimEnd('-') : name;
        return name.Length == 0 ? "sandbox" : name;
    }

    [GeneratedRegex("[^a-z0-9-]+")]
    private static partial Regex InvalidHostChars();
}
