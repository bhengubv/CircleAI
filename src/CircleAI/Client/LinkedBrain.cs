// LinkedBrain.cs
//
// An IBrain that asks the CircleAI service instead of loading a model.
//
// WHAT MAKES A CLIENT THIN. Not fewer screens — fewer DEPENDENCIES. The hybrid
// sample referenced CircleAI.Inference and CircleAI.Device, which is how a "sample"
// came to carry the engines, the model catalogue and a 2.2 GB download; and because
// LinkIpc.HostPackage named that sample, the shared brain on a device was something
// a person got by installing a demo. Swapping DeviceBrain for this one is the whole
// change: the app keeps its screens and loses the model.
//
// IBrain WAS ALREADY THE SEAM, which is why this is small. The web head has proved
// a non-local brain works for a while — BrowserBrain is one. This is the third
// implementation of a contract that already existed, not a new abstraction.
//
// IT LIVES IN THE PRODUCT, NOT THE APP. A thin client renders and wires DI; deciding
// what to do when the service is missing, or how a turn maps onto the wire, is
// logic, and logic belongs where every client can get it.

using System;
using System.Threading;
using System.Threading.Tasks;
using Android.Content;
using CircleAI.Assistant;
using CircleAI.Linking;

namespace CircleAI.Client;

/// <summary>
/// The shared on-device brain, reached over the cross-app link.
/// </summary>
/// <remarks>
/// Binds lazily and keeps the connection: binding costs a round trip and the
/// consent check, and a brain that re-bound per question would pay both on every
/// turn. A dropped service simply fails the next call and rebinds on the one after.
/// </remarks>
public sealed class LinkedBrain : IBrain, IDrafts, IDisposable
{
    private readonly Context _context;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CircleAiLinkClient? _client;
    private string _session = Guid.NewGuid().ToString("n");

    /// <param name="context">An Android context — the application context is right here.</param>
    public LinkedBrain(Context context)
        => _context = context ?? throw new ArgumentNullException(nameof(context));

    /// <summary>Whether the CircleAI service is installed on this device at all.</summary>
    /// <remarks>
    /// A client must also declare a <c>&lt;queries&gt;</c> entry for the service package,
    /// or Android 11+ package visibility hides it and this reads false on a device
    /// where the service is installed and running — with no error anywhere.
    /// </remarks>
    public bool ServiceInstalled => CircleAiLinkClient.IsInstalled(_context);

    /// <summary>The intent that asks the person to approve this app's link.</summary>
    /// <remarks>
    /// Launched FOR RESULT by the foreground client, because a background service
    /// cannot raise a biometric sheet and because starting it for result is how the
    /// OS tells the consent screen which package is really asking.
    /// </remarks>
    public Intent ConsentIntent(LinkScope scope = LinkScope.Chat)
        => CircleAiLinkClient.ConsentIntent(scope);

    /// <inheritdoc />
    public async Task<BrainState> StateAsync(CancellationToken ct = default)
    {
        // THREE STATES, NOT TWO, because they need different things from a person:
        // not installed (install CircleAI), installed but not approved (approve the
        // link), and ready. Collapsing them into "not ready" leaves somebody with no
        // idea which of the two actions to take.
        if (!ServiceInstalled)
            // NAMED FOR WHAT IS MISSING, NOT FOR THE PACKAGE. Circle AI is two apps and
            // only one has an icon, so "CircleAI is not installed" is nonsense said to
            // somebody looking straight at the Circle AI they just installed. One
            // owner for the words - ServicePairing.
            return new BrainState(false, ServicePairing.Name + " is not installed on this device.");

        var client = await ConnectAsync(ct).ConfigureAwait(false);
        if (client is null)
            return new BrainState(false, "CircleAI is installed but this app is not linked to it yet.");

        // BOUND IS NOT APPROVED, AND SAYING OTHERWISE IS A LIE THE SCREEN REPEATS.
        // ConnectAsync only binds; the grant is checked per transaction, inside the
        // service. So this used to report "Using the shared CircleAI brain" on a link
        // nobody had approved, and the first question then came back refused - which
        // is exactly the state the three-way answer below exists to prevent.
        //
        // Capabilities is the probe because it is the cheapest verb that goes through
        // the same authorisation: its scope is Chat, and the manifest is not private,
        // so a granted link answers it immediately and an ungranted one refuses.
        var probe = await client.CapabilitiesAsync(ct).ConfigureAwait(false);
        return probe.Ok
            ? new BrainState(true, "Using the shared CircleAI brain.")
            : new BrainState(false, probe.Error ?? "This app is not linked to CircleAI yet.");
    }

    /// <summary>
    /// Raised when the service withheld an answer because the person must pass the device lock
    /// first — carrying the typed reason the <see cref="CircleAI.Linking.PersonGate"/> gave. The
    /// app head listens and raises the lock in place (a sheet needs a foreground Activity, which
    /// the service does not have), instead of leaving the person a sentence and no way to act.
    /// </summary>
    /// <remarks>
    /// THE FLAG NEEDS A WAY IN. The gated reply carries a typed reason now, but a reason the app
    /// never sees is this repo's commonest defect — a thing built with no caller. This event is
    /// that caller: thin, fired on the ask path, for the foreground head to subscribe to.
    /// </remarks>
    public event Action<EgressDenial>? AnswerWithheld;

    /// <inheritdoc />
    public Task<string> AskAsync(string prompt, Action<string>? token = null,
                                 CancellationToken ct = default) => AskAsync(prompt, spoken: false, token, ct);

    /// <inheritdoc />
    /// <remarks>
    /// THE SERVICE IS TOLD BOTH: what the brain should read, and what the person asked. It answers hellos,
    /// the time, sums and "I have a health question" itself, weighs how hard a question is, and looks things
    /// up with it - all from the question, which a framed prompt hid from it.
    /// </remarks>
    public Task<string> AskAsync(string prompt, string? question, Action<string>? token = null, CancellationToken ct = default) =>
        AskAsync(prompt, spoken: false, token, ct, question);

    /// <inheritdoc />
    /// <remarks>
    /// NO SESSION AND NOTHING IN THE JOURNAL: the service takes it as a question on its own and keeps no conversation of it,
    /// and the chat is never told of it (<see cref="CollectUnseenAsync"/>). It is quicker too. In the conversation each one
    /// was read with all those before it: on AngelDust the nine of one CV grew from 215 tokens to 2,721, and the last was
    /// two and a half minutes of reading. Still a record in the service, so that one held at the device lock is asked again
    /// once the person has passed it, as every ask is.
    /// <para>
    /// AND SAID TO BE WORK, NOT A QUESTION (2026-12-18). The service gave it what it gives a question somebody waits on: eight
    /// minutes in all, its answer sized to them, a shortcut first and the answer guard after. On AngelDust, the phone hot and
    /// the 9B at a word every four and a half seconds, "Word it better" was allowed 53 tokens of a letter, cut off mid-sentence,
    /// and the guard left 62 characters of it; and the look at a job advert ("Which of my skills does this job ask for") was
    /// answered by the memory shortcut in 190 ms, "You told me ...", where the brain should have read it.
    /// </para>
    /// </remarks>
    public async Task<string> WorkAsync(string prompt, string about, CancellationToken ct = default)
    {
        var client = await ConnectAsync(ct).ConfigureAwait(false) ?? throw new InvalidOperationException(NotLinked());
        var rid = Guid.NewGuid().ToString("N");
        var reply = await OnceUnlockedAsync("work", () => client.AskDurablyAsync(
            prompt, about, sessionId: string.Empty, clientRequestId: rid, work: true, ct: ct), ct).ConfigureAwait(false);
        Trace($"work: replied ok={reply.Ok} error={reply.Error ?? "-"} len={(reply.Reply ?? string.Empty).Length}");
        return reply.Ok ? reply.Reply ?? string.Empty : throw new InvalidOperationException(reply.Error ?? "CircleAI could not do that.");
    }

    /// <summary>Asks as somebody speaking asks: the answer will be read aloud, and is not thought over first.</summary>
    public Task<string> AskSpokenAsync(string prompt, Action<string>? token = null, CancellationToken ct = default) =>
        AskAsync(prompt, spoken: true, token, ct);

    /// <summary>
    /// Asks as somebody speaking asks, with the words they said given apart from what the model
    /// should read.
    /// </summary>
    /// <param name="prompt">What the model reads - the words, and anything this app put after them.</param>
    /// <param name="question">The words alone, for the service to look things up with.</param>
    /// <param name="token">Called with each new piece of the answer.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// RETRIEVAL IS NOT PROMPTING (Recalling.Question). A spoken turn tells the model which
    /// language to reply in, after the words, and that instruction is the least useful thing the
    /// service could search its memory and skills for - the in-process turn passes the heard words
    /// as the question for the same reason (DeviceConversation).
    /// </remarks>
    public Task<string> AskSpokenAsync(string prompt, string? question, Action<string>? token = null,
                                       CancellationToken ct = default) =>
        AskAsync(prompt, spoken: true, token, ct, question);

    private async Task<string> AskAsync(string prompt, bool spoken, Action<string>? token, CancellationToken ct,
                                        string? question = null)
    {
        // TRACED AT EVERY STEP, because the first end-to-end run of this produced a
        // question on screen with no reply, no error and not one line anywhere. A
        // seam that can fail silently has to say where it got to.
        Trace("ask: connecting");
        var client = await ConnectAsync(ct).ConfigureAwait(false);
        if (client is null) { Trace("ask: NOT CONNECTED"); return NotLinked(); }

        // AS A RECORD, NOT A BLOCKED TRANSACTION. The question is saved by the service
        // with an id before it is answered, so leaving the screen, the app being killed
        // or the service restarting does not lose it - and the answer streams in as it
        // is written instead of arriving all at once. An older service gets the old ask.
        Trace("ask: submitting");
        var streamed = string.Empty;
        var rid = Guid.NewGuid().ToString("N");
        var asked = question ?? CircleAI.Assistant.Recalling.Question(prompt);
        Journal(add: new PendingAsk(rid, prompt, DateTimeOffset.UtcNow, asked));

        // ONE PARTIAL SINK AND ONE SUBMIT, so the first ask and any retry after the device lock
        // stream into the same bubble and stay the same recorded ask (same id).
        void Stream(string fragment)
        {
            // FRAGMENTS, NOT THE WHOLE: the typed screen appends what it is given.
            if (fragment.Length <= streamed.Length || !fragment.StartsWith(streamed, StringComparison.Ordinal)) return;
            var delta = fragment[streamed.Length..];
            streamed = fragment;
            token?.Invoke(delta);
        }
        Task<LinkTurnReply> SubmitAsync() => client.AskDurablyAsync(
            prompt, asked, _session, spoken: spoken,
            clientRequestId: rid, partial: Stream, ct: ct);

        var reply = await OnceUnlockedAsync("ask", SubmitAsync, ct).ConfigureAwait(false);
        Trace($"ask: replied ok={reply.Ok} error={reply.Error ?? "-"} reason={reply.Reason ?? "-"} len={(reply.Reply ?? string.Empty).Length} streamed={streamed.Length}");

        Journal(remove: rid);   // delivered (answered, or the person did not confirm in time)

        // A REFUSAL IS AN ANSWER AND MUST TRAVEL THE SAME ROAD. Returning it without calling
        // `token` leaves the typed screen's bubble empty, and that screen deletes an empty bubble
        // as "the model produced nothing" - so a refusal that outlived the wait is streamed too.
        if (!reply.Ok)
        {
            var why = reply.Error ?? "CircleAI could not answer.";
            token?.Invoke(why);
            return why;
        }

        var text = reply.Reply ?? string.Empty;

        // STREAMED AS IT WAS WRITTEN, from the ask's record; whatever was not streamed
        // yet (an older service, or the cleaned final text's tail) goes now.
        if (streamed.Length == 0) token?.Invoke(text);
        else if (text.Length > streamed.Length && text.StartsWith(streamed, StringComparison.Ordinal))
            token?.Invoke(text[streamed.Length..]);
        return text;
    }

    /// <summary>
    /// Sends an ask; when the service holds its answer at the device lock, asks the person for the lock
    /// in place and sends the same ask again once they have passed it (<see cref="LinkLock"/>).
    /// </summary>
    /// <param name="what">What is being asked, for the trace.</param>
    /// <param name="submit">Sends it - the same ask each time.</param>
    /// <param name="ct">Stops the waiting.</param>
    /// <remarks>
    /// THE PERSON-GATE IS THE ONE REFUSAL THE APP CAN FIX IN PLACE, AND IT FIXES ITSELF. A NeedsUnlock
    /// refusal means the brain's answer is held until the person confirms at the device lock. Raise the
    /// sheet (<see cref="AnswerWithheld"/>, the app head's fingerprint/PIN prompt), then WAIT for the gate
    /// to open and ask again, so the answer arrives after they confirm instead of leaving them to ask
    /// again. Bounded, so a lock never passed does not wait forever; NoDeviceLock gets the signal and no
    /// retry, because there is nothing to pass.
    /// <para>
    /// EVERY ASK, NOT ONLY A TYPED ONE (2026-12-15). A picture and a draft were refused at the same gate
    /// and printed its sentence - "Open Circle AI and confirm it's you to continue." - inside Circle AI,
    /// with nothing to press: the person had no way to do what it said.
    /// </para>
    /// </remarks>
    private async Task<LinkTurnReply> OnceUnlockedAsync(string what, Func<Task<LinkTurnReply>> submit, CancellationToken ct)
    {
        var held = false;
        var reply = await LinkLock.OnceUnlockedAsync(
            _ => submit(),
            static r => (r.Ok, r.Reason),
            denial =>
            {
                held = denial == EgressDenial.NeedsUnlock;
                Trace(held ? $"{what}: held at the device lock; asking the person and waiting"
                           : $"{what}: refused at the device lock ({denial})");
                AnswerWithheld?.Invoke(denial);
            },
            ct).ConfigureAwait(false);

        if (held) Trace($"{what}: after the lock ok={reply.Ok} reason={reply.Reason ?? "-"}");
        return reply;
    }

    /// <inheritdoc />
    /// <remarks>
    /// THE DEEP BRAIN, AS A BACKGROUND ASK. The same durable record and the same streaming
    /// as a typed turn (see <see cref="AskAsync(string, Action{string}?, CancellationToken)"/>) -
    /// the only difference is the LANE, which the service reads to route the work to the deep
    /// slot (SlottedAskFront) instead of the floor. Journalled like any ask, so a draft that
    /// finishes while the app is away is still collected on the way back
    /// (<see cref="CollectUnseenAsync"/>), and left side-effect-free (the service's default)
    /// so a kill mid-draft resumes rather than being lost.
    /// </remarks>
    public async Task<string> DraftAsync(string instruction, Action<string>? onFragment = null, CancellationToken ct = default)
    {
        Trace("draft: connecting");
        var client = await ConnectAsync(ct).ConfigureAwait(false);
        if (client is null) { Trace("draft: NOT CONNECTED"); return NotLinked(); }

        // THE ONLY DIFFERENCE FROM A TYPED TURN IS THE LANE. Background is what
        // SlottedAskFront routes to the deep slot; everything else - the record, the
        // streaming, the journal that survives a kill - is the shared ask path.
        Trace("draft: submitting (background -> deep)");
        var streamed = string.Empty;
        var rid = Guid.NewGuid().ToString("N");
        var document = CircleAI.Assistant.Drafting.WrittenOut(instruction);
        Journal(add: new PendingAsk(rid, document, DateTimeOffset.UtcNow, instruction));
        var reply = await OnceUnlockedAsync("draft", () => client.AskDurablyAsync(
            document, CircleAI.Assistant.Recalling.Question(instruction), _session, spoken: false,
            clientRequestId: rid,
            partial: text =>
            {
                if (text.Length <= streamed.Length || !text.StartsWith(streamed, StringComparison.Ordinal)) return;
                var delta = text[streamed.Length..];
                streamed = text;
                onFragment?.Invoke(delta);
            },
            lane: CircleAI.Assistant.Requests.AskLane.Background,
            ct: ct), ct).ConfigureAwait(false);
        Trace($"draft: replied ok={reply.Ok} error={reply.Error ?? "-"} len={(reply.Reply ?? string.Empty).Length} streamed={streamed.Length}");
        Journal(remove: rid);

        if (!reply.Ok)
        {
            var why = reply.Error ?? "CircleAI could not draft that.";
            onFragment?.Invoke(why);
            return why;
        }

        var whole = reply.Reply ?? string.Empty;
        if (streamed.Length == 0) onFragment?.Invoke(whole);
        else if (whole.Length > streamed.Length && whole.StartsWith(streamed, StringComparison.Ordinal))
            onFragment?.Invoke(whole[streamed.Length..]);
        return whole;
    }

    /// <inheritdoc />
    public Task<string> AskWithToolsAsync(string prompt, CancellationToken ct = default) =>
        AskWithToolsAsync(prompt, question: null, ct);

    /// <inheritdoc />
    /// <remarks>
    /// AN ASK LIKE ANY OTHER, WITH TOOLS ALLOWED (2026-12-16). A question about the weather, the news or the
    /// battery comes through here, and it still went by the old blocking call, which had missed three things the
    /// other asks have: held at the device lock it printed "Open Circle AI and confirm it's you to continue."
    /// inside Circle AI, with nothing to press; it was lost when the app was closed; and it carried one string,
    /// so a web search was given whatever this app had put in front of the question.
    /// </remarks>
    public async Task<string> AskWithToolsAsync(string prompt, string? question, CancellationToken ct = default)
    {
        Trace("tools: connecting");
        var client = await ConnectAsync(ct).ConfigureAwait(false);
        if (client is null) { Trace("tools: NOT CONNECTED"); return NotLinked(); }

        Trace("tools: submitting");
        var rid = Guid.NewGuid().ToString("N");
        var asked = question ?? CircleAI.Assistant.Recalling.Question(prompt);
        Journal(add: new PendingAsk(rid, prompt, DateTimeOffset.UtcNow, asked));
        var reply = await OnceUnlockedAsync("tools", () => client.AskDurablyAsync(
            prompt, asked, _session, clientRequestId: rid, agentic: true, ct: ct), ct).ConfigureAwait(false);
        Trace($"tools: replied ok={reply.Ok} error={reply.Error ?? "-"} reason={reply.Reason ?? "-"} len={(reply.Reply ?? string.Empty).Length}");
        Journal(remove: rid);

        return reply.Ok ? reply.Reply ?? string.Empty
                        : reply.Error ?? "CircleAI could not answer.";
    }

    /// <inheritdoc />
    /// <remarks>
    /// THE LINK CARRIES PICTURES NOW (Step 4), shrunk to the edge a vision model accepts before they
    /// leave this app - the same budget the in-process head answers (DeviceBrain), so a screen that
    /// asks gets the one the service will use. It was zero, "do not resize", while the link carried
    /// text only.
    /// </remarks>
    public int MaxImageEdge => CircleAI.Inference.ImageBudget.VisionMaxEdge;

    /// <inheritdoc />
    /// <remarks>
    /// A QUESTION ABOUT A PICTURE IS A QUESTION AS A RECORD, with the picture beside it in the
    /// service (Step 4): accepted with an id, answered by whichever brain on the phone can see, and
    /// streamed back as it is written. An older service says it cannot take pictures, rather than a
    /// text model answering politely and wrongly about one it never saw.
    /// </remarks>
    public async Task<string> SeeAsync(string question, byte[] image, Action<string>? token = null,
                                       CancellationToken ct = default)
    {
        var client = await ConnectAsync(ct).ConfigureAwait(false);
        if (client is null) return NotLinked();

        var streamed = string.Empty;
        var reply = await OnceUnlockedAsync("picture", () => client.AskAboutPictureAsync(question, image, _session,
            partial: text =>
            {
                if (text.Length <= streamed.Length || !text.StartsWith(streamed, StringComparison.Ordinal)) return;
                var delta = text[streamed.Length..];
                streamed = text;
                token?.Invoke(delta);
            }, ct), ct).ConfigureAwait(false);

        if (!reply.Ok)
        {
            var why = reply.Error ?? "CircleAI could not look at that picture.";
            token?.Invoke(why);
            return why;
        }

        var answer = reply.Reply ?? string.Empty;
        if (streamed.Length == 0) token?.Invoke(answer);
        else if (answer.Length > streamed.Length && answer.StartsWith(streamed, StringComparison.Ordinal))
            token?.Invoke(answer[streamed.Length..]);
        return answer;
    }

    /// <summary>Transcribe audio this app recorded, using the service's recogniser.</summary>
    /// <remarks>
    /// THE SPLIT, IN ONE METHOD. This app keeps the microphone — the permission, the
    /// capture, knowing when the screen is up — and the service keeps the recogniser,
    /// which is the hundreds of megabytes nobody can duplicate per app. The bytes
    /// cross; the model does not.
    /// <para>
    /// Roughly 25 seconds fits in one call (see <see cref="LinkAudio.MaxSeconds"/>),
    /// which is a spoken question rather than a recording. Longer audio is refused
    /// with a sentence measured in seconds, not a crash.
    /// </para>
    /// <para>
    /// A REFUSAL IS THROWN, NEVER RETURNED AS WHAT SOMEBODY SAID (2026-12-12). This returned the
    /// service's sentence in place of the transcript, so a turn held at the device lock heard
    /// "Open Circle AI and confirm it's you to continue." and asked the brain that - on the P30 the
    /// person's own question was lost. The reason travels in the exception, as it does for a
    /// recording and a translation. This never raises the lock: it is what the ears call while
    /// somebody is still talking (<see cref="TranscribeOnceUnlockedAsync"/> is for after).
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The service refused or could not be reached; the message says why.</exception>
    public async Task<string> TranscribeAsync(byte[] pcm16, string? language = null,
                                              CancellationToken ct = default)
    {
        var client = await ConnectAsync(ct).ConfigureAwait(false);
        if (client is null) throw new InvalidOperationException(NotLinked());

        var reply = await client.TranscribeAsync(pcm16, language, ct).ConfigureAwait(false);
        // An empty transcript is a RESULT — silence, a cough, an empty room — so it
        // comes back as an empty string rather than an error a screen would show.
        return reply.Ok ? reply.Text : throw new InvalidOperationException(reply.Error ?? "CircleAI could not hear that.");
    }

    /// <summary>
    /// Transcribe what somebody has finished saying; if the service holds it until they pass the
    /// device lock, ask them to - in place - and hear the SAME audio again once they have.
    /// </summary>
    /// <remarks>
    /// THE ASK'S WAY WITH THE LOCK, FOR THE EARS (<see cref="LinkAudioLock.OnceUnlockedAsync"/>):
    /// raise <see cref="AnswerWithheld"/> once, then try again every second and a half for up to
    /// ninety, so what they said survives their passing the lock instead of being asked again or
    /// lost. Called AFTER the turn has stopped listening, never from the ears mid-sentence: the
    /// sheet takes the screen, and a phone stops hearing an app that is behind one.
    /// </remarks>
    /// <exception cref="InvalidOperationException">Refused for another reason, or the lock was not passed in time.</exception>
    public async Task<string> TranscribeOnceUnlockedAsync(byte[] pcm16, string? language = null,
                                                          CancellationToken ct = default)
    {
        var client = await ConnectAsync(ct).ConfigureAwait(false);
        if (client is null) throw new InvalidOperationException(NotLinked());

        var held = false;
        var reply = await LinkAudioLock.OnceUnlockedAsync(
            tok => client.TranscribeAsync(pcm16, language, tok),
            denial =>
            {
                held = denial == EgressDenial.NeedsUnlock;
                if (held) Trace("hear: held at the device lock; waiting for the person");
                AnswerWithheld?.Invoke(denial);
            },
            ct).ConfigureAwait(false);

        if (held) Trace($"hear: after the lock ok={reply.Ok} reason={reply.Reason ?? "-"}");
        return reply.Ok ? reply.Text : throw new InvalidOperationException(reply.Error ?? "CircleAI could not hear that.");
    }

    /// <summary>Write down a recording this app holds, with the service's ears.</summary>
    /// <param name="path">The recording, in this app's own storage.</param>
    /// <param name="language">BCP-47 of what is said, or null to let the service decide.</param>
    /// <param name="progress">Fraction done, 0 to 1. A recording takes about as long as it lasts on a P30.</param>
    /// <param name="ct">Stops following, and stops the service writing it down.</param>
    /// <returns>What was said, when, and - where the service can tell - by whom.</returns>
    /// <remarks>
    /// A REFUSAL IS THROWN, NOT RETURNED. An empty transcript is a real answer - a recording of a
    /// quiet room - and a screen that got one for "the service is too old" would tell somebody
    /// nothing was said in a recording full of speech, which is exactly what this replaced. The
    /// reason travels in the exception, in words the screen can show.
    /// </remarks>
    public async Task<Transcript> TranscribeFileAsync(string path, string? language = null,
                                                     IProgress<double>? progress = null,
                                                     CancellationToken ct = default)
    {
        var client = await ConnectAsync(ct).ConfigureAwait(false);
        if (client is null) throw new InvalidOperationException(NotLinked());

        Trace("recording: sending");
        var result = await client.TranscribeRecordingAsync(path, language, progress, ct).ConfigureAwait(false);
        Trace($"recording: ok={result.Ok} chars={result.Transcript.Text.Length} lines={result.Transcript.Lines.Count} error={result.Error ?? "-"}");

        return result.Ok
            ? result.Transcript
            : throw new InvalidOperationException(result.Error ?? "Circle AI could not write that recording down.");
    }

    /// <summary>Say these words with the device voice; the caller plays the audio.</summary>
    /// <returns>PCM in <see cref="LinkAudioFormat"/>, or empty when it could not - the log says why.</returns>
    /// <remarks>
    /// HELD AT THE DEVICE LOCK, IT ASKS FOR THE LOCK (2026-12-13), as <see cref="SpeakOnceUnlockedAsync"/>
    /// does; a caller that has to say why it went quiet uses that one and reads the reply.
    /// </remarks>
    public async Task<byte[]> SpeakAsync(string text, string? language = null,
                                         CancellationToken ct = default)
    {
        var reply = await SpeakOnceUnlockedAsync(text, language, ct).ConfigureAwait(false);
        return reply.Ok ? reply.Audio : Array.Empty<byte>();
    }

    /// <summary>
    /// Say these words with the device voice; if the service holds the voice until the person passes
    /// the device lock, ask them to - in place - and say it once they have.
    /// </summary>
    /// <returns>The service's reply: the audio, for the caller to play, or why there is none.</returns>
    /// <remarks>
    /// THE VOICE WENT QUIET AT THE LOCK AND SAID NOTHING ABOUT IT (2026-12-13). The service holds every
    /// audio request until the person has passed the device lock (CircleNeuronLinkService.ServeAudioAsync)
    /// and starts every run with the lock closed; translating is not held. So after the service was
    /// replaced on the P30 the Translate screen showed the Japanese and the voice said none of it: each
    /// sentence came back refused, this returned empty audio, the passage was "0/3 sentences" in 211 ms,
    /// nothing asked for the lock, and neither process logged a word. The ask and the ears have raised
    /// the lock in place since 2026-12-12 (<see cref="AnswerWithheld"/>); the voice does it the same way
    /// now (<see cref="LinkAudioLock.OnceUnlockedAsync"/>), and a refusal that outlives the wait is
    /// returned with its reason and logged, never turned into silence here.
    /// </remarks>
    public async Task<LinkAudioReply> SpeakOnceUnlockedAsync(string text, string? language = null,
                                                             CancellationToken ct = default)
    {
        var client = await ConnectAsync(ct).ConfigureAwait(false);
        if (client is null)
        {
            Trace("speak: NOT CONNECTED");
            return LinkAudioReply.Failure(NotLinked());
        }

        var held = false;
        var reply = await LinkAudioLock.OnceUnlockedAsync(
            tok => client.SpeakAsync(text, language, tok),
            denial =>
            {
                held = denial == EgressDenial.NeedsUnlock;
                Trace(held ? "speak: held at the device lock; asking the person and waiting"
                           : $"speak: refused at the device lock ({denial})");
                AnswerWithheld?.Invoke(denial);
            },
            ct).ConfigureAwait(false);

        if (held) Trace($"speak: after the lock ok={reply.Ok} reason={reply.Reason ?? "-"}");
        if (!reply.Ok) Trace($"speak: not said - {reply.Error ?? "no reason given"}");
        return reply;
    }

    /// <inheritdoc />
    /// <remarks>
    /// THE SERVICE'S TRANSLATE VERB, NOT A TURN. The engine runs where the brain is, on the
    /// brain the device chose, as a plain ask - no persona and no notes in front of its prompt.
    /// An older service has no such verb and says "unknown verb"; then the engine runs over an
    /// ordinary turn instead (IBrain's default), which is what translating here did before.
    /// <para>
    /// A FAILURE IS THROWN, NOT RETURNED: a returned sentence would be read out as the
    /// translation. The caller turns it into words a person can act on.
    /// </para>
    /// </remarks>
    public async Task<string> TranslateAsync(string text, string? fromTag, string toTag, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var client = await ConnectAsync(ct).ConfigureAwait(false);
        if (client is null) throw new InvalidOperationException(NotLinked());

        var reply = await client.TranslateAsync(text, fromTag, toTag, ct).ConfigureAwait(false);
        if (reply.Ok) return LinkTranslateRows.Translation(reply.Rows);
        if (reply.Error == "unknown verb")
        {
            Trace("translate: the service has no translate verb; translating over a turn");
            return await BrainTranslation.TranslateAsync(this, text, fromTag, toTag, ct).ConfigureAwait(false);
        }
        throw new InvalidOperationException(reply.Error ?? "Circle AI could not translate that.");
    }

    /// <summary>
    /// What this app recorded, said again in another language by the service: its ears, its
    /// brain and its voice in one request. The caller plays <see cref="LinkAudioReply.Audio"/>.
    /// </summary>
    public async Task<LinkAudioReply> TranslateSpeechAsync(byte[] pcm16, string? fromTag, string toTag, CancellationToken ct = default)
    {
        var client = await ConnectAsync(ct).ConfigureAwait(false);
        if (client is null) return LinkAudioReply.Failure(NotLinked());
        return await client.TranslateSpeechAsync(pcm16, fromTag, toTag, ct).ConfigureAwait(false);
    }

    /// <summary>The bound client, for the siblings that ride the same link.</summary>
    /// <remarks>
    /// ONE BIND PER APP, not one per contract. LinkedMemory needs the same service,
    /// the same consent and the same connection; giving it its own would cost a second
    /// round trip and a second grant check for nothing, and would leave two objects
    /// disagreeing about whether the link is up.
    /// </remarks>
    internal Task<CircleAiLinkClient?> LinkAsync(CancellationToken ct) => ConnectAsync(ct);

    /// <summary>
    /// The service's live ears for one piece of speech (<see cref="LinkedHearing"/>), or null when it has none for
    /// <paramref name="language"/>, or is not linked.
    /// </summary>
    /// <param name="language">BCP-47 of what is said, or null to let the service choose.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>Which languages have live ears is the service's call; this only asks.</remarks>
    public async Task<CircleAI.Voice.IHearingStream?> OpenHearingAsync(string? language, CancellationToken ct = default)
    {
        var client = await ConnectAsync(ct).ConfigureAwait(false);
        if (client is null)
        {
            Trace("hear: NOT CONNECTED");
            return null;
        }
        return await LinkedHearing.OpenAsync(client, language, Trace, ct).ConfigureAwait(false);
    }

    /// <summary>One line per step of a turn, to logcat.</summary>
    /// <remarks>
    /// Android.Util.Log directly: ILogger reaches nothing on Android, which is how a
    /// whole failing path came to produce no output at all.
    /// </remarks>
    private static void Trace(string line)
    {
        try { Android.Util.Log.Info("CircleAI.Link", line); } catch { }
    }

    private static string NotLinked() =>
        "CircleAI is not linked to this app yet. Approve the link to use the shared brain.";

    // ── questions this app has not seen the answer to ────────────────────────
    //
    // EVERY QUESTION IS WRITTEN DOWN HERE UNTIL ITS ANSWER REACHES THE SCREEN. If the
    // app is closed - or killed - while the service is answering, the service keeps the
    // question and its answer; this file is how the app remembers to go and get it.
    // Asking again with the SAME request id is how it is fetched: the service answers
    // with the ask it already has, and never asks the model a second time.

    // THE QUESTION AS IT WAS ASKED, beside what the model was given: an answer that arrives late is shown under the
    // person's own words, never under a paragraph this app wrote. Null in a file an older build left.
    private sealed record PendingAsk(string Rid, string Prompt, DateTimeOffset At, string? Question = null);

    private static readonly object JournalGate = new();

    private static string JournalPath => System.IO.Path.Combine(CircleAI.Assistant.Device.AppPaths.Data, "pending-asks.json");

    private static void Journal(PendingAsk? add = null, string? remove = null)
    {
        lock (JournalGate)
        {
            try
            {
                var list = ReadJournal();
                if (add is not null) list.Add(add);
                if (remove is not null) list.RemoveAll(p => p.Rid == remove);
                list.RemoveAll(p => DateTimeOffset.UtcNow - p.At > TimeSpan.FromDays(6));   // the service forgets at seven
                System.IO.Directory.CreateDirectory(CircleAI.Assistant.Device.AppPaths.Data);
                System.IO.File.WriteAllText(JournalPath, System.Text.Json.JsonSerializer.Serialize(list));
            }
            catch (Exception ex) { Trace("ask journal: " + ex.GetType().Name); }
        }
    }

    private static System.Collections.Generic.List<PendingAsk> ReadJournal()
    {
        try
        {
            return System.IO.File.Exists(JournalPath)
                ? System.Text.Json.JsonSerializer.Deserialize<System.Collections.Generic.List<PendingAsk>>(System.IO.File.ReadAllText(JournalPath)) ?? new()
                : new();
        }
        catch { return new(); }
    }

    /// <inheritdoc />
    public async Task<System.Collections.Generic.IReadOnlyList<(string Question, string Answer)>> CollectUnseenAsync(CancellationToken ct = default)
    {
        var found = new System.Collections.Generic.List<(string, string)>();
        System.Collections.Generic.List<PendingAsk> pending;
        lock (JournalGate) pending = ReadJournal();
        if (pending.Count == 0) return found;

        var client = await ConnectAsync(ct).ConfigureAwait(false);
        if (client is null || await client.ProtocolAsync(ct).ConfigureAwait(false) < 2) return found;

        foreach (var p in pending)
        {
            var asked = p.Question ?? CircleAI.Assistant.Recalling.Question(p.Prompt);
            var reply = await client.SubmitAskAsync(p.Rid, _session, p.Prompt, asked, ct: ct).ConfigureAwait(false);
            if (!reply.Ok || reply.Rows.Count == 0 || LinkAskRows.ReadAsk(reply.Rows[0]) is not { IsFinal: true } done) continue;

            var answer = done.State == CircleAI.Assistant.Requests.AskState.Succeeded ? done.Text : done.Sentence ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(answer)) found.Add((asked, answer));
            Journal(remove: p.Rid);
        }
        Trace($"ask journal: {found.Count} answer(s) collected that arrived while away");
        return found;
    }

    private async Task<CircleAiLinkClient?> ConnectAsync(CancellationToken ct)
    {
        if (_client is not null) return _client;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Re-check inside the gate: several screens can ask at once on a cold
            // start, and binding twice wastes a round trip and a consent check.
            if (_client is not null) return _client;
            // Default bind timeout (10 s). A cold service has to start before it can
            // answer, and a shorter wait would report "not linked" for a service that
            // is merely waking up.
            _client = await CircleAiLinkClient.ConnectAsync(_context, timeout: null, ct)
                                              .ConfigureAwait(false);

            // AN ANSWER UNDER WAY CAN BE HELD TOO: a service that restarts while it is answering comes
            // back with its lock closed, and only the link, following that answer, can see it.
            if (_client is not null) _client.Withheld = denial => AnswerWithheld?.Invoke(denial);
            return _client;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Start a fresh conversation; the service keeps history per session id.</summary>
    public void NewSession() => _session = Guid.NewGuid().ToString("n");

    /// <summary>What the service's half of "Forget me" is called when it could not be reached, or would not.</summary>
    public const string WhatItWasTold = "what you have told the assistant";

    /// <summary>
    /// Forgets this app's end of the conversation - the questions still owed an answer, by their words, and the session the
    /// brain is carrying on - and has the service forget everything it holds about the person. What could not be deleted, as a
    /// person would say it; empty when nothing is left.
    /// </summary>
    public async Task<System.Collections.Generic.IReadOnlyList<string>> ForgetEverythingAsync(CancellationToken ct = default)
    {
        var left = new System.Collections.Generic.List<string>();
        lock (JournalGate)
            if (!CircleAI.Assistant.Erase.File(JournalPath)) left.Add("the questions still waiting for an answer");
        NewSession();

        var client = await ConnectAsync(ct).ConfigureAwait(false);
        if (client is null) { left.Add(WhatItWasTold); return left; }

        // HELD AT THE LOCK, IT ASKS FOR THE LOCK AND CARRIES ON, as a question does.
        var reply = await LinkLock.OnceUnlockedAsync(
            client.ForgetAsync, r => (r.Ok, r.Reason), denial => AnswerWithheld?.Invoke(denial), ct).ConfigureAwait(false);
        Trace($"forget: ok={reply.Ok} error={reply.Error ?? "-"} left={reply.Rows.Count}");
        if (!reply.Ok) left.Add(WhatItWasTold);
        left.AddRange(reply.Rows.Where(r => r.Count > 0).Select(r => r[0]));
        return left;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _client?.Dispose();
        _client = null;
        _gate.Dispose();
    }
}
