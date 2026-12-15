using AppKit;

namespace Otomo.App.MacOS;

public static class Program
{
    public static void Main(string[] args)
    {
        NSApplication.Init();
        NSApplication.SharedApplication.Delegate = new OtomoMacOSApplication();
        NSApplication.Main(args);
    }
}
