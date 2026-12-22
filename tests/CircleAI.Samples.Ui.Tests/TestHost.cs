// TestHost.cs
//
// Every service every screen injects, in one place.
//
// SO THAT A SCREEN CANNOT BE ADDED WITHOUT SOMEBODY NOTICING WHAT IT NEEDS.
// Settings.razor injected IResidentAssistant and the web head never registered
// it, so that page threw rather than rendered on one of the three heads - found
// by hand, months later, by grepping. A container that has to hold everything is
// where that becomes a compile-or-fail-fast problem instead.

using Bunit;
using CircleAI.Assistant;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CircleAI.Samples.Ui.Tests;

/// <summary>A healing view that answers with whatever the test put in it.</summary>
internal sealed class FakeHealingView : IHealingView
{
    public HealthSummary Health { get; set; } = new(0, 0, 0, null, AutonomyLevel.AutoFixSafe);
    public IReadOnlyList<HealingItem> Healed { get; init; } = [];
    public IReadOnlyList<HealingItem> NeedsYou { get; init; } = [];

    /// <summary>The last autonomy a test set, so it can be asserted.</summary>
    public AutonomyLevel? SetTo { get; private set; }
    /// <summary>The last id a test marked handled.</summary>
    public string? HandledId { get; private set; }

    public event Action? Changed;

    public Task<HealthSummary> HealthAsync(CancellationToken ct = default) => Task.FromResult(Health);
    public Task<IReadOnlyList<HealingItem>> HealedAsync(CancellationToken ct = default) => Task.FromResult(Healed);
    public Task<IReadOnlyList<HealingItem>> NeedsYouAsync(CancellationToken ct = default) => Task.FromResult(NeedsYou);
    public Task<AutonomyLevel> AutonomyAsync(CancellationToken ct = default) => Task.FromResult(Health.Autonomy);
    public Task SetAutonomyAsync(AutonomyLevel level, CancellationToken ct = default)
    { SetTo = level; Changed?.Invoke(); return Task.CompletedTask; }
    public Task MarkHandledAsync(string id, CancellationToken ct = default)
    { HandledId = id; Changed?.Invoke(); return Task.CompletedTask; }

    /// <summary>How many times a self-check was run, so a test can assert it.</summary>
    public int SelfChecks { get; private set; }

    /// <summary>What a check waits for, the way a real one waits for the brain; done at once unless a test says.</summary>
    public Func<Task>? SelfCheckTakes { get; set; }

    public async Task RunSelfCheckAsync(CancellationToken ct = default)
    {
        SelfChecks++;
        if (SelfCheckTakes is { } takes) await takes();
        Changed?.Invoke();
    }
}

internal sealed class FakeCareer : ICareerInterview
{
    /// <summary>The last answer stored, so a test can assert which wording was kept.</summary>
    public string? Stored { get; private set; }

    public Task<CareerStep> StepAsync(CancellationToken ct = default)
        => Task.FromResult(new CareerStep("What do you do?", "so it can help", false, false));
    public Task AnswerAsync(string text, CancellationToken ct = default) { Stored = text; return Task.CompletedTask; }
    public Task<KeptAnswer?> KeepAsync(string text, CancellationToken ct = default)
    {
        Stored = text;
        return Task.FromResult<KeptAnswer?>(new KeptAnswer("What do you do?", text, "Headline"));
    }
    public Task RewordAsync(KeptAnswer kept, string better, CancellationToken ct = default) { Stored = better; return Task.CompletedTask; }
    public Task<IReadOnlyList<CvLine>> PreviewAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<CvLine>>([]);
    public Task<string> ProgressAsync(CancellationToken ct = default) => Task.FromResult("");
    public Task<string> SaveAsync(CancellationToken ct = default) => Task.FromResult("");
}

internal sealed class FakeTailor : IJobSpecTailor
{
    public Task<TailorResult> TailorAsync(
        string advert, IProgress<string>? progress = null, CancellationToken ct = default)
        => Task.FromResult(new TailorResult(false, "no model in a test"));
}

/// <summary>Offers no wording help, so a test drives the answer itself.</summary>
/// <remarks>
/// SYNCHRONOUS ON PURPOSE: like every fake here it answers with Task.FromResult and
/// never yields, so a screen that awaits it renders exactly as it does on a phone
/// whose model has nothing to add. A fake that forced a real yield would make the
/// screen render before its data and flake under the suite's parallel load.
/// </remarks>
internal sealed class FakeArticulator : ICareerArticulator
{
    /// <summary>What to propose. Null (the default) is "no wording help", as on a
    /// phone whose model has nothing to add; a test that wants the offer sets it.</summary>
    public string? Suggestion { get; init; }

    public Task<string?> SuggestAsync(string rawAnswer, CancellationToken ct = default)
        => Task.FromResult(Suggestion);
}

internal sealed class FakeProfile : IProfile
{
    public Task<Profile> LoadAsync(CancellationToken ct = default)
        => Task.FromResult(new Profile([], [], 0, "nothing yet"));
    public Task SetAsync(string key, string value, CancellationToken ct = default) => Task.CompletedTask;
    public Task RemoveAsync(string section, long id, CancellationToken ct = default) => Task.CompletedTask;
    public Task ForgetAsync(CancellationToken ct = default) => Task.CompletedTask;
}

internal sealed class FakeDeviceFacts : IDeviceFacts
{
    /// <summary>What the abilities list should report.</summary>
    public IReadOnlyList<AbilityRow> Abilities { get; init; } = [];

    public Task<IReadOnlyList<AbilityRow>> AbilitiesAsync(CancellationToken ct = default)
        => Task.FromResult(Abilities);
    public Task<PhoneFacts> PhoneAsync(CancellationToken ct = default)
        => Task.FromResult(new PhoneFacts([], []));
    public Task<string> TurnOnAsync(
        string title, IProgress<string>? progress = null, CancellationToken ct = default)
        => Task.FromResult("nothing to turn on in a test");

    /// <summary>What the storage screen should report. None by default, so the
    /// footprint block is absent unless a test opts in.</summary>
    public StorageReport Storage { get; init; } = StorageReport.None;

    /// <summary>How many times the cache was asked to be freed.</summary>
    public int Reclaims { get; private set; }

    public Task<StorageReport> StorageAsync(CancellationToken ct = default)
        => Task.FromResult(Storage);
    public Task<string> ReclaimStorageAsync(CancellationToken ct = default)
    {
        Reclaims++;
        return Task.FromResult("Freed 40 MB.");
    }
}

internal sealed class FakeWakePhrases : IWakePhrases
{
    public Task<IReadOnlyList<WakePhraseOption>> ForAsync(string language, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<WakePhraseOption>>([]);
    public Task<WakePhraseResult> CheckAsync(string language, string phrase, CancellationToken ct = default)
        => Task.FromResult(new WakePhraseResult(false, WakePhraseQuality.Unusable, "test"));
    public Task<WakePhraseResult> AddAsync(string language, string phrase, CancellationToken ct = default)
        => Task.FromResult(new WakePhraseResult(false, WakePhraseQuality.Unusable, "test"));
    public Task ChooseAsync(string language, string phrase, CancellationToken ct = default) => Task.CompletedTask;
    public Task RemoveAsync(string language, string phrase, CancellationToken ct = default) => Task.CompletedTask;
}

internal sealed class FakeWakeWord : IWakeWord
{
    public Task ListenAsync(IProgress<WakeStatus> updates, CancellationToken ct) => Task.CompletedTask;
    public Task<bool> RequestMicrophoneAsync(bool quietly = false) => Task.FromResult(true);
}

/// <summary>A container holding every service the shared UI can ask for.</summary>
internal static class TestHost
{
    /// <summary>
    /// Register everything, so a page can be rendered without knowing what it needs.
    /// </summary>
    /// <remarks>
    /// DELIBERATELY EVERYTHING, not the minimum each test needs. A page that
    /// starts injecting something new should fail here loudly and once, rather
    /// than in whichever unrelated test happened to render it.
    /// </remarks>
    public static void WireEverything(this TestContext ctx)
    {
        var s = ctx.Services;
        s.AddSingleton(new VoiceMark());
        s.AddSingleton<IConversation>(new FakeConversation());
        s.AddSingleton<IShareTarget>(new FakeShareTarget());
        s.AddSingleton<IAppPairing>(new FakePairing());
        // MainLayout starts the brain on open - on by default, never by a button.
        s.AddSingleton<IBrain>(new FakeBrain());
        s.AddSingleton<IResidentAssistant>(new FakeResidentAssistant());
        s.AddSingleton<IVoiceHost>(new FakeVoiceHost
        {
            Catalogue = [new VoiceRow("en", 1), new VoiceRow("ja", 1), new VoiceRow("zu", 1)],
        });
        s.AddSingleton<ISetup>(new FakeSetup());
        s.AddSingleton<ISettings>(new FakeSettings());
        s.AddSingleton<ISpokenLanguage>(new FakeSpokenLanguage());
        s.AddSingleton<IWhereAmI>(new FakeWhereAmI());
        s.AddSingleton<IWiringProbe>(new BrowserWiringProbeStub());
        s.AddSingleton<IBrain>(new FakeBrain());
        s.AddSingleton<IFormFactor>(new FakeFormFactor());
        s.AddSingleton<ICareerInterview>(new FakeCareer());
        s.AddSingleton<IJobSpecTailor>(new FakeTailor());
        s.AddSingleton<ICareerArticulator>(new FakeArticulator());
        s.AddSingleton<IProfile>(new FakeProfile());
        s.AddForgetMe();
        s.AddSingleton<IDeviceFacts>(new FakeDeviceFacts());
        s.AddSingleton<IWakePhrases>(new FakeWakePhrases());
        s.AddSingleton<IWakeWord>(new FakeWakeWord());

        // TryAdd, so a test that cares about Wolverine registers its own configured
        // FakeHealingView BEFORE calling this and keeps it; every other page (and
        // EveryPageRenders) gets this empty default.
        s.TryAddSingleton<IHealingView>(new FakeHealingView());

        // THE THREE NOTHING REGISTERED, WHICH IS WHY THREE PAGES HAD NO TESTS.
        // Music injects IMakesMusic and IPlaysMedia and Transcribe injects
        // IKeepsTranscripts; none of the three was here, so those pages could not
        // be built by this container at all - and the hand-written list of pages
        // in EveryPageRendersTests simply did not mention them. Two ways of not
        // noticing, pointing at each other.
        s.AddSingleton<IMakesMusic>(new FakeMusic());
        s.AddSingleton<IPlaysMedia>(new FakePlayer());

        // The real null object, because a browser tab genuinely has nowhere to
        // keep somebody's meeting - so this is the head's actual answer, not a
        // stand-in for one.
        s.AddSingleton<IKeepsTranscripts>(KeepsNoTranscripts.Instance);

        // BUILT THE SAME WAY THE APP BUILDS IT. Handing the tests a
        // hand-assembled registry would let the app ship with a different set of
        // capabilities from the one every test passes against - which is the
        // exact shape of the bug this file's own header describes.
        s.AddSingleton(CapabilityRegistry.For(new FakeBrain(), new FakeSettings()));

        // THE CONVERSATION STORE, BUILT THE SAME WAY THE APP BUILDS IT. MainLayout
        // takes IDispatcher and IState<ConversationState>, and Routes.razor hosts
        // the StoreInitializer - so without this every test that renders a layout
        // fails on a missing dependency rather than on anything it was testing.
        //
        // No IRemembers here: AddConversationStore falls back to RemembersNothing,
        // which is what a test wants. A test that cares about the memory loop
        // registers its own fake BEFORE calling this and keeps it.
        s.AddConversationStore();

        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
    }
}
