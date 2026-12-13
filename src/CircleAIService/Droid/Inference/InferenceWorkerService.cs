// InferenceWorkerService.cs
//
// THE MODEL LIVES HERE, IN ITS OWN PROCESS (":inference").
//
// One process used to hold the link, the downloads, the wake word and the model, so one
// native abort in MNN - or the low-memory killer choosing the biggest process on a
// 3.87 GB phone, which is always the one holding the model - ended every caller's
// question, the download in flight and the microphone at once, and left nothing alive to
// say why. Now only this process dies. The service sees the binder die, classifies it,
// keeps the question in its queue, and starts this again.
//
// IT DOES ONE THING: load the model it is told to and write the answer it is asked for,
// through the same InProcessBrainWorker the desktop exe uses. Choosing the model,
// verdicts, readiness and the queue all stay in the main process, which outlives this.

using Android.App;
using Android.Content;
using Android.OS;
using Android.Runtime;
using CircleAI.Assistant.Lifecycle;
using CircleAI.Assistant.Requests;
using CircleAI.Core.Models;
using CircleAI.Hosting;
using CircleAI.Inference;

namespace CircleAI.Service.Droid.Inference;

/// <summary>Hosts the model in the ":inference" process; driven by <see cref="WorkerConnection"/>.</summary>
[Service(Name = "ai.circle.InferenceWorkerService", Process = ":inference", Exported = false)]
public class InferenceWorkerService : global::Android.App.Service
{
    private const string Tag = "CircleAI.Worker";

    /// <summary>Builds the brain's options for a load. Set by ServiceApplication in this process.</summary>
    public static Func<WorkerLoadRequest, AIOptions>? OptionsFactory { get; set; }

    private static readonly object Gate = new();
    private static readonly long StartedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private static InProcessBrainWorker? _brain;
    private static WorkerLoadRequest? _loaded;
    private static Job? _job;
    private static Task? _releasing;   // the brain being let go off the binder thread (OpRelease); a load waits on it
    private static int _trim;

    private sealed class Job
    {
        private long _deadlineTicks;

        public required string Id { get; init; }

        // The ask's own, moved on by every word it writes (ServiceLimits.GenerationDeadline is a word's); past it by a
        // minute, the supervisor ends this process (OPEN-GAPS E33). Read by the heartbeat while the answer writes it.
        public DateTimeOffset Deadline
        {
            get => new(Interlocked.Read(ref _deadlineTicks), TimeSpan.Zero);
            set => Interlocked.Exchange(ref _deadlineTicks, value.UtcTicks);
        }

        public bool JustRead { get; init; }             // a head start: whatever real comes takes the brain from it
        public readonly System.Text.StringBuilder Text = new();
        public readonly CancellationTokenSource Cts = new();
        public readonly SemaphoreSlim News = new(0, int.MaxValue);
        public volatile bool Final;
        public TurnTiming? Timing;
        public Failure? Failure;

        // HOW FAR THE TURN HAS GOT (2026-12-12): handed to every poll, and progress, like a word, moves the deadline on.
        public volatile TurnProgress? Progress;

        // WHO STOPPED IT. The caller's cancel is a cancel; the turn's own deadline is a timeout, and a person was told
        // "Okay, I've stopped." for an answer nobody stopped.
        public volatile bool CancelledByCaller;
    }

    /// <inheritdoc />
    public override IBinder OnBind(Intent? intent) => new WorkerBinder();

    /// <inheritdoc />
    public override void OnTrimMemory([GeneratedEnum] TrimMemory level)
    {
        Volatile.Write(ref _trim, (int)level);
        base.OnTrimMemory(level);
    }

    /// <inheritdoc />
    public override void OnDestroy()
    {
        InProcessBrainWorker? brain;
        lock (Gate) { brain = _brain; _brain = null; _loaded = null; }
        if (brain is not null) _ = brain.DisposeAsync().AsTask();
        base.OnDestroy();
    }

    private sealed class WorkerBinder : Binder
    {
        protected override bool OnTransact(int code, Parcel? data, Parcel? reply, int flags)
        {
            if (data is null || code != WorkerWire.TransactCall) return base.OnTransact(code, data, reply, flags);
            data.EnforceInterface(WorkerWire.Descriptor);

            // OUR OWN APP ONLY. The service is not exported, so nobody else can bind it;
            // this says so again where the work is done.
            if (Binder.CallingUid != global::Android.OS.Process.MyUid()) return false;

            IReadOnlyDictionary<string, string> result;
            try { result = Handle(WorkerParcel.Read(data)); }
            catch (Exception ex)
            {
                global::Android.Util.Log.Warn(Tag, "call failed: " + ex.GetType().Name);
                result = new Dictionary<string, string> { [WorkerWire.Ok] = "0", [WorkerWire.Error] = ex.GetType().Name };
            }

            reply?.WriteNoException();
            if (reply is not null) WorkerParcel.Write(reply, result);
            return true;
        }
    }

    private static IReadOnlyDictionary<string, string> Handle(IReadOnlyDictionary<string, string> req)
    {
        req.TryGetValue(WorkerWire.Op, out var op);
        var res = new Dictionary<string, string>(StringComparer.Ordinal) { [WorkerWire.Ok] = "1" };
        switch (op)
        {
            case WorkerWire.OpHello:
                res[WorkerWire.Pid] = WorkerWire.I(global::Android.OS.Process.MyPid());
                res[WorkerWire.StartedMs] = WorkerWire.L(StartedMs);
                lock (Gate) if (_loaded is not null && _brain?.ModelId is not null) res[WorkerWire.Model] = _loaded.ModelId;
                return res;

            case WorkerWire.OpLoad:
                Load(req);
                return res;

            case WorkerWire.OpStatus:
                InProcessBrainWorker? b;
                lock (Gate) b = _brain;
                WorkerWire.PutStatus(res, b?.Status ?? BrainWorkerStatus.NotStarted(DateTimeOffset.UtcNow)
                                              with { ProcessId = global::Android.OS.Process.MyPid() });
                Heartbeat(res);
                return res;

            case WorkerWire.OpGenerate:
                return Generate(req, res);

            case WorkerWire.OpPoll:
                return Poll(req, res);

            case WorkerWire.OpCancel:
                lock (Gate)
                    if (_job is { } j && req.TryGetValue(WorkerWire.Job, out var id) && id == j.Id)
                    {
                        j.CancelledByCaller = true;
                        try { j.Cts.Cancel(); } catch (ObjectDisposedException) { }
                    }
                return res;

            case WorkerWire.OpRelease:
                // NEVER ON THE BINDER THREAD. ReleaseAsync waits on the one-answer semaphore and then frees the model
                // natively; blocking the binder thread on that parked it under a running or wedged answer, and the
                // service's Transact cannot be cancelled once begun. Let go on our own thread - the caller polls
                // OpStatus until the model is no longer Ready, the same start-and-poll shape a load uses.
                lock (Gate)
                {
                    var rb = _brain;
                    if (rb is not null && (_releasing is null || _releasing.IsCompleted))
                        _releasing = Task.Run(async () =>
                        {
                            try { await rb.ReleaseAsync(CancellationToken.None).ConfigureAwait(false); }
                            catch (Exception ex) { global::Android.Util.Log.Warn(Tag, "release failed: " + ex.GetType().Name); }
                        });
                }
                return res;

            default:
                res[WorkerWire.Ok] = "0";
                res[WorkerWire.Error] = "unknown op";
                return res;
        }
    }

    private static void Load(IReadOnlyDictionary<string, string> req)
    {
        CircleAI.Inference.Managed.Runtime.BrainHold.Open(System.IO.Path.Combine(CircleAI.Assistant.Device.AppPaths.Cache, "brain-hold"));
        // READ BACK BY THE PAIR OF WHAT WROTE IT (WorkerWire.GetLoad): the model and its store, the balance's shape
        // (Step 4: fewer working-memory bits and a shorter context under pressure), and whether the brain is loaded for
        // its index rather than to answer.
        var ask = WorkerWire.GetLoad(req);
        if (string.IsNullOrWhiteSpace(ask.Model) || string.IsNullOrWhiteSpace(ask.Directory))
            throw new ArgumentException("a load needs a model and a directory");

        var request = new WorkerLoadRequest(ask.Model!, ask.Directory!, ask.SkipHash, ask.Engine, ask.KvMode, ask.ContextShare, ask.ForItsIndex,
                                            ask.Drafts, ask.Seed);
        InProcessBrainWorker brain;
        InProcessBrainWorker? previous = null;
        lock (Gate)
        {
            // A DIFFERENT SHAPE IS A DIFFERENT BRAIN, built again between turns - and one loaded for its index is not
            // the one that answers (WorkerWire.SameBrain).
            if (_brain is not null && _loaded is { } held && WorkerWire.SameBrain(
                    new WorkerLoadAsk(held.ModelId, held.ModelDirectory, held.SkipLoadHash, held.Engine, held.KvMode, held.ContextShare, held.ForItsIndex,
                                      held.Drafts, held.Seed), ask))
            {
                brain = _brain;
            }
            else
            {
                previous = _brain;
                InProcessBrainWorker? created = null;
                created = new InProcessBrainWorker(ct => StartAsync(request, step => created?.ReportStep(step),
                                                                    answering => created?.ReportAnswering(answering), ct),
                                                   log: line => global::Android.Util.Log.Info(Tag, line));
                brain = _brain = created;
                _loaded = request;
            }
        }

        // NEVER ON THE BINDER THREAD. A load is 13-23 s on the P30; the caller polls.
        _ = Task.Run(async () =>
        {
            // A BRAIN BEING LET GO FINISHES FIRST. OpRelease now frees the model on its own thread, and two brains'
            // worth of memory does not fit this phone, so the next load waits for an outstanding release to complete.
            Task? releasing;
            lock (Gate) releasing = _releasing;
            if (releasing is not null) { try { await releasing.ConfigureAwait(false); } catch { /* its own line said why */ } }

            if (previous is not null)
            {
                await previous.DisposeAsync().ConfigureAwait(false);
                // THE BRAIN LET GO IS GIVEN BACK BEFORE THE NEXT IS BUILT: its working memory and buffers are dead
                // objects in this process's heap until a collection, and two brains' worth does not fit this phone.
                try { CircleAI.Inference.Managed.Runtime.MemoryNow.GiveBack(); }
                catch (Exception ex) { global::Android.Util.Log.Warn(Tag, "the brain let go was not collected: " + ex.GetType().Name); }
            }
            try { await brain.EnsureReadyAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) { global::Android.Util.Log.Warn(Tag, "load failed: " + ex.GetType().Name); }
        });
    }

    private static async Task<InProcessBrain> StartAsync(WorkerLoadRequest request, Action<LoadStep> step,
                                                         Action<AnsweringBrain> answering, CancellationToken ct)
    {
        var factory = OptionsFactory ?? throw new InvalidOperationException("the inference process has no options");
        // A DEVELOPER'S CHECK OF DRAFTING (SoakReceiver "engine" --ei drafts, --ei seed) builds this brain with its MTP head
        // drafting and samples its turns with one seed; every other load sets both back to plain, so neither outlives it.
        CircleAI.Inference.Managed.ManagedChatGenerator.DraftsForTest = request.Drafts;
        CircleAI.Inference.Managed.ManagedChatGenerator.SeedForTest = request.Seed;
        var options = factory(request);
        options.ModelId = request.ModelId;
        options.Engine = request.Engine;
        options.KvMode = request.KvMode;              // the balance's working memory (Step 4)
        options.ContextShare = request.ContextShare;  // and its share of the context
        // A BRAIN LOADED FOR ITS INDEX ANSWERS NOBODY (BrainInWaiting): it is built, and its engine's idle clock does the
        // rest. No first prefill and no tools read ahead - for a model read from flash that is minutes of reading.
        options.WarmOnStart = CircleAI.Inference.BrainInWaiting.WarmsOnStart(request.ForItsIndex, options.WarmOnStart);
        options.LoadStepChanged = step; // the status says "Warming" while the first prefill runs (OPEN-GAPS A14)
        options.Answering = answering;  // and which brain answers each ask, a specialist included (OPEN-GAPS E33)

        var registry = new ModelRegistryService();
        var loader = new BundleModelLoader(request.ModelDirectory, registry);
        var service = new AIService(
            options,
            modelLoader:      loader,
            generatorFactory: null,
            // A PICTURE TO THE PAIR THAT SEES HERE (OPEN-GAPS E32): an installed C# brain and its
            // tower before the catalogue's vision pick; everything else as the catalogue says.
            modelSelector:    new SeeingSelector(DeviceAwareModelSelector.Preferring(null, registry), registry, loader),
            modelRegistry:    registry);
        await service.StartAsync(ct).ConfigureAwait(false);
        return new InProcessBrain(service, request.ModelId);
    }

    private static IReadOnlyDictionary<string, string> Generate(IReadOnlyDictionary<string, string> req, Dictionary<string, string> res)
    {
        var deadlineMs = WorkerWire.Long(req, WorkerWire.DeadlineMs);
        var deadline = deadlineMs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(deadlineMs) : DateTimeOffset.UtcNow.AddMinutes(2);
        InProcessBrainWorker? brain;
        Job job;

        // A HEAD START NEVER STANDS IN AN ANSWER'S WAY: it stops at the next token, and what it read stays
        // read. NOR DOES AN ANSWER THAT WAS STOPPED: they carried on after a pause, and the question they
        // meant is coming in behind it, a token before the brain has let go.
        Job? ending;
        lock (Gate) ending = _job;
        if (ending is not null
            && BrainSlot.Next(jobPresent: true, jobFinished: ending.Final, headStart: ending.JustRead,
                              toldToStop: ending.Cts.IsCancellationRequested) == BrainSlotMove.StepAsideThenAdmit)
        {
            ending.CancelledByCaller = true;   // superseded, not out of time
            ending.Cts.Cancel();
            SpinWait.SpinUntil(() => ending.Final, TimeSpan.FromSeconds(1));
        }

        lock (Gate)
        {
            brain = _brain;
            if (brain is null || brain.Status.Phase != BrainPhase.Ready)
            {
                res[WorkerWire.Ok] = "0";
                WorkerWire.PutFailure(res, new Failure(FailureKind.Unknown, Certainty.Certain, WorkPhase.Prefill,
                    _loaded?.ModelId, "not-ready", "the model is not loaded in the worker", DateTimeOffset.UtcNow));
                return res;
            }
            if (BrainSlot.Next(jobPresent: _job is not null, jobFinished: _job?.Final ?? true,
                               headStart: _job?.JustRead ?? false, toldToStop: _job?.Cts.IsCancellationRequested ?? false)
                != BrainSlotMove.Admit)
            {
                res[WorkerWire.Ok] = "0";
                WorkerWire.PutFailure(res, new Failure(FailureKind.Rejected, Certainty.Certain, WorkPhase.Prefill,
                    _loaded?.ModelId, "busy", "an answer is already being written", DateTimeOffset.UtcNow));
                return res;
            }
            job = _job = new Job
            {
                Id = req.TryGetValue(WorkerWire.Job, out var id) && id.Length > 0 ? id : Guid.NewGuid().ToString("N"),
                Deadline = deadline,
                JustRead = WorkerWire.Flag(req, WorkerWire.JustRead),
            };
        }

        req.TryGetValue(WorkerWire.Retrieval, out var retrieval);
        var (effort, thinkingBudget, plain) = WorkerWire.GetJobSettings(req);
        var brainJob = new BrainJob(
            AskId: job.Id,
            Messages: WorkerWire.GetMessages(req),
            RetrievalQuery: retrieval,
            MaxTokens: Math.Max(1, WorkerWire.Int(req, WorkerWire.MaxTokens, 512)),
            Spoken: WorkerWire.Flag(req, WorkerWire.Spoken),
            Deadline: deadline,
            Effort: effort,
            ThinkingBudget: thinkingBudget,
            Plain: plain,
            Tools: WorkerWire.GetTools(req),
            JustRead: WorkerWire.Flag(req, WorkerWire.JustRead),
            Conversation: req.TryGetValue(WorkerWire.Conversation, out var talk) && talk.Length > 0 ? talk : null,
            Until: WorkerWire.GetUntil(req),
            WriteCost: WorkerWire.GetWriteCost(req));

        // EACH STEP OF PROGRESS MOVES THE DEADLINE ON by as long as the answer had when it began (2026-12-12): a word, and
        // now a token read, a phase begun, a tool run - never past the answer's end. The supervisor ends this process a
        // minute past it, and a watch reading its prompt for minutes was, by that rule, a call that would not stop.
        var perStep = deadline - DateTimeOffset.UtcNow;
        _ = Task.Run(async () =>
        {
            try
            {
                await foreach (var chunk in brain.GenerateAsync(brainJob, job.Cts.Token).ConfigureAwait(false))
                {
                    lock (job.Text) job.Text.Append(chunk.Text);
                    if (chunk.Progress is { } progress) job.Progress = progress;
                    if ((chunk.Text.Length > 0 || chunk.Progress is not null) && perStep > TimeSpan.Zero)
                    {
                        var next = DateTimeOffset.UtcNow + perStep;
                        job.Deadline = brainJob.Until is { } end && end < next ? end : next;
                    }
                    if (chunk.Final) job.Timing = chunk.Timing;
                    job.News.Release();
                }
            }
            catch (BrainWorkerException ex)
            {
                job.Failure = ex.Failure;

                // WHAT WENT WRONG, NOT ONLY ITS TYPE (S1): the failure carries the exception's type and a
                // sentence for the person, and on the P30 on 2026-11-02 that hid why the eyes model failed
                // every picture ("InvalidOperationException; an error in Circle AI's own code").
                var cause = ex.InnerException ?? ex;
                global::Android.Util.Log.Warn(Tag, $"answer failed ({ex.Failure.Kind}): {cause.GetType().Name}: {cause.Message}");
            }
            catch (System.OperationCanceledException)
            {
                // CANCELLED ONLY WHEN SOMEBODY CANCELLED IT (2026-12-12). Stopped by its own deadline it timed out, and the
                // service read "cancelled" as the person's own stop: "Okay, I've stopped." for an answer nobody stopped.
                job.Failure = job.CancelledByCaller
                    ? new Failure(FailureKind.Cancelled, Certainty.Certain, WorkPhase.Decode, brain.ModelId,
                        "cancelled", "the answer was cancelled", DateTimeOffset.UtcNow)
                    : new Failure(FailureKind.TimedOut, Certainty.Certain, job.Progress?.Phase == TurnProgress.Writing ? WorkPhase.Decode : WorkPhase.Prefill,
                        brain.ModelId, "deadline", "the answer ran out of time" + (job.Progress is { } p ? " (" + p + ")" : string.Empty), DateTimeOffset.UtcNow);
            }
            catch (Exception ex) { job.Failure = InProcessBrainWorker.Classify(ex, WorkPhase.Decode, brain.ModelId, DateTimeOffset.UtcNow); }
            finally
            {
                job.Final = true;
                job.News.Release();
            }
        });

        res[WorkerWire.Job] = job.Id;
        return res;
    }

    private static IReadOnlyDictionary<string, string> Poll(IReadOnlyDictionary<string, string> req, Dictionary<string, string> res)
    {
        Job? job;
        InProcessBrainWorker? brain;
        lock (Gate) { job = _job; brain = _brain; }
        if (job is null || !req.TryGetValue(WorkerWire.Job, out var id) || id != job.Id)
        {
            res[WorkerWire.Ok] = "0";
            res[WorkerWire.Error] = "unknown job";
            return res;
        }

        var since = Math.Max(0, WorkerWire.Int(req, WorkerWire.Since));
        var wait = Math.Clamp(WorkerWire.Int(req, WorkerWire.WaitMs), 0, 250);

        // WAIT A MOMENT FOR NEWS, server side, so a poll is an answer rather than a spin.
        int length;
        lock (job.Text) length = job.Text.Length;
        if (!job.Final && length <= since && wait > 0) job.News.Wait(wait);

        string text;
        lock (job.Text)
        {
            var all = job.Text.ToString();
            text = since < all.Length ? all[since..] : string.Empty;
            length = all.Length;
        }

        res[WorkerWire.Text] = text;
        res[WorkerWire.Length] = WorkerWire.I(length);
        WorkerWire.PutAnswering(res, brain?.Answering);   // which brain is answering, once its slot is chosen (OPEN-GAPS E33)
        WorkerWire.PutProgress(res, job.Progress);         // and how far it has got (2026-12-12)
        res[WorkerWire.Final] = job.Final ? "1" : "0";
        if (job.Final && job.Timing is { } t) WorkerWire.PutTiming(res, t);
        if (job.Final && job.Failure is { } f) WorkerWire.PutFailure(res, f);
        return res;
    }

    // WHAT THE SUPERVISOR NEEDS TO JUDGE A DEATH LATER: this process's size, the phone's
    // free memory, and the last trim level Android sent here - AND WHAT IT IS SPENDING ON AN ASK
    // (OPEN-GAPS E33): its own CPU time, which tells a working prefill from a hung call; the ask
    // still being answered, how far past its deadline, and the brain answering it.
    private static void Heartbeat(Dictionary<string, string> res)
    {
        res[WorkerWire.RssKb] = WorkerWire.L(ProcKb("/proc/self/status", "VmRSS:"));
        res[WorkerWire.MemAvailKb] = WorkerWire.L(ProcKb("/proc/meminfo", "MemAvailable:"));
        res[WorkerWire.MemTotalKb] = WorkerWire.L(ProcKb("/proc/meminfo", "MemTotal:"));
        res[WorkerWire.Trim] = WorkerWire.I(Volatile.Read(ref _trim));
        res[WorkerWire.CpuMs] = WorkerWire.L(ProcessCpu.OfThisProcess());

        Job? job;
        InProcessBrainWorker? brain;
        lock (Gate) { job = _job; brain = _brain; }
        if (job is not { Final: false }) return;
        res[WorkerWire.Job] = job.Id;
        var late = DateTimeOffset.UtcNow - job.Deadline;
        if (late > TimeSpan.Zero) res[WorkerWire.OverdueMs] = WorkerWire.L((long)late.TotalMilliseconds);
        WorkerWire.PutAnswering(res, brain?.Answering);
    }

    internal static long ProcKb(string file, string key)
    {
        try
        {
            foreach (var line in File.ReadLines(file))
            {
                if (!line.StartsWith(key, StringComparison.Ordinal)) continue;
                var digits = new string(line.AsSpan(key.Length).ToArray().Where(char.IsDigit).ToArray());
                return long.TryParse(digits, out var kb) ? kb : 0;
            }
        }
        catch { /* not readable here */ }
        return 0;
    }
}

/// <summary>A flat string map in a Parcel - the one format both ends of the worker binder use.</summary>
internal static class WorkerParcel
{
    public static IReadOnlyDictionary<string, string> Read(Parcel parcel)
    {
        var count = parcel.ReadInt();
        var map = new Dictionary<string, string>(Math.Max(0, count), StringComparer.Ordinal);
        for (var i = 0; i < count; i++)
        {
            var key = parcel.ReadString();
            var value = parcel.ReadString();
            if (key is not null) map[key] = value ?? string.Empty;
        }
        return map;
    }

    public static void Write(Parcel parcel, IReadOnlyDictionary<string, string> map)
    {
        parcel.WriteInt(map.Count);
        foreach (var (key, value) in map)
        {
            parcel.WriteString(key);
            parcel.WriteString(value);
        }
    }
}
