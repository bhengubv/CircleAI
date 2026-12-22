// CircleAiLinkClient.cs
//
// The host-app side of the cross-app link: find the shared brain, bind it, ask.
//
// The mirror of CircleNeuronLinkService. It writes the same interface token and
// the same flat string map (LinkTurnCodec) into a Parcel, transacts, and reads
// the reply back. The transaction BLOCKS until the brain answers — the 0.6B is
// slow — so AskAsync runs it off the calling thread; never call the underlying
// binder from the UI thread.
//
// PACKAGE VISIBILITY. On Android 11+ a host app cannot see or bind the CircleAI
// service unless its OWN manifest declares a <queries> entry for the CircleAI
// package (or the link action). Without it IsInstalled reads false and the bind
// is refused, even though the app is installed. See the sample LinkDemo manifest.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using CircleAI.Linking;

namespace CircleAI.Client;

/// <summary>Binds the CircleAI standalone service and asks the shared brain a turn.</summary>
public sealed class CircleAiLinkClient : Java.Lang.Object, IServiceConnection, IDisposable
{
    private readonly Context _context;

    // THE BINDER IS NOT A ONE-SHOT, AND TREATING IT AS ONE IS WHY A PERSON WAS
    // ASKED TO SWITCH THE BRAIN ON.
    //
    // Measured on the P30 on 2026-10-09:
    //
    //   19:03:49  Killing 8610:…circleai.service (adj 100):
    //             iAwareK[abnormProc](adj:-10000,type:service)
    //   19:04:21  …circleai.service back up as pid 11233, brain loaded, 593 MB
    //   19:05:25  W/CircleAI.Link(8465): transact failed: DeadObjectException
    //   19:06:03  W/CircleAI.Link(8465): transact failed: DeadObjectException
    //
    // The service was ALIVE from 19:04:21 and the app went on transacting with the
    // corpse. _bound was a single TaskCompletionSource: once it carried a binder,
    // OnServiceDisconnected's TrySetResult(null) was a no-op, and so was the
    // TrySetResult on the RECONNECT. Bind.AutoCreate had done its job and handed
    // back a fresh binder; this class threw it away and kept the dead one forever.
    //
    // So every ask failed with "Circle AI stopped - ask again and it will start up",
    // asking again did exactly the same thing, and under it sat a button asking a
    // person to go and start the brain themselves. You do not ask someone to turn
    // their brain on before you speak to them.
    //
    // The app being open IS the service running - the bind is AutoCreate and lives
    // as long as the app does. These three fields make the client believe that:
    // _live is the binder currently thought good, _bound is a waiter that is
    // REPLACED on every death so the next caller waits for the restart instead of
    // being handed a corpse, and _gate keeps the swap atomic against the binder
    // threadpool, which delivers the callbacks.
    private readonly object _gate = new();
    private TaskCompletionSource<IBinder?> _bound =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IBinder? _live;
    private volatile bool _isBound;   // written by the binder callbacks, a delayed rebind and Dispose

    /// <summary>
    /// How long a call waits for the service to come back before giving up.
    /// </summary>
    /// <remarks>
    /// Measured: iAware killed it at 19:03:49 and Android had it serving again by
    /// 19:04:21 - 32 seconds, on a phone with its swap exhausted. The old code gave
    /// it none at all. This is deliberately longer than that worst case, because
    /// the alternative to waiting is the screen that started all this.
    /// </remarks>
    private static readonly TimeSpan RestartGrace = TimeSpan.FromSeconds(45);

    private CircleAiLinkClient(Context context) => _context = context;

    /// <summary>
    /// Told, once, when an answer under way is held at the device lock, so the app can ask the person
    /// for it where they are. Set by the brain that owns this link (<see cref="LinkedBrain.AnswerWithheld"/>).
    /// </summary>
    internal Action<EgressDenial>? Withheld { get; set; }

    /// <summary>
    /// The binder to use right now, waiting out a restart if the service has died.
    /// </summary>
    private async Task<IBinder?> LiveBinderAsync(TimeSpan timeout, CancellationToken ct)
    {
        Task<IBinder?> waiter;
        lock (_gate)
        {
            if (_live is not null) return _live;
            waiter = _bound.Task;
        }

        // A CLIENT WITH NO BINDING AT ALL HAS NOTHING TO WAIT FOR. A rebind after a
        // package update can fail while the installer still holds the package, and
        // then no callback will ever arrive - so the call that needs the service is
        // the one that binds again.
        if (!_isBound) Rebind();

        return await WaitOrNull(waiter, timeout, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Drops a binder that has just thrown <see cref="DeadObjectException"/>, so the
    /// next caller waits for the reconnect rather than reusing it.
    /// </summary>
    /// <remarks>
    /// DONE FROM THE FAILURE, NOT ONLY FROM OnServiceDisconnected, because the
    /// callback can arrive after the transact that discovered the death - and a
    /// caller that has already been handed the dead binder would otherwise burn its
    /// one retry on the same corpse.
    /// <para>
    /// The reference check matters: by the time a slow caller reports its failure
    /// the service may already be back and _live may hold the NEW binder. Clearing
    /// it then would throw away a good connection on the strength of stale news.
    /// </para>
    /// </remarks>
    private void Invalidate(IBinder dead)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_live, dead)) return;
            _live = null;
            if (_bound.Task.IsCompleted)
                _bound = new TaskCompletionSource<IBinder?>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    /// <summary>Is the CircleAI standalone installed on this device?</summary>
    /// <remarks>Requires the host manifest's &lt;queries&gt; entry (Android 11+),
    /// or this reads false even when it is installed.</remarks>
    public static bool IsInstalled(Context context)
    {
        ArgumentNullException.ThrowIfNull(context);
        try
        {
            context.PackageManager!.GetPackageInfo(LinkIpc.HostPackage, (PackageInfoFlags)0);
            return true;
        }
        catch (PackageManager.NameNotFoundException) { return false; }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// The intent to launch Circle AI's link-approval screen. Start it with
    /// <c>StartActivityForResult</c> from a foreground Activity (the biometric
    /// sheet needs one) and treat <c>Result.Ok</c> as approved; then call
    /// <see cref="AskAsync"/>. On a later ask the grant already exists.
    /// </summary>
    public static Intent ConsentIntent(LinkScope scope = LinkScope.Chat)
    {
        var intent = new Intent(LinkIpc.ConsentAction);
        intent.SetPackage(LinkIpc.HostPackage);
        intent.PutExtra(LinkIpc.ScopeExtra, (int)scope);
        return intent;
    }

    /// <summary>
    /// The intent to launch Circle AI's microphone screen. Start it with
    /// <c>StartActivityForResult</c> from a foreground Activity, exactly like
    /// <see cref="ConsentIntent"/>; <c>Result.Ok</c> means the microphone is allowed.
    /// <c>ServiceMicrophone</c> does all of that for you.
    /// </summary>
    /// <param name="quietly">
    /// Asked without anybody pressing anything: a phone that will not ask again is
    /// left alone rather than taken to Settings.
    /// </param>
    /// <param name="startListening">
    /// This launch is to START the wake word from a visible screen, which from
    /// Android 11 is the only kind of start that is given a microphone. See
    /// <see cref="LinkIpc.StartExtra"/>.
    /// </param>
    public static Intent MicrophoneIntent(bool quietly = false, bool startListening = false)
    {
        var intent = new Intent(LinkIpc.MicrophoneAction);
        intent.SetPackage(LinkIpc.HostPackage);
        intent.PutExtra(LinkIpc.QuietExtra, quietly);
        intent.PutExtra(LinkIpc.StartExtra, startListening);
        return intent;
    }

    /// <summary>Bind the CircleAI link service. Null when it is not installed or
    /// the bind is refused.</summary>
    public static async Task<CircleAiLinkClient?> ConnectAsync(
        Context context, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var app = context.ApplicationContext ?? context;

        var client = new CircleAiLinkClient(app);
        var intent = new Intent(LinkIpc.BindAction);
        intent.SetPackage(LinkIpc.HostPackage);

        client._isBound = app.BindService(intent, client, Bind.AutoCreate);
        if (!client._isBound) { client.Dispose(); return null; }

        // THROUGH THE SAME HELPER AS EVERY OTHER CALLER, so the field is read under
        // the lock. OnServiceConnected arrives on the binder threadpool and can land
        // before this line does.
        var binder = await client.LiveBinderAsync(timeout ?? TimeSpan.FromSeconds(10), ct)
            .ConfigureAwait(false);
        if (binder is null) { client.Dispose(); return null; }
        return client;
    }

    /// <summary>Ask the shared brain one turn. Blocks internally until it answers,
    /// off the calling thread.</summary>
    public Task<LinkTurnReply> AskAsync(
        string sessionId, string message, bool agentic = false, CancellationToken ct = default)
        => TransactAsync(
            LinkIpc.TransactAsk,
            data => WriteMap(data, LinkTurnCodec.Encode(new LinkTurnRequest(sessionId, message, agentic))),
            reply => LinkTurnCodec.DecodeReply(ReadMap(reply)),
            LinkTurnReply.Failure,
            ct);

    // ── questions as records (link protocol 2) ────────────────────────────────

    // -1 NOT ASKED YET, 0 AN OLDER SERVICE, 2+ RECORDS. Forgotten whenever the binding
    // dies, because the service that comes back may be a newer one.
    private volatile int _protocol = -1;

    /// <summary>The service's protocol revision; 0 for a service that predates questions-as-records.</summary>
    public async Task<int> ProtocolAsync(CancellationToken ct = default)
    {
        if (_protocol >= 0) return _protocol;
        var reply = await VerbAsync(new LinkVerbRequest(LinkVerb.Hello), ct).ConfigureAwait(false);
        if (reply.Ok) return _protocol = Math.Max(1, LinkAskRows.ReadHello(reply.Rows).Protocol);

        // ONLY "unknown verb" PROVES AN OLDER SERVICE. Anything else - a service
        // restarting - says nothing, and must not pin this client to the old road.
        if (reply.Error == "unknown verb") return _protocol = 0;
        return 0;
    }

    /// <summary>Submit a question; one ask row back. The same request id is the same ask.</summary>
    public Task<LinkRowsReply> SubmitAskAsync(
        string clientRequestId, string sessionId, string message, string? question = null,
        CircleAI.Assistant.Requests.AskLane lane = CircleAI.Assistant.Requests.AskLane.Foreground,
        bool spoken = false, bool agentic = false, bool work = false, CancellationToken ct = default)
    {
        var args = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [LinkAskRows.ArgRequestId] = clientRequestId,
            [LinkAskRows.ArgSession]   = sessionId ?? string.Empty,
            [LinkAskRows.ArgMessage]   = message,
            [LinkAskRows.ArgLane]      = lane.ToString(),
            [LinkAskRows.ArgSpoken]    = spoken ? "1" : "0",
            [LinkAskRows.ArgAgentic]   = agentic ? "1" : "0",
        };
        if (!string.IsNullOrWhiteSpace(question)) args[LinkAskRows.ArgQuestion] = question!;
        if (work) args[LinkAskRows.ArgWork] = "1";   // an older service reads no such key, and asks it as before
        return VerbAsync(new LinkVerbRequest(LinkVerb.AskSubmit, Args: args), ct);
    }

    /// <summary>One of this app's asks, with answer text from <paramref name="since"/>; may wait briefly for news.</summary>
    public Task<LinkRowsReply> AskStatusAsync(string askId, int since = 0, long afterSeq = -1, int waitMs = 0, CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.AskStatus, Query: askId, Args: new Dictionary<string, string>
        {
            [LinkAskRows.ArgSince]    = since.ToString(System.Globalization.CultureInfo.InvariantCulture),
            [LinkAskRows.ArgAfterSeq] = afterSeq.ToString(System.Globalization.CultureInfo.InvariantCulture),
            [LinkAskRows.ArgWaitMs]   = waitMs.ToString(System.Globalization.CultureInfo.InvariantCulture),
        }), ct);

    /// <summary>Withdraw one of this app's asks.</summary>
    public Task<LinkRowsReply> CancelAskAsync(string askId, CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.AskCancel, Query: askId), ct);

    /// <summary>This app's recent asks, newest first.</summary>
    public Task<LinkRowsReply> ListAsksAsync(int limit = 20, bool openOnly = false, CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.AskList, Limit: limit,
            Args: new Dictionary<string, string> { [LinkAskRows.ArgOpenOnly] = openOnly ? "1" : "0" }), ct);

    /// <summary>The service's readiness; one [unchanged] row when nothing changed since <paramref name="afterSeq"/>.</summary>
    public Task<LinkRowsReply> StatusAsync(long afterSeq = -1, CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.Status, Args: new Dictionary<string, string>
        {
            [LinkAskRows.ArgAfterSeq] = afterSeq.ToString(System.Globalization.CultureInfo.InvariantCulture),
        }), ct);

    /// <summary>The service's health facts.</summary>
    public Task<LinkRowsReply> HealthAsync(CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.Health), ct);

    /// <summary>How the service is healing itself, as <see cref="LinkHealingRows"/>, with up to <paramref name="limit"/> records.</summary>
    public Task<LinkRowsReply> HealingAsync(int limit = 20, CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.Healing, Limit: Math.Max(1, limit)), ct);

    /// <summary>
    /// Changes how the service heals itself - our own apps only. Arguments by
    /// <see cref="LinkHealingRows"/> name: autonomy, reports, handled, selfcheck, endpoint.
    /// </summary>
    public Task<LinkRowsReply> HealingSetAsync(IReadOnlyDictionary<string, string> args, CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.HealingSet, Args: args ?? throw new ArgumentNullException(nameof(args))), ct);

    /// <summary>First party only: start a quality run; returns the previous run's verdicts.</summary>
    public Task<LinkRowsReply> QualityRunAsync(CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.QualityRun), ct);

    /// <summary>
    /// First party only: tell the service the person has just passed the device lock in a
    /// foreground screen, so the brain's answers may leave the phone again this session.
    /// An ok reply with no rows; an older service answers "unknown verb" and the caller
    /// carries on (it ungated itself).
    /// </summary>
    public Task<LinkRowsReply> UnlockAsync(CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.Unlock), ct);

    /// <summary>Stop the setup run; downloaded bytes are kept.</summary>
    public Task<LinkRowsReply> SetupCancelAsync(CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.SetupCancel), ct);

    /// <summary>
    /// Ask a question that survives this app and the service restarting: submitted with
    /// a request id, followed until it is answered, its text reported as it grows.
    /// </summary>
    /// <param name="message">What to put to the model (it may carry this app's own context).</param>
    /// <param name="question">The question alone, when <paramref name="message"/> was composed.</param>
    /// <param name="sessionId">This app's conversation id.</param>
    /// <param name="spoken">The answer will be read aloud.</param>
    /// <param name="lane">Which queue, and so which mind: <see cref="CircleAI.Assistant.Requests.AskLane.Background"/>
    /// routes to the deep slot (SlottedAskFront), so a deliverable drafts beside the live floor conversation.</param>
    /// <param name="partial">Called with the whole answer so far, each time it grows.</param>
    /// <param name="clientRequestId">Pass the id of an ask this app already submitted to pick it up again.</param>
    /// <param name="agentic">Tools may be run for this one: a web search, the battery.</param>
    /// <param name="work">A piece of work for this app, not a question a person asked (AskSubmission.Work).</param>
    /// <param name="ct">Stops following; the ask is withdrawn.</param>
    /// <remarks>
    /// A RETRY IS THE SAME ASK. Re-submitting after the service died sends the same
    /// request id, which the service answers with the ask it already has - never a
    /// second generation of the same question. An older service gets the blocking ask.
    /// </remarks>
    public async Task<LinkTurnReply> AskDurablyAsync(
        string message, string? question, string sessionId, bool spoken = false,
        Action<string>? partial = null, string? clientRequestId = null,
        CircleAI.Assistant.Requests.AskLane lane = CircleAI.Assistant.Requests.AskLane.Foreground,
        bool agentic = false,
        bool work = false,
        CancellationToken ct = default)
    {
        // AN OLDER SERVICE TAKES ONE STRING, AND SEARCHES THE WEB FOR ALL OF IT. A tool turn gives it the question on its
        // own, so nothing this app put in front of it can leave the phone (2026-12-16); any other turn is what it was.
        var oneString = agentic && !string.IsNullOrWhiteSpace(question) ? question! : message;

        if (await ProtocolAsync(ct).ConfigureAwait(false) < 2)
            return await AskAsync(sessionId, oneString, agentic, ct).ConfigureAwait(false);

        var rid = clientRequestId ?? Guid.NewGuid().ToString("N");
        var give = DateTimeOffset.UtcNow.AddMinutes(6);
        LinkAskView? view = null;
        while (view is null)
        {
            var submitted = await SubmitAskAsync(rid, sessionId, message, question, lane: lane, spoken: spoken, agentic: agentic, work: work, ct: ct).ConfigureAwait(false);
            if (submitted.Ok && submitted.Rows.Count > 0) { view = LinkAskRows.ReadAsk(submitted.Rows[0]); break; }
            if (submitted.Error == "unknown verb")
            {
                _protocol = 0;
                return await AskAsync(sessionId, oneString, agentic, ct).ConfigureAwait(false);
            }
            // REFUSED AT THE DOOR (busy, too long) IS AN ANSWER, not a reason to retry.
            if (submitted.Error is { } refusal && !refusal.StartsWith("Circle AI", StringComparison.Ordinal))
                return LinkTurnReply.Failure(refusal, submitted.Reason);
            if (DateTimeOffset.UtcNow > give) return LinkTurnReply.Failure(submitted.Error ?? "Circle AI could not answer just now.");
            await Task.Delay(1000, ct).ConfigureAwait(false);
        }
        if (view is null) return LinkTurnReply.Failure("Circle AI could not take that question.");

        return await FollowAsync(view, partial, give, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Follows an accepted ask until it is answered, reporting its text as it grows. Shared by the
    /// typed question and the question about a picture, so the two cannot follow differently.
    /// </summary>
    private async Task<LinkTurnReply> FollowAsync(
        LinkAskView view, Action<string>? partial, DateTimeOffset give, CancellationToken ct)
    {
        var text = view.TextOffset == 0 ? view.Text : string.Empty;
        if (text.Length > 0) partial?.Invoke(text);
        var seq = view.Seq;
        var told = false;

        try
        {
            while (!view.IsFinal)
            {
                ct.ThrowIfCancellationRequested();
                var polled = await AskStatusAsync(view.Id, text.Length, seq, waitMs: 1200, ct).ConfigureAwait(false);
                if (!polled.Ok || polled.Rows.Count == 0 || LinkAskRows.ReadAsk(polled.Rows[0]) is not { } next)
                {
                    // HELD AT THE DEVICE LOCK IS NOT GONE AWAY (2026-12-15). A service that restarted
                    // under an answer starts with its lock closed, so every poll came back held - and
                    // this waited out its six minutes without a word to the person. Say so, once, and
                    // go on asking: the poll after they pass the lock reads where the answer got to.
                    var denial = EgressDenialCode.Parse(polled.Reason);
                    if (denial != EgressDenial.None && !told)
                    {
                        told = true;
                        Withheld?.Invoke(denial);
                    }

                    // THE SERVICE WENT AWAY. The ask did not: it is on disk with its id,
                    // and the next poll after the rebind reads where it got to.
                    if (DateTimeOffset.UtcNow > give)
                        return LinkTurnReply.Failure(denial == EgressDenial.None
                            ? "Circle AI is still working on that."
                            : polled.Error ?? PersonGate.NotUnlocked);
                    await Task.Delay(750, ct).ConfigureAwait(false);
                    continue;
                }

                view = next;
                seq = view.Seq;
                if (view.TextOffset <= text.Length && view.Text.Length > 0)
                {
                    text = text[..view.TextOffset] + view.Text;
                    partial?.Invoke(text);
                }
                else if (view.TextLength < text.Length)
                {
                    text = string.Empty;   // re-queued after a crash: the answer starts again
                }
            }
        }
        catch (System.OperationCanceledException)
        {
            try { await CancelAskAsync(view.Id, CancellationToken.None).ConfigureAwait(false); } catch { }
            throw;
        }

        if (view.State == CircleAI.Assistant.Requests.AskState.Succeeded)
        {
            // THE FINAL TEXT IS CLEANED BY THE SERVICE; read it whole once.
            var whole = await AskStatusAsync(view.Id, 0, -1, 0, CancellationToken.None).ConfigureAwait(false);
            var final = whole.Ok && whole.Rows.Count > 0 && LinkAskRows.ReadAsk(whole.Rows[0]) is { } w ? w.Text : text;
            return LinkTurnReply.Success(final);
        }
        return LinkTurnReply.Failure(view.Sentence ?? "Circle AI could not answer that.");
    }

    /// <summary>
    /// One transaction, surviving the service being killed underneath it.
    /// </summary>
    /// <remarks>
    /// ALL THREE TRANSACTS GO THROUGH HERE so the recovery cannot be applied to two
    /// of them and forgotten on the third - which is exactly the shape of defect
    /// this repo keeps finding.
    /// <para>
    /// ONE RETRY, NOT A LOOP. A second DeadObjectException after a fresh bind means
    /// the service is dying on this specific work rather than being evicted, and
    /// retrying that forever is how a phone ends up in a kill-restart cycle with a
    /// person watching a spinner. One retry covers the eviction, which is the case
    /// that actually happens.
    /// </para>
    /// <para>
    /// The write happens INSIDE the retry, not once outside it: a Parcel is consumed
    /// by a transact and cannot be sent twice.
    /// </para>
    /// </remarks>
    private async Task<T> TransactAsync<T>(
        int code,
        Action<Parcel> write,
        Func<Parcel, T> read,
        Func<string, T> failure,
        CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var binder = await LiveBinderAsync(RestartGrace, ct).ConfigureAwait(false);
            if (binder is null)
                return failure("Circle AI is still starting up. Ask again in a moment.");

            var outcome = await Task.Run(() =>
            {
                var data = Parcel.Obtain();
                var reply = Parcel.Obtain();
                try
                {
                    data!.WriteInterfaceToken(LinkIpc.Descriptor);
                    write(data);
                    binder.Transact(code, data, reply, (TransactionFlags)0);
                    reply!.ReadException();
                    return (Value: read(reply), Dead: false);
                }
                catch (global::Android.OS.DeadObjectException)
                {
                    // Not reported yet - the caller gets an answer from the retry.
                    return (Value: default(T)!, Dead: true);
                }
                catch (Exception ex) { return (Value: failure(Why(ex)), Dead: false); }
                finally { data?.Recycle(); reply?.Recycle(); }
            }, ct).ConfigureAwait(false);

            if (!outcome.Dead) return outcome.Value;

            Invalidate(binder);

            if (attempt > 0)
            {
                global::Android.Util.Log.Warn("CircleAI.Link",
                    "the service died twice on the same call; not retrying again");
                return failure("Circle AI could not answer just now. Ask again.");
            }

            global::Android.Util.Log.Info("CircleAI.Link",
                "the service was closed by the phone; waiting for it to come back and asking again");
        }
    }

    /// <summary>Recall the person's memory for a situation. Needs a <c>Memory</c> grant.
    /// Each row is <c>[text]</c>.</summary>
    public Task<LinkRowsReply> RecallAsync(
        string query, int limit = 5, CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.Recall, Query: query, Limit: limit), ct);

    /// <summary>Write a fact into the person's memory. Needs a <c>Memory</c> grant.
    /// Returns an ok reply with no rows.</summary>
    public Task<LinkRowsReply> RememberAsync(
        string text, string? subject = null, CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.Remember, Text: text, Subject: subject), ct);

    /// <summary>Forget everything the service holds about the person, for good. The person's own app only, past the device
    /// lock. Each row names something that could not be deleted; none when all of it is gone.</summary>
    public Task<LinkRowsReply> ForgetAsync(CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.Forget), ct);

    /// <summary>Search or list the skill library. Needs a <c>Skills</c> grant. Each row
    /// is <c>[id, name]</c>. A null or empty query lists the pack.</summary>
    public Task<LinkRowsReply> SkillsAsync(
        string? query = null, CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.Skills, Query: query), ct);

    /// <summary>List what Circle AI can do, from its honest manifest. The chat floor is
    /// enough. Each row is <c>[id, status, summary]</c>.</summary>
    public Task<LinkRowsReply> CapabilitiesAsync(CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.Capabilities), ct);

    /// <summary>The service's vector for a text, from its embedding model (OPEN-GAPS A7). The
    /// chat floor is enough. One row, <c>[width, base64]</c> - see <see cref="LinkEmbedRows"/>.</summary>
    public Task<LinkRowsReply> EmbedAsync(string text, CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.Embed, Text: text), ct);

    /// <summary>
    /// <paramref name="text"/> in <paramref name="toTag"/>'s language, by the translation engine on
    /// the service's brain. The chat floor is enough. One row - see <see cref="LinkTranslateRows"/>.
    /// </summary>
    /// <param name="text">What was said.</param>
    /// <param name="fromTag">BCP-47 of its language, or null when not known.</param>
    /// <param name="toTag">BCP-47 of the language it should come back in.</param>
    /// <param name="ct">Cancels it.</param>
    /// <remarks>
    /// BLOCKS FOR THE ANSWER, OFF THE CALLING THREAD, like the blocking ask: a translation is
    /// short, and the service bounds how long it holds its own thread for one. An older service
    /// answers "unknown verb", which tells the caller to translate some other way.
    /// </remarks>
    public Task<LinkRowsReply> TranslateAsync(string text, string? fromTag, string toTag, CancellationToken ct = default)
    {
        var args = new Dictionary<string, string>(StringComparer.Ordinal) { [LinkTranslateRows.ArgTo] = toTag };
        if (!string.IsNullOrWhiteSpace(fromTag)) args[LinkTranslateRows.ArgFrom] = fromTag!;
        return VerbAsync(new LinkVerbRequest(LinkVerb.Translate, Text: text, Args: args), ct);
    }

    /// <summary>Whether the service can hold a conversation yet, and what it waits on.</summary>
    /// <remarks>
    /// THE FIVE SETUP VERBS ARE HOW A SERVICE WITH NO SCREENS GETS CONFIGURED. Every
    /// one carries the chat scope, because the person driving them is in an app they
    /// have already approved and is asking for this by name.
    /// </remarks>
    public Task<LinkRowsReply> SetupReadinessAsync(CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.SetupReadiness), ct);

    /// <summary>What the service still needs fetching, each row [title, bytes].</summary>
    public Task<LinkRowsReply> SetupPlanAsync(CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.SetupPlan), ct);

    /// <summary>What the service already holds, each row [title, present, bytes, detail].</summary>
    public Task<LinkRowsReply> SetupCensusAsync(CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.SetupCensus), ct);

    /// <summary>Begin fetching the plan. Returns at once; follow it with <see cref="SetupProgressAsync"/>.</summary>
    public Task<LinkRowsReply> SetupStartAsync(CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.SetupStart), ct);

    /// <summary>Where the run has got to: one row of [index, count, title, fraction, seconds, phase].</summary>
    public Task<LinkRowsReply> SetupProgressAsync(CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.SetupProgress), ct);

    /// <summary>The wake phrases for a language: [text, chosen, builtIn, quality, advice].</summary>
    /// <remarks>
    /// THE JUDGEMENT TRAVELS, NOT THE MODEL. Deciding whether a typed phrase can
    /// survive a room needs the keyword spotter's own tokeniser, which is hundreds of
    /// megabytes and lives with the service. These five verbs let a client ask for the
    /// verdict instead of carrying the thing that produces it.
    /// </remarks>
    public Task<LinkRowsReply> WakePhrasesForAsync(string language, CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.WakePhrasesFor, Query: language), ct);

    /// <summary>Judge a phrase without adding it: [added, quality, advice].</summary>
    public Task<LinkRowsReply> WakePhraseCheckAsync(string language, string phrase, CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.WakePhraseCheck, Query: language, Text: phrase), ct);

    /// <summary>Add a phrase, unless it cannot work at all.</summary>
    public Task<LinkRowsReply> WakePhraseAddAsync(string language, string phrase, CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.WakePhraseAdd, Query: language, Text: phrase), ct);

    /// <summary>Listen for this phrase from now on.</summary>
    public Task<LinkRowsReply> WakePhraseChooseAsync(string language, string phrase, CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.WakePhraseChoose, Query: language, Text: phrase), ct);

    /// <summary>Remove a phrase the person added.</summary>
    public Task<LinkRowsReply> WakePhraseRemoveAsync(string language, string phrase, CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.WakePhraseRemove, Query: language, Text: phrase), ct);

    /// <summary>What the resident listener is doing: [state, status, hint].</summary>
    public Task<LinkRowsReply> ResidentStatusAsync(CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.ResidentStatus), ct);

    /// <summary>Start listening for the wake phrase.</summary>
    public Task<LinkRowsReply> ResidentStartAsync(CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.ResidentStart), ct);

    /// <summary>Stop listening.</summary>
    public Task<LinkRowsReply> ResidentStopAsync(CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.ResidentStop), ct);

    /// <summary>Start listening only if the owner had it on. See <see cref="LinkVerb.ResidentResume"/>.</summary>
    public Task<LinkRowsReply> ResidentResumeAsync(CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.ResidentResume), ct);

    /// <summary>What this device can actually do: [title, blurb, state, bytes].</summary>
    public Task<LinkRowsReply> AbilitiesAsync(CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.Abilities), ct);

    /// <summary>What CircleAI is allowed to do here: [title, why, granted, runtime].</summary>
    public Task<LinkRowsReply> PermissionsAsync(CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.Permissions), ct);

    /// <summary>
    /// The last thing the device decided for itself, with a sequence number.
    /// </summary>
    /// <remarks>
    /// POLL THIS AND SPEAK IT WHEN THE NUMBER GOES UP. The number is what makes
    /// polling safe: a client that remembers the last one it spoke cannot miss a
    /// decision taken between two asks, and cannot say the same thing twice.
    /// <para>
    /// No rows means the device has decided nothing worth saying, which is the
    /// normal state of a phone that is simply working.
    /// </para>
    /// </remarks>
    public Task<LinkRowsReply> VerdictAsync(CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.Verdict), ct);

    /// <summary>What Circle AI holds here: lines, then total and freeable as the last two rows.</summary>
    public Task<LinkRowsReply> FootprintAsync(CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.Footprint), ct);

    // ── Step 4: settings, an ability on or off, what it can do now, pictures ─────

    /// <summary>Every preference: rows read with <see cref="LinkSettingsRows.ReadSetting"/>. Needs a Settings grant.</summary>
    public Task<LinkRowsReply> SettingsAsync(CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.SettingsGet), ct);

    /// <summary>Set one preference; its new row back, or why the value means nothing. Needs a Settings grant.</summary>
    public Task<LinkRowsReply> SetSettingAsync(string key, string value, CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.SettingsSet, Query: key, Text: value), ct);

    /// <summary>Switch one ability on or off; its live row back. Needs a Settings grant.</summary>
    public Task<LinkRowsReply> SetAbilityAsync(string title, bool on, CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.AbilitySet, Query: title, Text: on ? "on" : "off"), ct);

    /// <summary>
    /// What it can do right now: one row per ability, then a summary row with an empty title whose
    /// detail is the sentence to say. Needs a Settings grant.
    /// </summary>
    public Task<LinkRowsReply> CanDoNowAsync(CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.CanDoNow), ct);

    // ── what an app could not reach (link protocol 4, 2026-12-12) ────────────

    /// <summary>Free the service's regenerable scratch: one row, the sentence saying what came back. Needs a Settings grant.</summary>
    public Task<LinkRowsReply> ReclaimAsync(CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.Reclaim), ct);

    /// <summary>Every voice the service could speak in: <see cref="LinkVoiceRows.Voice"/> rows.</summary>
    public Task<LinkRowsReply> VoicesAsync(CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.Voices), ct);

    /// <summary>
    /// Get the voice for <paramref name="language"/> ready, or say where that has got to: one
    /// <see cref="LinkVoiceRows.Fetch"/> row. Ask again to follow it. Needs a Setup grant.
    /// </summary>
    public Task<LinkRowsReply> VoiceFetchAsync(string language, CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.VoiceFetch, Query: language), ct);

    /// <summary>A recording job's rows (<see cref="LinkRecordingRows"/>).</summary>
    public Task<LinkRowsReply> RecordingStatusAsync(string jobId, CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.RecordingStatus, Query: jobId), ct);

    /// <summary>Stop writing down a recording.</summary>
    public Task<LinkRowsReply> RecordingCancelAsync(string jobId, CancellationToken ct = default)
        => VerbAsync(new LinkVerbRequest(LinkVerb.RecordingCancel, Query: jobId), ct);

    /// <summary>
    /// Write down a recording this app holds: sent by file descriptor, written down by the service
    /// as a job, and followed until it is done - reporting how far it has got.
    /// </summary>
    /// <param name="path">The recording, in this app's own storage.</param>
    /// <param name="language">BCP-47 of what is said, or null to let the service decide.</param>
    /// <param name="progress">Fraction done, 0 to 1.</param>
    /// <param name="ct">Stops following; the job is stopped too.</param>
    /// <remarks>
    /// NEVER THROWS FOR A REFUSAL: the reason comes back in the result, as every other answer on
    /// this client does. Only the caller's own cancellation throws.
    /// </remarks>
    public async Task<LinkRecordingResult> TranscribeRecordingAsync(
        string path, string? language, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        if (await ProtocolAsync(ct).ConfigureAwait(false) < 4)
            return LinkRecordingResult.Failure("This Circle AI cannot write down recordings yet - update it to send one.");

        var file = new System.IO.FileInfo(path);
        if (!file.Exists) return LinkRecordingResult.Failure("That recording could not be found.");
        if (!LinkRecording.Fits(file.Length, out var refusal)) return LinkRecordingResult.Failure(refusal!);

        var request = new LinkRecordingRequest(language ?? string.Empty, Guid.NewGuid().ToString("N"), file.Extension, file.Length);
        string? writeRefusal = null;
        var started = await TransactAsync(
            LinkIpc.TransactRecording,
            data =>
            {
                if (!LinkRecordingCodec.TryWriteRequest(new ParcelWriter(data), request, out var why))
                {
                    writeRefusal = why;
                    return;
                }

                // THE PARCEL KEEPS ITS OWN DUPLICATE of the descriptor, so this one can close now; the
                // service reads the recording through its copy after this transaction has returned.
                using var descriptor = ParcelFileDescriptor.Open(new Java.IO.File(path), ParcelFileMode.ReadOnly)
                                       ?? throw new System.IO.IOException("the recording could not be opened");
                data.WriteFileDescriptor(descriptor.FileDescriptor!);
            },
            reply => LinkVerbCodec.DecodeReply(ReadMap(reply)),
            LinkRowsReply.Failure,
            ct).ConfigureAwait(false);

        if (writeRefusal is not null) return LinkRecordingResult.Failure(writeRefusal);
        if (!started.Ok || LinkRecordingRows.ReadJob(started.Rows) is not { } job)
            return LinkRecordingResult.Failure(started.Error ?? "Circle AI could not take that recording.");

        var missed = 0;
        try
        {
            while (true)
            {
                var polled = await RecordingStatusAsync(job.Id, ct).ConfigureAwait(false);
                if (polled.Ok && LinkRecordingRows.ReadJob(polled.Rows) is { } now)
                {
                    missed = 0;
                    progress?.Report(now.Fraction);
                    switch (now.State)
                    {
                        case LinkRecordingState.Succeeded:
                            return LinkRecordingResult.Written(LinkRecordingRows.ReadTranscript(polled.Rows)
                                                               ?? CircleAI.Assistant.Transcript.Nothing);
                        case LinkRecordingState.Failed:
                        case LinkRecordingState.Cancelled:
                            return LinkRecordingResult.Failure(now.Detail);
                    }
                }
                else if (polled.Error == "no such recording")
                {
                    // THE SERVICE WAS RESTARTED UNDER IT. A job lives in the service's memory, so the
                    // recording went with the process; saying so beats following nothing for ever.
                    return LinkRecordingResult.Failure("Circle AI stopped while it was writing that down. Try it again.");
                }
                else if (++missed > 60)
                {
                    return LinkRecordingResult.Failure("Circle AI stopped answering while it was writing that down. Try it again.");
                }

                await Task.Delay(1000, ct).ConfigureAwait(false);
            }
        }
        catch (System.OperationCanceledException)
        {
            try { await RecordingCancelAsync(job.Id, CancellationToken.None).ConfigureAwait(false); } catch { }
            throw;
        }
    }

    /// <summary>
    /// Ask about a picture, followed until it is answered (Step 4). The picture is shrunk to what a
    /// vision model can use (ImageBudget) before it leaves this app, and goes by file descriptor when
    /// it is still bigger than a transaction can carry.
    /// </summary>
    /// <param name="question">What to ask about it.</param>
    /// <param name="image">The encoded picture.</param>
    /// <param name="sessionId">This app's conversation id.</param>
    /// <param name="partial">Called with the whole answer so far, each time it grows.</param>
    /// <param name="ct">Stops following; the ask is withdrawn.</param>
    public async Task<LinkTurnReply> AskAboutPictureAsync(
        string question, byte[] image, string sessionId, Action<string>? partial = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (await ProtocolAsync(ct).ConfigureAwait(false) < 3)
            return LinkTurnReply.Failure("This CircleAI cannot take pictures yet - update it to ask about one.");

        var small = CircleAI.Device.AndroidImageShrink.Shrink(image, CircleAI.Inference.ImageBudget.VisionMaxEdge);
        if (!LinkImage.Fits(small.Length, out var refusal)) return LinkTurnReply.Failure(refusal!);

        var request = new LinkImageRequest(question ?? string.Empty, sessionId ?? string.Empty, Guid.NewGuid().ToString("N"), small);
        string? writeRefusal = null;
        string? spilled = null;
        try
        {
            var reply = await TransactAsync(
                LinkIpc.TransactImage,
                data =>
                {
                    var handles = new ParcelHandleWriter(data, _context);
                    if (!LinkImageCodec.TryWriteRequest(new ParcelWriter(data), handles, request, out var why))
                        writeRefusal = why;
                    spilled = handles.Spilled;
                },
                reply => LinkVerbCodec.DecodeReply(ReadMap(reply)),
                LinkRowsReply.Failure,
                ct).ConfigureAwait(false);

            if (writeRefusal is not null) return LinkTurnReply.Failure(writeRefusal);
            if (!reply.Ok || reply.Rows.Count == 0 || LinkAskRows.ReadAsk(reply.Rows[0]) is not { } view)
                return LinkTurnReply.Failure(reply.Error ?? "Circle AI could not take that picture.", reply.Reason);

            return await FollowAsync(view, partial, DateTimeOffset.UtcNow.AddMinutes(6), ct).ConfigureAwait(false);
        }
        finally
        {
            // THE FILE WAS ONLY EVER A WAY ACROSS: the service has read it by the time the reply came.
            if (spilled is not null) try { System.IO.File.Delete(spilled); } catch { }
        }
    }

    /// <summary>Puts a picture's bytes in a file of this app's and its descriptor in the parcel.</summary>
    private sealed class ParcelHandleWriter(Parcel parcel, Context context) : LinkImageCodec.IHandleWriter
    {
        /// <summary>The file written, for the caller to delete once the transaction is done.</summary>
        public string? Spilled { get; private set; }

        public void WriteHandle(byte[] bytes)
        {
            var dir = System.IO.Path.Combine(context.CacheDir?.AbsolutePath ?? System.IO.Path.GetTempPath(), "link-pictures");
            System.IO.Directory.CreateDirectory(dir);
            var path = System.IO.Path.Combine(dir, Guid.NewGuid().ToString("N") + ".img");
            System.IO.File.WriteAllBytes(path, bytes);
            Spilled = path;
            using var descriptor = ParcelFileDescriptor.Open(new Java.IO.File(path), ParcelFileMode.ReadOnly)
                                   ?? throw new System.IO.IOException("the picture's file could not be opened");
            parcel.WriteFileDescriptor(descriptor.FileDescriptor!);
        }
    }

    /// <summary>What to tell a person when the transaction itself failed.</summary>
    /// <remarks>
    /// ex.Message IS NOT A SENTENCE WHEN THE OTHER APP HAS DIED. All three transacts
    /// handed it straight to the caller, and the caller renders it in a chat bubble -
    /// so when Android killed the service under memory pressure on a P30 on
    /// 2026-10-02, what a person saw was:
    ///
    ///     Exception_WasThrown, Android.Util.AndroidException
    ///
    /// which is a resource key and a type name. The binder's own failures are the
    /// ones most likely to be seen, because they happen exactly when the phone is
    /// struggling and somebody is most likely to be asking why.
    /// <para>
    /// THE REAL ONE IS STILL LOGGED. The sentence is for the person; the exception is
    /// for whoever reads logcat afterwards, and losing it would trade one unreadable
    /// failure for an invisible one.
    /// </para>
    /// </remarks>
    private static string Why(Exception ex)
    {
        global::Android.Util.Log.Warn("CircleAI.Link", "transact failed: " + ex);

        return ex switch
        {
            // THIS SHOULD NO LONGER REACH A PERSON. TransactAsync catches
            // DeadObjectException before here, drops the dead binder, waits for
            // Bind.AutoCreate to bring the service back and asks again - so a
            // kill is absorbed rather than reported.
            //
            // The sentence that used to live here was
            // "Circle AI stopped — this phone closed it. Ask again and it will
            // start up." It was WRONG TWICE: the client never rebound, so asking
            // again did the same thing forever; and it put the restart on the
            // person, who then got a "Turn it on" button under it. Nobody asks
            // someone to turn their brain on before speaking to them.
            global::Android.OS.DeadObjectException =>
                "Circle AI is still starting up. Ask again in a moment.",

            // Over the binder's ~1 MB budget, which is shared across the process.
            global::Android.OS.TransactionTooLargeException =>
                "That was too big to send to Circle AI. Try a shorter one.",

            _ => "Circle AI could not answer just now. Ask again.",
        };
    }

    /// <summary>Transacts one structured verb. Mirrors <see cref="AskAsync"/>: blocks
    /// internally, off the calling thread.</summary>
    private Task<LinkRowsReply> VerbAsync(LinkVerbRequest req, CancellationToken ct)
        => TransactAsync(
            LinkIpc.TransactVerb,
            data => WriteMap(data, LinkVerbCodec.Encode(req)),
            reply => LinkVerbCodec.DecodeReply(ReadMap(reply)),
            LinkRowsReply.Failure,
            ct);

    /// <inheritdoc/>
    /// <summary>Transcribe audio this app recorded, using the service's recogniser.</summary>
    /// <param name="pcm16">Audio in <see cref="LinkAudioFormat"/> — 16 kHz mono 16-bit LE.</param>
    /// <param name="language">BCP-47 tag, or null to let the service choose.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// THE MICROPHONE STAYS HERE. This app records — it holds the permission and knows
    /// when the screen is up — and sends the samples to the one process that owns a
    /// recogniser. The size is checked BEFORE the transact, because exceeding the
    /// binder budget raises TransactionTooLargeException, which names neither the size
    /// nor the caller and can land on an unrelated call that was in flight.
    /// </remarks>
    public Task<LinkAudioReply> TranscribeAsync(byte[] pcm16, string? language = null,
                                                CancellationToken ct = default)
        => AudioAsync(new LinkAudioRequest(LinkAudioVerb.Transcribe, pcm16 ?? Array.Empty<byte>(),
                                           Language: language), ct);

    /// <summary>Say these words with the device voice, and get the audio back to play.</summary>
    /// <remarks>
    /// Playback stays here too, for the same reason recording does: an audio track is
    /// cheap and belongs to the app the person is looking at. Only the VOICE — the
    /// model — lives in the service.
    /// </remarks>
    public Task<LinkAudioReply> SpeakAsync(string text, string? language = null,
                                           CancellationToken ct = default)
        => AudioAsync(new LinkAudioRequest(LinkAudioVerb.Speak, Array.Empty<byte>(),
                                           text ?? string.Empty, language), ct);

    /// <summary>
    /// What this app recorded, in another language: the service's ears transcribe it, its brain
    /// translates it, its voice says it. <see cref="LinkAudioReply.Heard"/> is what was heard,
    /// <see cref="LinkAudioReply.Text"/> the translation, <see cref="LinkAudioReply.Audio"/> that
    /// spoken - empty when nothing was heard, or when no voice could say it.
    /// </summary>
    /// <param name="pcm16">Audio in <see cref="LinkAudioFormat"/>.</param>
    /// <param name="fromTag">BCP-47 of what is said, or null to let the service choose.</param>
    /// <param name="toTag">BCP-47 of the language it should come back in.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<LinkAudioReply> TranslateSpeechAsync(byte[] pcm16, string? fromTag, string toTag,
                                                     CancellationToken ct = default)
        => AudioAsync(new LinkAudioRequest(LinkAudioVerb.Translate, pcm16 ?? Array.Empty<byte>(),
                                           Language: fromTag, Target: toTag), ct);

    /// <summary>
    /// The service's live ears: opens a hearing (no <paramref name="hearing"/>), adds audio to it, or finishes it
    /// (<paramref name="end"/>), and returns the words so far with the hearing's name in
    /// <see cref="LinkAudioReply.Hearing"/>. Refused when the service has no live ears for the language.
    /// </summary>
    /// <param name="hearing">The open hearing's name, or null to open one.</param>
    /// <param name="pcm16">Audio since the last call, in <see cref="LinkAudioFormat"/>; may be empty.</param>
    /// <param name="language">BCP-47 of what is said, or null to let the service choose.</param>
    /// <param name="end">The last of the audio: finish the hearing and close it.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<LinkAudioReply> HearAsync(string? hearing, byte[] pcm16, string? language, bool end = false,
                                          CancellationToken ct = default)
        => AudioAsync(new LinkAudioRequest(LinkAudioVerb.Hear, pcm16 ?? Array.Empty<byte>(), Language: language,
                                           Hearing: hearing ?? string.Empty, End: end), ct);

    private async Task<LinkAudioReply> AudioAsync(LinkAudioRequest req, CancellationToken ct)
    {
        // CHECKED HERE, BEFORE A BINDER IS EVEN TOUCHED. The codec checks again when
        // writing, and the service checks a third time on read — a caller that skips
        // it gets a crash rather than an answer, and a service that trusts callers on
        // sizes is one any app can bring down.
        if (!LinkAudio.Fits(req.Audio.Length, out var refusal))
            return LinkAudioReply.Failure(refusal!);

        // A WRITE THAT REFUSES MUST NOT LOOK LIKE A TRANSACT THAT FAILED. The codec
        // can decline before anything is sent; that is this caller's mistake and is
        // not retryable, so it is carried out as a value rather than an exception.
        string? writeRefusal = null;

        var result = await TransactAsync(
            LinkIpc.TransactAudio,
            data =>
            {
                if (!LinkAudioCodec.TryWriteRequest(new ParcelWriter(data), req, out var why))
                    writeRefusal = why;
            },
            reply => LinkAudioCodec.ReadReply(new ParcelReader(reply)),
            LinkAudioReply.Failure,
            ct).ConfigureAwait(false);

        return writeRefusal is not null ? LinkAudioReply.Failure(writeRefusal) : result;
    }

    /// <summary>Adapts a <see cref="Parcel"/> to the codec's writer.</summary>
    /// <remarks>
    /// MUST MIRROR THE SERVICE'S PAIR EXACTLY. The codec owns field ORDER; these two
    /// own only the primitive calls. A Parcel is unframed, so a difference here does
    /// not fail — it reads structurally valid rubbish.
    /// </remarks>
    private sealed class ParcelWriter(Parcel parcel) : LinkAudioCodec.IWriter
    {
        public void WriteInt(int value) => parcel.WriteInt(value);
        public void WriteString(string? value) => parcel.WriteString(value);
        public void WriteBytes(byte[] value) => parcel.WriteByteArray(value);
    }

    /// <summary>Adapts a <see cref="Parcel"/> to the codec's reader.</summary>
    private sealed class ParcelReader(Parcel parcel) : LinkAudioCodec.IReader
    {
        public int ReadInt() => parcel.ReadInt();
        public string? ReadString() => parcel.ReadString();
        public byte[] ReadBytes() => parcel.CreateByteArray() ?? Array.Empty<byte>();
    }

    /// <remarks>
    /// CALLED AGAIN ON EVERY RESTART, which is the whole point. Bind.AutoCreate
    /// keeps the binding alive across the service process dying, so Android brings
    /// it back and calls this a second, third, nth time. The old body was
    /// <c>_bound.TrySetResult(service)</c> - a no-op once the first binder had
    /// landed - so every one of those restarts was discarded.
    /// </remarks>
    public void OnServiceConnected(ComponentName? name, IBinder? service)
    {
        lock (_gate)
        {
            _live = service;

            // A completed waiter cannot carry the new binder, so it is replaced
            // before being completed. Anyone already awaiting the old one is
            // released by the TrySetResult below it.
            if (_bound.Task.IsCompleted)
                _bound = new TaskCompletionSource<IBinder?>(TaskCreationOptions.RunContinuationsAsynchronously);

            _bound.TrySetResult(service);
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// A FRESH, UNCOMPLETED WAITER - not a null result. Completing with null would
    /// make every later call fail fast with "not connected" during the second or
    /// two before Android restarts the service, which is the same unhelpful answer
    /// in different words. An uncompleted waiter makes the next caller WAIT for the
    /// restart, up to <see cref="RestartGrace"/>, and then answer normally.
    /// </remarks>
    public void OnServiceDisconnected(ComponentName? name)
    {
        _protocol = -1;   // the service that comes back may speak a different revision
        lock (_gate)
        {
            _live = null;

            // ONLY A COMPLETED WAITER IS REPLACED, as in Invalidate and OnBindingDied.
            // This replaced it unconditionally, so a caller already waiting on the
            // fresh one Invalidate had just made - the transact that found the
            // corpse - was orphaned: the reconnect completed the NEW waiter, and the
            // caller sat out RestartGrace and failed with the service back up.
            if (_bound.Task.IsCompleted)
                _bound = new TaskCompletionSource<IBinder?>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        global::Android.Util.Log.Info("CircleAI.Link", "service disconnected; waiting for Android to restart it");
    }

    /// <inheritdoc/>
    /// <remarks>
    /// THE SERVICE WAS UPDATED, AND THIS BINDING WILL NEVER COME BACK BY ITSELF.
    /// OnServiceDisconnected covers a process death: Bind.AutoCreate restarts the
    /// service and OnServiceConnected hands over a fresh binder. A package update is
    /// different. Android calls this instead, and the connection is dead for good:
    /// "the application will need to unbind and rebind the connection to activate
    /// it again."
    /// <para>
    /// Measured on the P30 on 2026-10-16. Visual Studio's Install target replaced
    /// the service while the app stayed open, and no service process came back,
    /// because nothing asked for one. Without this, every service update strands
    /// an open app until somebody kills it, and every ask in the meantime waits out
    /// RestartGrace and fails.
    /// </para>
    /// <para>
    /// So it unbinds and binds again. The waiter is replaced exactly as on a
    /// disconnect, so a caller already in flight waits for the new binder instead
    /// of failing.
    /// </para>
    /// <para>
    /// AFTER A PAUSE, AND AGAIN ON DEMAND. A bind made while the installer still
    /// holds the package can fail, or be reported dead in turn, so the rebind waits
    /// <see cref="RebindPause"/> first - and one that fails outright is retried by
    /// the next call that needs the service (<see cref="LiveBinderAsync"/>), not
    /// left as a client that can never reach it again.
    /// </para>
    /// </remarks>
    public void OnBindingDied(ComponentName? name)
    {
        _protocol = -1;
        lock (_gate)
        {
            _live = null;
            if (_bound.Task.IsCompleted)
                _bound = new TaskCompletionSource<IBinder?>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        if (_isBound)
        {
            _isBound = false;
            try { _context.UnbindService(this); } catch { /* already gone */ }
        }

        // SAID, because the first version of this was silent: after a service
        // install on the P30 on 2026-10-16 nothing came back, and nothing in the
        // log could tell "never called" from "called and the bind failed".
        global::Android.Util.Log.Info("CircleAI.Link",
            $"binding died (the service was updated or removed); binding again in {RebindPause.TotalSeconds:0} s");

        _ = Task.Delay(RebindPause).ContinueWith(_ => Rebind(), TaskScheduler.Default);
    }

    /// <summary>How long a dead binding waits before binding again.</summary>
    private static readonly TimeSpan RebindPause = TimeSpan.FromSeconds(2);

    /// <summary>Bind the service again unless a binding is already held.</summary>
    /// <remarks>Never throws. Safe from any thread: bindService is.</remarks>
    private void Rebind()
    {
        lock (_rebindGate)
        {
            // A disposed client binding again would leak the binding for good.
            if (_isBound || _disposed) return;

            var intent = new Intent(LinkIpc.BindAction);
            intent.SetPackage(LinkIpc.HostPackage);
            try { _isBound = _context.BindService(intent, this, Bind.AutoCreate); }
            catch (Exception ex)
            {
                _isBound = false;   // the next call that needs the service tries again
                global::Android.Util.Log.Warn("CircleAI.Link", "rebind threw: " + ex.Message);
            }

            global::Android.Util.Log.Info("CircleAI.Link",
                _isBound ? "rebound to the service"
                         : "rebind refused; the next call that needs the service will try again");
        }
    }

    /// <summary>Serialises <see cref="Rebind"/> so two paths cannot both bind.</summary>
    private readonly object _rebindGate = new();

    /// <summary>Set once disposed, so a pending rebind does not bind a dead client.</summary>
    private volatile bool _disposed;

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (_rebindGate)
            {
                _disposed = true;
                if (_isBound)
                {
                    _isBound = false;
                    try { _context.UnbindService(this); } catch { /* already gone */ }
                }
            }
        }
        base.Dispose(disposing);
    }

    // ── parcel <-> string map (mirror of the service's writer/reader) ────────

    private static void WriteMap(Parcel parcel, IReadOnlyDictionary<string, string> map)
    {
        parcel.WriteInt(map.Count);
        foreach (var pair in map)
        {
            parcel.WriteString(pair.Key);
            parcel.WriteString(pair.Value);
        }
    }

    private static IReadOnlyDictionary<string, string> ReadMap(Parcel parcel)
    {
        var count = parcel.ReadInt();
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < count; i++)
        {
            var key = parcel.ReadString();
            var value = parcel.ReadString();
            if (key is not null) map[key] = value ?? string.Empty;
        }
        return map;
    }

    private static async Task<T?> WaitOrNull<T>(Task<T?> task, TimeSpan timeout, CancellationToken ct)
        where T : class
    {
        var finished = await Task.WhenAny(task, Task.Delay(timeout, ct)).ConfigureAwait(false);
        return finished == task ? await task.ConfigureAwait(false) : null;
    }
}
