// DeviceFacts.cs
//
// What this phone can do, answered once for every head.
//
// IT LIVED IN THE HYBRID APP'S Services FOLDER AND ONLY THE HYBRID COULD USE IT.
// The native head asked the same question and answered it itself, in
// AbilitiesActivity.Row and in three more places in HomeActivity, and the two
// answers differed in ways a person could see on one phone:
//
//   THE STATE WAS WRONG. Android printed "✓ On" whenever a model was on disk.
//   AbilityState.Ready exists precisely because that is a lie - Settings said
//   "Waking ✓ On" the moment the bundle finished downloading, while nothing was
//   listening. That was fixed here and never reached the native head.
//
//   IT COST NINE SECONDS A ROW. Android called loader.ModelExists, which proves
//   every byte by hashing the anchor file - 470 MB for chat, 9.4 s on the P30,
//   MEASURED - once per candidate, on a screen that only wanted to know whether
//   the model was there. ModelChoice.For was written to stop paying that and
//   says so in its own header.
//
//   IT LOOKED IN A DIFFERENT DIRECTORY. The native head built its model path
//   from SpecialFolder.ApplicationData; ModelStore and ModelPaths both use the
//   files directory itself. On Android the first is ".config" UNDERNEATH the
//   second - see ModelPaths, which found that by looking at a phone's disk after
//   a 523 MB model was downloaded twice - so the screen was reporting on a
//   directory the session does not read.
//
// One implementation, two heads. What a head still supplies is which screens it
// actually has, because a row that looks tappable and does nothing is worse than
// a plain one, and the two heads genuinely differ there.

using CircleAI.Core;
using CircleAI.Core.Models;
using CircleAI.Inference;

namespace CircleAI.Assistant.Device;

/// <inheritdoc />
public sealed class DeviceFacts : IDeviceFacts
{
    /// <summary>Whether the resident listener is actually holding the microphone.</summary>
    /// <remarks>
    /// Read from the service rather than taken as a constructor dependency: this
    /// is the same static IResidentAssistant.IsListening reports, and routing it
    /// through DI would give this screen a second path to one fact.
    /// </remarks>
    private static bool Listening
    {
        get
        {
            try { return CircleAI.Device.CircleNeuronService.IsListening; }
            catch { return false; }
        }
    }

    /// <summary>One thing the phone can do, in the words a person would use.</summary>
    /// <param name="Title">What it is. A verb, not a noun - "Talking", not "TTS".</param>
    /// <param name="Blurb">What it means for you, in one sentence.</param>
    /// <param name="Modality">Which models serve it.</param>
    /// <param name="Route">The screen that demonstrates it, by name.</param>
    /// <param name="NeedsNoModel">
    /// True for an ability that is arithmetic rather than a download.
    /// <para>
    /// WITHOUT THIS THE ROW IS UNREACHABLE. A row's state is driven by whether a
    /// MODEL is present, which is exactly right for Seeing and Listening and
    /// exactly wrong for Music, where the generator is managed code and there is
    /// nothing to install. The row rendered as unavailable, with no size, no
    /// button and no way in.
    /// </para>
    /// </param>
    private sealed record Ability(
        string Title,
        string Blurb,
        ModelModality Modality,
        string? Route = null,
        bool NeedsNoModel = false);

    /// <summary>The abilities, in the order the screen shows them.</summary>
    /// <remarks>
    /// COMPILED IN, NOT DISCOVERED. The list is fixed because an ability is code
    /// that runs, not a model that happens to be on disk - a build without the
    /// speech stack must not advertise waking however many wake models it finds.
    /// <para>
    /// MERGED FROM TWO LISTS. This head had five entries and the native head had
    /// eight, so one phone's Settings screen and its own abilities screen listed
    /// different products. Music, Translating and Finding were only ever on the
    /// native side; they are abilities of the assistant, not of a head.
    /// </para>
    /// </remarks>
    private static readonly Ability[] Catalogue =
    [
        // "{n}" is filled in at read time by Blurb below, NOT here: a static
        // field initialiser that reaches into another assembly's static makes
        // this whole type fail to initialise if that one is not ready, and a
        // type-initialiser failure takes every member with it. It did exactly
        // that - the abilities list came back empty and the settings screen went
        // blank behind it, with nothing in logcat, because managed logging does
        // not reach it.
        new("Talking",   "Reads things out loud, in {n}",               ModelModality.Tts),

        // LISTENING WAS A DOWNLOAD TO NOWHERE. Whisper has been catalogued and
        // fetchable for as long as this row has existed, and there was nothing
        // behind it.
        new("Listening", "Understands you when you speak",              ModelModality.Asr,
            Route: "transcribe"),

        new("Answering", "Answers questions and helps you write",       ModelModality.Chat),

        // SEEING WAS THE OTHER ONE. Two models catalogued with their hashes, the
        // bridge able to encode an image, RunImageTurnAsync complete - and the
        // list would cheerfully fetch 311 MB for an ability with no screen
        // behind it. The tick then said On for something a person could not do.
        new("Seeing",    "Looks at a photo and tells you what is in it", ModelModality.Vision,
            Route: "seeing"),

        // THE ONE THAT NEEDS NOTHING. Every other row waits on a download; this
        // is arithmetic, so it works on a phone with no network and nothing
        // installed - which is also why the row has no size beside it.
        new("Music",     "Makes a piece of music, with nothing installed", ModelModality.Music,
            Route: "music", NeedsNoModel: true),

        // TRANSLATION RIDES THE CHAT MODEL, so it is available exactly when
        // Answering is - there is no separate translation model to download.
        //
        // AND THIS IS WHY A ROW IS KEYED ON ITS TITLE, NOT ITS MODALITY. Two
        // abilities share ModelModality.Chat, so a modality-keyed route would
        // send "Answering" to the translate screen as well.
        new("Translating", "Carries what you say into another language", ModelModality.Chat,
            Route: "translate"),

        // SEARCH NEEDS NOTHING EITHER. Lexical ranking is arithmetic, and memory
        // searches itself - so this works on a phone with no model downloaded at
        // all, like Music. The semantic half waits on an embedding model nobody
        // has catalogued.
        new("Finding",   "Looks through what you said and what it wrote down", ModelModality.Chat,
            Route: "find", NeedsNoModel: true),

        // Listed now that both heads can actually wake. The rule stands: an
        // ability is code that runs, not a model left on disk - the chat-only
        // build advertised "Waking ✓ On" on a phone that could not wake at all.
        //
        // NO PHRASE NAMED HERE. This said 'Hears you say "Hey B"' whatever the
        // phone was set to, so a phone working in isiZulu told its owner to say
        // an English phrase - the same lie as the old wake-language setting, in a
        // different place. The phrase has exactly one home now, Settings >
        // Language > Waking, and it is the only screen that may name it.
        new("Waking",    "Hears you without being touched",             ModelModality.WakeWord,
            Route: "wake"),
    ];

    /// <summary>The abilities a head has no screen for.</summary>
    /// <remarks>
    /// A ROUTE IS ONLY OFFERED BY A HEAD THAT HAS THE SCREEN. AbilityRow.TryRoute
    /// says it: "a row that looks tappable and does nothing is worse than a plain
    /// one, so this is null unless a screen really exists." The two heads
    /// genuinely differ - the native head has Seeing, Music and Finding as
    /// activities and the Blazor head has no page for any of them - so the head
    /// declares what it has rather than this file guessing.
    /// <para>
    /// The default is the Blazor head's set, unchanged, so wiring
    /// <c>AddSingleton&lt;IDeviceFacts, DeviceFacts&gt;()</c> keeps behaving
    /// exactly as it did.
    /// </para>
    /// </remarks>
    private readonly HashSet<string> _screens;

    /// <summary>The Blazor head's screens: the ones with a @page behind them.</summary>
    private static readonly string[] BlazorScreens = ["Waking"];

    /// <summary>The Blazor head's set. This is the constructor DI resolves.</summary>
    /// <remarks>
    /// EXPLICIT, NOT AN OPTIONAL PARAMETER, AND THE DIFFERENCE IS SILENT.
    /// Microsoft's container special-cases <c>IEnumerable&lt;T&gt;</c> and hands
    /// back an EMPTY one when nothing is registered - so a single constructor
    /// taking <c>IEnumerable&lt;string&gt;? screens = null</c> would have been
    /// resolved with an empty set rather than the default, and every "Try it"
    /// link in Settings would have quietly disappeared. Nothing would have
    /// thrown and no test would have gone red.
    /// </remarks>
    /// <summary>What Circle AI uses and whether a download fits — same-assembly, so
    /// the ability download can ask BEFORE it spends data or fills the disk.</summary>
    private readonly MemoryManager _memory;

    /// <summary>
    /// This device's verdicts about its models, read when needed.
    /// </summary>
    /// <remarks>
    /// A LAMBDA FOR THE SAME REASON DeviceSetup TAKES ONE: the catalogue is built
    /// later in ServiceApplication.OnCreate than this is, so reading it eagerly
    /// captures null forever - and null here means every screen goes back to
    /// re-deriving fit from the shipped JSON while the runtime uses the assessed
    /// catalogue. That is the two-owners split Part 1 exists to close, reopened
    /// one layer up.
    /// </remarks>
    private readonly Func<CircleAI.Core.Models.IModelCatalog?>? _catalogue;

    /// <summary>What this device refuses or cannot run, for the screens.</summary>
    /// <remarks>
    /// NOT "Catalogue" - this type already has one, and it is a completely
    /// different thing: the static Ability[] listing what the app can do. Naming
    /// this the same was CS0102, caught by the android leg of the suite.
    /// </remarks>
    private CircleAI.Core.Models.IModelCatalog? Verdicts => _catalogue?.Invoke();

    /// <summary>The constructor DI resolves: the Blazor head's screens, plus the
    /// Memory Manager the download gate consults.</summary>
    public DeviceFacts(MemoryManager memory) : this(BlazorScreens, memory) { }

    /// <summary>The service's constructor: screens, memory, and the catalogue.</summary>
    public DeviceFacts(MemoryManager memory, Func<CircleAI.Core.Models.IModelCatalog?>? catalogue)
        : this(BlazorScreens, memory, catalogue) { }

    /// <param name="screens">The ability titles this head can actually open.</param>
    /// <param name="memory">The footprint budget the download path asks first.</param>
    /// <remarks>
    /// PRIVATE on purpose. Microsoft's container special-cases
    /// <c>IEnumerable&lt;T&gt;</c> to an EMPTY set, so a public screens+memory
    /// constructor would out-arity the memory-only one and DI would build this head
    /// with no screens — the silent "every Try it link vanished" bug this class
    /// already warns about above. Kept private so DI only ever sees the memory-only
    /// ctor and always gets the Blazor screens.
    /// </remarks>
    private DeviceFacts(IEnumerable<string> screens, MemoryManager memory,
                        Func<CircleAI.Core.Models.IModelCatalog?>? catalogue = null)
    {
        _catalogue = catalogue;
        _screens = new HashSet<string>(screens, StringComparer.Ordinal);
        _memory = memory;
    }

    /// <summary>Every ability title, in order. A head naming its screens needs them.</summary>
    public static IReadOnlyList<string> Titles => [.. Catalogue.Select(a => a.Title)];

    /// <summary>Which model an ability means on this phone, or null.</summary>
    /// <remarks>
    /// FOR A HEAD THAT DRAWS ITS OWN DOWNLOAD. TurnOnAsync reports progress as
    /// words, which is all a Blazor row shows; the native head draws a bar and a
    /// time remaining, and both need the model's size to do it. Without this the
    /// head would keep its own ability-to-modality table - which is exactly the
    /// second copy this file exists to delete.
    /// <para>
    /// Null for an ability that needs no model, and null when nothing in the
    /// catalogue will run here.
    /// </para>
    /// </remarks>
    /// <param name="verdicts">
    /// This device's assessments, so the answer matches what the runtime would
    /// actually load. A PARAMETER because this is static and the instance's
    /// accessor is not reachable from here - and defaulted to null because the
    /// one existing caller is a test. Passing null re-derives fit from the
    /// shipped JSON, which is the old behaviour and the wrong one wherever a
    /// catalogue exists.
    /// </param>
    public static ModelEntry? ChoiceFor(
        string title,
        ModelRegistryService registry,
        BundleModelLoader loader,
        DeviceProbe probe,
        CircleAI.Core.Models.IModelCatalog? verdicts = null)
    {
        var a = Catalogue.FirstOrDefault(x => x.Title == title);
        return a is null || a.NeedsNoModel
            ? null
            : ModelChoice.For(a.Modality, registry, loader, probe, verdicts);
    }

    private static string StorageDir => ModelStore.Path;

    /// <summary>The blurb, with the language count filled in.</summary>
    /// <remarks>
    /// COUNTED, NOT HEDGED - "10 plus" disagreed with the abilities pitch and the
    /// language list - but counted HERE rather than in the table above, where it
    /// would run during type initialisation.
    /// <para>
    /// INSTALLED, NOT CATALOGUED, and this is the fourth screen to learn it. Home
    /// was fixed on 2026-09-06 to count what is on the disk; this one went on
    /// counting every Tts tag in the registry, so on 2026-09-07 a P30 showed "11
    /// languages, spoken out loud" on Home and "Reads things out loud, in 78
    /// languages" in Settings, on the same phone, two taps apart. The catalogue is
    /// what this device COULD speak once everything is downloaded, which is the
    /// right number for a picker offering downloads and the wrong one under a
    /// sentence describing what it does now.
    /// </para>
    /// <para>
    /// Falls back to the catalogue only when nothing reports as present, which is
    /// the honest answer for a head with no model store to inspect - the same rule
    /// Home applies, so the two cannot drift apart again without both moving.
    /// </para>
    /// </remarks>
    private static string Blurb(string template)
    {
        if (!template.Contains("{n}", StringComparison.Ordinal)) return template;

        // THE WORDS ARE ABILITYRULES', THE COUNT IS THIS FILE'S. The count needs
        // a registry, a loader and a phone; the sentence needs none of those, and
        // keeping them together is what left "in 1 languages" unassertable.
        return AbilityRules.Languages(template, SpokenLanguages());
    }

    /// <summary>How many languages this phone can speak RIGHT NOW.</summary>
    /// <remarks>
    /// INSTALLED, NOT CATALOGUED, AND THIS IS THE FIFTH SCREEN TO NEED IT. The
    /// catalogue is what the device COULD speak once everything is downloaded -
    /// the right number for a picker offering downloads, the wrong one under a
    /// sentence describing what it does now.
    /// <para>
    /// MEASURED ON A P30, 2026-09-12: home said "78 languages, spoken out loud"
    /// while the abilities screen two taps away said "in 1 language", on one
    /// phone with one voice installed. Both numbers were honestly computed and
    /// they came from different owners of one fact - which is the defect this
    /// whole class of change exists to stop.
    /// </para>
    /// <para>
    /// Public so a head can render the same number rather than reaching for
    /// SampleLanguages.All.Count, which is the catalogue.
    /// </para>
    /// </remarks>
    public static int SpokenLanguages()
    {
        try
        {
            using var registry = new ModelRegistryService();
            using var loader = new BundleModelLoader(StorageDir, registry);

            var voices = registry.AllModels
                .Where(m => m.Modality == ModelModality.Tts)
                .ToList();

            // Falls back to the catalogue only when nothing reports as present,
            // which is the honest answer for a phone that has not set up yet.
            var present = voices.Where(m => loader.ModelPresent(m.Name)).ToList();
            if (present.Count > 0) voices = present;

            var tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in voices)
                foreach (var raw in (m.Language ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
                    if (raw.Trim().Length > 0) tags.Add(raw.Trim());
            return tags.Count;
        }
        catch { return 0; }   // a blurb is not worth failing the screen for
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<AbilityRow>> AbilitiesAsync(CancellationToken ct = default)
        => Task.Run<IReadOnlyList<AbilityRow>>(() =>
        {
            using var registry = new ModelRegistryService();
            using var loader = new BundleModelLoader(StorageDir, registry);
            var probe = DeviceProbe.Snapshot();
            var listening = Listening;

            var rows = new List<AbilityRow>(Catalogue.Length);
            foreach (var a in Catalogue)
            {
                ct.ThrowIfCancellationRequested();

                // THE SAME CHOICE THE CHAT SCREEN MAKES. The rule used to live
                // here in full and in a different form in DeviceBrain, so this
                // screen offered Answering at 547 MB while the chat screen said
                // it needed 22797 MB. One rule, one answer.
                var chosen = a.NeedsNoModel
                    ? null
                    : ModelChoice.For(a.Modality, registry, loader, probe, Verdicts);

                // Size, not SHA-256 - see ModelChoice.For.
                var present = chosen is not null && loader.ModelPresent(chosen.Name);

                // THE DECISION IS NOT MADE HERE ANY MORE. It is AbilityRules',
                // in the assembly that owns AbilityState - because it needs a
                // registry, a loader and a probe to get here, so nothing could
                // assert it, and the native head's copy of the same rule drifted
                // for weeks with every test green.
                rows.Add(AbilityRules.Decide(
                    a.Title,
                    Blurb(a.Blurb),
                    a.NeedsNoModel,
                    needsListening: a.Modality == ModelModality.WakeWord,
                    chosen?.TotalBytes,
                    present,
                    ModelChoice.AnyCatalogued(a.Modality, registry),
                    listening,
                    _screens.Contains(a.Title) ? a.Route : null));
            }
            return rows;
        }, ct);

    /// <summary>What this app asks the person for, in the order it matters.</summary>
    /// <remarks>
    /// WRITTEN OUT RATHER THAN READ BACK FROM THE MANIFEST, and the reason is the
    /// wording. PackageManager hands back "android.permission.RECORD_AUDIO", which
    /// tells somebody nothing they did not already fear; what they need is what it
    /// lets this app do and why it asks. The constant is still named here, so the
    /// state is read from the platform rather than assumed.
    /// <para>
    /// AND NO TEST-TUBE WORDS. The first cut of these said "foreground service",
    /// "scheduling the thread that reads it" and "bringing the models back" - three
    /// phrases that mean something to whoever wrote the permission and nothing to
    /// the person being asked to allow it. Each line now says what the phone will
    /// do and what happens without it, which is the only thing a person is deciding.
    ///
    /// RUNTIME SAYS WHETHER ANYTHING CAN BE DONE ABOUT IT. The microphone and
    /// notifications are the person's to give and take back; the rest are granted at
    /// install and cannot be withdrawn, so a screen that offered to change them would
    /// be offering something that does not exist.
    /// </para>
    /// </remarks>
    private static readonly (string Permission, string Title, string Why, bool Runtime)[] Asked =
    [
        (global::Android.Manifest.Permission.RecordAudio,
            "Hear you",
            "Answering to its name, and listening when you speak to it. Nothing is kept or sent.",
            true),

        (global::Android.Manifest.Permission.PostNotifications,
            "Show what it is doing",
            "The notification that says the microphone is open. Without it, it can still listen and you cannot tell.",
            true),

        (global::Android.Manifest.Permission.UseBiometric,
            "Check it is you",
            "Before another app can use your memory or your voice, your phone asks you to unlock it.",
            false),

        (global::Android.Manifest.Permission.ForegroundService,
            "Keep running",
            "Android asks for this before an app is allowed to keep listening with the screen off.",
            false),

        (global::Android.Manifest.Permission.WakeLock,
            "Stay awake while listening",
            "Without it the phone dozes off and stops hearing you, even with the microphone still on.",
            false),

        (global::Android.Manifest.Permission.ReceiveBootCompleted,
            "Come back after a restart",
            "Getting ready again after you restart the phone. It still waits for you to switch listening back on.",
            false),

        (global::Android.Manifest.Permission.Internet,
            "Download what it needs",
            "Getting new voices and languages when you ask for them. Your questions are answered here, not sent away.",
            false),
    ];

    /// <inheritdoc />
    /// <remarks>
    /// ASKED OF THE PLATFORM, EVERY TIME. A permission can be withdrawn from Android's
    /// own settings while this process is running, so a remembered answer is a screen
    /// that tells somebody they are protected when they are not.
    /// </remarks>
    public Task<IReadOnlyList<PermissionRow>> PermissionsAsync(CancellationToken ct = default)
        => Task.Run<IReadOnlyList<PermissionRow>>(() =>
        {
            var context = global::Android.App.Application.Context;
            var rows = new List<PermissionRow>(Asked.Length);

            foreach (var (permission, title, why, runtime) in Asked)
            {
                ct.ThrowIfCancellationRequested();

                var granted = false;
                try
                {
                    granted = Held(context, permission);
                }
                catch
                {
                    // A platform that will not answer is not one that has granted it.
                }

                rows.Add(new PermissionRow(title, why, granted, runtime));
            }

            return rows;
        }, ct);

    /// <summary>Whether this app actually holds a permission, asked the right way.</summary>
    /// <remarks>
    /// CheckSelfPermission IS THE WRONG QUESTION FOR NOTIFICATIONS, AND IT ANSWERS
    /// CONFIDENTLY. POST_NOTIFICATIONS arrived in API 33; below that it is not a
    /// permission at all, so CheckSelfPermission returns Denied on every older phone
    /// — and this screen said "Show what it is doing: Not allowed" on a P30 whose
    /// notification was on the shade at that moment, saying the microphone was open.
    /// A screen built to let somebody check what an app is doing has to be right
    /// about it before anything else.
    /// <para>
    /// AreNotificationsEnabled is the fact itself rather than a proxy for it: it is
    /// API 24+, it accounts for the person having switched the channel off, and it
    /// answers the question actually being asked — will this notification be seen.
    /// </para>
    /// </remarks>
    private static bool Held(global::Android.Content.Context context, string permission)
    {
        if (permission == global::Android.Manifest.Permission.PostNotifications)
        {
            var notifications = (global::Android.App.NotificationManager?)
                context.GetSystemService(global::Android.Content.Context.NotificationService);
            return notifications?.AreNotificationsEnabled() == true;
        }

        return context.CheckSelfPermission(permission)
            == global::Android.Content.PM.Permission.Granted;
    }

    /// <inheritdoc />
    public Task<PhoneFacts> PhoneAsync(CancellationToken ct = default)
        => Task.Run(() =>
        {
            using var registry = new ModelRegistryService();
            using var loader = new BundleModelLoader(StorageDir, registry);
            var probe = DeviceProbe.Snapshot();

            var facts = new List<PhoneFact>
            {
                new("Space free", $"{probe.StorageFreeGb:0.#} GB"),
                // MeasurementWarning is not decoration. A phone that cannot report
                // its own memory must say so rather than print a confident zero.
                new("Memory", probe.MeasurementWarning is null
                    ? $"{probe.RamAvailableBytes / 1_000_000_000.0:0.#} GB free of "
                      + $"{probe.RamTotalBytes / 1_000_000_000.0:0.#} GB"
                    : "Can't be read on this phone"),
                // THE NATIVE HEAD HAD THIS LINE AND THIS ONE DID NOT. A phone
                // that unloads a 500 MB model after a while is doing something
                // deliberate, and a person who is not told reads it as the app
                // getting slow again for no reason.
                new("Frees memory after",
                    $"{CircleAI.Device.AndroidMemoryPressure.IdleWindowFor(probe.Classify()).TotalMinutes:0} "
                    + "minutes unused, or straight away if the phone needs it"),
                new("Where it runs", "On this phone. Nothing is sent anywhere."),
                // NAMEABLE IN THE ROOM. Three phones on a table, and the only way
                // to tell which one had tonight's build was a file hash over adb.
                // Read off the screen instead: the display version is the thing
                // somebody says out loud, the build number is the thing that
                // actually goes up on every cut.
                new("Version", Version()),
            };

            var technical = new List<string>();
            foreach (var a in Catalogue)
            {
                // THE FOURTH PLACE, and a readout that named a different model
                // from the one the row above it offered is a diagnostics screen
                // actively misleading whoever came to it to diagnose something.
                var m = ModelChoice.For(a.Modality, registry, loader, probe, Verdicts);
                if (m is null) continue;
                technical.Add($"{a.Title}: {m.Name}\n{Size(m.TotalBytes)} · needs "
                            + $"{m.MinRamGb:0.#} GB · {m.Repo}");
            }

            return new PhoneFacts(facts, technical);
        }, ct);

    /// <summary>This build, as a person would read it off the screen.</summary>
    /// <remarks>
    /// ANDROID'S OWN PACKAGE MANAGER, NOT MAUI'S AppInfo. MAUI reads exactly this
    /// and wraps it, and that single call was the only thing keeping this file
    /// inside a MAUI application - which is the whole reason the native head had
    /// to answer the abilities question itself.
    /// </remarks>
    private static string Version()
    {
        try
        {
            var ctx = global::Android.App.Application.Context;
            var info = ctx.PackageManager!.GetPackageInfo(ctx.PackageName!, 0)!;
            var code = global::Android.OS.Build.VERSION.SdkInt >= global::Android.OS.BuildVersionCodes.P
                ? info.LongVersionCode
                : info.VersionCode;
            return $"{info.VersionName} (build {code})";
        }
        catch { return "unknown"; }
    }

    /// <inheritdoc />
    public async Task<string> TurnOnAsync(
        string title, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var entry = Catalogue.FirstOrDefault(a => a.Title == title);
        if (entry is null) return $"No ability called '{title}'.";
        if (entry.NeedsNoModel) return "On";

        using var registry = new ModelRegistryService();
        using var loader = new BundleModelLoader(StorageDir, registry);
        var probe = DeviceProbe.Snapshot();

        // THE THIRD PLACE THIS CHOICE WAS MADE, and the one that actually spends
        // somebody's data. A download that picked a different model from the one
        // the row advertised would be the worst of the three to get wrong.
        var best = ModelChoice.For(entry.Modality, registry, loader, probe, Verdicts);
        if (best is null) return "Nothing that fits this phone.";

        // PREVENTION, NOT CURE — the Memory Manager is asked BEFORE the download,
        // so Circle AI is never the reason a phone fills up. It fits: go. It fits
        // only after clearing regenerable cache: clear it and go. It will not fit
        // even then: refuse with the shortfall named, rather than let the fetch
        // die halfway with "Not enough space."
        //
        // A MODEL ALREADY HERE DOWNLOADS NOTHING, SO NOTHING IS MADE ROOM FOR (2026-12-12).
        // The budget was asked for the model's whole size whether or not a byte of it was
        // missing. On the P30, turning Seeing back on - its model on the phone all along -
        // read as a download that would not fit above the floor, and "making room" cleared
        // 7.0 GB of cache, the 2B's store among it, under the loaded brain: every question
        // after that failed until the service was restarted. Size, not SHA-256, as the
        // abilities list reads it (ModelChoice.For).
        var present = loader.ModelPresent(best.Name);
        var budget = _memory.CanDownload(present ? 0 : best.TotalBytes);
        if (budget.Verdict == FootprintVerdict.ReclaimFirst)
        {
            progress?.Report("Making room…");
            _memory.ReclaimCaches();
        }
        else if (budget.Verdict == FootprintVerdict.WontFit)
        {
            return budget.Message;
        }

        try
        {
            // ASKING FOR IT AGAIN IS THE CLEAREST WITHDRAWAL OF A REFUSAL.
            // Without this the ability is turned on here and removed again by the
            // next auto-finish, which still believes the old no - and the only
            // thing the owner learns is that the switch does not work.
            DeclinedModels.Allow(best.Name);

            // ON THE SETUP BOARD UNDER THE ABILITY'S OWN NAME (Step 4), so an app polling
            // SetupProgress sees "Seeing - 40%" rather than a file name.
            SetupBoard.Queue(best.Name, entry.Title, best.TotalBytes);

            progress?.Report($"Getting {best.Name}…");
            await loader.DownloadModelAsync(best.Name,
                new Progress<float>(f => progress?.Report($"{f * 100:0}%")))
                .ConfigureAwait(false);
            return "On";
        }
        catch (Exception ex)
        {
            // The reason, not a generic failure: "no space" and "no signal" call
            // for completely different things from the person reading it.
            return ex switch
            {
                HttpRequestException => "Could not reach the internet.",
                IOException => "Not enough space.",
                _ => $"{ex.GetType().Name}: {ex.Message}",
            };
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// OFF MEANS NOT FETCHED AGAIN, NOT DELETED (Step 4). Every model that serves the ability is put
    /// on the declined list, so no fetcher - the background one, the hourly review, setup - brings it
    /// back behind the person's back; what is already on the phone stays until they clear it. The
    /// brain's abilities cannot be off: answering is what the brain is for.
    /// </remarks>
    public Task<string> TurnOffAsync(string title, CancellationToken ct = default)
        => Task.Run(() =>
        {
            var entry = Catalogue.FirstOrDefault(a => a.Title == title);
            if (entry is null) return $"No ability called '{title}'.";
            if (NeedsBrain(title)) return $"{title} is what the brain does; it stays on.";
            if (!entry.NeedsNoModel) Switch(title, on: false);
            return "Off";
        }, ct);

    /// <summary>Whether an ability only works when the brain answers (Answering, Translating).</summary>
    public static bool NeedsBrain(string title)
        => Catalogue.FirstOrDefault(a => a.Title == title) is { Modality: ModelModality.Chat, NeedsNoModel: false };

    /// <summary>
    /// Whether the person may switch an ability off: it needs a model, and it is not one the brain
    /// does.
    /// </summary>
    /// <remarks>
    /// THE RULE <see cref="Switch"/> AND <see cref="TurnOffAsync"/> ALREADY KEEP, said once so a
    /// screen can ask it (2026-12-12). The brain's abilities stay on - "answering is what the brain
    /// is for" - and an ability that needs no model has nothing to stop fetching, so a switch on
    /// either would come back refused or do nothing at all.
    /// </remarks>
    public static bool CanSwitchOff(string title)
        => Catalogue.FirstOrDefault(x => x.Title == title) is { NeedsNoModel: false } entry
           && entry.Modality != ModelModality.Chat;

    /// <summary>
    /// Allows, or refuses, every model that serves an ability, so the fetchers follow the person's
    /// switch. Returns how many models it touched; 0 for an unknown ability or one that needs none.
    /// </summary>
    public static int Switch(string title, bool on)
    {
        var entry = Catalogue.FirstOrDefault(a => a.Title == title);
        if (entry is null || entry.NeedsNoModel || entry.Modality == ModelModality.Chat) return 0;

        using var registry = new ModelRegistryService();
        var models = registry.AllModels.Where(m => m.Modality == entry.Modality && !m.Retired).Select(m => m.Name).ToList();
        foreach (var name in models)
        {
            if (on) DeclinedModels.Allow(name);
            else DeclinedModels.Decline(name);
        }
        return models.Count;
    }

    /// <inheritdoc />
    public Task<StorageReport> StorageAsync(CancellationToken ct = default)
        => Task.Run(() =>
        {
            var f = _memory.Footprint;
            string H(long b) => MemoryBudget.Human(b);

            // Precious first (what costs data to replace or cannot be got back),
            // then the regenerable, so the eye lands on what matters. Zero-size
            // rows are dropped: an empty "Skills — 0 MB" is noise on a phone that
            // has not unpacked them yet.
            var lines = new List<StorageLine>();
            void Add(string label, long bytes, bool regen)
            {
                if (bytes > 0) lines.Add(new StorageLine(label, H(bytes), regen));
            }

            Add("Downloaded models", f.ModelsBytes, false);
            Add("What it remembers", f.MemoryBytes, false);
            Add("Skills", f.SkillsBytes, true);
            Add("Voice data", f.VoiceDataBytes, true);

            // THE BRAIN'S WORKING FILES ARE A LINE OF THEIR OWN (2026-12-12). They sat inside
            // "Scratch & audio" - gigabytes of it on the P30 - and so inside the figure the
            // one-tap button offered to free, which is how freeing space could stop the brain.
            Add("The brain's working files", f.BrainBytes, true);
            Add("Scratch & audio", f.CacheBytes, true);

            // Freeable is the CACHE alone — exactly what ReclaimStorageAsync frees
            // without a say-so. Skills and voice data are regenerable too but
            // re-unpack with a visible pause, so they are shown, not offered to a
            // one-tap button; the brain's working files come back by themselves when
            // a model loads, and are shown, never offered, because deleting them under
            // a loaded brain stops it answering. The keep/cap the person can pick are their own
            // controls in the fold, read straight off AppSettings, not restated here.
            return new StorageReport(lines, H(f.TotalBytes),
                f.CacheBytes > 0 ? H(f.CacheBytes) : string.Empty);
        }, ct);

    /// <inheritdoc />
    public Task<string> ReclaimStorageAsync(CancellationToken ct = default)
        => Task.Run(() =>
        {
            var freed = _memory.ReclaimCaches();
            return freed > 0
                ? $"Freed {MemoryBudget.Human(freed)}."
                : "Nothing to free right now.";
        }, ct);

    // Fits and Size moved to ModelChoice, which is now the one place that
    // decides which model this phone should use for a job. Four copies of that
    // decision lived here and in DeviceBrain, and two of them disagreed by a
    // factor of forty on the same handset.
    private static string Size(long bytes) => ModelChoice.Size(bytes);
}
