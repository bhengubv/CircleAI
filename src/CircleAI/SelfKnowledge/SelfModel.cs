// SelfModel.cs
//
// WHAT CIRCLE AI KNOWS ABOUT ITSELF, KEPT WHERE IT WILL STILL BE TOMORROW.
//
// THE LONG-TERM MEMORY WAS BUILT AND IS USED FOR ONE HALF OF ITS JOB. MemoryService -
// atoms, subjects, recall, supersede, wear - is wired into the service and holds what
// a PERSON asked it to remember. It has never held anything the service learned about
// ITSELF. Every fact the device discovers about its own running - what a model cost,
// how fast it answered, whether it survived the load, which engine actually loaded
// here - is computed, used once, and thrown away, so the next launch starts from the
// same shipped assumptions as the first.
//
// That is the whole of why the selector answers "the best model when we released it".
// Not because the rule is wrong, but because the only inputs it has are the ones that
// shipped: a QualityRank written when the entry was written, identical on every phone
// on earth, and a declared MinRamGb nobody has checked against this handset.
//
// WHAT THIS IS NOT. It is NOT a second capability model. capabilities.json is the
// honest manifest of what this BUILD can do, it is kept current deliberately, and the
// standing decision is explicit that nothing should be built on top of it. This
// answers a different question that nothing has ever answered: not "what can this
// software do" but "what has THIS DEVICE observed about itself". A manifest cannot
// know that the 4B got the service killed here; only the phone that was killed knows.
//
// ONE STORE, TWO SUBJECTS. The facts live in the same MemoryService the person's
// memories live in, under the "self:" prefix (SelfSubjects), because a second store
// is a second thing to back up, migrate, sync and get out of step. Recall for a
// person's question must never surface "Qwen3.5-2B peaked at 1.4 GB", which is what
// the prefix is for.
//
// WRITE THROUGH, READ FROM MEMORY. The selector's question is synchronous and happens
// on the path to answering somebody, so it cannot wait on SQLite; the atoms are read
// once at start into a dictionary and every write updates both. A write that fails is
// logged and the in-process answer still stands - a measurement lost to a locked file
// is better than an answer delayed behind one.

using CircleAI.Memory;

namespace CircleAI.SelfKnowledge;

/// <summary>Circle AI's memory of itself: what this device has learned by running.</summary>
public sealed class SelfModel
{
    private readonly IMemoryService _memory;
    private readonly Action<string>? _say;
    private readonly Dictionary<string, ModelEvidence> _models = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<CircleAI.Inference.TurnWeight, List<CircleAI.Inference.EffortSignal>> _effort = [];
    private readonly Dictionary<string, Dictionary<string, (int Worked, int Failed, DateTimeOffset Last)>> _remedies =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private readonly TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Completes when <see cref="LoadAsync"/> has put back what earlier runs learned - whether or
    /// not the memory opened - so a reader of the restored switches (Wolverine's knob projection)
    /// waits for them instead of reading an empty list (S6).
    /// </summary>
    public Task Loaded => _loaded.Task;

    /// <summary>How many of the latest signals about one kind of question the effort router weighs.</summary>
    /// <remarks>
    /// THE RECENT FEW, NOT ALL OF THEM: what a person wanted last month says less than what they
    /// did this week, and a window lets a lesson be unlearned by the next ones.
    /// </remarks>
    public const int EffortWindow = 8;

    /// <param name="memory">The long-term memory. The same one the person's facts live in.</param>
    /// <param name="say">Where a line goes, so nothing here is ever silent.</param>
    public SelfModel(IMemoryService memory, Action<string>? say = null)
    {
        _memory = memory ?? throw new ArgumentNullException(nameof(memory));
        _say = say;
    }

    /// <summary>
    /// The module as the rest of the process sees it, or null before a host wires one.
    /// </summary>
    /// <remarks>
    /// A STATIC BECAUSE THE READERS CANNOT BE HANDED ONE. ModelFit and ModelChoice are
    /// static rules called from screens, from setup, from the selector and from the
    /// service, and threading an instance to all of them would be a refactor of
    /// everything that asks "which model" in order to change what the answer is based
    /// on. Null means no host wired it, and every reader falls back to exactly the
    /// behaviour it had before - which is what keeps a desktop test and a phone
    /// honest about the same code.
    /// </remarks>
    public static SelfModel? Current { get; set; }

    // ── reading ──────────────────────────────────────────────────────────────

    /// <summary>What this device has observed about a model. Never null; may be empty.</summary>
    public ModelEvidence About(string modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return new ModelEvidence("");
        lock (_gate)
            return _models.TryGetValue(modelId, out var known) ? known : new ModelEvidence(modelId);
    }

    /// <summary>Every model this device has anything to say about.</summary>
    public IReadOnlyList<ModelEvidence> Models()
    {
        lock (_gate) return _models.Values.OrderBy(m => m.ModelId, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// This device's measured answers as <see cref="CircleAI.Inference.Residency.ModelTrial"/>s, for the capability
    /// ladder (CapabilityLadder.BestKnownGood/NextToTry): a model this device answered with becomes a Loaded trial, or
    /// TooSlow when it answered below the usable floor. The ladder reads these so the device answers with a brain it has
    /// ACTUALLY run at a usable speed, not one it merely could own.
    /// </summary>
    /// <remarks>
    /// SPEED IS THE EVIDENCE. A measured TokensPerSecond means the model loaded AND answered here; at or above
    /// CapabilityLadder.UselesslySlowTokensPerSecond (1 tok/s) it is proven usable, below it is TooSlow - a durable
    /// property of the pairing, not a bad moment. Memory kills are a separate, conditional signal and live in
    /// CrashVerdict / the supervisor's setback, read where the retry decision is made.
    /// </remarks>
    public IReadOnlyList<CircleAI.Inference.Residency.ModelTrial> Trials()
    {
        lock (_gate)
            return _models.Values
                .Where(m => m.TokensPerSecond is > 0)
                .Select(m => new CircleAI.Inference.Residency.ModelTrial(
                    m.ModelId,
                    m.TokensPerSecond >= CircleAI.Inference.Residency.CapabilityLadder.UselesslySlowTokensPerSecond
                        ? CircleAI.Inference.Residency.TrialOutcome.Loaded
                        : CircleAI.Inference.Residency.TrialOutcome.TooSlow,
                    m.LastSeenUtc ?? DateTimeOffset.UtcNow,
                    FreeRamGbAtStart: 0,
                    PeakResidentGb: m.ResidentGb ?? 0,
                    TokensPerSecond: m.TokensPerSecond ?? 0))
                .ToList();
    }

    /// <summary>
    /// How many steps of reasoning effort this device has learned to add to (positive) or take from
    /// (negative) questions of this weight: one for every two re-asks more than cancels, among the
    /// latest <see cref="EffortWindow"/>, at most two either way.
    /// </summary>
    /// <remarks>
    /// TWO SIGNALS TO MOVE A STEP, so one impatient tap or one misheard question does not change
    /// how every question after it is answered - and a cancel and a re-ask cancel each other out.
    /// </remarks>
    public int EffortShift(CircleAI.Inference.TurnWeight weight)
    {
        lock (_gate)
        {
            if (!_effort.TryGetValue(weight, out var signals) || signals.Count == 0) return 0;
            var net = signals.Count(s => s == CircleAI.Inference.EffortSignal.AskedAgain)
                    - signals.Count(s => s == CircleAI.Inference.EffortSignal.Cancelled);
            return Math.Clamp(net / 2, -2, 2);
        }
    }

    /// <summary>The latest signals about questions of this weight, oldest first.</summary>
    public IReadOnlyList<CircleAI.Inference.EffortSignal> EffortSignals(CircleAI.Inference.TurnWeight weight)
    {
        lock (_gate) return _effort.TryGetValue(weight, out var signals) ? signals.ToList() : [];
    }

    // ── learning ─────────────────────────────────────────────────────────────

    /// <summary>Records what a model cost in memory here.</summary>
    /// <remarks>
    /// A FACT, which is the kind the memory re-checks before relying on. Memory costs
    /// move: another app's footprint changes what is free, an update changes the
    /// runtime, and a figure from six months ago on a phone whose other software has
    /// turned over is worth less than a figure from yesterday. Superseding rather than
    /// appending means the newest measurement is the answer, which is the whole point.
    /// </remarks>
    public void LearnCost(CircleAI.Inference.ModelCost cost)
    {
        if (cost is null || string.IsNullOrWhiteSpace(cost.ModelId)) return;

        Update(cost.ModelId, was => was with
        {
            ResidentGb = cost.ResidentGb,
            FloorGb = cost.FloorGb,
            CacheGbPerThousandTokens = cost.CacheGbPerThousandTokens ?? was.CacheGbPerThousandTokens,
            LastSeenUtc = cost.When,
        });

        Write(new MemoryAtom
        {
            Kind = AtomKind.Fact,
            Subject = SelfSubjects.ModelCost(cost.ModelId),
            Text = Invariant(
                $"{cost.ModelId} held {cost.ResidentGb:F2} GB over a {cost.FloorGb:F2} GB floor on this device"),
        });
    }

    /// <summary>Records how fast a model answered here.</summary>
    /// <param name="modelId">The model.</param>
    /// <param name="tokensPerSecond">How fast it wrote.</param>
    /// <param name="allowed">The share of its top speed the processor was allowed meanwhile; null when nothing said.</param>
    /// <remarks>
    /// WITH THE HEAT IT WAS MEASURED IN (2026-12-16). A hot device holds its processor back, and only the last answer's speed is
    /// kept: StarDust's was written at 80% of its speed, kept as if it had been written at all of it, and the plan for the next
    /// answer on the hot watch put the heat on it a second time (<see cref="CircleAI.Inference.BrainSpeed.AtFullSpeedOf"/>).
    /// </remarks>
    public void LearnSpeed(string modelId, double tokensPerSecond, double? allowed = null)
    {
        if (string.IsNullOrWhiteSpace(modelId) || tokensPerSecond <= 0) return;
        var share = allowed is > 0 and <= 1 ? allowed : null;

        Update(modelId, was => was with
        {
            TokensPerSecond = tokensPerSecond,
            SpeedAllowed = share,
            LastSeenUtc = DateTimeOffset.UtcNow,
        });

        Write(new MemoryAtom
        {
            Kind = AtomKind.Fact,
            Subject = SelfSubjects.ModelSpeed(modelId),
            Text = Invariant($"{modelId}{SpeedSaid}{tokensPerSecond:F2}{SpeedUnit} on this device")
                   + (share < 0.995 ? Invariant($"{HeldSaid}{share * 100:F0}{HeldUnit}") : string.Empty),
        });
    }

    // THE ONE NUMBER READ BACK OUT OF THE WORDS, ON PURPOSE. LoadAsync's rule is that numbers
    // are counted, not parsed, so a sentence never becomes an API by accident. A speed is the
    // exception because the choice of brain now depends on it across launches: BrainSpeed passes
    // over a brain this device measured too slow to talk with, and that brain is exactly the one
    // that never runs again to be measured - a launch that forgot the speed would choose it,
    // fetch it and try it again. The writer above and the reader below share these two words, and
    // a round trip through a real store pins them together.
    private const string SpeedSaid = " answered at ";
    private const string SpeedUnit = " tokens a second";

    // AND WHAT THE PROCESSOR WAS HELD TO, said after it only when it was held: the speed is planned by across launches, and one
    // measured on a hot device is not a cool one's.
    private const string HeldSaid = ", its processor held to ";
    private const string HeldUnit = "% of its speed";

    /// <summary>The speed in a speed atom's words, or null when they hold none.</summary>
    internal static double? SpeedIn(string? text) => NumberIn(text, SpeedSaid, SpeedUnit);

    // The number between two of a speed atom's phrases, or null when they are not there or hold none above nought.
    private static double? NumberIn(string? text, string before, string after)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var from = text.LastIndexOf(before, StringComparison.Ordinal);
        if (from < 0) return null;
        from += before.Length;
        var to = text.IndexOf(after, from, StringComparison.Ordinal);
        if (to <= from) return null;
        return double.TryParse(text.AsSpan(from, to - from), System.Globalization.NumberStyles.Float,
                   System.Globalization.CultureInfo.InvariantCulture, out var number) && number > 0
            ? number
            : null;
    }

    /// <summary>The share of its speed a speed atom's words say the processor was held to, or null when they say none.</summary>
    internal static double? AllowedIn(string? text) =>
        NumberIn(text, HeldSaid, HeldUnit) is { } percent && percent <= 100 ? percent / 100 : null;

    /// <summary>Records that a model loaded and worked, or did not.</summary>
    /// <remarks>
    /// A DECISION, WITH ITS OUTCOME, because that is what the memory's own remarks
    /// call this: "what came up, what was chosen, whether it worked", and "the
    /// failures are worth as much as the fixes". A shipped quality rank can never know
    /// that this handset was killed loading a particular model; this is the only place
    /// that fact can live.
    /// </remarks>
    public void LearnOutcome(string modelId, bool worked, string? detail = null)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return;

        Update(modelId, was => was with
        {
            Loads = was.Loads + (worked ? 1 : 0),
            Failures = was.Failures + (worked ? 0 : 1),
            LastSeenUtc = DateTimeOffset.UtcNow,
        });

        Write(new MemoryAtom
        {
            Kind = AtomKind.Decision,
            Subject = SelfSubjects.ModelOutcome(modelId),
            Challenge = $"run {modelId} on this device",
            Text = worked
                ? $"{modelId} loaded and answered here"
                : $"{modelId} did not: {detail ?? "no reason recorded"}",
        });
    }

    /// <summary>
    /// Records what the person did with an answer given at <paramref name="effort"/>: cancelled it
    /// while it was being written, or asked the same again once it was.
    /// </summary>
    /// <remarks>
    /// A DECISION WITH ITS OUTCOME, APPENDED - the third cancel means more than the first, and
    /// the router weighs the latest few. The question itself is never written down: the subject
    /// holds its weight and the signal, the text the effort it was answered at.
    /// </remarks>
    public void LearnEffort(CircleAI.Inference.TurnWeight weight, CircleAI.Inference.EffortSignal signal,
        CircleAI.Inference.ReasoningEffort effort)
    {
        Remember(weight, signal);
        var kind = weight == CircleAI.Inference.TurnWeight.Hard ? "a hard question" : "a quick question";
        Append(new MemoryAtom
        {
            Kind = AtomKind.Decision,
            Subject = SelfSubjects.Effort(weight, signal),
            Challenge = $"how hard to think about {kind} on this device",
            Text = signal == CircleAI.Inference.EffortSignal.Cancelled
                ? $"cancelled while it was answered at {CircleAI.Inference.ReasoningEfforts.TemplateName(effort)} effort"
                : $"asked again after it was answered at {CircleAI.Inference.ReasoningEfforts.TemplateName(effort)} effort",
        });
        _say?.Invoke($"learned: {kind} answered at {CircleAI.Inference.ReasoningEfforts.TemplateName(effort)} effort was "
                   + (signal == CircleAI.Inference.EffortSignal.Cancelled ? "cancelled" : "asked again")
                   + $"; effort shift now {EffortShift(weight)}");
    }

    // Keeps the latest signals for a weight, oldest dropped first.
    private void Remember(CircleAI.Inference.TurnWeight weight, CircleAI.Inference.EffortSignal signal)
    {
        lock (_gate)
        {
            if (!_effort.TryGetValue(weight, out var signals)) _effort[weight] = signals = [];
            signals.Add(signal);
            if (signals.Count > EffortWindow) signals.RemoveRange(0, signals.Count - EffortWindow);
        }
    }

    /// <summary>Records something about the device itself.</summary>
    public void LearnAboutDevice(string subject, string what)
    {
        if (string.IsNullOrWhiteSpace(subject) || string.IsNullOrWhiteSpace(what)) return;
        Write(new MemoryAtom { Kind = AtomKind.Fact, Subject = subject, Text = what });
    }

    /// <summary>Records that the software switched something off here because it tripped.</summary>
    /// <remarks>
    /// APPENDED, SO THE COUNT SURVIVES. Every other write here supersedes the last one
    /// on its subject; this one must not, because the number of times a thing has
    /// tripped is exactly what decides how long it stays off, and superseding would
    /// reset that to one on every launch - a phone that crashes on mmap every morning
    /// would try it again every morning, forever.
    /// </remarks>
    public void LearnTrip(string name, string why)
    {
        if (string.IsNullOrWhiteSpace(name)) return;

        Append(new MemoryAtom
        {
            Kind = AtomKind.Decision,
            Subject = SelfSubjects.Healed(name),
            Challenge = $"{name} tripped on this device",
            Text = string.IsNullOrWhiteSpace(why) ? $"{name} was switched off here" : why,
        });
    }

    /// <summary>Records what was done here about a failure, and whether it worked (S6).</summary>
    /// <param name="fingerprint">The failure, as CircleAI:ErrorType:Site.</param>
    /// <param name="remedy">The remedy's name, one of the healing categories.</param>
    /// <param name="worked">Whether the failure stayed away after it.</param>
    /// <remarks>
    /// APPENDED, NOT SUPERSEDED, for the reason a trip is: the count is the knowledge. "Fewer
    /// threads worked twice and a shorter context never did" is what lets the next occurrence
    /// start with the right one, and only the history can say it. The structure is in the
    /// subject and the challenge; the text is for a person reading the memory.
    /// </remarks>
    public void LearnRemedy(string fingerprint, string remedy, bool worked)
    {
        if (string.IsNullOrWhiteSpace(fingerprint) || string.IsNullOrWhiteSpace(remedy)) return;

        CountRemedy(fingerprint, remedy, worked, DateTimeOffset.UtcNow);
        Append(new MemoryAtom
        {
            Kind = AtomKind.Decision,
            Subject = SelfSubjects.Remedy(fingerprint),
            Challenge = RemedyChallenge(remedy, worked),
            Text = worked
                ? $"{remedy} fixed {fingerprint} on this device"
                : $"{remedy} did not fix {fingerprint} on this device",
        });
    }

    /// <summary>
    /// The remedy that has worked for <paramref name="fingerprint"/> on this device more often than
    /// it failed, best first; null when none has.
    /// </summary>
    public string? RemedyThatWorked(string fingerprint)
    {
        if (string.IsNullOrWhiteSpace(fingerprint)) return null;
        lock (_gate)
        {
            if (!_remedies.TryGetValue(fingerprint.Trim(), out var tried)) return null;
            return tried
                .Where(t => t.Value.Worked > t.Value.Failed)
                .OrderByDescending(t => t.Value.Worked - t.Value.Failed)
                .ThenByDescending(t => t.Value.Last)
                .Select(t => t.Key)
                .FirstOrDefault();
        }
    }

    /// <summary>Every remedy this device has tried for a failure: how often it worked and how often not.</summary>
    public IReadOnlyList<(string Remedy, int Worked, int Failed)> RemediesFor(string fingerprint)
    {
        if (string.IsNullOrWhiteSpace(fingerprint)) return [];
        lock (_gate)
        {
            return _remedies.TryGetValue(fingerprint.Trim(), out var tried)
                ? tried.Select(t => (t.Key, t.Value.Worked, t.Value.Failed)).OrderBy(t => t.Key, StringComparer.Ordinal).ToList()
                : [];
        }
    }

    // The structure of a remedy atom: "remedy|worked" in the challenge, so reading it back
    // never depends on how the sentence is worded.
    private static string RemedyChallenge(string remedy, bool worked) => $"{remedy.Trim()}|{(worked ? "worked" : "failed")}";

    private void CountRemedy(string fingerprint, string remedy, bool worked, DateTimeOffset at)
    {
        lock (_gate)
        {
            var key = fingerprint.Trim();
            if (!_remedies.TryGetValue(key, out var tried))
                _remedies[key] = tried = new Dictionary<string, (int, int, DateTimeOffset)>(StringComparer.OrdinalIgnoreCase);
            var was = tried.TryGetValue(remedy.Trim(), out var known) ? known : (0, 0, DateTimeOffset.MinValue);
            tried[remedy.Trim()] = worked
                ? (was.Item1 + 1, was.Item2, at > was.Item3 ? at : was.Item3)
                : (was.Item1, was.Item2 + 1, at > was.Item3 ? at : was.Item3);
        }
    }

    // ── starting up ──────────────────────────────────────────────────────────

    /// <summary>
    /// Reads back everything this device had already learned about itself.
    /// </summary>
    /// <remarks>
    /// THE LINE THAT MAKES IT LONG-TERM. Without this the module is a cache that dies
    /// with the process, and the next launch is as ignorant as the first - which is
    /// precisely the state the product has been in. Called once, at start, before
    /// anything asks which model to use.
    /// <para>
    /// PARSED FROM THE SUBJECT, NOT FROM THE PROSE. The text is written for a person
    /// to read back; the structure is the subject key and the kind. Reconstructing
    /// numbers by parsing sentences would make the wording load-bearing, which is how
    /// a log line becomes an API by accident. One exception, on purpose: a speed
    /// (<see cref="SpeedIn"/>).
    /// </para>
    /// </remarks>
    public async Task LoadAsync(CancellationToken ct = default)
    {
        try
        {
            var all = await _memory.AllAsync(limit: 2000, ct).ConfigureAwait(false);

            // OLDEST FIRST, so where two readings of one subject are both current - two writes
            // racing to supersede the same atom - the newer one is the one left standing.
            var counted = 0;
            foreach (var atom in all.Where(a => a.IsCurrent && SelfSubjects.IsAboutModel(a.Subject))
                                    .OrderBy(a => a.RecordedAtUtc))
            {
                var id = SelfSubjects.ModelOf(atom.Subject);
                if (string.IsNullOrWhiteSpace(id)) continue;

                // The OUTCOME subject is the one whose history is the fact: how many
                // times it worked and how many it did not. Costs are superseded, so
                // only the current atom matters and the number comes back when the
                // host records it again. A speed cannot wait for that - see SpeedIn.
                if (atom.Subject!.Contains(":speed:", StringComparison.Ordinal))
                {
                    if (SpeedIn(atom.Text) is not { } speed) continue;
                    Update(id!, was => was with { TokensPerSecond = speed, SpeedAllowed = AllowedIn(atom.Text), LastSeenUtc = atom.RecordedAtUtc });
                    counted++;
                }
                else if (atom.Subject!.Contains(":outcome:", StringComparison.Ordinal))
                {
                    var worked = atom.Text.Contains("loaded and answered", StringComparison.OrdinalIgnoreCase);
                    Update(id!, was => was with
                    {
                        Loads = was.Loads + (worked ? 1 : 0),
                        Failures = was.Failures + (worked ? 0 : 1),
                        LastSeenUtc = atom.RecordedAtUtc,
                    });
                    counted++;
                }
            }

            // AND WHAT IT SWITCHED OFF, which is the half a launch cannot do without.
            // These accumulate rather than supersede, so the COUNT is the history, and
            // how many times a thing has tripped is what decides how long it stays off.
            // A start that did not read them back would turn every switch on again into
            // the same crash that turned it off - and would do that every single launch.
            var switches = 0;
            foreach (var trips in all
                .Where(a => SelfSubjects.IsAboutHealing(a.Subject))
                .GroupBy(a => SelfSubjects.HealedOf(a.Subject)!, StringComparer.OrdinalIgnoreCase))
            {
                SelfHeal.Restore(trips.Key, trips.Count(), trips.Max(a => a.RecordedAtUtc));
                switches++;
            }

            // AND HOW HARD IT LEARNED TO THINK, which a launch that forgot would relearn from
            // scratch - one cancelled answer at a time. Oldest first, so the window keeps the latest.
            var lessons = 0;
            foreach (var lesson in all.OrderBy(a => a.RecordedAtUtc).Select(a => SelfSubjects.EffortOf(a.Subject)))
            {
                if (lesson is not { } learned) continue;
                Remember(learned.Weight, learned.Signal);
                lessons++;
            }

            // AND WHAT IT DID ABOUT EACH FAILURE, and whether that worked (S6). Read from the
            // challenge, "remedy|worked" - the structure, never the sentence.
            var remedies = 0;
            foreach (var atom in all.Where(a => SelfSubjects.IsAboutRemedy(a.Subject)))
            {
                var fingerprint = SelfSubjects.RemedyOf(atom.Subject);
                var parts = (atom.Challenge ?? string.Empty).Split('|');
                if (string.IsNullOrWhiteSpace(fingerprint) || parts.Length != 2 || parts[0].Length == 0) continue;
                CountRemedy(fingerprint!, parts[0], string.Equals(parts[1], "worked", StringComparison.Ordinal), atom.RecordedAtUtc);
                remedies++;
            }

            _say?.Invoke($"what this device knows about itself: {counted} record(s) over "
                       + $"{_models.Count} model(s), {switches} switch(es) it turned off, "
                       + $"{lessons} lesson(s) on how hard to think, and {remedies} remedy outcome(s)");
        }
        catch (Exception ex)
        {
            // A memory that will not open is a device that starts from the shipped
            // assumptions, which is where it was before any of this. Never fatal.
            _say?.Invoke("could not read back what this device knows about itself: " + ex.Message);
        }
        finally
        {
            _loaded.TrySetResult();
        }
    }

    // ── internals ────────────────────────────────────────────────────────────

    private void Update(string modelId, Func<ModelEvidence, ModelEvidence> change)
    {
        lock (_gate)
        {
            var was = _models.TryGetValue(modelId, out var known) ? known : new ModelEvidence(modelId);
            _models[modelId] = change(was);
        }
    }

    /// <summary>Writes an atom, without making the caller wait or fail for it.</summary>
    /// <remarks>
    /// FIRE AND FORGET, AND SAID WHEN IT FAILS. These are written from the load path
    /// and from Dispose; awaiting SQLite there would put a file lock between somebody
    /// and their answer. A write that is lost costs one measurement, and the next run
    /// takes it again.
    /// </remarks>
    private void Write(MemoryAtom atom)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                // SUPERSEDES THE LAST ONE ON THE SAME SUBJECT, so the newest reading is
                // the answer rather than one of fifty. The memory does the linking; this
                // only has to hand it the subject it is replacing.
                var current = await _memory.AllAsync(limit: 500).ConfigureAwait(false);
                var previous = current.FirstOrDefault(a =>
                    a.IsCurrent && string.Equals(a.Subject, atom.Subject, StringComparison.Ordinal));

                await _memory.RememberAsync(atom, previous?.Id).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _say?.Invoke($"could not write down what it learned about {atom.Subject}: {ex.Message}");
            }
        });
    }

    /// <summary>Writes an atom without replacing the one before it on the same subject.</summary>
    /// <remarks>
    /// THE OTHER HALF OF <see cref="Write"/>, and the difference is whether history
    /// matters. A cost is a reading and only the newest one is useful; a trip is an
    /// event and the third one means something the first did not.
    /// </remarks>
    private void Append(MemoryAtom atom)
    {
        _ = Task.Run(async () =>
        {
            try { await _memory.RememberAsync(atom).ConfigureAwait(false); }
            catch (Exception ex)
            {
                _say?.Invoke($"could not write down what tripped on {atom.Subject}: {ex.Message}");
            }
        });
    }

    private static string Invariant(FormattableString s) =>
        s.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
