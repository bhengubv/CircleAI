// TurnTimingRecorder.cs
//
// WHERE ONE ANSWER'S TIME WENT, MEASURED WHERE IT IS SPENT.
//
// The only breakdown there was came from the native bridge's logcat line, which no
// managed code can read, and from character counts. "31 s, 29 of them prompt
// processing" on AngelDust could not be split into waiting for the model, waiting in
// line, building the prompt, reading it and writing the answer - so nobody could say
// which of those to fix. Each stage writes its own number here, on the options object
// that travels with the call, and the request coordinator turns it into the TurnTiming
// that goes on the ask's record and across the link.

using System.Diagnostics;
using System.Threading;

namespace CircleAI.Inference;

/// <summary>Collects per-stage timings for one generation call. Thread-safe; -1 means not measured.</summary>
public sealed class TurnTimingRecorder
{
    private long _enrichMs = -1;
    private long _prefillMs = -1;
    private long _decodeMs = -1;
    private int _promptTokens = -1;
    private int _outputTokens = -1;
    private string? _kvPath;
    private string? _finish;
    private double _speedAllowed = double.NaN;

    /// <summary>Milliseconds spent composing the prompt (skills, memory, history).</summary>
    public long EnrichMs { get => Interlocked.Read(ref _enrichMs); set => Interlocked.Exchange(ref _enrichMs, value); }

    /// <summary>Milliseconds from handing the prompt to the runtime until the first piece of answer.</summary>
    public long PrefillMs { get => Interlocked.Read(ref _prefillMs); set => Interlocked.Exchange(ref _prefillMs, value); }

    /// <summary>Milliseconds from the first piece of answer to the last.</summary>
    public long DecodeMs { get => Interlocked.Read(ref _decodeMs); set => Interlocked.Exchange(ref _decodeMs, value); }

    /// <summary>The prompt's length in tokens, as the runtime counted or estimated it.</summary>
    public int PromptTokens { get => Volatile.Read(ref _promptTokens); set => Volatile.Write(ref _promptTokens, value); }

    /// <summary>The answer's length in tokens.</summary>
    public int OutputTokens { get => Volatile.Read(ref _outputTokens); set => Volatile.Write(ref _outputTokens, value); }

    /// <summary>How the prompt cache was used: reset, prefix-hit, continued, none.</summary>
    public string? KvPath { get => Volatile.Read(ref _kvPath); set => Volatile.Write(ref _kvPath, value); }

    /// <summary>
    /// Why generation stopped: eos, length, time (on a finished sentence, the next not finishable by the answer's end), cancel,
    /// error. Each pass says its own: where passes share one timing (a tool turn's call and its answer), the last pass's.
    /// </summary>
    public string? Finish { get => Volatile.Read(ref _finish); set => Volatile.Write(ref _finish, value); }

    /// <summary>
    /// The share of its top speed the processor was allowed while the answer was written; null when nothing said. A hot device is
    /// held back, and how fast it wrote then is not how fast it writes once it has cooled (TokenCost).
    /// </summary>
    public double? SpeedAllowed
    {
        get
        {
            var share = Volatile.Read(ref _speedAllowed);
            return double.IsNaN(share) ? null : share;
        }
        set => Volatile.Write(ref _speedAllowed, value ?? double.NaN);
    }

    // ── how far the turn has got ─────────────────────────────────────────────
    //
    // PROGRESS, NOT ONLY WORDS (2026-12-12). A turn that reads for two minutes before its first word is working, and the
    // deadline that read its silence as a hang ended a watch's every turn 48 tokens into its prompt. Each stage says how
    // far it has got here; whoever holds a deadline over the turn listens (Progressed) and gives it as long again.

    private string? _phase;
    private int _toRead = -1;
    private int _read;
    private int _written;

    /// <summary>What the turn is doing - preparing, looking, reading, thinking, writing, tool - or null before anything has said.</summary>
    public string? Phase => Volatile.Read(ref _phase);

    /// <summary>The tokens this turn reads: its prompt less what the brain already held; -1 until it is known.</summary>
    public int ToRead => Volatile.Read(ref _toRead);

    /// <summary>How many of <see cref="ToRead"/> have been read.</summary>
    public int Read => Volatile.Read(ref _read);

    /// <summary>The tokens written so far, thought and answer together.</summary>
    public int Written => Volatile.Read(ref _written);

    /// <summary>
    /// Raised on the stage's own thread each time the turn gets further: a phase begun, a token read or written. A
    /// handler must be quick and must not throw; it is called from inside the engine's loop.
    /// </summary>
    public event Action? Progressed;

    /// <summary>The turn has begun <paramref name="phase"/>.</summary>
    public void Began(string phase)
    {
        Volatile.Write(ref _phase, phase);
        Tell();
    }

    /// <summary>The turn is reading: <paramref name="read"/> of <paramref name="toRead"/> tokens.</summary>
    public void Reading(int toRead, int read)
    {
        Volatile.Write(ref _toRead, toRead);
        Volatile.Write(ref _read, read);
        Volatile.Write(ref _phase, "reading");
        Tell();
    }

    /// <summary>
    /// The turn is looking at a picture before it reads it: <paramref name="done"/> of <paramref name="steps"/> steps. They
    /// are steps of the work, not tokens; <see cref="Reading"/> gives the tokens again when the picture's go in.
    /// </summary>
    public void Looking(int steps, int done)
    {
        Volatile.Write(ref _toRead, steps);
        Volatile.Write(ref _read, done);
        Volatile.Write(ref _phase, "looking");
        Tell();
    }

    /// <summary>The turn has written <paramref name="written"/> tokens, the last of them in a thought when <paramref name="thinking"/>.</summary>
    public void Writing(int written, bool thinking)
    {
        Volatile.Write(ref _written, written);
        Volatile.Write(ref _phase, thinking ? "thinking" : "writing");
        Tell();
    }

    private void Tell()
    {
        try { Progressed?.Invoke(); }
        catch { /* a listener that fails costs its own news, never the turn */ }
    }

    /// <summary>A stopwatch reading, for stages that time themselves.</summary>
    public static long Now() => Stopwatch.GetTimestamp();

    /// <summary>Milliseconds since a <see cref="Now"/> reading.</summary>
    public static long Since(long start) => (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
}
