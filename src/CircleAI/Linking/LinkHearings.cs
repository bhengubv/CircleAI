// LinkHearings.cs
//
// The service's live ears, held open for apps across calls.
//
// A NOTE-TAKER WRITES AS THEY HEAR (2026-12-13). Transcribe showed nothing until a piece of speech had
// ended - five seconds of quiet, or twenty-five of talking - because the link only reached ears that read
// finished clips. The service has ears that take audio as it arrives (ILinkSpeech.BeginHearing, the wake
// turn's); this keeps one open per app between calls, so an app can feed it the audio as it is said and
// show the words so far.
//
// ONE PER APP. An app hears one piece at a time; a second "open" from the same app means the first piece
// ended without saying so, and its ears are closed rather than left running. And none is kept that nobody
// is feeding: an app that dies mid-piece cannot say it is done, so a hearing idle for IdleLimit is closed
// by whichever call comes next.
//
// PLATFORM-NEUTRAL, so it is tested off the phone; the service hands it the ears (ILinkHearing).

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace CircleAI.Linking;

/// <summary>Ears that take audio as it arrives, as the link needs them: <see cref="CircleAI.Voice.LiveHearing"/>, adapted.</summary>
public interface ILinkHearing : IAsyncDisposable
{
    /// <summary>Takes audio, PCM 16-bit 16 kHz mono, and returns at once.</summary>
    void Hear(byte[] pcm16);

    /// <summary>The words so far. They can still change.</summary>
    string Words { get; }

    /// <summary>Everything, the last audio included, once no more is coming.</summary>
    Task<string> FinishAsync(CancellationToken ct = default);
}

/// <summary>The service's live ears (<see cref="CircleAI.Voice.LiveHearing"/>) as the link holds them.</summary>
/// <remarks>
/// NO QUIET IS EVER PASSED. A hearing's quiet decides when the wake turn's words have "settled" and the brain
/// is held for them; a transcript is not waiting on a brain, and the app has its own ear for silences. Passing
/// none keeps the ears writing every half second of audio, which is all a screen needs.
/// </remarks>
public sealed class LiveLinkHearing(CircleAI.Voice.LiveHearing live) : ILinkHearing
{
    private readonly CircleAI.Voice.LiveHearing _live = live ?? throw new ArgumentNullException(nameof(live));

    /// <inheritdoc />
    public void Hear(byte[] pcm16) => _live.Hear(pcm16, TimeSpan.Zero);

    /// <inheritdoc />
    public string Words => _live.Words;

    /// <inheritdoc />
    public Task<string> FinishAsync(CancellationToken ct = default) => _live.FinishAsync(ct);

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _live.DisposeAsync();
}

/// <summary>The live hearings open for apps, by name.</summary>
public sealed class LinkHearings
{
    /// <summary>A hearing nobody has fed for this long is closed by the next call: 20 s.</summary>
    /// <remarks>An app feeds every half second while somebody talks; twenty seconds without a word from it is an app gone.</remarks>
    public static readonly TimeSpan IdleLimit = TimeSpan.FromSeconds(20);

    /// <summary>What an app is told when there are no live ears for the language - its cue to read finished pieces.</summary>
    public const string NoLiveEars = "There are no live ears for this language on this phone.";

    /// <summary>What an app is told when it feeds a hearing that has been closed.</summary>
    public const string Gone = "That hearing has ended.";

    private readonly object _gate = new();
    private readonly Dictionary<string, Held> _open = new(StringComparer.Ordinal);
    private readonly Func<DateTimeOffset> _clock;

    private sealed class Held(string caller, ILinkHearing ears, string? language, DateTimeOffset opened)
    {
        public string Caller { get; } = caller;
        public ILinkHearing Ears { get; } = ears;
        public string? Language { get; } = language;
        public DateTimeOffset Touched { get; set; } = opened;
        public int Blocks { get; set; }
        public long Bytes { get; set; }
    }

    /// <param name="clock">The time, for a test to move; the wall clock otherwise.</param>
    public LinkHearings(Func<DateTimeOffset>? clock = null) => _clock = clock ?? (() => DateTimeOffset.UtcNow);

    /// <summary>How many are open now.</summary>
    public int Count { get { lock (_gate) return _open.Count; } }

    /// <summary>Opens, feeds or finishes a hearing for <paramref name="caller"/>.</summary>
    /// <param name="caller">Which app is asking: a hearing answers only to the app that opened it.</param>
    /// <param name="request">A <see cref="LinkAudioVerb.Hear"/> request.</param>
    /// <param name="begin">Opens the ears for a language; null when there are none for it.</param>
    /// <param name="log">Where the open and the finish are written, without the words.</param>
    /// <param name="ct">Stops waiting for a finish.</param>
    public async Task<LinkAudioReply> ServeAsync(string caller, LinkAudioRequest request,
                                                 Func<string?, ILinkHearing?> begin,
                                                 Action<string>? log = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(begin);

        await CloseAsync(IdleSince(_clock() - IdleLimit), "nobody fed it", log).ConfigureAwait(false);

        string name;
        Held? held;
        if (string.IsNullOrEmpty(request.Hearing))
        {
            // ONE PER APP: a second open means the app's last piece ended without saying so.
            await CloseAsync(OpenFor(caller), "the app opened another", log).ConfigureAwait(false);

            ILinkHearing? ears;
            try { ears = begin(request.Language); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                log?.Invoke($"hear: the live ears could not start: {ex.GetType().Name}: {ex.Message}");
                ears = null;
            }

            if (ears is null)
            {
                log?.Invoke($"hear: no live ears for {request.Language ?? "the phone's language"}");
                return LinkAudioReply.Failure(NoLiveEars);
            }

            name = Guid.NewGuid().ToString("N");
            held = new Held(caller, ears, request.Language, _clock());
            lock (_gate) _open[name] = held;
            log?.Invoke($"hear: {Short(name)} opened ({request.Language ?? "the phone's language"})");
        }
        else
        {
            name = request.Hearing;
            lock (_gate) _open.TryGetValue(name, out held);

            // A HEARING ANSWERS ONLY TO THE APP THAT OPENED IT: a name is not a key to somebody else's ears.
            if (held is null || !string.Equals(held.Caller, caller, StringComparison.Ordinal))
                return LinkAudioReply.Failure(Gone);
        }

        held.Touched = _clock();
        if (request.Audio is { Length: > 0 } audio)
        {
            held.Ears.Hear(audio);
            held.Blocks++;
            held.Bytes += audio.Length;
        }

        if (!request.End) return LinkAudioReply.HeardSoFar(name, held.Ears.Words);

        lock (_gate) _open.Remove(name);
        string words;
        try { words = await held.Ears.FinishAsync(ct).ConfigureAwait(false); }
        finally { await held.Ears.DisposeAsync().ConfigureAwait(false); }

        log?.Invoke($"hear: {Short(name)} finished - {held.Bytes / (double)LinkAudioFormat.BytesPerSecond:0.0} s "
                    + $"in {held.Blocks} block(s), {words.Length} chars");

        // THE WORDS THEMSELVES ONLY BEHIND THE SWITCH THAT KEEPS SPEECH (VoiceTrace.WriteSpeech).
        CircleAI.Voice.VoiceTrace.WriteSpeech($"hear heard ({held.Language ?? "default"})", words);
        return LinkAudioReply.HeardSoFar(name, words);
    }

    private List<string> IdleSince(DateTimeOffset before)
    {
        lock (_gate) return _open.Where(o => o.Value.Touched < before).Select(o => o.Key).ToList();
    }

    private List<string> OpenFor(string caller)
    {
        lock (_gate) return _open.Where(o => string.Equals(o.Value.Caller, caller, StringComparison.Ordinal))
                                 .Select(o => o.Key).ToList();
    }

    private async Task CloseAsync(List<string> names, string why, Action<string>? log)
    {
        foreach (var name in names)
        {
            Held? held;
            lock (_gate)
            {
                if (!_open.Remove(name, out held)) continue;
            }

            try { await held.Ears.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { /* closing is all that was asked */ }
            log?.Invoke($"hear: {Short(name)} closed - {why}");
        }
    }

    private static string Short(string name) => name.Length > 8 ? name[..8] : name;
}
