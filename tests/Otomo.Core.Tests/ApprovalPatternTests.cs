using Otomo.Core.Agents;
using Shouldly;

namespace Otomo.Core.Tests;

/// <summary>HL-01: approval pattern syntax, globs and shell splitting, including chaining bypass attempts (spec 15 §6.2).</summary>
public sealed class ApprovalPatternTests
{
    [Theory]
    [InlineData("shell", "shell", null)]
    [InlineData("  read_file  ", "read_file", null)]
    [InlineData("mcp__github__*", "mcp__github__*", null)]
    [InlineData("shell(npm test)", "shell", "npm test")]
    [InlineData("shell(git *)", "shell", "git *")]
    [InlineData("write_file(workspace/docs/*)", "write_file", "workspace/docs/*")]
    [InlineData("browser_navigate(*.wikipedia.org)", "browser_navigate", "*.wikipedia.org")]
    [InlineData("shell(echo (hi))", "shell", "echo (hi)")]
    [InlineData("cli.Bash(git *)", "cli.Bash", "git *")] // external CLI agents' tools (spec 08)
    [InlineData("cli.*", "cli.*", null)]
    public void Valid_patterns_parse_into_tool_and_key_globs(string text, string tool, string? key)
    {
        var pattern = ApprovalPattern.Parse(text, out var error);
        error.ShouldBeNull();
        pattern.ShouldNotBeNull();
        pattern.ToolGlob.ShouldBe(tool);
        pattern.KeyGlob.ShouldBe(key);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("shell(")]
    [InlineData("shell(rm *")]
    [InlineData("shell()")]
    [InlineData("(rm *)")]
    [InlineData("shell)")]
    [InlineData("she ll")]
    [InlineData("shell; rm")]
    public void Invalid_patterns_are_rejected_with_a_reason(string text)
    {
        ApprovalPattern.Parse(text, out var error).ShouldBeNull();
        error.ShouldNotBeNullOrWhiteSpace();
    }

    [Theory]
    [InlineData("*", "", true)]
    [InlineData("*", "anything at all", true)]
    [InlineData("git *", "git status", true)]
    [InlineData("git *", "git", false)]
    [InlineData("git*", "git", true)]
    [InlineData("?", "a", true)]
    [InlineData("?", "", false)]
    [InlineData("a?c", "abc", true)]
    [InlineData("a?c", "abbc", false)]
    [InlineData("*.wikipedia.org", "en.wikipedia.org", true)]
    [InlineData("*.wikipedia.org", "wikipedia.org", false)]
    [InlineData("*.wikipedia.org", "en.wikipedia.org.evil.com", false)]
    [InlineData("workspace/docs/*", "workspace/docs/a/b.md", true)]
    [InlineData("Git *", "git status", false)]
    [InlineData("a*b*c", "aXbYc", true)]
    [InlineData("a*b*c", "aXcYb", false)]
    public void Globs_match_case_sensitively(string glob, string text, bool expected) =>
        Glob.IsMatch(glob, text).ShouldBe(expected);

    [Theory]
    [InlineData("git status", new[] { "git status" })]
    [InlineData("git status && rm -rf ~", new[] { "git status", "rm -rf ~" })]
    [InlineData("a || b", new[] { "a", "b" })]
    [InlineData("a; b;", new[] { "a", "b" })]
    [InlineData("a | b", new[] { "a", "b" })]
    [InlineData("a & b", new[] { "a", "b" })]
    [InlineData("a\nb\r\nc\rd", new[] { "a", "b", "c", "d" })]
    [InlineData("echo $(rm -rf ~)", new[] { "echo", "rm -rf ~)" })]
    [InlineData("echo `rm -rf ~`", new[] { "echo", "rm -rf ~" })]
    [InlineData("cat <(rm x) >(rm y)", new[] { "cat", "rm x)", "rm y)" })]
    [InlineData("npm test 2>&1", new[] { "npm test 2>&1" })]
    [InlineData("npm test &> log.txt", new[] { "npm test &> log.txt" })]
    [InlineData("npm test |& tee log", new[] { "npm test", "tee log" })]
    public void Shell_commands_split_on_every_chaining_operator(string command, string[] parts) =>
        ApprovalMatcher.SplitShell(command).ShouldBe(parts);

    public static TheoryData<string, string, bool> AllowCases => new()
    {
        // Plain matches
        { "shell(git status*)", "git status", true },
        { "shell(git status*)", "git status --short", true },
        { "shell(npm test)", "npm test", true },
        { "shell(npm test)", "npm test --watch", false },
        { "shell(npm test*)", "npm test 2>&1", true },
        // Chaining bypass attempts: every part must be allowed
        { "shell(git status*)", "git status && rm -rf ~", false },
        { "shell(git status*)", "git status || rm -rf ~", false },
        { "shell(git status*)", "git status; rm -rf ~", false },
        { "shell(git status*)", "git status | sh", false },
        { "shell(git status*)", "git status & rm -rf ~", false },
        { "shell(git status*)", "git status $(rm -rf ~)", false },
        { "shell(git status*)", "git status `rm -rf ~`", false },
        { "shell(git status*)", "git status\nrm -rf ~", false },
        { "shell(git status*)", "git status\r\nrm -rf ~", false },
        { "shell(git status*)", "git status <(rm -rf ~)", false },
        { "shell(cat *)", "cat >(rm -rf ~)", false },
        // Env-prefixed and wrapped commands are not allowed by the bare command's pattern
        { "shell(git *)", "GIT_SSH_COMMAND='rm -rf ~' git fetch", false },
        { "shell(git *)", "LD_PRELOAD=/tmp/x.so git status", false },
        { "shell(git *)", "env git status", false },
        { "shell(git *)", "sudo git status", false },
        // Several allow patterns can cover several parts
        { "shell(git status*)|shell(git diff*)", "git status && git diff", true },
        { "shell(git status*)|shell(git diff*)", "git status && git push", false },
        // Whole-tool patterns and tool globs
        { "shell", "rm -rf ~", true },
        { "read_*", "", true },
    };

    [Theory]
    [MemberData(nameof(AllowCases))]
    public void Allow_lists_need_every_part_of_a_shell_command(string patterns, string command, bool allowed)
    {
        var list = ApprovalMatcher.ParseAll(patterns.Split('|'));
        var tool = patterns.StartsWith("read_", StringComparison.Ordinal) ? "read_file" : "shell";
        var match = ApprovalMatcher.FindAllow(list, tool, command, ApprovalKeyKind.ShellCommand);
        (match is not null).ShouldBe(allowed, $"'{command}' with {patterns}");
    }

    public static TheoryData<string, string, bool> BlockCases => new()
    {
        { "shell(rm *)", "rm -rf ~", true },
        { "shell(rm *)", "ls", false },
        // Any part that matches blocks the whole command
        { "shell(rm *)", "git status && rm -rf ~", true },
        { "shell(rm *)", "git status || rm -rf ~", true },
        { "shell(rm *)", "git status; rm -rf ~", true },
        { "shell(rm *)", "ls | rm -rf ~", true },
        { "shell(rm *)", "sleep 1 & rm -rf ~", true },
        { "shell(rm *)", "echo $(rm -rf ~)", true },
        { "shell(rm *)", "echo `rm -rf ~`", true },
        { "shell(rm *)", "echo hi\nrm -rf ~", true },
        { "shell(rm *)", "cat <(rm -rf ~)", true },
        // Env prefixes, wrappers, grouping and nested shells
        { "shell(rm *)", "FOO=1 rm -rf ~", true },
        { "shell(rm *)", "A=1 B=2 rm -rf ~", true },
        { "shell(rm *)", "env FOO=1 rm -rf ~", true },
        { "shell(rm *)", "sudo -n rm -rf ~", true },
        { "shell(rm *)", "nohup rm -rf ~", true },
        { "shell(rm *)", "exec rm -rf ~", true },
        { "shell(rm *)", "command rm -rf ~", true },
        { "shell(rm *)", "/usr/bin/env rm -rf ~", true },
        { "shell(rm *)", "( rm -rf ~ )", true },
        { "shell(rm *)", "{ rm -rf ~; }", true },
        { "shell(rm *)", "(rm -rf ~)", true },
        { "shell(rm *)", "! rm -rf ~", true },
        { "shell(rm *)", "bash -c 'rm -rf ~'", true },
        { "shell(rm *)", "sh -c \"rm -rf ~\"", true },
        { "shell(rm *)", "bash -lc 'echo hi && rm -rf ~'", true },
        { "shell(rm *)", "eval 'rm -rf ~'", true },
        { "shell(rm *)", "sudo bash -c 'FOO=1 rm -rf ~'", true },
        // Whole-tool block
        { "shell", "echo hi", true },
        { "write_file", "anything", false },
    };

    [Theory]
    [MemberData(nameof(BlockCases))]
    public void Block_lists_deny_if_any_part_matches_also_after_unwrapping(string pattern, string command, bool blocked)
    {
        var match = ApprovalMatcher.FindBlock(ApprovalMatcher.ParseAll([pattern]), "shell", command, ApprovalKeyKind.ShellCommand);
        (match is not null).ShouldBe(blocked, $"'{command}' with {pattern}");
        if (blocked)
        {
            match!.Rule.ShouldBe(pattern);
        }
    }

    [Fact]
    public void Key_patterns_never_match_calls_without_a_key()
    {
        var list = ApprovalMatcher.ParseAll(["web_fetch(*)"]);
        ApprovalMatcher.FindAllow(list, "web_fetch", null, ApprovalKeyKind.Value).ShouldBeNull();
        ApprovalMatcher.FindBlock(list, "web_fetch", null, ApprovalKeyKind.Value).ShouldBeNull();
    }

    [Theory]
    [InlineData("write_file(workspace/docs/*)", "write_file", "workspace/docs/readme.md", true)]
    [InlineData("write_file(workspace/docs/*)", "write_file", "workspace/src/a.cs", false)]
    [InlineData("browser_navigate(*.wikipedia.org)", "browser_navigate", "en.wikipedia.org", true)]
    [InlineData("mcp__github__*", "mcp__github__create_issue", null, true)]
    [InlineData("mcp__github__*", "mcp__gitlab__create_issue", null, false)]
    // Values (paths, hosts) are not split: a ';' in a path is just a character
    [InlineData("write_file(a;b)", "write_file", "a;b", true)]
    [InlineData("cli.*", "cli.Bash", "ls", true)]
    [InlineData("cli.Edit(/home/agent/workspace/*)", "cli.Edit", "/etc/hosts", false)]
    public void Value_keys_match_as_a_whole(string pattern, string tool, string? key, bool allowed) =>
        (ApprovalMatcher.FindAllow(ApprovalMatcher.ParseAll([pattern]), tool, key, ApprovalKeyKind.Value) is not null).ShouldBe(allowed);

    [Fact]
    public void Invalid_patterns_in_a_list_are_skipped_and_reported_by_the_validator()
    {
        ApprovalMatcher.ParseAll(["shell(rm *", "read_file"]).Select(p => p.Text).ShouldBe(["read_file"]);
        var config = new AgentConfig { Approval = new ApprovalPolicy { Allow = ["read_file", "shell("], Block = ["(x)"] } };
        var result = AgentConfigValidator.Validate(config, new AgentReferenceFacts());
        result.Errors.Select(e => e.Field).ShouldBe(["approval.allow[1]", "approval.block[0]"], ignoreOrder: true);
        result.Errors.ShouldAllBe(e => e.Code == "invalid_pattern");
    }
}
