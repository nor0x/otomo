using Otomo.App.Shared.Platform;
using Otomo.App.Shared.WebHost;
using Shouldly;

namespace Otomo.App.Shared.Tests;

/// <summary>
/// The platform-neutral parts of the Windows app's start (D62): the link in a command line a second instance hands over,
/// and the <c>otomo://</c> registration the unpackaged app writes.
/// </summary>
public sealed class WindowsLaunchTests
{
    [Theory]
    [InlineData("", new string[0])]
    [InlineData("   ", new string[0])]
    [InlineData(@"C:\otomo\Otomo.App.exe", new[] { @"C:\otomo\Otomo.App.exe" })]
    [InlineData(@"""C:\Program Files\otomo\Otomo.App.exe"" ""otomo://open?route=/inbox""",
        new[] { @"C:\Program Files\otomo\Otomo.App.exe", "otomo://open?route=/inbox" })]
    [InlineData("a  b\tc", new[] { "a", "b", "c" })]
    [InlineData(@"""""", new[] { "" })]
    [InlineData(@"a\\b", new[] { @"a\\b" })]
    [InlineData(@"""a\\"" b", new[] { @"a\", "b" })]
    [InlineData(@"a\""b", new[] { @"a""b" })]
    [InlineData(@"""a """" b""", new[] { @"a "" b" })]
    [InlineData(@"""unterminated quote", new[] { "unterminated quote" })]
    public void Command_lines_are_split_as_Windows_does(string commandLine, string[] expected) =>
        CommandLineLinks.SplitWindows(commandLine).ShouldBe(expected);

    [Fact]
    public void The_last_accepted_link_of_a_command_line_wins()
    {
        var args = CommandLineLinks.SplitWindows(
            @"""C:\otomo\Otomo.App.exe"" otomo://open?route=/agents ""otomo://open?route=/inbox"" --flag");

        CommandLineLinks.Find(args, out var hadLink).ShouldBe("otomo://open?route=/inbox");
        hadLink.ShouldBeTrue();
    }

    [Theory]
    [InlineData("otomo://open?route=//evil.example")]
    [InlineData("otomo://open?route=javascript:alert(1)")]
    [InlineData("OTOMO:whatever")]
    public void Links_the_app_refuses_are_not_returned(string link)
    {
        CommandLineLinks.Find(["Otomo.App.exe", link], out var hadLink).ShouldBeNull();
        hadLink.ShouldBeTrue();
    }

    [Fact]
    public void A_refused_link_does_not_hide_an_earlier_accepted_one()
    {
        CommandLineLinks.Find(["otomo://open?route=/inbox", "otomo://open?route=//evil.example"], out _)
            .ShouldBe("otomo://open?route=/inbox");
    }

    [Fact]
    public void Arguments_without_a_link_give_none()
    {
        CommandLineLinks.Find(["Otomo.App.exe", "https://example.com", "--otomo://x"], out var hadLink).ShouldBeNull();
        hadLink.ShouldBeFalse();
    }

    [Fact]
    public void The_registration_points_at_the_executable_with_the_link_as_one_argument()
    {
        var values = WindowsProtocolRegistration.Values(@"C:\Users\a b\otomo\Otomo.App.exe");

        WindowsProtocolRegistration.KeyPath.ShouldBe(@"Software\Classes\otomo");
        values.ShouldBe(
        [
            new RegistryStringValue("", "", "URL:otomo"),
            new RegistryStringValue("", "URL Protocol", ""),
            new RegistryStringValue("DefaultIcon", "", @"""C:\Users\a b\otomo\Otomo.App.exe"",0"),
            new RegistryStringValue(@"shell\open\command", "", @"""C:\Users\a b\otomo\Otomo.App.exe"" ""%1"""),
        ]);
    }

    [Theory]
    [InlineData("")]
    [InlineData(@"C:\a""b\Otomo.App.exe")]
    public void The_registration_refuses_paths_it_cannot_quote(string path) =>
        Should.Throw<ArgumentException>(() => WindowsProtocolRegistration.Values(path));

    [Fact]
    public void The_registered_command_line_hands_the_link_back_as_one_argument()
    {
        var command = WindowsProtocolRegistration.Values(@"C:\otomo\Otomo.App.exe")[^1].Data
            .Replace("%1", "otomo://open?route=/agents/a/threads/b", StringComparison.Ordinal);

        CommandLineLinks.Find(CommandLineLinks.SplitWindows(command), out _).ShouldBe("otomo://open?route=/agents/a/threads/b");
    }
}
