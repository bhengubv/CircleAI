// CatalogueHousekeeping.cs
//
// "If a better model is found, housekeeping kicks in and a new model checks in."
// This is the reclaim half: an INFERIOR model that has been SUPERSEDED by a better
// one already on the device is clutter, and on a phone it is clutter that costs
// real storage. The user's example: a P30 holding both Qwen3-0.6B (quality 6) and
// Qwen3.5-0.8B (quality 7) — the 0.6B "should not be there, it is inferior."
//
// THE POLICY IS DELIBERATELY CONSERVATIVE, because a delete is irreversible and a
// re-download costs data on exactly the users this product is for. A model M is
// reclaimed ONLY when every one of these holds:
//   1. M is installed (a complete download — installed.json present).
//   2. Another INSTALLED model K of the SAME modality is the better brain, by the
//      one rule every pick uses (ModelChoice.Better: the Bonsai 2 fleet first, then
//      quality).
//   3. K is not dramatically larger than M (K.TotalBytes <= M.TotalBytes * FACTOR),
//      so keeping M offers no real FIT advantage — a genuinely smaller "it least
//      fits" fallback is NOT reclaimed. (TotalBytes, not MinRamGb: an MoE's MinRamGb
//      is its active-expert footprint, which would wrongly make a 22 GB model look
//      "similar size" to a 1 GB one.)
//   4. Either K is compatible on THIS device, OR M is not — so we NEVER remove a
//      model that runs here in favour of a better one that does not. On a device
//      where nothing is compatible, the better installed model is still the keeper.
//   5. K HAS LOADED ON THIS DEVICE (loaded_at), and is neither refused nor retired.
//      Added 2026-10-16, when this policy was first switched on in the service.
//      Without it the 0.6B would have been deleted the moment Qwen3.5-0.8B finished
//      downloading - before the 0.8B had ever run on a P30 whose OS killed it
//      mid-load on 2026-10-10. A replacement proves itself first; until then the
//      model it would replace is the phone's only brain.
// Rule 3 is why the Redmi keeps its 2 B alongside the 35 B (15x larger, a real
// fallback for the un-soaked MoE) but the P30 sheds its 0.6 B for the 0.8 B.
//
// AND RULE 3 DOES NOT PROTECT A MODEL FROM A BRAIN THE DEVICE READS FROM FLASH
// (the owner, 2026-11-13: "did housekeeping do its job and make space by removing
// old LLM? 2B or 9B or 27B house keeping must make the space"). The rule keeps a
// smaller model because it is the one that at least FITS. A brain the engine
// computes from flash (ModelFit.ReadFromFlash) fits wherever its file does - "RAM
// is the turbo, not the engine" - so nothing smaller is a fallback for it; it is
// the old LLM, and the flash it holds is what the best one's index needs. That P30
// held the 2B beside the 27B, fourteen times its size, with 4.8 GB free, and this
// policy would have kept both for good. Rules 1, 2, 4 and 5 stand: the 27B removes
// nothing until it has loaded on the phone.
//
// AND "BETTER" HAS ONE OWNER (2026-11-13, the same phone: "Qwen3.5-2B-MNN (1.4 GB)
// ... untouched. ==>> flash not RAM"). Rule 2 asked the quality rank alone. The
// selector does not: a fleet brain the device can hold comes before any other
// engine's, whatever their ranks (ModelChoice.Best, the owner on 2026-11-04). So
// the fleet's 2B and Qwen3.5-2B-MNN, both rank 9, were neither better than the
// other here - the old one stayed, 1.4 GB of a brain the selector never picks -
// and a brain of another engine one rank above the fleet's would have had the
// selector's own pick removed for it. Rule 2 asks ModelChoice.Better, so what is
// kept is what the selector picks - and a brain outside the family goes for one
// of the family by the rule below, whatever their ranks.
//
// AND A BRAIN OUTSIDE THE BONSAI 2 FAMILY GOES, whatever its size or its rank, once
// a brain of the family has loaded here and answers (the owner, 2026-11-13: "Qwen
// should be gone as we are currently working only with Bonsai 2 family - 27B 9B 4B
// and 2B. All other must go and make space on FLASH"). Rule 3 kept a far smaller
// model as the one that at least fits, and rule 2 kept one ranked above the
// family's brain; neither is ever picked again while a brain of the family runs
// here (ModelChoice.Best: the fleet first), so neither is a fallback - it is flash.
// Rules 4 and 5 stand, so no device is left without a brain: nothing goes for a
// family brain that has not loaded here, that the device refused, that cannot
// answer yet, or that does not run here while the other one does.
//
// AND A RETIRED MODEL IS DEAD WEIGHT, whatever its size, once any model above the
// floor has loaded here. "Nothing less than Qwen3.5 is the LLM": a retired model can
// never be the brain again, so it is not a fallback; it is disk.
//
// AND SO IS A BRAIN WITH NOTHING LEFT TO TRY HERE: its index failed its check with every
// neuron listed, by this engine (the owner, 2026-11-14, of the P30's 27B and 9B: "Yes,
// remove them"; and 2026-11-15: "no models should be blocked - if it fails then check why
// it failed. clean up and try again, everything depends on the reason why"). A brain
// whose index failed at a smaller share STAYS: its next index lists more of its neurons
// (IndexingRungs), and it needs its file for that. One with nothing left to try answers
// nobody on this device until the engine changes (BrainInWaiting.FailedHere), is not the
// brain meanwhile (BrainInWaiting.PastAFailedIndex) and is nobody's fallback. Rules 4 and
// 5 stand: it goes only for a brain that has loaded here and answers, so a device whose
// only brain it is keeps it, and that brain answers as well as it can. The record of its
// check stays behind in the engine's folder: it says what was tried (BrainInWaiting.StepOf).
//
// CHAT ONLY. The same arithmetic would delete Piper's medium English voice for its
// high one - similar size, higher rank - when a phone may be on the medium voice on
// purpose, for speed. Voices are chosen by name and language, not by this ranking,
// so they are not this rule's to judge.
//
// AND THE PICTURE MODEL BESIDE A BRAIN THAT SEES (the owner, 2026-12-16: "Yes, swap them").
// A Bonsai 2 brain reads a picture with a file of its own. Once that file is whole on the
// device and its brain has loaded there, the picture model that stood in for it goes: on the
// P30 SmolVLM failed every picture it was given (OPEN-GAPS E32). Without the file it stays,
// as the only eyes the device has. No ranking is asked: one sees for the brain, the other
// in its place.
//
// AND WHAT THE ENGINE MADE OF A MODEL IS HOUSEKEEPING'S TOO (the owner, 2026-12-22: "housekeeping
// should be doing its job - the full phone means it has been failing - find out why", then "Yes,
// fix it"). The P30 stood at 99% full holding 5.1 GB of the brain's working files in the app's cache
// folder - the stores, the index, copies a load began - that no rule here ever looked at: every tidy
// walks around them since 2026-12-12 (CacheEviction.Walk), because deleting one under a loaded brain
// stopped it answering, and a model's stores went only with the model. Of the 5.1 GB the engine's
// own lines named 724 MB, the 2B's head and feed-forward and the 27B's head; the rest nothing named.
// So the working files of a model no brain here runs go - made again from the model if one loads it
// - and so does a copy a load began and stopped writing (SweepWorkingFiles). The store's own account
// counts the files lying loose beside the model folders too (Held).
//
// AND A BRAIN THAT NEVER FINISHES LOADING HERE GOES (the owner, 2026-12-22, of the P30's 27B: "Yes,
// remove it"). "A model that no longer fits is not removed" (below) keeps a model this phone ran and
// may run again; the 27B never once finished a load there - fourteen tries in the logs kept, each
// stopped by the watchdog or the phone. Once its loads have stopped often enough in a row, beside a
// brain that has loaded, the phone refuses it (CrashVerdict.RecordNeverLoads), and that refusal is
// what this reads: it goes, with what the engine made of it, for a brain that answers here.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CircleAI.Core;
using CircleAI.Core.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CircleAI.Inference;

/// <summary>One model the housekeeping policy would reclaim, and why.</summary>
public readonly record struct HousekeepingReclaim(string Id, string Reason);

/// <summary>One file in the engine's working folder, as the working-files sweep sees it.</summary>
/// <param name="Name">The file's name, without its folder.</param>
/// <param name="Bytes">Its size.</param>
/// <param name="LastWriteUtc">When it was last written.</param>
public readonly record struct WorkingFile(string Name, long Bytes, DateTime LastWriteUtc);

/// <summary>One working file the sweep removes, its size, and why.</summary>
public readonly record struct WorkingRemoval(string Name, long Bytes, string Reason);

/// <summary>
/// Decides which installed models are superseded clutter, and (optionally) reclaims
/// them. The decision (<see cref="Plan"/>) is pure over the catalogue so it is a
/// unit test, not a phone run; <see cref="Reclaim"/> does the deleting.
/// </summary>
public static class CatalogueHousekeeping
{
    /// <summary>
    /// How much larger a better model may be and still make a smaller one
    /// redundant. At 2.0 a strictly-better model up to twice the size supersedes
    /// this one; a fallback that is less than half the size of the next-better
    /// model is kept, because on a tight device its smallness is the whole point.
    /// </summary>
    public const double SizeDominanceFactor = 2.0;

    /// <summary>
    /// The installed models that are superseded clutter on this device, given the
    /// catalogue's current <c>installed</c> and <c>compatible</c> state. Pure — no
    /// I/O. Order is stable (catalogue order).
    /// </summary>
    /// <param name="catalog">This device's catalogue.</param>
    /// <param name="keep">
    /// Models that must not be reclaimed whatever the policy says - the one the brain
    /// is running or loading. Null keeps nothing back.
    /// </param>
    /// <param name="readFromFlash">
    /// Whether this device's engine computes a brain from flash as it goes (ModelFit.ReadFromFlash, with the device's
    /// probe). Such a brain makes a lesser one redundant whatever their sizes. Null says no brain is.
    /// </param>
    /// <param name="ready">
    /// Whether a brain answers as it should on this device now (BrainInWaiting.Ready). One that does not - read from
    /// flash, its index still being built - replaces nothing yet. Null says every brain is ready.
    /// </param>
    /// <param name="failedHere">
    /// Whether nothing is left to try of a brain on this device - its index failed its check with every neuron listed
    /// (BrainInWaiting.FailedHere): such a brain goes once another has loaded here and answers. Null says none has.
    /// </param>
    public static IReadOnlyList<HousekeepingReclaim> Plan(IModelCatalog catalog, Func<string, bool>? keep = null,
                                                          Func<ModelEntry, bool>? readFromFlash = null,
                                                          Func<ModelEntry, bool>? ready = null,
                                                          Func<ModelEntry, bool>? failedHere = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);

        var here = catalog.AllAssessed().Where(a => a.Installed).ToList();
        var eyes = EyesTheBrainReplaces(here, keep);
        var installed = here.Where(a => a.Entry.Modality == ModelModality.Chat).ToList();
        if (installed.Count < 2) return eyes;

        // THE ONLY MODELS ALLOWED TO REPLACE ANOTHER: loaded here, not refused, not
        // retired. Proof, not prediction - `compatible` is today's free-RAM reading
        // and says no to a model the P30 runs every day.
        //
        // AND READY TO ANSWER (2026-11-13). A brain read from flash whose index is still being built has loaded here
        // and answers at seconds a token; the brain beside it is what the phone answers with until that index is
        // complete (BrainInWaiting), so it is not clutter yet. The space is made when the replacement can take over.
        bool IsReady(ModelEntry entry)
        {
            try { return ready?.Invoke(entry) != false; }
            catch { return true; }
        }

        var keepers = installed
            .Where(k => k.Proven && !k.Refused && !k.Entry.Retired && IsReady(k.Entry))
            .ToList();
        if (keepers.Count == 0) return eyes;

        // BEST FIRST, AND A MODEL BEING REMOVED REPLACES NOTHING. Decided in one pass
        // over a fixed list of keepers, a ladder of steps each within the size rule -
        // 1.0 GB, 1.9 GB, 3.7 GB - removed both lower rungs, leaving 3.7x the size of
        // the fallback rule 3 promises to keep. A replacement is the better brain
        // (ModelChoice.Better), so walking down from the best by that same order
        // settles each one's fate before anything below asks it to stand in.
        bool FromFlash(ModelEntry entry)
        {
            try { return readFromFlash?.Invoke(entry) == true; }
            catch { return false; }
        }

        // A reading that fails is no sign the index failed: the brain stays.
        bool Failed(ModelEntry entry)
        {
            try { return failedHere?.Invoke(entry) == true; }
            catch { return false; }
        }

        var planned = new HashSet<string>(StringComparer.Ordinal);
        var reclaim = new List<HousekeepingReclaim>();
        foreach (var a in installed.OrderByDescending(x => ModelChoice.Fleet(x.Entry)).ThenByDescending(x => x.Entry.QualityRank))
        {
            var m = a.Entry;
            if (keep is not null && keep(m.Name)) continue;

            if (m.Retired)
            {
                var best = ModelChoice.Best(keepers.Select(k => k.Entry))!;
                reclaim.Add(new HousekeepingReclaim(
                    m.Name,
                    $"retired below the brain's floor, and {best.Name} has loaded here"));
                planned.Add(m.Name);
                continue;
            }

            // IT NEVER FINISHES LOADING HERE (the owner, 2026-12-22: "Yes, remove it"). Refused on this phone once its loads
            // kept stopping and none ever finished (CrashVerdict.RecordNeverLoads): it answers nobody here, neither slot loads
            // it and no download brings it back - and its file was the largest thing on a full phone, the P30's 27B at 5.9 GB.
            // It goes for a brain that has loaded here and answers; with none, it stays, as every rule here leaves a device
            // its only brain. What the engine made of it goes with it (removeStore, in Reclaim).
            if (CrashVerdict.NeverLoadsHere(a.RefusedReason))
            {
                var answering = ModelChoice.Best(keepers
                    .Where(k => k.Entry.Name != m.Name && !planned.Contains(k.Entry.Name))
                    .Select(k => k.Entry));
                if (answering is not null)
                {
                    reclaim.Add(new HousekeepingReclaim(m.Name,
                        $"{CrashVerdict.NeverLoadsReason}, and {answering.Name} has loaded here and answers"));
                    planned.Add(m.Name);
                    continue;
                }
            }

            // NOTHING IS LEFT TO TRY OF IT HERE (its index failed with every neuron listed): it answers nobody, and goes
            // for a brain that has loaded here and answers - never for one being removed, nor for one with nothing left to
            // try as well. With none, it stays: it is this device's only brain, and answers as well as it can.
            if (Failed(m))
            {
                var answering = ModelChoice.Best(keepers
                    .Where(k => k.Entry.Name != m.Name && !planned.Contains(k.Entry.Name) && !Failed(k.Entry)
                                && (k.Compatible || !a.Compatible))
                    .Select(k => k.Entry));
                if (answering is not null)
                {
                    reclaim.Add(new HousekeepingReclaim(m.Name,
                        $"its index failed its check here with every neuron listed - nothing is left to try until the engine changes - and {answering.Name} has loaded here and answers"));
                    planned.Add(m.Name);
                    continue;
                }
            }

            // OUTSIDE THE BONSAI 2 FAMILY IS THE OLD LLM, WHATEVER ITS SIZE OR ITS RANK ("All other must go and make
            // space on FLASH"): once a brain of the family has loaded here and answers, no other engine's brain is
            // picked again, so it is not a fallback. With no such brain here, the rules below judge it as before.
            if (!ModelChoice.Fleet(m))
            {
                var family = ModelChoice.Best(keepers
                    .Where(k => ModelChoice.Fleet(k.Entry) && !planned.Contains(k.Entry.Name) && (k.Compatible || !a.Compatible))
                    .Select(k => k.Entry));
                if (family is not null)
                {
                    reclaim.Add(new HousekeepingReclaim(m.Name, $"outside the Bonsai 2 fleet, and {family.Name} has loaded here"));
                    planned.Add(m.Name);
                    continue;
                }
            }

            // THE SIZE RULE KEEPS THE MODEL THAT AT LEAST FITS, so it is not asked of a keeper read from flash: that
            // one fits wherever its file does, and a smaller model beside it is the old LLM, not a fallback.
            var dominator = keepers.FirstOrDefault(k =>
                !planned.Contains(k.Entry.Name) &&
                k.Entry.Name != m.Name &&
                ModelChoice.Better(k.Entry, m) &&
                k.Entry.TotalBytes > 0 && m.TotalBytes > 0 &&
                (k.Entry.TotalBytes <= (long)(m.TotalBytes * SizeDominanceFactor) || FromFlash(k.Entry)) &&
                (k.Compatible || !a.Compatible))?.Entry;

            if (dominator is not null)
            {
                // BETTER BY QUALITY: the two are both of the family, or neither is and no brain of the family runs here -
                // a brain outside the family went above for one that does.
                var size = FromFlash(dominator) && dominator.TotalBytes > (long)(m.TotalBytes * SizeDominanceFactor)
                    ? "read from flash here"
                    : "similar size";
                reclaim.Add(new HousekeepingReclaim(m.Name,
                    $"superseded by {dominator.Name} (quality {dominator.QualityRank} > {m.QualityRank}, {size}, loaded here)"));
                planned.Add(m.Name);
            }

            // A MODEL THAT NO LONGER FITS IS NOT REMOVED, AND THAT IS DELIBERATE.
            // It was tried here and a test said no: Never_removes_a_model_that_runs
            // _here_for_a_better_one_that_does_not keeps an installed model that
            // stopped fitting, because free space comes back, a fit rule gets
            // corrected, and the bytes are already paid for. Re-downloading something
            // already on the phone is a worse outcome than the disk it holds.
            //
            // The waste that prompted the question was not this shape anyway: it was
            // 2.9 GB of a download that STOPPED - never installed, invisible to every
            // rule here, and handled by SweepAbandoned below.
        }
        reclaim.AddRange(eyes);
        return reclaim;
    }

    // The picture models a brain here makes needless: it has loaded on this device, and the file it sees with is whole on it.
    private static List<HousekeepingReclaim> EyesTheBrainReplaces(IReadOnlyList<AssessedModel> here, Func<string, bool>? keep)
    {
        bool OnDevice(string name) => here.Any(a => string.Equals(a.Entry.Name, name, StringComparison.OrdinalIgnoreCase));
        foreach (var brain in here.Where(a => a.Entry.Modality == ModelModality.Chat && a.Proven && !a.Refused && !a.Entry.Retired))
        {
            if (BrainCompanions.EyesHere(brain.Entry, here.Select(a => a.Entry), OnDevice) is not { } file) continue;
            return here
                .Where(a => BrainCompanions.IsStandaloneEyes(a.Entry) && keep?.Invoke(a.Entry.Name) != true)
                .Select(a => new HousekeepingReclaim(a.Entry.Name, $"{brain.Entry.Name} sees for itself here, with {file.Name}"))
                .ToList();
        }
        return [];
    }

    /// <summary>
    /// Delete download leftovers under <paramref name="modelsDirectory"/> that no
    /// run is still writing to, and report the bytes freed.
    /// </summary>
    /// <param name="modelsDirectory">The model store.</param>
    /// <param name="idleFor">
    /// How long a temp file must have gone untouched before it counts as abandoned.
    /// </param>
    /// <remarks>
    /// A CANCELLED DOWNLOAD LEAVES ITS BYTES BEHIND AND NOTHING EVER LOOKS AGAIN. The
    /// reclaim policy above cannot see them: it reasons about INSTALLED models, and a
    /// half-fetched bundle was never installed. On the device that found this, 2.9 GB
    /// of a model nothing would ever load again sat in the store, invisible to every
    /// rule and to the storage census's own idea of what is precious.
    /// <para>
    /// IDLE, NOT MERELY PRESENT, AND THAT IS THE WHOLE SAFETY OF IT. A download in
    /// flight is a .tmp being written to this second; deleting it would kill a fetch
    /// somebody is watching a progress bar for. Anything touched inside the window is
    /// left alone, so the test for "abandoned" is time, not shape.
    /// </para>
    /// <para>
    /// IDLE IS NOT THE SAME AS ABANDONED, AND THIS SWEEP COST 8.6 GB BY ASSUMING IT
    /// WAS. Measured on a Circle OS device, 2026-10-04: a 21.3 GB llm.mnn.weight.tmp
    /// was being fetched over eight sockets, each recording its position in a
    /// llm.mnn.weight.tmp.parts sidecar beside it. The fetch stopped; an hour later
    /// this sweep deleted the .tmp — 8.6 GB of RESUMABLE progress, the whole point of
    /// writing the sidecar — and kept the sidecar, which does not match *.tmp. The
    /// next attempt found no file, planned fresh segments from zero, correctly
    /// rejected the now-stale sidecar, and started the 21.3 GB again. Then stopped,
    /// then got swept, then started again. Three days, a 2 B model answering in its
    /// place, and nothing anywhere said why.
    /// </para>
    /// <para>
    /// SO A SIDECAR MAKES ITS .tmp OFF LIMITS. Those bytes are not litter: somebody
    /// chose this model with its size written next to it, and the sidecar is the
    /// record of how far their choice got. It is the same judgement the reclaim
    /// policy above already makes about an installed model that stopped fitting —
    /// the bytes are already paid for, and re-fetching them is the worse outcome.
    /// What IS swept is the mirror case: a sidecar whose .tmp is gone, which can only
    /// mislead whoever reads it next.
    /// </para>
    /// </remarks>
    public static long SweepAbandoned(string modelsDirectory, TimeSpan idleFor)
    {
        if (string.IsNullOrWhiteSpace(modelsDirectory) || !Directory.Exists(modelsDirectory))
            return 0;

        var cutoff = DateTime.UtcNow - idleFor;
        long freed = 0;

        try
        {
            foreach (var tmp in Directory.EnumerateFiles(modelsDirectory, "*.tmp", SearchOption.AllDirectories))
            {
                try
                {
                    // RESUMABLE, THEREFORE NOT RUBBISH. Checked before the clock,
                    // because age is exactly what a resumable download looks like.
                    if (File.Exists(DownloadSidecar.For(tmp))) continue;

                    var fi = new FileInfo(tmp);
                    if (fi.LastWriteTimeUtc > cutoff) continue;   // still being written
                    var size = fi.Length;
                    fi.Delete();
                    freed += size;

                    // Never leave the marker without the bytes it describes - that
                    // is the state this whole remark exists because of.
                    try { File.Delete(DownloadSidecar.For(tmp)); } catch { }
                }
                catch { /* in use or vanished: leave it */ }
            }

            // AND THE ORPHANS ALREADY OUT THERE. Every device that ran the old sweep
            // is carrying a sidecar for bytes that are gone; it is 278 bytes of
            // active misinformation and it does not heal itself.
            foreach (var orphan in Directory.EnumerateFiles(
                         modelsDirectory,
                         "*" + DownloadSidecar.TempSuffix + DownloadSidecar.Suffix,
                         SearchOption.AllDirectories))
            {
                try
                {
                    var owner = orphan[..^DownloadSidecar.Suffix.Length];
                    if (File.Exists(owner)) continue;
                    var size = new FileInfo(orphan).Length;
                    File.Delete(orphan);
                    freed += size;
                }
                catch { /* in use or vanished: leave it */ }
            }
        }
        catch { /* the walk failing is not fatal */ }

        return freed;
    }

    /// <summary>
    /// Remove the model folders under <paramref name="modelsDirectory"/> that hold nothing at all and
    /// have not been written to for <paramref name="idleFor"/>, and report how many.
    /// </summary>
    /// <remarks>
    /// A DOWNLOAD THAT STOPS BEFORE ITS FIRST BYTE LEAVES ITS FOLDER BEHIND (OPEN-GAPS E29): the
    /// downloader makes a model's folder before it asks for anything, and nothing looked at it again.
    /// On the P30 on 2026-11-02 the store held an empty Ternary-Bonsai-2-2B: the setup line called
    /// it "nothing yet" though nothing was fetching it, and the soak's engine check took it for the
    /// model and failed while the 2B sat in the sideload folder.
    /// <para>
    /// EMPTY MEANS NOTHING AT ALL - no file, no sidecar, no subfolder - so nothing resumable or
    /// installed is ever touched; IDLE keeps a download that is starting this minute out of it, as
    /// the .tmp sweep above does; and the delete itself refuses a folder that has gained a file
    /// since it was looked at.
    /// </para>
    /// </remarks>
    public static int SweepEmptyFolders(string modelsDirectory, TimeSpan idleFor)
    {
        if (string.IsNullOrWhiteSpace(modelsDirectory) || !Directory.Exists(modelsDirectory))
            return 0;

        var cutoff = DateTime.UtcNow - idleFor;
        var removed = 0;
        try
        {
            foreach (var folder in Directory.EnumerateDirectories(modelsDirectory))
            {
                try
                {
                    if (Directory.EnumerateFileSystemEntries(folder).Any()) continue;
                    if (Directory.GetLastWriteTimeUtc(folder) > cutoff) continue;   // a download may be starting
                    Directory.Delete(folder, recursive: false);
                    removed++;
                }
                catch { /* gained a file, in use or vanished: leave it */ }
            }
        }
        catch { /* the walk failing is not fatal */ }

        return removed;
    }

    /// <summary>
    /// Remove a model folder under <paramref name="modelsDirectory"/> that holds files but no
    /// complete model and no download in flight — an orphan nothing will ever finish or load —
    /// and report the bytes freed.
    /// </summary>
    /// <param name="modelsDirectory">The model store.</param>
    /// <param name="idleFor">How long the folder must have gone untouched before it counts as an orphan.</param>
    /// <param name="keepModel">
    /// Returns true to keep a folder's model whatever its contents — a complete model, or one this
    /// store should not judge. The one owner of "is it here" answers it (BundleModelLoader.ModelPresent),
    /// so this sweep can never disagree with the plan, the census or readiness; the caller also keeps a
    /// name the registry does not know, because a folder nothing catalogues is not this rule's to delete.
    /// </param>
    /// <remarks>
    /// THE GAP BETWEEN THE OTHER TWO SWEEPS (OPEN-GAPS F4). SweepEmptyFolders removes the folder a
    /// download left before its first byte; SweepAbandoned removes the .tmp a cancelled download left.
    /// Neither touches a folder that holds a FEW finished files and then stopped — renamed into place,
    /// so no .tmp, yet not the whole model, and nothing resuming it. On the P30 a Ternary-Bonsai-2-2B
    /// folder sat exactly there: the engine check looked there first and the worker answered
    /// NotInstalled, while every ModelPresent-based reader saw the complete brain elsewhere and the
    /// setup line said "nothing to fetch". One folder, two answers.
    /// <para>
    /// THREE GUARDS, EACH A SWEEP THAT WENT WRONG ONCE. Not a model worth keeping
    /// (<paramref name="keepModel"/>); not a download in flight or resumable — no .tmp and no sidecar
    /// beneath it, the 8.6 GB lesson SweepAbandoned paid; and idle for <paramref name="idleFor"/>,
    /// because an install renames its parts into place one at a time and a folder written to this
    /// minute is not an orphan. An EMPTY folder is SweepEmptyFolders' job; this is about the bytes a
    /// folder DOES hold.
    /// </para>
    /// </remarks>
    public static long SweepIncompleteOrphans(
        string modelsDirectory, TimeSpan idleFor, Func<string, bool> keepModel)
    {
        ArgumentNullException.ThrowIfNull(keepModel);
        if (string.IsNullOrWhiteSpace(modelsDirectory) || !Directory.Exists(modelsDirectory))
            return 0;

        var cutoff = DateTime.UtcNow - idleFor;
        long freed = 0;
        try
        {
            foreach (var folder in Directory.EnumerateDirectories(modelsDirectory))
            {
                try
                {
                    // A COMPLETE MODEL, OR ONE THIS STORE SHOULD NOT JUDGE, IS LEFT ALONE. Asked of the
                    // one predicate every reader uses, so this can never disagree with the plan, the
                    // census or readiness about whether a model is here.
                    if (keepModel(Path.GetFileName(folder))) continue;

                    var files = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).ToList();

                    // EMPTY IS SweepEmptyFolders' JOB. Nothing to reclaim here.
                    if (files.Count == 0) continue;

                    // RESUMABLE OR IN FLIGHT IS OFF LIMITS — the 8.6 GB lesson. A .tmp is a live or
                    // resumable download; a sidecar is its progress even while the .tmp is mid-rename.
                    // Either means somebody's bytes, not an orphan's.
                    if (files.Any(f => f.EndsWith(DownloadSidecar.TempSuffix, StringComparison.OrdinalIgnoreCase)
                                    || f.EndsWith(DownloadSidecar.Suffix, StringComparison.OrdinalIgnoreCase)))
                        continue;

                    // IDLE, as the other sweeps are: a folder — or any file in it — touched inside the
                    // window may be an install renaming its parts into place.
                    if (Directory.GetLastWriteTimeUtc(folder) > cutoff) continue;
                    if (files.Any(f => File.GetLastWriteTimeUtc(f) > cutoff)) continue;

                    long size = 0;
                    foreach (var f in files)
                    {
                        try { size += new FileInfo(f).Length; } catch { /* vanished: do not count it */ }
                    }

                    Directory.Delete(folder, recursive: true);
                    freed += size;
                }
                catch { /* gained a file, in use or vanished: leave it */ }
            }
        }
        catch { /* the walk failing is not fatal */ }

        return freed;
    }

    /// <summary>The unfinished copies a load writes from nothing every time, and so never carries on.</summary>
    /// <remarks>
    /// THE HEAD'S AND THE FEED-FORWARD'S, AND NO OTHER. Each is written to a ".partial" and renamed when whole (HeadStore,
    /// TileStore), and a write that stops is begun again from nothing - so one nothing has written to for a while is a
    /// copy the watchdog or the phone cut off, which only a sweep removes: the clean-up beside the write runs on an error,
    /// never on a kill. An index's unfinished pieces are another thing: the indexing carries on from them (CachedIndex opens
    /// its ".partial" to go on), the way a download goes on from its .tmp - and the 8.6 GB SweepAbandoned once cost is why a
    /// file something resumes is never this sweep's.
    /// </remarks>
    private static readonly string[] UnfinishedFromNothing = [".head.partial", ".ffn.partial"];

    /// <summary>
    /// The model file a working file was made of - "Ternary-Bonsai-2-2B-PTQ1_0.gguf" for
    /// "Ternary-Bonsai-2-2B-PTQ1_0.gguf.head" - or null for a file made of no model: the device's measured flash, its kernels.
    /// </summary>
    /// <remarks>
    /// THE ENGINE NAMES EVERYTHING IT KEEPS FOR A MODEL AFTER THE MODEL'S FILE AND A DOT, and reads them back the same way
    /// (ManagedChatGenerator.RemoveStoreOf): the head's store, the feed-forward's, what its neurons fired, its index and that
    /// index's record. A name with no ".gguf." in it names no model.
    /// </remarks>
    public static string? ModelFileOf(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var at = name.IndexOf(".gguf.", StringComparison.OrdinalIgnoreCase);
        return at <= 0 ? null : name[..(at + ".gguf".Length)];
    }

    /// <summary>
    /// Which of the engine's working files go: every one made of a model no brain here runs, and a copy a load began and
    /// stopped writing. Pure - no I/O, no clock of its own. The record of a model's index is never among them.
    /// </summary>
    /// <param name="files">The engine's working folder, as listed.</param>
    /// <param name="inUse">
    /// Whether a model's file ("x.gguf") is one a brain here runs or is about to: the floor's, the deep slot's, a brain whose
    /// index is being built or serves. A reading that throws keeps the model's files.
    /// </param>
    /// <param name="nowUtc">The clock, passed in.</param>
    /// <param name="idleFor">How long an unfinished copy must have gone unwritten before it counts as cut off.</param>
    /// <remarks>
    /// A MODEL NO BRAIN RUNS HAS NO USE FOR WHAT WAS MADE OF IT: it is made again from the model's own file when one loads
    /// it - 17 s for both of the 9B's stores on AngelDust - and it costs no data. What is lost is the time to make it again,
    /// which is worth less than gigabytes of a phone that is full.
    /// </remarks>
    public static IReadOnlyList<WorkingRemoval> PlanWorkingFiles(
        IReadOnlyList<WorkingFile> files, Func<string, bool> inUse, DateTime nowUtc, TimeSpan idleFor)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(inUse);

        bool InUse(string model)
        {
            try { return inUse(model); }
            catch { return true; }   // a reading that fails is no sign the brain does not run: its files stay
        }

        var removals = new List<WorkingRemoval>();
        foreach (var file in files)
        {
            if (ModelFileOf(file.Name) is not { } model) continue;   // the device's own, made of no model

            // THE RECORD OF ITS INDEX STAYS, whatever becomes of the rest: a few hundred bytes that say how its check went,
            // which the climb reads so a brain is not fetched again into the same failure (BrainInWaiting.StepOf).
            if (string.Equals(file.Name, Managed.Store.IndexingQueue.RecordName(model), StringComparison.Ordinal)) continue;

            if (!InUse(model))
            {
                removals.Add(new WorkingRemoval(file.Name, file.Bytes,
                    $"made of {model}, which no brain here runs; made again from the model if one loads it"));
                continue;
            }

            var idle = nowUtc - file.LastWriteUtc;
            if (idle > idleFor && UnfinishedFromNothing.Any(s => file.Name.EndsWith(s, StringComparison.OrdinalIgnoreCase)))
                removals.Add(new WorkingRemoval(file.Name, file.Bytes,
                    $"a copy of {model} a load began and stopped writing {Ago(idle)} ago; the next is begun from nothing"));
        }
        return removals;
    }

    /// <summary>
    /// Remove the engine's working files that serve nobody (<see cref="PlanWorkingFiles"/>) from
    /// <paramref name="storeDirectory"/>, say what the brain's folders hold and what went, and report the bytes freed.
    /// </summary>
    /// <param name="storeDirectory">The engine's store folder: ManagedChatGenerator.DefaultStoreDirectory on a phone.</param>
    /// <param name="inUse">Whether a model's file is one a brain here runs (see <see cref="PlanWorkingFiles"/>).</param>
    /// <param name="idleFor">How long an unfinished copy must have gone unwritten before it counts as cut off.</param>
    /// <param name="say">Where to report: what is held, model by model; each file that went and why; the total.</param>
    /// <param name="besides">
    /// The brain's other folders - the primed starts beside the stores - counted in what is held and never touched: the
    /// engine keeps a few of those and lets the rest go itself.
    /// </param>
    /// <remarks>
    /// SAID EVERY TIME, WHETHER OR NOT ANYTHING WENT, the way Reclaim says the model store: on the P30 the brain's working
    /// files were 5.1 GB of a full phone, and the only place that said so was the app's storage screen.
    /// <para>
    /// ONLY THE FOLDER'S OWN FILES, not the folders inside it: the engine keeps nothing for a model below its store folder.
    /// A file that is gone, held open or cannot be read is left, and said.
    /// </para>
    /// </remarks>
    public static long SweepWorkingFiles(string? storeDirectory, Func<string, bool> inUse, TimeSpan idleFor,
                                         Action<string>? say = null, IReadOnlyList<string>? besides = null)
    {
        ArgumentNullException.ThrowIfNull(inUse);

        var others = (besides ?? []).Select(folder => (Folder: folder, Bytes: SizeOf(folder))).ToList();
        var beside = others.Sum(o => o.Bytes);

        var files = new List<WorkingFile>();
        if (!string.IsNullOrWhiteSpace(storeDirectory) && Directory.Exists(storeDirectory))
        {
            try
            {
                foreach (var path in Directory.EnumerateFiles(storeDirectory))
                {
                    try
                    {
                        var info = new FileInfo(path);
                        files.Add(new WorkingFile(info.Name, info.Length, info.LastWriteTimeUtc));
                    }
                    catch { /* gone or unreadable: neither counted nor touched */ }
                }
            }
            catch { /* the folder could not be listed: nothing is removed */ }
        }

        foreach (var model in files.GroupBy(f => ModelFileOf(f.Name) ?? "no model (the device's own)")
                                   .OrderByDescending(g => g.Sum(f => f.Bytes)))
            say?.Invoke($"working files of {model.Key}: {Megabytes(model.Sum(f => f.Bytes))} MB in {model.Count()} file(s)");
        foreach (var (folder, bytes) in others)
            say?.Invoke($"working files in {Path.GetFileName(Path.TrimEndingDirectorySeparator(folder))}: {Megabytes(bytes)} MB, kept");

        var plan = PlanWorkingFiles(files, inUse, DateTime.UtcNow, idleFor);
        long freed = 0;
        foreach (var item in plan)
        {
            try
            {
                File.Delete(Path.Combine(storeDirectory!, item.Name));
                freed += item.Bytes;
                say?.Invoke($"removed {item.Name}, {Megabytes(item.Bytes)} MB: {item.Reason}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                say?.Invoke($"left {item.Name}: {ex.Message}");
            }
        }

        say?.Invoke($"the brain's working files held {Megabytes(files.Sum(f => f.Bytes) + beside)} MB; {plan.Count} to remove, {Megabytes(freed)} MB freed");
        return freed;
    }

    /// <summary>Whether a phone with <paramref name="freeBytes"/> free of <paramref name="totalBytes"/> is below its floor.</summary>
    /// <remarks>
    /// THE FLOOR IS THE DEVICE'S (MemoryBudget.FreeFloorFraction, a tenth): below it Android itself struggles. An unknown
    /// reading - either figure zero - is not short: housekeeping is not hurried on a guess.
    /// </remarks>
    public static bool ShortOfSpace(long freeBytes, long totalBytes) =>
        totalBytes > 0 && freeBytes > 0 && freeBytes < (long)(totalBytes * CircleAI.Assistant.MemoryBudget.FreeFloorFraction);

    // How long ago, as a person reads it.
    private static string Ago(TimeSpan span) => span.TotalDays >= 2
        ? span.TotalDays.ToString("F0", System.Globalization.CultureInfo.InvariantCulture) + " days"
        : span.TotalHours.ToString("F0", System.Globalization.CultureInfo.InvariantCulture) + " h";

    // The bytes under a folder, or 0 - never throws.
    private static long SizeOf(string? folder)
    {
        long bytes = 0;
        try
        {
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return 0;
            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            {
                try { bytes += new FileInfo(file).Length; } catch { /* vanished or unreadable: not counted */ }
            }
        }
        catch { /* the folder went while it was read */ }
        return bytes;
    }

    /// <summary>
    /// Reclaim the superseded models under <paramref name="modelsDirectory"/>: delete
    /// each planned model's folder (only when its <c>installed.json</c> marks it a
    /// COMPLETE download — a partial download is left for the downloader to resume)
    /// and clear its <c>installed</c> flag. Best-effort per model; never throws.
    /// Returns the number reclaimed.
    /// </summary>
    /// <param name="catalog">This device's catalogue.</param>
    /// <param name="modelsDirectory">Where the model folders live.</param>
    /// <param name="logger">Verbose diagnostics; a no-op logger by default.</param>
    /// <param name="keep">Models never to touch - the one the brain is running.</param>
    /// <param name="say">
    /// Where to report what was done, one line per model and a count at the end.
    /// </param>
    /// <remarks>
    /// SAID, NOT ONLY LOGGED. ILogger reaches nothing on Android unless a host wires
    /// a provider, so a deletion reported only there is a deletion nobody can see.
    /// The count line is written even when it is zero: a sweep that says nothing is
    /// indistinguishable from a sweep that never ran.
    /// </remarks>
    /// <param name="readFromFlash">
    /// Whether this device's engine computes a brain from flash (see <see cref="Plan"/>). Null says no brain is.
    /// </param>
    /// <remarks>
    /// AND IT SAYS WHAT THE STORE HOLDS, EVERY TIME (2026-11-13). "Did housekeeping do its job and make space" had no
    /// answer on the phone: the count went to the console, which a Release build's log file does not keep, and nothing
    /// anywhere listed the store - which adb cannot read either. Each model's folder and its size, what went and what
    /// that freed are said and logged at every pass, whether or not anything was removed.
    /// </remarks>
    /// <param name="ready">Whether a brain answers as it should here now (see <see cref="Plan"/>). Null says every brain is.</param>
    /// <param name="removeStore">
    /// Removes what the engine kept for a model that has just been reclaimed - its stores and its index, outside the
    /// model store - and returns the bytes that gave back. Null removes nothing.
    /// </param>
    /// <remarks>
    /// A BRAIN THAT GOES TAKES WHAT WAS MADE OF IT WITH IT (the owner, 2026-11-14: "we need to clean up after ourselves or
    /// we will kill users phones"). The folder in the model store was all that went; the head's store, and for a brain
    /// that answered through its index gigabytes of pieces, sat on in the app's cache folder under the file's name.
    /// </remarks>
    /// <param name="failedHere">
    /// Whether a brain's index failed its check on this device (see <see cref="Plan"/>). Null says none has.
    /// </param>
    public static int Reclaim(IModelCatalog catalog, string modelsDirectory, ILogger? logger = null,
                              Func<string, bool>? keep = null, Action<string>? say = null,
                              Func<ModelEntry, bool>? readFromFlash = null,
                              Func<ModelEntry, bool>? ready = null,
                              Func<string, long>? removeStore = null,
                              Func<ModelEntry, bool>? failedHere = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var log = logger ?? CircleAI.Core.Logging.CircleLog.Logger("Models.Housekeeping");
        if (string.IsNullOrWhiteSpace(modelsDirectory)) return 0;

        var held = Held(modelsDirectory);
        foreach (var (name, bytes) in held) say?.Invoke($"holds {name}: {Megabytes(bytes)} MB");

        var plan = Plan(catalog, keep, readFromFlash, ready, failedHere);
        var reclaimed = 0;
        long freed = 0;
        foreach (var item in plan)
        {
            try
            {
                var dir = Path.Combine(modelsDirectory, item.Id);
                if (!File.Exists(Path.Combine(dir, "installed.json")))
                {
                    log.LogDebug("Model housekeeping: {Id} has no installed.json; leaving it (not a complete download).", item.Id);
                    say?.Invoke($"left {item.Id}: not a complete download");
                    continue;
                }
                var size = held.FirstOrDefault(h => string.Equals(h.Name, item.Id, StringComparison.Ordinal)).Bytes;
                Directory.Delete(dir, recursive: true);
                catalog.SetInstalled(item.Id, false);
                reclaimed++;
                freed += size;
                log.LogInformation("Model housekeeping: reclaimed {Id} — {Reason}.", item.Id, item.Reason);
                say?.Invoke($"reclaimed {item.Id}: {item.Reason}");

                // AND WHAT THE ENGINE KEPT FOR IT, outside the model store. The model is gone whatever becomes of this.
                long store = 0;
                try { store = removeStore?.Invoke(item.Id) ?? 0; }
                catch (Exception ex) { log.LogWarning(ex, "Model housekeeping: what the engine kept for {Id} could not be removed.", item.Id); }
                if (store > 0)
                {
                    freed += store;
                    log.LogInformation("Model housekeeping: {Store} MB the engine kept for {Id} went with it.", Megabytes(store), item.Id);
                    say?.Invoke($"with {item.Id} went {Megabytes(store)} MB the engine kept for it");
                }
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Model housekeeping: failed to reclaim {Id}; it stays on disk.", item.Id);
                say?.Invoke($"could not reclaim {item.Id}: {ex.Message}");
            }
        }
        if (reclaimed > 0)
            log.LogInformation("Model housekeeping: reclaimed {Count} superseded model(s).", reclaimed);
        log.LogInformation(
            "Model housekeeping: the store held {Held} ({Total} MB); {Planned} planned, {Reclaimed} reclaimed, {Freed} MB freed.",
            held.Count == 0 ? "nothing" : string.Join(", ", held.Select(h => $"{h.Name} {Megabytes(h.Bytes)} MB")),
            Megabytes(held.Sum(h => h.Bytes)), plan.Count, reclaimed, Megabytes(freed));
        say?.Invoke($"freed {Megabytes(freed)} MB");
        say?.Invoke($"planned={plan.Count} reclaimed={reclaimed}");
        return reclaimed;
    }

    // Every model's folder in the store and the bytes in it, and every file lying loose beside them, largest first -
    // measured off the disk, whatever the catalogue says of it (a voice, the ears, a half-fetched download: all of it is
    // the store).
    private static List<(string Name, long Bytes)> Held(string modelsDirectory)
    {
        var held = new List<(string Name, long Bytes)>();
        try
        {
            if (!Directory.Exists(modelsDirectory)) return held;
            foreach (var folder in Directory.EnumerateDirectories(modelsDirectory))
            {
                long bytes = 0;
                try
                {
                    foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
                    {
                        try { bytes += new FileInfo(file).Length; } catch { /* vanished or unreadable: not counted */ }
                    }
                }
                catch { /* the folder went while it was read */ }
                held.Add((Path.GetFileName(folder), bytes));
            }

            // AND WHAT LIES LOOSE BESIDE THE FOLDERS (2026-12-22). The P30's store said "79 model dir(s), 1 file(s)" and this
            // listed the 79: a file at the top of the store was in no line and no total, so the store's account of itself
            // came out short of what it held. Named apart, so a file is never taken for a model of the same name.
            foreach (var file in Directory.EnumerateFiles(modelsDirectory))
            {
                try { held.Add((LooseFile + Path.GetFileName(file), new FileInfo(file).Length)); }
                catch { /* vanished or unreadable: not counted */ }
            }
        }
        catch { /* the walk failing is not fatal: housekeeping still runs */ }
        held.Sort((a, b) => b.Bytes != a.Bytes ? b.Bytes.CompareTo(a.Bytes) : string.CompareOrdinal(a.Name, b.Name));
        return held;
    }

    private static string Megabytes(long bytes) =>
        (bytes / 1_000_000.0).ToString("F0", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>How the store's account names a file lying loose beside the model folders.</summary>
    public const string LooseFile = "(loose file) ";
}
