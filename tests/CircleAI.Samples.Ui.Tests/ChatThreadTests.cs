// ChatThreadTests.cs
//
// The typed conversation, across the screens a person goes to while it is being answered.
//
// Found by hand on the P30 on 2026-12-16. A question took a minute; the person went to Home while it was
// being answered; the answer arrived; and on coming back the chat was empty - the question and its answer
// both gone. Each of these leaves the page the way the app does, by taking it down.

using Bunit;
using CircleAI.Assistant;
using CircleAI.Assistant.Requests;
using CircleAI.Samples.Shared.Pages;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace CircleAI.Samples.Ui.Tests;

public class ChatThreadTests : TestContext
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(5);

    /// <summary>A brain that answers when the test says so, and remembers what it was told.</summary>
    private sealed class SlowBrain : IBrain
    {
        private readonly TaskCompletionSource<string> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public readonly List<(string Prompt, string? Question)> Asked = [];

        /// <summary>How many times a page asked what had arrived while the app was closed.</summary>
        public int Collected;

        public void Answer(string text) => _answer.TrySetResult(text);

        public int MaxImageEdge => 0;
        public Task<BrainState> StateAsync(CancellationToken ct = default) => Task.FromResult(new BrainState(true, ""));
        public Task<string> AskAsync(string prompt, Action<string>? token = null, CancellationToken ct = default) =>
            AskAsync(prompt, null, token, ct);

        public async Task<string> AskAsync(string prompt, string? question, Action<string>? token = null, CancellationToken ct = default)
        {
            Asked.Add((prompt, question));
            var text = await _answer.Task;
            token?.Invoke(text);
            return text;
        }

        public Task<string> SeeAsync(string question, byte[] image, Action<string>? token = null, CancellationToken ct = default) => Task.FromResult("");
        public Task<string> AskWithToolsAsync(string prompt, CancellationToken ct = default) => Task.FromResult("");

        public Task<IReadOnlyList<(string Question, string Answer)>> CollectUnseenAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref Collected);
            return Task.FromResult<IReadOnlyList<(string, string)>>([]);
        }
    }

    private void Wire(IBrain brain, ChatThread? thread = null)
    {
        this.WireEverything();
        Services.AddSingleton(brain);
        if (thread is not null) Services.AddSingleton(thread);
    }

    private static List<string> Bubbles(IRenderedComponent<Chat> chat) =>
        [.. chat.FindAll(".bubble").Select(b => b.TextContent.Trim())];

    private static void Ask(IRenderedComponent<Chat> chat, string words)
    {
        chat.Find("input.input").Input(words);
        chat.Find("button.send").Click();
    }

    [Fact]
    public void The_conversation_is_still_there_after_going_to_another_screen_and_back()
    {
        Wire(new FakeBrain { Answer = "The capital of Kenya is Nairobi." }, new ChatThread());
        var chat = RenderComponent<Chat>();
        Ask(chat, "What is the capital of Kenya?");
        chat.WaitForAssertion(() => Assert.Equal(2, Bubbles(chat).Count), Soon);

        DisposeComponents();

        var again = RenderComponent<Chat>();
        again.WaitForAssertion(() => Assert.Equal(
            ["What is the capital of Kenya?", "The capital of Kenya is Nairobi."], Bubbles(again)), Soon);
    }

    [Fact]
    public void An_answer_that_arrives_while_another_screen_is_open_is_there_on_coming_back()
    {
        var brain = new SlowBrain();
        var thread = new ChatThread();
        Wire(brain, thread);
        var chat = RenderComponent<Chat>();
        Ask(chat, "Explain in two sentences how rain forms");
        chat.WaitForAssertion(() => Assert.Single(brain.Asked), Soon);

        DisposeComponents();
        brain.Answer("Water rises as vapour, cools, and falls as rain.");
        Assert.True(SpinWait.SpinUntil(() => !thread.Busy, Soon), "the turn never ended once its page was gone");

        var again = RenderComponent<Chat>();
        again.WaitForAssertion(() => Assert.Equal(
            ["Explain in two sentences how rain forms", "Water rises as vapour, cools, and falls as rain."], Bubbles(again)), Soon);
        Assert.False(again.Find("button.send").HasAttribute("disabled"));
    }

    [Fact]
    public void Coming_back_before_the_answer_shows_it_is_on_its_way_and_then_shows_it()
    {
        var brain = new SlowBrain();
        Wire(brain, new ChatThread());
        var chat = RenderComponent<Chat>();
        Ask(chat, "How far away is the moon?");
        chat.WaitForAssertion(() => Assert.Single(brain.Asked), Soon);
        var collected = brain.Collected;

        DisposeComponents();
        var again = RenderComponent<Chat>();

        // Still being answered: the dots are up and a second question waits for the first.
        again.WaitForAssertion(() => Assert.Single(again.FindAll(".typing")), Soon);
        Assert.True(again.Find("button.send").HasAttribute("disabled"));

        // AND IT IS NOT COLLECTED AS ONE THAT ARRIVED WHILE THE APP WAS CLOSED, or it would be shown twice.
        Assert.Equal(collected, brain.Collected);

        brain.Answer("About 384 000 km.");
        again.WaitForAssertion(() => Assert.Equal(["How far away is the moon?", "About 384 000 km."], Bubbles(again)), Soon);
        again.WaitForAssertion(() => Assert.False(again.Find("button.send").HasAttribute("disabled")), Soon);
    }

    [Fact]
    public void A_head_that_registers_no_conversation_still_has_a_chat()
    {
        // It keeps its turns for as long as the page is open, which is what every head did.
        Wire(new FakeBrain { Answer = "Yes." });
        var chat = RenderComponent<Chat>();

        Ask(chat, "Are you there?");

        chat.WaitForAssertion(() => Assert.Equal(["Are you there?", "Yes."], Bubbles(chat)), Soon);
    }

    [Fact]
    public void What_a_person_asked_reaches_the_brain_apart_from_the_subject_in_front_of_it()
    {
        // The Health tile: 24 letters typed, 449 sent, and nothing to say which of them were the question.
        var brain = new SlowBrain();
        Wire(brain, new ChatThread());
        Services.GetRequiredService<NavigationManager>().NavigateTo("chat?ask=I%20have%20a%20health%20question&domain=Healthcare");
        var chat = RenderComponent<Chat>();
        chat.WaitForAssertion(() => Assert.Equal("I have a health question", chat.Find("input.input").GetAttribute("value")), Soon);

        chat.Find("button.send").Click();

        chat.WaitForAssertion(() => Assert.Single(brain.Asked), Soon);
        var (prompt, question) = brain.Asked[0];
        Assert.Equal("I have a health question", question);
        Assert.StartsWith(DomainPacks.Framing("Healthcare")!, prompt, StringComparison.Ordinal);
        Assert.EndsWith("I have a health question", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Nothing_the_chat_suggests_is_something_the_phone_says_it_cannot_do()
    {
        // The first suggestion on the screen was "What is the weather like today?", and the service's answer to it
        // is that it cannot see live weather from this phone.
        Wire(new FakeBrain());
        var chat = RenderComponent<Chat>();
        chat.WaitForAssertion(() => Assert.NotEmpty(chat.FindAll(".empty button.suggestion")), Soon);

        foreach (var example in chat.FindAll(".empty button.suggestion").Select(b => b.TextContent.Trim()).ToList())
        {
            var ask = AskRecord.Accept("a1", new AskSubmission("app:1", null, "", AskLane.Foreground, example), DateTimeOffset.UtcNow);
            Assert.Null(await new NoLiveDataShortcut().TryAnswerAsync(ask, default));
            Assert.Null(await new NotYetShortcut().TryAnswerAsync(ask, default));
            Assert.Equal(ToolNeed.None, ToolIntent.Classify(example));      // nor does it need the internet
        }
    }

    [Fact]
    public void The_turns_are_one_box_inside_the_one_that_scrolls()
    {
        // What keeps the newest turn in view is a scrolling box that runs from its bottom end (Chat.razor.css), and
        // that turns the order of its CHILDREN around - so the turns have to be inside one child, in their own order.
        Wire(new FakeBrain { Answer = "Nairobi." }, new ChatThread());
        var chat = RenderComponent<Chat>();
        Ask(chat, "What is the capital of Kenya?");
        chat.WaitForAssertion(() => Assert.Equal(2, Bubbles(chat).Count), Soon);

        var inside = Assert.Single(chat.Find(".turns").Children);
        Assert.Contains("turns-in", inside.ClassList);
        Assert.Equal(["row-mine", "row-its"], inside.Children.Select(r => r.ClassList.Last()));
    }
}
