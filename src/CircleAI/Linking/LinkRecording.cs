// LinkRecording.cs
//
// A RECORDING ACROSS THE LINK, AND THE QUARTER-MINUTE IT IS NOT (2026-12-12).
//
// The audio transaction carries about twenty-five seconds (LinkAudio). A recording somebody
// already has - a voice memo, an interview, a meeting - is minutes or hours, so the sample
// declined every one, and its screen then said "Nothing was said in that recording" about
// recordings full of speech. The service could always write a whole file down
// (CircleAIListener.TranscribeFileAsync: chunked, timed, with voices told apart where that model
// is on the phone); nothing could hand it one.
//
// SO A RECORDING ALWAYS GOES BY FILE DESCRIPTOR, and it is written down as a JOB: the transaction
// answers at once with the job, and the app follows it with RecordingStatus - the start-then-follow
// shape setup and questions already have, because forty minutes of audio is forty minutes of work
// on a P30 and no binder thread can wait that long.
//
// THE PORTABLE HALF IS HERE, tested off a phone: the request layout, the limits, the rows and the
// jobs. The Parcel, the descriptor and the recogniser are the Android head's.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CircleAI.Assistant;
using CircleAI.Voice;

namespace CircleAI.Linking;

/// <summary>A recording to write down; its bytes follow the request as a file descriptor.</summary>
/// <param name="Language">BCP-47 of what is said; empty to let the service detect it.</param>
/// <param name="ClientRequestId">The app's idempotency key: the same id from the same app is the same job.</param>
/// <param name="Extension">The file's extension - ".m4a", ".wav" - so the service's decoder knows what it holds.</param>
/// <param name="Length">How many bytes the file holds; the service checks what arrives against it.</param>
public sealed record LinkRecordingRequest(string Language, string ClientRequestId, string Extension, long Length);

/// <summary>Limits for recordings on the link.</summary>
public static class LinkRecording
{
    /// <summary>The largest recording the link takes: 2 GB, the ceiling the transcribe screen puts on a file.</summary>
    public const long MaxBytes = 2_000_000_000;

    /// <summary>Whether a recording this size can go, and why not when it cannot.</summary>
    public static bool Fits(long byteCount, out string? refusal)
    {
        if (byteCount <= 0)
        {
            refusal = "That recording is empty.";
            return false;
        }
        if (byteCount > MaxBytes)
        {
            refusal = $"That recording is {byteCount / 1_000_000_000d:0.#} GB; Circle AI takes at most "
                    + $"{MaxBytes / 1_000_000_000d:0.#} GB at a time.";
            return false;
        }
        refusal = null;
        return true;
    }

    /// <summary>
    /// The extension the service names its copy with: a dot and up to eight letters or digits, lower
    /// case. Anything else is ".bin" - the app chose this text, and it must never become a path.
    /// </summary>
    public static string SafeExtension(string? extension)
    {
        var e = (extension ?? string.Empty).Trim().ToLowerInvariant();
        if (e.Length > 0 && e[0] != '.') e = "." + e;
        return e.Length is >= 2 and <= 9 && e.Skip(1).All(char.IsAsciiLetterOrDigit) ? e : ".bin";
    }
}

/// <summary>
/// The layout of a recording request, both directions. The Android head writes the file
/// descriptor straight after it and reads it straight after it.
/// </summary>
public static class LinkRecordingCodec
{
    /// <summary>Wire version, so a newer app meeting an older service can say so.</summary>
    public const int WireVersion = 1;

    /// <summary>Write the request; false and why when the recording cannot go.</summary>
    public static bool TryWriteRequest(LinkAudioCodec.IWriter w, LinkRecordingRequest request, out string? refusal)
    {
        ArgumentNullException.ThrowIfNull(w);
        ArgumentNullException.ThrowIfNull(request);
        if (!LinkRecording.Fits(request.Length, out refusal)) return false;

        w.WriteInt(WireVersion);
        w.WriteString(request.Language ?? string.Empty);
        w.WriteString(request.ClientRequestId ?? string.Empty);
        w.WriteString(LinkRecording.SafeExtension(request.Extension));

        // THE LENGTH AS TEXT: the writer has ints and strings, and a recording can be longer than
        // an int counts.
        w.WriteString(request.Length.ToString(CultureInfo.InvariantCulture));
        return true;
    }

    /// <summary>
    /// Read a request; null when the version is not understood or the size is not one the link
    /// takes - the service checks what the app claims rather than trusting it.
    /// </summary>
    public static LinkRecordingRequest? TryReadRequest(LinkAudioCodec.IReader r)
    {
        ArgumentNullException.ThrowIfNull(r);
        if (r.ReadInt() != WireVersion) return null;

        var language = r.ReadString() ?? string.Empty;
        var requestId = r.ReadString() ?? string.Empty;
        var extension = LinkRecording.SafeExtension(r.ReadString());
        if (!long.TryParse(r.ReadString(), NumberStyles.None, CultureInfo.InvariantCulture, out var length)) return null;
        if (!LinkRecording.Fits(length, out _)) return null;

        return new LinkRecordingRequest(language, requestId, extension, length);
    }
}

/// <summary>Where a recording job has got to. Appended, never renumbered.</summary>
public enum LinkRecordingState
{
    /// <summary>Being read and written down.</summary>
    Running = 0,

    /// <summary>Written down; the status carries the text and the timed lines.</summary>
    Succeeded = 1,

    /// <summary>It could not be written down; the detail says why.</summary>
    Failed = 2,

    /// <summary>The app stopped it before it finished.</summary>
    Cancelled = 3,
}

/// <summary>A recording job, as an app sees it.</summary>
/// <param name="Id">The job's id, for RecordingStatus and RecordingCancel.</param>
/// <param name="State">Where it has got to.</param>
/// <param name="Fraction">0..1 of the recording written down so far.</param>
/// <param name="Detail">One plain sentence: what it is doing, or why it stopped.</param>
/// <param name="Language">The language it was written down in, once known; empty before.</param>
/// <param name="Confidence">What the recogniser thought of it, 0..1, once written down.</param>
public sealed record LinkRecordingView(
    string Id, LinkRecordingState State, double Fraction, string Detail, string Language = "", double Confidence = 0)
{
    /// <summary>True once it will not change again.</summary>
    public bool IsFinal => State != LinkRecordingState.Running;
}

/// <summary>
/// The recording verbs' rows, both directions. Every row starts with its kind, so a reader takes
/// the rows it knows and skips any a newer service added.
/// </summary>
public static class LinkRecordingRows
{
    /// <summary>The job row's kind.</summary>
    public const string JobKind = "job";

    /// <summary>The whole-transcript row's kind.</summary>
    public const string TextKind = "text";

    /// <summary>A timed line's kind.</summary>
    public const string LineKind = "line";

    /// <summary>[job, id, state, fraction, detail, language, confidence].</summary>
    public static IReadOnlyList<string> Job(LinkRecordingView job)
    {
        ArgumentNullException.ThrowIfNull(job);
        var c = CultureInfo.InvariantCulture;
        return new[]
        {
            JobKind, job.Id, job.State.ToString(), job.Fraction.ToString("R", c),
            Clean(job.Detail), Clean(job.Language), job.Confidence.ToString("R", c),
        };
    }

    /// <summary>[text, everything written down].</summary>
    public static IReadOnlyList<string> Text(string text) => new[] { TextKind, Clean(text) };

    /// <summary>[line, text, startMs, endMs, speaker] - the speaker empty when nobody could be told apart.</summary>
    public static IReadOnlyList<string> Line(TranscriptSegment segment)
    {
        ArgumentNullException.ThrowIfNull(segment);
        var c = CultureInfo.InvariantCulture;
        return new[]
        {
            LineKind, Clean(segment.Text),
            ((long)segment.Start.TotalMilliseconds).ToString(c),
            ((long)segment.End.TotalMilliseconds).ToString(c),
            Clean(segment.Speaker),
        };
    }

    /// <summary>A job's rows: the job, then - when it has been written down - the text and every line.</summary>
    public static IReadOnlyList<IReadOnlyList<string>> Status(LinkRecordingView job, TranscriptionResult? result)
    {
        var rows = new List<IReadOnlyList<string>> { Job(job) };
        if (job.State == LinkRecordingState.Succeeded && result is not null)
        {
            rows.Add(Text(result.Text));
            rows.AddRange(result.Timed.Select(Line));
        }
        return rows;
    }

    /// <summary>The job a reply carries, or null when it carries none.</summary>
    public static LinkRecordingView? ReadJob(IReadOnlyList<IReadOnlyList<string>> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var row = rows.FirstOrDefault(r => LinkSetupRows.Text(r, 0) == JobKind);
        if (row is null) return null;

        var id = LinkSetupRows.Text(row, 1);
        if (id.Length == 0) return null;
        return new LinkRecordingView(
            id,
            Enum.TryParse<LinkRecordingState>(LinkSetupRows.Text(row, 2), out var state) ? state : LinkRecordingState.Failed,
            Math.Clamp(LinkSetupRows.Fraction(row, 3), 0, 1),
            LinkSetupRows.Text(row, 4),
            LinkSetupRows.Text(row, 5),
            LinkSetupRows.Fraction(row, 6));
    }

    /// <summary>What a reply says was written down, or null when it carries no text.</summary>
    public static Transcript? ReadTranscript(IReadOnlyList<IReadOnlyList<string>> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var text = rows.FirstOrDefault(r => LinkSetupRows.Text(r, 0) == TextKind);
        if (text is null) return null;

        var job = ReadJob(rows);
        var lines = rows
            .Where(r => LinkSetupRows.Text(r, 0) == LineKind)
            .Select(r =>
            {
                var speaker = LinkSetupRows.Text(r, 4);
                return new TranscriptLine(
                    LinkSetupRows.Text(r, 1),
                    TimeSpan.FromMilliseconds(LinkSetupRows.Number(r, 2)),
                    TimeSpan.FromMilliseconds(LinkSetupRows.Number(r, 3)),
                    speaker.Length == 0 ? null : speaker);
            })
            .ToList();

        return new Transcript(
            LinkSetupRows.Text(text, 1),
            lines,
            job is { Language.Length: > 0 } ? job.Language : "und",
            (float)(job?.Confidence ?? 0));
    }

    /// <summary>The unit separator joins fields on the wire, so it can never be inside one.</summary>
    private static string Clean(string? text) => string.IsNullOrEmpty(text) ? string.Empty : text.Replace('\u001F', ' ');
}

/// <summary>What sending a recording came to, for the app that sent it.</summary>
/// <param name="Ok">True when it was written down.</param>
/// <param name="Transcript">What was written down; <see cref="Transcript.Nothing"/> when it was not.</param>
/// <param name="Error">Why not, in words safe to show a person; null when it worked.</param>
public sealed record LinkRecordingResult(bool Ok, Transcript Transcript, string? Error)
{
    /// <summary>It was written down.</summary>
    public static LinkRecordingResult Written(Transcript transcript) => new(true, transcript ?? Transcript.Nothing, null);

    /// <summary>It was not, and this is why.</summary>
    public static LinkRecordingResult Failure(string error) => new(false, Transcript.Nothing, error);
}

/// <summary>What starting a recording job came to.</summary>
/// <param name="Job">The job - a new one, or the one this request already made; null when refused.</param>
/// <param name="Refusal">Why it was refused, in a sentence; null when it was not.</param>
/// <param name="Started">True only when THIS call started the work, so whoever passed it in knows the work now owns its resources.</param>
public sealed record LinkRecordingStart(LinkRecordingView? Job, string? Refusal, bool Started);

/// <summary>
/// The recordings being written down on this device: one at a time, followed by id, and kept a
/// while after they finish so an app that looks a little late still finds what was written.
/// </summary>
/// <remarks>
/// ONE AT A TIME, because there is one recogniser and a P30 runs it at about real time: two
/// recordings at once would each take twice as long and hold twice the memory, and a person waits
/// on both. A second is refused with a sentence rather than queued behind forty minutes nobody can see.
/// </remarks>
public sealed class LinkRecordingJobs
{
    /// <summary>What a second recording is told while one is being written down.</summary>
    public const string Busy = "Circle AI is already writing down a recording. Try again when it has finished.";

    /// <summary>What a job whose work had nothing to give back says.</summary>
    public const string NotHere = "Writing down recordings is not available on this phone yet.";

    private readonly object _gate = new();
    private readonly Dictionary<string, Job> _jobs = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;

    /// <summary>Jobs kept on <paramref name="time"/>'s clock; the system clock when null.</summary>
    public LinkRecordingJobs(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    /// <summary>How long a finished job is kept for its app to collect.</summary>
    public TimeSpan KeepFinished { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Start writing a recording down, unless one already is. The same caller and request id is the
    /// same job, so an app that sends again after the service came back finds the job it made.
    /// </summary>
    /// <param name="caller">The caller's key, as the binder said - never what it says about itself.</param>
    /// <param name="requestId">The app's idempotency key; empty makes every call a new job.</param>
    /// <param name="work">
    /// The writing down: given where to report how far it has got and the job's token, and returning
    /// what was written, or null when this host cannot. It owns whatever it was handed, but only when
    /// <see cref="LinkRecordingStart.Started"/> is true - otherwise it never runs.
    /// </param>
    public LinkRecordingStart Start(
        string caller, string requestId, Func<IProgress<double>, CancellationToken, Task<TranscriptionResult?>> work)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(caller);
        ArgumentNullException.ThrowIfNull(work);

        Job job;
        lock (_gate)
        {
            Sweep();

            if (!string.IsNullOrEmpty(requestId)
                && _jobs.Values.FirstOrDefault(j => j.Caller == caller && j.RequestId == requestId) is { } same)
                return new LinkRecordingStart(same.View(), null, Started: false);

            if (_jobs.Values.Any(j => j.State == LinkRecordingState.Running))
                return new LinkRecordingStart(null, Busy, Started: false);

            job = new Job(Guid.NewGuid().ToString("N"), caller, requestId ?? string.Empty);
            _jobs[job.Id] = job;
        }

        _ = Task.Run(() => RunAsync(job, work));
        return new LinkRecordingStart(View(job), null, Started: true);
    }

    /// <summary>One of this caller's jobs and, once written down, what was written; null for a job it does not have.</summary>
    public (LinkRecordingView Job, TranscriptionResult? Result)? Status(string caller, string id)
    {
        lock (_gate)
        {
            Sweep();
            return _jobs.TryGetValue(id ?? string.Empty, out var job) && job.Caller == caller
                ? (job.View(), job.Result)
                : null;
        }
    }

    /// <summary>Stop one of this caller's jobs; its row, or null for a job it does not have.</summary>
    /// <remarks>
    /// THE STATE CHANGES WHEN THE WORK NOTICES, not here: a job told to stop between two chunks is
    /// still running until the chunk in hand is done, and saying "stopped" before then would be a
    /// claim about work still being done.
    /// </remarks>
    public LinkRecordingView? Cancel(string caller, string id)
    {
        lock (_gate)
        {
            if (!_jobs.TryGetValue(id ?? string.Empty, out var job) || job.Caller != caller) return null;
            if (job.State == LinkRecordingState.Running)
            {
                job.Detail = "Stopping…";
                try { job.Stop.Cancel(); } catch (ObjectDisposedException) { }
            }
            return job.View();
        }
    }

    /// <summary>Stops what is being written down and forgets every recording's words held here.</summary>
    public void ForgetEverything()
    {
        lock (_gate)
        {
            foreach (var job in _jobs.Values)
            {
                job.Result = null;
                try { job.Stop.Cancel(); } catch (ObjectDisposedException) { }
            }
            _jobs.Clear();
        }
    }

    private async Task RunAsync(Job job, Func<IProgress<double>, CancellationToken, Task<TranscriptionResult?>> work)
    {
        try
        {
            var result = await work(new Fractions(this, job), job.Stop.Token).ConfigureAwait(false);
            lock (_gate) Finish(job, result is null ? LinkRecordingState.Failed : LinkRecordingState.Succeeded,
                                result is null ? NotHere : "Written down.", result);
        }
        catch (OperationCanceledException) when (job.Stop.IsCancellationRequested)
        {
            lock (_gate) Finish(job, LinkRecordingState.Cancelled, "Stopped.", null);
        }
        catch (Exception ex)
        {
            // THE WORK'S OWN SENTENCE, because it is the one that names the cause: "Listening is
            // switched off", "no ASR model fits this device" and a recording the decoder cannot
            // open call for three different things from the person reading it.
            lock (_gate) Finish(job, LinkRecordingState.Failed,
                                string.IsNullOrWhiteSpace(ex.Message) ? "It could not be written down." : ex.Message, null);
        }
    }

    private void Finish(Job job, LinkRecordingState state, string detail, TranscriptionResult? result)
    {
        job.State = state;
        job.Detail = detail;
        job.Result = result;
        if (state == LinkRecordingState.Succeeded) job.Fraction = 1;
        job.Finished = _time.GetUtcNow();
        job.Stop.Dispose();
    }

    private LinkRecordingView View(Job job)
    {
        lock (_gate) return job.View();
    }

    // Finished jobs past their keeping time go; running ones never do.
    private void Sweep()
    {
        var now = _time.GetUtcNow();
        foreach (var id in _jobs.Where(p => p.Value.Finished is { } at && now - at > KeepFinished).Select(p => p.Key).ToList())
            _jobs.Remove(id);
    }

    private sealed class Job(string id, string caller, string requestId)
    {
        public string Id { get; } = id;
        public string Caller { get; } = caller;
        public string RequestId { get; } = requestId;
        public CancellationTokenSource Stop { get; } = new();
        public LinkRecordingState State { get; set; } = LinkRecordingState.Running;
        public double Fraction { get; set; }
        public string Detail { get; set; } = "Writing it down…";
        public TranscriptionResult? Result { get; set; }
        public DateTimeOffset? Finished { get; set; }

        public LinkRecordingView View() => new(
            Id, State, Fraction, Detail,
            Result?.LanguageCode ?? string.Empty,
            Result?.Confidence ?? 0);
    }

    // SYNCHRONOUS ON PURPOSE. Progress<T> posts to whatever context it was made on, so a fraction
    // could land after the job had finished and drag a finished bar backwards.
    private sealed class Fractions(LinkRecordingJobs owner, Job job) : IProgress<double>
    {
        public void Report(double value)
        {
            lock (owner._gate)
            {
                if (job.State != LinkRecordingState.Running || double.IsNaN(value)) return;
                job.Fraction = Math.Clamp(value, job.Fraction, 1);
            }
        }
    }
}
