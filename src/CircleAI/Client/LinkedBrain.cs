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

    /// <inheritdoc />
    public Task<string> AskAsync(string prompt, Action<string>? token = null,
                                 CancellationToken ct = default) => AskAsync(prompt, spoken: false, token, ct);

    /// <summary>Asks as somebody speaking asks: the answer will be read aloud, and is not thought over first.</summary>
    public Task<string> AskSpokenAsync(string prompt, Action<string>? token = null, CancellationToken ct = default) =>
        AskAsync(prompt, spoken: true, token, ct);

    private async Task<string> AskAsync(string prompt, bool spoken, Action<string>? token, CancellationToken ct)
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
        Journal(add: new PendingAsk(rid, prompt, DateTimeOffset.UtcNow));
        var reply = await client.AskDurablyAsync(
            prompt, CircleAI.Assistant.Recalling.Question(prompt), _session, spoken: spoken,
            clientRequestId: rid,
            partial: text =>
            {
                // FRAGMENTS, NOT THE WHOLE: the typed screen appends what it is given.
                if (text.Length <= streamed.Length || !text.StartsWith(streamed, StringComparison.Ordinal)) return;
                var delta = text[streamed.Length..];
                streamed = text;
                token?.Invoke(delta);
            },
            ct: ct).ConfigureAwait(false);
        Trace($"ask: replied ok={reply.Ok} error={reply.Error ?? "-"} len={(reply.Reply ?? string.Empty).Length} streamed={streamed.Length}");
        Journal(remove: rid);   // delivered to whoever asked

        // A REFUSAL IS AN ANSWER AND MUST TRAVEL THE SAME ROAD. Returning it without
        // calling `token` looks harmless and is not: the typed screen builds its
        // bubble ONLY from streamed fragments, so an unstreamed refusal left the
        // bubble empty, and that screen then deletes an empty bubble as "the model
        // produced nothing". The service said "not linked for Chat - approve in
        // Circle AI first", the app received it in under a second, and a person saw
        // their question sitting there with no reply, no error and nothing in logcat.
        // Every caller that can render an answer can render this.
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
        Journal(add: new PendingAsk(rid, instruction, DateTimeOffset.UtcNow));
        var reply = await client.AskDurablyAsync(
            instruction, CircleAI.Assistant.Recalling.Question(instruction), _session, spoken: false,
            clientRequestId: rid,
            partial: text =>
            {
                if (text.Length <= streamed.Length || !text.StartsWith(streamed, StringComparison.Ordinal)) return;
                var delta = text[streamed.Length..];
                streamed = text;
                onFragment?.Invoke(delta);
            },
            lane: CircleAI.Assistant.Requests.AskLane.Background,
            ct: ct).ConfigureAwait(false);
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
    public async Task<string> AskWithToolsAsync(string prompt, CancellationToken ct = default)
    {
        var client = await ConnectAsync(ct).ConfigureAwait(false);
        if (client is null) return NotLinked();

        var reply = await client.AskAsync(_session, prompt, agentic: true, ct)
                                .ConfigureAwait(false);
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
        var reply = await client.AskAboutPictureAsync(question, image, _session,
            partial: text =>
            {
                if (text.Length <= streamed.Length || !text.StartsWith(streamed, StringComparison.Ordinal)) return;
                var delta = text[streamed.Length..];
                streamed = text;
                token?.Invoke(delta);
            }, ct).ConfigureAwait(false);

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
    /// </remarks>
    public async Task<string> TranscribeAsync(byte[] pcm16, string? language = null,
                                              CancellationToken ct = default)
    {
        var client = await ConnectAsync(ct).ConfigureAwait(false);
        if (client is null) return NotLinked();

        var reply = await client.TranscribeAsync(pcm16, language, ct).ConfigureAwait(false);
        // An empty transcript is a RESULT — silence, a cough, an empty room — so it
        // comes back as an empty string rather than an error a screen would show.
        return reply.Ok ? reply.Text : reply.Error ?? "CircleAI could not hear that.";
    }

    /// <summary>Say these words with the device voice; the caller plays the audio.</summary>
    /// <returns>PCM in <see cref="LinkAudioFormat"/>, or empty when it could not.</returns>
    public async Task<byte[]> SpeakAsync(string text, string? language = null,
                                         CancellationToken ct = default)
    {
        var client = await ConnectAsync(ct).ConfigureAwait(false);
        if (client is null) return Array.Empty<byte>();

        var reply = await client.SpeakAsync(text, language, ct).ConfigureAwait(false);
        return reply.Ok ? reply.Audio : Array.Empty<byte>();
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

    private sealed record PendingAsk(string Rid, string Prompt, DateTimeOffset At);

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
            var reply = await client.SubmitAskAsync(p.Rid, _session, p.Prompt,
                CircleAI.Assistant.Recalling.Question(p.Prompt), ct: ct).ConfigureAwait(false);
            if (!reply.Ok || reply.Rows.Count == 0 || LinkAskRows.ReadAsk(reply.Rows[0]) is not { IsFinal: true } done) continue;

            var answer = done.State == CircleAI.Assistant.Requests.AskState.Succeeded ? done.Text : done.Sentence ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(answer)) found.Add((CircleAI.Assistant.Recalling.Question(p.Prompt), answer));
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
            return _client;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Start a fresh conversation; the service keeps history per session id.</summary>
    public void NewSession() => _session = Guid.NewGuid().ToString("n");

    /// <inheritdoc />
    public void Dispose()
    {
        _client?.Dispose();
        _client = null;
        _gate.Dispose();
    }
}
