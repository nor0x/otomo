using System.Text;

namespace Otomo.App.Shared.WebHost;

/// <summary>
/// The <c>otomo://</c> link a desktop app was started with (spec 21 §6.5). On Windows the protocol registration starts the
/// app with the link as an argument (D62), and a second instance hands its whole command line to the running one, which
/// splits it with <see cref="SplitWindows"/>. Links are untrusted (D16): only one that <see cref="DeepLink.Parse"/> accepts
/// is returned, and <see cref="DeepLinkRouter"/> checks it again.
/// </summary>
public static class CommandLineLinks
{
    /// <summary>
    /// The last argument that is a link the app accepts, or null. <paramref name="hadLink"/> says whether any argument
    /// used the <c>otomo:</c> scheme (an ignored link is logged by the caller).
    /// </summary>
    public static string? Find(IEnumerable<string> args, out bool hadLink)
    {
        ArgumentNullException.ThrowIfNull(args);
        string? link = null;
        hadLink = false;
        foreach (var arg in args)
        {
            if (!arg.StartsWith(DeepLink.Scheme + ":", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            hadLink = true;
            link = DeepLink.Parse(arg) is null ? link : arg;
        }
        return link;
    }

    /// <summary>
    /// Splits a Windows command line as <c>CommandLineToArgvW</c> and the C runtime do: white space separates arguments
    /// outside double quotes; <c>2n</c> backslashes before a quote are <c>n</c> backslashes and the quote toggles quoting,
    /// <c>2n+1</c> are <c>n</c> and a literal quote; other backslashes are literal; <c>""</c> inside quotes is a quote.
    /// </summary>
    public static IReadOnlyList<string> SplitWindows(string? commandLine)
    {
        List<string> args = [];
        if (string.IsNullOrEmpty(commandLine))
        {
            return args;
        }
        var current = new StringBuilder();
        var inQuotes = false;
        var hasArg = false;
        for (var i = 0; i < commandLine.Length; i++)
        {
            var c = commandLine[i];
            if (c == '\\')
            {
                var slashes = 0;
                while (i < commandLine.Length && commandLine[i] == '\\')
                {
                    slashes++;
                    i++;
                }
                if (i < commandLine.Length && commandLine[i] == '"')
                {
                    current.Append('\\', slashes / 2);
                    if (slashes % 2 == 1)
                    {
                        current.Append('"');
                    }
                    else
                    {
                        inQuotes = !inQuotes;
                    }
                }
                else
                {
                    current.Append('\\', slashes);
                    i--;
                }
                hasArg = true;
            }
            else if (c == '"')
            {
                if (inQuotes && i + 1 < commandLine.Length && commandLine[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else
                {
                    inQuotes = !inQuotes;
                }
                hasArg = true;
            }
            else if (!inQuotes && (c == ' ' || c == '\t'))
            {
                if (hasArg)
                {
                    args.Add(current.ToString());
                    current.Clear();
                    hasArg = false;
                }
            }
            else
            {
                current.Append(c);
                hasArg = true;
            }
        }
        if (hasArg)
        {
            args.Add(current.ToString());
        }
        return args;
    }
}
