// LinkHearingsTests.cs
//
// The service's live ears, held open for apps across calls (LinkAudioVerb.Hear, 2026-12-13).
//
// A note-taker writes as they hear, and Transcribe could not: the link reached only ears that read finished
// clips, so nothing showed until a piece of speech had ended. LinkHearings keeps the service's live ears open
// for an app between calls. These pin what that must never get wrong: a hearing answers only to the app that
// opened it, an app holds one at a time, nothing is left running that nobody feeds, and "no live ears" is an
// answer the app can act on rather than an error.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CircleAI.Linking;
using Xunit;

namespace CircleAI.Tests;

public class LinkHearingsTests
{
    /// <summary>Ears that write down how much they were given, so a test can see what reached them.</summary>
    private sealed class FakeEars : ILinkHearing
    {
        public int Bytes { get; private set; }
        public bool Finished { get; private set; }
        public bool Disposed { get; private set; }

        public void Hear(byte[] pcm16) => Bytes += pcm16.Length;

        public string Words => $"{Bytes} bytes so far";

        public Task<string> FinishAsync(CancellationToken ct = default)
        {
            Finished = true;
            return Task.FromResult($"all {Bytes} bytes");
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private static LinkAudioRequest Open(string? language = "en") =>
        new(LinkAudioVerb.Hear, Array.Empty<byte>(), Language: language, Hearing: "");

    private static LinkAudioRequest Feed(string hearing, int bytes, bool end = false) =>
        new(LinkAudioVerb.Hear, new byte[bytes], Hearing: hearing, End: end);

    [Fact]
    public async Task Open_feed_finish_gives_the_words_so_far_then_all_of_them_and_lets_the_ears_go()
    {
        var hearings = new LinkHearings();
        var ears = new FakeEars();

        var opened = await hearings.ServeAsync("app-a", Open(), _ => ears);
        Assert.True(opened.Ok);
        Assert.False(string.IsNullOrEmpty(opened.Hearing));

        var fed = await hearings.ServeAsync("app-a", Feed(opened.Hearing!, 16_000), _ => throw new InvalidOperationException("not opened twice"));
        Assert.True(fed.Ok);
        Assert.Equal("16000 bytes so far", fed.Text);
        Assert.Equal(opened.Hearing, fed.Hearing);

        var done = await hearings.ServeAsync("app-a", Feed(opened.Hearing!, 8_000, end: true), _ => null);
        Assert.True(done.Ok);
        Assert.Equal("all 24000 bytes", done.Text);
        Assert.True(ears.Finished);
        Assert.True(ears.Disposed);
        Assert.Equal(0, hearings.Count);
    }

    [Fact]
    public async Task No_live_ears_for_the_language_is_an_answer_not_an_open_hearing()
    {
        var hearings = new LinkHearings();

        var reply = await hearings.ServeAsync("app-a", Open("ja"), _ => null);

        Assert.False(reply.Ok);
        Assert.Equal(LinkHearings.NoLiveEars, reply.Error);
        Assert.Equal(0, hearings.Count);
    }

    [Fact]
    public async Task The_language_asked_for_is_the_one_the_ears_are_opened_for()
    {
        var hearings = new LinkHearings();
        string? asked = "unset";

        await hearings.ServeAsync("app-a", Open("en-ZA"), language => { asked = language; return new FakeEars(); });

        Assert.Equal("en-ZA", asked);
    }

    [Fact]
    public async Task A_hearing_answers_only_to_the_app_that_opened_it()
    {
        // A NAME IS NOT A KEY TO SOMEBODY ELSE'S EARS.
        var hearings = new LinkHearings();
        var ears = new FakeEars();
        var opened = await hearings.ServeAsync("app-a", Open(), _ => ears);

        var stranger = await hearings.ServeAsync("app-b", Feed(opened.Hearing!, 16_000), _ => null);

        Assert.False(stranger.Ok);
        Assert.Equal(LinkHearings.Gone, stranger.Error);
        Assert.Equal(0, ears.Bytes);
    }

    [Fact]
    public async Task A_hearing_that_has_ended_says_so()
    {
        var hearings = new LinkHearings();

        var reply = await hearings.ServeAsync("app-a", Feed("never-opened", 16_000), _ => null);

        Assert.False(reply.Ok);
        Assert.Equal(LinkHearings.Gone, reply.Error);
    }

    [Fact]
    public async Task An_app_holds_one_hearing_and_opening_another_closes_the_first()
    {
        // A second open means the app's last piece ended without saying so; its ears are not left running.
        var hearings = new LinkHearings();
        var first = new FakeEars();
        var second = new FakeEars();

        var a = await hearings.ServeAsync("app-a", Open(), _ => first);
        var b = await hearings.ServeAsync("app-a", Open(), _ => second);

        Assert.True(first.Disposed);
        Assert.False(second.Disposed);
        Assert.NotEqual(a.Hearing, b.Hearing);
        Assert.Equal(1, hearings.Count);

        // ...and another app's hearing is not touched by it.
        var other = new FakeEars();
        await hearings.ServeAsync("app-b", Open(), _ => other);
        Assert.False(other.Disposed);
        Assert.Equal(2, hearings.Count);
    }

    [Fact]
    public async Task A_hearing_nobody_feeds_is_closed_by_the_next_call()
    {
        // AN APP THAT DIES MID-PIECE CANNOT SAY IT IS DONE, and its ears would run for ever.
        var now = new DateTimeOffset(2026, 12, 13, 18, 0, 0, TimeSpan.Zero);
        var hearings = new LinkHearings(() => now);
        var abandoned = new FakeEars();
        var opened = await hearings.ServeAsync("app-a", Open(), _ => abandoned);

        now += LinkHearings.IdleLimit + TimeSpan.FromSeconds(1);
        await hearings.ServeAsync("app-b", Open(), _ => new FakeEars());

        Assert.True(abandoned.Disposed);
        var late = await hearings.ServeAsync("app-a", Feed(opened.Hearing!, 16_000), _ => null);
        Assert.Equal(LinkHearings.Gone, late.Error);
    }

    [Fact]
    public async Task A_hearing_that_is_being_fed_is_not_closed_as_idle()
    {
        var now = new DateTimeOffset(2026, 12, 13, 18, 0, 0, TimeSpan.Zero);
        var hearings = new LinkHearings(() => now);
        var ears = new FakeEars();
        var opened = await hearings.ServeAsync("app-a", Open(), _ => ears);

        for (var i = 0; i < 5; i++)
        {
            now += TimeSpan.FromSeconds(10);   // half the idle limit, five times over
            var fed = await hearings.ServeAsync("app-a", Feed(opened.Hearing!, 16_000), _ => null);
            Assert.True(fed.Ok);
        }

        Assert.False(ears.Disposed);
    }

    [Fact]
    public async Task Ears_that_fail_to_start_are_the_same_answer_as_none()
    {
        var hearings = new LinkHearings();
        var lines = new List<string>();

        var reply = await hearings.ServeAsync("app-a", Open(), _ => throw new InvalidOperationException("model missing"), lines.Add);

        Assert.False(reply.Ok);
        Assert.Equal(LinkHearings.NoLiveEars, reply.Error);
        Assert.Contains(lines, l => l.Contains("model missing", StringComparison.Ordinal));
    }
}
