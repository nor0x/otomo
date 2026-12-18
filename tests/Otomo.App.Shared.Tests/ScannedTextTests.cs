using Otomo.App.Shared.Bridge;
using Otomo.App.Shared.Platform;
using Shouldly;

namespace Otomo.App.Shared.Tests;

public class ScannedTextTests
{
    private const string Link = "otomo://pair?url=aHR0cHM6Ly9vdG9tby5leGFtcGxl&code=K7QP-M3XD";

    [Fact]
    public void Text_of_1_to_4096_characters_is_usable()
    {
        ScannedText.IsUsable("x").ShouldBeTrue();
        ScannedText.IsUsable(Link).ShouldBeTrue();
        ScannedText.IsUsable(new string('x', ScannedText.MaxLength)).ShouldBeTrue();
    }

    [Fact]
    public void Nothing_empty_or_longer_text_is_not_usable()
    {
        ScannedText.IsUsable(null).ShouldBeFalse();
        ScannedText.IsUsable("").ShouldBeFalse();
        ScannedText.IsUsable(new string('x', ScannedText.MaxLength + 1)).ShouldBeFalse();
    }

    [Fact]
    public void A_frame_gives_its_first_usable_text_and_skips_the_rest()
    {
        ScannedText.FirstUsable([null, "", new string('x', ScannedText.MaxLength + 1), Link, "other"]).ShouldBe(Link);
        ScannedText.FirstUsable([]).ShouldBeNull();
        ScannedText.FirstUsable([null, new string('x', ScannedText.MaxLength + 1)]).ShouldBeNull();
    }

    [Fact]
    public void The_bridge_uses_the_same_limit() => NativeBridgeTarget.MaxScannedTextLength.ShouldBe(ScannedText.MaxLength);
}
