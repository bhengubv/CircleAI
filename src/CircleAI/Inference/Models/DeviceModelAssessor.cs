// DeviceModelAssessor.cs
//
// The default IModelAssessor. `compatible` is device-fit: the engine is one this
// device ships, RAM fits, storage fits, and (when stated) VRAM fits — reusing the
// same fit units DeviceAwareModelSelector / DeviceProbe use (BytesPerGb,
// RamFitHeadroom). `rank` is quality-dominant (QualityRank), nudged by fit
// headroom and whether the bundle is already on disk, so among models of equal
// measured quality the one that fits most comfortably (or is already downloaded)
// wins.
//
// Licence is NOT a term here. "May we ship this model?" is a curation concern,
// not a device-fit one, and it is enforced once at the trust boundary
// (CatalogueFeedWriter, via the existing ModelScopeCatalogClient.LicenceAllowed) —
// a non-free model never enters the catalogue from a feed, so it never reaches
// this assessment. Seed rows are the shipped, already-vetted ladder.

using System;
using System.Collections.Generic;
using CircleAI.Core;
using CircleAI.Core.Models;

namespace CircleAI.Inference;

/// <summary>
/// Scores catalogue rows for a specific device. The set of engines the device
/// ships is a BUILD fact (which native runtimes the APK bundles), so it is fixed
/// at construction; the device snapshot varies per <see cref="Assess"/>.
/// </summary>
public sealed class DeviceModelAssessor : IModelAssessor
{
    private readonly IModelCatalog _catalog;
    private readonly HashSet<ModelEngine> _shippedEngines;
    private readonly bool _mmapAllowed;
    private readonly double? _maxModelBytesOverride;

    // Floating-point slack so a model whose MinRamGb equals usable RAM to the
    // last bit still counts as fitting — mirrors DeviceAwareModelSelector.
    private const double Eps = 0.0001;

    /// <summary>
    /// EXPERIMENT HOOK: a model id forced compatible regardless of the RAM gate, so
    /// a deliberately-bigger model can be SELECTED and its runtime path (mmap /
    /// single-thread / streaming) proven on a real phone — the "value picks the
    /// model, software earns the fit" test. Null (default) disables it; a host sets
    /// it only to run that on-device experiment.
    /// </summary>
    public static string? ExperimentForceCompatibleId { get; set; }

    /// <param name="catalog">The catalogue to score.</param>
    /// <param name="shippedEngines">
    /// The inference engines this build ships natively. A model whose
    /// <see cref="ModelEntry.Engine"/> is not in this set is never compatible —
    /// this is what keeps a GGUF model off an MNN-only device honestly.
    /// </param>
    /// <param name="mmapAllowed">
    /// Whether the MNN runtime will memory-map model weights. <c>null</c> (the
    /// default) reads the one runtime source of truth,
    /// <see cref="QwenTextGenerator.MmapIsAllowed"/>. It changes the fit check:
    /// with mmap the kernel pages weights off disk, so an MoE bundle's low
    /// <see cref="ModelEntry.MinRamGb"/> (only the active experts stay resident)
    /// holds; WITHOUT mmap — the Android default today, after an MNN SIGSEGV took
    /// it out — the whole weight file must live in RAM, so a 30B-A3B advertised at
    /// 2.5 GB would in fact OOM a phone. Kept injectable so a host that has
    /// enabled mmap, and the tests, can state it outright.
    /// </param>
    /// <param name="maxModelBytes">
    /// An explicit weight budget in bytes, overriding the share-of-device rule.
    /// <c>null</c> (the default) derives it per device from
    /// <see cref="StorageShareOfDevice"/>. A desktop or server host passes a value
    /// here to lift the budget deliberately rather than by accident.
    /// </param>
    public DeviceModelAssessor(IModelCatalog catalog, IEnumerable<ModelEngine> shippedEngines,
                               bool? mmapAllowed = null, double? maxModelBytes = null)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        ArgumentNullException.ThrowIfNull(shippedEngines);
        _shippedEngines = new HashSet<ModelEngine>(shippedEngines);
        _mmapAllowed = mmapAllowed ?? QwenTextGenerator.MmapIsAllowed;
        if (maxModelBytes is <= 0) throw new ArgumentOutOfRangeException(nameof(maxModelBytes));
        // Kept as an OVERRIDE rather than resolved now: the budget is a share of the
        // device's disk, and the device is not known until Assess is called.
        _maxModelBytesOverride = maxModelBytes;
    }

    /// <summary>
    /// The share of the device's TOTAL storage that CircleAI's models may claim
    /// between them: <b>30%</b>.
    /// </summary>
    /// <remarks>
    /// A FIXED CEILING WAS THE WRONG SHAPE and this replaces it. 20 GB is a sixth of
    /// a 128 GB handset and most of a 32 GB one — the same number means something
    /// different on every device, so a rule written in gigabytes is a rule that is
    /// wrong nearly everywhere. A share scales by construction.
    /// <para>
    /// TOTAL, never free. Free space is whatever is spare this morning: a model that
    /// fits because the gallery is empty is one that should never have been offered,
    /// and it would vanish from the list the moment the person takes photographs. A
    /// budget that moves under the user is not a budget. Free space still gates the
    /// individual download — that is the storage check further down, and it asks a
    /// different question.
    /// </para>
    /// <para>
    /// The person is told rather than silently limited: this is their disk, and a
    /// capability withheld because of a budget should say so.
    /// </para>
    /// </remarks>
    public const double StorageShareOfDevice = 0.30;

    /// <summary>
    /// Fallback ceiling when the device does not report its total storage.
    /// </summary>
    /// <remarks>
    /// Only a head can read total size on Android — <c>DriveInfo</c> denies the
    /// sandboxed data partition — so a desktop build or an un-wired head reports 0.
    /// Guessing from free space would reintroduce exactly the drift the share exists
    /// to avoid, so an unknown device falls back to a stated number instead: 20 GB,
    /// which was the fixed rule, being a sixth of the 128 GB handset it was sized
    /// against.
    /// </remarks>
    public const double FallbackMaxBytes = 20_000_000_000d;

    /// <summary>The weight budget for this device: 30% of total disk, or the fallback.</summary>
    /// <summary>
    /// Free storage that must survive whatever we install: <b>10 GB</b>.
    /// </summary>
    /// <remarks>
    /// A PHONE HAS TO GO ON BEING A PHONE. Photographs, messages, an OS update, the
    /// other apps someone actually bought the device for — all of that needs room,
    /// and a model that takes the last of it has made the handset worse at its job in
    /// exchange for being clever. This is the floor beneath which we do not go,
    /// whatever the share allows.
    /// <para>
    /// IT READS FREE SPACE, and that is not a contradiction of
    /// <see cref="StorageShareOfDevice"/> reading total. They answer different
    /// questions and both are needed: the share asks how much of this device we may
    /// EVER claim, which must not move when the gallery fills; the reserve asks
    /// whether there is room for this download RIGHT NOW, which must. A budget
    /// computed from free space drifts; a reserve computed from anything else is
    /// blind to the state the person is actually in.
    /// </para>
    /// </remarks>
    public const double FreeStorageReserveBytes = 10_000_000_000d;

    /// <summary>
    /// What may still be taken by downloads nobody asked for: what is free, less <see cref="FreeStorageReserveBytes"/> - or
    /// less a tenth of a device too small to spare that. Null when the free space is not known.
    /// </summary>
    public static long? RoomToSpare(DeviceProbe probe)
    {
        ArgumentNullException.ThrowIfNull(probe);
        if (probe.StorageFreeBytes <= 0) return null;       // unknown, not none (as everywhere here)
        var keep = probe.StorageTotalBytes > 0
            ? Math.Min(FreeStorageReserveBytes, probe.StorageTotalBytes * CircleAI.Assistant.MemoryBudget.FreeFloorFraction)
            : FreeStorageReserveBytes;
        return probe.StorageFreeBytes - (long)keep;
    }

    /// <summary>The weight budget for this device: the share, less the reserve.</summary>
    /// <remarks>
    /// The LOWER of two limits, because either one alone permits a bad outcome. On the
    /// reference P30 (115.9 GB total, ~29 GB free) the share allows 34.8 GB and the
    /// reserve allows 19 GB, so 19 GB is the answer — the phone keeps its 10 GB. On a
    /// nearly-full device the reserve can reach zero, which is correct: nothing is
    /// offered until the person frees something, and saying so is better than filling
    /// the last of their disk.
    /// </remarks>
    public static double BudgetBytesFor(DeviceProbe probe)
    {
        ArgumentNullException.ThrowIfNull(probe);

        var share = ShareBytesFor(probe);

        // 0 free = unknown, same convention as the storage gate: do not invent a
        // reserve out of a reading we did not get.
        if (probe.StorageFreeBytes <= 0) return share;

        var headroom = Math.Max(0.0, probe.StorageFreeBytes - FreeStorageReserveBytes);
        return Math.Min(share, headroom);
    }

    /// <summary>The share of this device's whole disk a model may claim: 30% of it, or the fallback.</summary>
    /// <remarks>
    /// THE HALF OF THE BUDGET THAT DOES NOT MOVE, and the only half asked of a model that is already on the device:
    /// the reserve is room for a download to land, and what has landed needs none.
    /// </remarks>
    public static double ShareBytesFor(DeviceProbe probe)
    {
        ArgumentNullException.ThrowIfNull(probe);
        return probe.StorageTotalBytes > 0
            ? probe.StorageTotalBytes * StorageShareOfDevice
            : FallbackMaxBytes;
    }

    /// <summary>
    /// Superseded by <see cref="StorageShareOfDevice"/>; kept as the fallback value.
    /// </summary>
    /// <remarks>
    /// WHERE 20 COMES FROM: a common handset ships <b>128 GB of storage</b>, and one
    /// model may not take more than about a sixth of everything the person owns —
    /// their photos, their music, every other app. It is a claim on the DEVICE'S
    /// DISK, which is why it is a fixed product rule and not a reading of free space:
    /// free space is whatever happens to be spare this morning, and a model that fits
    /// today because the gallery is empty is a model that should never have been
    /// offered. The RAM and storage gates below still apply on top; this one asks a
    /// different question, and asks it first.
    /// </para>
    /// <para>
    /// WHAT IT ADMITS. Image generation is the capability that set the floor: a
    /// picture needs three parts and the transformer alone makes none. The working
    /// set is UC Q8_0 (7.59) + Qwen3-VL-8B Q4_K_M (5.03) + VAE (0.68) = 13.30 GB, and
    /// the cheaper Q4_K_M transformer brings it to 10.31 GB. Both fit with room. So
    /// does the dense <c>Qwen3-14B-MNN</c> at 9.44 GB, and <c>Qwen3-30B-A3B</c> at
    /// 17.75 GB.
    /// </para>
    /// <para>
    /// What it still refuses: <c>Qwen3.6-35B-A3B</c> at 22.80 GB — nearly a fifth of
    /// a 128 GB handset for one model, which is the case this rule exists to say no
    /// to.
    /// </para>
    /// <para>
    /// Units are the catalogue's (10^9, matching <see cref="ModelEntry.TotalBytes"/>),
    /// not 2^30. Injectable so a desktop or server host can lift it deliberately
    /// rather than by accident.
    /// </para>
    /// </remarks>
    public const double FormFactorMaxBytes = 20_000_000_000d;

    /// <summary>Convenience for the app as it ships today: MNN is the only engine.</summary>
    public static DeviceModelAssessor MnnOnly(IModelCatalog catalog) =>
        new(catalog, new[] { ModelEngine.Mnn });

    /// <summary>
    /// The engines this BUILD can actually load, probed at runtime rather than
    /// declared. MNN is always present, and so is the C# engine, which is part of this
    /// library; llama.cpp counts only when its native
    /// library really loaded, which is what <see cref="LlamaGenerator.IsAvailable"/>
    /// answers (it is <c>NativeVersion is not null</c>, not a compile-time flag).
    /// </summary>
    /// <remarks>
    /// This is the seam that lets a GGUF model be offered honestly. Until the native
    /// bridge is built, every GGUF row stays <c>compatible = 0</c> and the app can
    /// say the model exists without offering a download that cannot load. Build the
    /// bridge and the same rows flip to compatible with no catalogue edit and no app
    /// release — which is the entire point of the runtime catalogue.
    /// </remarks>
    public static IReadOnlyCollection<ModelEngine> ShippedEngines()
    {
        // MNN, the C# engine and ONNX are the always-present runtimes - part of this
        // library, or shipped as a native on EVERY ABI (unlike whisper, which has no
        // 32-bit ARM build and so is probed below). The entire non-chat catalogue -
        // the wake word, the voices, the embedders, the streaming ears - derives
        // ModelEngine.Onnx (CatalogueSeed.DeriveEngine), so leaving Onnx out of this
        // set marked every one of them incompatible and setup dropped them from the
        // plan. That is why "Answer to its name" never fetched its 6.7 MB KWS bundle
        // though the model was catalogued and a P30 has the 0.15 GB it asks for.
        var set = new HashSet<ModelEngine> { ModelEngine.Mnn, ModelEngine.Managed, ModelEngine.Onnx };
        if (LlamaGenerator.IsAvailable) set.Add(ModelEngine.LlamaCpp);
        if (WhisperNativeLoads.Value) set.Add(ModelEngine.Ggml);
        return set;
    }

    /// <summary>
    /// Whether whisper.cpp's native (<c>libwhisper.so</c>) loads here — the same runtime
    /// probe idea as <see cref="LlamaGenerator.IsAvailable"/>, but for the
    /// <see cref="ModelEngine.Ggml"/> engine. THE ONLY CATALOGUED ASR MODEL IS A WHISPER
    /// GGML BUNDLE, so without reporting Ggml the speech selector dropped it on EVERY
    /// device — even arm64 that ships the native — nothing ever fetched an ASR model, and
    /// <c>DeviceSetup</c> readiness reported "voice missing / finish setup". armeabi-v7a
    /// ships no <c>libwhisper.so</c> (Whisper.net has no 32-bit ARM native), so this stays
    /// false there, honestly — a 32-bit device still needs a non-whisper ASR model.
    /// </summary>
    private static readonly Lazy<bool> WhisperNativeLoads = new(() =>
    {
        bool ok = false;
        try
        {
            var asm = typeof(DeviceModelAssessor).Assembly;
            // libwhisper.so pulls in its ggml-whisper companions; a bare load of
            // "whisper" can fail if those are not resolved first. Pre-load them so
            // the probe reflects a real, usable whisper rather than a missing dep.
            foreach (var dep in new[] { "ggml-base-whisper", "ggml-cpu-whisper", "ggml-whisper" })
                try { System.Runtime.InteropServices.NativeLibrary.TryLoad(dep, asm, null, out _); } catch { }
            ok = System.Runtime.InteropServices.NativeLibrary.TryLoad("whisper", asm, null, out _);
        }
        catch { ok = false; }
        // STATE IT, so the flow says plainly whether the recogniser engine is shipped
        // here rather than leaving it to a grep. The only catalogued ASR is a whisper
        // ggml bundle; this line is why it will or will not be offered on this device.
        try { CircleAI.Core.Logging.CircleLog.Info("Engine.Shipped", $"whisper native loads: {ok} -> Ggml {(ok ? "SHIPPED" : "absent")}"); } catch { }
        return ok;
    });

    /// <summary>Assessor for what this device can really run, engines probed at runtime.</summary>
    public static DeviceModelAssessor ForThisBuild(IModelCatalog catalog, double? maxModelBytes = null) =>
        new(catalog, ShippedEngines(), mmapAllowed: null, maxModelBytes: maxModelBytes);

    /// <inheritdoc />
    public AssessmentResult Assess(DeviceProbe probe)
    {
        ArgumentNullException.ThrowIfNull(probe);

        var usableRamGb   = probe.UsableRamGb;     // free RAM minus KV-growth headroom
        var storageFreeGb = probe.StorageFreeGb;   // catalogue units (10^9)

        // 30% of THIS device's total disk, or the caller's explicit budget.
        var budgetBytes = _maxModelBytesOverride ?? BudgetBytesFor(probe);

        var assessed = 0;
        var compatibleCount = 0;

        // AllAssessed, not All, because a REFUSAL IS AN INPUT HERE AND NOT AN OUTPUT.
        // This method rewrites `compatible` from declared metadata on every launch -
        // and the declared metadata is what was wrong. A 22.8 GB MoE declaring
        // 2.5 GB of RAM aborted a Tensor G2 with signal 6 and set lowmemorykiller on
        // a dozen system apps; recomputing from that same 2.5 GB would say yes again
        // every time, forever. What the device learned by trying outranks what the
        // catalogue predicts, so a refused row is left refused and never re-ranked
        // back into contention.
        var rows = _catalog.AllAssessed().ToList();
        var brains = rows.Where(ReadsWithTheEngine).ToList();   // what a brain's picture file is judged by (TowerFits)
        foreach (var a in rows)
        {
            var e = a.Entry;
            assessed++;

            if (a.Refused)
            {
                // Still scored 0 and marked incompatible, so every reader agrees -
                // but refused_reason is untouched, which is the whole point.
                _catalog.SetAssessment(e.Name, compatible: false, rank: 0.0);
                continue;
            }

            var compatible = e.Engine == ModelEngine.Managed && BrainCompanions.IsTower(e)
                ? TowerFits(e, probe, storageFreeGb, budgetBytes, a.Installed, brains)
                : IsCompatible(e, probe, usableRamGb, storageFreeGb, budgetBytes, a.Installed);
            var rank = compatible ? RankFor(e, usableRamGb, a.Installed) : 0.0;
            _catalog.SetAssessment(e.Name, compatible, rank);
            if (compatible) compatibleCount++;
        }
        return new AssessmentResult(assessed, compatibleCount);
    }

    /// <summary>What a device still has free once a brain's picture file has landed on it, where the 10 GB are not asked: 0.5 GB.</summary>
    public const double TowerLeavesGb = 0.5;

    // A brain the C# engine reads, so one its picture file could serve.
    private bool ReadsWithTheEngine(AssessedModel a) =>
        a.Entry.Modality == ModelModality.Chat && a.Entry.Engine == ModelEngine.Managed && !a.Entry.Retired && !a.Refused
        && _shippedEngines.Contains(ModelEngine.Managed)
        && Managed.ManagedChatGenerator.Reads(a.Entry.Architecture, a.Entry.Quantization);

    // A BRAIN'S PICTURE FILE IS JUDGED BY ITS BRAIN, because it is never opened as a model of its own: the engine maps it
    // beside the brain at the first picture (ManagedChatGenerator.FindTower). Judged by itself it ran nowhere - no engine
    // here reads "clip" as a model - so ModelOffer called it not worth offering, the setup plan left it out, and no phone
    // ever fetched the eyes of the brain it had. Found on 2026-12-16, after SmolVLM failed three of the owner's pictures.
    //
    // THE 10 GB RESERVE IS NOT ASKED OF THE FILE OF A BRAIN THAT IS HERE, and of no other kind of file (the owner, that day:
    // "Yes, swap them"): it takes the place of the picture model it makes needless, 365 MB for 311 (CatalogueHousekeeping).
    // It is still held to the share of the disk, as every model is, and to room to land beside the one it replaces.
    //
    // NOR THE MEMORY FREE NOW: its pages are the file's, read as a picture needs them and dropped when the device wants the
    // room. Whether it and its brain go together here is the plan's question (BrainCompanions.ThatFit).
    private bool TowerFits(ModelEntry tower, DeviceProbe probe, double storageFreeGb, double budgetBytes, bool installed,
        IReadOnlyList<AssessedModel> brains)
    {
        var served = brains.Where(b => BrainCompanions.Belongs(tower, b.Entry)).ToList();
        if (served.Count == 0) return false;

        var budget = installed || served.Any(b => b.Installed) ? _maxModelBytesOverride ?? ShareBytesFor(probe) : budgetBytes;
        if (tower.TotalBytes > 0 && tower.TotalBytes > budget) return false;
        return installed || storageFreeGb <= 0 || tower.MinStorageGb + TowerLeavesGb <= storageFreeGb + Eps;
    }

    // A MODEL ALREADY ON THE DEVICE IS NOT ASKED FOR ROOM TO LAND (2026-11-13). The budget's reserve and the free-storage
    // gate both ask whether a download can arrive, and they were asked of everything: on a P30 with 4.8 GB of its 113 GB
    // free the reserve left a budget of nothing, so all 111 rows - the two brains in its store among them - read "does
    // not run here" at every start ("assessed 111 model(s), 0 run on this device"), the selector found nothing that fits
    // and fell to the smallest row there is. What is here is held to the share of the whole disk, which does not move.
    private bool IsCompatible(ModelEntry e, DeviceProbe probe, double usableRamGb, double storageFreeGb, double budgetBytes, bool installed)
    {
        // 0. EXPERIMENT: force one named model compatible so its runtime path can be
        //    proven on-device against the naive RAM gate. Storage still has to hold
        //    it (a model that is not on disk cannot be run), but RAM is what we are
        //    deliberately testing, so it is bypassed here.
        if (ExperimentForceCompatibleId is { Length: > 0 } forced && e.Name == forced)
            return storageFreeGb <= 0 || e.MinStorageGb <= storageFreeGb + Eps;

        // 1. Engine we ship — the term that tells the truth about GGUF vs MNN.
        if (!_shippedEngines.Contains(e.Engine)) return false;

        // 1b. QUANTISATION the loaded backend can actually read. The engine gate
        //     above says we ship llama.cpp; it does not say THIS llama.cpp opens
        //     THIS pack. Stock rejects Bonsai's PTQ1_0/PQ2_0 as unknown types —
        //     prism's card states it outright — so an engine-only gate would offer
        //     Bonsai on a stock build and fail at load. Only applies to GGUF rows;
        //     MNN quantisation strings are left to the engine gate.
        if (e.Engine == ModelEngine.LlamaCpp && !LlamaQuantSupport.CanRead(e.Quantization))
            return false;

        // 1c. The same question for the C# engine, which ships in every build: it reads
        //     what ManagedChatGenerator.Reads says (qwen35 in PTQ1_0 or PQ2_0) and nothing else
        //     yet - not an MTP file, a drafter or a vision tower before their code lands.
        if (e.Engine == ModelEngine.Managed && !Managed.ManagedChatGenerator.Reads(e.Architecture, e.Quantization))
            return false;

        // 2. SHARE OF THE DEVICE. 30% of TOTAL disk, ahead of the RAM and free-storage
        //    gates because it asks a different question: not "can this land right
        //    now" but "how much of this person's device may we ever claim". Total
        //    rather than free, so the answer does not move when they take
        //    photographs. Judged on the weight itself, so the answer does not
        //    drift by device. The experiment hook above returns before this on
        //    purpose — proving an oversized model's runtime path on a real phone
        //    is the one case that is allowed to ignore it.
        //    A model already here is held to the share alone: the reserve is room to land.
        var budget = installed ? _maxModelBytesOverride ?? ShareBytesFor(probe) : budgetBytes;
        if (e.TotalBytes > 0 && e.TotalBytes > budget) return false;

        // 3. RAM fits. usableRamGb already folds in RamFitHeadroom, and
        //    EffectiveMinRamGb folds in whether weights will be memory-mapped.
        //    NOT ASKED OF A BRAIN THIS DEVICE'S ENGINE READS FROM FLASH AS IT COMPUTES (ModelFit.ReadFromFlash): "RAM is
        //    the turbo, not the engine" - it keeps warm what RAM has room for and streams the rest.
        if (!ModelFit.ReadFromFlash(e, probe) && EffectiveMinRamGb(e, usableRamGb) > usableRamGb + Eps) return false;

        // 4. Storage fits (0 = unknown, skip — same as the selector). Room for it to land: a model here has landed.
        if (!installed && storageFreeGb > 0 && e.MinStorageGb > storageFreeGb + Eps) return false;

        // 5. VRAM, only when the entry states a requirement. Unknown / no GPU
        //    memory when a model demands it → not compatible (video models).
        if (e.MinVramGb is double needVram)
        {
            if (probe.VramGb is not double haveVram || needVram > haveVram + Eps) return false;
        }

        return true;
    }

    // The RAM a model actually needs resident on THIS runtime. With mmap the
    // kernel pages weights off disk, so an MoE bundle's low MinRamGb (only the
    // active experts stay resident) is the real floor. Without mmap the whole
    // weight file must be resident, so the floor rises to the full weight
    // footprint — which is what keeps a 30B-A3B (18 GB, MinRamGb 2.5) out of the

    // VISION BUNDLES MMAP BELOW THE GIANT THRESHOLD. A VLM carries a vision
    // encoder (visual.mnn + visual.mnn.weight) alongside the LLM, so its weight
    // footprint clears a phone's RAM at a far smaller TotalBytes than a dense
    // text model does — Qwen2.5-VL-3B is 2.74 GB with MinRamGb 3.9, which no
    // 3.6 GB phone can hold eagerly, and it sat permanently incompatible as a
    // result. The 8 GB threshold exists to keep mmap away from models that fit
    // eagerly (mmap'd inference has crashed MNN's threadpool on those); a VLM
    // that does NOT fit eagerly is exactly the case mmap is for.
    // Safe because KimiVlGenerator now carries the same weight-mmap +
    // single-thread + kvcache-OFF recipe QwenTextGenerator was cured with.
    // FIT LIVES IN ModelFit, NOT HERE. It used to live here and in both selectors,
    // which is how the catalogue came to say Qwen2.5-VL-3B runs on a P30 while the
    // selector that picks a vision model said SmolVLM-256M: this class knew about
    // paging and they did not. One fact, one owner.
    private double EffectiveMinRamGb(ModelEntry e, double usableRamGb)
        => ModelFit.EffectiveMinRamGb(e, usableRamGb, _mmapAllowed);

    private bool WillMmap(ModelEntry e, double usableRamGb)
        => ModelFit.WillMmap(e, usableRamGb, _mmapAllowed);


    // How far a slow-to-load model drops below the responsive set. Larger than any
    // QualityRank (6..16), so a model that pages tens of GB before its first token
    // sits beneath EVERY model that answers quickly, whatever their quality.
    private const double SlowLoadRankPenalty = 100.0;

    // Quality-dominant among models that answer quickly, THEN responsiveness. A model
    // too large to load eagerly stays compatible (a person can still choose it), but
    // it must not be the silent default: mapping tens of GB off disk means many
    // seconds to a first token, or an OS kill mid-load on a busy phone. Best() picks
    // the top rank, so the penalty keeps a giant off the default while quality still
    // orders everything that loads fast. If ONLY a giant fits, it is still the top of
    // one and still selected — nothing is excluded, only deprioritised.
    private double RankFor(ModelEntry e, double usableRamGb, bool installed)
    {
        var headroomGb = Math.Max(0.0, usableRamGb - EffectiveMinRamGb(e, usableRamGb));
        var headroomBonus = Math.Min(headroomGb, 4.0) * 0.1;   // 0 .. 0.4
        var installedBonus = installed ? 0.25 : 0.0;           // prefer what's on disk
        var slowLoadPenalty = WillMmap(e, usableRamGb) ? SlowLoadRankPenalty : 0.0;
        return e.QualityRank + headroomBonus + installedBonus - slowLoadPenalty;
    }
}
