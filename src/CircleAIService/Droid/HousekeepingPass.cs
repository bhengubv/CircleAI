// HousekeepingPass.cs
//
// HOUSEKEEPING, RUN AGAIN WHILE THE SERVICE LIVES - NOT ONLY WHEN IT STARTS.
//
// The owner, 2026-12-22, of a P30 at 99% full: "housekeeping should be doing its job - the full phone
// means it has been failing - find out why", and then "Yes, fix it". It had three gaps, each of which
// this closes:
//
//   - IT RAN AT START-UP ALONE. The hourly review fetched and never tidied, and what a model's landing
//     made redundant waited for the service's next start. A pass now runs a minute after a model lands
//     and at every hourly review, before anything is pulled - and on a phone below its free-space
//     floor, at most once an hour whether or not anybody holds it (IdleModelReview).
//   - IT NEVER LOOKED AT THE BRAIN'S WORKING FILES. 5.1 GB of the P30's 22.4 GB sat in the engine's
//     folder - stores, index, copies a load began - and every tidy walks around that folder since
//     2026-12-12. The working files of a model no brain here runs go now, and so does a copy a load
//     began and stopped writing (CatalogueHousekeeping.SweepWorkingFiles). The brains the two slots run,
//     or are about to, keep theirs.
//   - IT NEVER SAID HOW FULL THE PHONE WAS. Each pass says the free space against the phone's floor.
//   - IT KEPT A BRAIN THE PHONE COULD NOT LOAD. The 27B stopped in every load and held 5.9 GB. The
//     supervisor now refuses a brain that never finishes loading here (CrashVerdict.RecordNeverLoads) and
//     asks for a pass at once, and the pass removes it ("Yes, remove it", the owner, 2026-12-22).
//
// A PASS IS THE START-UP'S OWN WORK, NOTHING NEW: the same three sweeps of the model store, the same
// catalogue bootstrap with reclaimInferior on (refresh, assess, tidy), and then the working files. One at
// a time: a pass asked for while one runs is run once more when it ends.

using CircleAI.Assistant;
using CircleAI.Assistant.Device;
using CircleAI.Core;
using CircleAI.Core.Models;
using CircleAI.Device;
using CircleAI.Inference;

namespace CircleAI.Service.Android;

public sealed partial class ServiceApplication
{
    /// <summary>How long after a model lands its pass waits: a bundle lands a file at a time, and one pass is enough.</summary>
    private static readonly TimeSpan LandedSettle = TimeSpan.FromMinutes(1);

    /// <summary>How long an unfinished copy of a store must have gone unwritten before it counts as cut off.</summary>
    private static readonly TimeSpan CutOffAfter = TimeSpan.FromHours(1);

    private readonly object _housekeepGate = new();
    private bool _housekeepRunning;
    private string? _housekeepAgain;
    private System.Threading.Timer? _housekeepSoon;
    private string? _housekeepSoonWhy;

    /// <summary>Wires the passes after start-up: the hourly review's, and the one after a model lands. Main process only.</summary>
    private void InstallHousekeepingPass()
    {
        try
        {
            CircleNeuronService.Housekeep = HousekeepNow;
            BundleModelLoader.ModelLanded += name => HousekeepSoon(name + " landed");
            SayHousekeeping("runs at start-up, a minute after a model lands, at every hourly review, and hourly on a phone below its free-space floor");
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("CircleAI.Housekeeping", "the passes after start-up could not be wired: " + ex.Message);
        }
    }

    /// <summary>A pass, a minute from now: a later call moves it on, so one bundle landing file by file is one pass.</summary>
    private void HousekeepSoon(string why)
    {
        lock (_housekeepGate)
        {
            _housekeepSoonWhy = why;
            _housekeepSoon ??= new System.Threading.Timer(_ =>
            {
                string reason;
                lock (_housekeepGate) reason = _housekeepSoonWhy ?? "a model landed";
                HousekeepNow(reason);
            }, null, System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite);
            _housekeepSoon.Change(LandedSettle, System.Threading.Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Runs a pass now, saying why; one asked for while a pass runs is run once more when it ends. Never throws.</summary>
    private void HousekeepNow(string why)
    {
        lock (_housekeepGate)
        {
            if (_housekeepRunning)
            {
                _housekeepAgain = why;
                SayHousekeeping($"a pass is running; {why} gets the next one");
                return;
            }
            _housekeepRunning = true;
        }

        try
        {
            var reason = why;
            while (true)
            {
                Pass(reason);
                lock (_housekeepGate)
                {
                    if (_housekeepAgain is null) break;
                    reason = _housekeepAgain;
                    _housekeepAgain = null;
                }
            }
        }
        finally
        {
            lock (_housekeepGate) _housekeepRunning = false;
        }
    }

    // One pass: how full the phone is, the model store's sweeps, the catalogue's tidy, the brain's working files.
    private void Pass(string why)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        SayHousekeeping($"a pass for {why}");
        try
        {
            // HOW FULL THE PHONE IS, against the floor below which Android itself struggles (MemoryBudget).
            var probe = DeviceProbe.Snapshot();
            var floor = probe.StorageTotalBytes > 0 ? (long)(probe.StorageTotalBytes * MemoryBudget.FreeFloorFraction) : 0;
            SayHousekeeping(probe.StorageTotalBytes > 0
                ? $"the phone has {MemoryBudget.Human(probe.StorageFreeBytes)} free of {MemoryBudget.Human(probe.StorageTotalBytes)}; its floor is {MemoryBudget.Human(floor)}"
                  + (CatalogueHousekeeping.ShortOfSpace(probe.StorageFreeBytes, probe.StorageTotalBytes) ? ", and it is below it" : "")
                : "the phone's free space cannot be read");

            // THE MODEL STORE'S SWEEPS, as at start-up: each leaves alone what was written inside the hour.
            var store = ModelStore.Path;
            var abandoned = CatalogueHousekeeping.SweepAbandoned(store, TimeSpan.FromHours(1));
            var emptied = CatalogueHousekeeping.SweepEmptyFolders(store, TimeSpan.FromHours(1));
            long orphaned;
            using (var registry = new ModelRegistryService())
            using (var loader = new BundleModelLoader(store, registry))
            {
                orphaned = CatalogueHousekeeping.SweepIncompleteOrphans(store, TimeSpan.FromHours(1),
                    keepModel: name => registry.GetLatestModel(name) is null || loader.ModelPresent(name));
            }
            SayHousekeeping($"swept {MemoryBudget.Human(abandoned)} of abandoned downloads, {emptied} empty folder(s) and {MemoryBudget.Human(orphaned)} of incomplete ones");

            // THE CATALOGUE'S TIDY, as at start-up: refreshed and assessed again, then reclaimed - never the brain either
            // slot runs or is loading, nor the floor this phone has answered with, nor a brain either slot would pick
            // (SlotPicks). Picks that cannot be read keep every model: nothing is removed on a guess.
            string? floorId = null;
            IReadOnlyList<string>? picks = null;
            if (CircleNeuronService.Catalogue is { } catalogue)
            {
                floorId = FloorBrain(catalogue);
                picks = SlotPicks();
                var running = new[]
                {
                    CircleNeuronService.RunningModel, _supervisor?.RunningModel, _deepSupervisor?.RunningModel,
                    Active(_supervisor), Active(_deepSupervisor), floorId,
                };
                var result = CatalogueBootstrap.Run(
                    catalogue,
                    DeviceModelAssessor.ForThisBuild(catalogue),
                    DeviceProbe.Snapshot(),
                    modelsDirectory: store,
                    reclaimInferior: true,
                    keep: id => picks is null || picks.Contains(id, StringComparer.Ordinal)
                                || running.Any(r => string.Equals(r, id, StringComparison.Ordinal)));
                SayHousekeeping($"catalogue: {result.Assessed} assessed, {result.Compatible} run on this device");
            }
            else
            {
                SayHousekeeping("no catalogue in this process: no model was judged");
            }

            // AND THE BRAIN'S WORKING FILES, kept for the same picks.
            SweepWorkingFiles(floorId, SayHousekeeping, picks);
        }
        catch (Exception ex)
        {
            SayHousekeeping($"the pass for {why} failed: {ex.Message}");
        }

        global::Android.Util.Log.Info("CircleAI.Housekeeping",
            $"a pass for {why} took {System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds:F1} s");
    }

    /// <summary>
    /// The engine's working files that serve nobody, removed: those of a model no brain here runs, and a copy a load began and
    /// stopped writing. Said, model by model, whether or not anything went. Never throws.
    /// </summary>
    private long SweepWorkingFiles(string? floorId, Action<string> say, IReadOnlyList<string>? picks = null)
    {
        try
        {
            var store = CircleAI.Inference.Managed.ManagedChatGenerator.DefaultStoreDirectory;
            var inUse = BrainFilesInUse(floorId, picks ?? SlotPicks());
            say("working files kept for " + (inUse.Count == 0 ? "no brain" : string.Join(", ", inUse.OrderBy(f => f, StringComparer.Ordinal))));

            // THE PRIMED STARTS ARE COUNTED, NEVER TOUCHED: the engine keeps a few of them and lets the rest go itself.
            var primed = CacheEviction.BrainFolders(store) is { Count: > 1 } folders ? folders.Skip(1).ToList() : null;
            return CatalogueHousekeeping.SweepWorkingFiles(store, inUse.Contains, CutOffAfter, say, primed);
        }
        catch (Exception ex)
        {
            say("the brain's working files could not be swept: " + ex.Message);
            return 0;
        }
    }

    /// <summary>
    /// The model files ("x.gguf") whose working files stay: what the two slots run or are loading, the floor this phone has
    /// answered with, what each slot would pick next, and a brain whose index is being built or serves.
    /// </summary>
    /// <remarks>
    /// WHAT EACH SLOT WOULD PICK COUNTS TOO, because a pass can run before either has chosen - at start-up the deep slot is
    /// still loading - and the stores of the brain about to load are what its load reads first. The picks are the
    /// supervisor's own (InferenceSupervisor.Choose): the selector's best fit for the deep slot, the best brain kept whole in
    /// RAM for the floor. AN INDEX IS HOURS OF A PHONE'S IDLE TIME, not the seconds a load takes to make a store again, so a
    /// brain whose index is underway or serves keeps it whichever slot runs.
    /// </remarks>
    private HashSet<string> BrainFilesInUse(string? floorId, IReadOnlyList<string>? picks)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        void Add(string? id)
        {
            if (!string.IsNullOrWhiteSpace(id)) ids.Add(id!);
        }

        Add(CircleNeuronService.RunningModel);
        Add(Active(_supervisor));
        Add(Active(_deepSupervisor));
        Add(floorId);

        // NOT A BRAIN THIS PHONE REFUSED: neither slot loads one (CrashVerdict.RecordNeverLoads), so nothing made of it is read.
        using var registry = new ModelRegistryService();
        using var loader = new BundleModelLoader(ModelStore.Path, registry);
        var brains = UsableBrains(registry, loader, CircleNeuronService.Catalogue);

        // WHAT EITHER SLOT WOULD PICK (SlotPicks); every usable brain when that cannot be read.
        foreach (var pick in picks ?? brains.Select(b => b.Name).ToList()) Add(pick);

        foreach (var brain in brains)
        {
            if (BrainInWaiting.IndexOf(brain) is { } index && (!index.Complete || index.Serves)) Add(brain.Name);
        }

        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in ids)
        {
            if (registry.GetLatestModel(id) is { } entry && BrainInWaiting.FileOf(entry) is { } file) files.Add(file);
        }
        return files;
    }

    /// <summary>
    /// The brains the two slots would pick here now (ConcurrentMinds.Picks): the floor's, the deep slot's, and what either
    /// stands in with. Null when they cannot be read - and then the caller keeps every model rather than guess.
    /// </summary>
    /// <remarks>
    /// HOUSEKEEPING FOLLOWS THE MODEL SELECTOR'S RULES (the owner, 2026-12-22: "Housekeeping needs to follow model selector
    /// rules too", then "Yes, change housekeeping that way"). It never removes a brain either slot picks; its own rule - a
    /// smaller brain goes once a better one has loaded here and answers - still applies to the rest, and still replaces
    /// nothing with a pick that has not loaded here. On AngelDust it had removed the floor's 4B for the deep slot's 9B, and
    /// setup fetched the 4B straight back. The usable brains are the supervisor's: not retired, not refused, all on disk, an
    /// engine this build runs, not a companion.
    /// </remarks>
    private static IReadOnlyList<string>? SlotPicks()
    {
        try
        {
            using var registry = new ModelRegistryService();
            using var loader = new BundleModelLoader(ModelStore.Path, registry);
            var usable = UsableBrains(registry, loader, CircleNeuronService.Catalogue);
            var probe = DeviceProbe.Snapshot();

            string? bestFit = null;
            try
            {
                bestFit = DeviceAwareModelSelector.Preferring(CircleNeuronService.Catalogue, registry)
                    .BestFit(probe, ChatCapability.Default)?.ModelId;
            }
            catch
            {
                // a selector that cannot choose names nothing: the deep slot stands in with the best there is
            }

            var picks = ConcurrentMinds.Picks(usable, e => ModelFit.CouldKeepInRam(e, probe), bestFit);
            SayHousekeeping("the slots pick " + (picks.Count == 0 ? "no brain" : string.Join(", ", picks)) + "; housekeeping removes none of them");
            return picks;
        }
        catch (Exception ex)
        {
            SayHousekeeping("the slots' picks could not be read (" + ex.Message + "): every model is kept this pass");
            return null;
        }
    }

    // The brains installed here that a slot may load - the supervisor's "usable" (InferenceSupervisor.Choose).
    private static List<ModelEntry> UsableBrains(ModelRegistryService registry, BundleModelLoader loader, IModelCatalog? catalogue) =>
        loader.InstalledIds()
            .Select(id => registry.GetLatestModel(id))
            .Where(e => e is { Modality: ModelModality.Chat, Retired: false } && !BrainCompanions.IsCompanion(e)
                        && EngineChoice.CanRun(e) && loader.ModelPresent(e.Name) && !CrashVerdict.IsRefused(catalogue, e.Name))
            .Select(e => e!)
            .ToList();

    /// <summary>The brain a slot is loading or running now; null when it is neither - a load that stopped keeps nothing back.</summary>
    /// <remarks>
    /// NOT WHATEVER ITS STATUS LAST NAMED: after the watchdog ended the 27B's load the deep slot's status still named it,
    /// and a pass that kept that back would never remove the brain the phone had just refused (CrashVerdict.RecordNeverLoads).
    /// </remarks>
    private static string? Active(CircleAI.Service.Droid.Inference.InferenceSupervisor? slot) =>
        slot?.Status is { Phase: CircleAI.Assistant.Lifecycle.BrainPhase.Loading or CircleAI.Assistant.Lifecycle.BrainPhase.Ready } status
            ? status.ModelId
            : null;

    /// <summary>The best brain that has answered here at a usable rate (CapabilityLadder.BestKnownGood): never reclaimed.</summary>
    private static string? FloorBrain(IModelCatalog catalogue)
    {
        var trials = CircleAI.SelfKnowledge.SelfModel.Current?.Trials()
                     ?? (IReadOnlyList<CircleAI.Inference.Residency.ModelTrial>)Array.Empty<CircleAI.Inference.Residency.ModelTrial>();
        var installedChat = catalogue.AllAssessed()
            .Where(a => a.Installed && a.Entry.Modality == ModelModality.Chat)
            .Select(a => a.Entry)
            .ToList();
        return CircleAI.Inference.Residency.CapabilityLadder.BestKnownGood(installedChat, trials);
    }

    // Said where every housekeeping line goes: the console, which reaches the log on Android when ILogger does not.
    private static void SayHousekeeping(string line) => Console.WriteLine("CIRCLEAI-HOUSEKEEPING " + line);
}
