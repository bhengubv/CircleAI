#nullable enable

// FirstRun.cs
//
// "Tap to start" has to actually start something.
//
// THE FIRST SCREEN A NEW PERSON SEES SAID "Let's set it up — It needs a few things
// first. Tap to start." Tapping played a greeting in isiZulu and set nothing up.
// Tap again and it greeted you in Kiswahili. There was no path from a fresh
// install to a working assistant anywhere on that screen, and the screen was
// promising one.
//
// The greeting is right when parts are still ARRIVING — it says "alive, wait a
// second". It is wrong when nothing is coming, and the home screen could not tell
// those apart because both are "cannot talk yet". Readiness already names them
// separately (Waking vs NeedsSetup); only the tap conflated them.
//
// The other half of the fix is refusing to hand the person a menu. Setup could
// have opened the abilities screen and let them pick, and that is the shape most
// apps take — but choosing between sixteen models is our filing system, not their
// problem, and the whole argument of AbilitiesActivity is that we are equipped to
// make that call and they are not. One tap, we pick, it downloads.
//
// ORDER IS THE DESIGN. The parts cost wildly different amounts and Readiness
// already stages them, so setup fetches them in the order that makes the phone
// useful soonest rather than the order that finishes soonest:
//
//     the voice        ~60 MB     it can say something back
//     the ears         ~78 MB     it can hear you
//     the wake word    ~6 MB      you can stop touching it
//     the brain       ~433 MB     it can think — the download, essentially
//
// Each finished step visibly upgrades the screen behind it, so the wait is spent
// watching it become able to do things rather than watching one bar. The brain is
// last because it is nine tenths of the bytes and the only part you can usefully
// wait for while already talking to it.
//
// There is no UI in this file, and it lives in the SHARED sample rather than the
// Android head, so both the plan and the fetch are testable off-device. The reason
// the first-run path was never tested is that it only ever existed inside a click
// handler, where nothing but a phone can reach it.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CircleAI.Core;
using CircleAI.Core.Models;
using CircleAI.Inference;

namespace CircleAI.Assistant;

/// <summary>One thing first-run will fetch, in the words the screen will use.</summary>
/// <param name="Title">What this gives the person — "the voice", not "MMS TTS".</param>
/// <param name="Modality">Which ability it serves.</param>
/// <param name="Model">The chosen model. Picked for this device, not by the user.</param>
public readonly record struct SetupStep(string Title, ModelModality Modality, ModelEntry Model);

/// <summary>One thing this device either has or does not.</summary>
/// <param name="Title">What it gives the person - "the ears", not "Whisper-tiny".</param>
/// <param name="Present">Whether the bytes are on this phone.</param>
/// <param name="Bytes">How big it is, or would be.</param>
/// <param name="Detail">
/// What it means here - "eleven languages", "not on this phone". The honest
/// answer for this handset rather than what the catalogue could offer.
/// </param>
public readonly record struct CapabilityRow(
    string Title, bool Present, long Bytes, string Detail, long Have = 0)
{
    /// <summary>Started and not finished - neither here nor absent.</summary>
    /// <remarks>
    /// THE THIRD STATE, WHICH THIS TYPE COULD NOT EXPRESS. Present was a bool, so a
    /// 22.8 GB model that got 1.1 GB in reported exactly like one nobody ever
    /// started - same words, same full size, no sign that five per cent was already
    /// down and resumable. Found on a Circle OS device on 2026-10-04, where the one
    /// fact that mattered lived only in a directory listing.
    /// </remarks>
    public bool Partial => !Present && Have > 0 && Have < Bytes;
}

/// <summary>What this phone can do, and what it is still missing.</summary>
/// <param name="Rows">Every capability, present or not, in a fixed order.</param>
/// <param name="Present">How many are here.</param>
/// <param name="Total">How many there are.</param>
/// <remarks>
/// RENAMED OFF A COLLISION. This was called Capabilities, in namespace
/// CircleAI.Assistant - and CircleAI.Assistant already has a public static
/// Capabilities, the catalogue of what this product can do. Two unrelated
/// concepts, one name, one namespace: the compiler picked whichever was nearer
/// and said CS0436 only where both happened to be visible, which is a warning
/// nobody reads in a build with hundreds of files.
/// <para>
/// This is the same mechanism that let a sample's types silently shadow the
/// SDK's for weeks. It is worth a rename even when nothing is currently broken,
/// because the failure mode is code that compiles and means something else.
/// </para>
/// <para>
/// And the new name is the right one anyway: this is what CensusAsync returns.
/// </para>
/// </remarks>
public readonly record struct CapabilityCensus(
    IReadOnlyList<CapabilityRow> Rows, int Present, int Total);

/// <summary>How far setup has got, for showing on the home screen.</summary>
/// <param name="Index">Zero-based step being fetched.</param>
/// <param name="Count">How many steps in total.</param>
/// <param name="Title">The current step's words.</param>
/// <param name="Fraction">0..1 across the whole of setup, weighted by bytes.</param>
/// <param name="BytesPerSecond">Live rate, or 0 before one is known.</param>
/// <param name="Remaining">What is left of the WHOLE setup, not just this part.</param>
/// <remarks>
/// THE NUMBERS ARE THE POINT, because the wait is not one length. The same
/// bundle is minutes on a premium handset and most of an hour on a P30 Lite over
/// 48 Mbps — measured on the device, and unchanged by opening eight sockets
/// instead of one, so it is the link and it varies per person. A bare percentage
/// is honest on the fast phone and reads as a hang on the slow one.
/// </remarks>
/// <param name="Phase">
/// What the download service is actually doing. Carried through rather than
/// dropped: verifying a 1.3 GB file takes about a minute on a mid-range phone
/// with no bytes moving, and a screen that can only show a frozen countdown
/// reports that as a hang.
/// </param>
public readonly record struct SetupProgress(
    int Index, int Count, string Title, float Fraction,
    double BytesPerSecond = 0, TimeSpan Remaining = default,
    CircleAI.Core.DownloadPhase Phase = CircleAI.Core.DownloadPhase.Downloading)
{
    /// <summary>A line fit to put on screen: what, how fast, how long left.</summary>
    public string Describe()
    {
        var pct = $"{Fraction * 100:0}%";
        if (BytesPerSecond <= 0) return $"{Title} — {pct}";

        var mbps = $"{BytesPerSecond / (1024 * 1024):0.0} MB/s";
        if (Remaining <= TimeSpan.Zero || Remaining > TimeSpan.FromHours(12))
            return $"{Title} — {pct} · {mbps}";

        // Minutes, not hh:mm:ss. Nobody waiting on a download is counting
        // seconds, and "43 minutes left" is a decision they can act on —
        // put the phone down, or stop and come back on wifi.
        var left = Remaining.TotalMinutes >= 1
            ? $"{Remaining.TotalMinutes:0} min left"
            : "less than a minute left";
        return $"{Title} — {pct} · {mbps} · {left}";
    }
}

/// <summary>One thing this build wants on a device.</summary>
/// <param name="Title">What it gives the person — "the voice", not "MMS TTS".</param>
/// <param name="Modality">Which ability it serves.</param>
/// <param name="Named">
/// A specific catalogue entry, when the choice is not the selector's to make.
/// </param>
/// <param name="Speaks">
/// A language root the model must speak, when the entry is chosen by ability
/// rather than by name. Null lets the selector pick on quality and fit alone,
/// which is right for the ears and the brain and wrong for a voice: the point of
/// asking for a voice in somebody's own language is the language.
/// </param>
public readonly record struct Want(
    string Title, ModelModality Modality, string? Named, string? Speaks = null);

/// <summary>Getting a fresh install to a working assistant, in one tap.</summary>
public static class FirstRun
{
    /// <summary>
    /// What this device needs, in the order that makes it useful soonest.
    /// </summary>
    /// <remarks>
    /// Anything already on disk is skipped, so this doubles as "finish what was
    /// interrupted" — a setup that died halfway through the brain resumes at the
    /// brain rather than starting again from the voice.
    /// </remarks>
    /// <param name="speech">
    /// Whether this BUILD can speak and listen. The chat-only APK ships without
    /// CircleAI.Voice, whisper and the wake loop — none of that code is compiled
    /// in — so fetching a voice, ears and a wake bundle there spends somebody's
    /// data on a hundred and forty megabytes that no line of the binary can open.
    /// The models are real and the catalogue lists them either way; what differs
    /// is whether anything on the phone can use them.
    /// </param>
    /// <param name="declined">
    /// Returns true for a model the person explicitly turned off. Without this the
    /// abilities screen's "Turning it back on downloads it again" becomes a lie in
    /// the other direction: setup would quietly re-fetch, on the next resume, the
    /// thing they just chose to remove.
    /// </param>
    /// <param name="proven">
    /// Models that have loaded on this device before. A brain here that has run here
    /// fills the brain slot even when this moment is too busy for it to fit. Null
    /// knows of none.
    /// </param>
    /// <param name="engines">
    /// The engines this build can load a brain with. Null asks the build
    /// (<see cref="CircleAI.Inference.DeviceModelAssessor.ShippedEngines"/>).
    /// </param>
    public static IReadOnlyList<SetupStep> Plan(
        ModelRegistryService registry, BundleModelLoader loader, DeviceProbe probe,
        bool speech, Func<string, bool>? declined = null, string? language = null,
        Func<string, bool>? proven = null,
        IReadOnlyCollection<CircleAI.Core.ModelEngine>? engines = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(loader);

        // A BRAIN THIS BUILD CANNOT OPEN IS NOT A BRAIN. On the Windows service on
        // 2026-10-19 this slot picked Ternary-Bonsai-2-27B - rank 16, a GGUF - in a
        // build that ships no llama.cpp for Windows, while the runtime selector, which
        // reads the assessed catalogue and so knows the engine, wanted Qwen3.5-4B. The
        // two disagreed, the Bonsai was half down so nothing new was "not started",
        // and the 4B was never fetched: no brain, ever. Chat only - the speech stack's
        // engines are not this list's.
        var brainEngines = engines ?? CircleAI.Inference.DeviceModelAssessor.ShippedEngines();

        // TWO VOICES, BOTH BY NAME, AND NEITHER LEFT TO THE SELECTOR.
        //
        // Asking for "a TTS model that fits" fetched exactly one, and which one
        // depended on quality ranks — the same fit-based guessing that once put a
        // Nepali voice in an English assistant's mouth. Speech needs both, for
        // different reasons: Vits-11ZA is grapheme-driven and right for the ten
        // South African languages, and structurally wrong for English, where it
        // measured 0.17 word error rate against Piper lessac's 0.00 because
        // English spelling cannot be sounded out letter by letter.
        //
        // Named from CircleAISpeaker's own constants so setup cannot fetch one voice
        // while the speaker asks for another. Together they are about 185 MB, or
        // 95 MB once the quantised SA voice is published — next to a 22 GB brain,
        // the English voice is rounding error and it is the difference between an
        // assistant you can act on and one you cannot.
        var wanted = Wanted(speech, language);

        var steps = new List<SetupStep>();

        // A BRAIN'S COMPANIONS - its vision tower and its drafter - when they fit beside it and the
        // engine can read them (Step 4). Planned right after the brain they serve, and only for the
        // brain this device runs or is about to: a tower is no use beside any other.
        void AddCompanions(ModelEntry brain)
        {
            foreach (var companion in CircleAI.Inference.BrainCompanions.ThatFit(brain, registry.AllModels, probe, declined, brainEngines))
            {
                if (loader.ModelPresent(companion.Entry.Name)) continue;
                if (steps.Any(s => string.Equals(s.Model.Name, companion.Entry.Name, StringComparison.OrdinalIgnoreCase))) continue;
                steps.Add(new SetupStep(CompanionTitle(companion.Kind), companion.Entry.Modality, companion.Entry));
            }
        }

        // A BRAIN THAT SEES FOR ITSELF NEEDS NO PICTURE MODEL BESIDE IT (the owner, 2026-12-16: "Yes, swap them"). With its
        // picture file here or on its way, a picture model of its own is not planned: housekeeping takes that one off the
        // device, and planned again it would be fetched and removed by turns.
        bool BrainSees() =>
            steps.Any(s => CircleAI.Inference.BrainCompanions.IsTower(s.Model))
            || registry.AllModels.Any(b => b.Modality == ModelModality.Chat && !b.Retired && loader.ModelPresent(b.Name)
                   && CircleAI.Inference.EngineChoice.CanRun(b, brainEngines)
                   && CircleAI.Inference.BrainCompanions.EyesHere(b, registry.AllModels, loader.ModelPresent) is not null);

        foreach (var (title, modality, named, speaks) in wanted)
        {
            // After the brain in the list, so its picture file is planned by now where it fits.
            if (named is null && modality == ModelModality.Vision && BrainSees()) continue;

            ModelEntry? pick;
            if (named is not null)
            {
                // A NAMED ENTRY IS CHECKED BY NAME, not by modality. The old test
                // asked "is there any model of this modality on disk", which for
                // two voices would have seen the first one land and skipped the
                // second — fetching one voice and reporting both as done.
                if (loader.ModelPresent(named)) continue;
                if (declined is not null && declined(named)) continue;

                pick = registry.AllModels.FirstOrDefault(
                    m => string.Equals(m.Name, named, StringComparison.OrdinalIgnoreCase)
                         && Fits(m, probe));
            }
            else
            {
                // ALREADY THERE IS ALREADY DONE - IN THE LANGUAGE THAT WAS ASKED
                // FOR. Asking only "is there any model of this modality on disk"
                // is right for the ears and the brain, where one is enough, and
                // wrong for a voice requested by language: a phone that already
                // had an English voice would count that as its Japanese one and
                // fetch nothing. Note this asks the loader, not the registry:
                // what matters is bytes on disk, not what we know about.
                // AND PRESENT IS ONLY DONE IF THIS PHONE CAN RUN IT.
                //
                // Measured on the P30, 2026-10-09, on a true cold first run. The
                // plan fetched Qwen3.5-4B - 2.85 GB of weights declaring 3.8 GB of
                // RAM - onto a device reporting 3.867 GB, loading it got the
                // service killed by iAwareF[LowMem], and once CouldEverHold grew
                // the headroom that stopped the crash the phone was left like this:
                //
                //     no model on this device yet - set it up first
                //       (wanted: Qwen3.5-0.8B-MNN; on disk: ..., Qwen3.5-4B-MNN, ...)
                //
                // A chat model WAS on disk, so this slot counted as done and
                // nothing was ever fetched - while the selector refused the only
                // one there and the phone had no brain at all. Bytes on disk are
                // not an ability; a model this device cannot load fills nothing.
                //
                // CouldEverHold, NOT the local Fits, deliberately: Fits also asks
                // FitsStorage, which is about free space for a DOWNLOAD and is
                // meaningless for a model already here - on a nearly full phone it
                // would declare a perfectly good resident model missing and start
                // fetching a second one.
                //
                // Only the by-modality branch, because only it has a substitute to
                // offer. A NAMED entry that is present but unrunnable has nothing
                // to replace it with, so reporting it missing would just produce a
                // row nobody can ever clear.
                //
                // This leaves the unrunnable model on disk taking its 2.85 GB.
                // Saying so and offering to clear it is Part 5 of the plan and is
                // deliberately not done here.
                // AND NOT ONE THIS PHONE HAS ALREADY BEEN KILLED BY, which the
                // first version of this check missed. CouldEverHold is a
                // PREDICTION from declared metadata; `declined` carries the
                // RESULT OF AN ATTEMPT - ModelOffer.NotWorthOffering folds in
                // CrashVerdict's refusals - and a model that aborted this phone
                // still satisfies the prediction perfectly well.
                //
                // Measured on the P30 on 2026-10-10. After the kills, every
                // chat model on disk was refused, so the selector correctly
                // found none and said:
                //
                //   no model on this device yet - set it up first
                //     (wanted: Qwen3-0.6B-MNN; on disk: Qwen3.5-0.8B,
                //      Qwen3.5-2B, Qwen3.5-4B, ...)
                //
                // and the plan STILL counted the brain slot as filled by those
                // same refused models - so nothing fetched the one the phone
                // could actually run. A refusal the offer path ignores is a
                // refusal that cannot heal anything.
                //
                // AND A RETIRED MODEL FILLS NOTHING. "Nothing less than Qwen3.5 is the
                // LLM": on the P30 a complete Qwen3-0.6B counted as the brain, so this
                // slot was done and Qwen3.5 was never fetched - the second half of why
                // that phone ran a lesser model for a week.
                // AND NOT A BRAIN'S COMPANION (Step 4): a vision tower is not "the eyes" and a
                // drafter is not "the brain" - each is fetched for its own brain, below, or not at all.
                // AND A ROW THE C# ENGINE CANNOT READ AS A MODEL OF ITS OWN IS NOT ELIGIBLE, WHATEVER
                // ITS MODALITY (EngineChoice.Opens): the Bonsai 2 fleet's drafters are catalogued
                // before their code lands, and the eyes slot takes any Vision row.
                var eligible = registry.AllModels
                    .Where(m => m.Modality == modality && !m.Retired)
                    .Where(m => CircleAI.Inference.EngineChoice.Opens(m, brainEngines))
                    .Where(m => speaks is null || SpeaksIt(m, speaks))
                    .Where(m => declined is null || !declined(m.Name))
                    .Where(m => !CircleAI.Inference.BrainCompanions.IsCompanion(m))
                    .ToList();

                var presentHoldable = eligible
                    .Where(m => CircleAI.Inference.ModelFit.CouldEverHold(m, probe)
                                && loader.ModelPresent(m.Name))
                    .ToList();

                if (modality != ModelModality.Chat && presentHoldable.Count > 0)
                    continue;

                if (modality == ModelModality.Chat)
                {
                    // THE BRAIN IS CHOSEN THE WAY THE RUNTIME CHOOSES IT: the best
                    // that fits this phone RIGHT NOW, else the smallest it could ever
                    // hold - ModelChoice's rule, the selector's NothingFits and the
                    // service's installed-model fallback, one answer in four places.
                    //
                    // Ranking by quality among everything it could EVER hold - this
                    // slot's old rule - picks Qwen3.5-2B for the P30: 1.9 GB against
                    // a 2.37 GB ceiling. Loading that 2B with ~1 GB free is what set
                    // off the system-wide low-memory kills on 2026-10-10. So this
                    // would download 1.39 GB to crash the phone, twice, before the
                    // two-strike rule refused it and the 0.8B was fetched after all.
                    // AND BY THE RULE THE SELECTOR USES (ModelChoice.Best): the Bonsai 2
                    // fleet first, then rank - no speed gate (the owner, 2026-11-04).
                    //
                    // AND ONE THAT ANSWERS AT ONCE: the memory free now is asked of every brain, one the engine reads
                    // from flash included (2026-11-13). ModelFit.Fits(m, probe) asks such a brain only for room on
                    // flash - right for the selector and for the upgrade, which may want the 27B on a 3.6 GB phone -
                    // and through it a fresh phone with room planned 5.9 GB of the 27B as its FIRST brain: a word every
                    // 26 to 80 seconds on a P30, nothing else there to answer, until an index it had not begun passed
                    // its check. "Just like updating an OS" (the owner): the phone answers while the best brain is
                    // fetched and indexed behind it. So the first brain is the best that fits the memory free now,
                    // and the best one the flash holds is the upgrade (ModelChoice.Upgrade).
                    pick = CircleAI.Inference.ModelChoice.Best(
                               eligible.Where(m => CircleAI.Inference.ModelFit.Fits(m, probe.UsableRamGb, probe.StorageFreeGb)))
                        ?? CircleAI.Inference.ModelChoice.SmallestEverHeld(
                               eligible.Where(m => CircleAI.Inference.ModelFit.FitsStorage(m, probe.StorageFreeGb)),
                               probe);

                    // DONE ONLY IF A BRAIN HERE CAN ACTUALLY BE THE BRAIN: the one the
                    // rule just picked, one that fits this phone right now, or one that
                    // has loaded on it before. "Could ever hold" alone counted a
                    // Qwen3.5-2B as the P30's brain - 1.9 GB against a 2.37 GB ceiling -
                    // and that is the model whose load set off the low-memory kills on
                    // 2026-10-10. With it on disk the 0.8B would never have been
                    // fetched, the fallback would have loaded the 2B again, and two
                    // strikes later the phone would have had no brain and nothing
                    // fetching one.
                    var runs = pick is not null && loader.ModelPresent(pick.Name)
                        ? pick
                        : presentHoldable
                            .Where(m => CircleAI.Inference.ModelFit.FitsRam(m, probe.UsableRamGb)
                                        || (proven is not null && proven(m.Name)))
                            .OrderByDescending(m => m.QualityRank)
                            .FirstOrDefault();

                    if (runs is not null)
                    {
                        // THE BRAIN IS HERE; ITS EYES AND ITS DRAFTER MAY NOT BE (Step 4). AND THEY ARE THE TALKING BRAIN'S: a
                        // picture goes to the brain that holds the conversation, the best one the device keeps whole in RAM
                        // (the supervisor's rule for its floor), not to a bigger one beside it that is read from flash. The
                        // P30 holds the 2B, the 9B and the 27B, and each of them has eyes of its own.
                        AddCompanions(CircleAI.Inference.ModelChoice.Best(
                            presentHoldable.Where(m => CircleAI.Inference.ModelFit.CouldKeepInRam(m, probe))) ?? runs);
                        continue;
                    }

                    // ONE BRAIN, AND ITS COMPANIONS RIGHT BEHIND IT. Which brain comes first in the
                    // download queue is the fetcher's call (FirstBrain): the brain is lifted ahead of
                    // the long tail of voices, so the person can talk within minutes.
                    if (pick is not null)
                    {
                        // THE BRAIN IS THE FAMILY, NOT THE PACKING. Best picks the packing this
                        // device decodes fastest ("...-4B-PQ2_0", a larger file); the store, the
                        // best-installed pick and the log name AND size the brain by its family
                        // ("...-4B"), the folder it lands in - and that pick reads a device-measured
                        // static, so carrying it here would size the step by a packing that varies by
                        // device and, in the suite, by run order. So the step carries the family's
                        // primary row (BrainCompanions.Canonical) - its name and its own sizes - and
                        // the fetch resolves it to this device's packing (BundleModelLoader).
                        // AddCompanions asks the real pick.
                        steps.Add(new SetupStep(title, modality,
                            CircleAI.Inference.BrainCompanions.Canonical(
                                CircleAI.Inference.BrainCompanions.Family(pick), eligible, pick)));
                        AddCompanions(pick);
                    }
                    continue;
                }
                else
                {
                    // The same choice the abilities screen makes, deliberately: best
                    // that fits, smallest among equals. Two places asking "which
                    // model" and disagreeing would mean setup installs one thing and
                    // the screen reports another.
                    pick = eligible
                        .Where(m => Fits(m, probe))
                        .OrderByDescending(m => m.QualityRank)
                        .ThenBy(m => m.MinRamGb)
                        .FirstOrDefault();
                }
            }

            // NO ENTRY IS NOT AN ERROR HERE. A phone too small for any chat model
            // still gets a voice and ears, and should be set up that far rather
            // than refused outright. The screen keeps saying what is missing.
            if (pick is not null) steps.Add(new SetupStep(title, modality, pick));
        }

        // ── AND THEN EVERYTHING ELSE THIS DEVICE HAS THE RESOURCES FOR ──────────
        //
        // ALL MODELS, BY DEFAULT - the owner's rule, 2026-10-24. The list above is
        // one model per ability, which made the phone useful soonest and then
        // STOPPED: seven entries out of a catalogue of ninety. Everything else sat
        // behind a "Turn on" button on the abilities screen, which is a chore wearing
        // the word "ability", and the home screen meanwhile claimed seventy-odd
        // languages spoken out loud on a phone holding three voices.
        //
        // THE ORDER IS THE WHOLE DESIGN AND IT DOES NOT CHANGE. The ability slots
        // stay first, in their existing order, so the voice, the ears, the wake word
        // and the brain still land in the first minutes and the loading screen still
        // hands over early. What follows is the rest, SMALLEST FIRST, so each
        // additional language or ability arrives as soon as it can rather than
        // waiting behind the largest download on the phone.
        //
        // RESOURCES ARE THE ONLY FILTER, and they are the same filter the ability
        // slots already use (Fits: this device could hold it, and there is room for it
        // now). A model this phone cannot run is not a model for this phone; nothing
        // else is withheld.
        //
        // EXCEPT THE BRAIN, AND THAT IS THE ONE RULE RATHER THAN AN EXCEPTION TO IT.
        //
        // "Is this the best model given the resources we have?" is the whole of how a
        // model is chosen here. For every other modality the answer is additive: a
        // second voice is a language this phone could not speak, a second wake word is
        // a phrase it could not hear, better eyes see more. Each one is a capability
        // the device gains, so all of them are the answer.
        //
        // A second BRAIN is not a capability. One is loaded at a time and the best one
        // wins; the rest are alternatives that will never be chosen while it is there,
        // and they are gigabytes each. On the P30 the looser "could ever hold" rule
        // picks Qwen3.5-2B - 1.9 GB against a 2.37 GB ceiling - and loading it is what
        // set off the system-wide low-memory kills on 2026-10-10. Fetching it anyway,
        // to sit on disk unloadable beside the 0.8B that works, is not "all models";
        // it is a worse answer to the only question being asked.
        //
        // So the brain slot above fetches the best brain for this device, and a better
        // one arrives when the hourly review says it is now the better answer.
        //
        // AND NOTHING IS FETCHED TWICE. Anything already planned above, or already on
        // disk, is skipped - ModelSetup's loops skip present models too, so this is
        // belt and braces rather than the only guard.
        var planned = new HashSet<string>(steps.Select(s => s.Model.Name), StringComparer.OrdinalIgnoreCase);

        // AND NO COMPANION OF ANOTHER BRAIN: a tower or a drafter is fetched for the brain this
        // device runs, above, and is dead weight beside any other. Nor a picture model beside a brain that sees.
        var brainSees = BrainSees();
        var rest = registry.AllModels
            .Where(m => !m.Retired)
            .Where(m => !brainSees || !CircleAI.Inference.BrainCompanions.IsStandaloneEyes(m))
            .Where(m => m.Modality != ModelModality.Chat)
            .Where(m => !CircleAI.Inference.BrainCompanions.IsCompanion(m))
            .Where(m => CircleAI.Inference.EngineChoice.Opens(m, brainEngines))
            .Where(m => !planned.Contains(m.Name))
            .Where(m => declined is null || !declined(m.Name))
            .Where(m => !loader.ModelPresent(m.Name))
            .Where(m => Fits(m, probe))
            .OrderBy(m => m.TotalBytes)
            .ToList();

        // AND ONLY WHILE THEY FIT TOGETHER (2026-12-17). Each was asked whether it fits by itself, and by itself each one does:
        // on AngelDust 77 downloads, 8.4 GB of them, were planned for a phone with 12.5 GB free, most of them voices for
        // languages nobody there speaks. What the phone can spare is shared out: the list above first, then these, smallest
        // first, until it is used up. THE LIST ABOVE IS NOT HELD TO IT: a phone that is nearly full still gets its brain, its
        // ears and its voice. A language left out here arrives when somebody chooses it.
        var room = CircleAI.Inference.DeviceModelAssessor.RoomToSpare(probe) is { } spare
            ? spare - steps.Sum(s => s.Model.TotalBytes)
            : long.MaxValue;
        foreach (var m in rest)
        {
            if ((room -= m.TotalBytes) < 0) break;
            steps.Add(new SetupStep(TitleFor(m), m.Modality, m));
        }

        return steps;
    }

    /// <summary>The words for a brain's companion on a setup screen.</summary>
    public static string CompanionTitle(CircleAI.Inference.CompanionKind kind) => kind switch
    {
        CircleAI.Inference.CompanionKind.VisionTower => "the brain's eyes",
        _                                            => "faster answers",
    };

    /// <summary>
    /// What to call any catalogued model where a person reads it - a progress row for a download
    /// nobody planned with a title, say. The plan's own words where it has them.
    /// </summary>
    public static string TitleOf(ModelEntry model)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (CircleAI.Inference.BrainCompanions.IsTower(model)) return CompanionTitle(CircleAI.Inference.CompanionKind.VisionTower);
        if (CircleAI.Inference.BrainCompanions.IsDrafter(model)) return CompanionTitle(CircleAI.Inference.CompanionKind.Drafter);
        return model.Modality == ModelModality.Chat ? "the brain" : TitleFor(model);
    }

    /// <summary>The first brain a plan fetches - the one a fetcher lifts to the head of its queue.</summary>
    public static string? FirstBrain(IEnumerable<SetupStep> steps)
    {
        ArgumentNullException.ThrowIfNull(steps);
        return steps.FirstOrDefault(s => s.Modality == ModelModality.Chat
                                         && !CircleAI.Inference.BrainCompanions.IsCompanion(s.Model))
                    .Model?.Name;
    }

    /// <summary>What to call a model on a setup screen, when it is not an ability slot.</summary>
    /// <remarks>
    /// WHAT IT GIVES THE PERSON, NOT ITS FILENAME - the rule the ability titles
    /// already follow ("the ears", not "Whisper-tiny"). These rows are the long tail:
    /// the other voices, the other brains, the models nobody named. A row reading
    /// "Vits-11ZA-int8" tells somebody watching a progress bar nothing they can act
    /// on; "another voice" tells them what their phone is getting.
    /// </remarks>
    private static string TitleFor(ModelEntry m) => m.Modality switch
    {
        ModelModality.Tts      => m.Language is { Length: > 0 } tag && Root(tag) is { } root
                                      ? VoiceTitle(root)
                                      : "another voice",
        ModelModality.Asr      => "better ears",
        ModelModality.WakeWord => "another wake word",
        ModelModality.Vision   => "better eyes",
        ModelModality.Chat     => "another brain",
        ModelModality.SpeakerEmbedding => "another way to tell voices apart",
        ModelModality.Embedding => "another way to search by meaning",
        _                      => m.Name,
    };

    /// <summary>
    /// Everything this build wants on a device, in the order that makes it
    /// useful soonest.
    /// </summary>
    /// <remarks>
    /// ONE LIST, TWO READINGS. Plan filters it down to what still has to be
    /// fetched; Census reports all of it with what is present. Written twice
    /// they would drift, and a setup screen that names a capability the census
    /// does not is the same failure as the language count and the model choice
    /// before it.
    /// </remarks>
    private static List<Want> Wanted(bool speech, string? language = null)
    {
        var wanted = new List<Want>();
        if (speech)
        {
            wanted.Add(new("the English voice", ModelModality.Tts, VoiceNames.English));
            // "the local voice" said nothing: local to where, and in what? These
            // titles exist to say what the download GIVES somebody - "the voice",
            // not "MMS TTS" - and this one is the reason to want the app at all.
            // Vits-11ZA is multi-speaker across eleven South African languages;
            // naming that is both more honest and a better argument than "local".
            wanted.Add(new("the South African voices", ModelModality.Tts, VoiceNames.SouthAfrican));

            // AND A VOICE FOR THE LANGUAGE THIS PHONE IS ACTUALLY SET TO.
            //
            // THE TWO ABOVE ARE FIXED, AND THAT WAS THE BIAS. Their reasons are
            // real and technical - Vits-11ZA is grapheme-driven and right for the
            // South African languages, structurally wrong for English, which is
            // why English is fetched separately - but between them they describe
            // one market. Every other phone on earth downloaded those two, got a
            // voice in neither of its own languages, and was then shown a loading
            // screen presenting the result as what it could do.
            //
            // Seen on a P30 running on Japan time with Japanese on the translate
            // screen: "the English voice / the South African voices", and no
            // Japanese anywhere.
            //
            // ADDED, NOT SUBSTITUTED. English stays because it is the language the
            // rest of the app falls back to, and the South African set stays
            // because it is what this app is for; a phone in Lagos or Osaka now
            // also gets its own. Skipped when the phone's language is already one
            // of the two, so the common case fetches exactly what it did before.
            var mine = Root(language);
            if (mine is not null && !AlreadySpoken(mine))
                wanted.Add(new(VoiceTitle(mine), ModelModality.Tts, null, Speaks: mine));

            wanted.Add(new("the ears",      ModelModality.Asr,      null));
            wanted.Add(new("the wake word", ModelModality.WakeWord, null));
        }
        wanted.Add(new("the brain", ModelModality.Chat, null));

        // EVERY ABILITY THE SCREEN OFFERS ARRIVES BY ITSELF. Vision was the one
        // capability this list never asked for, so Seeing sat behind a "Turn on"
        // button on a phone that had already fetched the voice, the ears, the
        // wake word and the brain without being asked. A list of abilities where
        // one of them is a chore is a list with a hole in it.
        wanted.Add(new("the eyes", ModelModality.Vision, null));

        // AND SEARCH THAT KNOWS WHAT A LINE MEANS (OPEN-GAPS A7). Words already work with
        // nothing installed, so this is the second opinion - and at 433 MB it is fetched only
        // where it fits with room to spare: its catalogue row asks for 3 GB free, so a phone
        // short of space keeps its words-only search rather than giving the space up.
        wanted.Add(new("search by meaning", ModelModality.Embedding, null));

        // AND WHO SAID WHAT IN A RECORDING (OPEN-GAPS A3). Diarisation was written, tested and
        // had no model, so every transcript of a meeting came back as one voice. Last, because
        // it is 27 MB that only a transcribed recording uses; speech builds only, because the
        // chat-only APK cannot transcribe at all.
        if (speech)
            wanted.Add(new("who said what", ModelModality.SpeakerEmbedding, null));

        return wanted;
    }

    /// <summary>Whether a catalogue entry claims to speak a language.</summary>
    /// <remarks>
    /// COMPARED ON THE LANGUAGE, NOT THE TAG. Entries carry comma-separated tags
    /// and some are regional - "es-ES", "pt-BR" - so a phone set to "es" must
    /// still find the Spanish voice. The same rule the wake phrase table needed,
    /// for the same reason.
    /// </remarks>
    private static bool SpeaksIt(ModelEntry entry, string root) =>
        (entry.Language ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(t => Root(t))
            .Any(t => string.Equals(t, root, StringComparison.OrdinalIgnoreCase));

    /// <summary>The language part of a tag, lowercased; null when there is none.</summary>
    private static string? Root(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        var root = tag.Split('-', '_')[0].Trim().ToLowerInvariant();
        return root.Length == 0 ? null : root;
    }

    /// <summary>Whether the two fixed voices already cover a language.</summary>
    /// <remarks>
    /// The South African bundle's own catalogue entry is the authority on what it
    /// speaks, but Wanted runs without a registry - it is the list, not a lookup -
    /// so the tags are stated here. They are the eleven official languages of
    /// South Africa, which is a fact about a country rather than about a file, and
    /// it does not drift the way a model's contents can.
    /// </remarks>
    private static bool AlreadySpoken(string root) =>
        root is "en" or "af" or "zu" or "xh" or "nso" or "tn" or "st" or "ts" or "ss" or "ve" or "nr";

    /// <summary>"the Japanese voice", from the app's own language table.</summary>
    /// <remarks>
    /// NAMED, NOT "your language". The row sits beside "the English voice" and
    /// "the South African voices" and would read as an afterthought without its
    /// own name - which is precisely the impression being corrected. Falls back to
    /// the tag when the table has no entry, because a bare code is still more use
    /// than a pronoun.
    /// </remarks>
    private static string VoiceTitle(string root) =>
        $"the {SampleLanguages.Find(root)?.Name ?? root} voice";

    /// <summary>
    /// What this phone can do, and what it is still missing.
    /// </summary>
    /// <remarks>
    /// THE SAME LIST PLAN WALKS, unfiltered. Plan answers "what still has to be
    /// fetched"; this answers "what is here" - and they are two readings of one
    /// list rather than two lists that could disagree. A census that named a
    /// capability setup did not know about, or missed one it was fetching, would
    /// be the same failure this app has had four times over: one fact, two owners.
    ///
    /// It is what somebody sees while waiting. Aether opens by telling you which
    /// radios your phone has and which it does not, and the seconds you were
    /// going to spend anyway become the only moment you would ever read it. The
    /// point is the same here: on a cheap phone more is missing, and the people
    /// most likely to be missing something are exactly who this is for.
    /// </remarks>
    public static CapabilityCensus Census(
        ModelRegistryService registry, BundleModelLoader loader, DeviceProbe probe,
        bool speech, Func<string, bool>? declined = null, string? language = null,
        Func<string, bool>? proven = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(loader);

        // ONE ROW A TITLE, THE FIRST STEP THAT CARRIES IT. The long tail gives several models the
        // same words ("another voice", "better ears"), and a dictionary built straight off the plan
        // threw on the second one - so the census of a phone with two such downloads still owed
        // came back as an exception instead of rows.
        var missing = Plan(registry, loader, probe, speech, declined, proven: proven)
            .GroupBy(s => s.Title, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Model, StringComparer.OrdinalIgnoreCase);

        var rows = new List<CapabilityRow>();
        foreach (var (title, modality, named, _) in Wanted(speech, language))
        {
            if (missing.TryGetValue(title, out var wanted))
            {
                // HOW FAR IT GOT, NOT JUST THAT IT IS NOT HERE. An interrupted
                // download is resumable and says so; one that never started says
                // that instead. They are different offers to a person - carry on,
                // or begin - and they used to read identically.
                var (have, _) = loader.Progress(wanted.Name);
                rows.Add(new CapabilityRow(
                    title, false, wanted.TotalBytes,
                    have > 0 ? Gb(have) + " of " + Gb(wanted.TotalBytes) + " here - it will carry on"
                             : "not on this phone yet",
                    have));
                continue;
            }

            // Present. The size is what is actually on disk for it, and the
            // detail is what it means HERE rather than what the catalogue says
            // it could mean somewhere else.
            var entry = named is not null
                ? registry.AllModels.FirstOrDefault(m =>
                      string.Equals(m.Name, named, StringComparison.OrdinalIgnoreCase))
                // Not a retired one: the P30's census reported "the brain" as the
                // Qwen3-0.6B on disk, because it is the registry's first chat entry.
                : registry.AllModels.FirstOrDefault(m =>
                      m.Modality == modality && !m.Retired && loader.ModelPresent(m.Name));

            rows.Add(new CapabilityRow(title, true, entry?.TotalBytes ?? 0,
                                       Detail(entry, modality, language)));
        }

        // AND EVERYTHING ELSE THAT IS ACTUALLY ON THE PHONE.
        //
        // THE CENSUS READ THE PLAN, NOT THE DISK. Wanted names two voices, so a
        // phone carrying thirty-two of them reported "5 of 5 on this phone" over
        // a list that mentioned eleven languages. Every row was true and the
        // screen as a whole was wrong, which is the harder kind: the person had
        // downloaded thirty more voices and the one screen whose entire job is
        // saying what this handset can do never mentioned them.
        //
        // That is the same mistake this file already names twice - one fact, two
        // owners - with the plan standing in for the disk. The plan answers "what
        // still has to be fetched" and is the wrong question to ask about what is
        // here.
        //
        // ONE ROW, NOT THIRTY. Naming every voice would bury the four capabilities
        // this screen exists to report, and the screen's own rule is that a count
        // must not outrun what it shows - so the count and the languages it buys
        // are both on the row, and the row is about the surplus rather than
        // pretending the named two are all there is.
        if (speech)
        {
            var present = registry.AllModels
                .Where(m => m.Modality == ModelModality.Tts && loader.ModelPresent(m.Name));

            if (OtherVoices(present, Wanted(speech, language), language) is { } surplus)
                rows.Add(surplus);
        }

        return new CapabilityCensus(rows, rows.Count(r => r.Present), rows.Count);
    }

    /// <summary>Gigabytes, because nobody counts a download in bytes.</summary>
    private static string Gb(long bytes)
        => bytes >= 1_000_000_000
            ? (bytes / 1_000_000_000d).ToString("0.#") + " GB"
            : (bytes / 1_000_000d).ToString("0") + " MB";

    /// <summary>The row for voices that are here but were never in the plan.</summary>
    /// <remarks>
    /// SEPARATED FROM THE DISK ON PURPOSE, so it can be tested. Deciding which
    /// voices are surplus and what to say about them is the part that was wrong;
    /// reading whether a file is on disk is BundleModelLoader's job and is
    /// exercised elsewhere. Keeping them in one method would have made this
    /// testable only by writing sixty-megabyte anchor files into a temp folder,
    /// which is how a rule ends up with no test at all — as the whole of this
    /// file did, despite its header saying it was moved here to be testable.
    /// <para>
    /// BOTH NUMBERS ON THE ROW, because they answer different questions. The
    /// count is what was downloaded; the languages are what it can be understood
    /// in, and the second is the one that matters to somebody wondering whether
    /// their language is in there. They are not the same number — one
    /// multi-speaker bundle carries eleven languages by itself.
    /// </para>
    /// </remarks>
    /// <param name="presentVoices">Every TTS model actually on this device.</param>
    /// <param name="wanted">The plan's own list, whose named voices already have rows.</param>
    /// <returns>The row, or null when the plan already accounts for everything.</returns>
    public static CapabilityRow? OtherVoices(
        IEnumerable<ModelEntry> presentVoices, IEnumerable<Want> wanted, string? mine = null)
    {
        ArgumentNullException.ThrowIfNull(presentVoices);
        ArgumentNullException.ThrowIfNull(wanted);

        var already = wanted
            .Where(w => w.Modality == ModelModality.Tts && w.Named is not null)
            .Select(w => w.Named!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var extra = presentVoices
            .Where(m => m.Modality == ModelModality.Tts && !already.Contains(m.Name))
            .ToList();

        if (extra.Count == 0) return null;

        // NAMED, LIKE EVERY OTHER VOICE ROW. This said "9 more, 4 languages",
        // which tells somebody a size and not a single thing they might have
        // opened the screen to find out. The count moves to the TITLE, where it
        // belongs - it is what the row IS - and the languages take the detail,
        // where the other voice rows put theirs.
        var languages = Languages(
            string.Join(',', extra.Select(v => v.Language).Where(l => !string.IsNullOrWhiteSpace(l))),
            mine);

        var title = extra.Count == 1 ? "one more voice" : $"{extra.Count} more voices";

        return new CapabilityRow(title, true, extra.Sum(m => m.TotalBytes), languages);
    }

    /// <inheritdoc cref="Wanted(bool)"/>
    /// <remarks>Exposed so a test can pass the real plan rather than a copy of it.</remarks>
    public static IReadOnlyList<Want> WantedFor(bool speech, string? language = null)
        => Wanted(speech, language);

    /// <summary>What being present actually gets somebody.</summary>
    /// <remarks>
    /// A COUNT OF LANGUAGES THAT SPEAK, not of languages catalogued. Home has
    /// claimed 78 - what the registry says this handset could plan for - while
    /// the two voices actually installed cover about twelve. A screen whose whole
    /// job is being checkable cannot repeat that.
    /// </remarks>
    private static string Detail(ModelEntry? entry, ModelModality modality, string? mine) =>
        entry is null ? "here"
        : modality == ModelModality.Tts ? Languages(entry.Language, mine)

        // THE VAGUEST ROW ON THE SCREEN, once the voices started naming things.
        // "the wake word — here" says the bytes arrived and nothing else, on a
        // capability that answers in thirty-two languages. What somebody wants to
        // know is whether it will answer THEM, which is a question about
        // language, and it is the same question the voice rows now answer.
        //
        // Read from the shipped phrase table rather than from the owner's chosen
        // phrase: the choice lives in the app's own store, and a census reaching
        // for it would be the fifth owner of one fact - which is the failure this
        // screen has already been fixed for twice tonight. Coverage is a property
        // of the build and cannot go stale under it.
        : modality == ModelModality.WakeWord
            ? Languages(string.Join(',', BuiltInWakePhrases.Phrases.Keys), mine)

        : "here";

    /// <summary>The languages a voice speaks, named, the owner's first.</summary>
    /// <remarks>
    /// NAMED, NOT COUNTED. The row used to read "10 languages", which is a number
    /// somebody has to take on trust about the one thing they might actually be
    /// checking: whether their own language is in there. "10 languages" and "10
    /// languages, none of them yours" look identical, and on a phone set to
    /// Japanese the second was the true one.
    /// <para>
    /// THE OWNER'S LANGUAGE FIRST, for the same reason. If it is in the bundle it
    /// is the first word on the row rather than the seventh, and if it is absent
    /// that is now visible instead of hidden behind a count.
    /// </para>
    /// <para>
    /// Three then "+n more", because the row is one line on a phone. The cap is
    /// about the width of a screen, not about how much is true - which is why
    /// what it hides is stated rather than dropped.
    /// </para>
    /// </remarks>
    private static string Languages(string? tags, string? mine, int show = 3)
    {
        var roots = (tags ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(Root)
            .Where(r => r is not null)
            .Select(r => r!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (roots.Count == 0) return "here";

        var owner = Root(mine);
        var ordered = roots
            .OrderByDescending(r => owner is not null
                                 && string.Equals(r, owner, StringComparison.OrdinalIgnoreCase))
            .ThenBy(LanguageName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var named = ordered.Take(show).Select(LanguageName).ToList();
        var rest = ordered.Count - named.Count;

        return rest > 0
            ? $"{string.Join(", ", named)} +{rest} more"
            : string.Join(", ", named);
    }

    /// <summary>A language's name, from the app's own table; the tag if it has none.</summary>
    /// <remarks>
    /// A BARE ROOT AGAINST A REGIONALISED TABLE. The catalogue carries es-ES and
    /// es-MX and no plain "es", so a wake phrase or a voice tagged "es" printed
    /// as the bare code - "es, pt, nl" sitting on a screen between "isiZulu" and
    /// "Japanese", which reads as a bug rather than as a language.
    /// <para>
    /// The regional name is trimmed to its base. A phrase that covers Spanish
    /// generally should not claim to be Spanish (Spain), and the first entry for
    /// a root is the unmarked one - nl-NL "Dutch" before nl-BE "Flemish".
    /// </para>
    /// <para>
    /// Caught by a test asserting every wake language has a name to show. The
    /// same trap is already recorded in BuiltInWakePhrasesTests, where an
    /// assertion demanding the tag appear verbatim passed only because none of
    /// the original five languages had a regional form.
    /// </para>
    /// </remarks>
    private static string LanguageName(string root)
    {
        if (SampleLanguages.Find(root) is { } exact) return exact.Name;

        var regional = SampleLanguages.All
            .Where(p => string.Equals(Root(p.Key), root, StringComparison.OrdinalIgnoreCase))
            .Select(p => p.Value?.Name)
            .FirstOrDefault(n => !string.IsNullOrWhiteSpace(n));

        if (regional is null) return root;

        var bracket = regional.IndexOf(" (", StringComparison.Ordinal);
        return bracket > 0 ? regional[..bracket] : regional;
    }

    /// <summary>Fetches the plan, reporting progress across the whole of it.</summary>
    /// <remarks>
    /// Progress is WEIGHTED BY BYTES, not by step. Four equal-looking steps where
    /// one is nine tenths of the download produce a bar that races to 75% and then
    /// appears to hang for four minutes, which reads as broken. Weighted, it moves
    /// at roughly the speed of the download the whole way.
    /// </remarks>
    public static async Task RunAsync(
        BundleModelLoader loader, IReadOnlyList<SetupStep> steps,
        IProgress<SetupProgress>? progress, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(loader);
        ArgumentNullException.ThrowIfNull(steps);
        if (steps.Count == 0) return;

        var total = Math.Max(1L, steps.Sum(s => s.Model.TotalBytes));
        long done = 0;

        for (var i = 0; i < steps.Count; i++)
        {
            ct.ThrowIfCancellationRequested();

            var step  = steps[i];
            var start = done;
            var index = i;

            var inner = new Progress<CircleAI.Core.DownloadProgress>(p =>
            {
                var doneNow  = start + step.Model.TotalBytes * Math.Clamp(p.Ratio, 0, 1);
                var fraction = (float)(doneNow / total);

                // ETA ACROSS THE WHOLE OF SETUP, not just this file. The download
                // service knows how long the current file has left; a person
                // wants to know when they can use the phone, which is when the
                // LAST byte lands. Extrapolated from the live rate over
                // everything still outstanding.
                var left = p.BytesPerSecond > 0
                    ? TimeSpan.FromSeconds((total - doneNow) / p.BytesPerSecond)
                    : TimeSpan.Zero;

                progress?.Report(new SetupProgress(
                    index, steps.Count, step.Title, fraction, p.BytesPerSecond, left, p.Phase));
            });

            await Task.Run(() => loader.DownloadModelAsync(step.Model.Name, inner, ct), ct)
                      .ConfigureAwait(false);

            done += step.Model.TotalBytes;
            progress?.Report(new SetupProgress(
                index, steps.Count, step.Title, done / (float)total,
                Phase: CircleAI.Core.DownloadPhase.Complete));
        }
    }

    /// <summary>Whether this model can run on this phone at all.</summary>
    /// <remarks>
    /// IT SAID "IDENTICAL TO THE ABILITIES SCREEN'S RULE" AND WAS A COPY OF IT. That
    /// sentence is the whole defect: a rule worth calling identical is a rule worth
    /// calling, and this one drifted the moment the other was fixed. ModelFit learned
    /// to refuse an unmeasured mmap discount, ModelChoice was pointed at it, and this
    /// - which builds the SETUP PLAN, the list a person actually taps - kept comparing
    /// MinRamGb straight against usable RAM.
    /// <para>
    /// So the abilities screen offered a 1.4 GB model while the download it started
    /// ground through a 21.2 GB one, on a 7.6 GB phone. Eight copies of this rule have
    /// existed; ModelFit replaced six, ModelChoice was the seventh, this was the
    /// eighth. ModelFitTests now asserts all three surviving callers agree.
    /// </para>
    /// <para>
    /// It still depends on the platform memory probe being installed - unwired,
    /// DeviceProbe reports the GC heap (~100 MB) and every model is refused. See
    /// AndroidDeviceMemory.Install.
    /// </para>
    /// </remarks>
    /// <summary>
    /// Whether a model is worth OFFERING on this phone - a different question
    /// from whether it can be loaded this second.
    /// </summary>
    /// <remarks>
    /// THIS USED TO BE ModelFit.Fits AND IT DEADLOCKED A PHONE. Fits gates on
    /// DeviceProbe.UsableRamGb, which is derived from FREE ram, and a download
    /// decision has no business depending on what is spare this second. Measured
    /// on the P30 on 2026-10-09, with an empty model directory:
    ///
    ///   service starts, assesses the catalogue with ~750 MB free -> 6 compatible
    ///   service finishes loading, ~200 MB free
    ///   Setup asks for a plan -> Fits refuses everything -> plan is empty
    ///   screen says "Everything it needs is already here. [Nothing to fetch]"
    ///
    /// So the phone could not fetch the models it needed BECAUSE it had no free
    /// RAM, and a large part of the free RAM was gone because the service that
    /// would do the fetching was resident. It could not heal itself, and the one
    /// screen that exists to fix that reported success.
    ///
    /// You do not need a gigabyte of free RAM to DOWNLOAD a gigabyte. You need
    /// disk. RAM is the question at load time, and CrashVerdict plus the selector
    /// are what answer it then.
    ///
    /// SO THE OFFER ASKS TWO DURABLE QUESTIONS INSTEAD:
    ///   CouldEverHold - could this handset EVER run this, against TOTAL ram.
    ///                   Crude on purpose and therefore stable. It still refuses
    ///                   the 22.8 GB MoE on a 7.6 GB phone, which is the Circle OS
    ///                   disaster this whole gate was tightened for - "the offer
    ///                   was the defect" - and it admits a 2 B that Fits refused
    ///                   at 1.8 GB free while the file sat on disk.
    ///   FitsStorage   - can the bytes actually land, against FREE disk. Volatile
    ///                   by nature and correct here: free space is exactly the
    ///                   right question for a download.
    /// </remarks>
    static bool Fits(ModelEntry m, DeviceProbe probe)
        => CircleAI.Inference.ModelFit.CouldEverHold(m, probe)
        && CircleAI.Inference.ModelFit.FitsStorage(m, probe.StorageFreeGb);
}
