namespace Otomo.Persistence;

/// <summary>The folders under <c>Otomo:DataDir</c> (spec 00 §5).</summary>
public sealed class OtomoDataPaths
{
    public OtomoDataPaths(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        Root = Path.GetFullPath(root);
    }

    public string Root { get; }
    public string DatabaseFile => Path.Combine(Root, "otomo.db");
    public string Blobs => Path.Combine(Root, "blobs");
    public string Keys => Path.Combine(Root, "keys");
    public string Sandboxes => Path.Combine(Root, "sandboxes");
    public string Logs => Path.Combine(Root, "logs");
    public string Backups => Path.Combine(Root, "backups");

    /// <summary>Creates the data folder (mode 0700 on Unix) and its subfolders.</summary>
    public void EnsureCreated()
    {
        CreatePrivate(Root);
        foreach (var dir in new[] { Blobs, Keys, Sandboxes, Logs, Backups })
        {
            CreatePrivate(dir);
        }
    }

    public static void CreatePrivate(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
        }
        else
        {
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }
}
