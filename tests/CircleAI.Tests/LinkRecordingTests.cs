// LinkRecordingTests.cs
//
// A recording across the link: the request's wire layout, the rows a job answers with, and the
// jobs themselves - one at a time, followed by id, kept a while after they finish.
//
// WHY THESE MATTER. The sample declined every recording somebody picked and its screen then said
// "Nothing was said in that recording" about recordings full of speech. The service could always
// write a file down; nothing could hand it one. The request now travels as a header and a file
// descriptor, and the work runs as a job an app follows - so a field order that drifts between the
// two sides, a job a second app could read, or a stop reported before the work had stopped would
// each be a lie told to a person about their own recording.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CircleAI.Linking;
using CircleAI.Voice;
using Xunit;

namespace CircleAI.Tests;

public sealed class LinkRecordingTests
{
    /// <summary>A Parcel stand-in: same ordered read/write, no Android.</summary>
    private sealed class Wire : LinkAudioCodec.IWriter, LinkAudioCodec.IReader
    {
        private readonly List<object?> _fields = new();
        private int _at;

        public void WriteInt(int value) => _fields.Add(value);
        public void WriteString(string? value) => _fields.Add(value);
        public void WriteBytes(byte[] value) => _fields.Add(value);

        public int ReadInt() => (int)_fields[_at++]!;
        public string? ReadString() => (string?)_fields[_at++];
        public byte[] ReadBytes() => (byte[])_fields[_at++]!;

        public void Rewind() => _at = 0;
        public int Count => _fields.Count;
        public void Poke(int index, object? value) => _fields[index] = value;
    }

    /// <summary>A clock a test moves by hand.</summary>
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private const string Caller = "com.bhengubv.circleai.hybrid:ABCDEF0123456789";
    private const string Stranger = "com.other.app:0011223344556677";

    private static TranscriptionResult Written(string text = "We meet on the second of April.") =>
        new(text, 0.83f, "en", new[]
        {
            new TranscriptSegment("We meet", TimeSpan.FromMilliseconds(120), TimeSpan.FromMilliseconds(900)) { Speaker = "Speaker 1" },
            new TranscriptSegment("on the second of April.", TimeSpan.FromMilliseconds(900), TimeSpan.FromMilliseconds(2400)),
        });

    /// <summary>Waits for a condition the jobs reach on their own thread; fails rather than hangs.</summary>
    private static async Task Until(Func<bool> done)
    {
        var give = DateTime.UtcNow.AddSeconds(5);
        while (!done())
        {
            if (DateTime.UtcNow > give) Assert.Fail("the job never got there");
            await Task.Delay(10);
        }
    }

    // ── the request on the wire ──────────────────────────────────────────────

    [Fact]
    public void A_recording_request_survives_the_wire()
    {
        var w = new Wire();
        var sent = new LinkRecordingRequest("zu", "rid-7", ".m4a", 1_234_567_890);

        Assert.True(LinkRecordingCodec.TryWriteRequest(w, sent, out var refusal));
        Assert.Null(refusal);

        w.Rewind();
        Assert.Equal(sent, LinkRecordingCodec.TryReadRequest(w));
    }

    [Fact]
    public void A_recording_past_the_limit_is_refused_before_anything_is_written()
    {
        var w = new Wire();

        Assert.False(LinkRecordingCodec.TryWriteRequest(
            w, new LinkRecordingRequest("", "rid", ".wav", LinkRecording.MaxBytes + 1), out var refusal));

        Assert.Equal(0, w.Count);
        Assert.Contains("GB", refusal!);   // said in a size a person knows
    }

    [Fact]
    public void An_empty_recording_is_refused()
        => Assert.False(LinkRecording.Fits(0, out _));

    [Fact]
    public void The_service_checks_the_length_rather_than_trusting_the_app()
    {
        // A service that trusts its callers on sizes is a service any app can fill a phone with.
        var w = new Wire();
        w.WriteInt(LinkRecordingCodec.WireVersion);
        w.WriteString("en");
        w.WriteString("rid");
        w.WriteString(".wav");
        w.WriteString("99999999999");

        w.Rewind();
        Assert.Null(LinkRecordingCodec.TryReadRequest(w));
    }

    [Fact]
    public void A_length_that_is_not_a_number_is_declined_rather_than_guessed_at()
    {
        var w = new Wire();
        w.WriteInt(LinkRecordingCodec.WireVersion);
        w.WriteString("en");
        w.WriteString("rid");
        w.WriteString(".wav");
        w.WriteString("-12");

        w.Rewind();
        Assert.Null(LinkRecordingCodec.TryReadRequest(w));
    }

    [Fact]
    public void A_wire_version_mismatch_is_declined_rather_than_guessed_at()
    {
        var w = new Wire();
        LinkRecordingCodec.TryWriteRequest(w, new LinkRecordingRequest("en", "rid", ".wav", 32_000), out _);
        w.Poke(0, LinkRecordingCodec.WireVersion + 1);

        w.Rewind();
        Assert.Null(LinkRecordingCodec.TryReadRequest(w));
    }

    [Theory]
    [InlineData("m4a", ".m4a")]
    [InlineData(".WAV", ".wav")]
    [InlineData(" .ogg ", ".ogg")]
    [InlineData("../../shared_prefs", ".bin")]
    [InlineData(".tar.gz", ".bin")]
    [InlineData(".abcdefghi", ".bin")]
    [InlineData("", ".bin")]
    [InlineData(null, ".bin")]
    public void An_extension_the_app_chose_never_becomes_a_path(string? given, string expected)
        => Assert.Equal(expected, LinkRecording.SafeExtension(given));

    // ── the rows a job answers with ──────────────────────────────────────────

    [Fact]
    public void A_job_row_round_trips()
    {
        var job = new LinkRecordingView("job-1", LinkRecordingState.Running, 0.375, "Writing it down…", "zu", 0.5);

        Assert.Equal(job, LinkRecordingRows.ReadJob(new[] { LinkRecordingRows.Job(job) }));
    }

    [Fact]
    public void A_finished_status_carries_the_text_and_every_timed_line()
    {
        var job = new LinkRecordingView("job-2", LinkRecordingState.Succeeded, 1, "Written down.", "en", 0.83);

        var rows = LinkRecordingRows.Status(job, Written());
        var transcript = LinkRecordingRows.ReadTranscript(rows)!;

        Assert.Equal("We meet on the second of April.", transcript.Text);
        Assert.Equal("en", transcript.Language);
        Assert.Equal(0.83f, transcript.Confidence, 3);
        Assert.Equal(2, transcript.Lines.Count);
        Assert.Equal(TimeSpan.FromMilliseconds(120), transcript.Lines[0].Start);
        Assert.Equal(TimeSpan.FromMilliseconds(2400), transcript.Lines[1].End);
        Assert.Equal("Speaker 1", transcript.Lines[0].Speaker);

        // NULL STAYS NULL: a line nobody could attribute is not given to the last speaker.
        Assert.Null(transcript.Lines[1].Speaker);
    }

    [Fact]
    public void A_job_still_running_carries_no_transcript()
    {
        var job = new LinkRecordingView("job-3", LinkRecordingState.Running, 0.2, "Writing it down…");

        var rows = LinkRecordingRows.Status(job, result: null);

        Assert.Single(rows);
        Assert.Null(LinkRecordingRows.ReadTranscript(rows));
    }

    [Fact]
    public void A_failed_job_carries_its_reason_and_no_transcript_even_with_a_result_in_hand()
    {
        var job = new LinkRecordingView("job-4", LinkRecordingState.Failed, 0.4, "Listening is switched off.");

        var rows = LinkRecordingRows.Status(job, Written());

        Assert.Single(rows);
        Assert.Equal("Listening is switched off.", LinkRecordingRows.ReadJob(rows)!.Detail);
    }

    [Fact]
    public void The_unit_separator_never_rides_inside_a_field()
    {
        // The verb wire joins a row's fields with 0x1F; one inside a field would split a
        // sentence of somebody's meeting into two columns and shift every column after it.
        var job = new LinkRecordingView("job-5", LinkRecordingState.Succeeded, 1, "Written down.");
        var rows = LinkRecordingRows.Status(job, Written("one\u001Ftwo"));

        var back = LinkVerbCodec.DecodeReply(LinkVerbCodec.Encode(LinkRowsReply.Success(rows)));

        Assert.Equal(rows.Count, back.Rows.Count);
        Assert.Equal("one two", LinkRecordingRows.ReadTranscript(back.Rows)!.Text);
    }

    [Fact]
    public void A_row_kind_a_newer_service_added_is_skipped()
    {
        var job = new LinkRecordingView("job-6", LinkRecordingState.Succeeded, 1, "Written down.");
        var rows = LinkRecordingRows.Status(job, Written()).ToList();
        rows.Insert(1, new[] { "chapter", "Introductions", "0" });

        var transcript = LinkRecordingRows.ReadTranscript(rows)!;

        Assert.Equal(2, transcript.Lines.Count);
        Assert.Equal("We meet on the second of April.", transcript.Text);
    }

    [Fact]
    public void A_state_this_build_does_not_know_reads_as_failed_rather_than_running_for_ever()
    {
        var row = new[] { LinkRecordingRows.JobKind, "job-7", "Paused", "0.5", "Waiting.", "", "0" };

        Assert.Equal(LinkRecordingState.Failed, LinkRecordingRows.ReadJob(new[] { row })!.State);
    }

    // ── the jobs ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_job_runs_and_keeps_what_was_written_for_its_app()
    {
        var jobs = new LinkRecordingJobs();

        var start = jobs.Start(Caller, "rid-1", (progress, ct) => Task.FromResult<TranscriptionResult?>(Written()));
        Assert.True(start.Started);

        await Until(() => jobs.Status(Caller, start.Job!.Id)?.Job.IsFinal == true);
        var (job, result) = jobs.Status(Caller, start.Job!.Id)!.Value;

        Assert.Equal(LinkRecordingState.Succeeded, job.State);
        Assert.Equal(1, job.Fraction);
        Assert.Equal("en", job.Language);
        Assert.Equal("We meet on the second of April.", result!.Text);
    }

    [Fact]
    public async Task The_same_request_is_the_same_job_and_its_work_runs_once()
    {
        var jobs = new LinkRecordingJobs();
        var release = new TaskCompletionSource<TranscriptionResult?>();
        var runs = 0;
        Task<TranscriptionResult?> Work(IProgress<double> p, CancellationToken ct) { Interlocked.Increment(ref runs); return release.Task; }

        var first = jobs.Start(Caller, "rid-2", Work);
        var again = jobs.Start(Caller, "rid-2", Work);

        Assert.True(first.Started);
        Assert.False(again.Started);   // whoever sent it again still owns what it sent
        Assert.Equal(first.Job!.Id, again.Job!.Id);

        release.SetResult(Written());
        await Until(() => jobs.Status(Caller, first.Job.Id)?.Job.IsFinal == true);
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task A_second_recording_is_refused_while_one_is_being_written_down()
    {
        var jobs = new LinkRecordingJobs();
        var release = new TaskCompletionSource<TranscriptionResult?>();
        jobs.Start(Caller, "rid-3", (p, ct) => release.Task);

        var second = jobs.Start(Stranger, "rid-4", (p, ct) => Task.FromResult<TranscriptionResult?>(Written()));

        Assert.False(second.Started);
        Assert.Null(second.Job);
        Assert.Equal(LinkRecordingJobs.Busy, second.Refusal);

        release.SetResult(Written());
        await Task.Yield();
    }

    [Fact]
    public async Task A_recording_after_a_finished_one_is_taken()
    {
        var jobs = new LinkRecordingJobs();
        var first = jobs.Start(Caller, "rid-5", (p, ct) => Task.FromResult<TranscriptionResult?>(Written()));
        await Until(() => jobs.Status(Caller, first.Job!.Id)?.Job.IsFinal == true);

        var next = jobs.Start(Caller, "rid-6", (p, ct) => Task.FromResult<TranscriptionResult?>(Written()));

        Assert.True(next.Started);
        Assert.NotEqual(first.Job!.Id, next.Job!.Id);
    }

    [Fact]
    public async Task Another_app_can_neither_read_nor_stop_a_job()
    {
        var jobs = new LinkRecordingJobs();
        var release = new TaskCompletionSource<TranscriptionResult?>();
        var start = jobs.Start(Caller, "rid-7", (p, ct) => release.Task);

        Assert.Null(jobs.Status(Stranger, start.Job!.Id));
        Assert.Null(jobs.Cancel(Stranger, start.Job.Id));
        Assert.Equal(LinkRecordingState.Running, jobs.Status(Caller, start.Job.Id)!.Value.Job.State);

        release.SetResult(Written());
        await Until(() => jobs.Status(Caller, start.Job.Id)?.Job.IsFinal == true);
    }

    [Fact]
    public async Task A_stop_is_not_reported_until_the_work_has_stopped()
    {
        var jobs = new LinkRecordingJobs();
        var stopped = new TaskCompletionSource();
        var start = jobs.Start(Caller, "rid-8", async (p, ct) =>
        {
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { await stopped.Task; }   // the chunk in hand finishes first
            return null;
        });

        var asked = jobs.Cancel(Caller, start.Job!.Id)!;

        Assert.Equal(LinkRecordingState.Running, asked.State);
        Assert.Equal("Stopping…", asked.Detail);

        stopped.SetResult();
        await Until(() => jobs.Status(Caller, start.Job.Id)?.Job.IsFinal == true);

        var ended = jobs.Status(Caller, start.Job.Id)!.Value.Job;
        Assert.Equal(LinkRecordingState.Cancelled, ended.State);
        Assert.Equal("Stopped.", ended.Detail);
    }

    [Fact]
    public async Task Work_that_fails_says_its_own_sentence()
    {
        var jobs = new LinkRecordingJobs();
        var start = jobs.Start(Caller, "rid-9", (p, ct) =>
            Task.FromException<TranscriptionResult?>(
                new InvalidOperationException("Listening is switched off. Turn it on to use it again.")));

        await Until(() => jobs.Status(Caller, start.Job!.Id)?.Job.IsFinal == true);
        var job = jobs.Status(Caller, start.Job!.Id)!.Value.Job;

        Assert.Equal(LinkRecordingState.Failed, job.State);
        Assert.Equal("Listening is switched off. Turn it on to use it again.", job.Detail);
    }

    [Fact]
    public async Task A_host_that_cannot_write_recordings_down_says_so()
    {
        var jobs = new LinkRecordingJobs();
        var start = jobs.Start(Caller, "rid-10", (p, ct) => Task.FromResult<TranscriptionResult?>(null));

        await Until(() => jobs.Status(Caller, start.Job!.Id)?.Job.IsFinal == true);
        var job = jobs.Status(Caller, start.Job!.Id)!.Value.Job;

        Assert.Equal(LinkRecordingState.Failed, job.State);
        Assert.Equal(LinkRecordingJobs.NotHere, job.Detail);
    }

    [Fact]
    public async Task Progress_only_goes_forward()
    {
        var jobs = new LinkRecordingJobs();
        var reported = new TaskCompletionSource();
        var release = new TaskCompletionSource<TranscriptionResult?>();
        var start = jobs.Start(Caller, "rid-11", (p, ct) =>
        {
            p.Report(0.5);
            p.Report(0.2);        // a late or reordered report must not drag the bar back
            p.Report(double.NaN);
            reported.SetResult();
            return release.Task;
        });

        await reported.Task;
        Assert.Equal(0.5, jobs.Status(Caller, start.Job!.Id)!.Value.Job.Fraction);

        release.SetResult(Written());
        await Until(() => jobs.Status(Caller, start.Job.Id)?.Job.IsFinal == true);
    }

    [Fact]
    public async Task A_finished_job_is_kept_a_while_for_its_app_then_swept()
    {
        var clock = new Clock();
        var jobs = new LinkRecordingJobs(clock) { KeepFinished = TimeSpan.FromMinutes(30) };
        var start = jobs.Start(Caller, "rid-12", (p, ct) => Task.FromResult<TranscriptionResult?>(Written()));
        await Until(() => jobs.Status(Caller, start.Job!.Id)?.Job.IsFinal == true);

        clock.Now += TimeSpan.FromMinutes(29);
        Assert.NotNull(jobs.Status(Caller, start.Job!.Id));

        clock.Now += TimeSpan.FromMinutes(2);
        Assert.Null(jobs.Status(Caller, start.Job.Id));
    }

    [Fact]
    public async Task A_running_job_is_never_swept_however_long_it_takes()
    {
        var clock = new Clock();
        var jobs = new LinkRecordingJobs(clock);
        var release = new TaskCompletionSource<TranscriptionResult?>();
        var start = jobs.Start(Caller, "rid-13", (p, ct) => release.Task);

        clock.Now += TimeSpan.FromHours(3);   // a long meeting, a slow phone

        Assert.NotNull(jobs.Status(Caller, start.Job!.Id));

        release.SetResult(Written());
        await Until(() => jobs.Status(Caller, start.Job.Id)?.Job.IsFinal == true);
    }
}
