// RequestCoordinator.cs
//
// EVERY QUESTION COMES IN HERE, IS WRITTEN DOWN, WAITS ITS TURN, AND GETS AN ANSWER OR
// A REASON. See IAskFront for why there is one door.
//
// WHAT IT REPLACES. The link ran each ask on the binder thread that carried it, waited
// 45 s for a cold brain, generated with no deadline and handed the answer back in the
// reply parcel; the wake turn asked the same in-process node on its own; a second ask
// queued behind the first by blocking a second binder thread on the generator's lock.
// Nothing was saved, nothing had an identity, and a retry asked again.
//
// HOW IT WORKS. Submit stores the ask (durably) and returns. ONE loop answers one ask at
// a time - there is one resident generator and its native handle is not re-entrant -
// choosing Assistant before Foreground before Background and taking turns between apps
// within a lane. Each ask tries the shortcuts (a greeting, the clock), then waits for the
// brain IN THE QUEUE - "still loading" is a state, never a failure - then streams its
// answer into the record. A crash, an Android stop or a memory kill puts a side-effect-
// free ask back in line; anything else that cannot be answered says why.
//
// HOW HARD THE BRAIN THINKS IS DECIDED HERE, PER QUESTION (EffortRouter), because this is
// the one door every question comes through - and it is where the person's answer to that
// choice is seen: a question withdrawn while it is answered, or asked again once it was.
// A PLAIN ask (a translation) is a service on text, not a turn: no shortcut, no history,
// no answer guard, and the message reaches the model as written.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CircleAI.Assistant.Conversations;
using CircleAI.Assistant.Lifecycle;
using CircleAI.Inference;

namespace CircleAI.Assistant.Requests;

/// <summary>The request coordinator: durable queue, one worker, isolated callers.</summary>
public sealed class RequestCoordinator : IAskFront, IAsyncDisposable
{
    private sealed class Entry
    {
        public required string Id { get; init; }
        public required string Caller { get; init; }
        public required AskLane Lane { get; init; }
        public required DateTimeOffset CreatedAt { get; init; }
        public DateTimeOffset ResumeAt { get; set; }
        public int LoadFailures { get; set; }

        // ANDROID KILLED THE BRAIN FOR MEMORY WHILE IT ANSWERED THIS: the next try is a smaller job (RunOneAsync).
        public bool Leaner { get; set; }
    }

    private readonly IAskStore _store;
    private readonly IBrainWorker _worker;
    private readonly ServiceLimits _limits;
    private readonly IReadinessTracker? _readiness;
    private readonly IConversationStore? _conversations;
    private readonly IReadOnlyList<IAskShortcut> _shortcuts;
    private readonly Func<string, bool> _isFirstParty;
    private readonly TimeProvider _clock;
    private readonly Action<string> _log;
    private readonly EffortRouter? _effort;

    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _open = new(StringComparer.Ordinal);
    private readonly Dictionary<AskLane, string> _lastCaller = new();
    private readonly SemaphoreSlim _signal = new(0, int.MaxValue);
    private readonly CancellationTokenSource _stop = new();

    // THE ANSWER EACH CALLER LAST HAD FROM THE BRAIN, with the effort it was given - what a
    // question asked again is compared with. Only the latest, and only for a few minutes.
    private readonly Dictionary<string, (string Asked, DateTimeOffset At, EffortChoice Choice)> _lastAnswered = new(StringComparer.Ordinal);

    private string? _runningId;

    // HOW FAR THE ASK BEING ANSWERED HAS GOT (2026-12-12), handed out with its record while it runs and never stored.
    private TurnProgress? _runningProgress;

    // What somebody has said so far, for the brain to read when it is free; the latest wins.
    private AskSubmission? _readNext;
    private Task? _reading;
    private CancellationTokenSource? _readingCts;   // stops the head start so a real answer can take the brain back (RunOneAsync)
    private CancellationTokenSource? _runningCts;

    // WHAT A BACKGROUND ASK IS DOING WITH THE BRAIN, for a person's ask to stop (Submit), and whether one did.
    private CancellationTokenSource? _backgroundCts;
    private bool _gaveWay;
    private bool _runningCancelledByCaller;
    private EffortChoice? _runningChoice;
    private Task? _loop;
    private DateTimeOffset _nextPurge;
    private bool _started;

    /// <summary>A coordinator over a store and a brain worker. Call <see cref="Start"/> once.</summary>
    /// <param name="store">Where accepted asks are kept.</param>
    /// <param name="worker">The brain.</param>
    /// <param name="limits">The service's limits.</param>
    /// <param name="readiness">Where readiness and settings are reported.</param>
    /// <param name="conversations">A conversation store; null builds history from the asks.</param>
    /// <param name="shortcuts">Answers that need no model.</param>
    /// <param name="isFirstParty">Whether a caller is one of our own apps.</param>
    /// <param name="clock">The time.</param>
    /// <param name="log">Where a text-free line goes.</param>
    /// <param name="effort">
    /// Chooses each question's reasoning effort and learns from cancels and re-asks; null leaves
    /// every question to the brain's own default, as before.
    /// </param>
    public RequestCoordinator(
        IAskStore store,
        IBrainWorker worker,
        ServiceLimits limits,
        IReadinessTracker? readiness = null,
        IConversationStore? conversations = null,
        IEnumerable<IAskShortcut>? shortcuts = null,
        Func<string, bool>? isFirstParty = null,
        TimeProvider? clock = null,
        Action<string>? log = null,
        EffortRouter? effort = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _worker = worker ?? throw new ArgumentNullException(nameof(worker));
        _limits = limits ?? throw new ArgumentNullException(nameof(limits));
        _readiness = readiness;
        _conversations = conversations;
        _shortcuts = (shortcuts ?? Array.Empty<IAskShortcut>()).ToArray();
        _isFirstParty = isFirstParty ?? (_ => false);
        _clock = clock ?? TimeProvider.System;
        _log = log ?? (_ => { });
        _effort = effort;
        _worker.StatusChanged += OnWorkerStatus;
    }

    /// <summary>
    /// Where a service's coordinator says what it does: the process's log hub (<see cref="CircleAI.Core.Logging.CircleLog"/>)
    /// under <paramref name="area"/>, so logcat and the process's own log file both have it.
    /// </summary>
    /// <remarks>
    /// AN ASK'S OUTCOME OUTLIVES LOGCAT (2026-12-13). The coordinator's lines went to logcat alone, and a phone's logcat drops
    /// the busiest app's lines first: on StarDust an answer ended on its finished sentence at 15:07, and by 15:13 logcat held
    /// nothing of the ask - not its id, not how it ended - while the engine's lines, written to the process's file as well,
    /// were all there. Every line the coordinator writes is text-free: an id, a lane, a time, a reason, never what was asked
    /// or answered.
    /// </remarks>
    public static Action<string> LogTo(string area) => line => CircleAI.Core.Logging.CircleLog.Info(area, line);

    /// <summary>How long after an answer the same question asked again counts as "that was not enough".</summary>
    /// <remarks>
    /// A FEW MINUTES: long enough to read or hear an answer and try again, short enough that the
    /// same question tomorrow is a new question and teaches nothing.
    /// </remarks>
    public static readonly TimeSpan AskedAgainWithin = TimeSpan.FromMinutes(3);

    /// <summary>
    /// Whether a caller's cancels and re-asks teach the effort router: everybody but the
    /// instruments - the quality run, the soak, adb - whose repetitions are scripted.
    /// </summary>
    private static bool Teaches(string callerKey) =>
        !callerKey.StartsWith("internal:", StringComparison.Ordinal)
        || string.Equals(callerKey, "internal:assistant", StringComparison.Ordinal);

    /// <inheritdoc />
    public event EventHandler<AskRecord>? Changed;

    /// <summary>Raised when nothing is waiting and nothing is running.</summary>
    public event EventHandler? Idle;

    /// <summary>Asks waiting their turn (not counting the one being answered).</summary>
    public int QueueDepth { get { lock (_gate) return _open.Count - (_runningId is null ? 0 : 1); } }

    /// <summary>The ask being answered now, if any.</summary>
    public string? CurrentAskId { get { lock (_gate) return _runningId; } }

    /// <summary>Nothing waiting and nothing running.</summary>
    public bool IsIdle { get { lock (_gate) return _open.Count == 0 && _runningId is null; } }

    // ── the door ─────────────────────────────────────────────────────────────

    /// <inheritdoc />
    public AskAdmission Submit(AskSubmission submission)
    {
        ArgumentNullException.ThrowIfNull(submission);
        if (string.IsNullOrWhiteSpace(submission.Message))
            return AskAdmission.Refused(FailureKind.Rejected, AskSentences.CouldNotAnswer);
        if (submission.Message.Length > _limits.MaxMessageChars)
            return AskAdmission.Refused(FailureKind.Rejected, AskSentences.TooLong);

        AskRecord stored;
        CancellationTokenSource? inTheWay = null;
        lock (_gate)
        {
            // THE SAME REQUEST ID IS THE SAME ASK. A client that lost the reply to its
            // submit - the service died, the binder broke - sends it again, and must get
            // the ask it already has rather than a second generation of the same answer.
            if (!string.IsNullOrWhiteSpace(submission.ClientRequestId)
                && _store.FindByClientRequest(submission.CallerKey, submission.ClientRequestId!) is { } existing)
                return AskAdmission.Of(existing, duplicate: true, PositionLocked(existing.Id));

            var internalCaller = submission.CallerKey.StartsWith("internal:", StringComparison.Ordinal);
            if (!internalCaller)
            {
                var cap = _isFirstParty(submission.CallerKey) ? _limits.PerFirstPartyQueued : _limits.PerCallerQueued;
                if (_open.Values.Count(e => e.Caller == submission.CallerKey) >= cap)
                    return AskAdmission.Refused(FailureKind.Rejected, AskSentences.Busy);
            }

            // A FULL QUEUE NEVER STOPS SOMEBODY WHO SPOKE. The last few places are kept
            // for the Assistant lane, so a burst from apps cannot crowd out a voice.
            var waiting = _open.Count - (_runningId is null ? 0 : 1);
            var room = _limits.QueueCapacity - (submission.Lane == AskLane.Assistant ? 0 : _limits.AssistantReserved);
            if (waiting >= room)
                return AskAdmission.Refused(FailureKind.Rejected, AskSentences.Busy);

            var record = AskRecord.Accept(Guid.NewGuid().ToString("N"), submission, _clock.GetUtcNow());
            stored = _store.Insert(record);   // durable before anybody hears "accepted"
            if (stored.Id != record.Id)
                return AskAdmission.Of(stored, duplicate: true, PositionLocked(stored.Id));

            _open[stored.Id] = new Entry { Id = stored.Id, Caller = stored.CallerKey, Lane = stored.Lane, CreatedAt = stored.CreatedAt };

            if (stored.Lane != AskLane.Background) inTheWay = TakeFromBackground();
        }

        _log($"ask {stored.Id} accepted lane={stored.Lane} spoken={(stored.Spoken ? 1 : 0)}{(stored.Plain ? " plain" : string.Empty)} chars={stored.Message.Length}");
        if (!stored.Plain) LearnIfAskedAgain(stored);
        Raise(stored);

        // AFTER IT IS IN THE QUEUE, AND OUTSIDE THE LOCK: stopping can run the loop on this very thread (see Cancel).
        try { inTheWay?.Cancel(); } catch (ObjectDisposedException) { }
        _signal.Release();
        lock (_gate) return AskAdmission.Of(stored, duplicate: false, PositionLocked(stored.Id));
    }

    /// <summary>What has to stop for a person's ask, marked as giving way; null when no background ask has the brain.</summary>
    /// <remarks>
    /// THE LANES CHOSE WHAT WENT NEXT AND NOTHING STOPPED WHAT WAS GOING. On the P30 on 2026-11-07 Wolverine's
    /// analysis of a crash read its 426 tokens for 33 s after the restart, and "Hi." waited 37 s behind it
    /// for an answer the queue had to hand. Called under the gate.
    /// </remarks>
    private CancellationTokenSource? TakeFromBackground()
    {
        if (_backgroundCts is not { } background) return null;
        _gaveWay = true;
        return background;
    }

    /// <summary>
    /// The same question again, soon after the brain answered it: the answer was not enough, and
    /// the effort it was given learns so. Once per answer.
    /// </summary>
    private void LearnIfAskedAgain(AskRecord asked)
    {
        if (_effort is null || !Teaches(asked.CallerKey)) return;

        EffortChoice? lesson = null;
        lock (_gate)
        {
            if (_lastAnswered.TryGetValue(asked.CallerKey, out var last)
                && asked.CreatedAt - last.At <= AskedAgainWithin
                && EffortRouter.Again(last.Asked, asked.Asked))
            {
                lesson = last.Choice;
                _lastAnswered.Remove(asked.CallerKey);
            }
        }
        if (lesson is null) return;

        _effort.Learn(lesson, EffortSignal.AskedAgain);
        _log($"ask {asked.Id} asks the last answer again: {lesson.Weight} questions learn more effort");
    }

    /// <inheritdoc />
    public AskRecord? Status(string callerKey, string askId)
    {
        var ask = _store.Get(askId);
        return ask is not null && ask.CallerKey == callerKey ? WithProgress(ask) : null;
    }

    /// <summary>How far the ask is, while it is being answered; null when it is not, or nothing has said yet.</summary>
    public TurnProgress? ProgressOf(string askId)
    {
        lock (_gate) return _runningId == askId ? _runningProgress : null;
    }

    /// <summary>
    /// Withdraws whatever is waiting or being answered, then forgets every question, answer and conversation held here.
    /// True when none is left.
    /// </summary>
    public bool ForgetEverything()
    {
        foreach (var ask in _store.Open()) Cancel(ask.CallerKey, ask.Id);
        if (_conversations is { } conversations)
            foreach (var caller in _store.List(null, int.MaxValue).Select(a => a.CallerKey).Distinct(StringComparer.Ordinal))
                conversations.ForgetCaller(caller);
        lock (_gate) _lastAnswered.Clear();     // the last thing each session asked, kept to know a question asked again
        return _store.ForgetEverything();
    }

    // A running ask's record with how far it has got: the store keeps where it is, this says how far along.
    private AskRecord WithProgress(AskRecord ask) =>
        ask.State == AskState.Running && ProgressOf(ask.Id) is { } progress ? ask with { Progress = progress } : ask;

    /// <inheritdoc />
    public bool Cancel(string callerKey, string askId)
    {
        var ask = Status(callerKey, askId);
        if (ask is null || ask.IsFinal) return false;

        // FINAL FIRST, THEN STOPPED. Stopping the generation can run the loop on this very thread
        // - a cancellation's continuations may run inline - and the loop takes the next open ask.
        // While this one was not yet final it was the next open ask: it was picked again and run
        // a second time, holding the brain until its deadline while everything else waited.
        // Made final first, it is out of the queue before anything can pick it.
        var done = Finish(askId, AskState.Cancelled, FailureKind.Cancelled, AskSentences.Cancelled, keepText: true);

        // AND WHAT IS RUNNING IT IS ASKED AFTER THAT, NOT BEFORE. Between being marked running and being
        // handed to the brain an ask is in neither place: on the P30 on 2026-11-08 one withdrawn 45 ms after
        // it came in found nothing to stop, and the brain spent 6 s answering it. Out of the queue first,
        // either the loop sees it has gone (RunOneAsync) or this sees the loop has it.
        EffortChoice? wasThinking = null;
        CancellationTokenSource? running = null;
        lock (_gate)
        {
            if (_runningId == askId)
            {
                _runningCancelledByCaller = true;
                wasThinking = _runningChoice;
                running = _runningCts;
            }
        }

        try { running?.Cancel(); } catch (ObjectDisposedException) { }
        _log($"ask {askId} cancelled by its caller");

        // WITHDRAWN WHILE IT WAS BEING ANSWERED: it took longer than the person would wait, and
        // the effort it was given learns so. A question withdrawn while it waited its turn says
        // nothing about how hard to think.
        if (wasThinking is not null && _effort is not null && Teaches(callerKey) && done is { State: AskState.Cancelled })
        {
            _effort.Learn(wasThinking, EffortSignal.Cancelled);
            _log($"ask {askId} was withdrawn while answered: {wasThinking.Weight} questions learn less effort");
        }
        return done is { State: AskState.Cancelled };
    }

    /// <inheritdoc />
    public IReadOnlyList<AskRecord> List(string callerKey, int limit, bool openOnly = false) =>
        _store.List(callerKey, Math.Clamp(limit, 1, 200), openOnly).Select(WithProgress).ToList();

    /// <inheritdoc />
    public int PositionOf(string askId) { lock (_gate) return PositionLocked(askId); }

    /// <inheritdoc />
    public Task<AskRecord?> WaitAsync(string callerKey, string askId, TimeSpan budget, CancellationToken ct) =>
        WaitUntilAsync(callerKey, askId, budget, r => r.IsFinal, ct);

    /// <inheritdoc />
    public Task<AskRecord?> WaitForChangeAsync(string callerKey, string askId, long afterSeq, TimeSpan budget, CancellationToken ct) =>
        WaitUntilAsync(callerKey, askId, budget, r => r.IsFinal || r.Seq > afterSeq, ct);

    private async Task<AskRecord?> WaitUntilAsync(
        string callerKey, string askId, TimeSpan budget, Func<AskRecord, bool> done, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<AskRecord>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler(object? sender, AskRecord r)
        {
            if (r.Id == askId && done(r)) tcs.TrySetResult(r);
        }

        Changed += Handler;
        try
        {
            var now = Status(callerKey, askId);
            if (now is null || done(now) || budget <= TimeSpan.Zero) return now;

            using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timer.CancelAfter(budget);
            var finished = await Task.WhenAny(tcs.Task, Task.Delay(Timeout.Infinite, timer.Token)).ConfigureAwait(false);
            return finished == tcs.Task ? await tcs.Task.ConfigureAwait(false) : Status(callerKey, askId);
        }
        finally
        {
            Changed -= Handler;
        }
    }

    // ── start, recovery, stop ────────────────────────────────────────────────

    /// <summary>Recover what the last process left open, tidy, and start answering.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_started) return;
            _started = true;
        }

        var now = _clock.GetUtcNow();
        var resumed = 0;
        var failed = 0;
        foreach (var ask in _store.Open())
        {
            lock (_gate) if (_open.ContainsKey(ask.Id)) continue;

            if (ask.State == AskState.Running)
            {
                // IT WAS BEING ANSWERED WHEN THE PROCESS DIED. A question is safe to ask
                // again; something that changes the world is not, and is not re-run.
                if (!ask.SideEffectFree || ask.Attempts >= _limits.MaxAttempts)
                {
                    Finish(ask.Id, AskState.Failed, ask.Kind ?? FailureKind.Unknown,
                           ask.Kind is { } k ? AskSentences.For(k) : AskSentences.CouldNotAnswer, keepText: true);
                    failed++;
                    continue;
                }
                Save(ask.Id, r => r with { State = AskState.Queued, Text = string.Empty, UpdatedAt = now });
            }

            lock (_gate)
                _open[ask.Id] = new Entry
                {
                    Id = ask.Id, Caller = ask.CallerKey, Lane = ask.Lane, CreatedAt = ask.CreatedAt,
                    ResumeAt = ask.State == AskState.Paused ? now.AddSeconds(5) : DateTimeOffset.MinValue,
                };
            resumed++;
        }

        if (resumed + failed > 0) _log($"recovered {resumed} open ask(s), {failed} could not be resumed");
        Purge(now);

        if (_readiness is { } r)
        {
            r.Setting(ReadinessSettings.MaxTokensSpoken, _limits.MaxTokensSpoken.ToString(System.Globalization.CultureInfo.InvariantCulture));
            r.Setting(ReadinessSettings.MaxTokensTyped, _limits.MaxTokensTyped.ToString(System.Globalization.CultureInfo.InvariantCulture));
            r.Setting(ReadinessSettings.MaxPromptChars, _limits.MaxMessageChars.ToString(System.Globalization.CultureInfo.InvariantCulture));
            r.Setting(ReadinessSettings.PerCallerQueued, _limits.PerCallerQueued.ToString(System.Globalization.CultureInfo.InvariantCulture));
            r.Setting(ReadinessSettings.RetentionHours, ((int)_limits.Retention.TotalHours).ToString(System.Globalization.CultureInfo.InvariantCulture));
            r.Setting(ReadinessSettings.TurnStreaming, "1");
            r.Setting(ReadinessSettings.NoProgressSeconds, ((int)_limits.GenerationDeadline.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture));
            r.Setting(ReadinessSettings.AnswerLimitSeconds, ((int)_limits.AnswerLimit.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        _loop = Task.Factory.StartNew(() => LoopAsync(_stop.Token), CancellationToken.None,
                                      TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
        _signal.Release();
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        _worker.StatusChanged -= OnWorkerStatus;
        try { _stop.Cancel(); } catch (ObjectDisposedException) { }
        _signal.Release();
        if (_loop is { } loop)
        {
            try { await loop.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
            catch { /* the loop leaves a running ask Running; the next Start re-queues it */ }
        }
        _stop.Dispose();
    }

    private void OnWorkerStatus(object? sender, BrainWorkerStatus status)
    {
        // A BRAIN THAT CAME UP, OR A MODEL THAT ARRIVED, IS NEWS FOR EVERY WAITING ASK.
        if (status.Phase is BrainPhase.Ready or BrainPhase.Installed)
        {
            var now = _clock.GetUtcNow();
            lock (_gate)
            {
                foreach (var e in _open.Values)
                    if (e.ResumeAt > now) e.ResumeAt = now;

                // WHAT IT WAS TOO SOON TO READ: a brain coming back has a conversation to catch up on.
                if (status.Phase == BrainPhase.Ready && _readNext is not null && _open.Count == 0 && _reading is not { IsCompleted: false })
                    _reading = Task.Run(ReadingAheadAsync);
            }
            _signal.Release();
        }
    }

    // ── the loop ─────────────────────────────────────────────────────────────

    private async Task LoopAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            Entry? next;
            TimeSpan wait;
            bool idle;
            try
            {
                var now = _clock.GetUtcNow();
                ExpireOverdue(now);
                if (now >= _nextPurge) Purge(now);
                (next, wait, idle) = PickNext(now);
            }
            catch (Exception ex)
            {
                _log("ask loop: " + ex.GetType().Name);
                next = null; wait = TimeSpan.FromSeconds(5); idle = false;
            }

            if (next is null)
            {
                if (idle) { try { Idle?.Invoke(this, EventArgs.Empty); } catch { } }
                try { await _signal.WaitAsync(wait, stop).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                continue;
            }

            try { await RunOneAsync(next, stop).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _log($"ask {next.Id} failed in the loop: {ex.GetType().Name}");
                Finish(next.Id, AskState.Failed, FailureKind.ManagedError, AskSentences.CouldNotAnswer, keepText: true);
            }
        }
    }

    private (Entry? Next, TimeSpan Wait, bool Idle) PickNext(DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_open.Count == 0) return (null, TimeSpan.FromMinutes(5), true);

            var soonest = TimeSpan.FromSeconds(30);
            foreach (var lane in new[] { AskLane.Assistant, AskLane.Foreground, AskLane.Background })
            {
                var ready = _open.Values.Where(e => e.Lane == lane && e.ResumeAt <= now)
                                        .OrderBy(e => e.CreatedAt).ToList();
                if (ready.Count == 0) continue;

                // TAKE TURNS BETWEEN APPS. The oldest ask from somebody other than the
                // last caller served in this lane goes first, so one app's burst cannot
                // hold another app's single question behind it.
                _lastCaller.TryGetValue(lane, out var last);
                var pick = ready.FirstOrDefault(e => e.Caller != last) ?? ready[0];
                _lastCaller[lane] = pick.Caller;
                return (pick, TimeSpan.Zero, false);
            }

            foreach (var e in _open.Values)
            {
                var until = e.ResumeAt - now;
                if (until > TimeSpan.Zero && until < soonest) soonest = until;
            }
            return (null, soonest, false);
        }
    }

    private void ExpireOverdue(DateTimeOffset now)
    {
        List<Entry> overdue;
        lock (_gate)
            overdue = _open.Values.Where(e => e.Id != _runningId && Overdue(e, now)).ToList();
        foreach (var e in overdue)
        {
            _log($"ask {e.Id} expired after {(now - e.CreatedAt).TotalSeconds:0} s waiting");
            Expire(_store.Get(e.Id), e.Id);
        }
    }

    private bool Overdue(Entry e, DateTimeOffset now) =>
        now - e.CreatedAt > _limits.QueueDeadlineFor(e.Lane)
        || (e.Lane == AskLane.Assistant && now - e.CreatedAt > _limits.AssistantStaleAfter);

    private async Task RunOneAsync(Entry entry, CancellationToken stop)
    {
        var ask = _store.Get(entry.Id);
        if (ask is null || ask.IsFinal) { Forget(entry.Id); return; }

        var turnCame = _clock.GetUtcNow();
        if (Overdue(entry, turnCame))
        {
            Expire(ask, ask.Id);
            return;
        }

        // 1. ANSWERS THAT NEED NO MODEL. A greeting, the date, a sound that was not
        //    speech: answered at once, from the queue, whatever the brain is doing.
        //    NOT FOR A PLAIN ASK: "hello" there is a word to translate, not a greeting.
        //    NOR FOR WORK (AskSubmission.Work): "Which of my skills does this job ask for" is an app's request about an
        //    advert, and the memory shortcut answered it "You told me ..." (AngelDust, 2026-12-18).
        foreach (var shortcut in ask.Plain || ask.Work ? Array.Empty<IAskShortcut>() : _shortcuts)
        {
            string? said;
            try { said = await shortcut.TryAnswerAsync(ask, stop).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
            catch (Exception ex) { _log($"shortcut {shortcut.Name} failed: {ex.GetType().Name}"); continue; }
            if (string.IsNullOrWhiteSpace(said)) continue;

            var done = _clock.GetUtcNow();
            var timing = new TurnTiming(QueueMs: Ms(turnCame - ask.CreatedAt), LoadWaitMs: 0,
                                        TotalMs: Ms(done - ask.CreatedAt), Finish: "shortcut");
            Complete(ask, said!, timing, done);
            _log($"ask {ask.Id} answered by {shortcut.Name}");
            return;
        }

        // 2. THE BRAIN, WAITED FOR IN THE QUEUE. A cold load is 13-23 s on the P30; a
        //    question asked during it is not failed, it waits - and if this ask's share
        //    of the wait runs out it goes back in line still saying "loading".
        long loadWaitMs = 0;
        if (_worker.Status.Phase != BrainPhase.Ready)
        {
            Save(ask.Id, r => r with { State = AskState.WaitingForModel, Kind = null, Sentence = AskSentences.StillLoading, UpdatedAt = _clock.GetUtcNow() });
            var waitStarted = _clock.GetUtcNow();
            try
            {
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(stop);
                budget.CancelAfter(_limits.LoadWaitBudget);
                lock (_gate) if (entry.Lane == AskLane.Background) _backgroundCts = budget;
                await _worker.EnsureReadyAsync(budget.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested)
            {
                bool gaveWay;
                lock (_gate) { gaveWay = _gaveWay; _gaveWay = false; }
                Requeue(entry, gaveWay ? TimeSpan.Zero : TimeSpan.FromSeconds(5));
                return;
            }
            catch (BrainWorkerException ex)
            {
                OnLoadFailed(entry, ex.Failure);
                return;
            }
            finally
            {
                lock (_gate) _backgroundCts = null;
            }
            loadWaitMs = Ms(_clock.GetUtcNow() - waitStarted);
        }

        // 3. ANSWER IT.
        var started = _clock.GetUtcNow();
        ask = Save(ask.Id, r => r with
        {
            State = AskState.Running,
            Attempts = r.Attempts + 1,
            StartedAt = r.StartedAt ?? started,
            ModelId = _worker.Status.ModelId,
            Kind = null,
            Sentence = null,
            Text = string.Empty,
            UpdatedAt = started,
        }) ?? ask;
        if (ask.IsFinal) { Forget(ask.Id); return; }   // cancelled while it waited

        // HOW HARD TO THINK ABOUT IT, chosen for this question on this device (EffortRouter). A
        // plain ask never thinks: it is text to transform, and the engine's prompt says how. A
        // spoken one never thinks either: a thought comes before the first word, and somebody is
        // standing there in silence. Measured on the P30 on 2026-11-06, a spoken question weighed
        // hard spent 49 of its 71 seconds thinking before the phone made a sound.
        var choice = ask.Plain || ask.Spoken ? null : ChooseEffort(ask);

        // THE ANSWER'S END (ServiceLimits.AnswerLimit): where an answer somebody waits for stops, however it gets on. The
        // stretch without progress is the deadline's, given again by every step of progress below.
        // NOT FOR WORK (AskSubmission.Work), which nobody stands waiting to hear: it has the time it takes, as background work
        // has, its progress still watched. Sized to eight minutes on a hot AngelDust, a letter was given 53 tokens (2026-12-18).
        DateTimeOffset? until = !ask.Work && _limits.AnswerLimitFor(entry.Lane) is { } limit ? started + limit : null;

        // AFTER A MEMORY KILL, A SMALLER JOB (2026-12-12): no history and no tools to read, and half the answer. The same
        // job again asks the same of a phone that has just shown it could not give it.
        bool leaner;
        lock (_gate) leaner = entry.Leaner;

        // HOW FAST THIS BRAIN WRITES HERE, AS THE ANSWERS BEFORE THIS ONE MEASURED IT (2026-12-12). The brain measures its own
        // writing only on its own answers, and one loaded a moment ago - after a heat step, after Android took its process -
        // sized its first answer at the speed it reads: on StarDust 2.5 s a token where writing took 2.9 to 3.8.
        var writeCost = WriteCostOf(_worker.Status.ModelId);
        var job = ask.Plain
            ? new BrainJob(
                AskId: ask.Id,
                Messages: [new ChatMessage("user", ask.Message)],
                RetrievalQuery: null,
                MaxTokens: _limits.MaxTokensFor(spoken: false),
                Spoken: false,
                Deadline: started + _limits.GenerationDeadline,
                Effort: ReasoningEffort.Off,
                Plain: true,
                Until: until,
                WriteCost: writeCost)
            : new BrainJob(
                AskId: ask.Id,
                Messages: leaner ? [new ChatMessage("user", ask.Message) { ImageBytes = ImageOf(ask) }] : Conversation(ask),
                RetrievalQuery: ask.Asked,
                MaxTokens: leaner ? Math.Max(SmallestLeanAnswer, _limits.MaxTokensFor(ask.Spoken) / 2) : _limits.MaxTokensFor(ask.Spoken),
                Spoken: ask.Spoken,
                Deadline: started + _limits.GenerationDeadline,
                Effort: ask.Spoken || leaner ? ReasoningEffort.Off : choice?.Effort,
                ThinkingBudget: leaner ? 0 : choice?.ThinkingBudget ?? 0,
                // TOOLS WHEN THE CALLER ALLOWED THEM (OPEN-GAPS A16). The flag was stored with
                // every ask and read by nothing, so an app's tool turn through the link was
                // answered as a plain one - the call it had already seen, written again.
                Tools: ask.Agentic && !leaner,
                Conversation: leaner ? null : Kept(ask),
                Until: until,
                WriteCost: writeCost);
        if (leaner) _log($"ask {ask.Id} runs leaner after a memory kill: no history, no tools, at most {job.MaxTokens} tokens");

        // THE HEAD START LETS THE BRAIN GO FIRST. A read-ahead ran its prefill in the brain's one slot; while it is in
        // flight the answer that supersedes it was rejected as busy on a brain read from flash, which cannot stop within
        // the worker's one-second wait (the P30 conversation, 2026-11-17: every turn's head start outlived the second,
        // every real answer told the brain was busy, "brain ?" the only tell in the line). Stop it and wait for it to
        // let go, so the slot is the answer's when it asks.
        CancellationTokenSource? readCts;
        Task? reading;
        lock (_gate) { _readNext = null; readCts = _readingCts; reading = _reading; }
        try { readCts?.Cancel(); } catch (ObjectDisposedException) { /* it finished first */ }
        if (reading is not null) { try { await reading.ConfigureAwait(false); } catch { /* only ever a head start */ } }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(stop);

        // THE DEADLINE RUNS ON THE INJECTED CLOCK, not the system timer that CancellationTokenSource.CancelAfter
        // uses, so a test drives it with a fake TimeProvider and in production (TimeProvider.System) it keeps the
        // exact behaviour it had. One-shot, re-armed on every step of progress below - a word, a token read, a phase
        // begun, a tool run - so each gives the answer as long again, and never past the answer's end.
        TimeSpan Window()
        {
            var next = _limits.GenerationDeadline;
            if (until is { } end)
            {
                var rest = end - _clock.GetUtcNow();
                if (rest < next) next = rest > TimeSpan.Zero ? rest : TimeSpan.FromMilliseconds(1);
            }
            return next;
        }
        using var deadline = _clock.CreateTimer(
            static s => { try { ((CancellationTokenSource)s!).Cancel(); } catch (ObjectDisposedException) { /* the turn finished first */ } },
            cts, Window(), Timeout.InfiniteTimeSpan);
        lock (_gate)
        {
            // WITHDRAWN WHILE THE JOB WAS BEING PUT TOGETHER: see Cancel.
            if (!_open.ContainsKey(ask.Id)) return;

            _runningId = ask.Id; _runningCts = cts; _runningCancelledByCaller = false; _runningChoice = choice;
            _gaveWay = false; _runningProgress = null;

            // AND IF SOMEBODY ASKED WHILE THE BRAIN CAME UP, THEY ARE ALREADY IN THE QUEUE, and nothing will call this again.
            _backgroundCts = entry.Lane == AskLane.Background ? cts : null;
            if (_backgroundCts is not null && _open.Values.Any(e => e.Lane != AskLane.Background && e.ResumeAt <= _clock.GetUtcNow()))
                TakeFromBackground()?.Cancel();
        }

        // THE BRAIN WORKING ON IT, AS THE WORKER NAMES IT (OPEN-GAPS E33). The main slot's brain is where a
        // turn starts, not always the one answering it: on the P30 on 2026-11-03 a picture went to SmolVLM,
        // and the ask - and the link's row for it, "the model working on it" - named Qwen3.5-0.8B-MNN from
        // start to finish. Named on the record as soon as the worker says, so a caller polling a prefill that
        // takes two minutes sees the brain that is reading it - and a failure or the deadline leaves it named.
        var id = ask.Id;
        var working = ask.ModelId;
        void Named(object? sender, AnsweringBrain brain)
        {
            if (string.Equals(brain.ModelId, working, StringComparison.Ordinal)) return;
            working = brain.ModelId;
            Save(id, r => r.State == AskState.Running ? r with { ModelId = brain.ModelId, UpdatedAt = _clock.GetUtcNow() } : r);
        }

        var text = new StringBuilder();
        TurnTiming? workerTiming = null;
        TurnProgress? progressed = null;
        long ttftMs = -1;
        var lastWrite = started;
        _worker.AnsweringChanged += Named;
        try
        {
            await foreach (var chunk in _worker.GenerateAsync(job, cts.Token).ConfigureAwait(false))
            {
                if (chunk.Text.Length > 0)
                {
                    if (ttftMs < 0) ttftMs = Ms(_clock.GetUtcNow() - started);
                    text.Append(chunk.Text);

                    // THE DEADLINE IS PROGRESS'S, NOT THE ANSWER'S (ServiceLimits.GenerationDeadline): each word gives the
                    // answer as long again. The 27B streamed on the P30 writes one every 30 s or so.
                    deadline.Change(Window(), Timeout.InfiniteTimeSpan);
                }

                // AND SO DOES EVERY OTHER STEP OF PROGRESS (2026-12-12): a token of the prompt read, a phase begun, a tool
                // run. On StarDust a watch reading its prompt for two minutes was stopped 48 tokens in, working all along.
                // What it has got to rides on the ask's record while it runs, for a caller polling it.
                if (chunk.Progress is { } progress && progress.Beyond(progressed))
                {
                    progressed = progress;
                    lock (_gate) if (_runningId == ask.Id) _runningProgress = progress;
                    deadline.Change(Window(), Timeout.InfiniteTimeSpan);
                }
                if (chunk.Final) workerTiming = chunk.Timing;

                // A SPOKEN ANSWER GOES ON AS IT COMES: the voice is waiting for these words, and
                // holding them back for the store's sake is silence somebody can hear.
                var now = _clock.GetUtcNow();
                if ((ask.Spoken || now - lastWrite >= _limits.TextWriteInterval) && text.Length > 0)
                {
                    // WHAT STREAMS IS WHAT IT WILL END ON. The link hands an answer out by where a reader
                    // has got to, and only the final text was cleaned, so an answer in bold came apart: on
                    // the P30 on 2026-11-07 "**yellow a" and then what lay past that point in "yellow
                    // apple." reached the chat as "**yellowpple.", and every bold answer kept its asterisks.
                    var partial = PlainReply.Clean(text.ToString());
                    Save(ask.Id, r => r.State == AskState.Running ? r with { Text = partial, UpdatedAt = now } : r);
                    lastWrite = now;
                }
            }

            var finished = _clock.GetUtcNow();
            var answer = Final(ask, text.ToString(), cutShort: workerTiming?.Finish == "length");
            if (string.IsNullOrWhiteSpace(answer))
            {
                Finish(ask.Id, AskState.Failed, FailureKind.ManagedError, AskSentences.CouldNotAnswer, keepText: false);
                _log($"ask {ask.Id} produced no answer");

                // A REPLY THAT RAN ITS WHOLE LENGTH AND SAID NOTHING (S6). With thinking on, that
                // is a reply that thought its length away; Wolverine's rule for it is a tighter
                // thinking budget. Nothing of the question or the reply travels with it.
                if (workerTiming?.Finish == "length")
                    CircleAI.Core.Logging.HealthEvents.Raise(CircleAI.Core.Logging.HealthEvents.Of(
                        "Engine", "answer", "NoAnswer", "Reply.Length",
                        "the reply ran to its length limit and said nothing",
                        subject: workerTiming.ModelId ?? working));
                return;
            }

            // WHAT A QUESTION ASKED AGAIN WILL BE COMPARED WITH: this caller's latest answer from
            // the brain, and the effort it was given - noted BEFORE the answer is out, so a
            // caller that asks again the moment it reads it is compared with it.
            if (choice is not null && Teaches(ask.CallerKey))
                lock (_gate)
                    if (!_runningCancelledByCaller) _lastAnswered[ask.CallerKey] = (ask.Asked, finished, choice);
            // WHAT THE ANSWER MEASURED IS SAID BEFORE THE ANSWER IS OUT: a caller that reads readiness the moment it has
            // its answer reads this answer's speeds, not the last one's.
            var answered = Merge(workerTiming, ask, working, started, loadWaitMs, ttftMs, finished);
            Measured(answered, progressed);
            Complete(ask, answer, answered, finished);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            throw;   // the service is going away: leave it Running, the next Start re-queues it
        }
        catch (OperationCanceledException)
        {
            bool byCaller, gaveWay;
            lock (_gate) { byCaller = _runningCancelledByCaller; gaveWay = _gaveWay; }
            if (byCaller) return;   // Cancel already made it final

            // SOMEBODY NEEDED THE BRAIN. It goes back in line behind them, as if it had never started.
            if (gaveWay)
            {
                _log($"ask {ask.Id} gave way to a person");
                Save(ask.Id, r => r.IsFinal ? r : r with
                {
                    State = AskState.Queued, Attempts = Math.Max(0, r.Attempts - 1), Text = string.Empty, UpdatedAt = _clock.GetUtcNow(),
                });
                Requeue(entry, TimeSpan.Zero);
                return;
            }

            // THE DEADLINE, OR THE ANSWER'S END. What was said so far is still an answer; nothing at all is not - and either
            // way the record keeps where the time went and how far the turn got (2026-12-12), which a timeout threw away.
            var finished = _clock.GetUtcNow();
            var ended = until is { } end && finished >= end ? "its end" : "its deadline, with no progress";
            _log($"ask {ask.Id} stopped at {ended}{(progressed is { } p ? $" ({p})" : string.Empty)}");
            var timing = Merge(workerTiming, ask, working, started, loadWaitMs, ttftMs, finished) with
            {
                Finish = "deadline",
                PromptTokens = workerTiming?.PromptTokens is int tokens and > 0 ? tokens : ReadingOf(progressed),
                OutputTokens = workerTiming?.OutputTokens is int written and >= 0 ? written : (progressed?.Written ?? -1),
            };
            var partial = Final(ask, text.ToString(), cutShort: true);
            if (!string.IsNullOrWhiteSpace(partial))
                Complete(ask, partial, timing, finished);
            else
                Finish(ask.Id, AskState.Failed, FailureKind.TimedOut, AskSentences.TimedOut, keepText: false, timing: timing);
        }
        catch (BrainWorkerException ex) when (StillLettingGo(ex.Failure))
        {
            // THE BRAIN IS STILL LETTING GO OF THE LAST ANSWER (2026-12-12): one that was stopped and has not yet reached a
            // place it can stop at. That is a wait, not a failure - this ask was told "busy" and failed, for a question
            // asked a moment after the last was withdrawn. Back in line in a moment, the try not counted; the queue's own
            // deadline still bounds it.
            _log($"ask {ask.Id} waits: the brain is still letting go of the last answer");
            Save(ask.Id, r => r.IsFinal ? r : r with
            {
                State = AskState.Queued, Attempts = Math.Max(0, r.Attempts - 1), Text = string.Empty, UpdatedAt = _clock.GetUtcNow(),
            });
            Requeue(entry, LettingGoWait);
        }
        catch (BrainWorkerException ex)
        {
            OnGenerationFailed(entry, ask, ex.Failure, Merge(workerTiming, ask, working, started, loadWaitMs, ttftMs, _clock.GetUtcNow()) with
            {
                Finish = "error",
                PromptTokens = ReadingOf(progressed),
                OutputTokens = progressed?.Written ?? -1,
            });
        }
        finally
        {
            _worker.AnsweringChanged -= Named;
            lock (_gate) { _runningId = null; _runningCts = null; _backgroundCts = null; _gaveWay = false; _runningCancelledByCaller = false; _runningChoice = null; _runningProgress = null; }
        }
    }

    // The tokens a turn that did not finish had to read, or -1: the steps of looking at a picture are not tokens.
    private static int ReadingOf(TurnProgress? progress) =>
        progress is { Phase: not TurnProgress.Looking } p ? p.ToRead : -1;

    /// <summary>Whether a refusal is the worker still letting go of an answer that was stopped, not a refusal of this one.</summary>
    private static bool StillLettingGo(Failure failure) =>
        failure.Kind == FailureKind.Rejected && string.Equals(failure.Evidence, "busy", StringComparison.Ordinal);

    // How long an ask waits for the brain to let go of an answer that was stopped: a layer of a pass, on the slowest brain here.
    private static readonly TimeSpan LettingGoWait = TimeSpan.FromSeconds(2);

    // The fewest tokens a smaller job after a memory kill is given: a few sentences.
    private const int SmallestLeanAnswer = 64;

    /// <summary>
    /// How long a token of an answer takes <paramref name="modelId"/> to write on this device at its processor's full speed, as
    /// its last answer here measured it (<see cref="BrainSpeed.AtFullSpeedOf"/>); null when none has, or the memory will not
    /// say. The brain puts the heat of the moment on it itself, so any heat it was measured in is taken off here.
    /// </summary>
    private static TimeSpan? WriteCostOf(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return null;
        try { return BrainSpeed.AtFullSpeedOf(modelId!) is > 0 and var perSecond ? TimeSpan.FromSeconds(1 / perSecond) : null; }
        catch { return null; }   // a memory that will not answer leaves the brain to its own measure
    }

    /// <summary>This question's reasoning effort, chosen and logged (the reason, never the text); null with no router.</summary>
    private EffortChoice? ChooseEffort(AskRecord ask)
    {
        if (_effort is null) return null;
        try
        {
            var choice = _effort.Choose(ask.Asked, _worker.Status.ModelId);
            _log($"ask {ask.Id} effort: {choice.Why}");
            return choice;
        }
        catch (Exception ex)
        {
            // A ROUTER THAT FAILS LEAVES THE BRAIN'S OWN DEFAULT, never the question unanswered.
            _log($"ask {ask.Id} effort not chosen: {ex.GetType().Name}");
            return null;
        }
    }

    /// <summary>
    /// The answer as the caller gets it: cleaned for every reader, and - for a turn - through
    /// <see cref="AnswerGuard"/>. A plain ask's text is the service's product and is not guarded:
    /// a translation that comes out as "No." is a translation, not a guess at a sound.
    /// </summary>
    /// <remarks>
    /// NOR IS WORK'S (AskSubmission.Work): its text is the app's to read - a letter, a line of a CV - and nobody hears it as it
    /// comes. The guard is for what a person hears: it takes "Based on my background," out of a cover letter as it would out
    /// of a spoken answer, and it cut a letter that stopped mid-sentence back to 62 characters (AngelDust, 2026-12-18). The
    /// app judges what it got.
    /// </remarks>
    private string Final(AskRecord ask, string text, bool cutShort) =>
        ask.Plain || ask.Work ? PlainReply.Clean(text) : Guarded(ask, PlainReply.Clean(text), cutShort);

    /// <summary>The model's answer after <see cref="AnswerGuard"/>, logged (never the text) when it changed it.</summary>
    /// <remarks>
    /// THE FINAL TEXT IS THE GUARDED ONE, and a client that streamed "No." still ends on it:
    /// CircleAiLinkClient reads a finished answer whole, once.
    /// </remarks>
    private string Guarded(AskRecord ask, string answer, bool cutShort = false)
    {
        var checkedAnswer = AnswerGuard.Check(ask.Asked, answer, cutShort);
        if (!string.Equals(checkedAnswer, answer, StringComparison.Ordinal))
            _log($"ask {ask.Id}: the answer guard rewrote a {answer.Length}-char answer");
        return checkedAnswer;
    }

    private void OnLoadFailed(Entry entry, Failure failure)
    {
        entry.LoadFailures++;
        var now = _clock.GetUtcNow();
        var status = _worker.Status;

        // WHAT IS LEFT OF THE WAIT, NOT ITS FULL LENGTH. The worker writes its status once,
        // when the failure happens, and answers every question after that from it - so a
        // two-minute hold-off read 100 s in is twenty seconds away, not two minutes.
        var left = status.RetryAfter is { } wait ? status.Since + wait - now : TimeSpan.FromSeconds(15);
        var retryAfter = left > TimeSpan.FromSeconds(1) ? left : TimeSpan.FromSeconds(1);

        // TOLD, NOT WAITED ON FOR EVER. A question the brain could not start for used to
        // wait here with no end but the queue's deadline, and a waiting question's
        // sentence never reaches the app: on the P30 on 2026-10-23 the typing dots ran for
        // three minutes while every model on the phone was refused, and the person was
        // told nothing. Now it ends, with the reason, when nothing will change by itself,
        // or when the next try would land past its share of the wait. A brain still
        // loading or still downloading inside that share is still waited for.
        if (EndsWhenTheBrainCannotStart(failure.Kind))
        {
            var nothingComing = failure.Kind == FailureKind.NotInstalled && status.RetryAfter is null;
            var next = failure.Kind switch
            {
                FailureKind.NotInstalled      => TimeSpan.FromSeconds(30),   // the waits below, as they are
                FailureKind.ModelFilesDamaged => TimeSpan.FromSeconds(60),
                _                             => retryAfter,
            };
            if (nothingComing || now - entry.CreatedAt + next > PatienceFor(entry.Lane))
            {
                Finish(entry.Id, AskState.Failed, failure.Kind,
                       AskSentences.BrainCouldNotStart(failure.Kind, nothingComing), keepText: false);
                _log($"ask {entry.Id} told: the brain could not start ({failure.Kind}{(nothingComing ? ", nothing to wait for" : "")})");
                return;
            }
        }

        _log($"ask {entry.Id} waits: the brain could not start ({failure.Kind})");

        switch (failure.Kind)
        {
            case FailureKind.NotInstalled:
                Wait(entry, AskState.WaitingForSetup, failure.Kind, AskSentences.NotSetUpYet, null, TimeSpan.FromSeconds(30));
                return;
            case FailureKind.PermissionMissing:
                Wait(entry, AskState.WaitingForPermission, failure.Kind, AskSentences.NeedsPermission, failure.Detail, TimeSpan.FromSeconds(60));
                return;
            case FailureKind.ModelFilesDamaged:
                Wait(entry, AskState.Paused, failure.Kind, AskSentences.RepairingFiles, null, TimeSpan.FromSeconds(60));
                return;
            case FailureKind.OutOfMemory:
            case FailureKind.AndroidStopped:
            case FailureKind.AndroidTimeout:
                Wait(entry, AskState.Paused, failure.Kind, AskSentences.For(failure.Kind), null, retryAfter);
                return;
        }

        if (entry.LoadFailures < _limits.MaxAttempts && failure.Retryable)
            Wait(entry, AskState.Paused, failure.Kind, AskSentences.For(failure.Kind), null, retryAfter);
        else
            Finish(entry.Id, AskState.Failed, failure.Kind, AskSentences.For(failure.Kind), keepText: false);
    }

    /// <summary>The kinds a question waits on for a while, then is told the brain could not start.</summary>
    /// <remarks>
    /// UNKNOWN IS ONE OF THEM: the inference process dying alone mid-load with nothing to
    /// say why - the P30's commonest load death - is classified Unknown, and it reaches
    /// here only from a load. NOT A MISSING PERMISSION: that waits on a person, who may be
    /// on the consent screen that very moment, and it keeps its own wait.
    /// </remarks>
    private static bool EndsWhenTheBrainCannotStart(FailureKind kind) =>
        kind is FailureKind.NotInstalled or FailureKind.OutOfMemory or FailureKind.AndroidStopped
             or FailureKind.AndroidTimeout or FailureKind.ModelFilesDamaged or FailureKind.Unknown;

    /// <summary>How long a question waits for a brain that cannot start, before it is told why.</summary>
    /// <remarks>
    /// THE LOAD WAIT, COUNTED FROM WHEN IT WAS ASKED - the saved time, so a service killed
    /// and restarted in the middle does not start the count again. A background question
    /// keeps its lane's own, longer deadline.
    /// </remarks>
    private TimeSpan PatienceFor(AskLane lane) =>
        lane == AskLane.Background ? _limits.BackgroundQueueDeadline : _limits.LoadWaitBudget;

    /// <summary>End a question that waited too long - with the reason it waited, when there was one.</summary>
    /// <remarks>
    /// "I couldn't get to that in time" threw away the one thing a person could act on,
    /// for a question that waited all along on a brain that could not start. ONLY A
    /// QUESTION NEVER STARTED: one cut off mid-answer carries a kind too, and "while I was
    /// getting my brain ready" would not be true of it.
    /// </remarks>
    private void Expire(AskRecord? record, string id)
    {
        var waitedOn = record is { StartedAt: null } ? record.Kind : null;
        if (waitedOn is { } kind && EndsWhenTheBrainCannotStart(kind))
            Finish(id, AskState.Expired, kind, AskSentences.BrainCouldNotStart(kind), keepText: false);
        else
            Finish(id, AskState.Expired, FailureKind.TimedOut, AskSentences.Expired, keepText: false);
    }

    private void OnGenerationFailed(Entry entry, AskRecord ask, Failure failure, TurnTiming? timing = null)
    {
        var attempts = _store.Get(ask.Id)?.Attempts ?? ask.Attempts;
        _log($"ask {ask.Id} interrupted ({failure.Kind}, attempt {attempts})");

        if (failure.Retryable && ask.SideEffectFree && attempts < _limits.MaxAttempts)
        {
            var paused = failure.Kind is FailureKind.OutOfMemory or FailureKind.AndroidStopped or FailureKind.AndroidTimeout;
            var delay = paused ? _worker.Status.RetryAfter ?? TimeSpan.FromSeconds(15) : TimeSpan.Zero;

            // A MEMORY KILL IS ANSWERED WITH A SMALLER JOB, NOT THE SAME ONE AGAIN (2026-12-12; RunOneAsync). The model is
            // not blamed for it - Android ending a process is not a fault of the brain (FailurePolicy) - and is not changed.
            if (paused) lock (_gate) entry.Leaner = true;
            Save(ask.Id, r => r.IsFinal ? r : r with
            {
                State = paused ? AskState.Paused : AskState.Queued,
                Kind = failure.Kind,
                Sentence = AskSentences.For(failure.Kind),
                Text = string.Empty,
                UpdatedAt = _clock.GetUtcNow(),
            });
            Requeue(entry, delay);
            return;
        }

        Finish(ask.Id, AskState.Failed, failure.Kind, AskSentences.For(failure.Kind), keepText: true, timing: timing);
    }

    // ── records ──────────────────────────────────────────────────────────────

    // A CONVERSATION IS KEPT IN THE BRAIN, SPOKEN OR TYPED: turn after turn, with somebody waiting on each. Only
    // the spoken kind was, and on the P30 on 2026-11-07 the typed chat lost its earlier messages to the three
    // seconds a turn has to read in, so "Which of those three?" was answered from a list with a new name on it.
    // A picture is read by itself, and a tool turn is the tool loop's, with messages of its own.
    private static string? Kept(AskRecord ask) =>
        !ask.Agentic && !string.IsNullOrEmpty(ask.SessionId) ? ask.CallerKey + "|" + ask.SessionId : null;

    private IReadOnlyList<ChatMessage> Conversation(AskRecord ask)
    {
        // AND THE PICTURE THE QUESTION IS ABOUT, when one came with it (Step 4): kept on disk beside
        // the ask, so a question re-queued after a crash still has its picture.
        var image = ImageOf(ask);

        // A PICTURE TURN CARRIES NO HISTORY (OPEN-GAPS E33). The picture is what it is about, and the
        // brain that sees reads every token before it writes one: on the P30 on 2026-11-02 the C# 2B
        // read the picture turn - persona, the session's history and the question - at about two
        // tokens a second, and that phone allows the history 1,200 characters.
        var messages = new List<ChatMessage>();
        if (image is null && !string.IsNullOrEmpty(ask.SessionId))
        {
            if (_conversations is not null)
            {
                foreach (var turn in _conversations.Window(ask.CallerKey, ask.SessionId, _limits.HistoryChars))
                    messages.Add(new ChatMessage(turn.Role, turn.Text));
            }
            else
            {
                // NO SEPARATE STORE NEEDED: the caller's own answered asks in this session
                // ARE the conversation. Newest first while they fit, then put in order.
                var budget = _limits.HistoryChars;
                var pairs = new List<(string Q, string A)>();
                foreach (var prior in _store.List(ask.CallerKey, 40))
                {
                    if (prior.Id == ask.Id || prior.SessionId != ask.SessionId || prior.State != AskState.Succeeded
                        || prior.CreatedAt > ask.CreatedAt) continue;
                    var cost = prior.Asked.Length + prior.Text.Length;
                    if (cost > budget) break;
                    budget -= cost;
                    pairs.Add((prior.Asked, prior.Text));
                }
                for (var i = pairs.Count - 1; i >= 0; i--)
                {
                    messages.Add(new ChatMessage("user", pairs[i].Q));
                    messages.Add(new ChatMessage("assistant", pairs[i].A));
                }
            }
        }

        messages.Add(new ChatMessage("user", ask.Message) { ImageBytes = image });
        return messages;
    }

    /// <inheritdoc />
    /// <remarks>
    /// THE FIRST QUESTION AFTER A START SPENT 1,1 s IN THE QUEUE AND EVERY ONE AFTER IT 14 ms, measured on the
    /// P30 on 2026-11-06: the shortcuts, each looked at for the first time.
    /// </remarks>
    public async Task RehearseAsync(AskSubmission question, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(question);
        var ask = AskRecord.Accept(Guid.NewGuid().ToString("N"), question, _clock.GetUtcNow());
        foreach (var shortcut in _shortcuts)
        {
            try { await shortcut.TryAnswerAsync(ask, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _log($"rehearsing {shortcut.Name} failed: {ex.GetType().Name}"); }
        }
    }

    /// <inheritdoc />
    public void ReadAhead(AskSubmission soFar)
    {
        ArgumentNullException.ThrowIfNull(soFar);
        lock (_gate)
        {
            if (_open.Count > 0) return;   // the brain has somebody's answer to write
            _readNext = soFar;
            if (_reading is { IsCompleted: false }) return;
            _reading = Task.Run(ReadingAheadAsync);
        }
    }

    // One job at a time, each only the words that came since the last, and never in an ask's way.
    private async Task ReadingAheadAsync()
    {
        while (true)
        {
            AskSubmission? next;
            lock (_gate)
            {
                next = _readNext;
                _readNext = null;
                if (next is null || _open.Count > 0) return;
            }

            if (_worker.Status.Phase != BrainPhase.Ready)
            {
                // KEPT FOR WHEN IT IS: a brain that went away in the middle of a conversation comes back
                // to a turn with all of it to read, and nobody has to be asking yet (OnWorkerStatus).
                lock (_gate) _readNext ??= next;
                return;
            }

            // CANCELLABLE, SO A REAL ANSWER CAN TAKE THE BRAIN BACK (RunOneAsync). The worker supersedes a head start on
            // its own, but a brain read from flash cannot stop within the second the worker waits, so the answer that
            // supersedes it was told the brain was busy. The answer drains this first instead - and that needs a token
            // its own thread can pull, not the CancellationToken.None this ran with.
            var readCts = new CancellationTokenSource();
            lock (_gate) _readingCts = readCts;
            try
            {
                var now = _clock.GetUtcNow();
                var ask = AskRecord.Accept(Guid.NewGuid().ToString("N"), next, now);
                var job = new BrainJob(
                    AskId: ask.Id,
                    Messages: Conversation(ask),
                    RetrievalQuery: ask.Asked,
                    MaxTokens: _limits.MaxTokensFor(ask.Spoken),
                    Spoken: ask.Spoken,
                    Deadline: now + _limits.GenerationDeadline,
                    Effort: ReasoningEffort.Off,
                    JustRead: true,
                    Conversation: Kept(ask));
                await foreach (var _ in _worker.GenerateAsync(job, readCts.Token).ConfigureAwait(false)) { }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // ONLY EVER A HEAD START: the question reads it all itself, and takes the brain from it.
                _log($"reading ahead stopped: {ex.GetType().Name}");
                return;
            }
            finally
            {
                lock (_gate) { if (ReferenceEquals(_readingCts, readCts)) _readingCts = null; }
                readCts.Dispose();
            }
        }
    }

    /// <summary>
    /// The picture an ask is about; null when it has none. Set by a host that takes pictures across
    /// its link (Step 4); unset, every ask is text.
    /// </summary>
    public Func<AskRecord, byte[]?>? Images { get; set; }

    private byte[]? ImageOf(AskRecord ask)
    {
        try { return Images?.Invoke(ask); }
        catch { return null; }
    }

    // The worker's timing, with what only the queue knows; the model is the one the worker said answered, else
    // the one it named working on the ask.
    private static TurnTiming Merge(TurnTiming? worker, AskRecord ask, string? working, DateTimeOffset started, long loadWaitMs,
                                    long ttftMs, DateTimeOffset finished)
    {
        var w = worker ?? TurnTiming.None;
        var firstStart = ask.StartedAt ?? started;
        return w with
        {
            QueueMs = Ms(firstStart - ask.CreatedAt),
            LoadWaitMs = loadWaitMs,
            TtftMs = ttftMs,
            TotalMs = Ms(finished - ask.CreatedAt),
            ModelId = w.ModelId ?? working,
            Finish = w.Finish ?? "eos",
        };
    }

    private void Complete(AskRecord ask, string answer, TurnTiming timing, DateTimeOffset at)
    {
        var done = Save(ask.Id, r => r.IsFinal ? r : r with
        {
            State = AskState.Succeeded,
            Text = answer,
            Kind = null,
            Sentence = null,
            ModelId = timing.ModelId ?? r.ModelId,   // the brain that answered it (OPEN-GAPS E33)
            Timing = timing,
            UpdatedAt = at,
            FinishedAt = at,
        });
        Forget(ask.Id);
        if (done is not { State: AskState.Succeeded }) return;

        _log(timing.ToLogLine(ask.Id));
        if (_conversations is not null && !string.IsNullOrEmpty(ask.SessionId))
        {
            try
            {
                _conversations.Append(ask.CallerKey, ask.SessionId, "user", ask.Asked, ask.Id, ask.CreatedAt);
                _conversations.Append(ask.CallerKey, ask.SessionId, "assistant", answer, ask.Id, at);
            }
            catch (Exception ex) { _log("conversation not saved: " + ex.GetType().Name); }
        }
    }

    /// <summary>
    /// What an answer measured of the brain's speed here, said in readiness for any caller to read: a token of prompt read,
    /// and tokens written a second - only from a part long enough to measure.
    /// </summary>
    private void Measured(TurnTiming timing, TurnProgress? progress)
    {
        if (_readiness is not { } r) return;
        try
        {
            // THE TOKENS IT READ, NOT THE PROMPT'S LENGTH: what the brain already held cost it nothing.
            var read = progress is { ToRead: > 0 } p ? p.ToRead : timing.PromptTokens;
            if (read >= 8 && timing.PrefillMs > 0)
                r.Setting(ReadinessSettings.ReadMsPerToken, (timing.PrefillMs / read).ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (timing.OutputTokens >= 8 && timing.DecodeTokensPerSecond is { } tps)
                r.Setting(ReadinessSettings.WriteTokensPerSecond, tps.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture));
        }
        catch { /* a reading that will not be written costs the reading, never the answer */ }
    }

    private AskRecord? Finish(string id, AskState state, FailureKind? kind, string sentence, bool keepText, TurnTiming? timing = null)
    {
        var at = _clock.GetUtcNow();
        var done = Save(id, r => r.IsFinal ? r : r with
        {
            State = state,
            Kind = kind,
            Sentence = sentence,
            Text = keepText ? r.Text : string.Empty,
            // WHERE THE TIME WENT, ON AN ASK THAT FAILED TOO (2026-12-12): only an answer kept its timing, so a timeout said
            // nothing of how long the prompt was or how far the turn got.
            Timing = timing ?? r.Timing,
            UpdatedAt = at,
            FinishedAt = at,
        });
        if (timing is not null && done is { State: not AskState.Succeeded }) _log(timing.ToLogLine(id));
        Forget(id);
        return done;
    }

    private void Wait(Entry entry, AskState state, FailureKind kind, string sentence, string? needs, TimeSpan retryAfter)
    {
        Save(entry.Id, r => r.IsFinal ? r : r with
        {
            State = state, Kind = kind, Sentence = sentence, NeedsPermission = needs, UpdatedAt = _clock.GetUtcNow(),
        });
        Requeue(entry, retryAfter);
    }

    private void Requeue(Entry entry, TimeSpan after)
    {
        lock (_gate)
            if (_open.TryGetValue(entry.Id, out var e)) e.ResumeAt = _clock.GetUtcNow() + after;
        _signal.Release();
    }

    private void Forget(string id)
    {
        bool idle;
        lock (_gate)
        {
            _open.Remove(id);
            idle = _open.Count == 0 && (_runningId is null || _runningId == id);
        }
        if (idle) _signal.Release();
    }

    private AskRecord? Save(string id, Func<AskRecord, AskRecord> change)
    {
        var saved = _store.Update(id, change);
        if (saved is not null) Raise(saved);
        return saved;
    }

    private void Raise(AskRecord record)
    {
        try { Changed?.Invoke(this, WithProgress(record)); }
        catch { /* a reader that throws must not stop the answer */ }
    }

    private int PositionLocked(string id)
    {
        if (!_open.ContainsKey(id) || _runningId == id) return -1;
        var order = _open.Values
            .Where(e => e.Id != _runningId)
            .OrderBy(e => e.Lane)
            .ThenBy(e => e.CreatedAt)
            .Select(e => e.Id)
            .ToList();
        return order.IndexOf(id);
    }

    private void Purge(DateTimeOffset now)
    {
        _nextPurge = now.AddHours(24);
        try
        {
            var gone = _store.Purge(now - _limits.Retention);
            var idle = _conversations?.Purge(now.AddHours(-24)) ?? 0;
            if (gone + idle > 0) _log($"forgot {gone} finished ask(s) and {idle} idle conversation(s)");
        }
        catch (Exception ex) { _log("purge failed: " + ex.GetType().Name); }
    }

    private static long Ms(TimeSpan span) => (long)Math.Max(0, span.TotalMilliseconds);
}
