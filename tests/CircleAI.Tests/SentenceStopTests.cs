// SentenceStopTests.cs
//
// STARDUST, 2026-12-13: a search's answer, sized to its time at 4.0 s a token with a quarter of it to spare, met a watch that
// had warmed and wrote 5.2 s a token. It was stopped at its end one word short of its second sentence, and the person got
// the first - finished some forty seconds before the end, every word after it time spent on nothing. An answer now ends on a
// sentence it has finished when the next could not be finished in the time left, at the speed it is being written now.
// Pinned here with no model and no watch; the last test runs the 2B (says SKIPPED without it).

using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using CircleAI.Assistant.Requests;
using CircleAI.Inference;
using CircleAI.Inference.Managed;
using Xunit;
using Xunit.Abstractions;

namespace CircleAI.Tests;

public sealed class SentenceStopTests(ITestOutputHelper output)
{
    // StarDust's answer, as far as its end let it get and as the model would have gone on.
    private const string FirstSentence =
        "The search results indicate there is a topic titled \"Do Lions Actually Purr?\" but no definitive confirmation or contradiction was found in the snippets provided.";
    private const string SecondSentence = " Generally, lions are known to make sounds such as roars and growls rather than purrs.";

    // A sentence split the way a byte-level tokenizer splits one, near enough: a word with the space before it, a mark alone.
    private static List<string> Tokens(string text) =>
        [.. Regex.Matches(text, @"\s*[\p{L}\p{N}']+|\s*[^\s\p{L}\p{N}']").Select(m => m.Value)];

    /// <summary>
    /// An answer written token by token: token i at <paramref name="at"/>(i) seconds, the answer's end at <paramref name="end"/>
    /// seconds. What was written when it ended, or when it ran out of tokens; why it ended; and when.
    /// </summary>
    private static (string Answer, string? Why, double At) Write(IReadOnlyList<string> tokens, Func<int, double> at, double end,
        TimeSpan? remembered = null)
    {
        var zero = 1_000L * Stopwatch.Frequency;   // any reading of the clock
        long Reading(double seconds) => zero + (long)(seconds * Stopwatch.Frequency);

        var stop = new SentenceStop(Reading(end), remembered);
        var answer = new StringBuilder();
        for (var i = 0; i < tokens.Count; i++)
        {
            if (stop.Next(answer, Encoding.UTF8.GetBytes(tokens[i]), Reading(at(i))) is { } why) return (answer.ToString(), why, at(i));
            answer.Append(tokens[i]);
        }
        return (answer.ToString(), null, at(tokens.Count - 1));
    }

    [Fact]
    public void StarDusts_search_answer_ends_on_its_first_sentence_long_before_its_end()
    {
        // 5.2 s a token, and the end where StarDust's came: 38 tokens in, short of the second sentence's end.
        var tokens = Tokens(FirstSentence + SecondSentence);
        Assert.Equal(29, Tokens(FirstSentence).Count);
        double At(int i) => i * 5.2;
        var end = At(37) + 2.6;

        var (answer, why, at) = Write(tokens, At, end);
        output.WriteLine(why ?? "(went on)");

        // Not at the question quoted in the middle of it - "Purr?" and a space - but where it ends, and over forty seconds early.
        Assert.Equal(FirstSentence, answer);
        Assert.True(end - at > 40, $"it ended {end - at:F0} s before its end");

        // The very words the end would have left once the guard took back the sentence it cut: sooner, and nothing lost.
        Assert.Equal(AnswerGuard.WholeSentences(string.Concat(tokens.Take(38))), answer);
    }

    // STARDUST'S ANSWER IN THE 3.9.3 CHECK (2026-12-13), as far as it was let go: the stop took the title's "?" for the end of a
    // sentence, 59 s before the answer's end at 4.6 s a token, and the person was given this - its quote never closed.
    private const string Titled = "The search results indicate there is a blog post titled \"Do Lions Actually Purr?";

    [Fact]
    public void An_answer_does_not_end_inside_a_quote_it_has_not_closed()
    {
        // The title goes on past its question mark, as the watch's did: a word with a capital next.
        var tokens = Tokens(Titled + " The Answer May Surprise You and Other Questions About the Big Cats of Africa\" but it does not say whether they do.");
        double At(int i) => i * 4.563;
        var end = At(Tokens(Titled).Count) + 59;

        var (answer, why, _) = Write(tokens, At, end);

        // Not at "Purr?", nor anywhere else inside the quote: there is no sentence of the answer to end on before its end.
        Assert.Null(why);
        Assert.Equal(string.Concat(tokens), answer);

        // Cut at its end instead - inside the title still - the guard gives what there is: up to the title's own "?", its
        // quote shut.
        var cut = string.Concat(tokens.Where((_, i) => At(i) <= end));
        Assert.EndsWith(" of", cut, StringComparison.Ordinal);
        Assert.Equal(Titled + "\"", AnswerGuard.WholeSentences(cut));
    }

    [Fact]
    public void Once_its_quote_is_shut_an_answer_ends_on_its_sentence_as_any_answer_does()
    {
        var tokens = Tokens(Titled + " The Truth\" says they do not. Lions roar instead of purring.");
        double At(int i) => i * 4.563;

        var (answer, why, _) = Write(tokens, At, end: At(Tokens(Titled).Count) + 59);

        Assert.NotNull(why);
        Assert.Equal(Titled + " The Truth\" says they do not.", answer);
    }

    [Fact]
    public void An_answer_with_time_for_its_next_sentence_goes_on_to_its_own_end()
    {
        var tokens = Tokens(FirstSentence + SecondSentence);

        var (answer, why, _) = Write(tokens, i => i * 4.0, end: 480);

        Assert.Null(why);
        Assert.Equal(FirstSentence + SecondSentence, answer);
    }

    [Fact]
    public void A_watch_writing_slower_by_the_minute_is_timed_at_the_speed_it_writes_now_not_its_average()
    {
        // Ten tokens a sentence; 2 s a token for the first, 6 s from then on as the watch warms. At the second sentence's end
        // the average says 4.2 s a token - room for the next in the 60 s left - and the last eight tokens say 6: no room.
        const string first = "Lions are big cats that live in Africa today.";
        const string second = " They hunt at night and rest in the shade.";
        var tokens = Tokens(first + second + " Cubs stay with their mothers for two years.");
        Assert.Equal((10, 10), (Tokens(first).Count, Tokens(second).Count));
        double At(int i) => i <= 9 ? i * 2.0 : 18 + (i - 9) * 6.0;

        var (answer, why, at) = Write(tokens, At, end: At(20) + 60);

        Assert.Equal(first + second, answer);
        Assert.NotNull(why);
        Assert.Equal(At(20), at);
    }

    [Fact]
    public void Before_an_answer_has_written_enough_to_measure_itself_the_speed_written_before_tells_the_time()
    {
        // "Yes, they do." came in a burst - five tokens in half a second, a draft the trunk took whole - from a brain that
        // wrote 5 s a token on its last answer: a sentence after it needs 50 s, and there are 30.
        var tokens = Tokens("Yes, they do. Lions purr when they are content.");
        double At(int i) => i * 0.1;

        var (answer, why, _) = Write(tokens, At, end: 30, remembered: TimeSpan.FromSeconds(5));

        Assert.Equal("Yes, they do.", answer);
        Assert.NotNull(why);

        // With nothing written before it, the burst is all there is to go by - and by it there is time.
        Assert.Null(Write(tokens, At, end: 30).Why);
    }

    [Fact]
    public void An_answer_with_no_end_has_no_stop_and_one_whose_end_has_come_ends_on_its_first_sentence()
    {
        Assert.Null(SentenceStop.For(null, TimeSpan.FromSeconds(5)));

        static string Written(SentenceStop stop, string text)
        {
            var answer = new StringBuilder();
            foreach (var token in Tokens(text))
            {
                if (stop.Next(answer, Encoding.UTF8.GetBytes(token), Stopwatch.GetTimestamp()) is not null) break;
                answer.Append(token);
            }
            return answer.ToString();
        }

        // On this process's clock, from the clock on the wall.
        Assert.Equal("Lions purr.", Written(SentenceStop.For(DateTimeOffset.UtcNow.AddSeconds(-1), TimeSpan.FromSeconds(1))!, "Lions purr. They also roar."));

        // And an end of "never" is not an overflow that has already passed.
        Assert.Equal("Lions purr. They also roar.", Written(SentenceStop.For(DateTimeOffset.MaxValue, TimeSpan.FromSeconds(1))!, "Lions purr. They also roar."));
    }

    [Theory]
    [InlineData("Lions purr.", " They", true)]
    [InlineData("Do lions purr?", " Yes", true)]
    [InlineData("They roar!", "\n", true)]
    [InlineData("He said \"stop.\"", " Then", true)]                   // closed by a quote
    [InlineData("That is **done.**", " Next", true)]                   // closed by an emphasis
    [InlineData("Sources differ (see above).", " Lions", true)]
    [InlineData("هل تخرخر الأسود؟", " نعم", true)]                     // a script without capitals
    [InlineData("शेर गुर्राते हैं।", " वे", true)]
    [InlineData("東京は日本の首都です。", "大阪", true)]                   // no space after a Japanese stop
    [InlineData("「東京です。", "」", false)]                             // its quote still to close
    [InlineData("Lions purr", " They", false)]                         // no stop
    [InlineData("Lions purr.", "They", false)]                         // no space: "purr.com"
    [InlineData("Lions purr.", " ", false)]                            // a space alone says nothing yet
    [InlineData("Lions purr.", "", false)]                             // nothing yet
    [InlineData("titled \"Do Lions Actually Purr?\"", " but", false)]  // a question quoted mid-sentence (StarDust's)
    [InlineData("titled \"Do Lions Actually Purr?", " The", false)]    // its quote still open (StarDust's, the 3.9.3 check)
    [InlineData("titled \"Do Lions Actually Purr?", "\n", false)]
    [InlineData("titled “Do Lions Purr?", " The", false)]
    [InlineData("titled “Do Lions Purr?”", " The", true)]
    [InlineData("He said \"Stop. Now.\"", " Then", true)]              // a quote of two sentences, shut
    [InlineData("He said \"Stop.", " Now", false)]
    [InlineData("Lions roar (see the study.", " It", false)]          // a bracket still open
    [InlineData("「東京です。", "大阪", false)]
    [InlineData("Size: 6\"\nLions purr.", " They", true)]               // a stray quote holds only its own paragraph
    [InlineData("See point 1) above. Lions purr.", " They", true)]      // a closer with nothing open shuts nothing
    [InlineData("Mix it in step 2.", " Then", false)]                  // the "2." of a list
    [InlineData("Ask Dr.", " Smith", false)]                           // a title
    [InlineData("It is sold in the U.S.", " Army", false)]             // an initial
    [InlineData("Fruit, e.g.", " Apples", false)]
    [InlineData("Wait...", " What", false)]                            // the dots of an ellipsis
    public void What_ends_a_sentence(string answer, string next, bool ends) =>
        Assert.Equal(ends, SentenceStop.EndsASentence(new StringBuilder(answer), Encoding.UTF8.GetBytes(next)));

    [Fact]
    public void The_answers_end_survives_every_copy_of_its_options()
    {
        var by = new DateTimeOffset(2026, 12, 13, 3, 16, 25, TimeSpan.Zero);

        var options = new GenerationOptions { AnswerBy = by }.WithPrefixCache().WithTools([]).WithMaxTokens(39).WithOnAnswer(_ => { });

        Assert.Equal(by, options.AnswerBy);
    }

    private static GenerationOptions Greedy(int maxTokens, TurnTimingRecorder timing, DateTimeOffset by) =>
        new() { Temperature = 0, MaxTokens = maxTokens, Budget = PowerBudget.None, Timing = timing, AnswerBy = by };

    [Fact]
    public async Task The_2B_ends_an_answer_whose_time_has_run_out_on_the_sentence_it_has_finished()
    {
        var path = Bonsai2Model.TwoB();
        if (path is null)
        {
            output.WriteLine(Bonsai2Model.Missing);
            return;
        }

        using var brain = ManagedChatGenerator.Load(path, new ManagedGeneratorOptions { ContextLength = 1024, PrimedStartDirectory = "" });
        ChatMessage[] ask = [new("user", "Describe a banana in three sentences.")];

        // With an hour to answer in: the answer the model writes.
        var whole = new TurnTimingRecorder();
        var three = (await brain.GenerateAsync(ask, Greedy(96, whole, DateTimeOffset.UtcNow.AddHours(1)))).Trim();
        output.WriteLine($"{whole.Finish}: {three}");

        // With its end already come: the first sentence of it, finished, and the reply ended there.
        var late = new TurnTimingRecorder();
        var one = (await brain.GenerateAsync(ask, Greedy(96, late, DateTimeOffset.UtcNow))).Trim();
        output.WriteLine($"{late.Finish}: {one}");
        output.WriteLine(three.StartsWith(one, StringComparison.Ordinal) ? "the late answer is the first of the whole one's sentences" : "the late answer is not where the whole one began");

        Assert.NotEqual("time", whole.Finish);
        Assert.Equal("time", late.Finish);
        Assert.Matches(@"[.!?][""'”’)\]*_]*$", one);
        Assert.True(one.Length < three.Length, $"the late answer ({one.Length} characters) was not shorter than the whole one ({three.Length})");
    }
}
