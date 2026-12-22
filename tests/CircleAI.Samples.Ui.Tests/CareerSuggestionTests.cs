using Bunit;
using CircleAI.Assistant;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using CareerScreen = CircleAI.Samples.Shared.Pages.Career;

namespace CircleAI.Samples.Ui.Tests;

// The suggest-and-confirm path on the CV screen: the model only ever PROPOSES, and
// the person's tap decides whose words are on the CV. What they said is there at once;
// the offer comes after it. Driven with a fake that RETURNS a
// suggestion, because the default fake returns null - which renders the screen exactly
// as before and never exercises the offer at all. That gap is how a feature ships
// "wired but never run".
public class CareerSuggestionTests : TestContext
{
    private FakeCareer Wire(string? suggestion)
    {
        this.WireEverything();
        var career = new FakeCareer();
        // Last registration wins, so these replace the defaults WireEverything set.
        Services.AddSingleton<ICareerInterview>(career);
        Services.AddSingleton<ICareerArticulator>(new FakeArticulator { Suggestion = suggestion });
        return career;
    }

    private static void Press(IRenderedComponent<CareerScreen> cut, string label) =>
        cut.FindAll("button").Single(b => b.TextContent.Trim() == label).Click();

    [Fact]
    public void It_offers_a_clearer_wording_and_puts_none_of_it_on_the_CV()
    {
        var career = Wire("Motor mechanic");
        var cut = RenderComponent<CareerScreen>();

        cut.Find("input.answer").Input("i fix cars");
        Press(cut, "Next");

        // The offer is on screen with their own words under it, and their own words are
        // what is on the CV - the choice is still theirs.
        cut.WaitForAssertion(() => Assert.Contains("Motor mechanic", cut.Markup));
        Assert.Contains("A clearer way to say it", cut.Markup);
        Assert.Contains("You said: i fix cars", cut.Markup);
        Assert.Equal("i fix cars", career.Stored);
    }

    [Fact]
    public void Use_this_stores_the_models_wording()
    {
        var career = Wire("Motor mechanic");
        var cut = RenderComponent<CareerScreen>();

        cut.Find("input.answer").Input("i fix cars");
        Press(cut, "Next");
        cut.WaitForAssertion(() => Assert.Contains("Motor mechanic", cut.Markup));
        Press(cut, "Use this");

        cut.WaitForAssertion(() => Assert.Equal("Motor mechanic", career.Stored));
        Assert.DoesNotContain("A clearer way to say it", cut.Markup);       // answered, and gone
    }

    [Fact]
    public void Keep_mine_stores_the_persons_own_words()
    {
        var career = Wire("Motor mechanic");
        var cut = RenderComponent<CareerScreen>();

        cut.Find("input.answer").Input("i fix cars");
        Press(cut, "Next");
        cut.WaitForAssertion(() => Assert.Contains("Motor mechanic", cut.Markup));
        Press(cut, "Keep mine");

        cut.WaitForAssertion(() => Assert.DoesNotContain("A clearer way to say it", cut.Markup));
        Assert.Equal("i fix cars", career.Stored);
    }

    [Fact]
    public void No_suggestion_stores_the_answer_and_moves_on()
    {
        // The honest default: a fact field or a busy model yields null, and Next
        // behaves exactly as it always did - store and advance, with no offer.
        var career = Wire(null);
        var cut = RenderComponent<CareerScreen>();

        cut.Find("input.answer").Input("Thabo Mokoena");
        cut.Find("button.btn-primary").Click();

        cut.WaitForAssertion(() => Assert.Equal("Thabo Mokoena", career.Stored));
        Assert.DoesNotContain("A clearer way to say it", cut.Markup);
    }
}
