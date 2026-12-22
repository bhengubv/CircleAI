// PairingNoticeTests.cs
//
// The screen that tells somebody half of this app is missing.
//
// It has two jobs that pull in opposite directions: say so unmissably when the
// brain is not there, and render NOTHING when everything is fine - because it sits
// at the top of Home, where furniture would be in the way every single day.
//
// AND SAYING SO IS NOT ENOUGH (2026-12-17). On AngelDust it named what was missing and left
// the person there. It looks on our release page now, offers what it found, fetches it and
// hands it to Android - so most of what is held here is where each of those can end.

using Bunit;
using CircleAI.Assistant;
using CircleAI.Samples.Shared.Components;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CircleAI.Samples.Ui.Tests;

// One after the other with HomeClaimTests: both bring the app back (AppLifecycle), and every screen alive hears it.
[Collection("the app comes back")]
public sealed class PairingNoticeTests : TestContext
{
    private sealed class FakePairing(PairingFacts facts, params OfferableApp[] offerable) : IAppPairing
    {
        public PairingFacts Facts { get; set; } = facts;
        public IReadOnlyList<OfferableApp> Offerable { get; } = offerable;
        public int Offers { get; private set; }
        public int PermissionOpens { get; private set; }

        /// <summary>What the release page answers with, in turn; the last for good.</summary>
        public Queue<ServiceOffer?> Page { get; } = new([new ServiceOffer("3.9.4", 76_926_696)]);
        public int Looks { get; private set; }
        public int Fetches { get; private set; }
        public int Stops { get; private set; }
        public TaskCompletionSource<InstallStep>? Coming { get; set; }
        public IProgress<double>? Told { get; private set; }
        public InstallStep Ends { get; set; } = InstallStep.AskingThePhone;
        public bool Installing { get; set; }

        public Task<ServiceOffer?> FindServiceAsync(CancellationToken ct = default)
        {
            Looks++;
            return Task.FromResult(Page.Count > 1 ? Page.Dequeue() : Page.Peek());
        }

        public Task<InstallStep> InstallServiceAsync(IProgress<double>? progress = null, CancellationToken ct = default)
        {
            Fetches++;
            Told = progress;
            return Coming?.Task.WaitAsync(ct) ?? Task.FromResult(Ends);
        }

        public void StopInstalling() => Stops++;

        public Task<bool> OfferAsync(CancellationToken ct = default)
        {
            Offers++;
            return Task.FromResult(true);
        }

        public bool OpenInstallPermission()
        {
            PermissionOpens++;
            return true;
        }
    }

    private IRenderedComponent<PairingNotice> Render(IAppPairing pairing)
    {
        Services.AddSingleton(pairing);
        return RenderComponent<PairingNotice>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_complete_phone_renders_nothing_at_all(bool canOffer)
    {
        // IT LIVES AT THE TOP OF HOME. Anything at all here is something every
        // person sees every day for no reason - including on a phone that COULD
        // pass Circle AI on, because offering to do that is a feature and features
        // live in Services, not stapled to the home screen.
        var page = Render(new FakePairing(new PairingFacts(true, true, canOffer)));

        Assert.Equal(string.Empty, page.Markup.Trim());
    }

    [Fact]
    public void A_missing_brain_is_named_and_explained()
    {
        var page = Render(new FakePairing(new PairingFacts(false, true, false)));

        // NAMED THE WAY THE PRODUCT NAMES IT, from one owner - so this and the
        // link's own refusal are plainly about the same thing.
        Assert.Contains(AssistantPairingCopy.Name, page.Markup);
        Assert.Contains("two parts", page.Markup);
    }

    [Fact]
    public void It_says_how_to_get_it_without_a_shop_or_a_signal()
    {
        // THE WHOLE POINT. A phone with nothing on it cannot reach a store or the
        // mesh; somebody handing over the file needs neither.
        var page = Render(new FakePairing(new PairingFacts(false, true, false)));

        Assert.Contains("Bluetooth", page.Markup);
        Assert.Contains("No shop, no account", page.Markup);
    }

    private static readonly PairingFacts Missing = new(false, MayInstall: true, CanOffer: false);

    private static string Button(IRenderedComponent<PairingNotice> page) => page.Find("button.pairing-go").TextContent.Trim();
    private static string Said(IRenderedComponent<PairingNotice> page) => page.Find(".pairing-step").TextContent.Trim();

    [Fact]
    public void It_finds_the_service_by_itself_and_offers_it_with_its_size()
    {
        var pairing = new FakePairing(Missing);
        var page = Render(pairing);

        page.WaitForAssertion(() => Assert.Equal("Install it", Button(page)));
        Assert.Equal(1, pairing.Looks);
        Assert.Equal(0, pairing.Fetches);                       // offered, not taken: 77 MB is the person's to say yes to
        Assert.Contains("Circle AI Service, 77 MB", Said(page));
    }

    [Fact]
    public void One_press_fetches_it_shows_how_far_it_is_and_ends_at_Androids_own_question()
    {
        var pairing = new FakePairing(Missing) { Coming = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var page = Render(pairing);
        page.WaitForElement("button.pairing-go").Click();

        page.WaitForAssertion(() => Assert.Equal("Stop", Button(page)));
        pairing.Told!.Report(0.425);
        page.WaitForAssertion(() => Assert.Equal("Downloading: 42%", Said(page)));
        Assert.Equal("42", page.Find("[role=progressbar]").GetAttribute("aria-valuenow"));

        pairing.Coming.SetResult(InstallStep.AskingThePhone);
        page.WaitForAssertion(() => Assert.Equal(AssistantPairingCopy.AskingThePhone, Said(page)));
        Assert.Equal(0, pairing.PermissionOpens);               // Android asks for its own switch, in place
    }

    [Fact]
    public void Stop_stops_it_and_it_can_be_pressed_again()
    {
        var pairing = new FakePairing(Missing) { Coming = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var page = Render(pairing);
        page.WaitForElement("button.pairing-go").Click();
        page.WaitForAssertion(() => Assert.Equal("Stop", Button(page)));

        page.Find("button.pairing-go").Click();
        Assert.Equal(1, pairing.Stops);
        pairing.Coming.SetResult(InstallStep.Stopped);
        page.WaitForAssertion(() => Assert.Equal("Install it", Button(page)));
    }

    [Fact]
    public void Back_from_Android_with_it_installed_the_notice_goes_and_without_it_the_offer_stands()
    {
        // THE COMPONENT NEVER WENT AWAY, so nothing used to ask again: the notice stayed up over a phone that had everything.
        var pairing = new FakePairing(Missing);
        var page = Render(pairing);
        page.WaitForElement("button.pairing-go").Click();
        page.WaitForAssertion(() => Assert.Equal(AssistantPairingCopy.AskingThePhone, Said(page)));

        AppLifecycle.RaiseResumed();
        page.WaitForAssertion(() => Assert.Contains("77 MB", Said(page)));
        Assert.Equal("Install it", Button(page));

        pairing.Facts = new PairingFacts(true, true, false);
        var nav = Services.GetRequiredService<Bunit.TestDoubles.FakeNavigationManager>();
        nav.NavigateTo("home");
        AppLifecycle.RaiseResumed();
        page.WaitForAssertion(() => Assert.Equal(string.Empty, page.Markup.Trim()));
        Assert.Equal(nav.BaseUri, nav.Uri);                     // from the start, as on a fresh phone: the models, the microphone

        nav.NavigateTo("home");
        AppLifecycle.RaiseResumed();                            // and only the once
        Assert.EndsWith("home", nav.Uri);
    }

    [Fact]
    public void With_no_signal_it_says_so_keeps_the_other_way_open_and_looks_again_when_asked_or_when_the_app_comes_back()
    {
        var pairing = new FakePairing(Missing);
        pairing.Page.Clear();
        foreach (var answer in new ServiceOffer?[] { null, null, new ServiceOffer("3.9.4", 76_926_696) }) pairing.Page.Enqueue(answer);
        var page = Render(pairing);

        page.WaitForAssertion(() => Assert.Equal(AssistantPairingCopy.Unreachable, Said(page)));
        Assert.Contains("Bluetooth", page.Markup);
        page.Find("button.pairing-go").Click();
        page.WaitForAssertion(() => Assert.Equal(2, pairing.Looks));
        page.WaitForAssertion(() => Assert.Equal("Look again", Button(page)));

        AppLifecycle.RaiseResumed();                            // the Wi-Fi is what they went to turn on
        page.WaitForAssertion(() => Assert.Equal("Install it", Button(page)));
    }

    [Theory]
    [InlineData(InstallStep.NotOurs, "not opened")]
    [InlineData(InstallStep.NoRoom, "154 MB")]
    [InlineData(InstallStep.NotReached, "can't reach")]
    public void Each_way_it_can_fail_is_said_and_can_be_tried_again(InstallStep ends, string said)
    {
        var pairing = new FakePairing(Missing) { Ends = ends };
        var page = Render(pairing);
        page.WaitForElement("button.pairing-go").Click();

        page.WaitForAssertion(() => Assert.Contains(said, Said(page)));
        page.Find("button.pairing-go").Click();
        page.WaitForAssertion(() => Assert.Equal(2, pairing.Fetches));
    }

    [Fact]
    public void Somebody_who_looked_at_another_screen_finds_it_still_coming_down()
    {
        var pairing = new FakePairing(Missing) { Installing = true, Coming = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var page = Render(pairing);

        page.WaitForAssertion(() => Assert.Equal("Stop", Button(page)));
        Assert.Equal(0, pairing.Looks);
        Assert.Equal(1, pairing.Fetches);                       // joined, which the errand's one owner makes of it
    }

    [Fact]
    public void Nothing_sends_anybody_to_a_settings_screen_first()
    {
        var pairing = new FakePairing(new PairingFacts(false, MayInstall: false, CanOffer: false));
        var page = Render(pairing);

        page.WaitForAssertion(() => Assert.Equal("Install it", Button(page)));
        Assert.DoesNotContain("setting", page.Markup, StringComparison.OrdinalIgnoreCase);
    }
}
