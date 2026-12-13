// SpokenPassageTests.cs
//
// A PASSAGE THAT WAS ALREADY WHOLE WAS RENDERED WHOLE BEFORE A SOUND PLAYED.
//
// Measured on the P30 on 2026-12-12. The Translate screen's last translation -
// 138 characters of Japanese - was asked of the service's voice in one call
// (LinkedVoiceHost.SayAsync), and the voice took 48,0 s to render it. The person
// it was for heard nothing for 48 seconds; by then they had opened Transcribe,
// and the phone said 23 seconds of Japanese into a meeting being written down.
//
// SpokenReply.SayWholeAsync says a passage a sentence at a time instead, each one
// rendered while the one before it plays - the way a spoken answer has been said
// for a long time. These drive it with fake render and play steps, so the order,
// the overlap and the outcome are what is under test, not a voice.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CircleAI.Assistant;
using Xunit;

namespace CircleAI.Tests;

public sealed class SpokenPassageTests
{
    /// <summary>Stand-in audio: its length says which sentence it was rendered from.</summary>
    private static byte[] Pcm(string sentence) => new byte[sentence.Length * 100];

    [Fact]
    public async Task A_whole_passage_is_said_one_sentence_at_a_time_in_order()
    {
        var rendered = new List<string>();
        var played = new List<int>();

        var said = await SpokenReply.SayWholeAsync(
            "It is twelve degrees. Tomorrow will be warmer. Bring a hat.",
            (s, _) => { rendered.Add(s); return Task.FromResult<byte[]?>(Pcm(s)); },
            (pcm, _) => { played.Add(pcm.Length); return Task.CompletedTask; });

        Assert.Equal(new[] { "It is twelve degrees.", "Tomorrow will be warmer.", "Bring a hat." }, rendered);
        Assert.Equal(new[]
        {
            Pcm("It is twelve degrees.").Length,
            Pcm("Tomorrow will be warmer.").Length,
            Pcm("Bring a hat.").Length,
        }, played);

        Assert.Equal(3, said.Sentences);
        Assert.Equal(3, said.Heard);
        Assert.Null(said.PlayFailure);
        Assert.NotNull(said.FirstWords);
        Assert.True(said.FirstWords <= said.Took);
    }

    [Fact]
    public async Task Japanese_is_cut_at_its_own_full_stops()
    {
        // THE PASSAGE THAT FAILED WAS JAPANESE. It ends a sentence with 。 and puts no
        // space after it, so a boundary that waits for whitespace - the streamed
        // reply's, written for a model still typing - would hand all of it over as
        // one sentence, and nothing would play until the whole of it was rendered.
        var rendered = new List<string>();

        var said = await SpokenReply.SayWholeAsync(
            "日本に来てとても楽しいです。田舎の生活はゆっくりです。書類があれば簡単です。",
            (s, _) => { rendered.Add(s); return Task.FromResult<byte[]?>(Pcm(s)); },
            (_, _) => Task.CompletedTask);

        Assert.Equal(new[] { "日本に来てとても楽しいです。", "田舎の生活はゆっくりです。", "書類があれば簡単です。" }, rendered);
        Assert.Equal(3, said.Heard);
    }

    [Fact]
    public async Task The_first_sentence_plays_before_the_last_one_is_rendered()
    {
        // THE POINT OF IT. The last sentence cannot be rendered until the first has
        // started to play - so a passage rendered whole before anything plays gives
        // up on it after five seconds and leaves it out, and only a passage said as
        // it renders says all three.
        var firstPlayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var said = await SpokenReply.SayWholeAsync(
            "One. Two. Three.",
            async (s, _) =>
            {
                if (s == "Three.") await firstPlayed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                return Pcm(s);
            },
            (_, _) => { firstPlayed.TrySetResult(); return Task.CompletedTask; });

        Assert.Equal(3, said.Heard);
    }

    [Fact]
    public async Task A_sentence_the_voice_cannot_render_is_left_out_and_the_rest_are_said()
    {
        var played = new List<int>();

        var said = await SpokenReply.SayWholeAsync(
            "Good. Bad. Worse. Fine.",
            // The voice made nothing of two of them. That says nothing about the next one.
            (s, _) => Task.FromResult<byte[]?>(s is "Bad." or "Worse." ? null : Pcm(s)),
            (pcm, _) => { played.Add(pcm.Length); return Task.CompletedTask; });

        Assert.Equal(new[] { Pcm("Good.").Length, Pcm("Fine.").Length }, played);
        Assert.Equal(4, said.Sentences);
        Assert.Equal(2, said.Heard);
        Assert.Null(said.PlayFailure);
        Assert.Null(said.Refused);
    }

    [Fact]
    public async Task A_refused_sentence_ends_the_asking_and_says_why()
    {
        // HELD AT THE DEVICE LOCK AND NEVER LET THROUGH (2026-12-13). Every sentence after it would
        // be refused the same way, each after its own wait for a lock nobody passed - so nothing
        // after it is asked for, and the reason comes back to be shown. A render that THROWS is a
        // refusal; one that returns null only left its own sentence out (above).
        var asked = new List<string>();
        var played = new List<int>();

        var said = await SpokenReply.SayWholeAsync(
            "Good. Held. Fine. Also fine.",
            (s, _) =>
            {
                asked.Add(s);
                return s == "Held."
                    ? throw new InvalidOperationException("Open Circle AI and confirm it's you to continue.")
                    : Task.FromResult<byte[]?>(Pcm(s));
            },
            (pcm, _) => { played.Add(pcm.Length); return Task.CompletedTask; });

        Assert.Equal(new[] { "Good.", "Held." }, asked);
        Assert.Equal(new[] { Pcm("Good.").Length }, played);   // what was made before it is still said
        Assert.Equal(4, said.Sentences);
        Assert.Equal(1, said.Heard);
        Assert.Equal("Open Circle AI and confirm it's you to continue.", said.Refused?.Message);
        Assert.Null(said.PlayFailure);
    }

    [Fact]
    public async Task Refused_before_a_word_is_said_it_plays_nothing_and_asks_once()
    {
        // THE P30's CASE: the first sentence was held at the lock, and so was every one after it.
        var asks = 0;
        var plays = 0;

        var said = await SpokenReply.SayWholeAsync(
            "朝日です。駅へ迷いますか？助けていただければ幸いです。",
            (_, _) => { asks++; throw new InvalidOperationException("Set a screen lock first."); },
            (_, _) => { plays++; return Task.CompletedTask; });

        Assert.Equal(1, asks);
        Assert.Equal(0, plays);
        Assert.Equal(3, said.Sentences);
        Assert.Equal(0, said.Heard);
        Assert.Null(said.FirstWords);
        Assert.Equal("Set a screen lock first.", said.Refused?.Message);
    }

    [Fact]
    public async Task Playback_that_fails_stops_the_passage_and_says_why()
    {
        // An audio track that would not play the first sentence will not play the
        // second, and the caller has to be able to say why it went quiet.
        var plays = 0;

        var said = await SpokenReply.SayWholeAsync(
            "One. Two. Three.",
            (s, _) => Task.FromResult<byte[]?>(Pcm(s)),
            (_, _) => { plays++; throw new InvalidOperationException("no audio track"); });

        Assert.Equal(1, plays);
        Assert.Equal(0, said.Heard);
        Assert.IsType<InvalidOperationException>(said.PlayFailure);
        Assert.Equal("no audio track", said.PlayFailure!.Message);
    }

    [Fact]
    public async Task Cancelling_stops_it_and_says_so()
    {
        using var cts = new CancellationTokenSource();
        var plays = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SpokenReply.SayWholeAsync(
            "One. Two. Three.",
            (s, _) => Task.FromResult<byte[]?>(Pcm(s)),
            (_, _) => { plays++; cts.Cancel(); return Task.CompletedTask; },
            cts.Token));

        // Not a sound after the stop, even for a sentence that was already rendered.
        Assert.Equal(1, plays);
    }

    [Fact]
    public async Task Nothing_to_say_asks_the_voice_for_nothing()
    {
        var renders = 0;

        var said = await SpokenReply.SayWholeAsync(
            "   ",
            (s, _) => { renders++; return Task.FromResult<byte[]?>(Pcm(s)); },
            (_, _) => Task.CompletedTask);

        Assert.Equal(0, renders);
        Assert.Equal(0, said.Sentences);
        Assert.Equal(0, said.Heard);
        Assert.Null(said.FirstWords);
    }

    [Fact]
    public async Task The_audio_counted_is_what_was_played()
    {
        var said = await SpokenReply.SayWholeAsync(
            "One. Two.",
            (_, _) => Task.FromResult<byte[]?>(new byte[1000]),
            (_, _) => Task.CompletedTask);

        Assert.Equal(2000, said.AudioBytes);
    }
}
