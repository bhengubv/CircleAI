// LinkAudio.cs
//
// Carrying sound across the cross-app link.
//
// WHY THE SPLIT IS HERE AND NOT ELSEWHERE. The microphone belongs to the FOREGROUND
// app: it holds the permission, it knows when the screen is up, it starts and stops
// on a tap. The MODELS belong to the service, because a recogniser and a voice are
// hundreds of megabytes and fifteen apps on a 3 GB phone cannot each hold a copy.
// So the client records and plays; the service transcribes and synthesises. Shipping
// the microphone itself to a background service would be more moving parts for less.
//
// THE CONSTRAINT THAT SHAPES ALL OF THIS: a binder transaction has a hard limit of
// about ONE MEGABYTE, shared across everything in flight in the process — exceed it
// and the kernel throws TransactionTooLargeException, which surfaces as an unrelated
// crash in whichever call happens to be unlucky. 16 kHz 16-bit mono PCM is 32 kB per
// second, so a megabyte is roughly THIRTY SECONDS of speech. That is enough for a
// spoken question and nowhere near enough for a recording, which is why the limit is
// declared here, checked before the transact, and reported as a refusal naming the
// number rather than left to become a crash somewhere else.
//
// Longer audio needs a ParcelFileDescriptor rather than a bigger buffer: Android's
// answer to "too large for a transaction" is to pass a handle and stream. That is a
// second transaction shape and it is deliberately NOT built yet — a spoken turn fits,
// and building streaming before anything needs it would be guessing at the shape.

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace CircleAI.Linking;

/// <summary>What the service should do with a piece of audio, or produce as one.</summary>
public enum LinkAudioVerb
{
    /// <summary>Audio in, text out. The service runs the recogniser.</summary>
    Transcribe = 0,

    /// <summary>Text in, audio out. The service runs the voice.</summary>
    Speak = 1,

    /// <summary>
    /// Audio in, audio and text out, in another language: the service's ears transcribe it, its
    /// brain translates it, its voice speaks the translation. One request, three models, all
    /// already where the models live.
    /// </summary>
    Translate = 2,

    /// <summary>
    /// Audio in as it is being said, the words so far out: the service's LIVE ears, held open across calls.
    /// A request with no <see cref="LinkAudioRequest.Hearing"/> opens one and the reply names it; later
    /// requests add audio to it; one with <see cref="LinkAudioRequest.End"/> finishes it. Refused when the
    /// service has no live ears for the language - the caller then reads its pieces the ordinary way.
    /// </summary>
    /// <remarks>
    /// A NOTE-TAKER WRITES AS THEY HEAR (2026-12-13). Transcribe put nothing on the screen until a piece of
    /// speech had ended - five seconds of quiet or twenty-five of talking - because the only ears the link
    /// reached read finished clips. The service has had ears that take audio as it arrives
    /// (<see cref="ILinkSpeech.BeginHearing"/>) since the wake turn needed them; this is the way in to them.
    /// </remarks>
    Hear = 3,
}

/// <summary>
/// The audio format both sides agree on, stated rather than negotiated.
/// </summary>
/// <remarks>
/// ONE FORMAT, because a negotiation is a thing that can disagree. 16 kHz mono
/// 16-bit little-endian PCM is what the recognisers this product catalogues are
/// trained on (Whisper and the Zipformer wake word both resample to it), so anything
/// else would be converted at one end or the other anyway. Raw PCM rather than a
/// container: a header would be bytes spent describing what is already fixed.
/// </remarks>
public static class LinkAudioFormat
{
    /// <summary>Samples per second: 16 000.</summary>
    public const int SampleRate = 16_000;

    /// <summary>Channels: 1. Speech is mono; a second channel is double the bytes for nothing.</summary>
    public const int Channels = 1;

    /// <summary>Bits per sample: 16, signed little-endian.</summary>
    public const int BitsPerSample = 16;

    /// <summary>Bytes one second of this format occupies: 32 000.</summary>
    public const int BytesPerSecond = SampleRate * Channels * BitsPerSample / 8;
}

/// <summary>A request to transcribe audio, synthesise it, or translate it.</summary>
/// <param name="Verb">Which direction.</param>
/// <param name="Audio">PCM for <see cref="LinkAudioVerb.Transcribe"/> and Translate; empty for Speak.</param>
/// <param name="Text">The words for <see cref="LinkAudioVerb.Speak"/>; empty otherwise.</param>
/// <param name="Language">BCP-47 tag of what is said, or null to let the service choose.</param>
/// <param name="Target">BCP-47 tag a <see cref="LinkAudioVerb.Translate"/> comes back in; null otherwise.</param>
/// <param name="Hearing">
/// For <see cref="LinkAudioVerb.Hear"/>: which open hearing the audio is for, or empty to open one. Null otherwise.
/// </param>
/// <param name="End">For <see cref="LinkAudioVerb.Hear"/>: this is the last of the audio, so finish and close it.</param>
public sealed record LinkAudioRequest(
    LinkAudioVerb Verb,
    byte[] Audio,
    string Text = "",
    string? Language = null,
    string? Target = null,
    string? Hearing = null,
    bool End = false);

/// <summary>What came back.</summary>
/// <param name="Ok">False when the service refused or failed; <paramref name="Error"/> says why.</param>
/// <param name="Text">The transcript, for Transcribe; the translation, for Translate.</param>
/// <param name="Audio">PCM, for Speak and Translate.</param>
/// <param name="Error">Why not, when not ok.</param>
/// <param name="Heard">What was heard before it was translated, for Translate; null otherwise.</param>
/// <param name="Reason">
/// The TYPED reason it failed, when one applies - an <see cref="EgressDenial"/> name, as a turn's
/// reply carries it (<see cref="LinkTurnReply.Reason"/>), so a caller acts on the kind (raise the
/// device lock) without reading <paramref name="Error"/>'s sentence. Null when none applies.
/// Appended, so an older peer neither writes nor reads it.
/// </param>
/// <param name="Hearing">
/// For <see cref="LinkAudioVerb.Hear"/>: the open hearing's name, for the next request to carry. Null for every
/// other verb, and on a failure.
/// </param>
/// <remarks>
/// THE REASON NEVER REACHED AUDIO (2026-12-12). It was added to the turn and the verbs, and a
/// transcript held at the device lock still crossed as nothing but the sentence - which the app
/// then took for what the person had said: on the P30 the question asked of the brain was "Open
/// Circle AI and confirm it's you to continue.", and the person's own was lost.
/// </remarks>
public sealed record LinkAudioReply(bool Ok, string Text, byte[] Audio, string? Error, string? Heard = null, string? Reason = null,
                                    string? Hearing = null)
{
    /// <summary>A transcript came back.</summary>
    public static LinkAudioReply Transcribed(string text) => new(true, text, Array.Empty<byte>(), null);

    /// <summary>The words an open hearing has so far - or, when it was finished, all of them - and its name.</summary>
    /// <param name="hearing">The hearing's name, for the next request to carry.</param>
    /// <param name="words">The words so far; empty is a result (nothing said yet).</param>
    public static LinkAudioReply HeardSoFar(string hearing, string words) =>
        new(true, words ?? string.Empty, Array.Empty<byte>(), null, Hearing: hearing ?? string.Empty);

    /// <summary>Spoken audio came back.</summary>
    public static LinkAudioReply Spoke(byte[] audio) => new(true, string.Empty, audio, null);

    /// <summary>
    /// A translation came back: what was heard, what it is in the other language, and that
    /// spoken. Audio may be empty when nothing was heard - a quiet room is a result.
    /// </summary>
    public static LinkAudioReply Translated(string heard, string translation, byte[] audio) =>
        new(true, translation ?? string.Empty, audio ?? Array.Empty<byte>(), null, heard ?? string.Empty);

    /// <summary>It did not work, and this is why in words safe to show a person.</summary>
    public static LinkAudioReply Failure(string error) => new(false, string.Empty, Array.Empty<byte>(), error);

    /// <summary>A failure carrying the typed <paramref name="reason"/> (an <see cref="EgressDenial"/> name).</summary>
    /// <remarks>
    /// A SEPARATE OVERLOAD, NOT AN OPTIONAL PARAMETER, for the reason <see cref="LinkTurnReply.Failure(string, string?)"/>
    /// gives: <c>Failure</c> is handed to the transact helper as a method group, and that conversion
    /// needs the one-parameter member above.
    /// </remarks>
    public static LinkAudioReply Failure(string error, string? reason) =>
        new(false, string.Empty, Array.Empty<byte>(), error, Reason: reason);
}

/// <summary>
/// What an app does when the service holds its audio until the person passes the device lock: say so,
/// once, and ask again until they have.
/// </summary>
/// <remarks>
/// THE ASK'S WAY WITH THE LOCK (LinkedBrain), FOR SOUND. The service holds every audio request at
/// the <see cref="PersonGate"/> and starts every run with it closed, and only a foreground screen can
/// show the lock. So the app is told - <c>withheld</c>, which the app head turns into its lock sheet -
/// and the same request is made again every <see cref="Every"/> until it is let through, the reason
/// changes, or <see cref="Wait"/> is up. What came back last is returned, so a caller that is still
/// refused can say why. A phone with no lock is told and not waited for: there is nothing to pass.
/// <para>
/// HERE AND NOT IN THE CLIENT because the client is Android-only and this is the part that can be
/// wrong: the test legs run it.
/// </para>
/// </remarks>
public static class LinkAudioLock
{
    /// <summary>How long a request held at the lock waits for the person: ninety seconds, as an ask waits.</summary>
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(90);

    /// <summary>How often it asks again while it waits: every second and a half, as an ask does.</summary>
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(1.5);

    /// <summary>
    /// Makes the request; when it is held at the device lock, says so once and makes it again until it
    /// is let through, the reason changes, or the wait is up.
    /// </summary>
    /// <param name="attempt">The request - made once, and again only while it is held at the lock.</param>
    /// <param name="withheld">Told the reason, once, when the reply is a <see cref="EgressDenial"/>.</param>
    /// <param name="ct">Stops the waiting; thrown when it does.</param>
    /// <param name="wait">How long to wait for the person; <see cref="Wait"/> when null.</param>
    /// <param name="every">How often to ask again; <see cref="Every"/> when null.</param>
    /// <returns>The last reply: let through, refused for another reason, or still held when the wait ran out.</returns>
    public static async Task<LinkAudioReply> OnceUnlockedAsync(
        Func<CancellationToken, Task<LinkAudioReply>> attempt,
        Action<EgressDenial>? withheld,
        CancellationToken ct = default,
        TimeSpan? wait = null,
        TimeSpan? every = null)
    {
        ArgumentNullException.ThrowIfNull(attempt);

        var reply = await attempt(ct).ConfigureAwait(false);
        if (reply.Ok) return reply;

        var denial = EgressDenialCode.Parse(reply.Reason);
        if (denial != EgressDenial.None) withheld?.Invoke(denial);
        if (denial != EgressDenial.NeedsUnlock) return reply;

        var waited = Stopwatch.StartNew();
        var limit = wait ?? Wait;
        var step = every ?? Every;
        while (waited.Elapsed < limit)
        {
            await Task.Delay(step, ct).ConfigureAwait(false);
            reply = await attempt(ct).ConfigureAwait(false);
            if (reply.Ok || EgressDenialCode.Parse(reply.Reason) != EgressDenial.NeedsUnlock) break;
        }
        return reply;
    }
}

/// <summary>Limits and checks for audio on the link.</summary>
public static class LinkAudio
{
    /// <summary>
    /// The most audio one transaction may carry: <b>800 kB</b>, about 25 seconds.
    /// </summary>
    /// <remarks>
    /// UNDER the kernel's ~1 MB binder budget on purpose, and by a wide margin. That
    /// budget is shared across every transaction in flight in the process, not owned
    /// by this one, so a call sized to the documented maximum fails whenever
    /// something else is talking — intermittently, and blamed on whatever else was
    /// unlucky. Leaving a quarter of it spare is what makes the failure mode
    /// deterministic.
    /// </remarks>
    public const int MaxAudioBytes = 800 * 1024;

    /// <summary>Seconds of speech <see cref="MaxAudioBytes"/> holds, for a message to a person.</summary>
    public static double MaxSeconds => (double)MaxAudioBytes / LinkAudioFormat.BytesPerSecond;

    /// <summary>
    /// Whether this much audio can cross, and a sentence saying why not when it cannot.
    /// </summary>
    /// <remarks>
    /// CHECKED BEFORE THE TRANSACT, on both sides. A client that skips it gets
    /// TransactionTooLargeException — which names neither the size nor the caller and
    /// can land on an unrelated call — and a service that trusts the client to have
    /// checked is a service any app can crash.
    /// </remarks>
    public static bool Fits(int byteCount, out string? refusal)
    {
        if (byteCount < 0)
        {
            refusal = "Audio length cannot be negative.";
            return false;
        }
        if (byteCount > MaxAudioBytes)
        {
            refusal = $"That is {byteCount / (double)LinkAudioFormat.BytesPerSecond:0.#} seconds of audio; "
                    + $"the link carries at most {MaxSeconds:0.#}. Send it in shorter pieces.";
            return false;
        }
        refusal = null;
        return true;
    }
}
