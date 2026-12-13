// SpokenSessionGrowingTests.cs
//
// The words of a piece while it is still being said (2026-12-13).
//
// A note-taker writes as they hear. Transcribe did not: a piece was written down only when it ended - five
// seconds of quiet or twenty-five of talking - so on the P30 the first words came 21 seconds after the
// microphone opened, and a video's 23 seconds of commentary showed nothing until Stop. A session can now
// write the piece as it grows: from live ears where there are some for the language, and otherwise by
// reading the piece again every few seconds. These pin the parts that are easy to get wrong: the words of a
// piece that has ended never show, live ears come first and are let go with the piece, a session asks for
// live ears once, and nothing at all changes for a session that did not ask.
//
// Every session here is told the phone is quiet (OwnVoiceNow), so none of them reads OutLoud.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CircleAI.Voice;
using Xunit;

namespace CircleAI.Tests;

public class SpokenSessionGrowingTests
{
    private const int Rate = 16_000;

    private static byte[] Block(double ms, double amplitude)
    {
        var samples = (int)(Rate * ms / 1000);
        var bytes = new byte[samples * 2];
        var rnd = new Random(5);
        for (var i = 0; i < samples; i++)
        {
            var v = (short)((Math.Sin(i * 0.05) * 0.8 + (rnd.NextDouble() - 0.5) * 0.2) * amplitude * 32767);
            bytes[i * 2] = (byte)(v & 0xFF);
            bytes[i * 2 + 1] = (byte)((v >> 8) & 0xFF);
        }
        return bytes;
    }

    private static byte[] Speech(double ms) => Block(ms, 0.30);
    private static byte[] Quiet(double ms) => Block(ms, 0.002);

    /// <summary>Ears whose every answer the test decides, by call number; safe to call from two threads at once.</summary>
    private sealed class Ears(Func<int, CancellationToken, Task<string>> say) : IVoiceTranscriber
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        public async Task<TranscriptionResult> TranscribeAsync(
            ReadOnlyMemory<byte> pcm, CancellationToken ct = default, string? language = null)
        {
            var call = Interlocked.Increment(ref _calls);
            return new TranscriptionResult(await say(call, ct), 0.9f, "en");
        }

        public IAsyncEnumerable<PartialTranscription> StreamTranscribeAsync(
            IAsyncEnumerable<ReadOnlyMemory<byte>> chunks, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Live ears that answer with how much they have been given.</summary>
    private sealed class LiveEars : IHearingStream
    {
        private int _bytes;
        private int _disposed;
        public bool Disposed => Volatile.Read(ref _disposed) == 1;

        public Task<string> HearAsync(byte[] pcm16, CancellationToken ct = default) =>
            Task.FromResult($"live {Interlocked.Add(ref _bytes, pcm16.Length)}");

        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _disposed, 1);
            return ValueTask.CompletedTask;
        }
    }

    private static async Task Eventually(Func<bool> done, string what)
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!done())
        {
            if (DateTime.UtcNow > until) Assert.Fail($"timed out waiting for {what}");
            await Task.Delay(20);
        }
    }

    private static ConcurrentQueue<SpokenPiece> Watch(SpokenSession s)
    {
        var seen = new ConcurrentQueue<SpokenPiece>();
        s.Growing += (_, piece) => seen.Enqueue(piece);
        return seen;
    }

    [Fact]
    public async Task The_words_of_a_piece_show_while_it_is_still_being_said()
    {
        var ears = new Ears((_, _) => Task.FromResult("the meeting is"));
        await using var s = new SpokenSession(new NullAudioCapture(), ears, "en")
        {
            SilenceToEndMs = 1000, GrowingEverySeconds = 1, OwnVoiceNow = () => false,
        };
        var growing = Watch(s);

        await s.AcceptAsync(Speech(1500));

        await Eventually(() => !growing.IsEmpty, "the words of the piece as it grows");
        Assert.True(growing.TryPeek(out var first));
        Assert.Equal("the meeting is", first!.Text);
        Assert.Equal("the meeting is", first.All);
        Assert.False(first.Final);
        Assert.Equal(string.Empty, s.Text);   // nothing written down yet: the piece has not ended
        Assert.StartsWith("reading the piece again", s.GrowingFrom, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Growing_words_go_on_the_end_of_what_is_already_written()
    {
        var ears = new Ears((call, _) => Task.FromResult(call == 1 ? "the meeting is at three" : "in the small"));
        await using var s = new SpokenSession(new NullAudioCapture(), ears, "en")
        {
            SilenceToEndMs = 1000, GrowingEverySeconds = 1, OwnVoiceNow = () => false,
        };
        var growing = Watch(s);

        // A short first piece - under a second, so it is never read while growing - written down at its pause.
        await s.AcceptAsync(Speech(600));
        await s.AcceptAsync(Quiet(1200));
        Assert.Equal("the meeting is at three", s.Text);

        await s.AcceptAsync(Speech(1500));

        await Eventually(() => !growing.IsEmpty, "the second piece as it grows");
        Assert.True(growing.TryPeek(out var piece));
        Assert.Equal("in the small", piece!.Text);
        Assert.Equal("the meeting is at three in the small", piece.All);
    }

    [Fact]
    public async Task Words_from_a_piece_that_has_ended_are_never_shown()
    {
        // THE RACE A SCREEN WOULD SHOW: a reading of the growing piece that comes back after the piece was
        // written down would put words on the end of the transcript that belong to nothing.
        var interimStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ears = new Ears(async (call, _) =>
        {
            if (call != 1) return "the meeting is at three";   // the piece's own reading, when it ends
            interimStarted.TrySetResult();
            await release.Task;                                // and this one ignores being cancelled
            return "stale words";
        });
        await using var s = new SpokenSession(new NullAudioCapture(), ears, "en")
        {
            SilenceToEndMs = 1000, GrowingEverySeconds = 1, OwnVoiceNow = () => false,
        };
        var growing = Watch(s);

        await s.AcceptAsync(Speech(1500));
        await interimStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // The piece ends while the growing reading is out; its own reading waits for that one to come back.
        var closing = s.AcceptAsync(Quiet(1200));
        await Task.Delay(100);
        release.SetResult();                       // the old reading comes back - after its piece ended
        await closing.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(200);

        Assert.Equal("the meeting is at three", s.Text);
        Assert.DoesNotContain(growing, p => p.Text.Contains("stale", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Never_two_readings_in_flight_at_once()
    {
        // THE P30 RUN OF 2026-12-13: a growing re-read of a 20 s piece was still on its way to the service when
        // the piece reached its end and was sent for its own reading. Together they overran what Android lets one
        // app have in flight to another ("data parcel size 800104 bytes"), and two pieces were never written down.
        var inFlight = 0;
        var most = 0;
        var growingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ears = new Ears(async (call, _) =>
        {
            var now = Interlocked.Increment(ref inFlight);
            int seen;
            while ((seen = Volatile.Read(ref most)) < now && Interlocked.CompareExchange(ref most, now, seen) != seen) { }

            if (call == 1) growingStarted.TrySetResult();
            await Task.Delay(300);                 // long enough for the piece to end while this one is out
            Interlocked.Decrement(ref inFlight);
            return call == 1 ? "the meeting" : "the meeting is at three";
        });
        await using var s = new SpokenSession(new NullAudioCapture(), ears, "en")
        {
            SilenceToEndMs = 1000, GrowingEverySeconds = 1, OwnVoiceNow = () => false,
        };

        await s.AcceptAsync(Speech(1500));
        await growingStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await s.AcceptAsync(Quiet(1200)).WaitAsync(TimeSpan.FromSeconds(10));   // ends while the growing one is out

        Assert.Equal(1, Volatile.Read(ref most));
        Assert.Equal("the meeting is at three", s.Text);   // and the piece's own reading still happened
    }

    [Fact]
    public async Task Live_ears_come_first_and_are_let_go_when_the_piece_ends()
    {
        var live = new LiveEars();
        var opened = 0;
        var ears = new Ears((_, _) => Task.FromResult("the meeting is at three"));
        await using var s = new SpokenSession(new NullAudioCapture(), ears, "en")
        {
            SilenceToEndMs = 1000,
            GrowingEverySeconds = 1,   // also set, to prove the live ears are preferred to reading again
            OpenHearing = _ => { Interlocked.Increment(ref opened); return Task.FromResult<IHearingStream?>(live); },
            OwnVoiceNow = () => false,
        };
        var growing = Watch(s);

        await s.AcceptAsync(Speech(600));          // past half a second: one batch for the live ears

        await Eventually(() => !growing.IsEmpty, "the live ears' words");
        Assert.True(growing.TryPeek(out var first));
        Assert.StartsWith("live ", first!.Text, StringComparison.Ordinal);
        Assert.Equal("the live ears", s.GrowingFrom);

        await s.AcceptAsync(Quiet(1200));          // the piece ends
        await Eventually(() => live.Disposed, "the live ears to be let go");

        Assert.Equal(1, Volatile.Read(ref opened));
        Assert.Equal(1, ears.Calls);               // the piece's own reading only - nothing read again while live ears ran
        Assert.Equal("the meeting is at three", s.Text);
    }

    [Fact]
    public async Task Without_live_ears_it_reads_the_piece_again_and_asks_once_a_session()
    {
        var opened = 0;
        var ears = new Ears((call, _) => Task.FromResult($"phrase {call}"));
        await using var s = new SpokenSession(new NullAudioCapture(), ears, "ja")
        {
            SilenceToEndMs = 1000,
            GrowingEverySeconds = 1,
            OpenHearing = _ => { Interlocked.Increment(ref opened); return Task.FromResult<IHearingStream?>(null); },
            OwnVoiceNow = () => false,
        };
        var growing = Watch(s);

        await s.AcceptAsync(Speech(1500));
        await Eventually(() => growing.Count >= 1, "the first piece read as it grows");
        await s.AcceptAsync(Quiet(1200));

        await s.AcceptAsync(Speech(1500));
        await Eventually(() => growing.Count >= 2, "the second piece read as it grows");

        Assert.Equal(1, Volatile.Read(ref opened));   // no live ears for this language: not asked again
        Assert.StartsWith("reading the piece again", s.GrowingFrom, StringComparison.Ordinal);
    }

    [Fact]
    public void A_session_over_the_link_keeps_every_reading_small_enough_to_cross()
    {
        // ANDROID HOLDS ABOUT A MEGABYTE FOR EVERYTHING IN FLIGHT TO ONE PROCESS, shared by every caller. On the
        // P30 a 25 s piece (800 KB) and then, alone, a 20.7 s growing reading (663 KB) were refused, and their
        // words never reached the screen. The app's session cuts at ten seconds - 320 KB - and asks for the words
        // as they come; the android head is not compiled by these legs, so this reads its source.
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !System.IO.File.Exists(System.IO.Path.Combine(dir, "CircleAI.sln")))
            dir = System.IO.Path.GetDirectoryName(dir);
        Assert.NotNull(dir);

        var path = System.IO.Path.Combine(dir!, "samples", "CircleAI.Samples.Hybrid", "CircleAI.Samples.App", "Services", "ServiceConversation.cs");
        Assert.True(System.IO.File.Exists(path), path + " has moved - this guard is now pointing at nothing");
        var code = string.Join("\n", System.IO.File.ReadAllLines(path).Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));

        var cut = System.Text.RegularExpressions.Regex.Match(code, @"MaxPieceSeconds\s*=\s*(\d+)");
        Assert.True(cut.Success, "the app's session no longer sets how long a piece may grow - it would be 25 s, 800 KB");
        Assert.InRange(int.Parse(cut.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), 1, 10);
        Assert.Contains("GrowingEverySeconds", code, StringComparison.Ordinal);
        Assert.Contains("OpenHearing", code, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_session_that_did_not_ask_reads_nothing_until_a_piece_ends()
    {
        // NOTHING CHANGES FOR EVERYBODY ELSE: the dictation and the in-process session ask for none of this.
        var ears = new Ears((_, _) => Task.FromResult("the meeting is at three"));
        await using var s = new SpokenSession(new NullAudioCapture(), ears, "en")
        {
            SilenceToEndMs = 1000, OwnVoiceNow = () => false,
        };
        var growing = Watch(s);

        await s.AcceptAsync(Speech(2500));
        await Task.Delay(200);

        Assert.Empty(growing);
        Assert.Equal(0, ears.Calls);
        Assert.Null(s.GrowingFrom);

        await s.AcceptAsync(Quiet(1200));
        Assert.Equal(1, ears.Calls);
        Assert.Equal("the meeting is at three", s.Text);
    }
}
