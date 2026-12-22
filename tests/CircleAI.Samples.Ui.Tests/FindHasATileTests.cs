// FindHasATileTests.cs
//
// Find is on the Services screen, beside "Look it up": one searches the web, the other what this phone was told and recorded.
//
// The screen was there and nothing a person could tap led to it: a spoken "find" did, and a link shown right after a recording.
// On 2026-12-16, checking on the P30 that a recording could be found again, neither was at hand, and the owner had to say
// "Search my memory" three times before the phone heard it.

using Bunit;
using Bunit.TestDoubles;
using CircleAI.Assistant;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace CircleAI.Samples.Ui.Tests;

public class FindHasATileTests : TestContext
{
    [Fact]
    public void Find_is_a_tile_beside_look_it_up_and_opens_its_own_screen()
    {
        this.WireEverything();
        var cut = RenderComponent<CircleAI.Samples.Shared.Pages.Services>();

        var group = Capabilities.All.ToList().FindIndex(g => g.Items.Any(c => c.Title == "Look it up"));
        cut.FindAll("button.panel-head").ToList()[group].Click();
        var tiles = cut.FindAll("button.tile .tile-label").Select(t => t.TextContent.Trim()).ToList();
        Assert.Equal(tiles.IndexOf("Look it up") + 1, tiles.IndexOf("Find"));

        cut.FindAll("button.tile").ToList().Single(b => b.QuerySelector(".tile-label")!.TextContent.Trim() == "Find").Click();
        Assert.EndsWith("/find", Services.GetRequiredService<NavigationManager>().Uri, StringComparison.Ordinal);
    }
}
