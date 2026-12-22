// TheCircleIsTheCentrepieceTests.cs
//
// Circle AI is audio first, and the circle on Home is what you press to talk to it: "the audiogram is the centre piece
// and therefore cannot be small" (the owner, 2026-12-18). It was a fixed 200 points - under half the width of AngelDust's
// screen, just over half of the P30's - and smaller on AngelDust only because that screen is set to fewer pixels a point.
// SOURCE-LEVEL, because a test renders no pixels: what it can hold is that the size comes from the screen.

namespace CircleAI.Samples.Ui.Tests;

public sealed class TheCircleIsTheCentrepieceTests
{
    [Fact]
    public void Homes_circle_is_sized_by_the_screen_and_not_in_fixed_points()
    {
        var css = File.ReadAllText(Path.Combine(SourceTree.SharedUi, "Pages", "Home.razor.css"));
        var at = css.IndexOf(".hero {", StringComparison.Ordinal);
        Assert.True(at >= 0, "Home.razor.css has no .hero rule");
        var hero = css[at..css.IndexOf('}', at)];

        Assert.Contains("width: min(80vw, 40vh);", hero);      // four fifths of the width, two fifths of the height at most
        Assert.Contains("aspect-ratio: 1;", hero);             // a circle, whatever the screen
        Assert.DoesNotContain("px,", hero);                    // no fixed size in front of the screen's own
    }
}
