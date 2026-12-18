using Otomo.TestKit;
using Shouldly;

namespace Otomo.Sandbox.Tests;

/// <summary>
/// SK-05: every built-in skill script produces a valid file. The libraries they use (python-docx, openpyxl, python-pptx,
/// reportlab, matplotlib) are in the base image, so the test runs there (spec 12 §10); the full image only adds browsers
/// and LibreOffice on top.
/// </summary>
[Trait("Category", "Docker")]
public sealed class BuiltinSkillTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Every_builtin_skill_script_produces_a_valid_file()
    {
        var image = await DockerTestEngine.RequireBaseImageAsync();
        var skills = Path.Combine(RepoPaths.Root, "sandbox", "skills");
        var script = Path.Combine(RepoPaths.Root, "tests", "fixtures", "skills", "builtin-smoke.sh");
        // Each script is run and its output reopened with the matching library; the smoke script fails on the first problem.
        var output = await DockerTestEngine.RunAsync(
            ["run", "--rm", "--label", "io.otomo.test=true", "--network", "none", "--entrypoint", "bash",
                "-v", $"{skills}:/skills:ro", "-v", $"{script}:/t/run.sh:ro", image, "-lc", "bash /t/run.sh"],
            Ct, TimeSpan.FromMinutes(3));
        foreach (var check in new[] { "docx ok", "pdf ok", "xlsx ok", "pptx ok", "chart ok", "The app looks fine.", "ALL OK" })
        {
            output.ShouldContain(check);
        }
    }
}
