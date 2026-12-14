using Otomo.Sandbox.Contracts;
using Shouldly;

namespace Otomo.Sandbox.Tests;

/// <summary>BR-05: screen input becomes xdotool commands built only from numbers and known key names.</summary>
public sealed class ScreenInputCommandsTests
{
    private static ScreenCommand? T(ScreenInput input) => ScreenInputCommands.Translate(input, 1280, 800);

    [Fact]
    public void Mouse_input_moves_clicks_and_scrolls_inside_the_screen()
    {
        T(new ScreenInput { Type = "mouse", X = 10.4, Y = 20.6, Action = "move" })!.Script.ShouldBe(["mousemove 10 21"]);
        T(new ScreenInput { Type = "mouse", X = 5000, Y = -3, Button = 0, Action = "down" })!.Script.ShouldBe(["mousemove 1279 0", "mousedown 1"]);
        T(new ScreenInput { Type = "mouse", X = 1, Y = 1, Button = 2, Action = "up" })!.Script.ShouldBe(["mousemove 1 1", "mouseup 3"]);
        T(new ScreenInput { Type = "mouse", X = 1, Y = 1, Button = 1, Action = "down" })!.Script.ShouldBe(["mousemove 1 1", "mousedown 2"]);
        T(new ScreenInput { Type = "mouse", X = 1, Y = 1, Action = "wheel", DeltaY = 250 })!.Script.ShouldBe(["mousemove 1 1", "click --repeat 3 5"]);
        T(new ScreenInput { Type = "mouse", X = 1, Y = 1, Action = "wheel", DeltaY = -40 })!.Script.ShouldBe(["mousemove 1 1", "click --repeat 1 4"]);
        T(new ScreenInput { Type = "mouse", X = 1, Y = 1, Action = "wheel", DeltaY = -99999 })!.Script[1].ShouldBe("click --repeat 10 4");
    }

    [Fact]
    public void Keys_map_to_keysyms_and_text_is_typed_as_an_argument()
    {
        T(new ScreenInput { Type = "key", Key = "Enter", Action = "down" })!.Script.ShouldBe(["keydown Return"]);
        T(new ScreenInput { Type = "key", Key = "Control", Action = "down" })!.Script.ShouldBe(["keydown Control_L"]);
        T(new ScreenInput { Type = "key", Key = "a", Action = "up" })!.Script.ShouldBe(["keyup a"]);
        T(new ScreenInput { Type = "key", Key = "?", Action = "down" })!.Script.ShouldBe(["keydown question"]);
        T(new ScreenInput { Type = "key", Key = "F11", Action = "down" })!.Script.ShouldBe(["keydown F11"]);
        var text = T(new ScreenInput { Type = "text", Text = "héllo wörld; exec rm -rf ~\n" })!;
        text.Script.ShouldBeEmpty();
        text.TypeText.ShouldBe("héllo wörld; exec rm -rf ~");
    }

    [Theory]
    [InlineData("mouse", null, "move", null)]               // no coordinates
    [InlineData("mouse", 1.0, "click", null)]               // unknown action
    [InlineData("mouse", 1.0, "down", null, 7)]             // unknown button
    [InlineData("mouse", 1.0, "wheel", null)]               // no delta
    [InlineData("key", null, "down", "a\nexec reboot")]     // injection attempt
    [InlineData("key", null, "down", "F99")]
    [InlineData("key", null, "down", "Unidentified")]
    [InlineData("key", null, "press", "a")]
    [InlineData("text", null, null, null)]
    [InlineData("exec", null, null, "reboot")]
    public void Unusable_input_is_dropped(string type, double? x, string? action, string? key, int? button = null)
    {
        T(new ScreenInput { Type = type, X = x, Y = x, Action = action, Key = key, Button = button, Text = type == "text" ? "" : null }).ShouldBeNull();
        T(new ScreenInput { Type = "text", Text = new string('x', ScreenInputCommands.MaxTextLength + 1) }).ShouldBeNull();
        T(new ScreenInput { Type = "mouse", X = double.NaN, Y = 1, Action = "move" }).ShouldBeNull();
    }

    [Fact]
    public void Every_script_line_is_made_of_safe_tokens()
    {
        foreach (var key in new[] { "Enter", "a", "Z", "0", " ", "~", "ArrowLeft", "F1", "Meta", "AltGraph" })
        {
            var line = T(new ScreenInput { Type = "key", Key = key, Action = "down" })!.Script.Single();
            line.ShouldMatch(@"^key(down|up) [A-Za-z0-9_]+$");
        }
    }
}
