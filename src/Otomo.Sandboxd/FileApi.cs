using System.Diagnostics;
using System.Formats.Tar;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Otomo.Sandbox.Contracts;

namespace Otomo.Sandboxd;

/// <summary>The files API (spec 09 §5.2). Paths are absolute, <c>~/…</c> or relative to the workspace folder.</summary>
public sealed class FileApi(Launcher launcher)
{
    public FileStat Stat(string path)
    {
        var full = launcher.ResolvePath(path);
        return StatOf(full) ?? throw SandboxdException.NotFound("file_not_found", $"'{full}' does not exist.");
    }

    public static FileStat? StatOf(string full)
    {
        FileSystemInfo info = new FileInfo(full);
        if (info.LinkTarget is null)
        {
            if (Directory.Exists(full))
            {
                info = new DirectoryInfo(full);
            }
            else if (!info.Exists)
            {
                return null;
            }
        }
        var type = info.LinkTarget is not null ? FileTypes.Symlink : info is DirectoryInfo ? FileTypes.Dir : FileTypes.File;
        var size = info is FileInfo { Exists: true } f && type == FileTypes.File ? f.Length : 0;
        var mode = OperatingSystem.IsWindows() ? 0 : (int)info.UnixFileMode;
        return new FileStat(full, type, size, "0" + Convert.ToString(mode, 8).PadLeft(3, '0'), new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero));
    }

    /// <summary>Entries below <paramref name="path"/> up to <paramref name="depth"/> levels, directories first; at most 5,000.</summary>
    public (FileStat[] Entries, bool Truncated) List(string? path, int depth, string? glob)
    {
        var root = launcher.ResolvePath(path);
        if (!Directory.Exists(root))
        {
            throw File.Exists(root)
                ? SandboxdException.BadRequest("not_a_directory", $"'{root}' is not a directory.")
                : SandboxdException.NotFound("file_not_found", $"'{root}' does not exist.");
        }
        var matcher = glob is null ? null : Glob.ToRegex(glob);
        var result = new List<FileStat>();
        var truncated = false;
        void Walk(string dir, int level)
        {
            IEnumerable<string> dirs, files;
            try
            {
                dirs = Directory.EnumerateDirectories(dir).Order(StringComparer.Ordinal).ToList();
                files = Directory.EnumerateFiles(dir).Order(StringComparer.Ordinal).ToList();
            }
            catch (UnauthorizedAccessException)
            {
                return;
            }
            foreach (var entry in dirs.Concat(files))
            {
                if (result.Count >= SandboxdApi.MaxListEntries)
                {
                    truncated = true;
                    return;
                }
                var stat = StatOf(entry);
                if (stat is null)
                {
                    continue;
                }
                var relative = Path.GetRelativePath(root, entry).Replace('\\', '/');
                if (matcher is null || Glob.IsMatch(matcher, glob!, relative))
                {
                    result.Add(stat);
                }
                if (stat.Type == FileTypes.Dir && level < depth)
                {
                    Walk(entry, level + 1);
                }
            }
        }
        Walk(root, 1);
        return ([.. result], truncated);
    }

    public async Task ReadAsync(HttpContext context, string path, long offset, long? limit)
    {
        var full = launcher.ResolvePath(path);
        if (Directory.Exists(full))
        {
            throw SandboxdException.BadRequest("is_directory", $"'{full}' is a directory.");
        }
        if (!File.Exists(full))
        {
            throw SandboxdException.NotFound("file_not_found", $"'{full}' does not exist.");
        }
        await using var file = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, useAsync: true);
        var total = file.Length;
        var start = Math.Min(offset, total);
        var count = Math.Min(limit ?? long.MaxValue, total - start);
        context.Response.Headers[SandboxdApi.TotalSizeHeader] = total.ToString(CultureInfo.InvariantCulture);
        context.Response.ContentType = "application/octet-stream";
        context.Response.ContentLength = count;
        file.Seek(start, SeekOrigin.Begin);
        var buffer = new byte[64 * 1024];
        while (count > 0)
        {
            var read = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, count)), context.RequestAborted);
            if (read == 0)
            {
                break;
            }
            await context.Response.Body.WriteAsync(buffer.AsMemory(0, read), context.RequestAborted);
            count -= read;
        }
    }

    /// <summary>Writes atomically (temp file + rename), creating parent folders; keeps the mode unless one is given.</summary>
    public async Task WriteAsync(string path, Stream content, string? mode, CancellationToken ct)
    {
        var full = launcher.ResolvePath(path);
        if (Directory.Exists(full))
        {
            throw SandboxdException.BadRequest("is_directory", $"'{full}' is a directory.");
        }
        var unixMode = mode is null ? (UnixFileMode?)null : ParseMode(mode);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var existingMode = File.Exists(full) && !OperatingSystem.IsWindows() ? File.GetUnixFileMode(full) : (UnixFileMode?)null;
        var temp = full + ".otomo-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
            {
                await content.CopyToAsync(file, ct);
            }
            if ((unixMode ?? existingMode) is { } m && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(temp, m);
            }
            File.Move(temp, full, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    public async Task<EditResult> EditAsync(EditRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrEmpty(request.OldText))
        {
            throw SandboxdException.BadRequest("invalid_request", "oldText must not be empty.");
        }
        var full = launcher.ResolvePath(request.Path);
        if (!File.Exists(full))
        {
            throw SandboxdException.NotFound("file_not_found", $"'{full}' does not exist.");
        }
        var text = await File.ReadAllTextAsync(full, ct);
        var count = CountOccurrences(text, request.OldText);
        if (count == 0)
        {
            throw SandboxdException.Conflict("not_found", "oldText was not found in the file.");
        }
        if (count > 1 && !request.ReplaceAll)
        {
            throw SandboxdException.Conflict("ambiguous", $"oldText occurs {count} times; make it unique or set replaceAll.");
        }
        var updated = request.ReplaceAll
            ? text.Replace(request.OldText, request.NewText ?? "", StringComparison.Ordinal)
            : ReplaceFirst(text, request.OldText, request.NewText ?? "");
        await WriteAsync(full, new MemoryStream(Encoding.UTF8.GetBytes(updated)), null, ct);
        return new EditResult(request.ReplaceAll ? count : 1);
    }

    public void Delete(string path, bool recursive)
    {
        var full = launcher.ResolvePath(path);
        var info = new FileInfo(full);
        if (info.LinkTarget is not null || File.Exists(full))
        {
            File.Delete(full);
            return;
        }
        if (!Directory.Exists(full))
        {
            throw SandboxdException.NotFound("file_not_found", $"'{full}' does not exist.");
        }
        if (!recursive && Directory.EnumerateFileSystemEntries(full).Any())
        {
            throw SandboxdException.Conflict("directory_not_empty", $"'{full}' is not empty; set recursive=true.");
        }
        Directory.Delete(full, recursive);
    }

    /// <summary>Searches file contents with ripgrep (<c>rg --json</c>).</summary>
    public async Task<SearchResult> SearchAsync(SearchRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrEmpty(request.Pattern))
        {
            throw SandboxdException.BadRequest("invalid_request", "pattern is required.");
        }
        var max = request.MaxResults ?? SandboxdApi.DefaultSearchResults;
        if (max is < 1 or > 10_000)
        {
            throw SandboxdException.BadRequest("invalid_request", "maxResults must be between 1 and 10000.");
        }
        var root = launcher.ResolvePath(request.Path);
        List<string> argv = ["rg", "--json", "--no-config", "--max-columns", "1000",
            request.CaseSensitive switch { true => "--case-sensitive", false => "--ignore-case", null => "--smart-case" }];
        if (request.Glob is { Length: > 0 } glob)
        {
            argv.AddRange(["--glob", glob]);
        }
        argv.AddRange(["-e", request.Pattern, "--", root]);

        var info = launcher.Create(argv, null, null);
        Process process;
        try
        {
            process = Process.Start(info) ?? throw new SandboxdException("ripgrep could not be started.");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new SandboxdException(501, "ripgrep_missing", "ripgrep (rg) is not installed in this sandbox.");
        }
        using (process)
        {
            process.StandardInput.Close();
            var stderr = process.StandardError.ReadToEndAsync(ct);
            var matches = new List<SearchMatch>();
            var truncated = false;
            string? line;
            while ((line = await process.StandardOutput.ReadLineAsync(ct)) is not null)
            {
                if (!line.StartsWith("{\"type\":\"match\"", StringComparison.Ordinal))
                {
                    continue;
                }
                if (matches.Count >= max)
                {
                    truncated = true;
                    Launcher.KillTree(process);
                    break;
                }
                using var doc = JsonDocument.Parse(line);
                var data = doc.RootElement.GetProperty("data");
                var file = data.GetProperty("path").TryGetProperty("text", out var p) ? p.GetString() : null;
                var text = data.GetProperty("lines").TryGetProperty("text", out var t) ? t.GetString() : null;
                if (file is null)
                {
                    continue;
                }
                text = (text ?? "").TrimEnd('\n', '\r');
                matches.Add(new SearchMatch(file, data.GetProperty("line_number").GetInt32(), text.Length > 500 ? text[..500] : text));
            }
            await process.WaitForExitAsync(ct);
            var errors = await stderr;
            if (!truncated && process.ExitCode == 2 && matches.Count == 0)
            {
                throw SandboxdException.BadRequest("search_failed", errors.Trim());
            }
            return new SearchResult([.. matches], truncated);
        }
    }

    public async Task WriteArchiveAsync(HttpContext context, string path)
    {
        var full = launcher.ResolvePath(path);
        var isFile = File.Exists(full);
        if (!isFile && !Directory.Exists(full))
        {
            throw SandboxdException.NotFound("file_not_found", $"'{full}' does not exist.");
        }
        context.Response.ContentType = "application/x-tar";
        await using var writer = new TarWriter(context.Response.Body, TarEntryFormat.Pax, leaveOpen: true);
        if (isFile)
        {
            await writer.WriteEntryAsync(full, Path.GetFileName(full), context.RequestAborted);
            return;
        }
        foreach (var entry in Directory.EnumerateFileSystemEntries(full, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = true }))
        {
            var name = Path.GetRelativePath(full, entry).Replace('\\', '/');
            if (Directory.Exists(entry) && new DirectoryInfo(entry).LinkTarget is null)
            {
                name += "/";
            }
            await writer.WriteEntryAsync(entry, name, context.RequestAborted);
        }
    }

    /// <summary>
    /// Extracts a tar into <paramref name="path"/>. The archive is spooled and checked first: an entry whose name or link
    /// target leaves the destination (<c>../x</c>, absolute paths) rejects the whole archive before anything is written.
    /// </summary>
    public async Task ExtractArchiveAsync(string path, Stream tar, CancellationToken ct)
    {
        var dest = launcher.ResolvePath(path);
        var spool = Path.Combine(Path.GetTempPath(), "otomo-upload-" + Guid.NewGuid().ToString("N") + ".tar");
        try
        {
            await using (var file = File.Create(spool))
            {
                await tar.CopyToAsync(file, ct);
            }
            await using (var check = File.OpenRead(spool))
            {
                await foreach (var entry in ReadEntriesAsync(check, ct))
                {
                    Target(dest, entry.Name);
                    if (entry.EntryType is TarEntryType.SymbolicLink or TarEntryType.HardLink)
                    {
                        var link = entry.LinkName;
                        var basis = entry.EntryType == TarEntryType.SymbolicLink ? Path.GetDirectoryName(Target(dest, entry.Name))! : dest;
                        if (Path.IsPathRooted(link) || !IsInside(dest, Path.GetFullPath(Path.Combine(basis, link))))
                        {
                            throw SandboxdException.BadRequest("archive_entry_outside_path", $"The link '{entry.Name}' points outside the destination.");
                        }
                    }
                }
            }
            Directory.CreateDirectory(dest);
            await using var source = File.OpenRead(spool);
            await foreach (var entry in ReadEntriesAsync(source, ct))
            {
                var target = Target(dest, entry.Name);
                switch (entry.EntryType)
                {
                    case TarEntryType.Directory:
                        Directory.CreateDirectory(target);
                        break;
                    case TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile:
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        await entry.ExtractToFileAsync(target, overwrite: true, ct);
                        break;
                    case TarEntryType.SymbolicLink:
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        if (File.Exists(target) || new FileInfo(target).LinkTarget is not null)
                        {
                            File.Delete(target);
                        }
                        File.CreateSymbolicLink(target, entry.LinkName);
                        break;
                    case TarEntryType.HardLink:
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        File.Copy(Target(dest, entry.LinkName), target, overwrite: true);
                        break;
                    default:
                        break; // devices, FIFOs and metadata entries are skipped
                }
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException)
        {
            throw SandboxdException.BadRequest("invalid_archive", "The body is not a valid tar archive: " + ex.Message);
        }
        finally
        {
            File.Delete(spool);
        }
    }

    private static async IAsyncEnumerable<TarEntry> ReadEntriesAsync(Stream stream, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await using var reader = new TarReader(stream, leaveOpen: true);
        while (await reader.GetNextEntryAsync(copyData: false, ct) is { } entry)
        {
            if (entry.EntryType is TarEntryType.GlobalExtendedAttributes or TarEntryType.ExtendedAttributes)
            {
                continue;
            }
            yield return entry;
        }
    }

    private static string Target(string dest, string name)
    {
        var clean = name.Replace('\\', '/');
        var target = Path.GetFullPath(Path.Combine(dest, clean));
        if (clean.StartsWith('/') || Path.IsPathRooted(clean) || !IsInside(dest, target))
        {
            throw SandboxdException.BadRequest("archive_entry_outside_path", $"The entry '{name}' is outside the destination.");
        }
        return target;
    }

    private static bool IsInside(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative == "." || (!relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative));
    }

    private static UnixFileMode ParseMode(string mode)
    {
        try
        {
            var value = Convert.ToInt32(mode, 8);
            if (value is < 0 or > 0x0FFF)
            {
                throw new FormatException();
            }
            return (UnixFileMode)value;
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException)
        {
            throw SandboxdException.BadRequest("invalid_mode", "mode must be an octal permission such as 0644.");
        }
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        for (var i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + value.Length, StringComparison.Ordinal))
        {
            count++;
        }
        return count;
    }

    private static string ReplaceFirst(string text, string oldText, string newText)
    {
        var i = text.IndexOf(oldText, StringComparison.Ordinal);
        return string.Concat(text.AsSpan(0, i), newText, text.AsSpan(i + oldText.Length));
    }
}

/// <summary>
/// Glob patterns: <c>*</c> (within a path segment), <c>**</c> (any number of segments), <c>?</c>, <c>[abc]</c> and
/// <c>{a,b}</c>. A pattern without <c>/</c> matches the file name at any depth.
/// </summary>
public static class Glob
{
    public static Regex ToRegex(string glob)
    {
        ArgumentNullException.ThrowIfNull(glob);
        var sb = new StringBuilder("^");
        var inGroup = false;
        for (var i = 0; i < glob.Length; i++)
        {
            var c = glob[i];
            switch (c)
            {
                case '*' when i + 1 < glob.Length && glob[i + 1] == '*':
                    i++;
                    if (i + 1 < glob.Length && glob[i + 1] == '/')
                    {
                        i++;
                        sb.Append("(?:.*/)?");
                    }
                    else
                    {
                        sb.Append(".*");
                    }
                    break;
                case '*':
                    sb.Append("[^/]*");
                    break;
                case '?':
                    sb.Append("[^/]");
                    break;
                case '[':
                    var end = glob.IndexOf(']', i + 1);
                    if (end < 0)
                    {
                        sb.Append(@"\[");
                    }
                    else
                    {
                        var set = glob[(i + 1)..end];
                        sb.Append('[').Append(set.StartsWith('!') ? "^" + Regex.Escape(set[1..]) : Regex.Escape(set)).Append(']');
                        i = end;
                    }
                    break;
                case '{':
                    inGroup = true;
                    sb.Append("(?:");
                    break;
                case '}' when inGroup:
                    inGroup = false;
                    sb.Append(')');
                    break;
                case ',' when inGroup:
                    sb.Append('|');
                    break;
                default:
                    sb.Append(Regex.Escape(c.ToString()));
                    break;
            }
        }
        sb.Append('$');
        return new Regex(sb.ToString(), RegexOptions.CultureInvariant);
    }

    public static bool IsMatch(Regex regex, string glob, string relativePath)
    {
        ArgumentNullException.ThrowIfNull(regex);
        ArgumentNullException.ThrowIfNull(glob);
        ArgumentNullException.ThrowIfNull(relativePath);
        return regex.IsMatch(glob.Contains('/', StringComparison.Ordinal) ? relativePath : Path.GetFileName(relativePath));
    }
}

internal static class FileEndpoints
{
    public static void Map(RouteGroupBuilder v1)
    {
        v1.MapGet("/files/stat", c =>
        {
            var files = c.Service<FileApi>();
            return Http.WriteJsonAsync(c, files.Stat(Http.RequiredQuery(c, "path")), SandboxdJsonContext.Default.FileStat);
        });
        v1.MapGet("/files/list", c =>
        {
            var files = c.Service<FileApi>();
            var depth = (int)Math.Clamp(Http.QueryLong(c, "depth", 1), 1, 32);
            var (entries, truncated) = files.List(Http.Query(c, "path"), depth, Http.Query(c, "glob"));
            c.Response.Headers[SandboxdApi.TruncatedHeader] = truncated ? "true" : "false";
            return Http.WriteJsonAsync(c, entries, SandboxdJsonContext.Default.FileStatArray);
        });
        v1.MapGet("/files/content", c =>
        {
            var files = c.Service<FileApi>();
            var limit = Http.Query(c, "limit") is null ? (long?)null : Http.QueryLong(c, "limit", 0);
            return files.ReadAsync(c, Http.RequiredQuery(c, "path"), Http.QueryLong(c, "offset", 0), limit);
        });
        v1.MapPut("/files/content", async c =>
        {
            var files = c.Service<FileApi>();
            await files.WriteAsync(Http.RequiredQuery(c, "path"), c.Request.Body, Http.Query(c, "mode"), c.RequestAborted);
            c.Response.StatusCode = 204;
        });
        v1.MapPost("/files/edit", async c =>
        {
            var files = c.Service<FileApi>();
            var request = await Http.ReadJsonAsync(c, SandboxdJsonContext.Default.EditRequest);
            await Http.WriteJsonAsync(c, await files.EditAsync(request, c.RequestAborted), SandboxdJsonContext.Default.EditResult);
        });
        v1.MapDelete("/files", c =>
        {
            var files = c.Service<FileApi>();
            files.Delete(Http.RequiredQuery(c, "path"), Http.QueryBool(c, "recursive"));
            c.Response.StatusCode = 204;
            return Task.CompletedTask;
        });
        v1.MapPost("/files/search", async c =>
        {
            var files = c.Service<FileApi>();
            var request = await Http.ReadJsonAsync(c, SandboxdJsonContext.Default.SearchRequest);
            await Http.WriteJsonAsync(c, await files.SearchAsync(request, c.RequestAborted), SandboxdJsonContext.Default.SearchResult);
        });
        v1.MapGet("/files/archive", c =>
        {
            var files = c.Service<FileApi>();
            return files.WriteArchiveAsync(c, Http.RequiredQuery(c, "path"));
        });
        v1.MapPut("/files/archive", async c =>
        {
            var files = c.Service<FileApi>();
            await files.ExtractArchiveAsync(Http.RequiredQuery(c, "path"), c.Request.Body, c.RequestAborted);
            c.Response.StatusCode = 204;
        });
    }
}
