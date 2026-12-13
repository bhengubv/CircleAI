// WorkerConnection.cs
//
// THE MAIN PROCESS'S HANDLE ON THE INFERENCE PROCESS.
//
// Binds InferenceWorkerService, watches the binder for death, and turns the worker's
// polled protocol into awaitable calls. Every transaction runs off the main thread, and
// a dead binder becomes WorkerDiedException carrying what the worker was doing at that
// moment - which is the evidence InferenceSupervisor classifies.

using System.Runtime.CompilerServices;
using Android.Content;
using Android.OS;
using CircleAI.Assistant.Lifecycle;
using CircleAI.Assistant.Requests;

namespace CircleAI.Service.Droid.Inference;

/// <summary>A binding to the ":inference" process.</summary>
public sealed class WorkerConnection : IAsyncDisposable
{
    private const string Tag = "CircleAI.Supervisor";
    private static readonly TimeSpan ConnectWait = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ReleaseWait = TimeSpan.FromSeconds(20);

    private readonly Context _context;
    private readonly Action<string> _log;
    private readonly Type _workerService;
    private readonly object _gate = new();
    private Connection? _connection;
    private IBinder? _binder;
    private TaskCompletionSource<IBinder>? _connecting;
    private int? _pid;
    private WorkPhase _phase = WorkPhase.None;
    private string? _model;
    private string? _ask;
    private AnsweringBrain? _working;
    private bool _disposed;

    /// <summary>A connection over this app's context to a worker process (the floor's by default).</summary>
    /// <param name="context">The app context to bind from.</param>
    /// <param name="log">Where a text-free line goes.</param>
    /// <param name="workerService">The worker service type to bind - which process it runs in; the floor's (<see cref="InferenceWorkerService"/>) when null.</param>
    public WorkerConnection(Context context, Action<string>? log = null, Type? workerService = null)
    {
        _context = context.ApplicationContext ?? context;
        _log = log ?? (line => global::Android.Util.Log.Info(Tag, line));
        _workerService = workerService ?? typeof(InferenceWorkerService);
    }

    /// <summary>The worker's process id, while bound.</summary>
    public int? Pid { get { lock (_gate) return _pid; } }

    /// <summary>Whether a live binder is held.</summary>
    public bool IsConnected { get { lock (_gate) return _binder is { } b && b.IsBinderAlive; } }

    /// <summary>
    /// The brain answering the latest ask, as the worker said once its slot was chosen - the main
    /// brain, or a specialist beside it (OPEN-GAPS E33); null until it said.
    /// </summary>
    public AnsweringBrain? Working { get { lock (_gate) return _working; } }

    /// <summary>
    /// The worker named the brain answering the ask in flight, or named another (OPEN-GAPS E33). Raised
    /// on the poll that carried it; handlers must not throw or block.
    /// </summary>
    public event EventHandler<AnsweringBrain>? WorkingChanged;

    /// <summary>The worker process died.</summary>
    public event EventHandler<WorkerDeath>? Died;

    /// <summary>Bind (or reuse the binding) and say hello.</summary>
    public async Task<WorkerHello> ConnectAsync(CancellationToken ct)
    {
        IBinder binder;
        Task<IBinder>? waiting = null;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_binder is { IsBinderAlive: true } live) binder = live;
            else
            {
                binder = null!;
                if (_connecting is null)
                {
                    _connecting = new TaskCompletionSource<IBinder>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _connection = new Connection(this);
                    var intent = new Intent(_context, _workerService);
                    // THE DEEP SLOT IS THE SACRIFICIAL ONE: it binds BIND_WAIVE_PRIORITY so the low-memory
                    // killer reaps it first (oom_score_adj 925) and leaves the floor + service (BIND_IMPORTANT,
                    // ~100) standing; the deep reloads and resumes. A gentler "service band" adj would be nicer,
                    // but an app cannot write its own /proc/self/oom_score_adj (SELinux denies it), so this bind
                    // flag is the only lever Android gives and WAIVE_PRIORITY's cached band is its lowest.
                    var flags = _workerService == typeof(DeepInferenceWorkerService)
                        ? Bind.AutoCreate | Bind.WaivePriority
                        : Bind.AutoCreate | Bind.Important;
                    if (!_context.BindService(intent, _connection, flags))
                    {
                        _connecting = null;
                        throw new WorkerDiedException(Death(WorkPhase.Startup));
                    }
                }
                waiting = _connecting.Task;
            }
        }

        if (waiting is not null)
        {
            try { binder = await waiting.WaitAsync(ConnectWait, ct).ConfigureAwait(false); }
            catch (TimeoutException) { throw new WorkerDiedException(Death(WorkPhase.Startup)); }
        }

        var hello = await CallAsync(new() { [WorkerWire.Op] = WorkerWire.OpHello }, WorkPhase.Startup, ct).ConfigureAwait(false);
        var pid = WorkerWire.Int(hello, WorkerWire.Pid);
        lock (_gate) _pid = pid > 0 ? pid : _pid;
        hello.TryGetValue(WorkerWire.Model, out var model);
        return new WorkerHello(pid, WorkerWire.Long(hello, WorkerWire.StartedMs), model);
    }

    /// <summary>Load a model; completes when it is ready.</summary>
    public async Task LoadAsync(WorkerLoadRequest request, IProgress<LoadStep>? step, CancellationToken ct)
    {
        await ConnectAsync(ct).ConfigureAwait(false);
        lock (_gate) { _phase = WorkPhase.Load; _model = request.ModelId; }

        // WRITTEN BY THE ONE PLACE THAT DECIDES THE KEYS (WorkerWire.PutLoad), which the worker's side reads back with
        // its pair - and a test on any machine round-trips both.
        var map = new Dictionary<string, string>();
        WorkerWire.PutLoad(map, new WorkerLoadAsk(request.ModelId, request.ModelDirectory, request.SkipLoadHash, request.Engine,
            request.KvMode, request.ContextShare, request.ForItsIndex, request.Drafts, request.Seed));
        Check(await CallAsync(map, WorkPhase.Load, ct).ConfigureAwait(false), WorkPhase.Load);

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var status = WorkerWire.GetStatus(
                await CallAsync(new() { [WorkerWire.Op] = WorkerWire.OpStatus }, WorkPhase.Load, ct).ConfigureAwait(false),
                DateTimeOffset.UtcNow);

            if (status.Phase == BrainPhase.Ready && status.ModelId == request.ModelId)
            {
                lock (_gate) _phase = WorkPhase.Idle;
                return;
            }
            if (status.Phase is BrainPhase.Failed or BrainPhase.NoModel && status.LastFailure is { } failure)
            {
                lock (_gate) _phase = WorkPhase.None;
                throw new BrainWorkerException(failure);
            }

            step?.Report(status.Step == LoadStep.None ? LoadStep.LoadingWeights : status.Step);
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Write one answer, piece by piece.</summary>
    public async IAsyncEnumerable<BrainChunk> GenerateAsync(BrainJob job, [EnumeratorCancellation] CancellationToken ct)
    {
        lock (_gate) { _phase = WorkPhase.Prefill; _ask = job.AskId; _working = null; }
        var start = new Dictionary<string, string>
        {
            [WorkerWire.Op] = WorkerWire.OpGenerate,
            [WorkerWire.Job] = job.AskId,
            [WorkerWire.MaxTokens] = WorkerWire.I(job.MaxTokens),
            [WorkerWire.Spoken] = job.Spoken ? "1" : "0",
            [WorkerWire.DeadlineMs] = WorkerWire.L(job.Deadline.ToUnixTimeMilliseconds()),
        };
        if (job.RetrievalQuery is not null) start[WorkerWire.Retrieval] = job.RetrievalQuery;
        WorkerWire.PutJobSettings(start, job);

        // A PICTURE GOES AS A FILE, NOT THROUGH THE MAP (Step 4): both processes are this app and
        // share its cache, and a photo would be most of the transaction's megabyte.
        var spilled = new List<string>();
        WorkerWire.PutMessages(start, job.Messages, spill: image =>
        {
            var path = Spill(job.AskId, spilled.Count, image);
            spilled.Add(path);
            return path;
        });
        try
        {
            Check(await CallAsync(start, WorkPhase.Prefill, ct).ConfigureAwait(false), WorkPhase.Prefill);
        }
        finally
        {
            // THE FILE WAS ONLY EVER A WAY ACROSS: the worker reads the messages before it answers
            // the start, so by now it has the picture or never will.
            foreach (var path in spilled)
            {
                try { File.Delete(path); }
                catch { /* the cache is the system's to clear */ }
            }
        }

        var since = 0;
        TurnProgress? told = null;
        try
        {
            while (true)
            {
                if (ct.IsCancellationRequested)
                {
                    try { await CallAsync(new() { [WorkerWire.Op] = WorkerWire.OpCancel, [WorkerWire.Job] = job.AskId },
                                          WorkPhase.Decode, CancellationToken.None).ConfigureAwait(false); }
                    catch { /* it may already be gone */ }
                    ct.ThrowIfCancellationRequested();
                }

                var poll = await CallAsync(new()
                {
                    [WorkerWire.Op] = WorkerWire.OpPoll,
                    [WorkerWire.Job] = job.AskId,
                    [WorkerWire.Since] = WorkerWire.I(since),
                    [WorkerWire.WaitMs] = "250",
                }, since == 0 ? WorkPhase.Prefill : WorkPhase.Decode, CancellationToken.None).ConfigureAwait(false);
                if (WorkerWire.GetAnswering(poll) is { } working) Name(working);
                Check(poll, WorkPhase.Decode);

                // HOW FAR THE TURN HAS GOT, HANDED ON WHEN IT HAS GOT FURTHER (2026-12-12): the coordinator's deadline counts
                // it as progress, and the ask's row says where it is.
                if (WorkerWire.GetProgress(poll) is { } progress && progress.Beyond(told))
                {
                    told = progress;
                    yield return new BrainChunk(string.Empty, Progress: progress);
                }

                poll.TryGetValue(WorkerWire.Text, out var text);
                if (!string.IsNullOrEmpty(text))
                {
                    since += text.Length;
                    lock (_gate) _phase = WorkPhase.Decode;
                    yield return new BrainChunk(text);
                }

                if (WorkerWire.Flag(poll, WorkerWire.Final))
                {
                    if (WorkerWire.GetFailure(poll) is { } failure)
                    {
                        // A TURN STOPPED IS STOPPED, AND WHO STOPPED IT IS THE COORDINATOR'S TO SAY (2026-12-12). A worker
                        // that ran out its own deadline - or an older one that called that a cancel - raced the
                        // coordinator's timer, and the ask was failed "Okay, I've stopped." with nobody having stopped it.
                        if (failure.Kind is FailureKind.Cancelled or FailureKind.TimedOut)
                        {
                            ct.ThrowIfCancellationRequested();
                            throw new System.OperationCanceledException("the worker stopped the answer at its own deadline");
                        }
                        throw new BrainWorkerException(failure);
                    }
                    yield return new BrainChunk(string.Empty, Final: true, Timing: WorkerWire.GetTiming(poll));
                    yield break;
                }
            }
        }
        finally
        {
            lock (_gate) { _phase = WorkPhase.Idle; _ask = null; }
        }
    }

    /// <summary>Let the model go. Returns once the worker has freed it, or the wait runs out.</summary>
    public async Task ReleaseAsync(CancellationToken ct)
    {
        if (!IsConnected) return;
        await CallAsync(new() { [WorkerWire.Op] = WorkerWire.OpRelease }, WorkPhase.Idle, ct).ConfigureAwait(false);

        // THE WORKER LETS GO ON ITS OWN THREAD (InferenceWorkerService OpRelease), not the binder thread it was asked
        // on. Poll until the model is no longer resident, so this keeps its old meaning - returning once the brain is
        // released - with no binder thread parked on the native teardown. Bounded: a teardown that outruns the wait
        // finishes on its own, and a wedged answer is the supervisor's process to end.
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(ReleaseWait);
        try
        {
            while (true)
            {
                var status = WorkerWire.GetStatus(
                    await CallAsync(new() { [WorkerWire.Op] = WorkerWire.OpStatus }, WorkPhase.Idle, budget.Token).ConfigureAwait(false),
                    DateTimeOffset.UtcNow);
                if (status.Phase != BrainPhase.Ready) break;
                await Task.Delay(100, budget.Token).ConfigureAwait(false);
            }
        }
        catch (System.OperationCanceledException) when (!ct.IsCancellationRequested) { /* teardown outran the wait */ }
        lock (_gate) _model = null;
    }

    /// <summary>The worker's size and the phone's memory, or null when it is not reachable.</summary>
    public async Task<WorkerHeartbeat?> HeartbeatAsync(CancellationToken ct)
    {
        if (!IsConnected) return null;
        var map = await CallAsync(new() { [WorkerWire.Op] = WorkerWire.OpStatus }, WorkPhase.Idle, ct).ConfigureAwait(false);
        var status = WorkerWire.GetStatus(map, DateTimeOffset.UtcNow);
        return new WorkerHeartbeat(
            WorkerWire.Int(map, WorkerWire.Pid), WorkerWire.Long(map, WorkerWire.RssKb),
            WorkerWire.Long(map, WorkerWire.MemAvailKb), WorkerWire.Long(map, WorkerWire.MemTotalKb),
            WorkerWire.Int(map, WorkerWire.Trim), status.Phase, status.ModelId, DateTimeOffset.UtcNow,
            CpuMs: WorkerWire.Long(map, WorkerWire.CpuMs, -1),
            Job: map.TryGetValue(WorkerWire.Job, out var job) && job.Length > 0 ? job : null,
            OverdueMs: WorkerWire.Long(map, WorkerWire.OverdueMs),
            Working: WorkerWire.GetAnswering(map));
    }

    /// <summary>End the worker process (it is ours; the same uid may kill it).</summary>
    public void Kill()
    {
        int? pid;
        lock (_gate) pid = _pid;
        if (pid is { } p and > 0)
        {
            _log($"ending the inference process {p}");
            global::Android.OS.Process.KillProcess(p);
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Connection? connection;
        lock (_gate)
        {
            if (_disposed) return ValueTask.CompletedTask;
            _disposed = true;
            connection = _connection;
            _connection = null;
            _binder = null;
        }
        if (connection is not null)
        {
            try { _context.UnbindService(connection); } catch { /* already unbound */ }
        }
        return ValueTask.CompletedTask;
    }

    // ── plumbing ─────────────────────────────────────────────────────────────

    // An ask's picture, written where the inference process can read it: this app's cache, one file
    // per picture of the ask, replaced if the ask runs again and deleted once the worker has read it.
    private string Spill(string askId, int index, byte[] image)
    {
        var dir = Path.Combine(_context.CacheDir?.AbsolutePath ?? Path.GetTempPath(), "worker-images");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, string.Concat(askId.Split(Path.GetInvalidFileNameChars())) + "-" + index + ".img");
        File.WriteAllBytes(path, image);
        return path;
    }

    private static void Check(IReadOnlyDictionary<string, string> reply, WorkPhase phase)
    {
        if (reply.TryGetValue(WorkerWire.Ok, out var ok) && ok == "1") return;
        var failure = WorkerWire.GetFailure(reply) ?? new Failure(FailureKind.ManagedError, Certainty.Certain, phase, null,
            "worker-error", reply.TryGetValue(WorkerWire.Error, out var e) ? e : "the worker refused", DateTimeOffset.UtcNow);
        throw new BrainWorkerException(failure);
    }

    private Task<IReadOnlyDictionary<string, string>> CallAsync(
        Dictionary<string, string> request, WorkPhase phase, CancellationToken ct) => Task.Run(() =>
    {
        IBinder? binder;
        lock (_gate) binder = _binder;
        if (binder is null || !binder.IsBinderAlive) throw new WorkerDiedException(Death(phase));

        // GIVEN BACK, NEVER DISPOSED (OPEN-GAPS E35). A parcel comes from Android's pool and goes back
        // to it on Recycle - and a call on another thread that takes the same parcel from the pool is
        // handed the same C# peer. Disposed here after Recycle (it was `using`), that peer died under the
        // other call: on the P30 on 2026-11-04 an engine check's load failed at Parcel.Recycle(), with
        // ObjectDisposedException, while the supervisor's own calls ran beside it. The link client
        // (CircleAiLinkClient) recycles without disposing too.
        var data = Parcel.Obtain();
        var reply = Parcel.Obtain();
        try
        {
            data.WriteInterfaceToken(WorkerWire.Descriptor);
            WorkerParcel.Write(data, request);
            if (!binder.Transact(WorkerWire.TransactCall, data, reply, 0))
                throw new WorkerDiedException(Death(phase));
            reply.ReadException();
            return WorkerParcel.Read(reply);
        }
        catch (DeadObjectException)
        {
            throw new WorkerDiedException(Death(phase));
        }
        finally
        {
            data.Recycle();
            reply.Recycle();
        }
    }, ct);

    // The brain the worker named for the ask in flight: kept for a death, and said on when it is new.
    private void Name(AnsweringBrain working)
    {
        lock (_gate)
        {
            if (working == _working) return;
            _working = working;
        }
        try { WorkingChanged?.Invoke(this, working); } catch { /* a reader must not break the answer */ }
    }

    // What the worker was doing as it died - and, inside an ask, which brain was answering it.
    private WorkerDeath Death(WorkPhase fallback)
    {
        lock (_gate)
            return new WorkerDeath(_pid, _phase == WorkPhase.None ? fallback : _phase, _model, _ask, DateTimeOffset.UtcNow,
                                   _ask is null ? null : _working);
    }

    private void OnConnected(IBinder binder)
    {
        TaskCompletionSource<IBinder>? waiting;
        lock (_gate) { _binder = binder; waiting = _connecting; _connecting = null; }
        try { binder.LinkToDeath(new DeathWatch(this), 0); }
        catch (RemoteException) { /* already dead; the next call says so */ }
        waiting?.TrySetResult(binder);
    }

    private void OnDied()
    {
        WorkerDeath death;
        lock (_gate)
        {
            // ONCE PER DEATH. The binder's death notice and the connection's
            // disconnect both arrive for the same event.
            if (_binder is null) return;
            death = new WorkerDeath(_pid, _phase, _model, _ask, DateTimeOffset.UtcNow, _ask is null ? null : _working);
            _binder = null;
            _phase = WorkPhase.None;
        }
        _log($"the inference process died (pid {death.Pid}, while {death.Phase})");
        try { Died?.Invoke(this, death); } catch { /* the supervisor must not throw here */ }
    }

    private sealed class Connection(WorkerConnection owner) : Java.Lang.Object, IServiceConnection
    {
        public void OnServiceConnected(ComponentName? name, IBinder? service)
        {
            if (service is not null) owner.OnConnected(service);
        }

        public void OnServiceDisconnected(ComponentName? name) => owner.OnDied();
    }

    private sealed class DeathWatch(WorkerConnection owner) : Java.Lang.Object, IBinderDeathRecipient
    {
        public void BinderDied() => owner.OnDied();
    }
}
