// WritingSpeedTests.cs
//
// STARDUST, 2026-12-13: a tool turn's first pass wrote its web_search call at 2.7 s a token, and the answer after the search
// was sized at that speed; the answer itself went at 4.0, and ran to its end 43 words in. A call is the same few markup
// tokens again and again, held to the template's form, and cheaper to write than words - so the engine measures how fast it
// writes from an answer's words, never from a call's. Needs the 2B (says SKIPPED otherwise).

using CircleAI.Inference;
using CircleAI.Inference.Managed;
using CircleAI.Inference.Managed.Sampling;
using Xunit;
using Xunit.Abstractions;

namespace CircleAI.Tests;

public sealed class WritingSpeedTests(ITestOutputHelper output)
{
    private static readonly CircleAI.Tools.ToolDefinition[] Weather =
    [
        new()
        {
            Name = "get_weather",
            Description = "The weather now in a city",
            Parameters = new Dictionary<string, CircleAI.Tools.ToolParameter> { ["location"] = new() { Type = "string", Description = "The city" } },
            RequiredParameters = ["location"],
        },
    ];

    private static GenerationOptions Greedy(int maxTokens, TurnTimingRecorder? timing = null) =>
        new() { Temperature = 0, MaxTokens = maxTokens, Budget = PowerBudget.None, Timing = timing };

    [Fact]
    public async Task A_tool_call_does_not_measure_how_fast_an_answer_is_written_and_an_answer_does()
    {
        var path = Bonsai2Model.TwoB();
        if (path is null)
        {
            output.WriteLine(Bonsai2Model.Missing);
            return;
        }

        using var brain = ManagedChatGenerator.Load(path, new ManagedGeneratorOptions { ContextLength = 1024, PrimedStartDirectory = "" });
        Assert.Null(brain.WriteCost);

        // A call, and nothing before it worth measuring: nothing is measured.
        var called = await brain.GenerateAsync(
            [new("system", "You are B!, an assistant on a phone."), new("user", "What is the weather in Paris right now?")],
            Greedy(64).WithTools(Weather));
        output.WriteLine(called);
        var at = called.IndexOf(ToolCallGrammar.Opening, StringComparison.Ordinal);
        Assert.True(at is >= 0 and < 24, "the model did not open its call at once: " + called);
        Assert.Null(brain.WriteCost);

        // An answer's words are what is measured.
        var answered = await brain.GenerateAsync([new("user", "Describe a banana in two sentences.")], Greedy(24));
        output.WriteLine(answered);
        Assert.NotNull(brain.WriteCost);
        output.WriteLine($"a word written in {brain.WriteCost!.Value.TotalMilliseconds:F0} ms");
    }

    // StarDust, 2026-12-16: the watch held its processor to 1363 MHz of 1709, and the speeds measured before it did were what the
    // next answer was planned on.
    [Fact]
    public async Task What_a_token_costs_is_told_at_the_speed_the_processor_is_allowed_now()
    {
        var path = Bonsai2Model.TwoB();
        if (path is null)
        {
            output.WriteLine(Bonsai2Model.Missing);
            return;
        }

        using var brain = ManagedChatGenerator.Load(path, new ManagedGeneratorOptions { ContextLength = 1024, PrimedStartDirectory = "" });
        double? allowed = 1;
        brain.SpeedAllowedForTest = () => allowed;
        await brain.GenerateAsync([new("user", "Describe a banana in two sentences, and say what it is like to eat one that is ripe.")], Greedy(24));
        var (read, write) = (brain.ReadCost!.Value, brain.WriteCost!.Value);

        allowed = 0.5;   // a heat step: half the speed, twice the time
        Assert.Equal(read * 2, brain.ReadCost!.Value);
        Assert.Equal(write * 2, brain.WriteCost!.Value);
        Assert.Equal(0.5, brain.SpeedAllowed);

        allowed = null;  // a kernel that stops saying: as it was measured
        Assert.Equal(read, brain.ReadCost!.Value);

        // And measured while held back, it is quicker once the device has cooled.
        allowed = 0.5;
        var timing = new TurnTimingRecorder();
        await brain.GenerateAsync([new("user", "Describe a mango in two sentences, and say what it is like to eat one that is ripe.")], Greedy(24, timing));
        Assert.Equal(0.5, timing.SpeedAllowed);   // and the turn says so, for the service to remember its speed with
        var hot = brain.WriteCost!.Value;
        allowed = 1;
        Assert.Equal(hot / 2, brain.WriteCost!.Value);
    }
}
