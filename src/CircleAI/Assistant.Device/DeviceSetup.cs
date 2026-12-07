// DeviceSetup.cs
//
// First run on this phone, over the same FirstRun planner the native head uses.
//
// THE PLAN IS NOT REIMPLEMENTED. FirstRun.Plan decides what to fetch and in what
// order, and every one of those decisions was argued: two voices by NAME rather
// than by fit, because asking for "a TTS model that fits" once put a Nepali voice
// in an English assistant's mouth; anything already on disk skipped, so an
// interrupted setup resumes rather than restarting; a phone too small for a chat
// model still gets a voice and ears rather than being refused outright.

using CircleAI.Core;
using CircleAI.Core.Models;
using CircleAI.Inference;

namespace CircleAI.Assistant.Device;

/// <inheritdoc />
public sealed class DeviceSetup : ISetup
{
    private static string StorageDir => ModelStore.Path;

    /// <summary>The run in flight, if there is one.</summary>
    /// <remarks>
    /// This service is a singleton, which is what makes one shared run possible:
    /// the page comes and goes, the download does not.
    /// </remarks>
    private Task? _run;

    /// <summary>Who wants to hear about it. The page re-subscribes when it returns.</summary>
    private readonly List<IProgress<SetupProgressReport>> _listeners = [];

    private readonly object _gate = new();

    private readonly ISpokenLanguage? _spoken;

    /// <summary>May this app listen. See IMicrophoneAccess.</summary>
    private readonly IMicrophoneAccess _microphone;

    /// <param name="spoken">
    /// The language this phone is set to, so first run can fetch a voice for it.
    /// </param>
    /// <remarks>
    /// OPTIONAL, so the console head and any test can still new this up. Null
    /// means "no opinion", and the plan falls back to the two fixed voices -
    /// exactly the behaviour that existed before this parameter.
    /// </remarks>
    /// <summary>The footprint budget, so the first-run download can ask before it
    /// spends data and fills the disk. Optional so a non-DI head can still new this
    /// up — the gate is simply skipped when it is absent.</summary>
    private readonly MemoryManager? _memory;

    public DeviceSetup(
        IMicrophoneAccess microphone,
        MemoryManager? memory = null,
        ISpokenLanguage? spoken = null,
        Func<CircleAI.Core.Models.IModelCatalog?>? catalogue = null)
    {
        _microphone = microphone;
        _memory = memory;
        _spoken = spoken;
        _catalogue = catalogue;
    }

    /// <summary>This device's verdicts about its models, read when needed.</summary>
    /// <remarks>
    /// A FUNC AND NOT THE OBJECT, because the host builds this before it builds the
    /// catalogue and an ordering dependency between two lines of OnCreate is a bug
    /// waiting for somebody to reorder them. The same shape as
    /// <c>new LiveSkillStore(() =&gt; CircleNeuronLinkService.Skills)</c> two dozen
    /// lines above it.
    /// </remarks>
    private readonly Func<CircleAI.Core.Models.IModelCatalog?>? _catalogue;

    /// <summary>
    /// Everything that means "do not offer this": the owner turned it off, this
    /// phone was killed by it, or this phone cannot run it.
    /// </summary>
    private Func<string, bool> NotOffered() => NotOfferedHere(_catalogue?.Invoke());

    /// <summary>Models that have loaded on this device: proof that a brain here runs here.</summary>
    private Func<string, bool> Proven() => ProvenHere(_catalogue?.Invoke());

    /// <summary>
    /// Everything that means "do not offer this" on this device, judged against
    /// <paramref name="catalogue"/>: the owner turned it off, this phone was killed by it, or
    /// this phone cannot run it.
    /// </summary>
    /// <remarks>
    /// STATIC, SO THE BACKGROUND FETCHER PLANS WITH THE SAME RULE (OPEN-GAPS A′8). It planned
    /// with none of this - no refusals, no verdicts - so the service that finishes interrupted
    /// downloads could fetch a brain the owner had switched off, behind their back.
    /// </remarks>
    public static Func<string, bool> NotOfferedHere(IModelCatalog? catalogue)
        => CircleAI.Inference.ModelOffer.NotWorthOffering(catalogue, DeclinedModels.Is);

    /// <summary>
    /// Models this device has actually SERVED on - run here at a usable rate - as against ones
    /// it merely LOADED once (<c>Assessment.Proven</c>, which an index-build load sets). The
    /// first-run done-gate counts a present brain as "the phone has a brain" only when it has
    /// served, so a 27B that only ever loaded for its index does not suppress fetching a small
    /// floor the phone can answer on (CapabilityLadder, the servable-floor invariant). The
    /// catalogue is no longer read - the evidence is the device's own trials - but the
    /// parameter stays for the two call sites below.
    /// </summary>
    public static Func<string, bool> ProvenHere(IModelCatalog? catalogue) => id =>
    {
        try
        {
            var trials = CircleAI.SelfKnowledge.SelfModel.Current?.Trials()
                ?? (System.Collections.Generic.IReadOnlyList<CircleAI.Inference.Residency.ModelTrial>)
                       System.Array.Empty<CircleAI.Inference.Residency.ModelTrial>();
            return CircleAI.Inference.Residency.CapabilityLadder.HasServed(id, trials);
        }
        catch { return false; }
    };

    /// <summary>
    /// The first-run plan with this device's refusals: what setup offers, and what the
    /// background fetcher fetches - one rule for both.
    /// </summary>
    public static IReadOnlyList<SetupStep> PlanHere(
        ModelRegistryService registry, BundleModelLoader loader, IModelCatalog? catalogue, string? language) =>
        FirstRun.Plan(registry, loader, DeviceProbe.Snapshot(), speech: true,
                      declined: NotOfferedHere(catalogue), language: language, proven: ProvenHere(catalogue));

    /// <summary>Run something on the UI thread and wait for it.</summary>
    /// <remarks>
    /// WAS MainThread.InvokeOnMainThreadAsync, which is MAUI. Android's own main
    /// looper does the same job and is already here - starting an Activity has
    /// to happen on the UI thread either way, and this library has no reason to
    /// require a UI framework to find that thread.
    /// </remarks>
    private static Task<T> OnMainThreadAsync<T>(Func<T> work)
    {
        var done = new TaskCompletionSource<T>();
        var main = new global::Android.OS.Handler(global::Android.OS.Looper.MainLooper!);

        main.Post(() =>
        {
            // The work is already wrapped by its caller; this guards the POST,
            // so a throw completes the task instead of being lost on a looper
            // thread where nothing is waiting to catch it.
            try { done.TrySetResult(work()); }
            catch (Exception ex) { done.TrySetException(ex); }
        });

        return done.Task;
    }

    /// <summary>The phone's language, for fetching a voice it can answer in.</summary>
    /// <remarks>
    /// WITHOUT THIS THE PLAN WAS THE SAME EVERYWHERE. Two voices were named as
    /// constants - English and the South African set - so a handset in Osaka
    /// downloaded eleven South African languages, no Japanese, and was then shown
    /// a loading screen presenting that as what it could do.
    /// </remarks>
    private string? Language => _spoken?.Current;

    /// <inheritdoc />
    public bool IsRunning
    {
        get { lock (_gate) return _run is { IsCompleted: false }; }
    }

    /// <inheritdoc />
    public Task<Readiness> ReadinessAsync(CancellationToken ct = default)
        => Task.Run(() =>
        {
            using var registry = new ModelRegistryService();
            using var loader = new BundleModelLoader(StorageDir, registry);

            // NOT A RETIRED ONE: a complete Qwen3-0.6B is not a brain any more.
            bool Has(ModelModality m) => registry.AllModels
                .Any(e => e.Modality == m && !e.Retired && loader.ModelPresent(e.Name));

            var voice = Has(ModelModality.Tts);
            var ears = Has(ModelModality.Asr);
            var brain = Has(ModelModality.Chat);
            var anything = voice || ears || brain;

            // The same wording the native screen uses, kept here rather than in
            // the page: it is a description of a device, not of a layout.
            const string lead = "Tap and talk";

            if (voice && ears && brain)
            {
                // FILES ON DISK ARE NOT A BRAIN THAT ANSWERS. This said "Tap and talk"
                // while the brain was loading, had failed, or refused everything it held.
                // The brain's own state, from the one tracker that owns it, says which.
                var said = CircleAI.Device.CircleNeuronService.Readiness?.Current;
                var now = said?.Brain;
                return now?.Phase switch
                {
                    CircleAI.Assistant.Lifecycle.BrainPhase.Loading =>
                        new Readiness(ReadyStage.CanListen, lead, "Getting its brain ready - the first answer may take a moment.", CanTalk: true),
                    CircleAI.Assistant.Lifecycle.BrainPhase.Failed or CircleAI.Assistant.Lifecycle.BrainPhase.Paused =>
                        new Readiness(ReadyStage.CanListen, lead, CircleAI.Assistant.Lifecycle.ReadinessSentences.For(now), CanTalk: true),
                    CircleAI.Assistant.Lifecycle.BrainPhase.NoModel =>
                        new Readiness(ReadyStage.NeedsSetup, "Finish setting it up", CircleAI.Assistant.Lifecycle.ReadinessSentences.NoModel, CanTalk: false),
                    // READY TO TALK TO - and the quieter line says how far the brain's indexing has got, or once it is
                    // complete that it learns from use (IndexReadiness); nothing where the service reports no index.
                    _ => new Readiness(ReadyStage.Ready, lead, CircleAI.Assistant.Lifecycle.IndexReadiness.Caption(said), CanTalk: true),
                };
            }

            // "GETTING READY" IS ONLY TRUE WHILE SOMETHING IS ACTUALLY COMING.
            //
            // This used to be the resting state for half the permutations - ears
            // but no voice, a brain but neither, anything that was not one of the
            // three cases spelled out below - and it told the owner of the phone
            // "you can talk to it in a moment" when nothing was downloading and
            // nothing ever would. There is no background fetcher in this app;
            // the only thing that fetches is the wizard, and Home only offers the
            // wizard when the stage is NeedsSetup. So every one of those states
            // was a dead end that claimed to be progress: wait for a moment that
            // never comes, with no way from that screen to make it come.
            //
            // IsRunning is what makes the sentence checkable rather than hopeful.
            //
            // TWO SENTENCES WHILE IT RUNS, NOT ONE. This branch returned "Getting
            // ready - you can talk to it in a moment" for the whole download, and
            // handed back CanTalk: true halfway through it. So from the moment
            // the voice and the ears had landed the circle worked and the screen
            // was still telling the person to wait - advertising the slower half
            // of the interface for the forty minutes the brain takes.
            //
            // The other head's Readiness.From says "Tap and talk" the instant
            // those two are present, and it is the thing worth copying: the plan
            // is ordered voice-then-ears-then-brain precisely so that this moment
            // arrives early.
            if (IsRunning)
                return voice && ears
                    ? new Readiness(ReadyStage.CanListen, lead,
                        "Still waking up - the first answer may take a moment.",
                        CanTalk: true)
                    : new Readiness(ReadyStage.Waking, "Getting ready",
                        "You can talk to it in a moment.", CanTalk: false);

            // CAN TALK BEFORE IT CAN THINK. As soon as it can hear and speak,
            // pressing the circle does something useful even though the brain is
            // not here - Home's tap greets you in a catalogued language.
            if (voice && ears)
                return new Readiness(ReadyStage.CanListen, lead,
                    "Answering still needs a download.", CanTalk: true);

            // ANYTHING ELSE IS MISSING SOMETHING AND NOTHING IS COMING FOR IT, so
            // it says so and the tap goes where that can be fixed. Two wordings,
            // because arriving at a fresh phone and coming back to a half-finished
            // one are different moments: one is an invitation, the other is a job
            // left undone, and the second must not read as though nothing has been
            // done at all.
            return anything
                ? new Readiness(ReadyStage.NeedsSetup, "Finish setting it up",
                    "Some of it is still missing. Tap to get the rest.", CanTalk: false)
                : new Readiness(ReadyStage.NeedsSetup, "Let's set it up",
                    "It needs a few things first. Tap to start.", CanTalk: false);
        }, ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<SetupItem>> PlanAsync(CancellationToken ct = default)
        => Task.Run<IReadOnlyList<SetupItem>>(() =>
        {
            using var registry = new ModelRegistryService();
            using var loader = new BundleModelLoader(StorageDir, registry);

            // speech: true, because this head compiles the voice stack in. The
            // chat-only APK passes false so setup does not spend somebody's data
            // on 140 MB no line of that binary can open.
            // declined: WHAT THE OWNER TURNED OFF STAYS OFF. This argument has
            // been on Plan the whole time and only the native sample passed it,
            // so on this head - the one that ships - removing an ability and
            // reopening the app quietly downloaded it again.
            // AND WHAT THIS PHONE CANNOT RUN, which is the other half of the same
            // question. A Circle OS device was offered a 22.8 GB model at an honest
            // size, accepted it, and the load aborted the process and took a dozen
            // system apps with it. The offer was the defect.
            return PlanHere(registry, loader, _catalogue?.Invoke(), Language)
                .Select(s => new SetupItem(s.Title, s.Model.TotalBytes))
                .ToList();
        }, ct);

    /// <inheritdoc />
    public Task<Census> CensusAsync(CancellationToken ct = default)
        => Task.Run(() =>
        {
            using var registry = new ModelRegistryService();
            using var loader = new BundleModelLoader(StorageDir, registry);

            // speech: true for the same reason PlanAsync passes it - this head
            // compiles the voice stack in, and a census that counted a voice a
            // chat-only build cannot open would be describing a different app.
            // NotOffered() HERE TOO, AND IT WAS MISSING. PlanAsync passes it and
            // this did not, so the rows a person READS and the work the app DOES
            // were computed from different lists: a model this phone had been
            // killed by, or cannot run, was filtered out of the plan and still
            // counted in the census. Census's own header calls itself "the same
            // list Plan walks" - it was not.
            //
            // The P30 showed the cost on 2026-10-09: a 2.85 GB brain it could
            // not load, sitting in the count of what it has.
            var census = FirstRun.Census(registry, loader, DeviceProbe.Snapshot(),
                                         speech: true, declined: NotOffered(), language: Language,
                                         proven: Proven());

            return new Census(
                census.Rows
                    .Select(r => new CensusRow(r.Title, r.Present, r.Bytes, r.Detail, r.Have))
                    .ToList(),
                census.Present,
                census.Total,
                Census.Line(census.Present, census.Total));
        }, ct);

    /// <inheritdoc />
    public Task RunAsync(IProgress<SetupProgressReport> progress, CancellationToken ct = default)
    {
        lock (_gate)
        {
            // ATTACH, DO NOT DUPLICATE. Whoever asks second is a page that came
            // back to a download already in progress, not a second download.
            _listeners.Add(progress);
            if (_run is { IsCompleted: false }) return _run;

            _run = Task.Run(async () =>
            {
                // HOUSEKEEPING BEFORE PULLING MODELS: this is a pull path too, started from
                // the app, and it used to plan before the catalogue had been assessed.
                await CircleAI.Inference.ModelSetup.WaitForHousekeepingAsync(
                    CircleAI.Device.CircleNeuronService.HousekeepingDone, _ => { }, ct).ConfigureAwait(false);

                using var registry = new ModelRegistryService();
                using var loader = new BundleModelLoader(StorageDir, registry);
                // declined, for the same reason as above: this is the call that
                // actually spends somebody's data, so a forgotten refusal here
                // costs them megabytes rather than only a wrong list.
                var steps = PlanHere(registry, loader, _catalogue?.Invoke(), Language);

                // THE WHOLE PLAN ON THE SETUP BOARD, IN ITS OWN WORDS, before the first byte
                // (Step 4): an app polling SetupProgress sees every item queued, not only this one.
                foreach (var step in steps)
                {
                    var (have, _) = loader.Progress(step.Model.Name);
                    SetupBoard.Queue(step.Model.Name, step.Title, step.Model.TotalBytes, have);
                }

                // PREVENTION FOR THE ESSENTIALS TOO. First run is the largest
                // download Circle AI ever asks for; refusing upfront with the
                // reason beats filling the disk and dying on the last file. Cache
                // is cleared if that alone makes room; if the phone cannot hold the
                // essentials even then, the run stops with the shortfall named.
                if (_memory is { } mm && steps.Count > 0)
                {
                    var total = steps.Sum(s => s.Model.TotalBytes);
                    var budget = mm.CanDownload(total);
                    if (budget.Verdict == FootprintVerdict.ReclaimFirst) mm.ReclaimCaches();
                    else if (budget.Verdict == FootprintVerdict.WontFit)
                        throw new System.IO.IOException(budget.Message);
                }

                var inner = new Progress<SetupProgress>(p =>
                {
                    var report = new SetupProgressReport(
                        p.Index, p.Count, p.Title, p.Fraction, p.Remaining, Phase(p.Phase));

                    // Copied under the lock: a page attaching mid-report would
                    // otherwise mutate the list being walked.
                    IProgress<SetupProgressReport>[] listeners;
                    lock (_gate) listeners = _listeners.ToArray();
                    foreach (var l in listeners) l.Report(report);
                });

                try
                {
                    await FirstRun.RunAsync(loader, steps, inner, ct).ConfigureAwait(false);
                }
                finally
                {
                    // A finished run holds nothing: the next Start is a real
                    // start, and a page that never came back is not kept alive
                    // by a list this class owns.
                    lock (_gate) _listeners.Clear();
                }
            }, ct);

            return _run;
        }
    }

    /// <summary>Six engine states, mapped to the three a person can act on.</summary>
    /// <remarks>
    /// THE MAPPING LIVES HERE AND NOWHERE ELSE, because the shared UI assembly
    /// may not reference CircleAI.Core - a browser loads it. Resuming and
    /// Retrying are still FETCHING as far as somebody waiting is concerned:
    /// bytes are on their way and the estimate still means something. What they
    /// must not be is silently identical to Verifying, which is the state that
    /// looks like a hang.
    /// </remarks>
    static SetupPhase Phase(CircleAI.Core.DownloadPhase phase) => phase switch
    {
        CircleAI.Core.DownloadPhase.Verifying => SetupPhase.Checking,
        CircleAI.Core.DownloadPhase.Cached    => SetupPhase.Checking,
        CircleAI.Core.DownloadPhase.Complete  => SetupPhase.Done,
        _                                     => SetupPhase.Fetching,
    };

    /// <inheritdoc />
    public async Task<bool?> AllowMicrophoneAsync(CancellationToken ct = default)
    {
        return await _microphone.GrantedAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<bool> BackgroundAllowedAsync(CancellationToken ct = default)
        => Task.Run(() =>
        {
            try
            {
                var context = Android.App.Application.Context;
                var pm = (Android.OS.PowerManager?)context.GetSystemService(
                    Android.Content.Context.PowerService);

                // NO POWER MANAGER MEANS NO QUESTION TO ASK, not a refusal. The
                // switch would otherwise offer a fix for something it cannot
                // check, on a phone where nothing is wrong as far as anyone can
                // tell.
                return pm is null || pm.IsIgnoringBatteryOptimizations(context.PackageName!);
            }
            catch
            {
                // Same reasoning: an exemption we cannot read is not an
                // exemption we know is missing.
                return true;
            }
        }, ct);

    /// <inheritdoc />
    /// <remarks>
    /// PORTED FROM HomeActivity.AskToKeepRunning, vendor list and all. Huawei,
    /// Xiaomi, Oppo and Vivo each kill foreground services on their own schedule
    /// whatever Android says, and only the owner can exempt an app - so the
    /// standard intent is tried first, and the vendor's own screen after it.
    /// Every one of them is wrapped: these components move between firmwares,
    /// and an assistant that crashes asking permission to keep running is worse
    /// than one that quietly cannot.
    /// </remarks>
    public Task<bool> AllowBackgroundAsync(CancellationToken ct = default)
        => OnMainThreadAsync(() =>
        {
            var context = Android.App.Application.Context;
            var package = context.PackageName!;

            // ActivityNotFoundException IS the signal, and the only reliable one.
            // ResolveActivity looks like the tidier check and is a trap here:
            // from API 30 it returns null for any package this app cannot "see"
            // under the visibility rules, so it would report the Huawei and MIUI
            // screens below as absent on the very phones that have them. Starting
            // and catching is what distinguishes "no such screen" from "hidden
            // from me", because a filtered target throws too.
            //
            // What it CANNOT tell us is that a screen opened and instantly closed
            // itself - which is what the battery dialog did without the manifest
            // permission, and why that permission, not this helper, is the fix.
            bool Open(Android.Content.Intent intent)
            {
                try
                {
                    intent.SetFlags(Android.Content.ActivityFlags.NewTask);
                    context.StartActivity(intent);
                    return true;
                }
                catch { return false; }
            }

            // The standard one first. On phones that honour it, this is the whole fix.
            try
            {
                var pm = (Android.OS.PowerManager?)context.GetSystemService(
                    Android.Content.Context.PowerService);
                if (pm is not null && !pm.IsIgnoringBatteryOptimizations(package))
                {
                    if (Open(new Android.Content.Intent(
                            Android.Provider.Settings.ActionRequestIgnoreBatteryOptimizations,
                            Android.Net.Uri.Parse("package:" + package))))
                        return true;

                    CircleAI.Voice.VoiceTrace.Write(
                        "battery exemption: the standard dialog did not resolve; trying the vendor screens");
                }

                // Already exempt. Nothing to open, and nothing wrong.
                else if (pm is not null) return true;
            }
            catch (Exception ex)
            {
                CircleAI.Voice.VoiceTrace.Write("battery exemption unavailable: " + ex.Message);
            }

            // Then the vendor's own list. Huawei first - it is the phone this was
            // built and measured on, and the one most likely to kill the service.
            foreach (var (pkg, cls) in new[]
            {
                ("com.huawei.systemmanager", "com.huawei.systemmanager.startupmgr.ui.StartupNormalAppListActivity"),
                ("com.huawei.systemmanager", "com.huawei.systemmanager.optimize.process.ProtectActivity"),
                ("com.miui.securitycenter",  "com.miui.permcenter.autostart.AutoStartManagementActivity"),
                ("com.coloros.safecenter",   "com.coloros.safecenter.permission.startup.StartupAppListActivity"),
                ("com.vivo.permissionmanager","com.vivo.permissionmanager.activity.BgStartUpManagerActivity"),
            })
            {
                try
                {
                    var intent = new Android.Content.Intent();
                    intent.SetComponent(new Android.Content.ComponentName(pkg, cls));
                    if (Open(intent)) return true;
                }
                catch { /* not this vendor, or not this firmware */ }
            }

            // LAST RESORT, AND IT ALWAYS EXISTS. The whole-phone battery list is
            // stock Android and needs no permission, so even a firmware that
            // hides every screen above still lands somebody one scroll away from
            // the switch. Worse than the direct dialog, infinitely better than a
            // button that does nothing.
            foreach (var action in new[]
            {
                Android.Provider.Settings.ActionIgnoreBatteryOptimizationSettings,
                Android.Provider.Settings.ActionApplicationDetailsSettings,
            })
            {
                try
                {
                    var intent = new Android.Content.Intent(action);
                    if (action == Android.Provider.Settings.ActionApplicationDetailsSettings)
                        intent.SetData(Android.Net.Uri.Parse("package:" + package));
                    if (Open(intent)) return true;
                }
                catch { /* nothing left to try */ }
            }

            return false;
        });

    /// <inheritdoc />
    public Task<IReadOnlyList<TourStep>> TourAsync(
        TimeSpan remaining, CancellationToken ct = default)
        => Task.Run<IReadOnlyList<TourStep>>(() =>
        {
            // UNDER TWO MINUTES IS NOT WORTH INTERRUPTING. On a fast link setup
            // barely appears, and a tour that flashes up and vanishes is noise.
            if (remaining < TimeSpan.FromMinutes(2)) return [];

            using var registry = new ModelRegistryService();
            using var loader = new BundleModelLoader(StorageDir, registry);

            // NOT A RETIRED ONE: a complete Qwen3-0.6B is not a brain any more.
            bool Has(ModelModality m) => registry.AllModels
                .Any(e => e.Modality == m && !e.Retired && loader.ModelPresent(e.Name));

            var steps = new List<TourStep>();
            var budget = remaining.TotalSeconds;

            void Offer(string title, string body, string? action, string? route, int seconds)
            {
                if (seconds > budget) return;
                steps.Add(new TourStep(title, body, action, route));
                budget -= seconds;
            }

            if (Has(ModelModality.Tts))
                Offer("Your language",
                      "Hear it speak, and pick the one you want to be answered in.",
                      "Choose a language", "languages", 90);

            // "#microphone", not "wake". A label that says "allow" has to allow,
            // not travel somewhere that happens to ask on arrival.
            //
            // AND THE WORDS COME FROM ONE PLACE NOW. This said "Nothing is kept",
            // which is the claim the review of 2026-10-23 found to be false in five
            // places at once: the listening is not kept, and what you ASK is - for
            // seven days, with its answer. MicrophoneAsk owns both halves.
            Offer("Let it hear you",
                  MicrophoneAsk.SoundNotKept + " " + MicrophoneAsk.AsksKept,
                  MicrophoneAsk.Action, MicrophoneAsk.Route, 20);

            // NAMELESS ON PURPOSE, because this screen does not own the phrase and
            // naming it here has already drifted once. It said "Hey B" while the
            // listener on the same phone had loaded [Hey Circle AI] from
            // wake-en.txt - so the app's own tour taught a phrase that could not
            // match, and anybody following it would conclude the wake word was
            // broken when it was working exactly as built.
            //
            // Reading the real phrase here would only move the problem along: it
            // makes a second reader, free to disagree the next time the source
            // changes. The wake screen already shows the phrase and listens for
            // it, so this sends them there and claims nothing it cannot know.
            if (Has(ModelModality.WakeWord))
                Offer("Wake it by name",
                      "Wake it without touching the phone. The next screen shows the phrase "
                    + "and lights up when it hears you.",
                      "Try the wake word", "wake", 60);

            // THE STEP THAT DECIDES WHETHER ANY OF THE REST SURVIVES. Huawei,
            // Xiaomi, Oppo and Vivo all kill foreground services on their own
            // schedule whatever Android says, and only the owner can exempt an
            // app. Skip it and the assistant goes deaf an hour later for reasons
            // nobody can see - the phone will not say it did it.
            Offer("Keep it awake",
                  "This phone stops apps in the background. Allowing it to run means "
                + "it can still hear you later.",
                  "Allow it to run", TourActions.BackgroundRoute, 40);

            Offer("Build your CV while you wait",
                  "Answer a few questions and it writes one for you.",
                  "Start my CV", "career", 120);

            return steps;
        }, ct);

    /// <inheritdoc />
    /// <remarks>TRUE: this head IS the service. There is no link to approve.</remarks>
    public Task<bool> LinkApprovedAsync(CancellationToken ct = default) => Task.FromResult(true);

    /// <inheritdoc />
    /// <remarks>TRUE, and no sheet is shown: see <see cref="LinkApprovedAsync"/>.</remarks>
    public Task<bool> ApproveLinkAsync(CancellationToken ct = default) => Task.FromResult(true);
}
