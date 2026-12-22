// ForgetMeScreenTests.cs
//
// What the You screen says after "Forget me" is what was found, not what was hoped.
//
// It said "Everything it knew about you is gone from this phone" after deleting the profile alone (2026-12-16).

using Bunit;
using CircleAI.Assistant;
using Microsoft.Extensions.DependencyInjection;

namespace CircleAI.Samples.Ui.Tests;

public class ForgetMeScreenTests : TestContext
{
    private static Forgets Place(string holds, Func<bool> forget) => new(holds, forget);

    private IRenderedComponent<CircleAI.Samples.Shared.Pages.You> Pressed(params IForgets[] places)
    {
        this.WireEverything();
        foreach (var place in places) Services.AddSingleton(place);
        var cut = RenderComponent<CircleAI.Samples.Shared.Pages.You>();
        cut.FindAll("button").Single(b => b.TextContent.Contains("Forget me", StringComparison.Ordinal)).Click();
        Assert.Contains("what you have told it", cut.Find(".confirm-text").TextContent, StringComparison.Ordinal);
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Delete it").Click();
        return cut;
    }

    [Fact]
    public void Every_place_is_emptied_and_only_then_is_it_said_to_be_gone()
    {
        var emptied = new List<string>();
        var cut = Pressed(
            Place("what you have told the assistant", () => { emptied.Add("told"); return true; }),
            Place("the words of your recordings", () => { emptied.Add("recordings"); return true; }));

        cut.WaitForAssertion(() => Assert.Equal("Everything it knew about you is gone from this phone. Your settings are as they were.",
                                                cut.Find(".said").TextContent.Trim()));
        Assert.Equal(["told", "recordings"], emptied);
        Assert.Empty(cut.FindAll(".confirm"));
    }

    [Fact]
    public void What_could_not_be_deleted_is_named_and_the_button_stays()
    {
        var cut = Pressed(
            Place("what you have told the assistant", () => false),
            Place("the words of your recordings", () => true));

        cut.WaitForAssertion(() => Assert.Equal("I couldn't delete what you have told the assistant. Everything else is gone. Please try again.",
                                                cut.Find(".said").TextContent.Trim()));
        Assert.Single(cut.FindAll(".confirm .danger"));
    }
}
