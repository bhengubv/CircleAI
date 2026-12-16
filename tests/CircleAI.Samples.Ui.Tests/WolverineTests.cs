// WolverineTests.cs
//
// The self-healing dashboard. It reads IHealingView; these drive it with a fake and
// check the things a person comes to it for: the health glance, the autonomy dial
// (shown and settable), the escalations they can clear, the healed feed, and the
// self-check — each on its own tab, with counts on the tabs so nothing hides below a
// fold. Empty states teach rather than alarm.

using System;
using System.Linq;
using Bunit;
using CircleAI.Assistant;
using CircleAI.Samples.Shared.Pages;
using Microsoft.Extensions.DependencyInjection;

namespace CircleAI.Samples.Ui.Tests;

public class WolverineTests : TestContext
{
    FakeHealingView Wire(FakeHealingView view)
    {
        Services.AddSingleton<IHealingView>(view);   // before WireEverything, whose TryAdd keeps it
        this.WireEverything();
        return view;
    }

    static HealingItem Item(string id, string title, string detail,
        string? action = null, string outcome = "Healed", bool needs = false)
        => new(id, DateTimeOffset.UtcNow, title, detail, action, outcome, needs);

    // Switch to a tab by its label (Waiting/Healed carry a trailing count).
    static void Show(IRenderedFragment cut, string tab)
        => cut.FindAll("button.tab").First(b => b.TextContent.Contains(tab, StringComparison.Ordinal)).Click();

    [Fact]
    public void The_health_counts_are_on_the_health_tab()
    {
        Wire(new FakeHealingView
        {
            Health = new HealthSummary(RecentFailures: 5, Healed: 3, NeedsYou: 2,
                                       LastHealed: DateTimeOffset.UtcNow, Autonomy: AutonomyLevel.AutoFixSafe),
        });

        var cut = RenderComponent<Wolverine>();   // Health is the default tab

        var counts = cut.FindAll(".stat-n").Select(e => e.TextContent.Trim()).ToList();
        Assert.Contains("3", counts);
        Assert.Contains("2", counts);
        Assert.Contains("5", counts);
    }

    [Fact]
    public void Counts_ride_the_tabs_so_nothing_hides()
    {
        Wire(new FakeHealingView
        {
            NeedsYou = [Item("a", "x", "y", outcome: "Needs you", needs: true)],
            Healed = [Item("b", "p", "q")],
        });

        var cut = RenderComponent<Wolverine>();

        // Without opening either tab, both counts are visible on the tab row.
        //
        // THE WHOLE LABEL, NOT A PIECE OF IT (2026-12-16). This asked whether each tab held its name and a "1", and
        // "Waiting@if (_needsYou.Count > 0) { 1 }" holds both: that is what the tab said on the P30, with every
        // test here green.
        var labels = cut.FindAll("button.tab")
            .Select(b => string.Join(' ', b.TextContent.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
        Assert.Equal(["Health", "Waiting 1", "Healed 1", "Autonomy"], labels);
        Assert.Equal(2, cut.FindAll("button.tab .pill").Count);
    }

    [Fact]
    public void A_tab_with_nothing_on_it_carries_no_count()
    {
        Wire(new FakeHealingView());

        var labels = RenderComponent<Wolverine>().FindAll("button.tab").Select(b => b.TextContent.Trim());

        Assert.Equal(["Health", "Waiting", "Healed", "Autonomy"], labels);
    }

    [Fact]
    public void The_current_autonomy_is_highlighted()
    {
        Wire(new FakeHealingView { Health = new HealthSummary(0, 0, 0, null, AutonomyLevel.SuggestOnly) });

        var cut = RenderComponent<Wolverine>();
        Show(cut, "Autonomy");

        Assert.Equal("Suggest", cut.Find("button.seg-on").TextContent.Trim());
    }

    [Fact]
    public void Choosing_an_autonomy_level_sets_it()
    {
        var view = Wire(new FakeHealingView { Health = new HealthSummary(0, 0, 0, null, AutonomyLevel.AutoFixSafe) });
        var cut = RenderComponent<Wolverine>();
        Show(cut, "Autonomy");

        cut.FindAll("button.seg-btn").First().Click();   // Off is first

        Assert.Equal(AutonomyLevel.Off, view.SetTo);
    }

    [Fact]
    public void The_boundary_is_shown_with_the_autonomy_control()
    {
        Wire(new FakeHealingView());
        var cut = RenderComponent<Wolverine>();
        Show(cut, "Autonomy");

        Assert.Contains("never touches code, money, or security", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void Escalations_are_listed_and_can_be_marked_handled()
    {
        var view = Wire(new FakeHealingView
        {
            NeedsYou = [Item("ny1", "PayService: connection reset", "Needs a code change",
                             action: "add a null guard", outcome: "Needs you", needs: true)],
        });

        var cut = RenderComponent<Wolverine>();
        Show(cut, "Waiting");

        Assert.Contains("PayService", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("add a null guard", cut.Markup, StringComparison.Ordinal);

        cut.Find("button.strike").Click();
        Assert.Equal("ny1", view.HandledId);
    }

    [Fact]
    public void Healed_items_are_listed()
    {
        Wire(new FakeHealingView { Healed = [Item("h1", "app: out of memory", "auto-fixed — memory")] });

        var cut = RenderComponent<Wolverine>();
        Show(cut, "Healed");

        Assert.Contains("out of memory", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("auto-fixed", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void Empty_lists_teach_rather_than_alarm()
    {
        Wire(new FakeHealingView());
        var cut = RenderComponent<Wolverine>();

        Show(cut, "Waiting");
        Assert.Contains("Nothing needs you", cut.Markup, StringComparison.Ordinal);

        Show(cut, "Healed");
        Assert.Contains("Nothing yet", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void The_self_check_runs_a_failure_through_the_loop()
    {
        var view = Wire(new FakeHealingView());
        var cut = RenderComponent<Wolverine>();   // the check lives on the Health tab (default)

        cut.Find("button.check").Click();

        Assert.Equal(1, view.SelfChecks);
    }

    // ON THE P30 ON 2026-12-16 THE BRAIN TOOK 42 SECONDS OVER IT, and until then nothing on the screen had moved.
    [Theory]
    [InlineData(1, 0, "Checked. It fixed this one itself.")]
    [InlineData(0, 1, "Checked. It left this one for you, under Waiting.")]
    [InlineData(0, 0, "Checked.")]
    public void The_self_check_says_it_is_running_and_then_what_came_of_it(int healed, int needsYou, string said)
    {
        var brain = new TaskCompletionSource();
        var view = Wire(new FakeHealingView
        {
            Health = new HealthSummary(4, 3, 8, DateTimeOffset.UtcNow, AutonomyLevel.AutoFixSafe),
            SelfCheckTakes = () => brain.Task,
        });
        var cut = RenderComponent<Wolverine>();
        Assert.Equal("Run a self-heal check", cut.Find("button.check").TextContent.Trim());

        cut.Find("button.check").Click();

        Assert.Equal("Checking…", cut.Find("button.check").TextContent.Trim());
        Assert.True(cut.Find("button.check").HasAttribute("disabled"));   // a second press is not a second check
        Assert.Empty(cut.FindAll(".check-said"));

        view.Health = view.Health with { Healed = 3 + healed, NeedsYou = 8 + needsYou };
        brain.SetResult();

        cut.WaitForAssertion(() => Assert.Equal(said, cut.Find(".check-said").TextContent.Trim()));
        Assert.Equal("Run a self-heal check", cut.Find("button.check").TextContent.Trim());
        Assert.False(cut.Find("button.check").HasAttribute("disabled"));
    }

    [Fact]
    public void A_self_check_the_service_refused_says_so_and_can_be_tried_again()
    {
        Wire(new FakeHealingView { SelfCheckTakes = () => throw new InvalidOperationException("Circle AI is not reachable.") });
        var cut = RenderComponent<Wolverine>();

        cut.Find("button.check").Click();

        Assert.Equal("The check did not finish. Try it again.", cut.Find(".check-said").TextContent.Trim());
        Assert.False(cut.Find("button.check").HasAttribute("disabled"));
    }
}
