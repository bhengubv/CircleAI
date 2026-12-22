// ADraftIsWrittenTests.cs
//
// "Draft a document" tells the brain that a document is wanted, whatever words the person used.

using CircleAI.Core;
using CircleAI.Inference;
using CircleAI.Inference.Managed;
using CircleAI.Assistant;
using Xunit;
using Xunit.Abstractions;

namespace CircleAI.Tests;

public sealed class ADraftIsWrittenTests(ITestOutputHelper output)
{
    [Fact]
    public void The_persons_words_come_first_and_the_brain_is_told_to_write_it_out()
    {
        var asked = Drafting.WrittenOut(" A short letter to my landlord about a broken tap ");
        Assert.StartsWith("A short letter to my landlord about a broken tap\n", asked, StringComparison.Ordinal);
        Assert.Contains("Write it out in full", asked, StringComparison.Ordinal);
    }

    // On the real 2B, where it is here: the two requests it answered with talk, on the P30 and on a PC, are written.
    [Theory]
    [InlineData("A short letter to my landlord about a broken tap", "Dear")]
    [InlineData("letter to the school, my son is sick tomorrow", "Dear")]
    public async Task The_2B_writes_what_it_used_to_talk_about(string request, string letter)
    {
        if (Bonsai2Model.TwoB() is not { } path) { output.WriteLine(Bonsai2Model.Missing); return; }
        using var brain = ManagedChatGenerator.Load(path, new ManagedGeneratorOptions { ContextLength = 512, PrimedStartDirectory = "", VisionTowerPath = "" });
        var said = await brain.GenerateAsync(
            [new("system", AssistantPersona.Prompt), new("user", Drafting.WrittenOut(request))],
            new GenerationOptions { MaxTokens = 160, Temperature = 0f, Effort = ReasoningEffort.Off });
        output.WriteLine(said);
        Assert.Contains(letter, said, StringComparison.Ordinal);
        Assert.DoesNotContain("AI assistant", said, StringComparison.OrdinalIgnoreCase);
    }
}
