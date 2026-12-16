// TranscribeLeftAndBackTests.cs
//
// What was taken down, across the screens a person goes to next.
//
// Found on the P30 on 2026-12-16 by the owner, who said one sentence, pressed Stop and went Home: the screen they came
// back to said "Take down what is said", over a Start button. The words were on the phone, and nothing anybody could tap
// led to them. Each of these leaves the page the way the app does, by taking it down.

using Bunit;
using CircleAI.Assistant;
using CircleAI.Samples.Shared.Pages;
using Microsoft.Extensions.DependencyInjection;

namespace CircleAI.Samples.Ui.Tests;

public class TranscribeLeftAndBackTests : TestContext
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(5);

    private const string Said = "The meeting is on Thursday at half past nine.";

    private FakeConversation Wire(FakeConversation talk, bool held = true)
    {
        this.WireEverything();
        Services.AddSingleton<IConversation>(talk);
        Services.AddSingleton<IKeepsTranscripts>(new Filing());
        if (held) Services.AddSingleton(new TranscribedSoFar());
        return talk;
    }

    private static void StartAndStop(IRenderedComponent<Transcribe> page, FakeConversation talk, int session)
    {
        page.Find("button.record").Click();
        page.WaitForAssertion(() => Assert.Equal(session, talk.Sessions), Soon);
        page.Find("button.record").Click();
    }

    private static void Leave(IRenderedComponent<Transcribe> page) => page.InvokeAsync(page.Instance.Dispose);

    private static List<string> Lines(IRenderedComponent<Transcribe> page) =>
        [.. page.FindAll(".lines .line").Select(l => l.TextContent.Trim())];

    [Fact]
    public void The_words_are_still_there_after_leaving_and_coming_back()
    {
        var talk = Wire(new FakeConversation { SessionText = Said });
        var page = RenderComponent<Transcribe>();
        StartAndStop(page, talk, session: 1);
        page.WaitForAssertion(() => Assert.Equal([Said], Lines(page)), Soon);

        Leave(page);
        var back = RenderComponent<Transcribe>();

        Assert.Equal([Said], Lines(back));
        Assert.DoesNotContain("Take down what is said", back.Markup, StringComparison.Ordinal);
        Assert.Equal("Carry on", back.Find("button.record").TextContent.Trim());
        Assert.Equal("find", back.Find("a.kept-here").GetAttribute("href"));   // and where they were filed

        // And the next part goes under them.
        StartAndStop(back, talk, session: 2);
        back.WaitForAssertion(() => Assert.Equal(2, Lines(back).Count), Soon);
    }

    // LEAVING STOPS THE RECORDING, and reading it back takes a moment: the words arrive after the page has gone.
    [Fact]
    public void Words_read_back_after_the_screen_was_left_are_on_it_when_it_is_opened_again()
    {
        var talk = Wire(new FakeConversation { SessionText = Said });
        var page = RenderComponent<Transcribe>();
        page.Find("button.record").Click();
        page.WaitForAssertion(() => Assert.Equal(1, talk.Sessions), Soon);

        Leave(page);
        var back = RenderComponent<Transcribe>();

        back.WaitForAssertion(() => Assert.Equal([Said], Lines(back)), Soon);
        Assert.Equal("Carry on", back.Find("button.record").TextContent.Trim());
        Assert.Empty(back.FindAll(".status"));
    }

    [Fact]
    public void Clear_empties_it_and_it_stays_empty()
    {
        var talk = Wire(new FakeConversation { SessionText = Said });
        var page = RenderComponent<Transcribe>();
        StartAndStop(page, talk, session: 1);
        page.WaitForAssertion(() => Assert.Equal([Said], Lines(page)), Soon);

        page.Find("button.clear").Click();
        Leave(page);
        var back = RenderComponent<Transcribe>();

        Assert.Empty(back.FindAll(".lines .line"));
        Assert.Contains("Take down what is said", back.Markup, StringComparison.Ordinal);
        Assert.Equal("Start", back.Find("button.record").TextContent.Trim());
    }

    [Fact]
    public void A_head_that_holds_none_gives_each_page_its_own()
    {
        var talk = Wire(new FakeConversation { SessionText = Said }, held: false);
        var page = RenderComponent<Transcribe>();
        StartAndStop(page, talk, session: 1);
        page.WaitForAssertion(() => Assert.Equal([Said], Lines(page)), Soon);

        Leave(page);

        Assert.Empty(RenderComponent<Transcribe>().FindAll(".lines .line"));
    }

    /// <summary>A store that files whatever it is handed.</summary>
    private sealed class Filing : IKeepsTranscripts
    {
        public Task<string> KeepAsync(string title, Transcript transcript, CancellationToken ct = default) => Task.FromResult("kept-1");
        public Task<IReadOnlyList<SavedTranscript>> AllAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<SavedTranscript>>([]);
        public Task<SavedTranscript?> GetAsync(string id, CancellationToken ct = default) => Task.FromResult<SavedTranscript?>(null);
        public Task<bool> ForgetAsync(string id, CancellationToken ct = default) => Task.FromResult(false);
    }
}
