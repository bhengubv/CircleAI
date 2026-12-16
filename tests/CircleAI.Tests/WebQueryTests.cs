// WebQueryTests.cs
//
// WHAT LEAVES THE PHONE WHEN THE WEB IS SEARCHED: the thing to look up, and nothing that came with it.
//
// Found on 2026-12-16 by driving the app on the P30 and then reading the path its search had taken. An
// app's tool turn crossed the link as one string, the service searched for all of that string, and the
// string could begin with what the app remembers about the person. The search seen that day was clean -
// thirty characters, the question and no more - so these pin the rule and not a leak that was caught.

using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using CircleAI.Assistant;
using CircleAI.Core;
using CircleAI.Hosting;
using Xunit;

namespace CircleAI.Tests;

public sealed class WebQueryTests
{
    [Theory]
    // The order is not part of what is looked up.
    [InlineData("Search the web: do lions purr?", "do lions purr?")]
    [InlineData("search the web for cheap flights to Durban", "cheap flights to Durban")]
    [InlineData("Please can you search online for a plumber in Soweto", "a plumber in Soweto")]
    [InlineData("Do a web search about maize prices", "maize prices")]
    [InlineData("Search the internet and tell me who won the match", "who won the match")]
    [InlineData("Who won the match? Search the web.", "Who won the match?")]
    [InlineData("How tall is Table Mountain, look it up online please", "How tall is Table Mountain")]
    [InlineData("How tall is Table Mountain? Please look it up online", "How tall is Table Mountain?")]
    // A question with no order in it is looked up as it was asked.
    [InlineData("What is the weather in Cape Town tomorrow?", "What is the weather in Cape Town tomorrow?")]
    [InlineData("latest news", "latest news")]
    // "research online" is not an order to search.
    [InlineData("Tell me the news about research online", "Tell me the news about research online")]
    public void Only_the_words_to_look_up_are_looked_up(string asked, string looked)
        => Assert.Equal(looked, WebQuery.From(asked));

    [Theory]
    [InlineData("Search the web")]
    [InlineData("web search")]
    public void An_order_with_nothing_after_it_is_looked_up_as_it_stands(string asked)
        => Assert.Equal(asked, WebQuery.From(asked));

    [Fact]
    public void What_the_app_remembers_about_the_person_never_goes_with_it()
    {
        const string question = "What is the weather like in Pretoria today?";
        var composed = Recalling.Ask(question, [new Remembered("I live at 12 Church Street, Pretoria", 1.0), new Remembered("My name is Thabo", 1.0)]);
        Assert.Contains("Church Street", composed);   // it is in front of the question, as the model reads it

        Assert.Equal(question, WebQuery.From(composed));

        // NOR UNDER A SUBJECT'S FRAMING, which stands in front of the facts and hides their heading.
        var framed = DomainPacks.Frame("Travel", composed);
        Assert.NotEqual(composed, framed);
        Assert.Equal(question, WebQuery.From(framed));
    }

    [Fact]
    public async Task The_engines_own_search_is_handed_those_words_and_no_others()
    {
        var brain = new SearchingBrain();
        var composed = Recalling.Ask("Search the web for flights to Durban", [new Remembered("I fly to Durban to see my daughter", 1.0)]);

        // Both the prompt and - as an older app sends it - the question carry the facts.
        await ToolTurn.TryRunAsync(brain, composed, composed);

        var search = Assert.Single(brain.Searched);
        Assert.Equal("flights to Durban", search);
    }

    [Fact]
    public async Task What_the_app_remembers_never_decides_that_a_question_needs_the_web()
    {
        // ASKED ABOUT THE TIDES, AND SEARCHED FOR, BECAUSE THE PERSON ONCE SAID THEY READ THE NEWS. An app that sends one
        // string sends its remembered facts with it, and a word in one of them was enough.
        var brain = new SearchingBrain();
        var composed = Recalling.Ask("Why are there two tides a day?", [new Remembered("I read the news every morning", 1.0), new Remembered("My phone battery is old", 1.0)]);

        // The question is the model's to answer, so this brain - which only searches - says it was asked.
        await Assert.ThrowsAsync<InvalidOperationException>(() => ToolTurn.TryRunAsync(brain, composed, composed));
        Assert.Empty(brain.Searched);
    }

    private sealed class SearchingBrain : IAIService
    {
        public readonly List<string> Searched = [];
        public bool IsReady => true;
        public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<string> AskAsync(string question, CancellationToken ct = default) => throw new InvalidOperationException("the model was asked");
        public Task<string> ChatAsync(IReadOnlyList<CircleAI.Inference.ChatMessage> messages, CircleAI.Inference.GenerationOptions? options = null, CancellationToken ct = default)
            => throw new InvalidOperationException("the model was asked");
        public IAsyncEnumerable<string> StreamAsync(IReadOnlyList<CircleAI.Inference.ChatMessage> messages, CircleAI.Inference.GenerationOptions? options = null, CancellationToken ct = default)
            => throw new InvalidOperationException("the model was asked");
        public Task<string> AgenticChatAsync(string prompt, CircleAI.Inference.GenerationOptions? options = null, CancellationToken ct = default)
            => throw new InvalidOperationException("the model was asked");
        public Task<CircleAI.Tools.ToolResult> InvokeToolAsync(CircleAI.Tools.ToolInvocation invocation, CancellationToken ct = default)
        {
            Assert.Equal("web_search", invocation.ToolName);
            Searched.Add((string)invocation.Arguments["query"]!);
            return Task.FromResult(CircleAI.Tools.ToolResult.Ok("web_search", "results"));
        }
        public Task SubmitFeedbackAsync(CircleAI.Memory.FeedbackSignal signal, CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task A_long_result_ends_between_two_words()
    {
        // The P30 read back "...questions about wildlife tha…", cut at the 220th character.
        var words = string.Join(' ', System.Linq.Enumerable.Repeat("wildlife", 60));
        var page = $"<a class=\"result__a\" href=\"#\">Do lions purr?</a><a class=\"result__snippet\" href=\"#\">{words}</a>";

        var said = await WebSearch.SearchAsync("do lions purr", (_, _) => Task.FromResult((HttpStatusCode.OK, page)), TimeSpan.Zero, CancellationToken.None);

        Assert.StartsWith("Web results for \"do lions purr\":", said, StringComparison.Ordinal);
        Assert.EndsWith(" wildlife…", said, StringComparison.Ordinal);
    }
}
