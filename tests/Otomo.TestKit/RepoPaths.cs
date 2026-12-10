namespace Otomo.TestKit;

/// <summary>Finds the repository root (the folder that contains <c>otomo.slnx</c>).</summary>
public static class RepoPaths
{
    public static string Root { get; } = FindRoot();

    private static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "otomo.slnx")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new InvalidOperationException("otomo.slnx not found above " + AppContext.BaseDirectory);
    }
}
