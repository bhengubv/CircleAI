// Fakes.cs
//
// Heads that do nothing, so a component can be asked what it SAYS.
//
// DELIBERATELY NOT MOCKS WITH EXPECTATIONS. Every test here is about what the
// UI claims given what a head reports, so the fakes are plain records of
// answers: set the answer, render, read the markup. A mock framework would put
// a second language between the question and the assertion.

using CircleAI.Assistant;

namespace CircleAI.Samples.Ui.Tests;

/// <summary>A voice host that offers exactly the catalogue it was handed.</summary>
internal sealed class FakeVoiceHost : IVoiceHost
{
    public IReadOnlyList<VoiceRow> Catalogue { get; init; } = [];
    public VoiceAvailability Availability { get; init; } = VoiceAvailability.OnDevice;
    public string Provenance => "fake";

    public Task<IReadOnlyList<VoiceRow>> CatalogueAsync(CancellationToken ct = default)
        => Task.FromResult(Catalogue);

    public Task<SpeakOutcome> SpeakAsync(
        string language, IProgress<string>? progress = null, CancellationToken ct = default)
        => Task.FromResult(new SpeakOutcome(false, "fake host does not speak"));

    public Task<SpeakOutcome> SayAsync(
        string text, string language, IProgress<string>? progress = null,
        CancellationToken ct = default)
        => Task.FromResult(new SpeakOutcome(false, "fake host does not speak"));
}

/// <summary>Setup that is already finished, unless a test says otherwise.</summary>
internal sealed class FakeSetup : ISetup
{
    /// <summary>
    /// Settable, not init-only, so a test can make the phone become ready WHILE a
    /// screen is already on it.
    /// </summary>
    /// <remarks>
    /// It was init-only, and that quietly made one whole class of bug untestable:
    /// anything about a screen NOTICING a change. Home sat on "Finish setting it
    /// up" through a 270 MB service-side download on the P30 and a fake whose
    /// readiness could never move could not have caught it.
    /// </remarks>
    public Readiness Readiness { get; set; } =
        new(ReadyStage.Ready, "Tap and talk", "", true);

    public bool IsRunning => false;

    public Task<Readiness> ReadinessAsync(CancellationToken ct = default)
        => Task.FromResult(Readiness);

    public Task<IReadOnlyList<SetupItem>> PlanAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<SetupItem>>([]);

    /// <summary>A census where everything asked for is already on the device.</summary>
    public Census Census { get; init; } =
        new([new CensusRow("the voice", true, 1024, "here")], 1, 1, "1 of 1 on this phone");

    public Task<Census> CensusAsync(CancellationToken ct = default)
        => Task.FromResult(Census);

    public Task RunAsync(IProgress<SetupProgressReport> progress, CancellationToken ct = default)
        => Task.CompletedTask;

    /// <summary>What the brain's background optimise is doing, or null for "nothing being built".</summary>
    /// <remarks>
    /// NULL BY DEFAULT, so the optimise card is absent from every test that is not about it - the same
    /// reason the download bar is. A test that wants the card sets this. Synchronous, like every fake
    /// here: it answers with Task.FromResult and never yields, so a component that awaits it renders
    /// exactly as it does on a phone whose engine has nothing to say.
    /// </remarks>
    public IndexProgress? Indexing { get; set; }

    public Task<IndexProgress?> IndexingAsync(CancellationToken ct = default) => Task.FromResult(Indexing);

    public Task<IReadOnlyList<TourStep>> TourAsync(TimeSpan remaining, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<TourStep>>([]);

    public Task<bool?> AllowMicrophoneAsync(CancellationToken ct = default) => Task.FromResult<bool?>(true);

    /// <summary>How many times the exemption screen was asked for.</summary>
    public int BackgroundAsks { get; private set; }

    public Task<bool> AllowBackgroundAsync(CancellationToken ct = default)
    {
        BackgroundAsks++;

        // OPENING A SCREEN IS ALL IT DOES, and modelling anything more is how a
        // real bug stayed green. This used to set BackgroundAllowed = true right
        // here, which describes a phone that answers before the dialog is drawn.
        // Under that fake, code which re-read the exemption in the same breath as
        // opening the dialog looked correct - and on a P30 on 2026-09-07 it read
        // the old value every time, so the prompt never cleared and its button
        // invited being tapped again by somebody who concluded nothing had
        // happened. The person answers AFTER this returns, or never: see Grant.
        return Task.FromResult(Opens);
    }

    /// <summary>Whether this phone has a screen to open at all.</summary>
    /// <remarks>
    /// False models the firmware that offers nothing, which is the case the
    /// warning text about hunting for battery settings exists for.
    /// </remarks>
    public bool Opens { get; set; } = true;

    /// <summary>The person granting it on Android's screen, out of the app's sight.</summary>
    /// <remarks>
    /// Separate from <see cref="AllowBackgroundAsync"/> on purpose. The grant
    /// happens in another activity while this screen is in the background, which
    /// is why noticing it needs a return-to-foreground and cannot be inferred
    /// from the tap.
    /// </remarks>
    public void Grant() => BackgroundAllowed = true;

    /// <summary>Whether this phone will let the assistant keep running.</summary>
    /// <remarks>
    /// TRUE BY DEFAULT, so the exemption warning is absent from every test that
    /// is not about it. A prompt that appeared everywhere would be asserted
    /// around rather than asserted on.
    /// </remarks>
    public bool BackgroundAllowed { get; set; } = true;

    public Task<bool> BackgroundAllowedAsync(CancellationToken ct = default)
        => Task.FromResult(BackgroundAllowed);

    /// <summary>Whether this make of phone closes background apps on its own.</summary>
    /// <remarks>
    /// THE SECOND HALF OF THE QUESTION, AND IT USED NOT TO EXIST. The warning was
    /// driven by BackgroundAllowed alone - and not holding Android's exemption is
    /// the default state of every phone, so the screen warned everybody for ever.
    /// It now needs BOTH: no exemption AND a make known to do it.
    /// <para>
    /// TRUE BY DEFAULT HERE, so the tests that are about the warning keep saying
    /// what they already said - they set BackgroundAllowed = false to describe a
    /// phone that kills background work, and this is the other half of that
    /// description. A test about a well-behaved phone sets it false.
    /// </para>
    /// </remarks>
    public bool BackgroundKillerMake { get; set; } = true;

    public Task<bool> BackgroundAtRiskAsync(CancellationToken ct = default)
        => Task.FromResult(!BackgroundAllowed && BackgroundKillerMake);

    /// <summary>Whether the app is approved to use CircleAI. True by default, so the
    /// approval row stays hidden and a test that is about something else is not
    /// perturbed by it; set false to render that row.</summary>
    public bool LinkApproved { get; set; } = true;

    public Task<bool> LinkApprovedAsync(CancellationToken ct = default)
        => Task.FromResult(LinkApproved);

    /// <summary>Records that approval was asked for, and grants it.</summary>
    public bool ApprovalAsked { get; private set; }

    public Task<bool> ApproveLinkAsync(CancellationToken ct = default)
    {
        ApprovalAsked = true;
        LinkApproved = true;
        return Task.FromResult(true);
    }
}

/// <summary>Settings held in memory, so a test can put the app in Translator mode.</summary>
internal sealed class FakeSettings : ISettings
{
    public AppSettings Settings { get; set; } = new();

    public Task<AppSettings> LoadAsync(CancellationToken ct = default)
        => Task.FromResult(Settings);

    public Task SaveAsync(AppSettings settings, CancellationToken ct = default)
    {
        Settings = settings;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<StoredDocument>> DocumentsAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<StoredDocument>>([]);

    public Task DeleteDocumentAsync(string path, CancellationToken ct = default)
        => Task.CompletedTask;

    public Task<string?> ServiceSettingAsync(
        string service, string key, string? fallback = null, CancellationToken ct = default)
        => Task.FromResult(fallback);

    public Task SetServiceSettingAsync(
        string service, string key, string? value = null, CancellationToken ct = default)
        => Task.CompletedTask;
}

/// <summary>A conversation that never starts, so a test drives the mark itself.</summary>
/// <remarks>
/// The tests here are about what the marks DRAW for a given state, not about
/// running a turn - so this reports nothing and the test sets VoiceMark directly.
/// That keeps the assertion on the thing that broke.
/// </remarks>
internal sealed class FakeConversation : IConversation
{
    /// <summary>Whether a turn can run at all - Home greets instead when it cannot.</summary>
    public bool Ready { get; init; }

    public Task<BrainState> StateAsync(CancellationToken ct = default)
        => Task.FromResult(new BrainState(Ready, Ready ? "" : "no brain in a test"));

    /// <summary>What the transcriber will claim to have heard, if anything.</summary>
    public string? Heard { get; init; }

    /// <summary>True once a turn was cancelled - the routed case.</summary>
    public bool WasCancelled { get; private set; }

    /// <summary>How many turns have been taken.</summary>
    /// <remarks>
    /// Counted because a wake now opens a CONVERSATION rather than buying one
    /// turn, and "did it carry on listening" is a question about how many times
    /// this was called.
    /// </remarks>
    public int Turns { get; private set; }

    /// <summary>Turns after which the fake stops hearing anything.</summary>
    /// <remarks>
    /// A conversation ends when somebody stops talking, so a fake that always
    /// hears something can only ever test the ceiling. This is how a test says
    /// "they said two things and then stopped".
    /// </remarks>
    public int HearsForTurns { get; init; } = int.MaxValue;

    public async Task TurnAsync(IProgress<TurnState> updates, CancellationToken ct = default)
    {
        var hearsThisTurn = Turns < HearsForTurns;
        Turns++;

        updates.Report(new TurnState(TurnPhase.Listening));

        if (!hearsThisTurn)
        {
            updates.Report(new TurnState(TurnPhase.Idle, Detail: "I did not catch that."));
            return;
        }


        if (Heard is { Length: > 0 })
            updates.Report(new TurnState(TurnPhase.Thinking, Heard: Heard));

        // The real turn goes on to answer here. A routed turn is cancelled during
        // the report above, so this is where that shows up.
        //
        // LONG ENOUGH FOR THE ROUTER TO GET A WORD IN, and that is not a fudge.
        // Progress<T>.Report MARSHALS to the renderer's dispatcher - it does not
        // run the handler inline - so the Observe call that cancels this turn
        // happens on a later tick. At 20ms the delay could finish first, the
        // turn completed normally, and WasCancelled stayed false FOREVER: a race
        // no timeout can rescue, which is why raising the wait from 1s to 5s to
        // 15s kept failing at whatever number it was given.
        //
        // A real turn spends seconds in the model after reporting what it heard,
        // so a fake that reports and finishes in the same breath is not a faster
        // version of the product - it is a different one. Only the routed case
        // needs the room; a silent turn stays quick so the rest of the suite
        // does not pay for this.
        // 250ms, not 1000. A second was long enough to close the race and long
        // enough to open another one: the tests that wait for a turn to FINISH
        // do so inside bunit's one-second default, so a turn that took exactly
        // that long started failing them instead. Far more than a dispatcher
        // tick, comfortably less than the window anything waits in.
        var thinking = Heard is { Length: > 0 } ? 250 : 20;

        try { await Task.Delay(thinking, ct); }
        catch (OperationCanceledException) { WasCancelled = true; throw; }

        updates.Report(new TurnState(TurnPhase.Idle));
    }

    /// <summary>What a press of "Say it" goes through, for a test that says when; nothing is heard otherwise.</summary>
    public Func<IProgress<TurnState>, CancellationToken, Task<string?>>? Dictates { get; init; }

    public Task<string?> DictateAsync(
        IProgress<TurnState> updates, CancellationToken ct = default, string? language = null)
        => Dictates?.Invoke(updates, ct) ?? Task.FromResult<string?>(null);

    /// <summary>What a session should hand back, and what it was asked for.</summary>
    /// <remarks>
    /// The silence window is recorded because it is the one setting the screen
    /// has to choose deliberately - a meeting and a question want different
    /// numbers, and a screen that passed the default for both would be wrong for
    /// one of them.
    /// </remarks>
    public string SessionText { get; init; } = "";

    /// <summary>What each session in turn hands back, for a test that needs them to differ (Carry on).</summary>
    /// <remarks>The last one repeats if there are more sessions than texts; null means <see cref="SessionText"/>.</remarks>
    public IReadOnlyList<string>? SessionTexts { get; init; }

    public double? SessionSilenceMs { get; private set; }
    public int Sessions { get; private set; }

    public async Task<string> SessionAsync(
        IProgress<TurnState> updates, CancellationToken ct = default,
        string? language = null, double silenceMs = 5000)
    {
        Sessions++;
        SessionSilenceMs = silenceMs;

        updates.Report(new TurnState(TurnPhase.Listening, Language: language));

        // Runs until stopped, the way a real one does.
        try { await Task.Delay(Timeout.Infinite, ct); }
        catch (OperationCanceledException) { WasCancelled = true; }

        var text = SessionTexts is { Count: > 0 } texts ? texts[Math.Min(Sessions, texts.Count) - 1] : SessionText;
        updates.Report(new TurnState(TurnPhase.Idle, Heard: text, Language: language));
        return text;
    }

    public Task SayAsync(string text, string? language = null, CancellationToken ct = default)
        => Task.CompletedTask;

    /// <summary>How many times the app asked for a warm-up.</summary>
    public int Prepared { get; private set; }

    public Task<string> PrepareAsync(
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        Prepared++;
        progress?.Report("Opening the ears");
        return Task.FromResult("ears: open; voice: ready");
    }

    public Task HeardAsync(string heard, CancellationToken ct = default)
        => Task.CompletedTask;

    public Task<string?> SeeAsync(
        string prompt, byte[] image, Action<string>? onToken = null, CancellationToken ct = default)
        => Task.FromResult<string?>(null);

    public Task<Transcript> TranscribeFileAsync(
        string path, string? language = null,
        IProgress<double>? progress = null, CancellationToken ct = default)
    {
        progress?.Report(1.0);
        return Task.FromResult(Transcribed);
    }

    /// <summary>What TranscribeFileAsync hands back. Nothing, unless a test sets it.</summary>
    public Transcript Transcribed { get; set; } = Transcript.Nothing;

    public string AsSubtitles(Transcript transcript, SubtitleFormat format = SubtitleFormat.SubRip)
        => string.Join("\n", transcript.Lines.Select(l => l.Text));

    /// <summary>Echoes the ask, so a test can see the pair it was given.</summary>
    public Task<string> TranslateAsync(
        string text, string fromTag, string toTag, CancellationToken ct = default)
    {
        Translated.Add((text, fromTag, toTag));
        if (TranslateFails is { } why) return Task.FromException<string>(why);
        if (TranslateHeld is { } held) return held.Task;
        return Task.FromResult(TranslatesTo ?? $"[{toTag}] {text}");
    }

    /// <summary>What TranslateAsync throws, as the link throws a refusal. Null answers.</summary>
    public Exception? TranslateFails { get; set; }

    /// <summary>When set, a translation that takes as long as the test does: it ends when this does.</summary>
    public TaskCompletionSource<string>? TranslateHeld { get; set; }

    /// <summary>Every translation asked for, in order.</summary>
    public List<(string Text, string From, string To)> Translated { get; } = [];

    /// <summary>What TranslateAsync returns, when a test wants a fixed answer.</summary>
    public string? TranslatesTo { get; set; }
}

/// <summary>Nothing was shared into the app.</summary>
internal sealed class FakeShareTarget : IShareTarget
{
    public bool HasPending => false;
    public string? Take() => null;
}

/// <summary>A resident assistant that is switched off and stays off.</summary>
internal sealed class FakeResidentAssistant : IResidentAssistant
{
    /// <summary>Whether it is holding the microphone, and whether Start works.</summary>
    public bool IsListening { get; private set; }
    public bool StartSucceeds { get; init; } = true;
    public int Starts { get; private set; }

    public event EventHandler<string>? Woke;

    /// <summary>Lets a test raise a wake the way the service would.</summary>
    public void RaiseWoke(string phrase) => Woke?.Invoke(this, phrase);

    private static ResidentStatus Off =>
        new(ResidentState.Off, "Not listening", "");

    public Task<ResidentStatus> StartAsync(CancellationToken ct = default)
    {
        Starts++;
        IsListening = StartSucceeds;
        return Task.FromResult(StartSucceeds
            ? new ResidentStatus(ResidentState.Listening, "Listening", "")
            : new ResidentStatus(ResidentState.Failed, "Not listening",
                "This phone stops it in the background. Allow it there."));
    }
    /// <summary>Stops, and actually stops.</summary>
    /// <remarks>
    /// IT RETURNED THE OFF STATUS AND LEFT IsListening TRUE. Start set the flag
    /// and Stop did not clear it, so this fake could only ever go one way -
    /// and any test that switched the listener off was quietly asserting
    /// against a listener that was still on. It made a real staleness bug in
    /// Settings look like a broken test.
    /// </remarks>
    public Task<ResidentStatus> StopAsync(CancellationToken ct = default)
    {
        IsListening = false;
        return Task.FromResult(Off);
    }

    public Task<ResidentStatus> ResumeAsync(CancellationToken ct = default) => Task.FromResult(Off);

    /// <summary>How many times the listener was asked to catch up.</summary>
    /// <remarks>
    /// COUNTED RATHER THAN IGNORED, because the bug this exists for is a call
    /// that never happened: choosing a phrase wrote the settings table and the
    /// keywords file and told the listener nothing, so the microphone went on
    /// hearing the old name. A fake that silently returned would let that come
    /// back.
    /// </remarks>
    public int Refreshes { get; private set; }

    public Task<ResidentStatus> RefreshAsync(CancellationToken ct = default)
    {
        Refreshes++;
        return Task.FromResult(IsListening
            ? new ResidentStatus(ResidentState.Listening, "Listening", "")
            : Off);
    }
}

/// <summary>A phone that says where it is, so a pair can be tested.</summary>
internal sealed class FakeWhereAmI : IWhereAmI
{
    public Whereabouts Whereabouts { get; init; } =
        new("ZA", CountrySource.Locale, "ZA");

    public Whereabouts Locate() => Whereabouts;
}

/// <summary>A spoken language that answers whatever the test set.</summary>
internal sealed class FakeSpokenLanguage : ISpokenLanguage
{
    public string Current { get; set; } = "en";
    public IReadOnlyList<string> Suggested => [Current];
    public string? Chosen { get; private set; }
    public void Choose(string tag) { Chosen = tag; Current = tag; }
    public void ClearChoice() => Chosen = null;
}

/// <summary>A brain that answers with whatever the test decided.</summary>
/// <remarks>
/// The interpreter asks it to translate, so the "translation" a test asserts on
/// is simply what this returns. That keeps the assertions about the SCREEN -
/// which side a line lands on, what happens when it fails - rather than about a
/// model nobody can pin.
/// </remarks>
internal sealed class FakeBrain : IBrain
{
    /// <summary>Settable so a test can assert the screen RESIZES to what it is told.</summary>
    public int MaxImageEdge { get; init; } = 512;

    /// <summary>What the agentic second pass answers, and whether it ran.</summary>
    public string ToolAnswer { get; init; } = "";

    /// <summary>How many times the caller fell back to the tool path.</summary>
    public int ToolTurns { get; private set; }

    public Task<string> AskWithToolsAsync(string prompt, CancellationToken ct = default)
    {
        ToolTurns++;
        return Task.FromResult(ToolAnswer);
    }

    public string Answer { get; init; } = "translated";
    public bool Ready { get; init; } = true;
    public Exception? Throws { get; init; }

    /// <summary>How many times anything asked this brain how it is.</summary>
    /// <remarks>
    /// MainLayout asks once when the app opens, because binding is what starts the
    /// service and nobody should have to press Turn it on. OnByDefaultTests counts
    /// it; everything else ignores it.
    /// </remarks>
    public int StateAsks;

    /// <summary>Report cold for this many asks before going ready.</summary>
    /// <remarks>
    /// A MODEL LOAD IS NOT INSTANT and the loading screen now waits for it - thirteen
    /// to twenty-three seconds on a P30, nineteen for a 2B on a Tensor G2. A fake
    /// that is ready on the first ask cannot show that the screen waits at all.
    /// </remarks>
    public int ColdForAsks { get; init; }

    public Task<BrainState> StateAsync(CancellationToken ct = default)
    {
        var n = System.Threading.Interlocked.Increment(ref StateAsks);
        var ready = Ready && n > ColdForAsks;
        return Task.FromResult(new BrainState(
            ready, ready ? "" : Ready ? "loading the model" : "no brain in a test"));
    }

    /// <summary>How many questions actually reached the brain.</summary>
    /// <remarks>
    /// Chat used to return SILENTLY from Send when the brain reported not-ready,
    /// so a person pressed Send and nothing happened at all. Counting the asks is
    /// the only way to tell "it answered badly" from "it was never asked".
    /// </remarks>
    public int Asks;

    /// <remarks>
    /// DELIBERATELY IGNORES <see cref="Ready"/>. Asking is what starts a real
    /// brain - the bind is AutoCreate - so a fake that refused while not ready
    /// would be modelling the bug rather than the service.
    /// </remarks>
    public Task<string> AskAsync(
        string prompt, Action<string>? token = null, CancellationToken ct = default)
    {
        System.Threading.Interlocked.Increment(ref Asks);
        if (Throws is not null) return Task.FromException<string>(Throws);

        // IT STREAMS, BECAUSE THE REAL ONE DOES AND THE SCREENS ONLY READ THE
        // STREAM. Chat fills its bubble from the token callback and DELETES the
        // bubble in its finally when nothing arrived - so a fake that only
        // returned a value made the whole reply disappear, and a test asserting
        // the answer was on screen failed against correct screen code.
        token?.Invoke(Answer);
        return Task.FromResult(Answer);
    }

    /// <summary>What SeeAsync throws, when a test wants a picture to fail. Null answers.</summary>
    public Exception? SeeThrows { get; init; }

    public Task<string> SeeAsync(
        string question, byte[] image,
        Action<string>? token = null, CancellationToken ct = default)
        => SeeThrows is null ? Task.FromResult(Answer) : Task.FromException<string>(SeeThrows);
}

/// <summary>A phone, as far as any screen can tell.</summary>
internal sealed class FakeFormFactor : IFormFactor
{
    public string GetFormFactor() => "Phone";
    public string GetPlatform() => "Test";
    public bool IsOnDevice { get; init; } = true;
}

/// <summary>A music maker that can, so the page renders its working half.</summary>
/// <remarks>
/// NoMusic WOULD ALSO RESOLVE, and would test the wrong thing: Available is
/// false on it, so every assertion about moods, making and sharing would pass
/// against a screen showing "not on this phone".
/// </remarks>
internal sealed class FakeMusic : IMakesMusic
{
    /// <summary>Whether the screen should offer to make anything.</summary>
    public bool Available { get; init; } = true;

    /// <summary>What MakeAsync hands back, or null for "could not".</summary>
    public string? Made { get; init; } = "/tmp/bed-Calm.wav";

    /// <summary>Whether the share sheet finds anything that takes a WAV.</summary>
    public bool ShareWorks { get; init; } = true;

    /// <summary>What was asked for, so a test can check the screen asked at all.</summary>
    public List<MusicMood> Asked { get; } = [];

    /// <summary>What the screen asked to send, in order.</summary>
    public List<string> Shared { get; } = [];

    public IReadOnlyList<MusicMood> Moods { get; } = [.. Enum.GetValues<MusicMood>()];

    public Task<string?> MakeAsync(
        MusicMood mood, TimeSpan length, CancellationToken ct = default)
    {
        Asked.Add(mood);
        return Task.FromResult(Made);
    }

    public Task<bool> ShareAsync(string path, CancellationToken ct = default)
    {
        Shared.Add(path);
        return Task.FromResult(ShareWorks);
    }
}

/// <summary>A player that records what it was asked for rather than playing it.</summary>
internal sealed class FakePlayer : IPlaysMedia
{
    /// <summary>What the screen handed over, in order.</summary>
    public List<string> Played { get; } = [];

    /// <summary>What to report back.</summary>
    public PlayResult Result { get; init; } = PlayResult.Playing;

    public Task<PlayResult> PlayAsync(string what, CancellationToken ct = default)
    {
        Played.Add(what);
        return Task.FromResult(Result);
    }
}

/// <summary>A phone with both halves and nothing to say about it.</summary>
/// <remarks>
/// COMPLETE BY DEFAULT, so PairingNotice renders nothing and every other page's
/// tests read what they were always reading. A test that wants the missing-brain
/// case registers its own after WireEverything - last one wins.
/// </remarks>
internal sealed class FakePairing : IAppPairing
{
    public PairingFacts Facts { get; init; } = new(Complete: true, MayInstall: true, CanOffer: false);
    public IReadOnlyList<OfferableApp> Offerable { get; init; } = [];

    public Task<bool> OfferAsync(CancellationToken ct = default) => Task.FromResult(true);
    public bool OpenInstallPermission() => true;
}
