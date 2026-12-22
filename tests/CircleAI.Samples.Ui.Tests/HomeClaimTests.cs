// HomeClaimTests.cs
//
// What the home screen PROMISES has to come from what the host can do.
//
// "78 languages, spoken out loud" sat on the home screen of a build that could
// speak one. The number was never a lie about the catalogue - it was a true
// count of catalogue rows, printed as though it were a count of working voices,
// on a head whose phonemizer was never wired. Nothing reconciled the two, and
// nothing could: the claim had one owner and the capability had another.
//
// These pin the claim to its source. They cannot catch an unwired phonemizer -
// that is what the wiring probe is for - but they do catch the claim being
// invented, hard-coded, or kept after the host stops backing it.

using Bunit;
using CircleAI.Assistant;
using CircleAI.Samples.Shared.Pages;
using Microsoft.Extensions.DependencyInjection;

namespace CircleAI.Samples.Ui.Tests;

// Alias, inside the namespace. These are page components and, since 3.8.0,
// also namespaces in the single CircleAI assembly; an enclosing namespace
// beats a using-alias declared outside it.
using Home = CircleAI.Samples.Shared.Pages.Home;

// One after the other with PairingNoticeTests: both bring the app back (AppLifecycle), and every screen alive hears it.
[Collection("the app comes back")]
public class HomeClaimTests : TestContext
{
    private void Wire(
        IReadOnlyList<VoiceRow>? catalogue = null,
        VoiceAvailability availability = VoiceAvailability.OnDevice,
        AppMode mode = AppMode.Assistant,
        ReadyStage stage = ReadyStage.Ready)
    {
        Services.AddSingleton(new VoiceMark());
        Services.AddSingleton(CapabilityRegistry.For(new FakeBrain(), new FakeSettings()));
        // MainLayout takes IDispatcher and IState<ConversationState>; a
        // hand-rolled DI that skips the store fails on a missing dependency
        // rather than on whatever it was testing.
        Services.AddConversationStore();
        Services.AddSingleton<IConversation>(new FakeConversation());
        // Home shows PairingNotice, which asks whether the other half of Circle AI
        // is installed. Complete by default here, so it renders nothing.
        Services.AddSingleton<IAppPairing>(_pairing);
        Services.AddSingleton<IVoiceHost>(new FakeVoiceHost
        {
            Catalogue = catalogue ?? [],
            Availability = availability,
        });
        Services.AddSingleton<ISetup>(new FakeSetup
        {
            Readiness = new Readiness(stage, "Tap and talk", "", stage == ReadyStage.Ready),
        });
        Services.AddSingleton<ISettings>(new FakeSettings { Settings = new AppSettings(Mode: mode) });
        Services.AddSingleton<ISpokenLanguage>(new FakeSpokenLanguage());
        Services.AddSingleton<IWhereAmI>(new FakeWhereAmI());
    }

    private IAppPairing _pairing = new FakePairing();

    private static VoiceRow[] Voices(params string[] tags)
        => tags.Select(t => new VoiceRow(t, 1024)).ToArray();

    /// <summary>A phone with the app and not the service, and a release page that has it.</summary>
    private sealed class HalfAPhone : IAppPairing
    {
        public int Fetches { get; private set; }
        public PairingFacts Facts { get; set; } = new(Complete: false, MayInstall: true, CanOffer: false);
        public IReadOnlyList<OfferableApp> Offerable => [];
        public Task<bool> OfferAsync(CancellationToken ct = default) => Task.FromResult(false);
        public bool OpenInstallPermission() => false;
        public Task<ServiceOffer?> FindServiceAsync(CancellationToken ct = default) => Task.FromResult<ServiceOffer?>(new ServiceOffer("3.9.4", 76_926_696));
        public Task<InstallStep> InstallServiceAsync(IProgress<double>? progress = null, CancellationToken ct = default)
        {
            Fetches++;
            return Task.FromResult(InstallStep.AskingThePhone);
        }
    }

    [Fact]
    public void Without_its_brain_the_circle_says_so_and_pressing_it_fetches_it()
    {
        // ON ANGELDUST ON 2026-12-17 it read "Pick a language to hear - the shared CircleAI voice, over the cross-app link",
        // and pressing it went to a list of languages nothing there could speak.
        var phone = new HalfAPhone();
        _pairing = phone;
        Wire(availability: VoiceAvailability.Unavailable, stage: ReadyStage.NeedsSetup);

        var home = RenderComponent<Home>();
        home.WaitForAssertion(() => Assert.Contains("Circle AI Service, 77 MB", home.Markup));
        Assert.Contains("It needs its brain first", home.Markup);
        Assert.DoesNotContain("cross-app link", home.Markup);
        Assert.DoesNotContain("Pick a language", home.Markup);

        home.Find("button.hero").Click();
        home.WaitForAssertion(() => Assert.Equal(1, phone.Fetches));
        home.WaitForAssertion(() => Assert.Contains("Its brain is on its way", home.Markup));
        Assert.DoesNotContain("Tap to add it", home.Markup);    // it said so all the while it was being added

        phone.Facts = new(Complete: true, MayInstall: true, CanOffer: false);
        AppLifecycle.RaiseResumed();
        home.WaitForAssertion(() => Assert.DoesNotContain("It needs its brain first", home.Markup));
        Assert.DoesNotContain("not on this phone yet", home.Markup);
    }

    [Fact]
    public void Counts_the_voices_the_host_actually_offers()
    {
        Wire(Voices("en", "zu", "af"));

        var home = RenderComponent<Home>();

        Assert.Contains("3 languages, spoken out loud", home.Markup);
    }

    [Fact]
    public void Claims_no_number_when_the_host_offers_none()
    {
        // THE HEDGE IS THE HONEST ANSWER. A host with nothing catalogued must not
        // print "0 languages, spoken out loud", and must not fall back to a
        // remembered number from a different device.
        Wire(catalogue: []);

        var home = RenderComponent<Home>();

        Assert.DoesNotContain("languages, spoken out loud", home.Markup);
        Assert.Contains("Spoken out loud, in your language", home.Markup);
    }

    [Fact]
    public void The_number_is_never_hard_coded()
    {
        // Two hosts, two numbers, same component. A constant would pass the first
        // assertion in this file and fail here, which is the point of having it.
        Wire(Voices("en", "zu"));

        var home = RenderComponent<Home>();

        Assert.Contains("2 languages, spoken out loud", home.Markup);

        // "78" alone matches SVG path coordinates inside the mark, so the
        // assertion has to name the CLAIM, not the digits.
        Assert.DoesNotContain("78 languages", home.Markup);
    }

    [Fact]
    public void A_head_that_cannot_speak_does_not_promise_speech()
    {
        // The web head has no on-device voice, and the claims are per host: a
        // shared component must not make the phone's promise on a browser.
        //
        // THIS TEST'S NAME WAS TRUE AND ITS ASSERTION WAS NOT. It checked one
        // claim - the one about working with no signal - and never looked at the
        // claim that actually says the app SPEAKS. So the browser head shipped
        // "75 languages, spoken out loud" four lines below its own caption
        // saying the page "lists them rather than speaking them", and this test
        // passed the whole time. Found by running the web head for the first
        // time, not by reading it.
        //
        // A test that checks the second of three things and is named for all
        // three is worse than no test: it occupies the space where the real one
        // would go.
        Wire(Voices("en", "zu", "af"), availability: VoiceAvailability.Unavailable);

        var home = RenderComponent<Home>();

        Assert.DoesNotContain("spoken out loud", home.Markup);
        Assert.DoesNotContain("Runs on the phone — works with no signal", home.Markup);

        // The COUNT is still honest - it is this host's own catalogue - so the
        // fix is the verb, not the number. Losing the number would be a second
        // wrong answer.
        Assert.Contains("3 languages", home.Markup);
    }

    [Fact]
    public void Translator_mode_changes_what_the_circle_offers()
    {
        // A MODE THAT CHANGES NOTHING ON THE SCREEN IT IS A MODE OF IS NOT A
        // MODE. Home used to know only one thing to do, so somebody could set the
        // app to Interpreter, come back, press the circle and get the assistant.
        Wire(Voices("en", "zu"), mode: AppMode.Translator);

        var home = RenderComponent<Home>();

        Assert.Contains("Tap to translate", home.Markup);
    }

    [Fact]
    public void Assistant_mode_offers_a_conversation_instead()
    {
        Wire(Voices("en", "zu"), mode: AppMode.Assistant);

        var home = RenderComponent<Home>();

        Assert.DoesNotContain("Tap to translate", home.Markup);
    }

    [Fact]
    public void An_unset_up_phone_is_not_invited_to_translate()
    {
        // Guarded by readiness for the same reason the headline is: an
        // interpreter with no model is a screen that cannot do the thing it just
        // offered.
        Wire(Voices("en", "zu"), mode: AppMode.Translator, stage: ReadyStage.NeedsSetup);

        var home = RenderComponent<Home>();

        Assert.DoesNotContain("Tap to translate", home.Markup);
    }

    [Fact]
    public void The_typing_way_in_is_a_picture_not_english_words()
    {
        // "Or type instead" was the one English sentence under the circle. It is the drawn keyboard
        // the Translate screen uses now, still going where it went and still named for a screen
        // reader - the words live on as its label, not as text on the glass.
        Wire(Voices("en"));

        var home = RenderComponent<Home>();

        var link = home.Find("a.type-link");
        Assert.NotNull(link.QuerySelector("svg"));
        Assert.Equal("", link.TextContent.Trim());
        Assert.Equal("Or type instead", link.GetAttribute("aria-label"));
        Assert.Equal("chat", link.GetAttribute("href"));
    }

    [Fact]
    public void The_circle_shows_a_turn_started_anywhere()
    {
        // Home's half of the same agreement the tab bar is held to.
        Wire(Voices("en"));
        var mark = Services.GetRequiredService<VoiceMark>();

        var home = RenderComponent<Home>();
        home.InvokeAsync(() => mark.Report(new TurnState(TurnPhase.Listening)));

        Assert.Contains("bm-listening", home.Markup);
    }
}
