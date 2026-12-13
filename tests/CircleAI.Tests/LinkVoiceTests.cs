// LinkVoiceTests.cs
//
// The voices across the link: the rows the service lists them in, and getting one ready - one at
// a time, followed by asking again.
//
// WHY THESE MATTER. The app's languages screen listed nothing, because a client "installs
// nothing", and "Hear it" refused, because there was no way to say "get this language's voice
// ready". On the phone whose whole point is speaking isiZulu, a person choosing a language was
// shown an empty list. A row that read an unmeasured size as "0 MB", or a fetch that told one
// language another's answer, would be the same failure in a quieter form.

using System;
using System.Threading;
using System.Threading.Tasks;
using CircleAI.Assistant;
using CircleAI.Linking;
using Xunit;

namespace CircleAI.Tests;

public sealed class LinkVoiceTests
{
    /// <summary>A clock a test moves by hand.</summary>
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>Waits for a condition the fetch reaches on its own thread; fails rather than hangs.</summary>
    private static async Task Until(Func<bool> done)
    {
        var give = DateTime.UtcNow.AddSeconds(5);
        while (!done())
        {
            if (DateTime.UtcNow > give) Assert.Fail("the fetch never got there");
            await Task.Delay(10);
        }
    }

    // ── the rows ──────────────────────────────────────────────────────────────

    [Fact]
    public void A_voice_row_round_trips()
    {
        var voice = new VoiceRow("zu", 114_000_000, Installed: true);

        Assert.Equal(voice, LinkVoiceRows.ReadVoice(LinkVoiceRows.Voice(voice)));
    }

    [Fact]
    public void A_size_or_a_presence_the_service_could_not_measure_stays_unknown()
    {
        // NULL IS NOT ZERO AND NOT FALSE: "0 MB, not here" would be two claims nobody made.
        var back = LinkVoiceRows.ReadVoice(LinkVoiceRows.Voice(new VoiceRow("xh", null, null)))!;

        Assert.Null(back.Bytes);
        Assert.Null(back.Installed);
    }

    [Fact]
    public void A_voice_that_is_not_here_says_so()
        => Assert.False(LinkVoiceRows.ReadVoice(LinkVoiceRows.Voice(new VoiceRow("st", 98_000_000, false)))!.Installed);

    [Fact]
    public void A_row_without_a_language_is_not_a_voice()
        => Assert.Null(LinkVoiceRows.ReadVoice(new[] { string.Empty, "1000", "1" }));

    [Fact]
    public void A_fetch_row_round_trips()
    {
        var view = new VoiceFetchView("af", VoiceFetchState.Fetching, "Getting the voice ready… 40%");

        Assert.Equal(view, LinkVoiceRows.ReadFetch(LinkVoiceRows.Fetch(view)));
    }

    [Fact]
    public void A_fetch_state_this_build_does_not_know_reads_as_failed_rather_than_fetching_for_ever()
        => Assert.Equal(VoiceFetchState.Failed, LinkVoiceRows.ReadFetch(new[] { "zu", "Queued", "waiting" })!.State);

    [Fact]
    public void The_unit_separator_never_rides_inside_a_detail()
    {
        var row = LinkVoiceRows.Fetch(new VoiceFetchView("zu", VoiceFetchState.Fetching, "a\u001Fb"));

        Assert.DoesNotContain('\u001F', string.Concat(row));
        Assert.Equal(3, row.Count);
    }

    // ── one fetch at a time ───────────────────────────────────────────────────

    [Fact]
    public async Task A_second_language_waits_while_one_voice_is_being_fetched()
    {
        var fetches = new LinkVoiceFetches();
        var release = new TaskCompletionSource<string?>();

        var zulu = fetches.Ask("zu", (p, ct) => release.Task);
        var xhosa = fetches.Ask("xh", (p, ct) => Task.FromResult<string?>(null));
        var zuluAgain = fetches.Ask("ZU", (p, ct) => Task.FromResult<string?>(null));

        Assert.Equal(VoiceFetchState.Fetching, zulu.View!.State);
        Assert.Null(xhosa.View);
        Assert.Equal(LinkVoiceFetches.Busy, xhosa.Refusal);
        Assert.Equal(VoiceFetchState.Fetching, zuluAgain.View!.State);   // the same fetch, followed

        release.SetResult(null);
        await Until(() => fetches.Ask("zu", (p, ct) => Task.FromResult<string?>(null)).View!.IsFinal);
    }

    [Fact]
    public async Task What_the_service_says_while_fetching_becomes_the_detail()
    {
        var fetches = new LinkVoiceFetches();
        var said = new TaskCompletionSource();
        var release = new TaskCompletionSource<string?>();

        fetches.Ask("zu", (p, ct) =>
        {
            p.Report("  downloading voice 40%  ");
            said.SetResult();
            return release.Task;
        });
        await said.Task;

        var view = fetches.Ask("zu", (p, ct) => Task.FromResult<string?>(null)).View!;
        Assert.Equal("downloading voice 40%", view.Detail);

        release.SetResult(null);
        await Until(() => fetches.Ask("zu", (p, ct) => Task.FromResult<string?>(null)).View!.IsFinal);
    }

    [Fact]
    public async Task A_ready_voice_stays_ready_for_whoever_is_following_then_is_checked_again()
    {
        var clock = new Clock();
        var fetches = new LinkVoiceFetches(clock) { KeepFinished = TimeSpan.FromSeconds(30) };
        var runs = 0;
        Task<string?> Prepare(IProgress<string> p, CancellationToken ct)
        {
            Interlocked.Increment(ref runs);
            return Task.FromResult<string?>(null);
        }

        fetches.Ask("zu", Prepare);
        await Until(() => fetches.Ask("zu", Prepare).View!.State == VoiceFetchState.Ready);

        clock.Now += TimeSpan.FromSeconds(20);
        Assert.Equal(VoiceFetchState.Ready, fetches.Ask("zu", Prepare).View!.State);
        Assert.Equal(1, runs);

        // AFTER THE WINDOW IT IS ASKED AGAIN: a voice that has gone since must not read ready.
        clock.Now += TimeSpan.FromSeconds(20);
        fetches.Ask("zu", Prepare);
        await Until(() => Volatile.Read(ref runs) == 2);
    }

    [Fact]
    public async Task A_voice_that_could_not_be_made_ready_says_why()
    {
        var fetches = new LinkVoiceFetches();

        fetches.Ask("tn", (p, ct) => Task.FromResult<string?>("No voice for 'tn' could be opened."));
        await Until(() => fetches.Ask("tn", (p, ct) => Task.FromResult<string?>(null)).View!.IsFinal);

        var view = fetches.Ask("tn", (p, ct) => Task.FromResult<string?>(null)).View!;
        Assert.Equal(VoiceFetchState.Failed, view.State);
        Assert.Equal("No voice for 'tn' could be opened.", view.Detail);
    }

    [Fact]
    public async Task A_preparation_that_throws_is_a_failure_with_its_reason_not_a_fetch_for_ever()
    {
        var fetches = new LinkVoiceFetches();

        fetches.Ask("ve", (p, ct) => Task.FromException<string?>(new InvalidOperationException("Talking is switched off.")));
        await Until(() => fetches.Ask("ve", (p, ct) => Task.FromResult<string?>(null)).View!.IsFinal);

        var view = fetches.Ask("ve", (p, ct) => Task.FromResult<string?>(null)).View!;
        Assert.Equal(VoiceFetchState.Failed, view.State);
        Assert.Equal("Talking is switched off.", view.Detail);
    }

    [Fact]
    public async Task Another_language_is_taken_once_the_last_fetch_has_finished()
    {
        var fetches = new LinkVoiceFetches();
        fetches.Ask("zu", (p, ct) => Task.FromResult<string?>(null));
        await Until(() => fetches.Ask("zu", (p, ct) => Task.FromResult<string?>(null)).View!.IsFinal);

        var next = fetches.Ask("xh", (p, ct) => Task.FromResult<string?>(null));

        Assert.NotNull(next.View);
        Assert.Equal("xh", next.View!.Tag);
    }
}
