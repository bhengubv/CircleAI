// ServiceApplication.cs
//
// The standalone CircleAI service, bootstrapped.
//
// EVERYTHING HERE WAS IN THE HYBRID SAMPLE'S MauiProgram, which is the thing this
// app exists to undo. LinkIpc.HostPackage named the sample, so "the shared brain on
// this device" was something a person got by installing a demo — and any second app
// that wanted it had to hope the demo was still there. The host is now an app of its
// own, and the sample is one of its clients.
//
// WHAT AN APPLICATION CLASS IS FOR HERE: the link service can be bound by another app
// before anybody opens this one, and OnBind runs with whatever statics were set at
// process start. Wiring in an Activity would mean the first bind after a cold start
// found no grant store and no memory — so it happens here, before any component runs.

using Android.App;
using Android.Runtime;
using CircleAI.Core;
using CircleAI.Device;
using CircleAI.Linking;
using CircleAI.Assistant;
using CircleAI.Skills;
using CircleAI.Assistant.Device;
using CircleAI.Core.Models;
using CircleAI.Inference;
using CircleAI.Memory;

// Aliased because this file shares one assembly with the MAUI-targeting android
// leg from 3.8.1, and Microsoft.Maui.Controls is in scope here.
using Application = Android.App.Application;

namespace CircleAI.Service.Android;

// WHAT THIS APP IS CALLED AND WHAT IT LOOKS LIKE, in one place.
//
// IT HAD NEITHER. The label read "CircleAI" - the same string as the app, so the two
// entries in Settings > Apps were indistinguishable - and no icon was set at all, so
// Android drew its generic placeholder. Confirmed on a P30 on 2026-10-01: dumpsys
// reported no icon, and the App info page showed the default glyph. A store listing
// cannot ship that, and neither can somebody trying to work out which of the two is
// holding their microphone.
//
// HERE RATHER THAN IN AndroidManifest.xml, and the difference is not cosmetic: this
// attribute WINS over the template's <application> element, so a label set in the
// manifest is silently discarded. Measured - the manifest said "Circle AI Service"
// and `aapt2 dump badging` read back "CircleAI". One owner, and it is this line.
//
// THE SAME MARK AS THE APP, deliberately. It is one product; a second identity for
// the engine behind it would be a thing to distrust rather than to recognise. The
// NAME is what separates them in the list.
//
// AND THE MARK IS GENERATED, NOT COPIED. Resources/drawable/ic_launcher*.xml come
// out of tools/brand-mark/gen_mark.py, from the same strokes() that writes the app's
// appicon.svg - so the logo cannot drift between the app and the service that answers
// for it. They were 22 PNGs lifted out of the MAUI head's build output for a while,
// which is a second copy of the mark with no owner.
//
// VECTORS BECAUSE THIS IS NOT A MAUI PROJECT. There is no resizetizer in a plain
// Android SDK build to turn an svg into five densities, and the geometry is in the
// generator anyway. ic_launcher.xml is the whole icon in one vector for the API 24-25
// floor; drawable-anydpi-v26 carries the adaptive version for everything newer.
//
// No RoundIcon: an adaptive icon is masked by the launcher, so a separate round
// drawable would be a second thing to keep in step for no visible gain.
[Application(
    Label = "Circle AI Service",
    Icon  = "@drawable/ic_launcher")]
public sealed partial class ServiceApplication : Application
{
    public ServiceApplication(IntPtr handle, JniHandleOwnership transfer)
        : base(handle, transfer) { }

    /// <summary>What the brain is told it can do: the manifest, then the packs.</summary>
    /// <remarks>
    /// THE LIBRARY IS NOT OPEN YET WHEN THIS RUNS. Opening it unpacks 20 MB out of
    /// the APK so it happens on a background task, while the brain is built eagerly
    /// so a question never waits on a cold model. LiveSkillStore is asked on every
    /// call rather than captured once, so the library joins the moment it lands
    /// instead of missing the composite by a second and never reaching the model.
    /// </remarks>
    private static ISkillStore ServiceSkills()
        => new CompositeSkillStore(
        [
            CapabilityManifestSkillStore.Default,
            ConsumerSkillPack.Shared,
            new LiveSkillStore(() => CircleNeuronLinkService.Skills),
        ]);

    /// <summary>The supervised brain, for memory signals. Main process only.</summary>
    private CircleAI.Service.Droid.Inference.InferenceSupervisor? _supervisor;

    /// <summary>The deep brain's supervisor (":inference2") — the second concurrent mind. Main process only.</summary>
    private CircleAI.Service.Droid.Inference.InferenceSupervisor? _deepSupervisor;

    /// <summary>Android asked this process to give memory back.</summary>
    public override void OnTrimMemory([GeneratedEnum] global::Android.Content.TrimMemory level)
    {
        base.OnTrimMemory(level);
        _supervisor?.OnTrimMemory((int)level);
    }

    /// <summary>
    /// THE INFERENCE PROCESS GETS THE BRAIN'S OPTIONS AND NOTHING ELSE. OnCreate runs in
    /// every process of this package; everything below it - grants, memory, voice, wake,
    /// catalogue, downloads - belongs to the main process and must not run twice.
    /// </summary>
    private void OnCreateInferenceProcess()
    {
        AndroidDeviceMemory.Install(this);
        base.OnCreate();
        InstallLogging("inference");
        InstallBalance();
        InstallWolverineFiles(inferenceProcess: true);
        global::Android.Util.Log.Info("CircleAI.Worker", "inference process started");

        // THE KEPT RECORDS OF INDEX CHECKS, READ BY THE ENGINE IN THIS PROCESS: which share of a brain's neurons was tried
        // and failed, so its next index lists more (IndexingRungs) even where the phone cleared the engine's cache folder.
        // The service's process sets the same folder for the climb (BrainInWaiting.KeptChecksDirectory, below).
        CircleAI.Inference.Managed.Store.IndexingQueue.KeptDirectory = System.IO.Path.Combine(FilesDir!.AbsolutePath, "CircleAI", "index-checks");

        // A TEST SWITCH, NOT A LOG: with soak/prompt-dump.on in this app's own test folder,
        // the exact text handed to the model each turn is written beside it, so what it
        // receives is read rather than assumed - on 2026-10-20 the persona had never
        // reached it. Off unless a developer has put that file there AND armed the switches
        // from adb (see TestSwitchesArmedFile): the folder is not this app's alone.
        try
        {
            var testDir = System.IO.Path.Combine(GetExternalFilesDir(null)!.AbsolutePath, "soak");
            if (!System.IO.File.Exists(TestSwitchesArmedFile(this))) testDir = string.Empty;
            if (testDir.Length > 0 && System.IO.File.Exists(System.IO.Path.Combine(testDir, "prompt-dump.on")))
            {
                var dumpFile = System.IO.Path.Combine(testDir, "prompt-dump.txt");
                CircleAI.Inference.QwenTextGenerator.PromptDump = text => System.IO.File.AppendAllText(dumpFile, text);
                global::Android.Util.Log.Info("CircleAI.Worker", "prompt dump on");
            }

            // THE SAME KIND OF SWITCH for how the notes are worded: soak/notes-template.txt,
            // one line, "\n" for a line break, "{notes}" and "{question}" where they go. A
            // wording is measured by writing the file and restarting this process - not by a
            // build of the whole service for each one.
            var templateFile = System.IO.Path.Combine(testDir, "notes-template.txt");
            if (testDir.Length > 0 && System.IO.File.Exists(templateFile))
            {
                CircleAI.Hosting.AIService.NotesTemplateForTest =
                    System.IO.File.ReadAllText(templateFile).Trim().Replace("\\n", "\n", StringComparison.Ordinal);
                global::Android.Util.Log.Info("CircleAI.Worker", "notes template from the test folder");
            }

            // AND FOR THE SAMPLER: soak/sampler.json, read when the model loads. Greedy makes
            // an answer depend on its input alone - so two answers to one input that differ
            // prove something else reached the model.
            var samplerFile = System.IO.Path.Combine(testDir, "sampler.json");
            if (testDir.Length > 0 && System.IO.File.Exists(samplerFile))
            {
                CircleAI.Inference.QwenTextGenerator.SamplerJsonForTest = System.IO.File.ReadAllText(samplerFile).Trim();
                global::Android.Util.Log.Info("CircleAI.Worker", "sampler from the test folder");
            }


            // AND THE EXPERIMENT THIS PRODUCT'S OWN MMAP NOTES ASK FOR AND NOBODY EVER RAN:
            // soak/force-mmap.on puts a model that FITS IN RAM through the mmap +
            // single-thread path, which otherwise only a 30B-class MoE can reach, because
            // QwenTextGenerator.MmapWeightThresholdBytes is 8 GB.
            //
            // WHAT IT IS FOR. Measured on the P30 on 2026-10-28, the brain is read eagerly
            // into anonymous memory and a release therefore costs the whole load again:
            //
            //     brain ready: Qwen3.5-0.8B-MNN in 14926 ms
            //
            // Mapped weights are file-backed, so the kernel's page cache can survive a
            // release and make the reload cheap. The price is the other half of that path:
            // QwenTextGenerator pairs mmap with TrySetThreads(1), against a prefill
            // measured at 28,8 ms/token on four threads. Cheap reloads, dearer tokens -
            // a trade with a number on each side and no way to pick between them by
            // argument.
            //
            // A SWITCH RATHER THAN A BUILD, because both arms have to run on the same
            // phone minutes apart. Measuring one configuration today and the other
            // tomorrow lets the room and the thermal state answer instead, which is
            // exactly how an AGC measurement went wrong earlier on 2026-10-28: a
            // sequential sweep read a tenfold difference that an interleaved re-run put
            // at 0,86 with the spreads overlapping.
            //
            // ForceMmap was ALREADY reachable - a public static, set the way
            // AllowKvCacheMmap is. What it never had was anybody setting it, which is
            // this repo's named most common defect wearing a different hat.
            //
            // AND IT HAS NOW BEEN RUN. P30, 2026-10-28, three interleaved rounds,
            // Qwen3.5-0.8B-MNN, the service's own 72-token startup warm-up as the
            // prompt. thread_num read back from mnnbridge's config line each run, so
            // the arm is proven engaged rather than assumed - 4 with the marker off, 1
            // with it on, six runs for six:
            //
            //                      mmap OFF (eager, 4 thr)   mmap ON (mapped, 1 thr)
            //   brain ready            15 285 ms                 19 892 ms
            //                     (13 762-16 615)           (19 353-20 861)
            //   prefill, 72 tok         3 223 ms                  8 305 ms
            //                      (2 513-4 042)             (8 075-8 608)
            //   prefill per token         44,8 ms                  115,3 ms
            //   decode                    149 ms                    335 ms
            //                        (112-188)                 (286-395)
            //
            // EVERY SPREAD IS NON-OVERLAPPING, so these are differences and not drift.
            //
            // THE PREMISE WAS WRONG, AND IT WAS MINE. The reason to try this was that
            // mapped weights are file-backed, so the kernel's page cache should survive
            // a release and make the reload cheap. Mapping made the load 4,6 s SLOWER -
            // and because the arms alternated minutes apart, the weights were recently
            // read in both cases, so a cold cache cannot explain it away. There is no
            // upside here to weigh the single thread against: mmap is worse on the load
            // AND 2,6x worse per prefill token AND 2,3x worse on decode.
            //
            // SO THE 8 GB THRESHOLD IS RIGHT, and the ~15 s load is not something mmap
            // can buy down on this phone. That leaves NOT EVICTING as the only lever
            // that matters - see InferenceSupervisor.OnTrimMemory, which no longer
            // releases the brain on a routine RUNNING_CRITICAL.
            //
            // The switch stays, off, because it is the instrument that produced the
            // table above and a phone with real memory bandwidth may well answer
            // differently. It is not a recommendation.
            if (testDir.Length > 0 && System.IO.File.Exists(System.IO.Path.Combine(testDir, "force-mmap.on")))
            {
                CircleAI.Inference.QwenTextGenerator.ForceMmap = true;
                global::Android.Util.Log.Info("CircleAI.Worker",
                    "FORCE MMAP ON (soak/force-mmap.on): weights memory-mapped and MNN capped "
                    + "to ONE thread for every model, not just the giants. Expect cheaper "
                    + "reloads and dearer tokens. Delete the file to go back to eager loading.");
            }
        }
        catch { /* no test folder, no switches */ }

        var nativeDir = ApplicationInfo?.NativeLibraryDir;
        CircleAI.Service.Droid.Inference.InferenceWorkerService.OptionsFactory = request => new CircleAI.Hosting.AIOptions
        {
            NativeLibDir          = nativeDir,
            ModelStorageDirectory = request.ModelDirectory,
            ModelId               = request.ModelId,
            WarmOnStart           = true,
            NeverFetch            = true,
            SkipLoadHash          = request.SkipLoadHash,
            SystemPrompt          = AssistantPersona.Prompt,
            OverviewAnswer        = AssistantPersona.CanDoSpoken,

            // The same notes as the desktop's - see BrainSkills.
            SkillStore = CircleAI.Service.BrainSkills.Embedded(),

            // TOOLS FOR A TURN THAT ALLOWS THEM (OPEN-GAPS A16). The queue carries "tools allowed"
            // to here now; the battery, a sum and a search all run in this process - the same app,
            // its network and its battery reading - and each that runs is said in the log by name,
            // never its arguments or its result.
            ToolBridge = new CircleAI.Tools.LoggedToolBridge(
                new CircleAI.Assistant.CircleAIToolBridge(BatteryPercent),
                line => CircleAI.Core.Logging.CircleLog.Info("Tools", line)),

            // A PICTURE TO A BRAIN THAT CAN SEE (S9): the phone's eyes model, admitted beside the
            // brain if it fits - and never the text brain answering about a picture it never got.
            Router = new CircleAI.Hosting.Neuron.SightRouter(),
        };
    }

    /// <summary>Who the recorded-question run asks as.</summary>
    private const string QualityCaller = "internal:quality";

    /// <summary>The flag that lets the files in soak/ act as test switches: in this app's internal storage.</summary>
    /// <remarks>
    /// THE SWITCHES' FOLDER IS NOT THIS APP'S ALONE. /sdcard/Android/data/.../soak is group
    /// sdcard_rw on the P30 (Android 10, listed 2026-10-20), so an app holding storage
    /// permission can write there - and could have turned the prompt dump on and read every
    /// question, or planted a wording for the notes into every turn. A file there now counts
    /// only while this flag exists, and only a DUMP-protected adb broadcast (SoakReceiver,
    /// "arm" and "disarm") sets or clears it; no other app can reach internal storage.
    /// </remarks>
    private static string TestSwitchesArmedFile(global::Android.Content.Context context) =>
        System.IO.Path.Combine(context.FilesDir!.AbsolutePath, "CircleAI", "state", "test-switches.armed");

    private CircleAI.Hosting.ThermalThrottleService? _thermal;

    /// <summary>
    /// THE DEVICE'S CONDITIONS, FOR EVERY ANSWER THIS PROCESS GIVES (OPEN-GAPS A11, A13). The
    /// thermal service was written and never built; it now polls the phone's own thermal status,
    /// and the battery is read whenever a power budget is resolved - so a hot phone and a nearly
    /// flat one step the budget down as PowerBudgetPolicy always said they would. Each process
    /// that generates installs its own: the policy's reader is per process.
    /// </summary>
    private void InstallBalance()
    {
        try
        {
            var thermal = _thermal = new CircleAI.Hosting.ThermalThrottleService(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<CircleAI.Hosting.ThermalThrottleService>.Instance);
            thermal.StateChanged += (_, state) => CircleAI.Core.Logging.CircleLog.Info("Balance", $"thermal state {state}");
            thermal.StartMonitoring();
            // EACH READER ASKS PretendConditions FIRST: an adb check (S9) can pretend a low battery or
            // a hot phone for a few minutes, and with nothing pretended these are the phone's own.
            CircleAI.Inference.PowerBudgetPolicy.Conditions = () =>
                (CircleAI.Service.Droid.PretendConditions.Battery(BatteryPercent()),
                 CircleAI.Service.Droid.PretendConditions.Hot(thermal.ShouldPauseInference));

            // AND STEP 1 READS THE SAME DEVICE (S4): the brain plan sees the battery, the charger,
            // the heat and the kind of device this is - things Core cannot read on a phone.
            CircleAI.Core.DeviceContext.PowerProbe = () => new CircleAI.Core.PowerState(
                CircleAI.Service.Droid.PretendConditions.Battery(BatteryPercent()),
                CircleAI.Service.Droid.PretendConditions.Charging(Plugged()),
                CircleAI.Service.Droid.PretendConditions.Hot(thermal.ShouldPauseInference));
            CircleAI.Core.DeviceContext.FormFactorProbe = FormFactorHere;

            // AND WHETHER SOMEBODY IS USING THE PHONE, AS ITS SCREEN SAYS IT. Work that waits for an idle phone - the
            // brain's indexing, a unit at a time - asks this before it starts and while it runs.
            CircleAI.Core.DeviceContext.InUseProbe = InUse;

            // AND THE PHONE'S OWN LOW-MEMORY LINE: the memory available under which Android begins ending other apps'
            // processes. The indexing keeps a quarter clear of it (IndexingWhen.ShortOfMemory).
            CircleAI.Core.DeviceContext.LowMemoryLineProbe = LowMemoryLine;
        }
        catch (Exception ex)
        {
            CircleAI.Core.Logging.CircleLog.Warn("Balance", "the device's conditions are not read here: " + ex.GetType().Name);
        }
    }

    // Whether somebody is using the phone, as its screen says it (IndexingWhen.InUse): no when it is dark, yes when it is
    // lit and would go dark by itself - and null, the screen does not say, when the phone is keeping it lit or will not
    // answer.
    private bool? InUse()
    {
        try
        {
            if ((GetSystemService(PowerService) as global::Android.OS.PowerManager)?.IsInteractive is not { } lit) return null;
            return CircleAI.Inference.Managed.Store.IndexingWhen.InUse(lit, lit && KeptLitWhileItCharges());
        }
        catch { return null; }
    }

    // Where Android begins ending other apps' processes for memory, in bytes; null when it will not say.
    private long? LowMemoryLine()
    {
        try
        {
            if (GetSystemService(ActivityService) is not global::Android.App.ActivityManager manager) return null;
            var info = new global::Android.App.ActivityManager.MemoryInfo();
            manager.GetMemoryInfo(info);
            return info.Threshold > 0 ? info.Threshold : null;
        }
        catch { return null; }
    }

    // WHETHER THE PHONE ITSELF IS KEEPING ITS SCREEN ON: set to stay awake while it charges (Developer options' "Stay
    // awake" - one bit a kind of charger, the same bits the battery reports what it is plugged into) and plugged into
    // one of those. On the P30 on 2026-11-13 the setting was 7 - every kind - and the phone was on its cable: its screen
    // had not gone off in days, with nobody near it.
    private bool KeptLitWhileItCharges()
    {
        try
        {
            var stayOn = global::Android.Provider.Settings.Global.GetInt(ContentResolver, global::Android.Provider.Settings.Global.StayOnWhilePluggedIn, 0);
            if (stayOn == 0) return false;
            var battery = RegisterReceiver(null, new global::Android.Content.IntentFilter(global::Android.Content.Intent.ActionBatteryChanged));
            var plugged = battery?.GetIntExtra(global::Android.OS.BatteryManager.ExtraPlugged, 0) ?? 0;
            return CircleAI.Inference.Managed.Store.IndexingWhen.KeptLit(stayOn, plugged);
        }
        catch { return false; }
    }

    // WHETHER THE PHONE IS ON ITS CHARGER: charging, or plugged in and not charging - or null when it does not say. A phone
    // on its cable can stop charging and still be on it: the P30 on 2026-11-15 on its USB cable at 40 C read "USB powered:
    // true" and "status: 4" (not charging), and BatteryManager.IsCharging alone said it was off its charger - where the
    // indexing now builds nothing (IndexingWhen.OffItsCharger). The model fetch reads it the same way (ModelFetchService).
    private bool? Plugged()
    {
        try
        {
            if ((GetSystemService(BatteryService) as global::Android.OS.BatteryManager)?.IsCharging == true) return true;
            var battery = RegisterReceiver(null, new global::Android.Content.IntentFilter(global::Android.Content.Intent.ActionBatteryChanged));
            return battery is null ? null : battery.GetIntExtra(global::Android.OS.BatteryManager.ExtraPlugged, 0) != 0;
        }
        catch { return null; }
    }

    // What kind of device this is: a watch or a TV by its UI mode, a tablet by its smallest width.
    private CircleAI.Core.FormFactor FormFactorHere()
    {
        try
        {
            var mode = (GetSystemService(UiModeService) as global::Android.App.UiModeManager)?.CurrentModeType;
            if (mode == global::Android.Content.Res.UiMode.TypeWatch) return CircleAI.Core.FormFactor.Watch;
            if (mode == global::Android.Content.Res.UiMode.TypeTelevision) return CircleAI.Core.FormFactor.Desktop;
            var smallestDp = Resources?.Configuration?.SmallestScreenWidthDp ?? 0;
            return smallestDp >= 600 ? CircleAI.Core.FormFactor.Tablet : CircleAI.Core.FormFactor.Phone;
        }
        catch
        {
            return CircleAI.Core.FormFactor.Unknown;
        }
    }

    // The battery's charge, 0 to 100, or null when the phone does not say.
    private int? BatteryPercent()
    {
        try
        {
            var battery = GetSystemService(BatteryService) as global::Android.OS.BatteryManager;
            var level = battery?.GetIntProperty((int)global::Android.OS.BatteryProperty.Capacity) ?? int.MinValue;
            return level is >= 0 and <= 100 ? level : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// ONE LOG FOR THE PROCESS (S1): logcat as before, a file in this app's own storage
    /// that outlives logcat's two minutes on the P30, and hooks for the exceptions nothing
    /// caught. Each process writes its own file - two writers on one file would interleave.
    /// A developer can change levels with soak/log-levels.txt ("Engine=Verbose,Voice=Debug"),
    /// read only while the test switches are armed, like every other soak/ switch.
    /// </summary>
    private void InstallLogging(string process)
    {
        CircleAI.Core.Logging.CircleLog.AddSink(new CircleAI.Service.Droid.LogcatSink());
        CircleAI.Core.Logging.CircleLog.AddSink(new CircleAI.Core.Logging.RollingFileSink(
            System.IO.Path.Combine(FilesDir!.AbsolutePath, "logs", $"circleai-{process}.log")));
        CircleAI.Core.Logging.CircleLog.InstallCrashHooks();

        try
        {
            var levels = System.IO.Path.Combine(GetExternalFilesDir(null)!.AbsolutePath, "soak", "log-levels.txt");
            if (System.IO.File.Exists(TestSwitchesArmedFile(this)) && System.IO.File.Exists(levels))
                CircleAI.Core.Logging.CircleLog.Info("Heal",
                    $"log levels from soak/log-levels.txt: {CircleAI.Core.Logging.CircleLog.ApplyLevels(System.IO.File.ReadAllText(levels))} applied");
        }
        catch (Exception ex)
        {
            CircleAI.Core.Logging.CircleLog.Warn("Heal", "soak/log-levels.txt could not be read", ex);
        }
    }

    /// <summary>The questions in soak/quality-typed.txt, one a line; null when there is no such file.</summary>
    private static IReadOnlyList<string>? TypedQuestionsForTest(string soakDir)
    {
        try
        {
            var file = System.IO.Path.Combine(soakDir, "quality-typed.txt");
            if (!System.IO.File.Exists(file)) return null;
            var lines = System.IO.File.ReadAllLines(file).Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            return lines.Count > 0 ? lines : null;
        }
        catch { return null; }
    }

    /// <summary>Asks <paramref name="questions"/> TYPED, up to the typed answer length, and reports what came back.</summary>
    /// <remarks>
    /// A TEST SWITCH (soak/quality-typed.txt, armed only). Every recorded question is asked
    /// spoken, capped at 80 tokens, so nothing had measured how a typed answer runs on - and
    /// greedy decoding, the sampler since 2026-10-20, has no repetition guard. Answered is
    /// all this reports; whether an answer repeats itself is read from what it says.
    /// </remarks>
    private static async Task<CircleAI.Assistant.Quality.QualityReport> AskTypedAsync(
        CircleAI.Assistant.Requests.IAskFront front, IReadOnlyList<string> questions)
    {
        var run = Guid.NewGuid().ToString("N")[..8];
        var items = new List<CircleAI.Assistant.Quality.QualityItem>();
        string? model = null;
        for (var i = 0; i < questions.Count; i++)
        {
            var id = $"typed-{i + 1}";
            var admission = front.Submit(new CircleAI.Assistant.Requests.AskSubmission(
                QualityCaller, $"quality-{run}-{id}", string.Empty, CircleAI.Assistant.Requests.AskLane.Foreground,
                questions[i], questions[i], Spoken: false));
            if (!admission.Accepted || admission.Record is null)
            {
                items.Add(new(id, false, "refused: " + admission.Refusal, string.Empty, null));
                continue;
            }

            var done = await front.WaitAsync(QualityCaller, admission.Record.Id, TimeSpan.FromMinutes(4), CancellationToken.None).ConfigureAwait(false);
            var answered = done?.State == CircleAI.Assistant.Requests.AskState.Succeeded;
            items.Add(new(id, answered, answered ? "answered" : "not answered: " + (done?.State.ToString() ?? "missing"),
                          answered ? done!.Text : done?.Sentence ?? string.Empty, done?.Timing));
            model ??= done?.Timing?.ModelId ?? done?.ModelId;
        }
        return new(items, items.Count(x => x.Passed), items.Count, model);
    }

    /// <summary>The recorded questions a quality run asks, in order, when soak/quality-ids.txt names them; all of them otherwise.</summary>
    /// <remarks>
    /// A TEST SWITCH. "maize,colours,maize" asks maize after maize's own answer and after
    /// another question's, which is how a phone shows whether one turn reaches the next. A
    /// repeat gets its own id ("maize#2") - the queue would otherwise hand back the first
    /// answer to the same request id instead of asking again.
    /// </remarks>
    private static IReadOnlyList<CircleAI.Assistant.Quality.RecordedQuestion>? QuestionsForTest(string soakDir)
    {
        try
        {
            var file = System.IO.Path.Combine(soakDir, "quality-ids.txt");
            if (!System.IO.File.Exists(file)) return null;

            var known = CircleAI.Assistant.Quality.RecordedQuestions.Load().ToDictionary(q => q.Id, StringComparer.Ordinal);
            var seen = new Dictionary<string, int>(StringComparer.Ordinal);
            var picked = new List<CircleAI.Assistant.Quality.RecordedQuestion>();
            foreach (var id in System.IO.File.ReadAllText(file).Split([',', '\n', '\r', ' '], StringSplitOptions.RemoveEmptyEntries))
            {
                if (!known.TryGetValue(id, out var q)) continue;
                var n = seen[id] = seen.GetValueOrDefault(id) + 1;
                picked.Add(n == 1 ? q : q with { Id = $"{id}#{n}" });
            }
            return picked.Count > 0 ? picked : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// Every question - from an app, the wake word or the OS assistant - goes through
    /// one durable queue to a brain supervised in its own process.
    /// </summary>
    private void ComposeRequestPath()
    {
        try
        {
            var circleDir = System.IO.Path.Combine(FilesDir!.AbsolutePath, "CircleAI");
            var stateDir = System.IO.Path.Combine(circleDir, "state");
            System.IO.Directory.CreateDirectory(stateDir);

            var readiness = new CircleAI.Assistant.Lifecycle.ReadinessTracker(
                System.IO.Path.Combine(stateDir, "readiness.json"));
            var connection = new CircleAI.Service.Droid.Inference.WorkerConnection(this);
            var supervisor = new CircleAI.Service.Droid.Inference.InferenceSupervisor(
                this, connection, readiness,
                catalogue: () => CircleAI.Device.CircleNeuronService.Catalogue,
                stateDirectory: stateDir,
                modelStoreDirectory: ModelStore.Path,
                optionsFactory: () => CircleNeuronService.OptionsFactory?.Invoke() ?? new CircleAI.Hosting.AIOptions(),
                announce: (sentence, awaiting) => CircleNeuronLinkService.Decided(sentence, awaiting));
            _supervisor = supervisor;

            // THE FIRST CHOICE WAITS FOR THIS LAUNCH'S CATALOGUE, as the brain host's did:
            // choosing from yesterday's ranks picked the wrong model on 2026-10-16.
            var brain = new CatalogueGatedBrain(supervisor, () => CircleNeuronService.CatalogueReady);

            var store = new CircleAI.Assistant.Requests.SqliteAskStore(System.IO.Path.Combine(circleDir, "asks.db"));

            // THE DEVICE'S ONE MEMORY, read at ask time: it is opened elsewhere in start-up,
            // and a question must find it whichever ran first. The quality run gets a fresh
            // one of its own each time - its "clinic appointment" is a test, not something
            // the person said.
            CircleAI.Memory.IMemoryService? qualityMemory = null;
            CircleAI.Memory.IMemoryService? MemoryFor(string caller) =>
                caller == QualityCaller ? qualityMemory : CircleNeuronLinkService.Memory;
            Func<string?> wakePhrase = () => CircleNeuronService.Listener?.Describe;

            var shortcuts = new List<CircleAI.Assistant.Requests.IAskShortcut>
            {
                new CircleNeuronLinkService.SelfRequests(),
                new CircleAI.Assistant.Requests.RememberShortcut(MemoryFor, wakePhrase),
                new CircleAI.Assistant.Requests.RecallShortcut(MemoryFor, wakePhrase),
            };
            shortcuts.AddRange(CircleAI.Assistant.Requests.AskShortcuts.Standard(wakePhrase));

            var coordinator = new CircleAI.Assistant.Requests.RequestCoordinator(
                store, brain, CircleAI.Assistant.Requests.ServiceLimits.For(CircleAI.Core.DeviceProbe.Snapshot()),
                readiness, conversations: null, shortcuts,
                isFirstParty: key => CircleNeuronLinkService.FirstPartySignatures is { } sigs
                                     && sigs.Any(s => key.EndsWith(":" + s[..Math.Min(16, s.Length)], StringComparison.Ordinal)),
                // LOGCAT AND THE PROCESS'S OWN FILE (2026-12-13): logcat drops the busiest app's lines first, and an ask's
                // outcome went with them. Same "CircleAI.Asks" tag in logcat as before.
                log: CircleAI.Assistant.Requests.RequestCoordinator.LogTo("Asks"),
                // HOW HARD THE BRAIN THINKS, PER QUESTION (S8): quick asks answer at once, hard ones
                // think first within a budget of this phone's measured speed, and what the person
                // cancels or asks again is learned here, in SelfModel, set further down this start.
                effort: new CircleAI.Inference.EffortRouter());
            supervisor.SchedulerIdle = () => coordinator.IsIdle;

            // ── THE DEEP SLOT (":inference2") — THE SECOND CONCURRENT MIND ───────────────
            // A second worker chain beside the floor: its own process, its own supervisor over
            // its own isolated state and readiness, its own ask store, its own coordinator — so
            // the deep brain runs as a second concurrent generator (ConcurrentMinds, gate 1).
            // SlottedAskFront (below) routes background/deliverable work here and the live
            // conversation to the floor; the deep brain binds ":inference2" and loads only when
            // the first such ask arrives, so a phone that never does background work pays nothing.
            // A deep-process OOM leaves the floor standing — that is the recovery story.
            var deepStateDir = System.IO.Path.Combine(circleDir, "state-deep");
            System.IO.Directory.CreateDirectory(deepStateDir);
            var deepReadiness = new CircleAI.Assistant.Lifecycle.ReadinessTracker(
                System.IO.Path.Combine(deepStateDir, "readiness.json"));
            var deepConnection = new CircleAI.Service.Droid.Inference.WorkerConnection(
                this, workerService: typeof(CircleAI.Service.Droid.Inference.DeepInferenceWorkerService));
            var deepSupervisor = new CircleAI.Service.Droid.Inference.InferenceSupervisor(
                this, deepConnection, deepReadiness,
                catalogue: () => CircleAI.Device.CircleNeuronService.Catalogue,
                stateDirectory: deepStateDir,
                modelStoreDirectory: ModelStore.Path,
                optionsFactory: () => CircleNeuronService.OptionsFactory?.Invoke() ?? new CircleAI.Hosting.AIOptions(),
                deepSlot: true);
            _deepSupervisor = deepSupervisor;
            var deepBrain = new CatalogueGatedBrain(deepSupervisor, () => CircleNeuronService.CatalogueReady);
            var deepStore = new CircleAI.Assistant.Requests.SqliteAskStore(System.IO.Path.Combine(circleDir, "asks-deep.db"));
            var deepCoordinator = new CircleAI.Assistant.Requests.RequestCoordinator(
                deepStore, deepBrain, CircleAI.Assistant.Requests.ServiceLimits.For(CircleAI.Core.DeviceProbe.Snapshot()),
                deepReadiness, conversations: null, shortcuts: null, isFirstParty: null,
                log: CircleAI.Assistant.Requests.RequestCoordinator.LogTo("Asks.Deep"),
                effort: new CircleAI.Inference.EffortRouter());
            deepSupervisor.SchedulerIdle = () => deepCoordinator.IsIdle;

            // THE PICTURE A QUESTION IS ABOUT, FOR WHICHEVER QUEUE TAKES IT, AND SET HERE, WHERE BOTH ARE IN HAND. StepFour set it
            // by casting CircleNeuronService.Asks to a RequestCoordinator; since the second slot (2026-12-07) Asks is the door
            // over both queues (SlottedAskFront, below), so the cast found nothing and said nothing: an app's picture was kept
            // on disk and its question went to the brain alone. Asked when the turn is built, once the brain is ready, and
            // StepFour has opened the store by then.
            coordinator.Images = deepCoordinator.Images = ask => CircleNeuronLinkService.Images?.For(ask.CallerKey, ask.ClientRequestId);

            // ONE DOOR over both slots, routed by ConcurrentMinds: the live conversation (Assistant,
            // Foreground) goes to the floor and is answered at once; work nobody is waiting on in the
            // moment (Background - a deliverable, an index prompt, the analyst's aside) goes to the deep
            // brain and runs beside the conversation, never evicted by a live turn. This is the two
            // concurrent minds reaching the queue (gate 1), and the 2B/27B split (gate 2) is now wired: the
            // floor loads the best brain it can keep WHOLE IN RAM, so the live conversation is answered at
            // once (InferenceSupervisor.ChooseAndLoad, the !_deepSlot branch), and the deep slot takes the
            // big flash-streamed brain (BestFit - the 27B on the P30) beside it. What is STILL device-only:
            // there is no big-core split or BrainHold throttle to hold the floor's latency flat while the
            // deep brain runs flat out, and the P30 RAM fit of holding BOTH at once is unmeasured.
            // AND ONLY WHERE THERE IS A SECOND MIND TO TAKE IT (2026-12-12): on a watch that runs one, the deep slot loads
            // nothing, and background work routed there waited on a brain that would never come, told it was "still being
            // set up". There it goes to the floor's background lane, and gives way to anybody who speaks.
            //
            // NOR TO A SECOND MIND THAT WOULD NOT COME UP (2026-12-16; ConcurrentMinds.DeepTakesWorkNow). On the P30 the 27B
            // failed every load, and a draft routed to it came back "ask me again in a moment" for good. The floor writes
            // it, and the big brain gets its next try once the floor is done - never beside it, which is what took the
            // phone's memory, and never sooner than its hold-off allows (the supervisor refuses that itself).
            // NOR TO ONE STILL COMING UP THAT HAS NEVER SERVED HERE (2026-12-17): a letter waited 159 seconds on such a load.
            var deepTrying = 0;
            void TryTheDeepBrainAgain()
            {
                if (Interlocked.Exchange(ref deepTrying, 1) != 0) return;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var giveUp = DateTimeOffset.UtcNow.AddMinutes(30);
                        do { await Task.Delay(TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
                        while (!coordinator.IsIdle && DateTimeOffset.UtcNow < giveUp);
                        if (coordinator.IsIdle) await deepBrain.EnsureReadyAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex) { global::Android.Util.Log.Warn("CircleAI.Asks.Deep", "the deep brain did not come up: " + ex.GetType().Name); }
                    finally { Interlocked.Exchange(ref deepTrying, 0); }
                });
            }
            var slotted = new CircleAI.Assistant.Requests.SlottedAskFront(
                floor: coordinator, deep: deepCoordinator,
                toDeep: s =>
                {
                    if (!CircleAI.Assistant.ConcurrentMinds.RoutesToDeep(s.Lane) || !deepSupervisor.RunsASecondMind()) return false;
                    var deepIs = deepSupervisor.Status.Phase;
                    if (CircleAI.Assistant.ConcurrentMinds.DeepTakesWorkNow(deepIs, deepSupervisor.SecondMindHasServedHere())) return true;
                    global::Android.Util.Log.Info("CircleAI.Asks.Deep", $"the deep brain is not up here ({deepIs}), so the floor takes this background work");
                    TryTheDeepBrainAgain();
                    return false;
                });

            CircleNeuronService.Brain = brain;
            CircleNeuronService.Asks = slotted;

            // "FORGET ME", THE SERVICE'S HALF (the owner, 2026-12-16): every place THIS process keeps something a person said,
            // asked, showed it or played to it. Each looks again after it has deleted, and what is left goes back to the app by
            // name (LinkVerb.Forget). A place added to the service later is added here, or the app tells somebody it is gone
            // when it is not - which is what it did.
            var forgetting = new CircleAI.Assistant.ForgetMe(
            [
                new CircleAI.Assistant.Forgets("what you have told the assistant", ct =>
                    CircleNeuronLinkService.Memory is MemoryService memory ? memory.ForgetEverythingAsync(ct) : Task.FromResult(false)),
                new CircleAI.Assistant.Forgets("the questions you have asked", () => coordinator.ForgetEverything() & deepCoordinator.ForgetEverything()),
                new CircleAI.Assistant.Forgets("the pictures you have asked about", () => CircleNeuronLinkService.Images?.ForgetEverything() != false),
                new CircleAI.Assistant.Forgets("the recordings you have sent", () =>
                {
                    CircleNeuronLinkService.ForgetRecordings();
                    var cache = CircleAI.Assistant.Device.AppPaths.Cache;
                    return CircleAI.Assistant.Erase.Files(System.IO.Path.Combine(cache, "link-recordings"))
                           & CircleAI.Assistant.Erase.Files(System.IO.Path.Combine(cache, "worker-images"))
                           & CircleAI.Assistant.Erase.Files(cache, name => name.StartsWith("say-", StringComparison.Ordinal));
                }),
                new CircleAI.Assistant.Forgets("how you say your words", CircleAI.Assistant.Device.PersonalSpeech.ForgetEverything),

                // AND THE CONVERSATION THE BRAIN IS CARRYING ON. It holds what was said in its own working memory, so a name given
                // a minute ago could still be answered with once everything else had gone. Both brains are let go, and the next
                // question loads one that has heard nothing.
                new CircleAI.Assistant.Forgets("the conversation you were having", async ct =>
                {
                    await supervisor.ReleaseAsync(ct).ConfigureAwait(false);
                    await deepSupervisor.ReleaseAsync(ct).ConfigureAwait(false);
                    return true;
                }),
            ]);
            CircleNeuronLinkService.Forgetting = () => forgetting.EverythingAsync();

            // CAPTURE THE DEEP BRAIN'S FINISHED DELIVERABLES so the floor can fold them into the conversation at a
            // seam (FoldInChannel / ConcurrentMinds.MayFoldInNow). Only a deep (Background) ask meant to be spoken
            // that succeeded is a deliverable; the self-heal analyst's silent asides (Spoken=false) are never read out.
            slotted.Changed += (_, record) => CircleAI.Assistant.FoldInChannel.Offer(record);
            CircleNeuronService.Readiness = readiness;
            CircleNeuronLinkService.VersionCode = VersionCodeOf(this);
            CircleNeuronLinkService.HealthFacts = () => Health(coordinator, supervisor, readiness);
            CircleAI.Service.Droid.Assistant.CircleAssistSession.RunSpokenTurn = phrase => WakeTurn.RunAsync(phrase);
            CircleAI.Service.Droid.Assistant.CircleRecognitionService.Speech = () => CircleNeuronLinkService.Speech;
            CircleAI.Service.Droid.Assistant.AssistantRole.Report(readiness, this);

            readiness.Setting(CircleAI.Assistant.Lifecycle.ReadinessSettings.LinkDescriptor, LinkIpc.Descriptor);
            readiness.Setting(CircleAI.Assistant.Lifecycle.ReadinessSettings.LinkProtocol, LinkIpc.Protocol.ToString(System.Globalization.CultureInfo.InvariantCulture));
            readiness.Setting(CircleAI.Assistant.Lifecycle.ReadinessSettings.AudioMaxBytes, LinkAudio.MaxAudioBytes.ToString(System.Globalization.CultureInfo.InvariantCulture));
            readiness.Setting(CircleAI.Assistant.Lifecycle.ReadinessSettings.AudioFormat, "pcm16le-16000-mono");
            readiness.Setting(CircleAI.Assistant.Lifecycle.ReadinessSettings.TurnImages, "0");
            readiness.Setting(CircleAI.Assistant.Lifecycle.ReadinessSettings.TurnAgentic, "1");   // tools carried to the inference process (A16)

            coordinator.Start();
            deepCoordinator.Start();

            // WAKE THE DEEP SLOT so it indexes proactively (the owner, 2026-12-05: "build concurrently"). Without this
            // it stays dormant until a Background ask reaches it - and only the self-heal analyst sends one, rarely - so
            // its ChooseAndLoad would never run, it would never learn which brain answers through its index, and the
            // idle/index clock (the deep _sitting timer, below) would have nothing to build. This one load (once the
            // catalogue is ready) discovers that target and loads the stand-in; the concurrent clock then swaps to the
            // index model and builds beside the floor. Whether holding ":inference2" from boot fits the P30's RAM - and
            // whether it is too eager there, wanting a charge/idle gate - is gate 2, measured on the device.
            _ = System.Threading.Tasks.Task.Run(async () =>
            {
                try { await deepBrain.EnsureReadyAsync(CancellationToken.None).ConfigureAwait(false); }
                catch (Exception ex) { global::Android.Util.Log.Warn("CircleAI.Asks.Deep", "the deep slot did not wake: " + ex.GetType().Name); }
            });

            // THE SOAK RUNS IN HERE, so it needs nothing from the phone but the service
            // staying alive - and a restart in the middle of it is recorded, not fatal.
            var soakDir = System.IO.Path.Combine(GetExternalFilesDir(null)?.AbsolutePath ?? stateDir, "soak");
            var soak = new CircleAI.Assistant.Quality.SoakRunner(
                coordinator, () => Health(coordinator, supervisor, readiness), soakDir,
                log: line => global::Android.Util.Log.Info("CircleAI.Soak", line),
                fault: supervisor.KillForTest);
            CircleAI.Service.Droid.SoakReceiver.Runner = soak;
            CircleAI.Service.Droid.SoakReceiver.BootId = readiness.BootId;
            CircleAI.Service.Droid.SoakReceiver.ConverseWhileDrafting = () => _ = Task.Run(RunConverseWhileDraftingAsync);
            CircleAI.Service.Droid.SoakReceiver.Quality = () => _ = Task.Run(async () =>
            {
                // A FRESH MEMORY PER RUN, so "When is my clinic appointment?" is answered
                // from this run's "Remember that...", never a pile of earlier ones.
                var qualityDir = System.IO.Path.Combine(circleDir, "memory-quality");
                (qualityMemory as IDisposable)?.Dispose();
                qualityMemory = null;
                try { if (System.IO.Directory.Exists(qualityDir)) System.IO.Directory.Delete(qualityDir, recursive: true); }
                catch { /* a leftover only adds old answers to a test memory */ }
                qualityMemory = new CircleAI.Memory.MemoryService(qualityDir);

                var armed = System.IO.File.Exists(TestSwitchesArmedFile(this));
                var typed = armed ? TypedQuestionsForTest(soakDir) : null;
                var report = typed is { Count: > 0 }
                    ? await AskTypedAsync(coordinator, typed).ConfigureAwait(false)
                    : await new CircleAI.Assistant.Quality.QualityRunner(coordinator, QualityCaller)
                        .RunAsync(armed ? QuestionsForTest(soakDir) : null, TimeSpan.FromMinutes(3), CancellationToken.None).ConfigureAwait(false);
                foreach (var item in report.Items)
                    global::Android.Util.Log.Info("CircleAI.Quality",
                        $"QUALITY {item.Id} {(item.Passed ? "PASS" : "FAIL")} {item.Reason} "
                        + (item.Timing is { } t ? t.ToLogLine(item.Id) : string.Empty));
                global::Android.Util.Log.Info("CircleAI.Quality", $"QUALITY summary {report.Passed}/{report.Total} model={report.ModelId}");
                try
                {
                    System.IO.Directory.CreateDirectory(soakDir);
                    System.IO.File.WriteAllText(System.IO.Path.Combine(soakDir, "quality.json"),
                        System.Text.Json.JsonSerializer.Serialize(report, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
                }
                catch { /* the log has it */ }
            });
            if (soak.Running) soak.Start(null, readiness.BootId, resume: true);
            CircleAI.Service.Droid.SoakReceiver.KillWorker = supervisor.KillForTest;
            CircleAI.Service.Droid.SoakReceiver.AskOnce = (model, dir, engine, question, max, image, drafts, seed) =>
                supervisor.AskOnceForTestAsync(model, dir, engine, question, max, CancellationToken.None, image, drafts, seed);
            CircleAI.Service.Droid.SoakReceiver.Release = () => _ = Task.Run(async () =>
            {
                // THE REAL RELEASE PATH, the one OnTrimMemory drives: supervisor.ReleaseAsync ->
                // WorkerConnection.ReleaseAsync (off the worker's binder thread, polled to done).
                var since = DateTimeOffset.UtcNow;
                global::Android.Util.Log.Info("CircleAI.Soak", "release check: letting the resident brain go, as memory pressure would");
                try
                {
                    await supervisor.ReleaseAsync(CancellationToken.None).ConfigureAwait(false);
                    global::Android.Util.Log.Info("CircleAI.Soak",
                        $"release check: the brain was let go in {(DateTimeOffset.UtcNow - since).TotalMilliseconds:0} ms");
                }
                catch (Exception ex) { global::Android.Util.Log.Warn("CircleAI.Soak", "release check failed: " + ex.GetType().Name); }
            });

            // THE REST OF S9'S CHECKS, FROM ADB (SoakReceiver): a picture the way the link sends one,
            // the log files read back, a brain pinned to be stepped down from, a model fetched as
            // setup fetches it. Each reaches only this app, behind the DUMP permission.
            CircleAI.Service.Droid.SoakReceiver.See = (file, question) => _ = Task.Run(() => SeeForTestAsync(coordinator, file, question));
            CircleAI.Service.Droid.SoakReceiver.LogTail = (lines, grep) => _ = Task.Run(() => LogFilesForTest(lines, grep));
            CircleAI.Service.Droid.SoakReceiver.Pin = (model, span) => _ = Task.Run(() => supervisor.PinForTestAsync(model, span, CancellationToken.None));
            CircleAI.Service.Droid.SoakReceiver.Fetch = model => _ = Task.Run(() => FetchForTestAsync(model));
            CircleAI.Service.Droid.SoakReceiver.ArmTestSwitches = on =>
            {
                var flag = TestSwitchesArmedFile(this);
                try
                {
                    if (on)
                    {
                        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(flag)!);
                        System.IO.File.WriteAllText(flag, DateTimeOffset.UtcNow.ToString("O"));
                    }
                    else if (System.IO.File.Exists(flag)) System.IO.File.Delete(flag);
                    global::Android.Util.Log.Info("CircleAI.Soak", on ? "test switches armed" : "test switches disarmed");
                }
                catch (Exception ex) { global::Android.Util.Log.Warn("CircleAI.Soak", "test switches: " + ex.GetType().Name); }
            };
            CircleAI.Service.Droid.SoakReceiver.Ask = (text, tools, spoken) =>
            {
                var admission = coordinator.Submit(new CircleAI.Assistant.Requests.AskSubmission(
                    "internal:adb", Guid.NewGuid().ToString("N"), "adb", CircleAI.Assistant.Requests.AskLane.Foreground, text, text,
                    Agentic: tools, Spoken: spoken));
                global::Android.Util.Log.Info("CircleAI.Soak", admission.Accepted
                    ? "ask " + admission.Record!.Id + " accepted" + (tools ? " (tools allowed)" : string.Empty) : "ask refused");
                if (admission.Accepted)
                    _ = Task.Run(() => AnsweredForTestAsync(coordinator, "internal:adb", admission.Record!.Id, "ask"));
            };

            // A BETTER MODEL IS TRIED ONLY WHEN NOBODY IS WAITING AND THE PHONE IS ON
            // CHARGE - and the working one keeps answering until the new one has passed.
            _validation = new System.Threading.Timer(_ =>
                _ = supervisor.ValidateCandidateIfDueAsync(CancellationToken.None)
                              .ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted),
                null, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(15));

            // THE INDEX IS BUILT ON THE DEEP SLOT (":inference2"), beside the floor - WHILE the person converses, not
            // only when the phone is idle (the owner, 2026-12-05, "build concurrently too"; deepSlot: true makes
            // BrainInWaiting.Sitting concurrent). The floor (RAM-fit, needs no index) builds none and just answers; the
            // deep learns its index target the first time background work reaches it, then builds whenever it is not
            // itself answering. Keeping the floor responsive while the deep runs flat out (the big-core split, the
            // BrainHold throttle) and the P30 RAM fit are gate 2, measured on the device.
            _sitting = new System.Threading.Timer(_ =>
                _ = deepSupervisor.SitWithTheBrainInWaitingAsync(CancellationToken.None)
                              .ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted),
                null, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(1));

            // THE DEEP BRAIN'S FINISHED DELIVERABLES FOLD INTO AN IDLE GAP, no new turn needed (FoldInSpeaker /
            // WakeTurn.FoldInPendingAsync): while a conversation is active and the floor is silent, a document the
            // deep brain drafted while we talked is read into the gap rather than waiting as a turn. Cheap when
            // nothing waits; the device judges its timing, audio focus and barge-in (the owner's "it folds into
            // the conversation"). The turn-seam fold-in (WakeTurn/DeviceConversation) still catches the next turn.
            _foldIn = new System.Threading.Timer(_ =>
                _ = CircleAI.Assistant.Device.WakeTurn.FoldInPendingAsync(CancellationToken.None)
                              .ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted),
                null, TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(8));

            global::Android.Util.Log.Info("CircleAI.Asks", "request path ready: queue, readiness, supervised brain");
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Error("CircleAI.Asks", "request path not composed: " + ex);
        }
    }

    private System.Threading.Timer? _validation;
    private System.Threading.Timer? _sitting;
    private System.Threading.Timer? _foldIn;

    private static long VersionCodeOf(global::Android.Content.Context context)
    {
        try
        {
            var info = context.PackageManager?.GetPackageInfo(context.PackageName!, 0);
            return info is null ? 0 : OperatingSystem.IsAndroidVersionAtLeast(28) ? info.LongVersionCode : info.VersionCode;
        }
        catch { return 0; }
    }

    // WHAT THE SERVICE KNOWS ABOUT ITS OWN HEALTH - text-free, for the Health verb and
    // the soak run.
    private static IReadOnlyList<KeyValuePair<string, string>> Health(
        CircleAI.Assistant.Requests.RequestCoordinator coordinator,
        CircleAI.Service.Droid.Inference.InferenceSupervisor supervisor,
        CircleAI.Assistant.Lifecycle.IReadinessTracker readiness)
    {
        string N(long v) => v.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var status = supervisor.Status;
        var uptimeMs = global::Android.OS.SystemClock.ElapsedRealtime() - global::Android.OS.Process.StartElapsedRealtime;
        return new List<KeyValuePair<string, string>>
        {
            new("pid", N(global::Android.OS.Process.MyPid())),
            new("uptimeSec", N(uptimeMs / 1000)),
            new("rssKb", N(CircleAI.Service.Droid.Inference.InferenceWorkerService.ProcKb("/proc/self/status", "VmRSS:"))),
            new("threads", N(CircleAI.Service.Droid.Inference.InferenceWorkerService.ProcKb("/proc/self/status", "Threads:"))),
            new("gcHeapBytes", N(GC.GetTotalMemory(false))),
            new("memAvailableKb", N(CircleAI.Service.Droid.Inference.InferenceWorkerService.ProcKb("/proc/meminfo", "MemAvailable:"))),
            new("queueDepth", N(coordinator.QueueDepth)),
            new("currentAsk", coordinator.CurrentAskId ?? string.Empty),
            new("brainPhase", status.Phase.ToString()),
            new("brainModel", status.ModelId ?? string.Empty),
            new("workerPid", status.ProcessId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty),
            new("pendingCandidate", supervisor.PendingCandidate ?? string.Empty),
            new("readinessSeq", N(readiness.Seq)),
            new("bootId", readiness.BootId),
            new("heard", N(CircleNeuronLinkService.Heard)),
            // WHAT HEALING SEES: the switches SelfHeal has tripped, and the newest failure.
            new("heal", CircleAI.SelfKnowledge.SelfHeal.Status().OneLine),
            new("lastFault", CircleAI.Core.Logging.HealthEvents.Recent.FirstOrDefault()?.Fingerprint ?? string.Empty),
        };
    }

    /// <summary>
    /// The supervised brain, holding its first choice until this launch's catalogue is ready.
    /// </summary>
    private sealed class CatalogueGatedBrain(
        CircleAI.Service.Droid.Inference.InferenceSupervisor inner, Func<Task?> catalogueReady)
        : CircleAI.Assistant.Requests.IBrainWorker
    {
        private int _waited;

        public CircleAI.Assistant.Requests.BrainWorkerStatus Status => inner.Status;

        public event EventHandler<CircleAI.Assistant.Requests.BrainWorkerStatus>? StatusChanged
        {
            add => inner.StatusChanged += value;
            remove => inner.StatusChanged -= value;
        }

        // AND WHICH BRAIN ANSWERS, as the supervisor hears it from the worker (OPEN-GAPS E33): the queue
        // listens here, so a gate that kept it would leave every ask naming the main brain.
        public event EventHandler<CircleAI.Assistant.Requests.AnsweringBrain>? AnsweringChanged
        {
            add => inner.AnsweringChanged += value;
            remove => inner.AnsweringChanged -= value;
        }

        public async Task EnsureReadyAsync(CancellationToken ct)
        {
            if (Interlocked.Exchange(ref _waited, 1) == 0 && catalogueReady() is { } ready)
            {
                try { await ready.WaitAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false); }
                catch (TimeoutException) { /* select from what the catalogue holds */ }
                catch (OperationCanceledException) { throw; }
                catch { /* a broken bootstrap costs the freshest ranks, never the brain */ }
            }
            await inner.EnsureReadyAsync(ct).ConfigureAwait(false);
        }

        public IAsyncEnumerable<CircleAI.Assistant.Requests.BrainChunk> GenerateAsync(
            CircleAI.Assistant.Requests.BrainJob job, CancellationToken ct) => inner.GenerateAsync(job, ct);

        public Task ReleaseAsync(CancellationToken ct) => inner.ReleaseAsync(ct);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    public override void OnCreate()
    {
        if (CircleAI.Service.Droid.ProcessRole.IsInferenceProcess())
        {
            OnCreateInferenceProcess();
            return;
        }

        // MEASURE THE DEVICE BEFORE ANYTHING ASKS WHAT FITS. DeviceProbe reads the
        // GC heap limit on Android — about 100 MB inside the sandbox — unless a head
        // installs the real hook, so every model-fit decision would be made against a
        // fiction. It has to run before base.OnCreate, because base can start
        // components that probe.
        AndroidDeviceMemory.Install(this);
        AndroidConnectivity.Install(this);

        base.OnCreate();
        InstallLogging("service");
        InstallBalance();
        InstallWolverineFiles(inferenceProcess: false);

        // WHERE STANDING GRANTS LIVE. A killed service process must not forget who
        // the person already approved: an in-memory store is safe but asks again on
        // every restart, which trains people to tap through consent without reading.
        var grants = System.IO.Path.Combine(FilesDir!.AbsolutePath, "link-grants.json");
        CircleNeuronLinkService.Grants = new FileLinkGrantStore(grants);

        // OUR OWN APPS ARE FIRST PARTY, AND THE SET USED TO BE EMPTY.
        //
        // What was here said "NOBODY IS TRUSTED BY DEFAULT ... populating this is a
        // deliberate decision about which packages ship as 'ours', not a
        // convenience" - and then populated nothing. LinkGate's doc is explicit
        // about what that means: "Empty means every caller is treated as
        // third-party." So AutoApprove, the whole reason the gate has four outcomes
        // instead of three, could never fire.
        //
        // WHAT IT COST, on the P30 on 2026-10-09 after a pm clear:
        //
        //     CircleAI is not ready
        //     not linked for Chat - approve in Circle AI first
        //
        // The person's own assistant, on their own phone, asking them to authorise
        // it to talk to itself - with a biometric sheet. That is the same defect as
        // the "Turn it on" button: a default that is off, and the work handed back.
        //
        // FIRST PARTY MEANS SAME SIGNING KEY, which is the boundary Android itself
        // uses for signature-level permissions. An app signed with this key is one
        // we shipped; anybody who holds the key can already publish updates to these
        // packages, so trusting it grants nothing that was being withheld.
        //
        // STATED PLAINLY, BECAUSE IT IS A REAL WIDENING: every app signed with this
        // key now reaches the brain AND the person's memory with no prompt. Third
        // parties are unaffected - they still get NeedAuth and a device-auth sheet.
        //
        // Read from the OS, never pasted in: a hard-coded digest is wrong the day
        // the key rotates, and the failure is a person being asked to approve their
        // own assistant. If it cannot be read the set stays empty and everything
        // prompts, which is the old behaviour and the safe way to fail.
        var ownSignature = CircleNeuronLinkService.OwnSignatureDigest(this);
        CircleNeuronLinkService.FirstPartySignatures = ownSignature is null
            ? new HashSet<string>(StringComparer.Ordinal)
            : new HashSet<string>([ownSignature], StringComparer.Ordinal);

        global::Android.Util.Log.Info("CircleAI.Setup", ownSignature is null
            ? "link: could not read our own signing key; every caller will be prompted"
            : "link: our own signing key is trusted; apps we signed need no approval");

        // THE PERSON'S MEMORY, AND THE RECALL / REMEMBER VERBS WERE DEAD WITHOUT IT.
        // CircleNeuronLinkService.Memory defaults to null, and null is answered with
        // "memory not available" - so the two verbs that have been on the wire the
        // whole time returned a failure on every call, and the only reason nobody saw
        // it is that the one client kept its own store and never asked.
        //
        // ONE STORE FOR THE DEVICE, which is the whole point of putting it here: the
        // service's folder, every linked app reading and writing the same atoms, and
        // uninstalling a client does not take somebody's name with it.
        //
        // Built eagerly at process start rather than on first bind: a bind can arrive
        // from another app before anything in this one has run, and opening SQLite
        // inside a transaction the caller is blocked on is the wrong place for it.
        CircleNeuronLinkService.Memory = new MemoryService(
            System.IO.Path.Combine(FilesDir!.AbsolutePath, "CircleAI", "memory"));

        // THE PERSON-AT-THE-DEVICE-LOCK GATE. The brain's answers do not leave the phone
        // until the person has proved it is them at the lock — and not at all on a phone
        // with no lock. KeyguardManager.isDeviceSecure is read live, so taking the lock
        // off closes the gate again rather than leaving a stale "yes". A background
        // service cannot raise the sheet: the app head (or an app-link approval) raises it
        // and sends LinkVerb.Unlock. Setup, the index build and every status poll are not
        // egress and run regardless — the engine keeps improving itself on the charger
        // with nobody there to authenticate.
        var keyguard = GetSystemService(KeyguardService) as global::Android.App.KeyguardManager;
        CircleNeuronLinkService.Gate = new CircleAI.Linking.PersonGate(() => keyguard?.IsDeviceSecure == true);
        global::Android.Util.Log.Info("CircleAI.Setup", keyguard is null
            ? "lock gate: no KeyguardManager on this device; the brain is left ungated"
            : "lock gate: the brain's answers wait for the person at the device lock");

        // THE PHONEMISER, OR THIS PROCESS CAN HEAR AND THINK BUT NEVER SPEAK. Every
        // voice trained on espeak IPA needs it - which is every language here except
        // Japanese - and without this call CircleAISpeaker.MobilePhonemizerFactory
        // stays null and synthesis refuses with "on-device phonemizer not wired".
        //
        // The client used to make this call and no longer can: it ships neither the
        // library nor the 11.9 MB of data. Both moved here with the synthesis, and
        // espeak-ng stays OUT OF PROCESS - it is GPL-3.0, and invoking it rather
        // than linking it is what keeps it off this app's licence.
        // global:: ON EVERY Android.* CALL IN THIS FILE, AND IT IS NOT DECORATION.
        // This assembly's namespace is CircleAI.Service.Android, which SHADOWS the
        // platform's own Android namespace from inside its own files: a bare
        // Android.Util.Log resolves to CircleAI.Service.Android.Util.Log, which does
        // not exist, and the compiler reports it as "the type or namespace name
        // 'Util' does not exist" - which reads as a missing assembly reference and is
        // nothing of the sort. CircleAI.Assistant.Device is named .Device rather than
        // .Android for exactly this reason; this app cannot be, so it pays with the
        // qualifier.
        try
        {
            VoiceWiring.Install(this);
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("CircleAI.Voice", "phonemiser not wired: " + ex.Message);
        }

        // SAY WHICH ENGINES ACTUALLY LOADED, BECAUSE SILENCE READ AS SUCCESS.
        // LlamaGenerator.NativeVersion documents itself as "a fact to report, not a
        // crash" and nothing reported it. It mattered on 2026-10-09: libllamabridge
        // .so had been built on 28 September, left in a gitignored directory, and
        // never staged into runtimes/ - so the GGUF engine was absent from every
        // APK and the only trace was an Android runtime warning that a p/invoke
        // "may fail". Once TryGetVersion was changed to ask NativeLibrary.TryLoad
        // instead of throwing, even that warning stopped, and the absence of a
        // complaint became indistinguishable from a working engine. A 46 MB native
        // library is either doing something or it is dead weight, and the build
        // cannot tell you which.
        //
        // OFF THE MAIN THREAD, for the same reason the voice wiring is: this is the
        // first dlopen of libllama.so and its three ggml dependencies.
        _ = System.Threading.Tasks.Task.Factory.StartNew(() =>
        {
            try
            {
                var gguf = CircleAI.Inference.LlamaGenerator.NativeVersion;
                global::Android.Util.Log.Info("CircleAI.Engines", gguf is null
                    ? "gguf: NO BACKEND - libllamabridge.so did not load. A .gguf model cannot be opened on this device."
                    : $"gguf: {gguf}");
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Warn("CircleAI.Engines", $"gguf: probe failed - {ex.GetType().Name}: {ex.Message}");
            }
        },
        System.Threading.CancellationToken.None,
        System.Threading.Tasks.TaskCreationOptions.LongRunning,
        System.Threading.Tasks.TaskScheduler.Default);

        // WHERE A SIDELOADED VOICE AND THE JAPANESE DICTIONARY ARE FOUND. Three
        // statics that the client used to set against ITS external files directory,
        // which was the wrong process: the code that reads them is here. The
        // external directory, because that is where adb or a file manager can put
        // something without root - and the importer still checks every byte against
        // the catalogue's hash, so this is a delivery route and not a trust hole.
        var sideload = GetExternalFilesDir(null)?.AbsolutePath;
        CircleAI.Assistant.Voice.CircleAISpeaker.SideloadFolder = sideload;
        CircleAI.Voice.OpenJTalkPhonemizer.DictionaryFolder = sideload;
        CircleAI.Voice.OpenJTalkPhonemizer.ModelStoreFolder = ModelStore.Path;

        // Managed voice logging goes through CircleLog: logcat under CircleAI.Voice as
        // before, and the process's log file as well.
        CircleAI.Voice.VoiceTrace.Sink = line => CircleAI.Core.Logging.CircleLog.Info("Voice", line);
        CircleAI.Assistant.VoiceTurnRouter.Trace = line => CircleAI.Core.Logging.CircleLog.Debug("Voice", line);

        // AND WHETHER A TRACE LINE MAY CARRY WHAT WAS SAID. Off unless the marker file
        // is there - the same deliberate act that turns the audio dump on, asked once
        // here rather than per frame. Without it the keyword spotter's stall trace put
        // fragments of ambient speech into logcat on every frame it waited on, and the
        // transcribing loop put whole utterances there, on a feature whose own card
        // promises the listening is not kept.
        CircleAI.Voice.VoiceTrace.KeepsSpeech = CircleAI.Voice.CaptureDump.Asked(
            GetExternalFilesDir(null)?.AbsolutePath);
        if (CircleAI.Voice.VoiceTrace.KeepsSpeech)
            global::Android.Util.Log.Warn("CircleAI.Voice",
                "speech diagnostics are ON (the capture-dump marker is present): what is said near "
                + "this phone will appear in logcat and in heard.txt. Delete the marker to stop it.");

        // SPEECH FOR THE LINK, which has been refused on every call until now.
        // CircleNeuronLinkService.Speech defaults to null and null answers "speech
        // not available", so the audio transaction - the codec, the 800 KB budget,
        // the client end - was complete and dead. This is the recogniser and the
        // voice it needed.
        CircleNeuronLinkService.Speech = new ServiceSpeech();

        // SETTING THIS APP UP, FROM AN APP THAT HAS A SCREEN. CircleNeuronLinkService
        // .Setup defaults to null and null answers "setup not available", so the five
        // setup verbs were refused - which left the models unreachable by anybody:
        // this app cannot ask for them (no UI) and the client could not either.
        // DeviceSetup is the real thing; it plans, fetches and reports.
        // The microphone state is read from the platform (this app cannot prompt for
        // it - no screens), and the footprint gate is the same MemoryManager the
        // storage census uses, so "can I fetch this" is answered against the real disk.
        CircleNeuronLinkService.Setup = new DeviceSetup(
            new DeviceMicrophoneAccess(this),
            new MemoryManager(new DeviceResourcesReader()),
            // A LAMBDA, BECAUSE THE CATALOGUE IS BUILT FURTHER DOWN THIS METHOD.
            // Reading it here would capture null forever and make the setup plan
            // offer models this phone cannot run - which is the whole thing being
            // fixed. Same shape as the LiveSkillStore accessor above.
            catalogue: () => CircleAI.Device.CircleNeuronService.Catalogue);

        // SEARCH BY MEANING (OPEN-GAPS A7). The embedding model is opened where the models are,
        // and only once setup has put it there; until then an app asking for a vector hears
        // "no embedding model on this phone" and searches by words. Nothing downloads here.
        CircleNeuronLinkService.Embedder = () =>
            CircleAI.Embeddings.MeaningModel.Installed(ModelStore.Path);

        // THE BRAIN ITSELF, AND NOTHING HAS EVER ASKED FOR ONE. CircleNeuronService
        // hosts a NeuronNode only when a host sets OptionsFactory; left null it runs,
        // holds the microphone, and reports "listening only — no brain was asked for".
        // That property had ZERO setters in the repo, and its own comment explains why
        // it was reasonable: the hybrid app used to host its brain in its OWN process
        // and wanted this service purely to keep the mic open with the screen off.
        //
        // That world is gone. The app holds no model now, so if this app does not ask
        // for a brain, nothing on the device has one - which is exactly what happened:
        // every question came back "brain warming up, try again shortly" for ever,
        // because Node was null and always would be.
        //
        // WarmOnStart pays the cold start once, up front, rather than on the first
        // question somebody asks. On a P30 that is thirteen to twenty-three seconds,
        // and it is far better spent while the notification says "loading" than while
        // a person waits on a blank bubble.
        // THE GPU IS 22x SLOWER ON THIS PHONE AND THE EXPERIMENT IS OVER.
        //
        // libMNN_CL.so and libMNN_Vulkan.so ship in this APK and nothing had ever
        // asked for them, so it looked like free speed waiting to be claimed:
        // prefill is one large compute-bound matrix multiply, which is what a GPU is
        // for. Measured on the P30, same 193-token warm-up both times:
        //
        //   cpu      prefill   5 559 ms      28.8 ms/token
        //   opencl   prefill 124 349 ms     644.3 ms/token
        //
        // MNN accepted it and the Mali driver loaded - this is not a failure to
        // engage, it is the GPU genuinely being that much worse. A Kirin 710 reports
        // i8sdot:0, fp16:0, i8mm:0, so there is no hardware help on either side, and
        // whatever MNN's OpenCL path does with quantised weights costs far more than
        // it saves. The kernel cache cannot help either: it has no writer at all, so
        // the kernels are rebuilt on every load - see mnn-opencl-cache-has-no-writer.
        //
        // QwenTextGenerator.Backend stays null, which is the model's own choice. The
        // switch is kept because the answer is per-device and a phone with real GPU
        // compute may well go the other way; this one does not.

        // AND kvcache_mmap STAYS OFF. Tested 2026-10-03 now that the working
        // directory is writable, and it still SIGSEGVs - twice in ninety seconds,
        // pid 7198 then 7304, both "prcp FGS", fault addr 0x0 in MNN::ThreadPool
        // ::enqueue on a .NET TP Worker. The identical signature as September.
        //
        // WHY THE DIRECTORY DID NOT SAVE IT. MNN prepends a relative "prefixcache/"
        // to the ABSOLUTE session path, so what it tries to create is
        //
        //   prefixcache//data/user/0/com.bhengubv.circleai.service/files/...session_0.k
        //
        // - the whole absolute tree recreated underneath a relative folder. A
        // writable working directory lets it make "prefixcache" and nothing below.
        // AND kvcache_mmap GOES BACK OFF, because it buys nothing.
        //
        // The path fix works: PathFor now returns a bare filename, MNN builds
        // "prefixcache/<key>.session", and the SIGSEGV that has haunted this since
        // September is gone. The cache fills - 96 files, 25 MB, right key, right
        // directory. And it does not make anything faster:
        //
        //   cold, no cache at all        prefill 5 559 ms
        //   warm, 96 files on disk       prefill 4 951 ms
        //   warm again, same files       prefill 5 014 ms
        //
        // Three loads of the same 193-token prompt. The two warm ones are within
        // 1.3% of each other and the gap to cold is thermal noise. MNN is writing
        // the KV and not reusing it - the attention implementation that logs here is
        // CPULinearAttention, whose KV is not the shape a prefix cache replays, and
        // our own prefix-hit/miss line cannot tell us either: it reads
        // setPrefixCacheFile's return value, and the run that wrote all 25 MB logged
        // "cache=on", which in our code means "not writing".
        //
        // So: 25 MB of disk and a code path that SIGSEGV'd twice, for no measured
        // gain. Off. The path fix stays - it is correct, it is tested, and it is
        // what makes this worth trying again on a model whose attention can use it.
        // AllowKvCacheMmap is the one line that turns it back on.


        CircleNeuronService.OptionsFactory = () => new CircleAI.Hosting.AIOptions
        {
            NativeLibDir          = ApplicationInfo?.NativeLibraryDir,
            ModelStorageDirectory = ModelStore.Path,
            WarmOnStart           = true,

            // WHO IT IS, WHICH THIS PATH HAD NEVER BEEN TOLD. AIOptions.SystemPrompt
            // was left at the SDK default here - "You are B!, a helpful on-device
            // assistant" - because the persona was a private constant inside the app's
            // own CircleAISession, and the app stopped holding a model. Every question
            // arrives through the link and is answered HERE, so the tuned text was
            // being written for a path nothing reaches.
            //
            // On a P30 on 2026-10-02 that cost the product its own name: asked what it
            // could do, it replied "I'm Qwen3.5, the latest version of Alibaba's
            // multimodal large language model" and listed Qwen's abilities, part of it
            // in Chinese. It is not that the model was wrong about itself; nobody had
            // told it otherwise.
            SystemPrompt          = AssistantPersona.Prompt,

            // AND IT SAYS IT, rather than being told it and hoping. With the sentence
            // in the prompt alone, a P30 answered "What can you do?" with "I am here
            // to help you! What can I do for you today?" - right identity, no false
            // claims, and not one of the things it can actually do. The same persona
            // asks for one or two short sentences, so it gave a short one.
            //
            // What this phone can do is a fact THIS app owns. The model was guessing
            // at it, and the precedent for taking a known answer off the dice is
            // arithmetic, which the core already answers itself.
            OverviewAnswer        = AssistantPersona.CanDoSpoken,

            // AND WHAT IT CAN ACTUALLY DO, WHICH THE BRAIN IN THIS PROCESS HAD NEVER
            // BEEN TOLD. AIOptions.SkillStore is what SkillContextBuilder reads to put
            // the assistant's own capabilities in front of it, and this app never set
            // it. The library WAS opened and handed to CircleNeuronLinkService.Skills,
            // so a linked app could search it, and to CircleAISession.Library, which is
            // the app's session path. The model that actually answers got neither, and
            // had been introducing itself from one line of persona.
            //
            // MANIFEST FIRST, and that order is the care point: it is not a set of
            // skills, it is the assistant's honesty about itself, every entry carrying
            // a [status]. A community skill called "voice" must never become what the
            // phone says about its own voice support.
            SkillStore = ServiceSkills(),
        };

        // WHAT THE PHONE ANSWERS TO. DeviceWakePhrases keeps the chosen phrase in this
        // app's own store and judges a new one against the KWS bundle's tokeniser -
        // both of which are here, which is exactly why a client could only ever be
        // told to go elsewhere. Wired, it can be set from any approved app.
        CircleNeuronLinkService.WakePhrases = new DeviceWakePhrases(
            new SqliteAppStore(System.IO.Path.Combine(FilesDir!.AbsolutePath, "CircleAI", "app.db")));

        // LISTENING, AND WHAT THIS DEVICE HOLDS. The last two rows in the client's
        // settings that could only report: "Answer to its name" pointed at an app with
        // no launcher icon, and the abilities read "Nothing for this yet" because the
        // client has no models to count. Both facts are here, so both are served here.
        var footprint = new MemoryManager(new DeviceResourcesReader());

        // AND WHAT HAPPENS WHEN IT HEARS ITS NAME, WHICH WAS NOTHING AT ALL.
        //
        // The detector fired, CircleNeuronLinkService.OnWoke incremented an integer,
        // and that was the entire consequence: no tone, no microphone, no question,
        // no answer. Every part existed and no line joined them - the repo's named
        // first defect, sitting on the headline feature. A person said "Hey B" on a
        // P30 on 2026-10-01, the log read HEARD "HEY B" p=0.3029, and the phone did
        // not react.
        //
        // WIRED HERE because this is the process that has all four pieces: the
        // microphone, the recogniser, the brain and the voice. The turn itself is
        // WakeTurn, in the product.
        WakeTurn.Speech = CircleNeuronLinkService.Speech;
        WakeTurn.HoldCores = () => CircleAI.Service.Droid.Assistant.TurnHold.Begin(this);

        // AND WARM IT AT START-UP, NOT AT THE FIRST WAKE - once housekeeping is done,
        // further down, because warming a voice that is not on the phone yet pulls
        // it. Measured on the one wake that fired in four days on the P30: seven
        // seconds between the owner saying the name and hearing "Hi.", four of them
        // the voice model opening for the first time.

        var resident = new ResidentListeningControl(this);
        resident.Woke += (_, phrase) =>
        {
            // NOT AWAITED, AND IT MUST NOT BE. This fires on the wake loop's own
            // thread, and the first thing the turn does is stop that loop - awaiting
            // here would have the loop waiting on itself.
            _ = WakeTurn.RunAsync(phrase);
        };

        CircleNeuronLinkService.Resident = resident;

        // AND COME BACK AFTER BEING KILLED, WHICH IS NOT THE SAME AS AFTER A REBOOT.
        //
        // Android SIGKILLed this process twice on a P30 on 2026-10-02 - MemFree at
        // 80 MB of 3.7 GB, load average 44, every other app's services going down in
        // the same window. ActivityManager restarted the service, the brain came
        // back, and LISTENING DID NOT: there was no code anywhere that resumed it.
        // The phone stopped answering to its name and nothing said so, while the
        // app's checkbox went on showing it ticked.
        //
        // BootReceiver covers the reboot case and deliberately does NOT resume -
        // from Android 14 a microphone-typed service may not be started from
        // BOOT_COMPLETED, and holding a microphone should follow a deliberate act
        // rather than a power cycle. A process restart is a different thing: the
        // person already said yes, nothing about that changed, and the only reason
        // the microphone closed is that the phone was short of memory.
        //
        // ResidentPrefs is the record of what they chose. It defaults to yes, so a
        // fresh install listens; an explicit no is written now and is obeyed here.
        //
        // THE CATALOGUE, BEFORE ANYTHING CAN START THE BRAIN - and resuming listening,
        // just below, can. It used to be opened inside the background task after the
        // download sweep, so whether the brain found a catalogue, a crash verdict or
        // anything to wait for was a race: on the P30 on 2026-10-16 the catalogue won
        // by about 130 ms. In order, and each step for a reason:
        //
        //   1. Open it. A file handle, a CREATE TABLE IF NOT EXISTS and a write-ahead
        //      log - milliseconds - and enough to answer "is this model refused".
        //   2. Record how the last load ended, BEFORE the bootstrap: its housekeeping
        //      removes a model in favour of one that has loaded here and is not
        //      refused, so a death recorded afterwards could let a model on its second
        //      strike serve as the replacement. See CircleNeuronService.RecordLastLoad.
        //   3. Bootstrap in the background - refresh from the registry, reconcile what
        //      is on disk, assess, then housekeeping - and hand the brain the task, so
        //      it chooses from this launch's ranks and not the last one's.
        //
        // AddModelCatalogue exists, wires SqliteModelCatalog + DeviceModelAssessor +
        // CatalogueFeedWriter, is tested by ModelCatalogueWiringTests - and had ZERO
        // CALLERS. There is no DI container in this process, so the catalogue is built
        // directly and handed over as a static, the same way OptionsFactory, Facts,
        // Listener and StorageDirectory already are.
        // THE ONE DOOR FOR QUESTIONS, AND THE BRAIN IN ITS OWN PROCESS. Built before the
        // catalogue so the supervisor - not the old rule that made every surviving
        // breadcrumb a strike - judges how the last run ended.
        ComposeRequestPath();

        // WHERE THE MODELS ARE, BEFORE THE BOOTSTRAP NEEDS IT. It was set inside the
        // download task below, and the bootstrap's dead-weight check reads it; now
        // that downloads wait for the bootstrap, that check would always find it unset.
        CircleAI.Device.ModelFetchService.StorageDirectory = ModelStore.Path;
        // AND WHAT THE OWNER REFUSED, so a fetch never brings back a brain they switched off
        // (OPEN-GAPS A′8). A lambda: the catalogue is built further down.
        CircleAI.Device.ModelFetchService.Catalogue = () => CircleAI.Device.CircleNeuronService.Catalogue;

        try
        {
            var circleDir = System.IO.Path.Combine(FilesDir!.AbsolutePath, "CircleAI");
            System.IO.Directory.CreateDirectory(circleDir);

            var catalogue = new CircleAI.Inference.SqliteModelCatalog(
                "Data Source=" + System.IO.Path.Combine(circleDir, "catalogue.db"));

            var stateDir = System.IO.Path.Combine(circleDir, "state");
            System.IO.Directory.CreateDirectory(stateDir);

            CircleAI.Device.CircleNeuronService.Catalogue = catalogue;
            CircleAI.Device.CircleNeuronService.StateDirectory = stateDir;

            // AND THE RECORD OF EVERY INDEX CHECK THAT FAILED IS KEPT HERE, beside the catalogue, in the app's files - not
            // only in the engine's folder, which is the cache folder Android empties when the phone is short of room (the
            // owner, 2026-11-14: "Yes, do it"). It says which share of a brain's neurons was tried and failed, so the
            // brain's next index lists more (IndexingRungs) rather than the same again; the inference process reads the
            // same folder (OnCreateInferenceProcess).
            CircleAI.Inference.BrainInWaiting.KeptChecksDirectory = System.IO.Path.Combine(circleDir, "index-checks");

            // AND WHERE A MEASURED MODEL COST GOES, WHICH IS THE WHOLE POINT OF
            // MEASURING IT.
            //
            // ModelEntry.MmapResidentGb has carried its own instructions since it was
            // written - "run the model on the target device, watch resident memory
            // during generation, and record what you saw. Do not compute it." - and
            // not one entry has one. That empty field is what makes ModelFit charge
            // the WHOLE FILE for every model, which is what limits a phone with 29 GB
            // of storage to the models that fit in its 3.9 GB of memory.
            //
            // Three lines close that loop: the generator watches itself and writes
            // here (MemoryWatch, on Dispose), the fit rule reads it back instead of
            // guessing, and the loader is told what the selector decided so the two
            // can no longer disagree about whether a model is paged.
            CircleAI.Inference.ModelCosts.Directory = stateDir;
            CircleAI.Inference.ModelCosts.Say = line =>
                CircleAI.Core.Logging.CircleLog.Info("Memory", line);

            // AND WHAT THE SOFTWARE SWITCHES OFF ON SOMEBODY'S BEHALF IS SAID OUT LOUD.
            //
            // Wolverine's client-side half - "disable broken functionality without a
            // deployment", its own Tier 1 - is the only kind of healing a phone can
            // actually do: an API heals by retrying, because the request is still in its
            // hand, while a phone's failure has already cost somebody their answer.
            //
            // WIRED BEFORE THE MEMORY IS OPENED, deliberately. SelfModel.LoadAsync is
            // what puts back the switches an earlier run turned off, and a restore that
            // happened before this line was set would be the one trip nobody ever heard
            // about. Healing also has to work on a device whose memory will not open at
            // all, which is why this is outside the try below.
            CircleAI.SelfKnowledge.SelfHeal.Say = line =>
                CircleAI.Core.Logging.CircleLog.Info("Heal", line);

            // AND THE LONG-TERM MEMORY FINALLY HOLDS WHAT THE SERVICE LEARNS ABOUT
            // ITSELF, WHICH IS HALF THE JOB IT WAS BUILT FOR AND HAS NEVER DONE.
            //
            // MemoryService - atoms, subjects, recall, supersede, wear - is wired into
            // this process and holds what a PERSON asked it to remember. Nothing the
            // device discovered about its own running has ever been written down: what
            // a model cost, how fast it answered, whether it survived the load. Every
            // launch therefore began from the shipped assumptions, which is the whole
            // of why the selector answers "the best model when we released it".
            //
            // SAME STORE, OWN SUBJECTS (SelfSubjects' "self:" prefix), because a second
            // store is a second thing to back up, migrate and get out of step - and
            // because a person's recall must never surface "Qwen3.5-2B peaked at
            // 1.4 GB".
            //
            // READ BACK BEFORE ANYTHING ASKS WHICH MODEL. LoadAsync is what makes it
            // long-term rather than a cache that dies with the process.
            try
            {
                var self = new CircleAI.SelfKnowledge.SelfModel(
                    new MemoryService(System.IO.Path.Combine(circleDir, "self")),
                    line => global::Android.Util.Log.Info("CircleAI.Self", line));

                CircleAI.SelfKnowledge.SelfModel.Current = self;

                // AND THEN IT SAYS WHETHER IT IS GREEN OR RED, WITHOUT WAITING TO BREAK.
                //
                // Every other line Wolverine writes is written BY a failure, so a device
                // that has never tripped produces no Wolverine output at all - which is
                // indistinguishable from Wolverine not being wired. That is exactly how
                // this half went unnoticed: it shipped, it ran on a P30, and the only
                // proof anyone could offer was that nothing had appeared in the log.
                //
                // AFTER THE RESTORE, NOT BEFORE. LoadAsync is what puts back the switches
                // an earlier run turned off, and a status taken on the line above would
                // report green on a device holding a week-long trip. LoadAsync is
                // fire-and-forget by design, so the reading hangs off its continuation
                // rather than the call.
                //
                // A FAULTED LOAD STILL GETS A STATUS. The continuation is unconditional:
                // the status describes the live switches, and a device whose memory would
                // not open is precisely one somebody needs a reading from.
                _ = self.LoadAsync().ContinueWith(
                    load =>
                    {
                        if (load.IsFaulted)
                            global::Android.Util.Log.Warn("CircleAI.Heal",
                                "status follows a memory that did not load: "
                              + (load.Exception?.GetBaseException().Message ?? "unknown"));

                        global::Android.Util.Log.Info("CircleAI.Heal",
                            CircleAI.SelfKnowledge.SelfHeal.Status().OneLine);
                    },
                    System.Threading.Tasks.TaskScheduler.Default);

                // WHAT THIS DEVICE IS, in its own memory rather than re-derived every
                // launch - including which inference engines actually loaded here.
                // Whether llama.cpp is present is decided by which native library is in
                // the APK for THIS ABI, and WHICH llama.cpp it is - stock, or the
                // PrismML fork that reads Bonsai's ternary packs - is a string read out
                // of the loaded library at runtime. Two devices on the same build can
                // answer differently, and neither the catalogue nor the manifest knows.
                var probe = CircleAI.Core.DeviceProbe.Snapshot();
                var maker = global::Android.OS.Build.Manufacturer;
                var model = global::Android.OS.Build.Model;
                var api   = (int)global::Android.OS.Build.VERSION.SdkInt;
                var abis  = string.Join(", ", global::Android.OS.Build.SupportedAbis ?? new string[0]);

                // ONE INTERPOLATED STRING, not three concatenated: Invariant takes a
                // FormattableString and concatenation collapses it to a plain string.
                // The same trap ScreenUpWakeWord's heartbeat line records.
                self.LearnAboutDevice(CircleAI.SelfKnowledge.SelfSubjects.Device,
                    System.FormattableString.Invariant(
                        $"{maker} {model}, API {api}, {abis}, {probe.RamTotalBytes / 1e9:F1} GB of memory, {probe.StorageFreeGb:F1} GB free"));

                self.LearnAboutDevice(CircleAI.SelfKnowledge.SelfSubjects.Engines,
                    "MNN; llama.cpp "
                    + (CircleAI.Inference.LlamaQuantSupport.Loaded is { } backend
                        ? $"{backend.Id} ({CircleAI.Inference.LlamaGenerator.NativeVersion})"
                        : "not on this device's ABI"));
            }
            catch (Exception ex)
            {
                // A device that cannot remember itself falls back to the shipped
                // assumptions, which is where it has been all along. Never fatal.
                global::Android.Util.Log.Warn("CircleAI.Self",
                    "this device cannot keep a memory of itself: " + ex.Message);
            }

            // A MEASUREMENT BEATS AN ASSUMPTION, AND ONLY WHERE THERE IS ONE. With no
            // reading for a model this hook returns null and ModelFit behaves exactly
            // as it always has - which matters, because the P30 is only running a
            // brain at all thanks to the old rule under-counting.
            CircleAI.Inference.ModelFit.Measured = CircleAI.Inference.ModelCosts.For;

            // AND THE LOADER IS TOLD WHAT THE SELECTOR DECIDED. It was reading file
            // sizes off disk while ModelFit read a catalogue entry, so the two could
            // disagree in both directions - the OOM when the selector promised paging
            // and the loader loaded eagerly, and the P30 today, where the loader maps
            // a model the fit rule believes is eager. Either party asking for paging
            // now gets it, and the disagreement is logged rather than silent.
            CircleAI.Inference.QwenTextGenerator.PromisedMapping = MappingPromisedFor;

            // CLASSIFIED, NOT COUNTED. On API 29 every death that left a breadcrumb used
            // to be a strike - a reboot, an update, the low-memory killer - and two of
            // them refused the only brain the phone could run.
            _supervisor?.RecoverFromPreviousRun();

            CircleAI.Device.CircleNeuronService.CatalogueReady = System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    // HOUSEKEEPING'S MODEL HALF, SWITCHED ON. The sweep's comment below
                    // promised it and nothing did it: the bootstrap ran with
                    // reclaimInferior off, so a superseded model sat on the phone for
                    // good. It runs inside the bootstrap, after the assessment, because
                    // its rules read the verdicts - the rules in CatalogueHousekeeping:
                    // chat models only, never in favour of a model that has not loaded
                    // on this phone, and never the model the brain is running.
                    // THE PROVEN FLOOR IS NEVER RECLAIMED (CapabilityLadder, the servable-floor
                    // invariant). Reclaim used to keep back only the brain running right now; a
                    // bigger brain that had merely LOADED here (Assessment.Proven = LoadedAt, which
                    // an index-build load sets) could then supersede the small brain this phone has
                    // actually ANSWERED with, leaving a 27B it cannot serve and no floor beneath it.
                    // The best brain that has run here at a usable rate is kept whatever its rank.
                    var floorTrials = CircleAI.SelfKnowledge.SelfModel.Current?.Trials()
                        ?? (System.Collections.Generic.IReadOnlyList<CircleAI.Inference.Residency.ModelTrial>)
                               System.Array.Empty<CircleAI.Inference.Residency.ModelTrial>();
                    var installedChat = catalogue.AllAssessed()
                        .Where(a => a.Installed && a.Entry.Modality == ModelModality.Chat)
                        .Select(a => a.Entry)
                        .ToList();
                    var floorId = CircleAI.Inference.Residency.CapabilityLadder.BestKnownGood(installedChat, floorTrials);

                    // AND NEVER A BRAIN EITHER SLOT WOULD PICK (the owner, 2026-12-22: "Housekeeping needs to follow model
                    // selector rules too"). On AngelDust this tidy removed the floor's 4B because the deep slot's 9B had
                    // loaded there, and setup, which follows the selector, fetched the 4B straight back. Picks that cannot
                    // be read keep every model (Droid/HousekeepingPass.cs, SlotPicks).
                    var picks = SlotPicks();

                    var result = CircleAI.Inference.CatalogueBootstrap.Run(
                        catalogue,
                        CircleAI.Inference.DeviceModelAssessor.ForThisBuild(catalogue),
                        CircleAI.Core.DeviceProbe.Snapshot(),
                        modelsDirectory: ModelStore.Path,
                        reclaimInferior: true,
                        keep: id => picks is null || picks.Contains(id, StringComparer.Ordinal)
                                    || string.Equals(
                                        id, CircleAI.Device.CircleNeuronService.RunningModel, StringComparison.Ordinal)
                                    || (floorId is not null
                                        && string.Equals(id, floorId, StringComparison.Ordinal)));

                    global::Android.Util.Log.Info("CircleAI.Setup",
                        $"catalogue: {result.Assessed} assessed, {result.Compatible} run on this device");

                    // AND THE BRAIN'S WORKING FILES (the owner, 2026-12-22: "housekeeping should be doing its job - the full
                    // phone means it has been failing"). 5.1 GB of the P30's sat in the engine's folder, which no tidy looked
                    // at: what was made of a model no brain here runs goes, and so does a copy a load began and stopped
                    // writing. The brains the two slots run, or are about to, keep theirs (Droid/HousekeepingPass.cs).
                    SweepWorkingFiles(floorId, line => Console.WriteLine("CIRCLEAI-HOUSEKEEPING " + line), picks);

                    // AND IF ANY OF IT IS DEAD WEIGHT, SAY SO. This is the first moment
                    // the device knows: the assessment has just run, so it can tell "a
                    // model I cannot use" from "a model I have not judged yet". It says
                    // it once and offers; a model REFUSED from evidence is never deleted
                    // here - that takes a person's yes.
                    CircleAI.Device.CircleNeuronLinkService.AnnounceDeadWeightIfAny();
                }
                catch (Exception ex)
                {
                    global::Android.Util.Log.Warn("CircleAI.Setup",
                        "catalogue could not be assessed: " + ex.Message);
                }
            });
        }
        catch (Exception ex)
        {
            // A device with no catalogue refuses nothing and selects as it always did.
            // Worse than having one; far better than no brain at all.
            global::Android.Util.Log.Warn("CircleAI.Setup", "catalogue unavailable: " + ex.Message);
        }

        // AND START LISTENING THE MOMENT THE WAKE BUNDLE ARRIVES, WHICHEVER PATH
        // BRINGS IT.
        //
        // On the P30's fresh install on 2026-10-23 the microphone was allowed thirteen
        // seconds in, with the 6.76 MB wake bundle still arriving - so the resume below
        // refused ("the wake word is not downloaded"), the bundle landed thirteen
        // seconds later, and NOTHING started the listener. An owner who had said yes to
        // everything had a phone that could not hear its name until it was restarted.
        //
        // THE HOOK GOES WHERE EVERY DOWNLOAD PASSES, which is the loader, not a caller.
        // The first fix for this was a callback handed to the two loops in ModelSetup
        // that ModelFetchService drives, and there are three other pull paths - setup
        // started from the app, the abilities row's Turn on, and anything calling the
        // loader directly - so a bundle landed by one of those still started nothing.
        // This is the process that owns the models AND the listener, so this is where
        // the subscription belongs.
        //
        // ResumeAsync, not StartAsync: a model arriving is not somebody asking for the
        // microphone, so the owner's recorded choice still decides.
        CircleAI.Inference.BundleModelLoader.ModelLanded += name =>
        {
            if (!ResidentListeningControl.ListensWith(name)) return;

            global::Android.Util.Log.Info("CircleAI.Wake", $"{name} is here; starting the wake word");
            _ = resident.ResumeAsync().ContinueWith(
                t => global::Android.Util.Log.Info("CircleAI.Wake", t.IsCompletedSuccessfully
                    ? $"wake word: {t.Result.State} - {t.Result.Status}"
                    : "wake word did not start: " + t.Exception?.GetBaseException().Message),
                System.Threading.Tasks.TaskScheduler.Default);
        };

        try
        {
            // THE OWNER'S CHOICE IS READ INSIDE ResumeAsync NOW, and it is read there
            // rather than here because this was not the only caller that had to know:
            // the landed hook above, the microphone screen and the link's resume verb
            // all have the same question to ask, and three readers of one preference is
            // how this repo's oldest class of bug starts. The log line moves with it.
            _ = resident.ResumeAsync();
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("CircleAI.Wake", "could not resume listening: " + ex.Message);
        }
        // THE CATALOGUE GOES IN HERE TOO. Without it every ability row re-derived
        // fit from the shipped JSON while the runtime selected from the assessed
        // catalogue - so a model this phone had been killed by could be named on
        // a screen as the one it uses. Same lambda shape as DeviceSetup above,
        // and for the same reason: the catalogue is built later in this method.
        CircleNeuronLinkService.Facts    = new DeviceFacts(
            footprint, catalogue: () => CircleAI.Device.CircleNeuronService.Catalogue);

        // STEP 4 - every brain on, primed, balanced and visible to apps. Its own block, in
        // Droid/StepFour.cs: preferences, the download gate, the setup board, priming on arrival,
        // pictures across the link, and the balance loop.
        InstallStepFour();

        // HOUSEKEEPING, ON INIT, BECAUSE NOTHING WAS DOING IT HERE. The catalogue
        // bootstrap used to run in the hybrid app with reclaimInferior: true, and it
        // left with the models - so the process that now OWNS them inherited none of
        // the tidying. Two kinds of waste accumulate and neither is visible to the
        // storage census, which counts downloaded models as precious:
        //
        //   - a model a better one of similar size has superseded;
        //   - a model that no longer fits this device, when something else here can
        //     do the job - the 21.2 GB MoE fetched on an unmeasured mmap claim and
        //     refused by the corrected rule was exactly that;
        //   - and the leftovers of a download that stopped: 2.9 GB of .tmp nothing
        //     would ever look at again.
        //
        // OFF THE MAIN THREAD AND AFTER AN HOUR'S IDLE. This walks the model store,
        // which is gigabytes, and OnCreate runs before any component does. The idle
        // window is what makes it safe to run at start-up at all: a download in
        // flight is a .tmp being written to right now, and killing it would end a
        // fetch somebody is watching a progress bar for.
        var sweep = System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                var freed = CircleAI.Inference.CatalogueHousekeeping
                    .SweepAbandoned(ModelStore.Path, TimeSpan.FromHours(1));

                global::Android.Util.Log.Info("CircleAI.Housekeeping",
                    freed > 0
                        ? $"swept {CircleAI.Assistant.MemoryBudget.Human(freed)} of abandoned downloads"
                        : "no abandoned downloads to sweep");

                // AND THE EMPTY FOLDERS A DOWNLOAD STOPPED BEFORE ITS FIRST BYTE LEFT (OPEN-GAPS E29).
                var emptied = CircleAI.Inference.CatalogueHousekeeping.SweepEmptyFolders(ModelStore.Path, TimeSpan.FromHours(1));
                if (emptied > 0)
                    global::Android.Util.Log.Info("CircleAI.Housekeeping", $"removed {emptied} empty model folder(s) a stopped download left");

                // AND A FOLDER THAT HOLDS SOME FILES BUT NO COMPLETE MODEL, THAT NOTHING IS RESUMING
                // (OPEN-GAPS F4): the engine looked there first and answered NotInstalled while every
                // ModelPresent reader saw the real brain elsewhere. ModelPresent is that one reader, so
                // the sweep agrees with the plan, the census and readiness; a name the registry does not
                // know is left alone.
                using (var registry = new CircleAI.Core.Models.ModelRegistryService())
                using (var loader = new CircleAI.Inference.BundleModelLoader(ModelStore.Path, registry))
                {
                    var orphaned = CircleAI.Inference.CatalogueHousekeeping.SweepIncompleteOrphans(
                        ModelStore.Path, TimeSpan.FromHours(1),
                        keepModel: name => registry.GetLatestModel(name) is null || loader.ModelPresent(name));
                    if (orphaned > 0)
                        global::Android.Util.Log.Info("CircleAI.Housekeeping",
                            $"swept {CircleAI.Assistant.MemoryBudget.Human(orphaned)} of an incomplete model folder nothing was finishing");
                }
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Warn("CircleAI.Housekeeping", "sweep failed: " + ex.Message);
            }
        });

        // HOUSEKEEPING BEFORE PULLING MODELS - the owner's rule (2026-10-23), and it was not
        // the order. The sweep and the catalogue's bootstrap (refresh, assess, tidy) ran as
        // two separate tasks, and the downloads waited for the sweep alone: on the P30's
        // fresh install six downloads began at 13:54:25.337 and the bootstrap's housekeeping
        // and assessment finished at 13:54:25.552. Every pull path - the one below, the fetch
        // service's own restart, setup started from the app, the voice warm-up, and the voice
        // and ears fetched on demand (ServiceSpeech, for at most 30 s) - waits for both now.
        // CatalogueReady stays the brain's wait, with no sweep in it.
        // AND THE SPEEDS THIS PHONE MEASURED, READ BACK: setup plans the brain by them (BrainSpeed),
        // and the device's memory loads fire-and-forget - a plan made before it would fetch by rank
        // alone. Capped, so a memory that will not open never holds the downloads back for long.
        var selfLoaded = CircleAI.SelfKnowledge.SelfModel.Current?.Loaded
                             .WaitAsync(TimeSpan.FromSeconds(20)).ContinueWith(_ => { }, System.Threading.Tasks.TaskScheduler.Default)
                         ?? System.Threading.Tasks.Task.CompletedTask;
        CircleAI.Device.CircleNeuronService.HousekeepingDone = System.Threading.Tasks.Task.WhenAll(
            sweep, CircleAI.Device.CircleNeuronService.CatalogueReady ?? System.Threading.Tasks.Task.CompletedTask, selfLoaded);

        // AND AGAIN WHILE THE SERVICE LIVES, NOT ONLY NOW (the owner, 2026-12-22: "housekeeping should be doing its job").
        // A minute after a model lands, at every hourly review before anything is pulled, and hourly on a phone below its
        // free-space floor: the same work as above, one pass at a time (Droid/HousekeepingPass.cs).
        InstallHousekeepingPass();

        System.Threading.Tasks.Task.Run(async () =>
        {
            await CircleAI.Inference.ModelSetup.WaitForHousekeepingAsync(
                CircleAI.Device.CircleNeuronService.HousekeepingDone,
                line => global::Android.Util.Log.Info("CircleAI.Setup", line)).ConfigureAwait(false);

            // AND THEN FINISH WHAT THE OWNER ALREADY STARTED - HERE, NOT ON THE BRAIN.
            //
            // A Circle OS device held 1.1 GB of a 22.8 GB Qwen3.6-35B-A3B, the
            // smartest model on it, with llm.mnn.weight never arrived. The first fix
            // for that hung off CircleNeuronService's "brain ready" line, and on the
            // device it never ran once: that brain only starts when somebody asks a
            // question, and nobody had. The service process was up, bound, and had
            // logged not one line under its own tag.
            //
            // This is the process that OWNS the models, and it runs on every start
            // whether or not anybody is chatting - so it is the one place a resume
            // belongs. It is also the only place, which is what stops two gigabyte
            // downloads being started at once.
            //
            // AFTER the sweep, deliberately: the sweep is what clears a resume marker
            // whose bytes are gone, and resuming from one of those writes into a hole.
            //
            // AND THROUGH A FOREGROUND SERVICE, BECAUSE THIS PROCESS GETS FROZEN.
            // The resume ran here directly first, and on the device it stopped dead
            // three times at the same kind of point - 13.67 GB of 21.3 GB, process
            // alive, sockets silent, nothing in the log. ActivityManager: this
            // process was CACHED (curProcState=15) with the screen on and the phone
            // charging, so Android's freezer had suspended its threads. A frozen
            // thread cannot return from a read, and cannot run the stall-guard timer
            // meant to notice either. ModelFetchService exists to hold the process
            // up for the duration; it shows nothing when nothing is owed.
            //
            // (The catalogue used to be opened here, after the sweep - which the brain
            // could beat. It is opened in OnCreate now, before anything can start the
            // brain; see "THE CATALOGUE, BEFORE ANYTHING CAN START THE BRAIN".)
            try
            {
                using var loader = new CircleAI.Inference.BundleModelLoader(
                    ModelStore.Path, new CircleAI.Core.Models.ModelRegistryService());

                // The one unconditional line, said whether there is news or not.
                global::Android.Util.Log.Info("CircleAI.Setup",
                    "setup: " + CircleAI.Inference.ModelSetup.Describe(loader));

                CircleAI.Device.ModelFetchService.StartIfAnythingIsOwed(this, loader);
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Warn("CircleAI.Setup", "resume failed: " + ex.Message);
            }

            // AND ASKED AGAIN EVERY HOUR, WHILE THE PHONE IS IDLE - the owner's rule,
            // 2026-10-24. "Is this the best model given the resources we have?" was
            // answered once, at first launch, on the resources of that minute, and
            // then believed for ever: the P30 ran Qwen3-0.6B for a week while
            // Qwen3.5-0.8B was missing, and the only thing that would have fetched
            // the better one was somebody reinstalling the app.
            //
            // Every term in the question moves - free RAM, free storage, and the
            // catalogue itself, whose rows arrive from this device's own discovery,
            // from a peer over the mesh, or from a side-load. So it is asked again,
            // on a clock, at the moment it costs nobody anything to answer.
            //
            // AFTER the start-up fetch above, deliberately: the review's own clock
            // starts now, so the first one is an hour away rather than seconds after
            // the answer it would repeat.
            CircleAI.Device.IdleModelReview.Start(this);
        });

        // THE VOICE WARM-UP, AFTER HOUSEKEEPING TOO - see "AND WARM IT AT START-UP" above.
        // Not awaited: the service has a microphone to open, and a voice that cannot warm
        // only leaves the greeting synthesised live, exactly as it was.
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            await CircleAI.Inference.ModelSetup.WaitForHousekeepingAsync(
                CircleAI.Device.CircleNeuronService.HousekeepingDone, _ => { }).ConfigureAwait(false);
            await WakeTurn.WarmAsync().ConfigureAwait(false);
        });

        // AND THE SKILL LIBRARY, off the UI thread: the first call unpacks 20 MB out
        // of the APK, and OnCreate runs before any component does. Nothing needs it
        // until a turn, and a bind that arrives first will simply find it a moment
        // later.
        System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                var skills = SkillLibrary.Open(this);
                if (skills is not null) CircleNeuronLinkService.Skills = skills;
                CircleAI.Assistant.CircleAISession.Library = skills;
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Warn("CircleAI.Skills", "skill library: " + ex.Message);
            }
        });

        // No auth gate on the SERVICE: a background service cannot raise a biometric
        // sheet. Approval happens in LinkConsentActivity, launched FOR RESULT by the
        // foreground client, which is also how the OS tells the consent screen which
        // package is really asking.

        ComposeWolverine();   // S6: last, once the brain, the queue and the catalogue exist
    }

    /// <summary>
    /// What the SELECTOR decided about mapping the model in this directory, for the
    /// loader to honour: true for paged, false for eager, null when it has no opinion.
    /// </summary>
    /// <remarks>
    /// THE TWO HALVES DECIDED SEPARATELY AND COULD DISAGREE. QwenTextGenerator reads
    /// FILE SIZES off disk; ModelFit reads a CATALOGUE ENTRY carrying MinRamGb and a
    /// measured resident figure the loader cannot see. Both directions have already
    /// happened: a model marked compatible on the assumption it would be paged and
    /// then loaded eagerly is the OOM the generator's own remarks describe, and the
    /// P30 maps a 0.55 GB model that the fit rule believes is loading eagerly, which
    /// is the only reason that phone has a brain.
    /// <para>
    /// NULL ON ANYTHING UNKNOWN, deliberately. A directory that is not a catalogued
    /// model, a registry that will not open, a device that cannot be probed - none of
    /// those is an opinion, and inventing one would put this function in the business
    /// of deciding rather than reporting.
    /// </para>
    /// </remarks>
    private static bool? MappingPromisedFor(string modelPath)
    {
        try
        {
            var name = System.IO.Path.GetFileName(
                System.IO.Path.GetDirectoryName(modelPath) ?? modelPath);
            if (string.IsNullOrWhiteSpace(name)) return null;

            using var registry = new CircleAI.Core.Models.ModelRegistryService();
            var entry = registry.GetLatestModel(name);
            if (entry is null) return null;

            return CircleAI.Inference.ModelFit.WillMmap(
                entry, CircleAI.Core.DeviceProbe.Snapshot().UsableRamGb);
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Info("CircleAI.Memory",
                "could not say what the selector decided about mapping: " + ex.Message);
            return null;
        }
    }

    // ═════════════════════════════════════════════════════════════════════════════
    // WOLVERINE ON THE DEVICE (S6) - one block; called from both processes' OnCreate.
    //
    // SelfHealer, FailureAnalyst, the healing log, DeviceSelfHealPolicy and
    // MemoryManagerSafeFix were all built and never started: not one line here composed
    // them, so no failure on a phone was ever healed by the loop. DeviceWolverine (in the
    // library, tested with fakes) is the loop started and fed by HealthEvents; this block
    // hands it the Android parts as delegates, the way every other static here is wired.
    // ═════════════════════════════════════════════════════════════════════════════

    /// <summary>The service's state folder, which both processes share.</summary>
    private string WolverineState => System.IO.Path.Combine(FilesDir!.AbsolutePath, "CircleAI", "state");

    /// <summary>
    /// Where both processes find the brain's knobs, and where the inference process marks each
    /// risky step: the knobs are decided in this process and the brain is built in the other.
    /// </summary>
    private void InstallWolverineFiles(bool inferenceProcess)
    {
        try
        {
            CircleAI.Inference.BrainTuning.Directory = System.IO.Path.Combine(WolverineState, "wolverine");
            if (inferenceProcess)
                CircleAI.Assistant.RiskySteps.Directory = CircleAI.Assistant.RiskySteps.For(WolverineState, "inference");
        }
        catch (Exception ex)
        {
            CircleAI.Core.Logging.CircleLog.Warn("Heal", "Wolverine's files are not set in this process: " + ex.GetType().Name);
        }
    }

    /// <summary>Starts the healing loop at AutoFixSafe, fed by HealthEvents. Main process only, after the brain and the queue exist.</summary>
    private void ComposeWolverine()
    {
        try
        {
            var supervisor = _supervisor;
            var asks = CircleNeuronService.Asks;
            var settings = new SqliteAppStore(System.IO.Path.Combine(FilesDir!.AbsolutePath, "CircleAI", "app.db"));
            const string autonomyKey = "service.selfheal.autonomy";   // the key DeviceSettings keeps it under

            // THE BRAIN IS ASKED ONLY ABOUT A FAULT NO RULE KNOWS, and through the one door for
            // questions, in the background lane - so an analysis never takes the brain from somebody:
            // a person's ask stops it and it goes back in line (RequestCoordinator.Submit).
            CircleAI.Hosting.SelfHealing.IFailureAnalyst? analyst = asks is null
                ? null
                : new CircleAI.Hosting.SelfHealing.FailureAnalyst((system, user, ct) => AskAsideAsync(asks, system, user, ct));

            var outbox = new CircleAI.Hosting.SelfHealing.Upstream.WolverineOutbox(
                System.IO.Path.Combine(WolverineState, "wolverine"),
                isKnownSubject: id =>
                {
                    using var registry = new CircleAI.Core.Models.ModelRegistryService();
                    return registry.GetLatestModel(id) is not null;
                });

            var memory = new MemoryManager(new DeviceResourcesReader());
            var wolverine = new CircleAI.Hosting.SelfHealing.DeviceWolverine(new CircleAI.Hosting.SelfHealing.WolverineOptions
            {
                StateDirectory = WolverineState,
                Policy = new DeviceSelfHealPolicy(
                    _ => Task.FromResult(settings.Get(autonomyKey)),
                    () => supervisor?.Status.Phase == CircleAI.Assistant.Lifecycle.BrainPhase.Ready),
                Analyst = analyst,
                ExtraFixes =
                [
                    new MemoryManagerSafeFix(memory, CircleAI.Hosting.SelfHealing.Remedies.Memory, reclaimAll: true),
                    new MemoryManagerSafeFix(memory, CircleAI.Hosting.SelfHealing.Remedies.Cache, reclaimAll: false),
                ],
                Announce = sentence => CircleNeuronLinkService.Decided(sentence),
                RunningModel = () => supervisor?.RunningModel,
                HasAnotherBrain = HasAnotherBrain,
                ApplyBetweenTurns = async () =>
                {
                    // BETWEEN TURNS ONLY: a brain somebody is waiting on keeps answering, and the
                    // new knobs reach the next one it builds.
                    if (supervisor is not null && supervisor.SchedulerIdle?.Invoke() == true
                        && supervisor.Status.Phase == CircleAI.Assistant.Lifecycle.BrainPhase.Ready)
                        await supervisor.ReleaseAsync(CancellationToken.None).ConfigureAwait(false);
                },
                Redownload = model => FetchWhenFree($"{model} failed its hash"),
                ResumeDownload = model => FetchWhenFree($"{model} stalled"),
                ReadAutonomy = _ => Task.FromResult(settings.Get(autonomyKey)),
                WriteAutonomy = (value, _) =>
                {
                    settings.Set(autonomyKey, value);
                    return Task.CompletedTask;
                },
                Outbox = outbox,
                AppVersion = VersionNameOf(this) + "+" + VersionCodeOf(this).ToString(System.Globalization.CultureInfo.InvariantCulture),
            });

            CircleAI.Hosting.SelfHealing.DeviceWolverine.Current = wolverine;
            CircleNeuronLinkService.Healing = wolverine;
            wolverine.Start();   // it hears every landed model itself: the wake word keeps the one hook here
        }
        catch (Exception ex)
        {
            CircleAI.Core.Logging.CircleLog.Error("Heal", "Wolverine is not running on this device", ex);
        }
    }

    /// <summary>
    /// The owner's two-minds scenario, driven on the real engine for a device check (SoakReceiver "converse-draft"):
    /// the deep brain drafts a document (Background -> deep) WHILE the floor holds a conversation (Assistant -> floor),
    /// and a CONVERSE-DRAFT PASS/FAIL line says whether the floor stayed responsive and the document was produced,
    /// concurrently. Read under the tag CircleAI.Minds. PASS = every floor turn answered, the document produced, and
    /// at least one turn overlapped the draft (the two minds actually ran at once).
    /// </summary>
    private static async Task RunConverseWhileDraftingAsync()
    {
        const string caller = "internal:converse-draft";
        const string tag = "CircleAI.Minds";
        if (CircleNeuronService.Asks is not { } asks)
        {
            global::Android.Util.Log.Warn(tag, "CONVERSE-DRAFT FAIL: no request path");
            return;
        }
        try
        {
            var run = Guid.NewGuid().ToString("N")[..8];
            // The document, on the deep brain (Background -> deep). It is NOT awaited yet: the conversation runs beside it.
            var draft = asks.Submit(new CircleAI.Assistant.Requests.AskSubmission(
                caller, $"cwd-{run}-doc", string.Empty, CircleAI.Assistant.Requests.AskLane.Background,
                "Draft a short report on today's weather and what to wear.", "draft a short report", Spoken: true));
            if (!draft.Accepted || draft.Record is null)
            {
                global::Android.Util.Log.Info(tag, $"CONVERSE-DRAFT FAIL: the draft was refused ({draft.Refusal})");
                return;
            }
            global::Android.Util.Log.Info(tag, "CONVERSE-DRAFT: the deep brain is drafting; holding a conversation on the floor");

            string[] turns = ["What time is it?", "What is the weather like?", "Remind me to call mum.", "Thank you."];
            var answered = 0;
            var overlapped = 0;
            var worst = 0.0;
            for (var i = 0; i < turns.Length; i++)
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var t = asks.Submit(new CircleAI.Assistant.Requests.AskSubmission(
                    caller, $"cwd-{run}-turn{i}", string.Empty, CircleAI.Assistant.Requests.AskLane.Assistant, turns[i], turns[i], Spoken: true));
                var done = t.Accepted && t.Record is not null
                    ? await asks.WaitAsync(caller, t.Record.Id, TimeSpan.FromSeconds(30), CancellationToken.None).ConfigureAwait(false)
                    : null;
                clock.Stop();
                var ok = done?.State == CircleAI.Assistant.Requests.AskState.Succeeded;
                if (ok) answered++;
                worst = Math.Max(worst, clock.Elapsed.TotalSeconds);
                var stillDrafting = asks.Status(caller, draft.Record.Id) is { IsFinal: false };
                if (stillDrafting) overlapped++;
                global::Android.Util.Log.Info(tag, string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"CONVERSE-DRAFT: turn {i + 1}/{turns.Length} \"{turns[i]}\" {(ok ? "answered" : "FAILED")} in {clock.Elapsed.TotalSeconds:0.0}s; draft {(stillDrafting ? "still writing" : "done")}"));
            }

            // Let the document finish on its own terms, after the conversation.
            var doc = await asks.WaitAsync(caller, draft.Record.Id, TimeSpan.FromMinutes(10), CancellationToken.None).ConfigureAwait(false);
            var docOk = doc?.State == CircleAI.Assistant.Requests.AskState.Succeeded;
            var docLen = docOk ? doc!.Text?.Length ?? 0 : 0;
            var pass = answered == turns.Length && docOk && overlapped > 0;
            global::Android.Util.Log.Info(tag, string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"CONVERSE-DRAFT {(pass ? "PASS" : "FAIL")}: floor {answered}/{turns.Length} answered (worst {worst:0.0}s), {overlapped} turn(s) overlapped the draft, document {(docOk ? $"{docLen} chars" : doc?.State.ToString() ?? "missing")}"));
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn(tag, "CONVERSE-DRAFT error: " + ex);
        }
    }

    /// <summary>The analyst's question, asked in the background lane and waited for.</summary>
    private static async Task<string> AskAsideAsync(CircleAI.Assistant.Requests.IAskFront asks, string system, string user, CancellationToken ct)
    {
        const string caller = "internal:wolverine";
        var admission = asks.Submit(new CircleAI.Assistant.Requests.AskSubmission(
            caller, Guid.NewGuid().ToString("N"), string.Empty, CircleAI.Assistant.Requests.AskLane.Background,
            system + "\n\n" + user, Question: user, Spoken: false));
        if (!admission.Accepted || admission.Record is null)
            throw new InvalidOperationException("the queue refused the analysis: " + admission.Refusal);
        var done = await asks.WaitAsync(caller, admission.Record.Id, TimeSpan.FromMinutes(5), ct).ConfigureAwait(false);
        return done?.State == CircleAI.Assistant.Requests.AskState.Succeeded
            ? done.Text
            : throw new TimeoutException("the analysis did not finish: " + (done?.State.ToString() ?? "missing"));
    }

    /// <summary>Whether this phone holds a brain other than <paramref name="model"/> that it can run - the floor holds.</summary>
    private static bool HasAnotherBrain(string model)
    {
        using var registry = new CircleAI.Core.Models.ModelRegistryService();
        using var loader = new CircleAI.Inference.BundleModelLoader(ModelStore.Path, registry);
        var catalogue = CircleNeuronService.Catalogue;
        var tuning = CircleAI.Inference.BrainTuning.Current();
        return loader.BestInstalledChatModel(CircleAI.Core.DeviceProbe.Snapshot(),
                   refused: id => string.Equals(id, model, StringComparison.OrdinalIgnoreCase)
                                  || CircleAI.Inference.CrashVerdict.IsRefused(catalogue, id)
                                  || tuning.Avoids(id)) is not null;
    }

    /// <summary>
    /// Fetches what is owed - a file that failed its hash, a download that stalled - once
    /// housekeeping has finished (the owner's rule for every pull), the fetch running now has
    /// finished and the phone is online, through the same foreground service as every other
    /// fetch. Waits at most an hour; the hourly review picks it up after that.
    /// </summary>
    private bool FetchWhenFree(string why)
    {
        var app = this;
        _ = Task.Run(async () =>
        {
            await CircleAI.Inference.ModelSetup.WaitForHousekeepingAsync(
                CircleAI.Device.CircleNeuronService.HousekeepingDone, _ => { }).ConfigureAwait(false);
            var until = DateTimeOffset.UtcNow.AddHours(1);
            while (DateTimeOffset.UtcNow < until
                   && (CircleAI.Device.ModelFetchService.Fetching
                       || CircleAI.Core.DeviceProbe.Snapshot().Connectivity == CircleAI.Core.Connectivity.Offline))
                await Task.Delay(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            try
            {
                using var registry = new CircleAI.Core.Models.ModelRegistryService();
                using var loader = new CircleAI.Inference.BundleModelLoader(ModelStore.Path, registry);
                CircleAI.Core.Logging.CircleLog.Info("Heal", $"fetching what is owed, because {why}");
                CircleAI.Device.ModelFetchService.StartIfAnythingIsOwed(app, loader);
            }
            catch (Exception ex)
            {
                CircleAI.Core.Logging.CircleLog.Warn("Heal", $"could not fetch after {why}: {ex.GetType().Name}");
            }
        });
        return true;
    }

    private static string VersionNameOf(global::Android.Content.Context context)
    {
        try { return context.PackageManager?.GetPackageInfo(context.PackageName!, 0)?.VersionName ?? "unknown"; }
        catch { return "unknown"; }
    }

    // ═════════════════════════════════════════════════════════════════════════════
}
