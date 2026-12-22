// ConcurrentMinds.cs
//
// TWO MINDS AT ONCE, NOT A TURN AT A TIME.
//
// Turn-by-turn is not how people talk (the owner, 2026-12-05). So a device runs two minds side
// by side: a resident FLOOR - the small brain the phone keeps in RAM - that holds the live
// conversation and answers at once, and a DEEP brain that works a deliverable (a document, a
// considered answer) beside it. Of a live turn that lands while the deep brain is mid-document the
// owner chose, 2026-12-05, "run concurrently": both go on - the floor is never kept waiting on the
// deep work, and the deep work is never thrown away to free the floor.
//
// THIS IS THE OPPOSITE OF THE ONE-WORKER RULE IT REPLACES. RequestCoordinator answers one ask at a
// time: a live turn TAKES the brain from a background ask (TakeFromBackground, "gave way"), and
// every turn dies at a deadline (ServiceLimits.GenerationDeadline). That preemption is the silence
// and the cut-off answer this is here to end. Here:
//   - a live turn never evicts the deep brain - it keeps running;
//   - the deep work has no deadline - it ends only when it is done, or the person stops it;
//   - the floor answers the live turn now, whatever the deep brain is doing;
//   - the deep brain's words FOLD INTO the stream - surfaced at a seam, never over the floor's own
//     voice or the person's;
//   - the deep brain's index is built WHILE the person converses, not only when the phone is idle
//     (the owner, 2026-12-05: "build concurrently too") - contrast BrainInWaiting.Sitting, which
//     loads for the index only when PhoneIdle; the floor still wins the scarce thing;
//   - when both minds want the one scarce thing (flash, the engine) the floor wins the instant it
//     needs it and the deep brain yields speed, not its place - but at a SEAM, nobody speaking, the
//     deep brain takes the phone so its index wraps up fast (the owner, 2026-12-05): with the 2B
//     holding presence there is no one to keep responsive, and the floor reclaims it the moment
//     anyone speaks (it is throttled, never unloaded);
//   - a kill mid-document loses nothing it checkpointed: the floor comes back first, then the
//     deliverable resumes.
//
// The substrate is already here - BrainInWaiting/IndexingQueue runs a second brain while the floor
// answers - but only to index ITSELF, and only when idle. These are the decisions for that second
// brain to do user-facing work, concurrently. Pure policy: a state and an event in, a move out, so
// every rule is a test on any machine (as CapabilityLadder and BrainInWaiting are). What must catch
// up is the engine that runs two generators at once and the channel that folds the deep words in -
// and whether a phone the size of the P30 can hold a 750 MB index build beside a resident floor
// (measured tight on 2026-11-13) is a device question these rules do not answer.

using System;
using System.Collections.Generic;
using System.Linq;
using CircleAI.Assistant.Requests;
using CircleAI.Core.Models;

namespace CircleAI.Assistant;

/// <summary>The two minds a device runs at once.</summary>
public enum Mind
{
    /// <summary>The resident small brain that holds the live conversation and answers at once.</summary>
    Floor,

    /// <summary>The brain working a deliverable beside the conversation.</summary>
    Deep,
}

/// <summary>What the deep brain is doing - the two shapes of deep work.</summary>
public enum DeepPhase
{
    /// <summary>Building its index so it can serve usably at all - prep, with no user-facing output.</summary>
    Preparing,

    /// <summary>Producing a deliverable - words that fold into the stream.</summary>
    Producing,
}

/// <summary>Something the two minds must respond to.</summary>
public enum LiveEvent
{
    /// <summary>The person asked something.</summary>
    LiveTurnArrived,

    /// <summary>The person spoke over the floor's voice (BargeInController decides it is real first).</summary>
    CallerBargedIn,

    /// <summary>The deep brain has words ready to fold into the stream.</summary>
    DeepProducedWords,

    /// <summary>The deep brain's deliverable is done.</summary>
    DeepFinished,

    /// <summary>The person asked for the deep work to stop.</summary>
    CallerStoppedTheDeepWork,

    /// <summary>RAM or flash is tight: the one scarce thing both minds want is contended.</summary>
    MemoryPressure,
}

/// <summary>What a mind does on an event.</summary>
public enum MindMove
{
    /// <summary>Nothing changes for it.</summary>
    Unchanged,

    /// <summary>It begins - the floor answers a live turn.</summary>
    Start,

    /// <summary>It stops at once - the floor on barge-in, the deep brain when the person stops it.</summary>
    CancelNow,

    /// <summary>It keeps running though the other mind changed - the deep brain through a live turn or a barge-in.</summary>
    KeepRunning,

    /// <summary>The deep brain's words surface into the live stream.</summary>
    FoldIn,
}

/// <summary>What a restart does to a deliverable the kill interrupted.</summary>
public enum DeepRecovery
{
    /// <summary>Nothing was in flight.</summary>
    None,

    /// <summary>Carry on from where it got to - a checkpointed, side-effect-free deliverable.</summary>
    Resume,

    /// <summary>Begin again - it was in flight but kept no checkpoint.</summary>
    Restart,

    /// <summary>Do not re-run it - it had already changed the world, and must not do so twice.</summary>
    Drop,
}

/// <summary>What each mind is doing right now.</summary>
/// <param name="FloorSpeaking">The floor has an utterance in the air.</param>
/// <param name="DeepWorking">The deep brain is producing a deliverable.</param>
/// <param name="CallerSpeaking">The person is talking.</param>
public readonly record struct MindsNow(bool FloorSpeaking, bool DeepWorking, bool CallerSpeaking);

/// <summary>Two minds at once: who answers, who keeps working, when the deep work folds in, and how a kill is survived.</summary>
public static class ConcurrentMinds
{
    /// <summary>
    /// Which mind serves a submitted ask, by its lane: the live conversation - a spoken turn
    /// (<see cref="AskLane.Assistant"/>) or a foreground app (<see cref="AskLane.Foreground"/>) - is the
    /// FLOOR's, answered now; work nobody is waiting on in the moment (<see cref="AskLane.Background"/>: a
    /// deliverable, an index prompt, the analyst's aside) is the DEEP brain's. This is the routing the
    /// serving path (<see cref="Requests.SlottedAskFront"/>) makes real - the live turn and the deep work
    /// land on different workers, so a live turn never evicts the deep work (contrast
    /// RequestCoordinator.TakeFromBackground, which cancels background work for any non-background ask on
    /// the one worker). This is ConcurrentMinds' production caller.
    /// </summary>
    public static Mind SlotFor(AskLane lane) => lane == AskLane.Background ? Mind.Deep : Mind.Floor;

    /// <summary>Whether a submitted ask is served by the deep brain rather than the floor (<see cref="SlotFor"/>).</summary>
    public static bool RoutesToDeep(AskLane lane) => SlotFor(lane) == Mind.Deep;

    /// <summary>
    /// Whether this device runs a second (deep) mind beside the floor at all, or holds the whole
    /// conversation on one brain. Two conditions, both read from what is installed:
    /// <list type="bullet">
    /// <item><description>
    /// the device can keep a brain WHOLE in RAM to be the floor (<paramref name="couldKeepInRam"/>) —
    /// so the deep brain works beside a RESIDENT floor, not as a second brain streamed from flash. A
    /// device that streams even its best brain (a watch holding only the 2B) has no room for a second
    /// mind: two 2Bs on a 1.8 GB watch ran it out of memory and took other apps with it.
    /// </description></item>
    /// <item><description>
    /// the best brain installed is NOT the one the floor would run — where the only brain is the
    /// floor's own, a second slot is a duplicate that only strains the device for nothing.
    /// </description></item>
    /// </list>
    /// Pure, so it is tested with no device (as <see cref="CircleAI.Inference.Residency.CapabilityLadder"/>
    /// is): the caller passes the brains this device may use now and <c>ModelFit.CouldKeepInRam</c>.
    /// </summary>
    public static bool RunsASecondMind(
        IReadOnlyList<ModelEntry> usableInstalled,
        Func<ModelEntry, bool> couldKeepInRam)
    {
        ArgumentNullException.ThrowIfNull(usableInstalled);
        ArgumentNullException.ThrowIfNull(couldKeepInRam);

        // The floor must be a brain this device keeps whole in RAM; if it streams even its best, it
        // cannot also carry a second mind.
        var floor = usableInstalled.Where(couldKeepInRam)
                                   .OrderByDescending(m => m.QualityRank)
                                   .FirstOrDefault();
        if (floor is null) return false;

        // The deep slot needs a DIFFERENT, higher-ranked brain than the floor's; if the best brain
        // here is the floor's own, a second slot is just a duplicate.
        var best = usableInstalled.OrderByDescending(m => m.QualityRank).FirstOrDefault();
        return best is not null && !string.Equals(best.Name, floor.Name, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The brains the two slots pick from <paramref name="usableInstalled"/> - the brains installed and usable here - by the
    /// rules the supervisor picks them with (InferenceSupervisor.Choose): the floor's, the best brain this device keeps whole
    /// in RAM, else the best there is; the deep slot's, the brain the selector fits here (<paramref name="bestFit"/>) when it
    /// is one of them, else the best there is. The best there is is named as well: it is what a slot stands in with when its
    /// own pick cannot be had. Each name once; none for an empty phone.
    /// </summary>
    /// <param name="usableInstalled">The brains installed here that a slot may load: not retired, not refused, all on disk.</param>
    /// <param name="couldKeepInRam">ModelFit.CouldKeepInRam with the device's probe. A reading that throws says no.</param>
    /// <param name="bestFit">The selector's best fit here (DeviceAwareModelSelector.BestFit), or null.</param>
    /// <remarks>
    /// HOUSEKEEPING NEVER REMOVES ONE OF THESE (the owner, 2026-12-22: "Housekeeping needs to follow model selector rules
    /// too"). Its own rule - a smaller brain goes once a better one has loaded here and answers - is older than the two slots
    /// (2026-11-13 against 2026-12-06), and so it still thought a phone ran one brain: on AngelDust it removed the floor's 4B
    /// because the deep slot's 9B had loaded there, and setup, which follows the selector, fetched the 4B straight back.
    /// Ranked by the one rule every pick uses (ModelChoice.Best: the Bonsai 2 fleet first, then rank).
    /// </remarks>
    public static IReadOnlyList<string> Picks(
        IReadOnlyList<ModelEntry> usableInstalled, Func<ModelEntry, bool> couldKeepInRam, string? bestFit = null)
    {
        ArgumentNullException.ThrowIfNull(usableInstalled);
        ArgumentNullException.ThrowIfNull(couldKeepInRam);

        bool KeptInRam(ModelEntry m)
        {
            try { return couldKeepInRam(m); }
            catch { return false; }
        }

        var best = CircleAI.Inference.ModelChoice.Best(usableInstalled);
        var floor = CircleAI.Inference.ModelChoice.Best(usableInstalled.Where(KeptInRam)) ?? best;
        var deep = usableInstalled.FirstOrDefault(m => string.Equals(m.Name, bestFit, StringComparison.OrdinalIgnoreCase)) ?? best;

        var picks = new List<string>();
        foreach (var pick in new[] { floor, deep, best })
        {
            if (pick is not null && !picks.Contains(pick.Name, StringComparer.OrdinalIgnoreCase)) picks.Add(pick.Name);
        }
        return picks;
    }

    /// <summary>
    /// Whether background work goes to the deep brain NOW, on a device that runs one
    /// (<see cref="RunsASecondMind"/>): when its brain is up, or on its way and known to serve here
    /// (<paramref name="servedHere"/>). Else the floor does the work, in its background lane.
    /// </summary>
    /// <param name="deep">Where the deep brain has got to.</param>
    /// <param name="servedHere">
    /// Whether that brain has ever answered on this device at a rate worth having
    /// (<see cref="Inference.Residency.CapabilityLadder.HasServed"/>).
    /// </param>
    /// <remarks>
    /// A DRAFT THE BIG BRAIN CANNOT WRITE IS STILL A DRAFT SOMEBODY ASKED FOR (2026-12-16). On the P30
    /// the 27B never came up: at the service's start it ran out of time, and asked for a draft it ran
    /// the phone out of memory in fourteen seconds, taking four other apps' processes with it. The
    /// person was told to ask again in a moment; the next try was half an hour away and would have
    /// gone the same way. The 2B beside it wrote a short letter in nine seconds.
    /// <para>
    /// NOT A VERDICT ON THE MODEL (the owner, 2026-11-15: "no models should be blocked"): it is tried
    /// again, paced by its hold-off, with nobody waiting on it - and takes the work back once it is up.
    /// </para>
    /// <para>
    /// NOR IS ANYBODY KEPT WAITING FOR A BRAIN THAT HAS NEVER SERVED HERE (2026-12-17). "On its way" was counted as there:
    /// on the P30 a letter asked for while the 27B was being tried again waited two minutes and thirty-nine seconds for it,
    /// until the load was ended, and was told "that took me too long" - where the letter before it had taken the 2B twelve
    /// seconds. A brain that has answered here before is worth the wait for its load; one that never has shows that it can
    /// with nobody waiting on it.
    /// </para>
    /// </remarks>
    public static bool DeepTakesWorkNow(Lifecycle.BrainPhase deep, bool servedHere) => deep switch
    {
        Lifecycle.BrainPhase.Ready => true,
        Lifecycle.BrainPhase.Failed or Lifecycle.BrainPhase.Paused or Lifecycle.BrainPhase.NoModel => false,
        _ => servedHere,
    };

    /// <summary>
    /// What the FLOOR does on <paramref name="e"/>, given what each mind is doing (<paramref name="now"/>):
    /// it answers a live turn at once; a barge-in stops its voice, and only when it has one; the deep
    /// brain's words fold into its stream at a seam (<see cref="MayFoldInNow"/>). Memory pressure is the
    /// deep brain's to bear, not the floor's - the floor is untouched.
    /// </summary>
    public static MindMove Floor(LiveEvent e, MindsNow now) => e switch
    {
        // THE FLOOR ANSWERS NOW, whatever the deep brain is doing: presence is the floor's whole job.
        LiveEvent.LiveTurnArrived => MindMove.Start,

        // BARGE-IN STOPS THE FLOOR'S VOICE, and only when there is a voice to stop (BargeInController
        // tells a real interruption from a cough; this is what to do once it has).
        LiveEvent.CallerBargedIn => now.FloorSpeaking ? MindMove.CancelNow : MindMove.Unchanged,

        // THE DEEP BRAIN'S WORDS FOLD INTO THE STREAM through the floor, at a seam - never over the
        // floor's own voice, never over the person.
        LiveEvent.DeepProducedWords or LiveEvent.DeepFinished => MayFoldInNow(now) ? MindMove.FoldIn : MindMove.Unchanged,

        _ => MindMove.Unchanged,
    };

    /// <summary>
    /// What the DEEP brain does on <paramref name="e"/>: it keeps running through a live turn, through a
    /// barge-in, and through memory pressure (it yields speed, not its place), and stops early only when
    /// the person asks it to. Nothing the floor does, and no clock, ends it - the one rule the one-worker
    /// coordinator breaks today (RequestCoordinator.TakeFromBackground).
    /// </summary>
    public static MindMove Deep(LiveEvent e) => e switch
    {
        LiveEvent.LiveTurnArrived => MindMove.KeepRunning,
        LiveEvent.CallerBargedIn => MindMove.KeepRunning,
        LiveEvent.CallerStoppedTheDeepWork => MindMove.CancelNow,

        // UNDER PRESSURE THE DEEP BRAIN YIELDS SPEED, NOT ITS PLACE: it slows - the floor wins the
        // scarce thing (Priority) - but it is never cancelled. Only the person's stop ends it early.
        LiveEvent.MemoryPressure => MindMove.KeepRunning,

        _ => MindMove.Unchanged,
    };

    /// <summary>
    /// Whether the deep brain's ready words may fold into the stream now, or must wait for a seam:
    /// never over the floor's own voice, never over the person.
    /// </summary>
    public static bool MayFoldInNow(MindsNow now) => !now.FloorSpeaking && !now.CallerSpeaking;

    /// <summary>
    /// Whether a clock ever ends the deep work: never, however long <paramref name="elapsed"/> has
    /// run. It ends when it is done or when the person stops it - not at a deadline (contrast
    /// ServiceLimits.GenerationDeadline, which cuts a turn, and which a deliverable must not be cut by).
    /// </summary>
    public static bool DeepTimesOut(TimeSpan elapsed) => false;

    /// <summary>
    /// Who wins the one scarce thing both minds want (flash, the engine), given what each is doing
    /// (<paramref name="now"/>): the FLOOR while there is a live conversation - someone speaking, or the
    /// floor answering - the instant it needs it, the deep brain yielding speed but never its place. But
    /// at a SEAM, when nobody is speaking, the DEEP brain takes the phone: with the 2B holding presence
    /// there is no one to keep responsive, so the index build (or deliverable) runs flat out and wraps
    /// up as fast as it can (the owner, 2026-12-05). The moment anyone speaks the floor takes it back -
    /// <see cref="Floor"/> answers at once - and the deep brain is throttled, never unloaded.
    /// </summary>
    public static Mind Priority(MindsNow now) => now.FloorSpeaking || now.CallerSpeaking ? Mind.Floor : Mind.Deep;

    /// <summary>
    /// Whether deep work waits for the phone to be idle before it runs: no, in either phase. The owner
    /// chose, 2026-12-05, that the 27B indexes WHILE the person converses ("build concurrently too") -
    /// so index-building is no longer idle-gated (contrast BrainInWaiting.Sitting, which loads for the
    /// index only when the phone is idle and nothing has been asked for SitAfter). The floor still wins
    /// the scarce thing (<see cref="Priority"/>); the build yields speed, not its place. Whether the P30
    /// can hold the build's 750 MB beside a resident floor (measured tight, 2026-11-13) is a device
    /// question this does not answer.
    /// </summary>
    public static bool WaitsForIdle(DeepPhase phase) => false;

    /// <summary>
    /// Whether a deep phase has words for the stream: only <see cref="DeepPhase.Producing"/>. An index
    /// build (<see cref="DeepPhase.Preparing"/>) surfaces nothing itself - its fruit is that the brain
    /// can later produce; so nothing folds in while it only prepares.
    /// </summary>
    public static bool FoldsIn(DeepPhase phase) => phase == DeepPhase.Producing;

    /// <summary>
    /// What the deep brain does after the service is killed and comes back: a deliverable in flight
    /// resumes from its checkpoint, begins again when it kept none, and is dropped when it was not
    /// safe to re-run - the same rule the ask queue keeps today (RequestCoordinator.Start re-queues
    /// only a side-effect-free Running ask, and fails the rest).
    /// </summary>
    public static DeepRecovery Recover(bool wasRunning, bool checkpointed, bool sideEffectFree)
    {
        if (!wasRunning) return DeepRecovery.None;
        if (!sideEffectFree) return DeepRecovery.Drop;
        return checkpointed ? DeepRecovery.Resume : DeepRecovery.Restart;
    }

    /// <summary>
    /// Which mind comes back first after a restart: the floor, always - presence is restored before the
    /// deliverable resumes, so a person who speaks after a kill is never met by silence while the deep
    /// work catches up.
    /// </summary>
    public static Mind RestoreFirst => Mind.Floor;
}
