using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using CircleAI.Assistant.Device;

namespace CircleAI.Samples.App;

/// <summary>The Android entry activity.</summary>
/// <remarks>
/// ConfigChanges are listed so a rotation, a font-size change or a keyboard
/// appearing does not tear the activity down and reload the web view - which
/// would drop whatever the person was doing and re-run the splash.
/// </remarks>
[Activity(
    Theme = "@style/Maui.SplashTheme",
    MainLauncher = true,
    LaunchMode = LaunchMode.SingleTop,
    ConfigurationChanges = ConfigChanges.ScreenSize
                         | ConfigChanges.Orientation
                         | ConfigChanges.UiMode
                         | ConfigChanges.ScreenLayout
                         | ConfigChanges.SmallestScreenSize
                         | ConfigChanges.Density)]
//
// THE SHARE SHEET. Without this filter Circle AI does not appear when somebody
// shares text from WhatsApp - and "Aim at a job" opens by telling them to do
// exactly that. The native head has carried the same filter on JobSpecActivity
// since it was written, with the reason in its own comment: a forwarded advert
// is the common case and "must not require any typing". Retyping an advert on a
// phone keyboard is how somebody decides not to bother.
//
// SingleTop above is what makes the second half work: an app already open gets
// OnNewIntent rather than a fresh activity, so a share arriving mid-session
// lands in the same session instead of restarting it.
//
[IntentFilter(
    new[] { Intent.ActionSend },
    Categories = new[] { Intent.CategoryDefault },
    DataMimeType = "text/plain")]
public class MainActivity : MauiAppCompatActivity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        Park(Intent);

        // THE MEMORY PROBE RAN HERE AND HAS MOVED TO THE SERVICE. It opened a real
        // store, checked whether FTS5 was actually compiled in, recorded, recalled,
        // rebuilt the index from the log and timed each part - a diagnostic of
        // CircleAI.Memory, which is now the service's. Running it here would have
        // meant this app referencing the memory library, and behind it Embeddings
        // and the inference engine, to test a store it does not own.
        // `adb logcat -s CircleMemory` on the CircleAI process.
    }

    /// <summary>
    /// The app came back to the front, so anything that read the device once is
    /// now possibly wrong.
    /// </summary>
    /// <remarks>
    /// THIS ACTIVITY HAD NO LIFECYCLE HOOK AT ALL - OnCreate and OnNewIntent and
    /// nothing else - so a page that computed readiness in OnInitializedAsync
    /// kept that answer forever. Grant the microphone from the bar and come back
    /// and the headline still says it needs granting; finish a download in
    /// Settings and Home still says "Let's set it up".
    ///
    /// The other head re-ran its readiness check on every OnResume and again
    /// after a permission result, and said so in its own comment: without it
    /// "the person granted permission and then had to work out for themselves
    /// that the screen would only change if they left it and came back".
    /// </remarks>
    /// <summary>The app went off screen.</summary>
    /// <remarks>
    /// THE MICROPHONE IS THE WHOLE REASON. On a phone whose vendor kills the
    /// foreground service the wake word falls back to a loop that runs in this
    /// process, and a loop nobody stops is a microphone left open behind the
    /// next app somebody opens.
    /// </remarks>
    protected override void OnPause()
    {
        _front = false;
        base.OnPause();
        CircleAI.Assistant.AppLifecycle.RaisePaused();
    }

    protected override void OnResume()
    {
        _front = true;
        base.OnResume();
        CircleAI.Assistant.AppLifecycle.RaiseResumed();
        SubscribeToWithheld();

        // THE LOCK CLOSING COMES BACK THROUGH HERE TOO, AND THAT IS NOT SOMEBODY OPENING THE APP (2026-12-16).
        // On Android 10 the phone's own lock is a screen in front of this one, so turning it down resumed this
        // activity a tenth of a second later - and this raised it again. On the P30 Back did nothing, however
        // often it was pressed: the only way out was the Home button. Turned down, the app stays shut and is
        // left, as any locked app is, and it asks again when it is next opened. Somebody who has already been
        // let in is not put out: they stay where they were, and their answers stay held until they pass it.
        // From Android 11 the lock is drawn over this screen, and closing it does not come through here.
        if (TurnedDownJustNow())
        {
            if (System.Threading.Volatile.Read(ref _letIn) == 0) MoveTaskToBack(true);
            return;
        }

        EnsureUnlocked();
    }

    // ── THE PERSON-AT-THE-DEVICE-LOCK GATE, THE APP HEAD'S SIDE ────────────────
    //
    // The service holds the brain's ANSWERS back until the person has proved it is
    // them at the phone's own lock (PersonGate). A background service cannot raise
    // that sheet, so the proving happens HERE, in a foreground Activity, and the
    // success is sent to the service (LinkVerb.Unlock). Once per process: a fresh
    // launch re-asks, a rotation or a return from the background does not.
    //
    // FIRST PARTY HAS NO CONSENT SCREEN, WHICH IS THE HOLE THIS CLOSES. Our own app is
    // approved by signing key with no sheet (LinkConsentActivity is for third parties),
    // so until now the person was never asked at all. An unsecured phone is left to the
    // service's own "set a screen lock" answer — there is nothing to prompt for, and
    // setup, the index build and every status poll are not egress and never wait on it.
    private static int _unlocked;     // 1 once the person has passed the lock this process
    private static int _letIn;        // the same, and it stays 1 when the service wants them again
    private volatile bool _asking;    // a sheet is up on this Activity right now
    private volatile bool _front;     // this screen is the one in front
    private long _turnedDownAt = -1;  // when the last sheet was turned down, in SystemClock.ElapsedRealtime

    /// <summary>Whether this resume is the lock closing after it was turned down, rather than somebody opening the app.</summary>
    /// <remarks>
    /// Asked once for each time it was turned down, and only for two seconds after: the P30 resumes
    /// within a tenth of one, and a person who comes back later is asked again.
    /// </remarks>
    private bool TurnedDownJustNow()
    {
        var at = System.Threading.Interlocked.Exchange(ref _turnedDownAt, -1);
        return at >= 0 && SystemClock.ElapsedRealtime() - at < 2000;
    }

    /// <summary>Whether the lock's sheet is up, so that nothing else asks over it.</summary>
    internal static bool AskingForTheLock { get; private set; }

    private void EnsureUnlocked()
    {
        if (System.Threading.Volatile.Read(ref _unlocked) == 1 || _asking) return;

        // ONLY FROM THE FRONT (2026-12-17). Android refuses the sheet to an app that is not on the screen, at once, and in the
        // same words as for somebody who turns it down. On AngelDust an answer was held while Android's installer was in front:
        // the lock was "turned down" in a tenth of a second by nobody, the person came back from installing the service 0.4 s
        // later, and this app took itself away. Asked for from behind, it waits: the latch is open, and the next resume asks.
        if (!_front) return;

        var keyguard = GetSystemService(KeyguardService) as Android.App.KeyguardManager;
        if (keyguard?.IsDeviceSecure != true) return;                        // no lock: the service says what to do
        if (!CircleAI.Client.CircleAiLinkClient.IsInstalled(this)) return;   // nothing to unlock yet

        _asking = AskingForTheLock = true;
        _ = UnlockAsync();
    }

    private async System.Threading.Tasks.Task UnlockAsync()
    {
        try
        {
            using var client = await CircleAI.Client.CircleAiLinkClient.ConnectAsync(this).ConfigureAwait(false);
            if (client is null) return;

            // THE SHEET IS RAISED ON THE MAIN THREAD, as LinkConsentActivity raises it.
            var outcome = await Microsoft.Maui.ApplicationModel.MainThread.InvokeOnMainThreadAsync(() =>
                new CircleAI.Device.AndroidAuthChallenge(() => this).ChallengeAsync(
                    CircleAI.Aether.AuthChallengeReason.OsLevelToggle,
                    CircleAI.Aether.AuthMethod.BiometricAndDeviceAdmin,
                    "Unlock Circle AI",
                    System.Threading.CancellationToken.None)).ConfigureAwait(false);

            if (!outcome.Succeeded)
            {
                // ONLY WHERE CLOSING THE LOCK RESUMES THIS SCREEN, which is Android 10 (see OnResume). From Android 11 a resume
                // after it is somebody coming back, and what took the lock down - another question over it - was not their no.
                if (!OperatingSystem.IsAndroidVersionAtLeast(30))
                    System.Threading.Interlocked.Exchange(ref _turnedDownAt, SystemClock.ElapsedRealtime());
                Android.Util.Log.Info("CircleAI.Lock",
                    "device-lock challenge not passed: " + (outcome.FailureReason ?? "declined"));
                return;
            }

            var reply = await client.UnlockAsync().ConfigureAwait(false);
            if (reply.Ok)
            {
                System.Threading.Volatile.Write(ref _unlocked, 1);
                System.Threading.Volatile.Write(ref _letIn, 1);
                Android.Util.Log.Info("CircleAI.Lock",
                    "the person passed the device lock; the brain's answers are open this session");
            }
            else
            {
                Android.Util.Log.Warn("CircleAI.Lock", "unlock not accepted by the service: " + (reply.Error ?? "unknown"));
            }
        }
        catch (System.Exception ex)
        {
            Android.Util.Log.Warn("CircleAI.Lock", "device-lock challenge failed: " + ex.GetType().Name);
        }
        finally
        {
            _asking = AskingForTheLock = false;
        }
    }

    // ── RAISE THE SHEET WHEN AN ANSWER IS HELD, not only on a fresh launch ──────
    //
    // EnsureUnlocked fires once per process on resume. But the service can re-lock
    // while this app stays open and still believes it is unlocked - it restarts, or a
    // scheduled re-validation runs - so a question comes back "confirm it's you" and the
    // once-per-process latch means nothing asks. That is the dead end a person hits.
    // LinkedBrain raises AnswerWithheld with the typed reason the moment the service holds
    // an answer; we clear the latch and raise the device-lock sheet IN PLACE. A phone with
    // no lock at all has nothing to prompt for - the service's "set a screen lock" answer
    // is already on screen - so only NeedsUnlock acts here.
    private CircleAI.Client.LinkedBrain? _brain;

    private void SubscribeToWithheld()
    {
        if (_brain is not null) return;   // once; the brain is a singleton (MauiProgram)
        _brain = Microsoft.Maui.IPlatformApplication.Current?.Services?
            .GetService(typeof(CircleAI.Assistant.IBrain)) as CircleAI.Client.LinkedBrain;
        if (_brain is not null) _brain.AnswerWithheld += OnAnswerWithheld;
    }

    private void OnAnswerWithheld(CircleAI.Linking.EgressDenial denial)
    {
        if (denial != CircleAI.Linking.EgressDenial.NeedsUnlock) return;
        System.Threading.Volatile.Write(ref _unlocked, 0);   // the latch is stale: the service wants the person again
        Microsoft.Maui.ApplicationModel.MainThread.BeginInvokeOnMainThread(EnsureUnlocked);
    }

    protected override void OnDestroy()
    {
        if (_brain is not null) { _brain.AnswerWithheld -= OnAnswerWithheld; _brain = null; }
        base.OnDestroy();
    }

    /// <summary>
    /// The OS is short of memory and would rather this process gave some back.
    /// </summary>
    /// <remarks>
    /// THE MODELS ARE NOT IN THIS PROCESS, SO THIS DOES NOT EVICT THEM. It used to
    /// log "evicting the specialist, keeping the generalist" and raise an event
    /// whose only listener, DeviceBrain, had moved to the service with the models -
    /// so it reported a brownout that never happened, every minute or two on the
    /// P30. The service answers its own memory pressure (AndroidMemoryPressure,
    /// registered in CircleNeuronService), where the megabytes are.
    ///
    /// What this process CAN give back is its own disposable cache, below, and any
    /// in-app listener is still told - and the log says how many there were.
    /// </remarks>
    public override void OnTrimMemory([Android.Runtime.GeneratedEnum] TrimMemory level)
    {
        base.OnTrimMemory(level);

        if (level is TrimMemory.RunningLow or TrimMemory.RunningCritical
                  or TrimMemory.Complete or TrimMemory.Background)
        {
            var told = CircleAI.Assistant.AppLifecycle.RaiseMemoryIsShort();
            Android.Util.Log.Info("CircleAI.Mem",
                $"OS memory pressure ({level}) - {told} in-app listener(s) told; " +
                "the models live in the service, which answers its own; shedding this app's cache");

            // AND SHED THE DISPOSABLE CACHE. The eviction above frees RAM; this
            // frees the regenerable scratch on disk - the same brownout, one tier
            // down, and free to rebuild. The worse the pressure, the more we let
            // go: a severe signal clears all of it, a milder one only what the
            // person's own keep/cap would (aged-out and over-cap). Never the models
            // or the person's memory - TrimCache and ReclaimCaches touch the cache
            // alone.
            var severe = level is TrimMemory.RunningCritical or TrimMemory.Complete;

            // Read the keep/cap on THIS (main) thread: the app store's single SQLite
            // connection is not safe to touch from the worker below while the UI may
            // be using it, so the values are in hand before the disk work goes
            // off-thread. Defaults stand if the store is not resolvable.
            var keep = CircleAI.Assistant.CacheEviction.KeepDefault;
            var cap = CircleAI.Assistant.CacheEviction.MaxCacheDefaultBytes;
            if (!severe)
            {
                var store = Microsoft.Maui.IPlatformApplication.Current?.Services?
                    .GetService(typeof(CircleAI.Assistant.Device.SqliteAppStore))
                    as CircleAI.Assistant.Device.SqliteAppStore;
                if (store is not null)
                    (keep, cap) = CircleAI.Assistant.Device.CachePolicySettings.Resolve(store);
            }

            // Off the main thread, because this callback runs on it and the work is
            // disk I/O.
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    // THIS APP'S CACHE DIRECTORY, not Circle AI's footprint. The old
                    // MemoryManager could also see downloaded models and the person's
                    // memory and was careful never to touch them; AppCache cannot
                    // reach either, which is the better version of that promise.
                    var freed = severe
                        ? CircleAI.Assistant.Device.AppCache.Empty()
                        : CircleAI.Assistant.Device.AppCache.Trim(cap, keep);
                    // The zero is said too: a tidy that reports nothing reads the
                    // same as a tidy that never ran.
                    Android.Util.Log.Info("CircleAI.Cache", freed > 0
                        ? $"pressure cache tidy ({level}): freed {CircleAI.Assistant.MemoryBudget.Human(freed)}"
                        : $"pressure cache tidy ({level}): nothing to free");
                }
                catch (System.Exception ex)
                {
                    Android.Util.Log.Warn("CircleAI.Cache", "pressure cache tidy failed: " + ex.Message);
                }
            });
        }
    }

    /// <summary>A share that arrived while the app was already open.</summary>
    /// <remarks>
    /// SetIntent as well as parking it: without that, Intent still returns the
    /// one this activity was created with, and the next thing to read it gets a
    /// stale advert.
    /// </remarks>
    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        if (intent is not null) Intent = intent;
        Park(intent);
    }

    /// <summary>
    /// Put shared text where the shared UI can reach it.
    /// </summary>
    /// <remarks>
    /// Parked rather than navigated to from here: routing belongs to the Blazor
    /// app, and an activity reaching into it would be a second router that can
    /// disagree with the first. MainLayout notices and goes.
    /// </remarks>
    static void Park(Intent? intent)
    {
        if (intent?.Action != Intent.ActionSend) return;
        if (intent.GetStringExtra(Intent.ExtraText) is { Length: > 0 } shared)
            AndroidShareTarget.Parked = shared;
    }
}
