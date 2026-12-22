// ModelFetchService.cs
//
// THE DOWNLOAD WAS BEING FROZEN, AND NO AMOUNT OF RETRY LOGIC COULD HAVE HELPED.
//
// Measured on a Circle OS device (Android 16), 2026-10-04. The 21.3 GB weight file
// of Qwen3.6-35B-A3B climbed to 13 666 174 991 bytes and then stopped dead, three
// separate times. Every time: process alive, sockets silent, marker untouched, and
// not one line in the log. ActivityManager said why:
//
//   curProcState=15   cached=true   Proc #4: cch  +20 b/ /LAST
//   mScreenOn=true  mCharging=true  mState=ACTIVE        (not doze, not idle)
//
// The resume runs in the service process, whose only lifeline is the app's binding.
// The moment the app is not in front, that process goes CACHED, and Android's
// freezer suspends its threads. A frozen thread cannot return from a socket read -
// and cannot run the CancellationTokenSource.CancelAfter timer that the stall guard
// depends on either. That is why the guard never fired: the code that was supposed
// to notice the stall was itself frozen.
//
// A multi-gigabyte download needs the process held up for the duration, which on
// Android means a foreground service. This is it, and it does nothing else.
//
// WHY IT IS ITS OWN SERVICE AND NOT A FLAG ON CircleNeuronService. That service
// claims TypeMicrophone ALONE while listening, deliberately: from Android 14 the
// combination with dataSync is what made it fail to go foreground at all, and
// unpicking that cost a day. Adding dataSync back for the sake of downloads would
// reintroduce exactly that. A separate service claims dataSync alone, lives only
// while bytes are moving, and cannot affect the resident one.
//
// AND IT MUST SURVIVE BEING REFUSED. dataSync is the one foreground type Android 14+
// puts on a daily time budget, and a spent budget means startForeground THROWS and
// the service never starts - already hit on this device. So going foreground is
// attempted and not required: refused, it carries on unprotected, which is exactly
// what happened before this existed. Worse than foreground, better than nothing,
// and the bytes are resumable either way.

using Android.App;
using Android.Content;
using Android.OS;
using CircleAI.Inference;


namespace CircleAI.Device;


[Service(
    Name                  = "ai.circle.ModelFetchService",
    Exported              = false,
    ForegroundServiceType = global::Android.Content.PM.ForegroundService.TypeDataSync)]
public sealed class ModelFetchService : Service
{
    private const string LogTag      = "CircleAI.Fetch";
    private const string ChannelId   = "circleai.fetch";
    private const string ChannelName = "Setting up";
    private const int    NotifyId    = 0x0C1F;

    /// <summary>Where the models live. Set before <see cref="Start"/>.</summary>
    public static string? StorageDirectory { get; set; }

    /// <summary>
    /// This device's catalogue verdicts, read when a plan is made - so the fetch plans with the
    /// owner's refusals and this phone's verdicts, as setup does (OPEN-GAPS A′8). Set at start-up.
    /// </summary>
    public static Func<CircleAI.Core.Models.IModelCatalog?>? Catalogue { get; set; }

    // The plan setup would make here, refusals and verdicts included: one rule for both.
    private static IEnumerable<(string Name, long Bytes)> Owed(Core.Models.ModelRegistryService registry, BundleModelLoader loader) =>
        OwedSteps(registry, loader).Select(s => (Name: s.Model.Name, Bytes: s.Model.TotalBytes));

    private static IReadOnlyList<CircleAI.Assistant.SetupStep> OwedSteps(Core.Models.ModelRegistryService registry, BundleModelLoader loader) =>
        CircleAI.Assistant.Device.DeviceSetup.PlanHere(registry, loader, Catalogue?.Invoke(), language: null);

    // WHAT THE PERSON SWITCHED OFF, AND WHAT THIS PHONE REFUSED - for the resume and the upgrade as
    // well as the plan (Step 4: every background fetcher passes the declined list).
    private static Func<string, bool> Declined() =>
        CircleAI.Assistant.Device.DeviceSetup.NotOfferedHere(Catalogue?.Invoke());

    private static readonly object Gate = new();
    private static bool _busy;

    /// <summary>True while bytes are moving.</summary>
    /// <remarks>
    /// Read by the hourly review, which has no reason to walk the model store to work
    /// out that a fetch already in flight is fetching.
    /// </remarks>
    public static bool Fetching
    {
        get { lock (Gate) return _busy; }
    }

    private CancellationTokenSource? _cancel;

    /// <summary>
    /// Start fetching, if anything is unfinished and nothing is already fetching.
    /// </summary>
    /// <remarks>
    /// THE CHECK HAPPENS BEFORE THE NOTIFICATION, so a device with nothing owing
    /// never shows one. A person whose models are all down should see no sign this
    /// exists - the notification is the disclosure for work actually being done, and
    /// a permanent one for no work is the kind of thing people turn off.
    /// </remarks>
    public static void StartIfAnythingIsOwed(Context context, BundleModelLoader loader)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(loader);

        // OWED NOW MEANS "MISSING", NOT ONLY "HALF DOWN". Unfinished() reads
        // loader.InstalledIds(), which lists folders that EXIST - so a phone with
        // nothing downloaded has no ids, owes nothing, and never starts. That is
        // exactly the P30 on 2026-10-09: "setup: no engine components on this
        // device", four abilities reading "Nothing for this yet", and a fetch
        // service that correctly concluded there was nothing to resume.
        //
        // The check stays BEFORE the notification, which is the part of the
        // original rule still worth keeping: a device with everything down shows
        // no sign this exists.
        if (ModelSetup.Unfinished(loader, declined: Declined()).Count > 0) { Launch(context); return; }

        // Nothing partial. Ask whether anything is missing entirely - the
        // first-run plan, the same one the setup screen would have shown.
        try
        {
            var registry = new Core.Models.ModelRegistryService();
            var plan = Owed(registry, loader);

            if (ModelSetup.NotStarted(loader, plan).Count == 0)
            {
                // NOTHING OWED, AND A STEP UP MAY STILL BE DUE (2026-11-14). The upgrade is decided inside the fetch, so a
                // phone that owed nothing never asked it: the P30, answering with the 2B, never fetched the 4B the climb
                // names (ModelChoice.NextStep). It is asked here, and the fetch starts only when the step can be fetched
                // now - on Wi-Fi, on charge - so a phone with nothing it can do now still shows nothing.
                var step = NextUpgrade(registry, loader);
                if (step.Fetch is not { } next) return;
                if (WaitsFor(context) is { } wanting)
                {
                    global::Android.Util.Log.Info(LogTag, $"upgrade: {next.Name} waits for {wanting}");
                    AskAgainSoon(context);
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            // Could not tell. Do NOT start on a guess: this spends somebody's
            // data, and the one thing worse than a missed fetch is an unasked-for
            // one begun because a plan would not compute.
            global::Android.Util.Log.Warn(LogTag, "cannot tell what is missing, not starting: " + ex.Message);
            return;
        }

        Launch(context);
    }

    /// <summary>
    /// Stop fetching now, because the person said so. What already arrived is kept - the downloader
    /// keeps a stopped file and its marker - and the next start carries on from it.
    /// </summary>
    /// <remarks>
    /// NOTHING HERE STARTS IT AGAIN (2026-12-12). The same things that always started it still do -
    /// the next launch, the hourly review, an ability switched on - and the setup screen says so,
    /// rather than promising a stop that lasts for ever.
    /// </remarks>
    public static void Stop(Context context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var app = context.ApplicationContext ?? context;
        try
        {
            if (app.StopService(new Intent(app, typeof(ModelFetchService))))
            {
                global::Android.Util.Log.Info(LogTag, "stopped by the person; the bytes already here are kept");

                // SAID, because the run's own ending says nothing when it was cancelled, and the
                // readiness would otherwise go on reading "Setting up." about a fetch that stopped.
                Report(CircleAI.Assistant.Lifecycle.BrainPhase.Paused, CircleAI.Assistant.Lifecycle.PauseReason.None,
                       "Stopped. What already arrived is kept, and it carries on later.");
            }
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn(LogTag, "could not stop: " + ex.Message);
        }
    }

    /// <summary>Starts the foreground fetch service.</summary>
    private static void Launch(Context context)
    {

        lock (Gate) { if (_busy) return; }

        var app = context.ApplicationContext ?? context;
        var intent = new Intent(app, typeof(ModelFetchService));
        try
        {
            if (Build.VERSION.SdkInt >= BuildVersionCodes.O) app.StartForegroundService(intent);
            else                                            app.StartService(intent);
        }
        catch (Exception ex)
        {
            // A background start can be refused outright. The resume still happens
            // on the next launch; it is only unprotected until then.
            global::Android.Util.Log.Warn(LogTag, "could not start: " + ex.Message);
        }
    }

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        lock (Gate)
        {
            // STICKY HERE TOO, AND THIS IS NOT COSMETIC. Android keeps the LAST
            // value OnStartCommand returned as the service's restart mode, so an
            // ordinary "already fetching, ignore this one" return of NotSticky
            // would quietly cancel the Sticky set by the start that is actually
            // downloading - and the kill it is meant to survive would then end
            // the download for good. The bug would only ever show up on a phone
            // that got a second start AND was later killed, which is the P30.
            if (_busy) return StartCommandResult.Sticky;
            _busy = true;
        }

        // ATTEMPTED, NOT REQUIRED. See the header: dataSync is budgeted, and a spent
        // budget throws here. Without the foreground state the process is freezable
        // again - which is the bug - but the alternative is not downloading at all.
        var protectedRun = GoForeground("Setting up Circle AI…");
        if (!protectedRun)
            global::Android.Util.Log.Warn(LogTag,
                "running without foreground protection; Android may freeze this mid-download");
        Report(CircleAI.Assistant.Lifecycle.BrainPhase.Loading, CircleAI.Assistant.Lifecycle.PauseReason.None, "Setting up.");

        _cancel = new CancellationTokenSource();
        var ct = _cancel.Token;
        var root = StorageDirectory;

        _ = Task.Run(async () =>
        {
            try
            {
                if (string.IsNullOrWhiteSpace(root))
                {
                    global::Android.Util.Log.Warn(LogTag, "no storage directory; nothing to do");
                    return;
                }

                // HOUSEKEEPING BEFORE PULLING MODELS, on every run of this - including the
                // restart Android makes of this sticky service in a new process, which
                // nothing else gates.
                await ModelSetup.WaitForHousekeepingAsync(CircleNeuronService.HousekeepingDone, Say, ct).ConfigureAwait(false);

                var registry = new Core.Models.ModelRegistryService();
                using var loader = new BundleModelLoader(root, registry);

                // FINISH WHAT IS HALF DOWN FIRST. Bytes already on disk are the
                // nearest thing to a completed promise, and leaving them to start
                // something new is how a device ends up with six half-models.
                // THE "A MODEL LANDED" HOOK IS NOT PASSED HERE ANY MORE, and that is
                // the fix rather than a loss. It used to be handed to these two loops,
                // which are this service's - and the repo has three other pull paths:
                // setup started from the app, the abilities row's Turn on, and anything
                // that calls the loader directly. A wake bundle landed by one of those
                // started nothing. BundleModelLoader.ModelLanded is raised by every
                // download in the process, and ServiceApplication subscribes to it
                // once; see the remark on that event.
                await ModelSetup.ResumeUnfinishedAsync(loader, Say, ct, declined: Declined()).ConfigureAwait(false);

                // THEN START WHAT WAS NEVER STARTED - the change the owner asked
                // for on 2026-10-09. Every ability is meant to be on from first
                // run, and one reading "Nothing for this yet" until somebody finds
                // the Start button is not on by anything.
                //
                // The plan is the same one the setup screen shows, computed the
                // same way, so this fetches exactly what that screen would have
                // offered - including the fit rules that keep a 22.8 GB model off
                // a phone that cannot hold it. What is gone is the tap, not the
                // judgement.
                //
                // Smallest first inside FetchNotStartedAsync, so the wake word, a
                // voice and the ears land in the first few minutes and the phone
                // can hear its name long before the 2.8 GB brain arrives.
                try
                {
                    var steps = OwedSteps(registry, loader);

                    // EVERY ITEM ON THE SETUP BOARD IN ITS OWN WORDS, BEFORE THE FIRST BYTE (Step 4),
                    // and THE BRAIN FIRST: smallest-first alone put a 429 MB brain behind every voice
                    // smaller than it, and the person waited for all of them before it could answer.
                    foreach (var step in steps)
                        SetupBoard.Queue(step.Model.Name, step.Title, step.Model.TotalBytes);
                    var brainFirst = CircleAI.Assistant.FirstRun.FirstBrain(steps);

                    await ModelSetup.FetchNotStartedAsync(
                        loader, steps.Select(s => (Name: s.Model.Name, Bytes: s.Model.TotalBytes)), Say, ct,
                        brainFirst: brainFirst).ConfigureAwait(false);
                }
                catch (System.OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    // A plan that cannot be computed must not lose the resume above.
                    global::Android.Util.Log.Warn(LogTag, "first-run plan failed: " + ex.Message);
                }

                // AND THEN A BETTER BRAIN, IF THERE IS ONE - ON WI-FI, ON CHARGE. The
                // first-run plan counts the brain done once any Qwen3.5 is here, so a
                // phone that could hold a better one never fetched it. This is the
                // improvement path: one candidate at a time, never on mobile data or
                // battery, and the brain that works keeps answering until the new one
                // has passed its validation in the supervisor.
                //
                // ONE STEP UP, AFTER A SUCCESS, AND WHAT WAS DECIDED IS SAID EACH TIME (ModelChoice.NextStep):
                // which brain answers, which is the next step, and - where the climb ends - why, with what the
                // flash measured beside it. Those lines, phone by phone, are the limit pattern.
                try
                {
                    var step = NextUpgrade(registry, loader);
                    global::Android.Util.Log.Info(LogTag, "upgrade: " + step.Said);
                    if (step.Fetch is { } candidate)
                    {
                        if (Unmetered() && Charging())
                        {
                            global::Android.Util.Log.Info(LogTag, $"upgrade: fetching {candidate.Name} on Wi-Fi while charging");
                            await ModelSetup.FetchNotStartedAsync(
                                loader, new[] { (candidate.Name, candidate.TotalBytes) }, Say, ct).ConfigureAwait(false);
                        }
                        else global::Android.Util.Log.Info(LogTag, $"upgrade: {candidate.Name} waits for {WaitsFor(this)}");
                    }
                }
                catch (System.OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    global::Android.Util.Log.Warn(LogTag, "upgrade check failed: " + ex.Message);
                }
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Warn(LogTag, "fetch failed: " + ex.Message);
            }
            finally
            {
                lock (Gate) _busy = false;
                if (!ct.IsCancellationRequested)
                    Report(CircleAI.Assistant.Lifecycle.BrainPhase.Ready, CircleAI.Assistant.Lifecycle.PauseReason.None, "Nothing left to fetch.");
                try { StopForeground(StopForegroundFlags.Remove); } catch { }
                try { StopSelf(); } catch { }

                // A MODEL THAT ARRIVED IS NEWS FOR A BRAIN THAT HAD NONE: questions
                // waiting for setup are woken by the brain's own next attempt.
                if (CircleNeuronService.Brain is { } brain)
                    _ = brain.EnsureReadyAsync(CancellationToken.None).ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }
        }, ct);

        // STICKY, AS OF 2026-10-09, AND THE OLD REASONING WAS WRONG.
        //
        // It used to say: "NOT sticky: a restart with a null intent would start a
        // second fetch, and two gigabyte downloads at once is the state this whole
        // effort exists to clear rather than create. The next app launch starts it
        // again."
        //
        // The second-fetch fear does not survive reading the top of this method.
        // A redelivery arrives as a fresh OnStartCommand, which takes the Gate and
        // returns immediately if _busy - and after a process KILL the static is
        // gone with the process, so there is nothing to double up with. The intent
        // is never read here, so a null one changes nothing.
        //
        // What the old comment got wrong was the other half. "The next app launch
        // starts it again" puts a multi-gigabyte download behind a person
        // remembering to open the app. This phone is a P30 where iAware kills
        // FOREGROUND services - measured, adj 100 on a service running at
        // adj:-10000 - and where the swap runs out. So the case this must survive
        // is precisely the one NotSticky refused to: killed at 60% of a 2.8 GB
        // brain, with nobody opening anything for a day.
        //
        // The honest cost: after a kill on a phone that owes nothing, Android
        // restarts this, it goes foreground, the loop finds nothing and stops - a
        // notification visible for under a second. That is a far smaller price
        // than a download that only resumes when somebody happens to launch the
        // app, and the bytes already on disk are what make the resume cheap.
        return StartCommandResult.Sticky;
    }

    public override void OnDestroy()
    {
        try { _cancel?.Cancel(); } catch { }
        _cancel?.Dispose();
        _cancel = null;
        lock (Gate) _busy = false;
        base.OnDestroy();
    }

    /// <summary>
    /// What the upgrade does next on this phone: the brain one step above the last success here, when the
    /// flash has room for it and its index - or why nothing is fetched. Decided in the library
    /// (ModelChoice.NextStep), where it is a test.
    /// </summary>
    internal static UpgradeStep NextUpgrade(Core.Models.ModelRegistryService registry, BundleModelLoader loader)
    {
        var probe = CircleAI.Core.DeviceProbe.Snapshot();
        var catalogue = CircleNeuronService.Catalogue;

        // NOT ONE THE PERSON SWITCHED OFF, AND NOT A DRAFTER (Step 4): the upgrade path is a
        // background fetcher too, and a drafter is fetched for its brain, never as one.
        //
        // NO BRAIN IS REFUSED ANY MORE (the owner, 2026-11-15: "no models should be blocked"): a crash
        // is counted and paces the next try (CrashVerdict), every start lifts a refusal an earlier build
        // wrote, and a brain whose index failed its check is tried again listing more of its neurons
        // (BrainInWaiting.StepOf). SAVE ONE (2026-12-22, "Yes, remove it"): a brain that never finishes
        // loading here is refused (CrashVerdict.RecordNeverLoads), and the declined list leaves it out of
        // the climb - fetched again, it would never load and be removed again.
        var declined = Declined();
        var chat = registry.AllModels
            .Where(e => e.Modality == CircleAI.Core.ModelModality.Chat && !e.Retired
                        && !BrainCompanions.IsCompanion(e) && !declined(e.Name))
            .ToList();

        // HOW EACH BRAIN'S STEP HAS GONE HERE (BrainInWaiting.StepOf): whether it is on the phone, has
        // loaded, how far its index has got, whether anything is left to try of it, and whether it has
        // answered. And what the flash measured, to say beside the result. No speed gate (the owner, 2026-11-04).
        return ModelChoice.NextStep(chat, name => loader.ModelPresent(name), probe,
            entry => BrainInWaiting.StepOf(entry, probe, loader.ModelPresent(entry.Name),
                proven: catalogue?.Assessment(entry.Name)?.Proven == true,
                index: BrainInWaiting.IndexOf(entry),
                measuredSpeed: BrainSpeed.MeasuredOf(entry.Name)),
            flash: BrainInWaiting.FlashOf());
    }

    private bool Unmetered() => UnmeteredNow(this);

    private bool Charging() => ChargingNow(this);

    // What a download waits for, in words; null when it waits for nothing. Said in the log, so a wait is never a guess:
    // on the P30 on 2026-11-14 "waits for Wi-Fi and a charger" was said of a phone on unmetered Wi-Fi and USB power, and
    // could not say which of the two it was.
    private static string? WaitsFor(Context context)
    {
        var network = NetworkWait(context);
        var power = ChargingNow(context) ? null : "a charger";
        return network is null ? power : power is null ? network : network + ", and " + power;
    }

    // What the network is short of for a download, in words; null when it is one that costs nothing by the byte.
    private static string? NetworkWait(Context context)
    {
        try
        {
            if (context.GetSystemService(ConnectivityService) is not global::Android.Net.ConnectivityManager cm)
                return "a network: the phone does not say which it has";
            if (cm.ActiveNetwork is not { } active) return "a network this app may use: Android gives it none yet";
            var unmetered = cm.GetNetworkCapabilities(active)?.HasCapability(global::Android.Net.NetCapability.NotMetered) == true
                            || !cm.IsActiveNetworkMetered;
            return unmetered ? null : "a network that costs nothing by the byte";
        }
        catch (Exception ex)
        {
            return "a network: " + ex.GetType().Name;
        }
    }

    // On a network that costs nothing by the byte. Asked by the service, and before it is started, of any context.
    private static bool UnmeteredNow(Context context) => NetworkWait(context) is null;

    // A STEP UP THAT WAITS IS ASKED AGAIN TWO MINUTES LATER, ONCE A PROCESS (2026-11-14). On the P30 the service, just
    // started, saw no network it could use while the phone sat on unmetered Wi-Fi, and a minute later Android was
    // letting it on ("fg svc", ALLOW_ALL). The hourly review asks again as well; this does not wait the hour for it.
    private static int _askedAgain;

    private static void AskAgainSoon(Context context)
    {
        if (Interlocked.Exchange(ref _askedAgain, 1) != 0) return;
        var app = context.ApplicationContext ?? context;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromMinutes(2)).ConfigureAwait(false);
                if (StorageDirectory is not { Length: > 0 } root) return;
                using var registry = new Core.Models.ModelRegistryService();
                using var loader = new BundleModelLoader(root, registry);
                global::Android.Util.Log.Info(LogTag, "upgrade: asking again");
                StartIfAnythingIsOwed(app, loader);
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Warn(LogTag, "upgrade: asking again failed: " + ex.Message);
            }
        });
    }

    // On a charger of any kind: the battery says it is charging, or that something is plugged in - USB power that holds
    // the level counts ("not charging", plugged in by USB, is what the P30 reports on its cable).
    private static bool ChargingNow(Context context)
    {
        try
        {
            if ((context.GetSystemService(BatteryService) as BatteryManager)?.IsCharging == true) return true;
            var battery = context.RegisterReceiver(null, new IntentFilter(Intent.ActionBatteryChanged));
            return (battery?.GetIntExtra(BatteryManager.ExtraPlugged, 0) ?? 0) != 0;
        }
        catch { return false; }
    }

    /// <summary>Android's daily time budget for this kind of work ran out (Android 15+).</summary>
    /// <remarks>
    /// PAUSED, NOT FAILED, AND THE BYTES STAY. dataSync is the foreground type Android
    /// 15 budgets per day; when it runs out the system calls this and expects the
    /// service gone within seconds, or it is the app that pays. The download stops,
    /// the partial file and its marker are kept (the downloader no longer deletes them
    /// on cancellation), and the next permitted start resumes from them.
    /// </remarks>
    public override void OnTimeout(int startId, global::Android.Content.PM.ForegroundService fgsType)
    {
        global::Android.Util.Log.Warn(LogTag, "Android's time limit for downloads ran out; pausing, the bytes are kept");
        Report(CircleAI.Assistant.Lifecycle.BrainPhase.Paused, CircleAI.Assistant.Lifecycle.PauseReason.AndroidTimeLimit,
               "Paused by the phone's time limit; it carries on later.");
        try { _cancel?.Cancel(); } catch { }
        try { StopForeground(StopForegroundFlags.Remove); } catch { }
        StopSelf();
    }

    private static void Report(CircleAI.Assistant.Lifecycle.BrainPhase phase, CircleAI.Assistant.Lifecycle.PauseReason pause, string detail)
    {
        try
        {
            CircleNeuronService.Readiness?.Report(new CircleAI.Assistant.Lifecycle.ComponentState(
                CircleAI.Assistant.Lifecycle.ReadinessComponents.Fetch, phase, CircleAI.Assistant.Lifecycle.LoadStep.None,
                pause == CircleAI.Assistant.Lifecycle.PauseReason.AndroidTimeLimit ? CircleAI.Assistant.Lifecycle.FailureKind.AndroidTimeout : null,
                pause, detail, null, DateTimeOffset.UtcNow));
        }
        catch { /* readiness is a report, never a reason to stop downloading */ }
    }

    /// <summary>Report a line to the log AND to the shade, which is the honest surface.</summary>
    private void Say(string line)
    {
        global::Android.Util.Log.Info(LogTag, line);

        // "carrying on with X: 1234 of 5678 bytes already here" is the log's phrasing,
        // not a person's. The shade gets the short version.
        if (line.StartsWith("carrying on with ", StringComparison.Ordinal))
        {
            var rest = line["carrying on with ".Length..];
            var name = rest.Split(':')[0];
            Notify($"Setting up {name}…");
        }
        else if (line.StartsWith("finished ", StringComparison.Ordinal))
        {
            Notify("Finishing up…");
        }
    }

    private bool GoForeground(string text)
    {
        try
        {
            EnsureChannel();
            if (Build.VERSION.SdkInt >= BuildVersionCodes.Q)
                StartForeground(NotifyId, Build_(text),
                    global::Android.Content.PM.ForegroundService.TypeDataSync);
            else
                StartForeground(NotifyId, Build_(text));
            return true;
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn(LogTag, "startForeground refused: " + ex.Message);
            return false;
        }
    }

    private void Notify(string text)
    {
        try
        {
            if (GetSystemService(NotificationService) is NotificationManager nm)
                nm.Notify(NotifyId, Build_(text));
        }
        catch { /* the shade is a courtesy */ }
    }

    private Notification Build_(string text) =>
        new Notification.Builder(this, ChannelId)
            .SetContentTitle("Circle AI")
            .SetContentText(text)
            .SetSmallIcon(global::Android.Resource.Drawable.StatSysDownload)
            .SetOngoing(true)
            .SetOnlyAlertOnce(true)
            .Build();

    private void EnsureChannel()
    {
        if (Build.VERSION.SdkInt < BuildVersionCodes.O) return;
        if (GetSystemService(NotificationService) is not NotificationManager nm) return;
        if (nm.GetNotificationChannel(ChannelId) is not null) return;

        // Low importance: this is the disclosure for a download, not news.
        nm.CreateNotificationChannel(
            new NotificationChannel(ChannelId, ChannelName, NotificationImportance.Low)
            {
                Description = "Shown while Circle AI finishes downloading a model.",
            });
    }
}
