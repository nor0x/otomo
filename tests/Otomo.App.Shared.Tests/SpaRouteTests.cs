using Otomo.App.Shared.Files;
using Otomo.App.Shared.WebHost;
using Shouldly;

namespace Otomo.App.Shared.Tests;

public class SpaRouteTests
{
    [Theory]
    [InlineData("/")]
    [InlineData("/inbox")]
    [InlineData("/agents/0193f1c2/threads/0193f1c3?entry=5#bottom")]
    [InlineData("/search?q=a%20b")]
    public void Routes_on_the_pages_own_origin_are_valid(string route) => SpaRoute.IsValid(route).ShouldBeTrue();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("inbox")]
    [InlineData("//evil.example")]
    [InlineData("/\\evil.example")]
    [InlineData("/a\\b")]
    [InlineData("https://evil.example/")]
    [InlineData("javascript:alert(1)")]
    [InlineData("/a b")]
    [InlineData("/a\tb")]
    [InlineData("/a\nb")]
    [InlineData("/a\u0000b")]
    [InlineData("/a\u0085b")]
    [InlineData("/a\u2028b")]
    public void Other_strings_are_not_routes(string? route) => SpaRoute.IsValid(route).ShouldBeFalse();

    [Fact]
    public void Routes_have_a_length_limit()
    {
        SpaRoute.IsValid("/" + new string('a', SpaRoute.MaxLength - 1)).ShouldBeTrue();
        SpaRoute.IsValid("/" + new string('a', SpaRoute.MaxLength)).ShouldBeFalse();
    }

    [Theory]
    [InlineData("photo.JPG", "image/jpeg")]
    [InlineData("notes.md", "text/markdown")]
    [InlineData("report.docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document")]
    [InlineData("archive", "application/octet-stream")]
    [InlineData("x.unknown", "application/octet-stream")]
    public void Content_types_come_from_the_extension(string name, string type) => FileContentTypes.FromFileName(name).ShouldBe(type);
}
