// EveryTileGetsASensibleReplyTests.cs
//
// What the service says to the sentence each Services tile opens the chat with.
//
// THE TILES' SENTENCES NEVER REACHED THE SERVICE'S OWN ANSWERS UNTIL 2026-12-16. A tile puts its subject's
// paragraph in front of what is typed, and that was all the service was given; now it is given the sentence as
// well, so every instant answer is tried on it. That is the point - "I have a health question" took seventy-five
// seconds on the P30 and has an answer that takes none - and it is also how "Play a game with me" would be told
// "I can't play music yet." So every tile is asked here, not the ones somebody thought of.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CircleAI.Assistant;
using CircleAI.Assistant.Requests;
using Xunit;

namespace CircleAI.Tests;

public sealed class EveryTileGetsASensibleReplyTests
{
    private static AskRecord Asked(string words) =>
        AskRecord.Accept("a1", new AskSubmission("app:1", null, "", AskLane.Foreground, words), DateTimeOffset.UtcNow);

    /// <summary>The first instant answer to <paramref name="words"/>, as the service tries them; null when it goes to the brain.</summary>
    private static async Task<string?> Instant(string words)
    {
        foreach (var shortcut in AskShortcuts.Standard(() => "Hey B"))
            if (await shortcut.TryAnswerAsync(Asked(words), default) is { } said) return said;
        return null;
    }

    private static List<Capability> Tiles() => [.. Capabilities.All.SelectMany(g => g.Items).Where(t => t.Route is null)];

    public static TheoryData<string, string> TilesThatOpenTheChat()
    {
        var data = new TheoryData<string, string>();
        foreach (var tile in Tiles()) data.Add(tile.Title, tile.Opener);
        return data;
    }

    [Theory]
    [MemberData(nameof(TilesThatOpenTheChat))]
    public async Task A_tile_is_asked_about_or_thought_about_and_never_refused(string tile, string opener)
    {
        if (await Instant(opener) is not { } said) return;   // the brain's to answer

        // The one instant answer a tile may get is being asked what they need.
        Assert.True(said.StartsWith("Sure. Wh", StringComparison.Ordinal) && said.EndsWith('?'), $"{tile}: \"{opener}\" gets \"{said}\"");
        Assert.DoesNotContain("with something", said);
        Assert.DoesNotContain(" my ", said);                 // said back to the person, not as the person
    }

    [Fact]
    public void There_are_tiles_to_ask() => Assert.True(Tiles().Count > 40, "a theory with no rows is green");

    [Theory]
    [InlineData("I have a health question", "Sure. What's your health question?")]
    [InlineData("Help me with something at home", "Sure. What do you need help with at home?")]
    [InlineData("Help me with something in my community", "Sure. What do you need help with in your community?")]
    [InlineData("Help me with something", "Sure. What do you need help with?")]
    [InlineData("Help me with some code", "Sure. What do you need to sort out with the code?")]
    [InlineData("Help me deal with a government office", "Sure. What do you need to sort out with the government office?")]
    [InlineData("Help me plan a trip", "Sure. Where do you want to go, and when?")]
    [InlineData("Can you plan a weekend trip?", "Sure. Where do you want to go, and when?")]
    public async Task They_are_asked_for_it_in_words_somebody_would_use(string opener, string reply)
        => Assert.Equal(reply, await Instant(opener));

    // It says where, or it is not about going anywhere: the brain has something to start from.
    [Theory]
    [InlineData("Plan a trip to Durban")]
    [InlineData("Help me plan a three-day trip to Cape Town in March")]
    [InlineData("Help me plan a Durban trip")]
    [InlineData("Help me plan meals")]
    [InlineData("Help me plan my money this month")]
    public async Task A_plan_with_something_in_it_goes_to_the_brain(string asked) => Assert.Null(await Instant(asked));

    [Theory]
    [InlineData("Play a game with me", false)]
    [InlineData("play twenty questions", false)]
    [InlineData("Can you play a quick word game", false)]
    [InlineData("play chess with me", false)]
    [InlineData("play some jazz", true)]
    [InlineData("Please play Brenda Fassie", true)]
    [InlineData("play music", true)]
    public async Task Music_is_declined_and_a_game_is_not(string asked, bool declined)
        => Assert.Equal(declined ? AssistantPersona.NoMusicYet : null, await Instant(asked));
}
