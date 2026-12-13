// ISetup.cs
//
// First run: what this phone still needs, and fetching it.

namespace CircleAI.Assistant;

/// <summary>How ready the app is, coarsely.</summary>
public enum ReadyStage
{
    /// <summary>Nothing usable yet.</summary>
    Waking,

    /// <summary>It can hear you and speak back, but cannot think yet.</summary>
    CanListen,

    /// <summary>Everything is up.</summary>
    Ready,

    /// <summary>Something needed is missing.</summary>
    /// <remarks>
    /// THIS USED TO SAY "and will not arrive on its own", AND THAT STOPPED BEING
    /// TRUE ON 2026-10-09. ModelFetchService now starts the first-run downloads
    /// by itself, so a phone in this stage is usually one that IS filling up -
    /// it just has not finished.
    /// <para>
    /// Which is why a screen showing this must keep re-reading. Home sat on
    /// "Finish setting it up" for the whole of a 270 MB fetch and only corrected
    /// when the app was restarted, because its refresh was wired to downloads the
    /// APP drives and the service's are invisible to it.
    /// </para>
    /// </remarks>
    NeedsSetup,
}

/// <summary>Readiness as a person would describe it.</summary>
/// <param name="Stage">Coarse state, for choosing what to show.</param>
/// <param name="Headline">The big line. An instruction wherever possible.</param>
/// <param name="Caption">One quieter line under it, or empty.</param>
/// <param name="CanTalk">True when pressing the circle will do something.</param>
/// <remarks>
/// EVERY LINE IS AN INSTRUCTION OR A FACT, never a status word. "Ready",
/// "Initialising", "Loading model" describe the machine's inner life and leave the
/// person to work out what to do about it. "Tap and talk" tells them what to do;
/// "Getting ready - you can talk in a moment" tells them what is happening AND
/// that waiting is the right move.
/// <para>
/// Deliberately short and concrete, because it has to work for someone who is
/// seven and someone who is eighty, on the first read, with no help available.
/// </para>
/// </remarks>
public readonly record struct Readiness(
    ReadyStage Stage, string Headline, string Caption, bool CanTalk);

/// <summary>One thing this device either has or does not.</summary>
/// <param name="Title">What it gives the person - "the ears", not "Whisper-tiny".</param>
/// <param name="Present">Whether the bytes are on this device.</param>
/// <param name="Bytes">How big it is, or would be.</param>
/// <param name="Detail">What it means here - "eleven languages", "not on this phone yet".</param>
public sealed record CensusRow(
    string Title, bool Present, long Bytes, string Detail, long Have = 0)
{
    /// <summary>Started and not finished.</summary>
    /// <remarks>
    /// IT HAD NOWHERE TO SAY THIS. Present is a bool, so a 22.8 GB model that got
    /// 1.1 GB in reported exactly like one nobody had ever started - and the thing a
    /// person most needs to know, that it will carry on rather than begin again,
    /// could not be said. Found on a Circle OS device on 2026-10-04.
    ///
    /// CARRIED OVER THE LINK, because this is the half with no screen. The thin app
    /// renders what the service measured; a number the service knows and cannot send
    /// is a number nobody sees.
    /// </remarks>
    public bool Partial => !Present && Have > 0 && Have < Bytes;

    /// <summary>The one line a screen shows for this row, in all three states.</summary>
    /// <remarks>
    /// EVERY SCREEN DERIVED THIS FOR ITSELF AND ONE OF THEM GOT IT WRONG.
    /// Loading.razor rendered <c>row.Present ? row.Detail : Size(row.Bytes)</c> - so
    /// Detail reached the screen ONLY for a row that was already finished, and the
    /// partial sentence was thrown away. "1.1 GB of 22.8 GB here - it will carry on"
    /// was built in FirstRun.Census, crossed the link in the fifth field added
    /// specifically to carry it, was rebuilt into this record, and was then
    /// discarded one ternary from the markup. <see cref="Partial"/> had no reader
    /// anywhere outside its own tests.
    ///
    /// So the three-state answer lives on the type that has the three states. A
    /// screen renders this and cannot re-derive it wrongly.
    /// </remarks>
    public string Says => Present || Partial ? Detail : Size(Bytes);

    /// <summary>A model size, in the units the catalogue is persisted in.</summary>
    /// <remarks>
    /// ONE MODEL, THREE NUMBERS, THREE SCREENS. The same 22 797 996 902-byte bundle
    /// read "22.8 GB" on the setup screen (decimal), "21.2 GB" on the loading screen
    /// (binary), and "22798 MB" on the settings ability row (integer MB, no GB
    /// rollover). A person comparing two screens is entitled to think one of them is
    /// lying, and they would be right.
    ///
    /// DECIMAL, because the catalogue is. DeviceProbe.BytesPerGb is 10^9 and
    /// ModelFit's remark on it is explicit about why - "the catalogue's unit wins
    /// because it is persisted: 78 entries already carry values derived at 10^9, and
    /// reinterpreting them would silently change what every one of them means".
    /// A screen that renders a catalogued size in binary is quoting a different
    /// number from the one the fit rule reasoned about.
    /// </remarks>
    public static string Size(long bytes)
    {
        // AND INVARIANT, WHICH A TEST CAUGHT BEFORE A PERSON DID. Interpolation uses
        // the CURRENT culture, so this rendered "22,8 GB" on any comma-separator
        // locale - af-ZA and zu-ZA among them, which is most of who this is for.
        // That is not wrong on its own; it is wrong NEXT TO MemoryBudget.Human,
        // which is already explicitly invariant, so one app would have shown a
        // person both separators for the same kind of number. One owner, one base,
        // one separator.
        var c = System.Globalization.CultureInfo.InvariantCulture;
        return bytes switch
        {
            <= 0            => "",
            < 1_000_000     => string.Format(c, "{0:0} kB", bytes / 1_000.0),
            < 1_000_000_000 => string.Format(c, "{0:0} MB", bytes / 1_000_000.0),
            _               => string.Format(c, "{0:0.#} GB", bytes / 1_000_000_000.0),
        };
    }
}

/// <summary>What this device can do, and what it is still missing.</summary>
/// <param name="Rows">Every capability, present or not, in a fixed order.</param>
/// <param name="Present">How many are here.</param>
/// <param name="Total">How many there are.</param>
/// <param name="Summary">"3 of 5 on this phone", said once so a screen need not.</param>
public sealed record Census(
    IReadOnlyList<CensusRow> Rows, int Present, int Total, string Summary)
{
    /// <summary>The summary sentence, written once.</summary>
    /// <remarks>
    /// TWO WORDINGS FOR ONE FACT. The on-device path said "3 of 5 on this phone"
    /// and the linked path said "3 of 5 ready." - the same census, counted the same
    /// way, described differently depending on which half of a two-APK product
    /// happened to build it. A person switching between them is being told two
    /// things.
    /// </remarks>
    public static string Line(int present, int total)
        => total == 0 ? "Nothing on this phone yet."
                      : $"{present} of {total} on this phone";
}

/// <summary>One thing setup will fetch.</summary>
/// <param name="Title">What it gives the person - "the voice", not "MMS TTS".</param>
/// <param name="Bytes">How big it is.</param>
public sealed record SetupItem(string Title, long Bytes);

/// <summary>How far setup has got.</summary>
/// <param name="Index">Zero-based step being fetched.</param>
/// <param name="Count">How many steps in total.</param>
/// <param name="Title">The current step's words.</param>
/// <param name="Fraction">0..1 across the WHOLE of setup, weighted by bytes.</param>
/// <param name="Remaining">
/// What is left of the whole setup, not just this part.
/// </param>
/// <remarks>
/// THE NUMBERS ARE THE POINT, because the wait is not one length. The same bundle
/// is minutes on a premium handset and most of an hour on a P30 Lite - and a
/// person wants to know when they can use the phone, which is when the LAST byte
/// lands, not this one.
/// </remarks>
/// <summary>What setup is doing, in the only three states a person cares about.</summary>
/// <remarks>
/// A SMALLER VOCABULARY THAN THE ENGINE'S ON PURPOSE. CircleAI.Core's
/// DownloadPhase has six states - downloading, resuming, retrying, verifying,
/// cached, complete - and this file may not reference it: the csproj beside it
/// says ZERO ProjectReferences, because a WebAssembly client loads this
/// assembly. So the head maps six engine states onto the three that change what
/// a person should DO, and the mapping lives in exactly one place.
/// </remarks>
public enum SetupPhase
{
    /// <summary>Bytes are moving. The estimate means something.</summary>
    Fetching,

    /// <summary>
    /// Checking what arrived. No bytes move and it can take a minute.
    /// </summary>
    /// <remarks>
    /// THE STATE THAT LOOKED LIKE A CRASH. Measured on a Redmi Note 12 Pro+ on
    /// 2026-09-05: the 1.3 GB brain finished downloading, the phone went to 267%
    /// CPU hashing it with the network idle, and the screen sat on "about 20 sec
    /// left" without moving for over a minute. Nothing was wrong. The screen
    /// simply had no way to say what was happening, because the phase was
    /// dropped twice on its way here and the only thing left to render was a
    /// countdown that had stopped being updated.
    /// </remarks>
    Checking,

    /// <summary>Everything is present and verified.</summary>
    Done,
}

/// <param name="Phase">
/// What is happening now. Defaulted, so every existing caller still compiles and
/// still reports a download.
/// </param>
public sealed record SetupProgressReport(
    int Index, int Count, string Title, double Fraction, TimeSpan Remaining,
    SetupPhase Phase = SetupPhase.Fetching)
{
    /// <summary>The whole line: what is arriving, how far in, and when it ends.</summary>
    /// <remarks>
    /// ON THE RECORD RATHER THAN IN A PAGE, because two screens show this now -
    /// the loading screen and Home, once the loading screen stopped holding
    /// somebody hostage for the whole download - and the last time one fact had
    /// two screens formatting it they disagreed.
    /// <para>
    /// CHECKING GETS NO ESTIMATE, AND THAT IS THE POINT OF THE PHASE. Measured on
    /// a Redmi Note 12 Pro+ on 2026-09-05: the 1.3 GB brain finished arriving,
    /// the phone went to 267% CPU hashing it with the network idle, and the
    /// screen sat on "about 20 sec left" for over a minute without moving. The
    /// enum was added to fix exactly that and the page still rendered the stale
    /// countdown, because nothing read it.
    /// </para>
    /// <para>
    /// MINUTES, NOT SECONDS. Nobody waiting on a download is counting seconds,
    /// and "43 min left" is a thing somebody can act on - put the phone down, or
    /// stop and come back on wifi.
    /// </para>
    /// </remarks>
    public string Describe()
    {
        var what = string.IsNullOrWhiteSpace(Title) ? "Setting it up" : Title.Trim();

        if (Phase == SetupPhase.Done) return $"{what} — done";

        var pct = $"{Math.Clamp(Fraction, 0, 1) * 100:0}%";

        // No estimate survives the switch to hashing, so none is offered.
        if (Phase == SetupPhase.Checking) return $"{what} — checking what arrived";

        // A remaining time of zero means "not known yet", and one over twelve
        // hours means the rate is still settling. Either way the percentage is
        // the only half worth printing.
        if (Remaining <= TimeSpan.Zero || Remaining > TimeSpan.FromHours(12))
            return $"{what} — {pct}";

        var left = Remaining.TotalMinutes >= 1
            ? $"{Remaining.TotalMinutes:0} min left"
            : "less than a minute left";

        return $"{what} — {pct} · {left}";
    }
}

/// <summary>Something worth doing while setup runs.</summary>
/// <param name="Title">The invitation.</param>
/// <param name="Body">Why it is worth the tap.</param>
/// <param name="Action">The button's words, or null for a step that only reads.</param>
/// <param name="Route">Where the action goes, or null.</param>
/// <remarks>
/// THE WAIT, SPENT. On a slow link this is forty-five minutes somebody has to
/// spend anyway; on a fast one it barely appears. Offering something useful during
/// it is the difference between a progress bar and an app.
/// </remarks>
public sealed record TourStep(string Title, string Body, string? Action, string? Route);

/// <summary>How far the brain's background index-build has got, for a person to see.</summary>
/// <param name="Percent">0..100 of the index while it is being built.</param>
/// <param name="Line">The sentence to show — the service's own words for it.</param>
/// <param name="OnHold">True when the build is paused rather than running — off its charger.</param>
/// <param name="HoldReason">Why it is paused, in a sentence, or null while it is running.</param>
/// <remarks>
/// AN OPTIMISE, NOT A DOWNLOAD, AND THE DIFFERENCE IS WHY THIS IS ITS OWN TYPE. The index is
/// built from the model already on the phone, in its idle time on the charger, over hours
/// (IndexingQueue) — so there is no byte rate and no honest countdown, only how far it has got.
/// A card shows the share and says it continues while charging; it never invents a time left,
/// because the engine has no rate to give one from.
/// <para>
/// NULL FROM <see cref="ISetup.IndexingAsync"/> MEANS NOTHING IS BEING BUILT — the brain has
/// finished optimising, or was never indexing — and the card is absent. "Done" is silence here,
/// the way a finished download leaves a clean census and no bar.
/// </para>
/// </remarks>
/// <param name="Failed">
/// True when the optimise finished but did not pass its check, so it cannot be used on this phone (the engine's fault,
/// not the phone's) - a smaller brain answers. The card shows <paramref name="Line"/> in place of a bar, not "0%".
/// </param>
public sealed record IndexProgress(int Percent, string Line, bool OnHold, string? HoldReason, bool Failed = false);

/// <summary>What first run needs, and how to do it.</summary>
public interface ISetup
{
    /// <summary>Whether anything at all is installed yet.</summary>
    Task<Readiness> ReadinessAsync(CancellationToken ct = default);

    /// <summary>
    /// What this device still needs, in the order that makes it useful soonest.
    /// </summary>
    /// <remarks>
    /// Anything already on disk is skipped, so this doubles as "finish what was
    /// interrupted": a setup that died halfway through the brain resumes at the
    /// brain rather than starting again from the voice.
    /// </remarks>
    Task<IReadOnlyList<SetupItem>> PlanAsync(CancellationToken ct = default);

    /// <summary>
    /// What this device can already do, and what it cannot yet.
    /// </summary>
    /// <remarks>
    /// THE SAME LIST THE PLAN COMES FROM, read the other way. The plan says what
    /// is still to fetch; this says what is here - and a screen showing both is
    /// showing one fact twice rather than two facts that could disagree.
    ///
    /// It exists because the seconds somebody spends waiting are the only
    /// seconds they will ever spend reading about what their phone can do. On a
    /// cheap handset more is missing, and the people most likely to be missing
    /// something are exactly who this is for.
    /// </remarks>
    Task<Census> CensusAsync(CancellationToken ct = default);

    /// <summary>Whether a run is already in flight.</summary>
    /// <remarks>
    /// THE PAGE CANNOT KNOW THIS ON ITS OWN. Setup keeps "am I running" in the
    /// component, and a component dies the moment somebody taps Home on the bar
    /// while 817 MB is coming down. Coming back built a fresh one that knew
    /// nothing, showed the plan again and offered Start - which started a SECOND
    /// concurrent download of the same files, over the same connection, onto a
    /// phone that was already struggling with the first.
    /// </remarks>
    bool IsRunning { get; }

    /// <summary>
    /// Fetch everything in the plan, reporting progress across all of it.
    /// </summary>
    /// <remarks>
    /// IDEMPOTENT. Calling it while a run is in flight ATTACHES to that run
    /// rather than starting another, so a page that comes back mid-download picks
    /// the progress up where it is instead of duplicating the work.
    /// </remarks>
    Task RunAsync(IProgress<SetupProgressReport> progress, CancellationToken ct = default);

    /// <summary>
    /// Stop the downloads themselves, not just the watching. What already arrived is kept, and
    /// starting again carries on from it.
    /// </summary>
    /// <returns>True when the downloads were told to stop; false when this head cannot stop them.</returns>
    /// <remarks>
    /// THE TOKEN PASSED TO <see cref="RunAsync"/> STOPS A SCREEN FOLLOWING; it never stopped the
    /// download, which on a phone belongs to a service that outlives the screen. Somebody on mobile
    /// data watching a gigabyte arrive had no way to say no. False by default, so a head with
    /// nothing to stop - a browser tab, every test fake - offers no button.
    /// </remarks>
    Task<bool> StopAsync(CancellationToken ct = default) => Task.FromResult(false);

    /// <summary>Whether <see cref="StopAsync"/> can do anything on this head, so a screen knows to offer it.</summary>
    bool CanStop => false;

    /// <summary>
    /// How far the brain's background index-build has got, or null when nothing is being built.
    /// </summary>
    /// <remarks>
    /// AFTER READY, NOT DURING SETUP. A model is "ready" the moment its bytes are down and it is
    /// warmed; the engine THEN spends hours of the phone's idle, charging time optimising the brain
    /// from that model (IndexingQueue), and until this nothing on a screen said so past a one-line
    /// caption. The service already measures it and carries it over the Status verb as the "index"
    /// component; this is the typed view a screen needs to draw a bar rather than re-parse a
    /// sentence.
    /// <para>
    /// NULL BY DEFAULT, so a head with nothing to optimise — the browser tab, every test fake —
    /// need not answer, exactly like <see cref="OfferMicrophoneAsync"/>.
    /// </para>
    /// </remarks>
    Task<IndexProgress?> IndexingAsync(CancellationToken ct = default) => Task.FromResult<IndexProgress?>(null);

    /// <summary>What to offer while the wait runs.</summary>
    Task<IReadOnlyList<TourStep>> TourAsync(TimeSpan remaining, CancellationToken ct = default);

    /// <summary>Ask for the microphone, here, without going anywhere.</summary>
    /// <remarks>
    /// THE BUTTON SAID "ALLOW THE MICROPHONE" AND WAS A LINK. It routed to the
    /// wake screen, which asked on arrival - so pressing it moved somebody to a
    /// different page mid-setup and the prompt appeared over that instead. A
    /// control whose label is a verb has to do the verb.
    /// <para>
    /// THREE ANSWERS, NOT TWO, AND THE THIRD WAS BEING PRINTED AS "NO". True is
    /// allowed and false is refused; NULL is "nothing was answered" - the dialog is
    /// still up and the wait gave out, or this head cannot ask at all. Both of those
    /// used to come back false, so a person who put the phone down for two minutes
    /// and then allowed it was told, under their own Allow, that it was not allowed.
    /// </para>
    /// </remarks>
    Task<bool?> AllowMicrophoneAsync(CancellationToken ct = default);

    /// <summary>
    /// Ask for the microphone on the person's behalf, once, at first run: true when
    /// it may now listen. Nothing to offer by default.
    /// </summary>
    /// <remarks>
    /// THE WAKE WORD IS ON BY DEFAULT, AND ON WAS A WORD. Nothing on a fresh install
    /// asked for the microphone it listens with, so "on" heard nothing until somebody
    /// found a button. The first-run screen asks through this, having said why, so
    /// the phone's own Allow is the only question. Unlike
    /// <see cref="AllowMicrophoneAsync"/> nobody pressed anything, so a phone that
    /// will not ask again is left alone rather than sent to Settings.
    /// <para>
    /// NULL IS "NOTHING WAS ASKED", and the default returns it rather than false: a
    /// head with no way to ask must not have its silence rendered as the person
    /// saying no. See <see cref="AllowMicrophoneAsync"/> for the three answers.
    /// </para>
    /// </remarks>
    Task<bool?> OfferMicrophoneAsync(CancellationToken ct = default) => Task.FromResult<bool?>(null);

    /// <summary>Ask to be exempt from battery killing, here.</summary>
    /// <remarks>
    /// "ALLOW IT TO RUN" WENT TO THIS APP'S OWN SETTINGS SCREEN, which has never
    /// had a battery control on it - so the one step that decides whether the
    /// assistant is still alive in an hour did nothing at all.
    /// <para>
    /// Returns false when nothing could be opened, which is a real outcome:
    /// vendors move these screens between firmwares, and a phone that has none
    /// should be told what to look for rather than shown a button that failed
    /// silently.
    /// </para>
    /// </remarks>
    Task<bool> AllowBackgroundAsync(CancellationToken ct = default);

    /// <summary>
    /// Whether listening on THIS phone is actually at risk of being stopped.
    /// </summary>
    /// <remarks>
    /// NOT THE SAME QUESTION AS <see cref="BackgroundAllowedAsync"/>, and conflating
    /// them put a permanent warning on every phone. Android grants the
    /// battery-optimisation exemption to nothing until somebody asks, so "not exempt"
    /// is the default state of the world and says nothing about whether this phone
    /// closes background apps. The warning it drove asserted that it does.
    /// <para>
    /// This is the narrower, checkable fact: not exempt AND a make known to stop
    /// background work on its own. See <see cref="BackgroundRisk"/>.
    /// </para>
    /// <para>
    /// False by default, so a head that cannot tell shows nothing rather than
    /// guessing - which is the right way round for a warning.
    /// </para>
    /// </remarks>
    Task<bool> BackgroundAtRiskAsync(CancellationToken ct = default)
        => Task.FromResult(false);

    /// <summary>What this phone calls the setting, in its own words, or null.</summary>
    /// <remarks>
    /// SO THE INSTRUCTION CAN BE FOLLOWED. "Allow it to run in the background" names
    /// nothing a person will find on a Huawei: the screen that decides it is called
    /// App launch, and on a Xiaomi it is Autostart. An instruction that names no
    /// setting on the phone in their hand is an instruction they cannot carry out,
    /// and when the assistant then stops listening overnight the reasonable
    /// conclusion is that the software is broken.
    /// <para>
    /// Null when this make has no known second screen, which is most of them - the
    /// stock battery list is then the whole of it and the generic wording is right.
    /// </para>
    /// </remarks>
    Task<string?> BackgroundSettingNameAsync(CancellationToken ct = default)
        => Task.FromResult<string?>(null);

    /// <summary>Whether this phone will let the assistant keep running.</summary>
    /// <remarks>
    /// ASKING WAS ONLY EVER OFFERED DURING FIRST-RUN SETUP, so a phone set up
    /// before the step existed - or one where somebody said no - had no
    /// exemption and no route back to one. Measured on a P30 on 2026-09-05:
    /// exemption not granted, and the always-listening service was hibernated by
    /// EMUI while its owner spoke to it for eleven minutes.
    /// <para>
    /// A setting you can only choose once, during a flow you pass through in the
    /// first minute, is not a setting. This is what lets the switch it protects
    /// show the question again, and show it ONLY when the answer is no - an
    /// always-visible prompt about battery optimisation is noise on the phones
    /// that already work.
    /// </para>
    /// <para>
    /// TRUE WHEN THERE IS NOTHING TO ASK FOR. A head with no background service
    /// has nothing that can be killed, so it says yes rather than offering a
    /// button that would do nothing.
    /// </para>
    /// </remarks>
    Task<bool> BackgroundAllowedAsync(CancellationToken ct = default);

    /// <summary>
    /// Whether this app is approved to use CircleAI, and may therefore configure it.
    /// </summary>
    /// <remarks>
    /// SEPARATE FROM "IS THE BRAIN READY". A brain can be bound and still refuse every
    /// question, because binding is not approving - the grant is checked per call,
    /// inside the service. A screen that shows service settings has to know which of
    /// the two it is looking at, or it offers controls that cannot work.
    /// </remarks>
    Task<bool> LinkApprovedAsync(CancellationToken ct = default);

    /// <summary>
    /// Ask the person to approve this app's link to CircleAI, and say whether they did.
    /// </summary>
    /// <remarks>
    /// THE SAME SHAPE AS <see cref="AllowMicrophoneAsync"/>: prompt, and report the
    /// answer. It is a permission like any other - the difference is that the sheet
    /// belongs to another app, and the OS only tells that app who is asking when the
    /// screen is started FOR RESULT. So this cannot live in shared UI; it needs the
    /// head's own Activity.
    /// <para>
    /// TRUE WHEN THERE IS NOTHING TO APPROVE. A head that IS the service, or one with
    /// no link at all, says so rather than offering a button that would do nothing.
    /// </para>
    /// </remarks>
    Task<bool> ApproveLinkAsync(CancellationToken ct = default);
}
