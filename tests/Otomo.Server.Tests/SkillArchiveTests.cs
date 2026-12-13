using System.IO.Compression;
using System.Text;
using Otomo.Core;
using Otomo.Server.Skills;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>SK-01: the SKILL.md frontmatter parser, the validator and archive import/export.</summary>
public sealed class SkillArchiveTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixture(string name) => Path.Combine(RepoPaths.Root, "tests", "fixtures", "skills", name);

    /// <summary>Zips a fixture folder, optionally inside a top-level folder, keeping the executable bits.</summary>
    internal static byte[] ZipFolder(string folder, string? root)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                var rel = Path.GetRelativePath(folder, file).Replace('\\', '/');
                var entry = zip.CreateEntry(root is null ? rel : $"{root}/{rel}");
                var executable = !OperatingSystem.IsWindows() && File.GetUnixFileMode(file).HasFlag(UnixFileMode.UserExecute);
                entry.ExternalAttributes = (executable ? 0x81ED : 0x81A4) << 16;
                using var stream = entry.Open();
                stream.Write(File.ReadAllBytes(file));
            }
        }
        return buffer.ToArray();
    }

    private static byte[] Zip(params (string Path, string Content)[] files)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in files)
            {
                using var stream = zip.CreateEntry(path).Open();
                stream.Write(Encoding.UTF8.GetBytes(content));
            }
        }
        return buffer.ToArray();
    }

    private static Task<SkillArchive> ReadAsync(byte[] zip) => SkillArchive.ReadZipAsync(new MemoryStream(zip), Ct);

    private static async Task<OtomoException> RejectAsync(byte[] zip)
    {
        var error = await Should.ThrowAsync<OtomoException>(() => ReadAsync(zip));
        error.ErrorCode.ShouldBe("invalid_skill");
        return error;
    }

    private const string Md = "---\nname: notes\ndescription: Take notes. Use when the user asks for notes.\n---\n# Notes\n";

    [Fact]
    public async Task A_valid_skill_folder_is_read_with_its_frontmatter_files_and_executable_bits()
    {
        var skill = await ReadAsync(ZipFolder(Fixture("pdf-report"), "pdf-report"));

        skill.Name.ShouldBe("pdf-report");
        skill.Frontmatter.Description.ShouldStartWith("Create a styled PDF report");
        skill.Frontmatter.AllowedTools.ShouldBe(["shell", "write_file"]);
        skill.Files.Keys.ShouldBe(["SKILL.md", "references/style.md", "scripts/build.py"]);
        skill.Body.ShouldStartWith("# PDF report");
        skill.SkillMd.ShouldContain("license: Apache-2.0");
        skill.Manifest.Single(f => f.Path == "scripts/build.py").Sha256.Length.ShouldBe(64);
        if (!OperatingSystem.IsWindows())
        {
            skill.Files["scripts/build.py"].Executable.ShouldBeTrue();
            skill.Files["references/style.md"].Executable.ShouldBeFalse();
        }

        // The same files at the zip root give the same skill.
        (await ReadAsync(ZipFolder(Fixture("pdf-report"), null))).ContentHash.ShouldBe(skill.ContentHash);
    }

    [Fact]
    public async Task Agent_skills_examples_are_accepted()
    {
        // Frontmatter as in the Agent Skills examples: folded description, license, metadata, allowed-tools as a string.
        var skill = await ReadAsync(Zip(
            ("brand-guidelines/SKILL.md", """
                ---
                name: brand-guidelines
                description: >-
                  Applies the brand's colors and typography to documents. Use it when brand colors,
                  style guidelines or company design standards apply.
                license: Complete terms in LICENSE.txt
                allowed-tools: Read Write
                metadata:
                  owner: design
                ---

                # Brand guidelines
                """),
            ("brand-guidelines/LICENSE.txt", "terms"),
            ("__MACOSX/brand-guidelines/._SKILL.md", "junk"),
            ("brand-guidelines/.DS_Store", "junk")));

        skill.Name.ShouldBe("brand-guidelines");
        skill.Frontmatter.Description.ShouldStartWith("Applies the brand's colors");
        skill.Frontmatter.AllowedTools.ShouldBe(["Read", "Write"]);
        skill.Files.Keys.ShouldBe(["LICENSE.txt", "SKILL.md"]);
    }

    [Fact]
    public async Task Export_round_trips_and_keeps_modes()
    {
        var skill = await ReadAsync(ZipFolder(Fixture("pdf-report"), "pdf-report"));
        var again = await ReadAsync(skill.ToZip());
        again.ContentHash.ShouldBe(skill.ContentHash);
        again.Files["scripts/build.py"].Executable.ShouldBe(skill.Files["scripts/build.py"].Executable);
        using (var zip = new ZipArchive(new MemoryStream(skill.ToZip())))
        {
            zip.Entries.Select(e => e.FullName).ShouldAllBe(n => n.StartsWith("pdf-report/", StringComparison.Ordinal));
        }

    }

    [Fact]
    public async Task The_content_hash_follows_every_file_and_the_executable_bit()
    {
        var skill = SkillArchive.Create("notes", "Take notes. Use when asked.", "# Notes\n");
        var withScript = skill.WithFile("scripts/run.sh", Encoding.UTF8.GetBytes("echo hi"));
        withScript.Files["scripts/run.sh"].Executable.ShouldBeTrue();
        withScript.ContentHash.ShouldNotBe(skill.ContentHash);
        var notExecutable = SkillArchive.FromFiles(new Dictionary<string, SkillArchiveFile>(withScript.Files, StringComparer.Ordinal)
        {
            ["scripts/run.sh"] = new(Encoding.UTF8.GetBytes("echo hi"), Executable: false),
        });
        notExecutable.ContentHash.ShouldNotBe(withScript.ContentHash);
        withScript.WithoutFile("scripts/run.sh").ContentHash.ShouldBe(skill.ContentHash);
        Should.Throw<OtomoException>(() => skill.WithoutFile("SKILL.md")).ErrorCode.ShouldBe("invalid_skill");
        Should.Throw<OtomoException>(() => skill.WithoutFile("nope.md")).ErrorCode.ShouldBe("skill_file_not_found");
    }

    [Fact]
    public async Task The_description_can_change_but_not_the_name()
    {
        var skill = await ReadAsync(ZipFolder(Fixture("pdf-report"), "pdf-report"));
        var edited = skill.WithDescription("Make PDF reports. Use for any PDF.");
        edited.Frontmatter.Description.ShouldBe("Make PDF reports. Use for any PDF.");
        edited.SkillMd.ShouldContain("license: Apache-2.0");
        edited.Body.ShouldBe(skill.Body);
        // Only the description line changes: quoting, flow lists and comments elsewhere stay as written.
        edited.SkillMd.ShouldBe(skill.SkillMd.Replace(
            "description: Create a styled PDF report from markdown. Use when the user asks for a PDF report.",
            "description: Make PDF reports. Use for any PDF.", StringComparison.Ordinal));

        var folded = SkillArchive.FromFiles(new Dictionary<string, SkillArchiveFile>(StringComparer.Ordinal)
        {
            ["SKILL.md"] = new(Encoding.UTF8.GetBytes("---\nname: notes # the id\ndescription: >\n  Take notes.\n\n  Use when asked.\nmetadata:\n  version: \"1.0\"\n---\n# Notes\n")),
        });
        var refolded = folded.WithDescription("Short: with a colon");
        refolded.SkillMd.ShouldBe("---\nname: notes # the id\ndescription: 'Short: with a colon'\nmetadata:\n  version: \"1.0\"\n---\n# Notes\n");
        refolded.Frontmatter.Description.ShouldBe("Short: with a colon");

        var renamed = Encoding.UTF8.GetBytes(skill.SkillMd.Replace("name: pdf-report", "name: other", StringComparison.Ordinal));
        Should.Throw<OtomoException>(() => skill.WithFile("SKILL.md", renamed)).Details["field"].ShouldBe("name");
    }

    [Fact]
    public async Task Path_traversal_and_symlinks_are_rejected()
    {
        (await RejectAsync(await File.ReadAllBytesAsync(Fixture("traversal.zip"), Ct))).Message.ShouldContain("unsafe path");
        (await RejectAsync(await File.ReadAllBytesAsync(Fixture("symlink.zip"), Ct))).Message.ShouldContain("symbolic link");
        await RejectAsync(Zip(("SKILL.md", Md), ("/etc/cron.d/x", "x")));
        await RejectAsync(Zip(("SKILL.md", Md), ("C:/windows/x", "x")));
        await RejectAsync(Zip(("SKILL.md", Md), ("a/./b", "x")));
        await RejectAsync(Zip(("SKILL.md", Md), ("a\\..\\..\\b", "x")));
        Should.Throw<OtomoException>(() => SkillArchive.Create("notes", "d", "").WithFile("../x", [1]));
    }

    [Theory]
    [InlineData("---\nname: Bad Name!\ndescription: x\n---\n", "name")]
    [InlineData("---\nname: -leading\ndescription: x\n---\n", "name")]
    [InlineData("---\nname: ok\n---\n# no description\n", "description")]
    [InlineData("---\nname: ok\ndescription: \"\"\n---\n", "description")]
    [InlineData("# no frontmatter\n", "SKILL.md")]
    [InlineData("---\nname: ok\ndescription: x\n", "SKILL.md")]
    [InlineData("---\nname: [unclosed\n---\n", "SKILL.md")]
    public async Task Bad_frontmatter_is_rejected(string skillMd, string field)
    {
        (await RejectAsync(Zip(("SKILL.md", skillMd)))).Details["field"].ShouldBe(field);
    }

    [Fact]
    public async Task Bad_names_folders_and_sizes_are_rejected()
    {
        (await RejectAsync(ZipFolder(Fixture("bad-frontmatter"), "bad-frontmatter"))).Details["field"].ShouldBe("name");
        (await RejectAsync(ZipFolder(Fixture("wrong-name"), "wrong-name"))).Message.ShouldContain("does not match its folder");
        (await RejectAsync(Zip(("SKILL.md", Md.Replace("Take notes.", new string('x', 1100), StringComparison.Ordinal))))).Details["field"].ShouldBe("description");
        (await RejectAsync(Zip(("SKILL.md", Md.Replace("notes", new string('a', 65), StringComparison.Ordinal))))).Details["field"].ShouldBe("name");
        await RejectAsync(Zip(("readme.md", "no skill here")));
        await RejectAsync(Zip(("a/SKILL.md", Md), ("b/SKILL.md", Md)));
        await RejectAsync(Zip(("notes/docs/SKILL.md", Md)));
        await RejectAsync([1, 2, 3, 4]);
        await RejectAsync(Zip([("SKILL.md", Md), .. Enumerable.Range(0, SkillArchive.MaxFiles).Select(i => ($"f{i}.txt", "x"))]));
    }

    [Fact]
    public void Text_detection_rejects_binary_content()
    {
        SkillArchive.IsText(Encoding.UTF8.GetBytes("héllo")).ShouldBeTrue();
        SkillArchive.IsText([0x89, 0x50, 0x4E, 0x47, 0x00]).ShouldBeFalse();
        SkillArchive.IsText([0xC3, 0x28]).ShouldBeFalse();
    }
}
