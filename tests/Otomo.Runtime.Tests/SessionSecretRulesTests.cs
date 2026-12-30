using Otomo.Runtime.SessionSecrets;
using Shouldly;

namespace Otomo.Runtime.Tests;

/// <summary>SS-03: session secret names (spec 30 §6.1) and allowed hosts (§5.1, §6.5).</summary>
public sealed class SessionSecretRulesTests
{
    [Theory]
    [InlineData("GITHUB_TOKEN", true)]
    [InlineData("A", true)]
    [InlineData("DB_PASSWORD_2", true)]
    [InlineData("github_token", false)]
    [InlineData("1TOKEN", false)]
    [InlineData("_TOKEN", false)]
    [InlineData("TOKEN-X", false)]
    [InlineData("", false)]
    [InlineData("PATH", false)]
    [InlineData("HOME", false)]
    [InlineData("LD_PRELOAD", false)]
    [InlineData("DYLD_INSERT_LIBRARIES", false)]
    [InlineData("OTOMO_BRIDGE_TOKEN", false)]
    [InlineData("ANTHROPIC_API_KEY", false)]
    [InlineData("CLAUDE_CODE_OAUTH_TOKEN", false)]
    [InlineData("OPENAI_API_KEY", false)]
    [InlineData("CODEX_HOME", false)]
    [InlineData("NPM_TOKEN", false)]
    public void Names_are_env_names_that_are_not_reserved(string name, bool valid)
    {
        (SessionSecretNames.Problem(name, ["NPM_TOKEN"]) is null).ShouldBe(valid);
    }

    [Fact]
    public void Names_longer_than_64_characters_are_refused()
    {
        SessionSecretNames.Problem("A" + new string('B', 63), []).ShouldBeNull();
        SessionSecretNames.Problem("A" + new string('B', 64), []).ShouldNotBeNull();
    }

    [Fact]
    public void References_in_a_command_are_found_plain_and_braced()
    {
        SessionSecretNames.ReferencedIn("git push https://x:${GITHUB_TOKEN}@github.com && echo $DB_PASSWORD $OTHER", ["GITHUB_TOKEN", "DB_PASSWORD", "UNUSED"])
            .ShouldBe(["DB_PASSWORD", "GITHUB_TOKEN"]);
        SessionSecretNames.ReferencedIn("echo $GITHUB_TOKEN_2", ["GITHUB_TOKEN"]).ShouldBeEmpty();
    }

    [Fact]
    public void Hosts_are_normalized_and_checked()
    {
        var (hosts, problem) = SessionSecretHosts.Normalize(["API.GitHub.com", "api.github.com", "*.example.com"], false);
        problem.ShouldBeNull();
        hosts.ShouldBe(["api.github.com", "*.example.com"]);
        SessionSecretHosts.Normalize(null, false).Hosts.ShouldBeEmpty();
        SessionSecretHosts.Normalize(["8.8.8.8"], false).Problem.ShouldBeNull();

        foreach (var bad in new[] { "https://api.github.com", "api.github.com/x", "api.github.com:443", "*", "*.com", "a*.example.com", "exa mple.com", "" })
        {
            SessionSecretHosts.Normalize([bad], false).Problem.ShouldNotBeNull(bad);
        }
        SessionSecretHosts.Normalize(["10.0.0.5"], false).Problem.ShouldNotBeNull();
        SessionSecretHosts.Normalize(["127.0.0.1"], false).Problem.ShouldNotBeNull();
        SessionSecretHosts.Normalize(["10.0.0.5"], true).Problem.ShouldBeNull();
        SessionSecretHosts.Normalize([.. Enumerable.Range(0, 11).Select(i => $"h{i}.example.com")], false).Problem.ShouldNotBeNull();
    }

    [Theory]
    [InlineData("api.github.com", "api.github.com", true)]
    [InlineData("API.GITHUB.COM.", "api.github.com", true)]
    [InlineData("uploads.github.com", "api.github.com", false)]
    [InlineData("api.example.com", "*.example.com", true)]
    [InlineData("a.b.example.com", "*.example.com", true)]
    [InlineData("example.com", "*.example.com", false)]
    [InlineData("evilexample.com", "*.example.com", false)]
    [InlineData("example.com.evil.net", "*.example.com", false)]
    public void Hosts_match_exactly_or_below_a_wildcard(string host, string pattern, bool matches) =>
        SessionSecretHosts.Matches(host, [pattern]).ShouldBe(matches);
}
