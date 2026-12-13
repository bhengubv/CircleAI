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

    private static GenerationOptions Greedy(int maxTokens) => new() { Temperature = 0, MaxTokens = maxTokens, Budget = PowerBudget.None };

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
}
