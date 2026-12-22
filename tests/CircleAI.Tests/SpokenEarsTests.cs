// SpokenEarsTests.cs
//
// What the ears hand on from a short question: a window sized to it, and the sentence once.

using CircleAI.Voice;
using Xunit;

namespace CircleAI.Tests;

public sealed class SpokenEarsTests
{
    [Theory]
    [InlineData(1.0, 128)]
    [InlineData(2.0, 128)]
    [InlineData(2.2, 192)]
    [InlineData(3.2, 192)]
    [InlineData(3.3, 256)]
    [InlineData(5.3, 320)]
    [InlineData(30.0, 1500)]
    public void The_window_fits_the_clip_with_a_fifth_to_spare(double seconds, int window) =>
        Assert.Equal(window, WhisperNetTranscriber.AudioContextFor(seconds));

    [Theory]
    [InlineData("Why is the sky blue? Why is the sky blue? Why is the sky blue?", "Why is the sky blue?")]
    [InlineData("What is the capital of Kenya? What is the capital of Kenya?", "What is the capital of Kenya?")]
    [InlineData("Name one kind of bird. name one kind of bird.", "Name one kind of bird.")]
    [InlineData("Find. Find. Find. Find. Find. Find. Find. Find.", "Find.")]             // one word, eight times running
    [InlineData("Transcribe. Transcribe. Transcribe. Transcribe. Trans", "Transcribe.")]
    [InlineData("Find. Find. Find. Find", "Find.")]                                       // the fourth cut off before its stop

    // As the P30 heard "Search my memory" on 2026-12-17, to the letter: eight times over, a comma between, and it opened nothing.
    [InlineData("Search my memory, Search my memory, Search my memory, Search my memory, Search my memory, Search my memory, Search my memory, Search my memory,", "Search my memory")]
    [InlineData("Search my memory, search my memory, search my memory.", "Search my memory.")]
    [InlineData("Click to click to click to click to click to click to click to click to", "Click to")]   // nothing between them
    [InlineData("Take notes take notes take notes take notes ta", "Take notes")]
    [InlineData("Find, find, find, find, find, find, find, find,", "Find")]
    [InlineData("Look for my recording, look for my recording, look for", "Look for my recording")]        // a short clip has room for two and a bit
    [InlineData("Where is it? Search my memory, search my memory, search my memory", "Where is it? Search my memory")]
    public void A_sentence_in_a_loop_is_said_once(string heard, string expected) =>
        Assert.Equal(expected, WhisperNetTranscriber.WithoutRepeats(heard));

    [Fact]
    public void What_a_cut_off_loop_leaves_at_the_end_goes_with_it() =>
        Assert.Equal("Why is the sky blue?", WhisperNetTranscriber.WithoutRepeats("Why is the sky blue? Why is the sky blue? Why is the"));

    [Theory]
    [InlineData("No. No.")]
    [InlineData("No. No. No.")]
    [InlineData("5. 5. 5. 5. 5.")]                                                        // a number being read out
    [InlineData("What is the time? What is the date?")]
    [InlineData("Say it again. Say it again please.")]
    [InlineData("It costs 3.5 million")]
    [InlineData("5 5 5 5 5 5 5 5 5")]                                                     // figures are never a loop
    [InlineData("What is 2 times 2 times 2 times 2 times 2?")]
    [InlineData("No way, no way, no way")]
    [InlineData("Thank you, thank you, thank you so much")]
    [InlineData("zero eight two, five five five five, one two one")]
    [InlineData("Happy birthday to you, happy birthday to you, happy birthday dear Sipho")]
    [InlineData("I won't go, I won't say why")]
    [InlineData("")]
    public void Anything_said_once_is_left_as_it_is(string heard) =>
        Assert.Equal(heard, WhisperNetTranscriber.WithoutRepeats(heard));

    [Fact]
    public void Words_after_a_loop_are_kept() =>
        Assert.Equal("Call my mother. And my father", WhisperNetTranscriber.WithoutRepeats("Call my mother. Call my mother. And my father"));

    [Fact]
    public void And_after_a_loop_joined_by_commas() =>
        Assert.Equal("Search my memory, for my keys", WhisperNetTranscriber.WithoutRepeats("Search my memory, search my memory, search my memory, for my keys"));

    [Fact]
    public void The_command_the_P30_heard_eight_times_over_opens_its_screen()
    {
        var heard = string.Concat(Enumerable.Repeat("Search my memory, ", 8)).TrimEnd();
        Assert.Null(CircleAI.Assistant.VoiceDestinations.Match(heard));                                       // what went wrong
        Assert.Equal("find", CircleAI.Assistant.VoiceDestinations.Match(WhisperNetTranscriber.WithoutRepeats(heard))?.Route);
    }
}
