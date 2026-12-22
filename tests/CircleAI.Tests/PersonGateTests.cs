// PersonGateTests.cs
//
// The gate on the brain's answers: a phone with no lock, or a person who has not
// proved it is them, gets no data out — while setup and the engine's own upkeep
// never wait on it. The Android lock lives behind a Func, so this runs on the PC,
// on both test legs.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CircleAI.Linking;
using Xunit;

namespace CircleAI.Tests;

public class PersonGateTests
{
    [Fact]
    public void An_unsecured_phone_refuses_egress_whatever_the_unlock_state()
    {
        var gate = new PersonGate(() => false);
        Assert.Equal(PersonGate.NoDeviceLock, gate.RefuseEgress());

        gate.MarkUnlocked();   // even a recorded unlock cannot help: there is no lock to have passed
        Assert.Equal(PersonGate.NoDeviceLock, gate.RefuseEgress());
    }

    [Fact]
    public void A_secured_phone_holds_answers_until_the_person_is_proved()
    {
        var gate = new PersonGate(() => true);
        Assert.Equal(PersonGate.NotUnlocked, gate.RefuseEgress());

        gate.MarkUnlocked();
        Assert.Null(gate.RefuseEgress());
    }

    [Fact]
    public void Taking_the_lock_off_mid_session_closes_the_gate_again()
    {
        var secured = true;
        var gate = new PersonGate(() => secured);
        gate.MarkUnlocked();
        Assert.Null(gate.RefuseEgress());

        secured = false;   // the person removed their PIN; the probe is read live, not cached
        Assert.Equal(PersonGate.NoDeviceLock, gate.RefuseEgress());
    }

    [Fact]
    public void Relock_sends_the_person_back_to_the_lock()
    {
        var gate = new PersonGate(() => true);
        gate.MarkUnlocked();
        Assert.Null(gate.RefuseEgress());

        gate.Relock();
        Assert.Equal(PersonGate.NotUnlocked, gate.RefuseEgress());
    }

    [Fact]
    public void A_throwing_security_probe_is_treated_as_not_secured()
    {
        var gate = new PersonGate(() => throw new InvalidOperationException("keyguard unavailable"));
        gate.MarkUnlocked();
        Assert.Equal(PersonGate.NoDeviceLock, gate.RefuseEgress());
    }

    [Fact]
    public void A_null_probe_is_refused_at_construction()
        => Assert.Throws<ArgumentNullException>(() => new PersonGate(null!));

    // ── which verbs the gate actually holds (LinkVerbs.IsEgress) ───────────────

    [Fact]
    public void The_answer_and_memory_verbs_are_egress()
    {
        Assert.True(LinkVerbs.IsEgress(LinkVerb.AskSubmit));
        Assert.True(LinkVerbs.IsEgress(LinkVerb.AskStatus));
        Assert.True(LinkVerbs.IsEgress(LinkVerb.AskList));
        Assert.True(LinkVerbs.IsEgress(LinkVerb.AskCancel));
        Assert.True(LinkVerbs.IsEgress(LinkVerb.Recall));
    }

    [Fact]
    public void Setup_status_and_the_unlock_key_itself_are_not_egress()
    {
        // The unlock must NOT be egress, or the gate would hold back the very verb that opens it.
        Assert.False(LinkVerbs.IsEgress(LinkVerb.Unlock));
        Assert.False(LinkVerbs.IsEgress(LinkVerb.Status));
        Assert.False(LinkVerbs.IsEgress(LinkVerb.SetupStart));
        Assert.False(LinkVerbs.IsEgress(LinkVerb.SetupProgress));
        Assert.False(LinkVerbs.IsEgress(LinkVerb.Hello));
        Assert.False(LinkVerbs.IsEgress(LinkVerb.ResidentStart));
    }

    [Fact]
    public void The_unlock_verb_is_first_party_only()
        => Assert.True(LinkVerbs.FirstPartyOnly(LinkVerb.Unlock));

    // ── the typed reason, read beside the sentence (EgressDecision) ────────────

    [Fact]
    public void EgressDecision_names_no_lock_with_the_set_a_lock_sentence()
    {
        var (bar, message) = new PersonGate(() => false).EgressDecision();
        Assert.Equal(EgressDenial.NoDeviceLock, bar);
        Assert.Equal(PersonGate.NoDeviceLock, message);
    }

    [Fact]
    public void EgressDecision_names_needs_unlock_until_the_person_is_proved()
    {
        var gate = new PersonGate(() => true);
        var held = gate.EgressDecision();
        Assert.Equal(EgressDenial.NeedsUnlock, held.Bar);
        Assert.Equal(PersonGate.NotUnlocked, held.Message);

        gate.MarkUnlocked();
        var opened = gate.EgressDecision();
        Assert.Equal(EgressDenial.None, opened.Bar);
        Assert.Null(opened.Message);
    }

    [Fact]
    public void RefuseEgress_is_the_message_half_of_EgressDecision_and_cannot_drift()
    {
        var locked = new PersonGate(() => true);
        Assert.Equal(locked.EgressDecision().Message, locked.RefuseEgress());

        var unsecured = new PersonGate(() => false);
        Assert.Equal(unsecured.EgressDecision().Message, unsecured.RefuseEgress());
    }

    [Theory]
    [InlineData(EgressDenial.NeedsUnlock)]
    [InlineData(EgressDenial.NoDeviceLock)]
    public void A_denial_round_trips_through_its_wire_code(EgressDenial denial)
        => Assert.Equal(denial, EgressDenialCode.Parse(EgressDenialCode.Of(denial)));

    [Fact]
    public void None_has_no_wire_code_and_an_unknown_code_reads_as_none()
    {
        Assert.Null(EgressDenialCode.Of(EgressDenial.None));
        Assert.Equal(EgressDenial.None, EgressDenialCode.Parse(null));
        Assert.Equal(EgressDenial.None, EgressDenialCode.Parse(""));
        // A reason a newer service knows and this build does not must not throw.
        Assert.Equal(EgressDenial.None, EgressDenialCode.Parse("SomethingNewer"));
    }

    // ── what an app does with audio held at the lock (LinkAudioLock, 2026-12-13) ──
    //
    // THE VOICE WENT QUIET. After the service restarted on the P30, every sentence the Translate
    // screen asked it to say came back held at the lock; the app turned each refusal into empty
    // audio, nothing asked the person for the lock, and nothing said why.

    private static readonly LinkAudioReply Held =
        LinkAudioReply.Failure(PersonGate.NotUnlocked, EgressDenialCode.Of(EgressDenial.NeedsUnlock));

    [Fact]
    public async Task Audio_held_at_the_lock_asks_for_it_once_and_comes_through_once_it_is_passed()
    {
        var calls = 0;
        var told = new List<EgressDenial>();
        var spoken = LinkAudioReply.Spoke(new byte[] { 1, 2, 3 });

        var reply = await LinkAudioLock.OnceUnlockedAsync(
            _ => Task.FromResult(++calls < 3 ? Held : spoken),
            told.Add,
            every: TimeSpan.FromMilliseconds(5));

        Assert.True(reply.Ok);
        Assert.Equal(3, reply.Audio.Length);
        Assert.Equal(3, calls);                                   // held, held, let through
        Assert.Equal(new[] { EgressDenial.NeedsUnlock }, told);   // the person is asked once, not per try
    }

    [Fact]
    public async Task A_lock_never_passed_gives_up_and_comes_back_with_the_reason()
    {
        var calls = 0;

        var reply = await LinkAudioLock.OnceUnlockedAsync(
            _ => { calls++; return Task.FromResult(Held); },
            null,
            wait: TimeSpan.FromMilliseconds(60),
            every: TimeSpan.FromMilliseconds(10));

        Assert.False(reply.Ok);
        Assert.Equal(EgressDenial.NeedsUnlock, EgressDenialCode.Parse(reply.Reason));
        Assert.Equal(PersonGate.NotUnlocked, reply.Error);
        Assert.InRange(calls, 2, 20);   // it waited and asked again - and it stopped
    }

    [Fact]
    public async Task A_phone_with_no_lock_is_told_and_not_waited_for()
    {
        var calls = 0;
        var told = new List<EgressDenial>();
        var noLock = LinkAudioReply.Failure(PersonGate.NoDeviceLock, EgressDenialCode.Of(EgressDenial.NoDeviceLock));

        var reply = await LinkAudioLock.OnceUnlockedAsync(_ => { calls++; return Task.FromResult(noLock); }, told.Add);

        Assert.Equal(1, calls);
        Assert.Equal(new[] { EgressDenial.NoDeviceLock }, told);
        Assert.Equal(PersonGate.NoDeviceLock, reply.Error);
    }

    [Fact]
    public async Task Any_other_refusal_comes_back_at_once_and_asks_nobody_for_the_lock()
    {
        var calls = 0;
        var told = new List<EgressDenial>();
        var cannot = LinkAudioReply.Failure("the device voice for 'ja' could not synthesise that");

        var reply = await LinkAudioLock.OnceUnlockedAsync(_ => { calls++; return Task.FromResult(cannot); }, told.Add);

        Assert.Equal(1, calls);
        Assert.Empty(told);
        Assert.Same(cannot, reply);
    }

    [Fact]
    public async Task Audio_let_through_first_time_never_waits()
    {
        var calls = 0;
        var told = new List<EgressDenial>();

        var reply = await LinkAudioLock.OnceUnlockedAsync(
            _ => { calls++; return Task.FromResult(LinkAudioReply.Spoke(new byte[4])); }, told.Add);

        Assert.True(reply.Ok);
        Assert.Equal(1, calls);
        Assert.Empty(told);
    }

    [Fact]
    public async Task A_new_reason_while_it_waits_ends_the_wait_with_that_reason()
    {
        var calls = 0;
        var off = LinkAudioReply.Failure("Talking is switched off. Turn it on to hear it again.");

        var reply = await LinkAudioLock.OnceUnlockedAsync(
            _ => Task.FromResult(++calls == 1 ? Held : off), null,
            every: TimeSpan.FromMilliseconds(5));

        Assert.Equal(2, calls);
        Assert.Same(off, reply);
    }

    [Fact]
    public async Task Stopping_while_it_waits_stops_it()
    {
        using var stop = new CancellationTokenSource();
        var calls = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => LinkAudioLock.OnceUnlockedAsync(
            _ => { if (++calls == 2) stop.Cancel(); return Task.FromResult(Held); },
            null, stop.Token, every: TimeSpan.FromMilliseconds(5)));

        Assert.Equal(2, calls);   // not asked again after the stop
    }

    // ── the same way with the lock for every ask (LinkLock, 2026-12-15) ─────────
    //
    // THREE HELD REPLIES ASKED NOBODY FOR THE LOCK. A picture and a draft printed "Open Circle AI and
    // confirm it's you to continue." inside Circle AI, with nothing to press; and an answer the service
    // restarted under polled its held status for six minutes and said nothing.

    private static readonly LinkTurnReply HeldAnswer =
        LinkTurnReply.Failure(PersonGate.NotUnlocked, EgressDenialCode.Of(EgressDenial.NeedsUnlock));

    [Fact]
    public async Task An_answer_held_at_the_lock_asks_for_it_once_and_comes_through_once_it_is_passed()
    {
        var calls = 0;
        var told = new List<EgressDenial>();

        var reply = await LinkLock.OnceUnlockedAsync(
            _ => Task.FromResult(++calls < 3 ? HeldAnswer : LinkTurnReply.Success("A cat on a wall.")),
            static r => (r.Ok, r.Reason),
            told.Add,
            every: TimeSpan.FromMilliseconds(5));

        Assert.Equal("A cat on a wall.", reply.Reply);
        Assert.Equal(3, calls);
        Assert.Equal(new[] { EgressDenial.NeedsUnlock }, told);
    }

    [Fact]
    public async Task An_answer_refused_for_another_reason_comes_back_at_once()
    {
        var calls = 0;
        var told = new List<EgressDenial>();
        var off = LinkTurnReply.Failure("Seeing is switched off. Turn it on to ask about pictures.");

        var reply = await LinkLock.OnceUnlockedAsync(
            _ => { calls++; return Task.FromResult(off); }, static r => (r.Ok, r.Reason), told.Add);

        Assert.Equal(1, calls);
        Assert.Empty(told);
        Assert.Same(off, reply);
    }

    // SOURCE-LEVEL FROM HERE, because LinkedBrain and CircleAiLinkClient need an Android binder and
    // cannot be built off a phone - and what went wrong is the shape: a call that skipped the lock.

    [Theory]
    [InlineData("ask", "SubmitAsync")]
    [InlineData("draft", "() => client.AskDurablyAsync(")]
    [InlineData("picture", "() => client.AskAboutPictureAsync(")]
    [InlineData("tools", "() => client.AskDurablyAsync(")]   // a question about the weather, the news or the battery
    public void Every_ask_the_app_sends_goes_through_the_lock(string what, string call)
    {
        var brain = ClientCode("LinkedBrain.cs");

        Assert.Contains($"await OnceUnlockedAsync(\"{what}\", {call}", brain);
        Assert.DoesNotContain("await client.AskDurablyAsync(", brain);
        Assert.DoesNotContain("await client.AskAboutPictureAsync(", brain);
        Assert.DoesNotContain("client.AskAsync(", brain);        // the old blocking ask, which says neither what was asked nor waits
    }

    [Fact]
    public void An_older_service_is_given_the_question_alone_when_it_may_search_the_web()
    {
        // It takes one string and searches for all of it, so what this app put in front of the question stays here.
        var client = ClientCode("CircleAiLinkClient.cs");
        Assert.Contains("var oneString = agentic && !string.IsNullOrWhiteSpace(question) ? question! : message;", client);
        Assert.DoesNotContain("AskAsync(sessionId, message, agentic", client);
    }

    [Fact]
    public void Turning_the_lock_down_is_not_answered_by_raising_it_again()
    {
        // On Android 10 the lock is a screen of its own, so closing it resumes the app, and the app raised it on every
        // resume: on the P30 it could not be backed out of. The resume that is the lock closing is told apart first.
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "CircleAI.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        var app = File.ReadAllText(Path.Combine(dir!, "samples", "CircleAI.Samples.Hybrid", "CircleAI.Samples.App", "Platforms", "Android", "MainActivity.cs"));

        var resume = app.IndexOf("protected override void OnResume()", StringComparison.Ordinal);
        var told = app.IndexOf("if (TurnedDownJustNow())", resume, StringComparison.Ordinal);
        var raised = app.IndexOf("        EnsureUnlocked();", resume, StringComparison.Ordinal);
        Assert.True(resume >= 0 && told > resume && raised > told, "the lock is raised before asking whether it was just turned down");

        // AND NOBODY GETS IN BY TURNING IT DOWN: the app is left, unless they had already been let in.
        Assert.Contains("if (System.Threading.Volatile.Read(ref _letIn) == 0) MoveTaskToBack(true);", app[told..raised]);
    }

    [Fact]
    public void Coming_back_from_Androids_installer_is_not_taken_for_turning_the_lock_down()
    {
        // AngelDust, 2026-12-17: an answer held while the installer was in front asked for the lock from behind it. Android
        // refused in 0.1 s, the person came back 0.4 s later, and the app left as if they had said no.
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "CircleAI.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        var head = Path.Combine(dir!, "samples", "CircleAI.Samples.Hybrid", "CircleAI.Samples.App");
        var app = File.ReadAllText(Path.Combine(head, "Platforms", "Android", "MainActivity.cs")).ReplaceLineEndings("\n");

        // Asked for from the front and from nowhere else.
        Assert.Contains("OnPause()\n    {\n        _front = false;", app);
        Assert.Contains("OnResume()\n    {\n        _front = true;", app);
        var ensure = app.IndexOf("private void EnsureUnlocked()", StringComparison.Ordinal);
        var front = app.IndexOf("if (!_front) return;", ensure, StringComparison.Ordinal);
        Assert.True(front > ensure && front < app.IndexOf("_ = UnlockAsync();", ensure, StringComparison.Ordinal), "the lock is asked for from behind another screen");

        // And a resume is the lock closing only on Android 10, where it is a screen of its own.
        Assert.Contains("if (!OperatingSystem.IsAndroidVersionAtLeast(30))\n                    System.Threading.Interlocked.Exchange(ref _turnedDownAt,", app);

        // The microphone's question waits for the lock's, before it spends its one offer.
        var setup = File.ReadAllText(Path.Combine(head, "Services", "ServiceSetup.cs"));
        var waits = setup.IndexOf("MainActivity.AskingForTheLock", StringComparison.Ordinal);
        Assert.True(waits > 0 && waits < setup.IndexOf("if (!OfferedOnce.Take()) return null;", StringComparison.Ordinal), "the microphone is asked for over the lock");
    }

    [Fact]
    public void The_window_makes_room_for_the_keyboard()
    {
        // ANGELDUST, 2026-12-17: with the keyboard up, the box in Chat was behind it - what was typed, and Send, out of sight.
        // SOURCE-LEVEL, because only a phone has a keyboard over its screen. Both halves are needed: the window's, so that
        // Android says how tall the keyboard is, and the page's, which steps aside by that much.
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "CircleAI.sln"))) dir = Path.GetDirectoryName(dir);
        var app = Path.Combine(dir!, "samples", "CircleAI.Samples.Hybrid", "CircleAI.Samples.App");
        Assert.Contains("android:Application.WindowSoftInputModeAdjust=\"Resize\"", File.ReadAllText(Path.Combine(app, "App.xaml")));
        Assert.Contains("SafeAreaEdges=\"None,None,None,SoftInput\"", File.ReadAllText(Path.Combine(app, "MainPage.xaml")));

        // And the bottom menu is put away meanwhile, or it would stand on the keyboard in place of the conversation.
        var shared = Path.Combine(dir!, "samples", "CircleAI.Samples.Hybrid", "CircleAI.Samples.Shared", "wwwroot");
        Assert.Contains("_content/CircleAI.Samples.Shared/keyboard.js", File.ReadAllText(Path.Combine(app, "wwwroot", "index.html")));
        Assert.Contains("'data-keyboard'", File.ReadAllText(Path.Combine(shared, "keyboard.js")));
        Assert.Contains(":root[data-keyboard] .tabbar { display: none; }", File.ReadAllText(Path.Combine(shared, "app.css")));

        // AND A CHANGE OF FOCUS NEVER BRINGS IT BACK (2026-12-18). Send took the focus as the finger went down, the menu came
        // back under the finger and pushed Send up, and the press landed on nothing: on both phones Send closed the keyboard
        // and sent nothing. The menu waits for the keyboard to go.
        var js = File.ReadAllText(Path.Combine(shared, "keyboard.js"));
        Assert.Contains("document.addEventListener('focusin', function () { look(true); });", js);
        Assert.Contains("if (on || byFocus !== true) document.documentElement.toggleAttribute('data-keyboard', on);", js);
    }

    [Fact]
    public void Work_the_app_gives_the_brain_is_no_part_of_the_conversation()
    {
        // ANGELDUST, 2026-12-17: after making a CV, the chat showed the CV's own instructions to the brain as something the
        // person had typed. SOURCE-LEVEL: the link is Android's.
        var brain = ClientCode("LinkedBrain.cs");
        var work = brain.IndexOf("public async Task<string> WorkAsync(", StringComparison.Ordinal);
        Assert.True(work > 0);
        var body = brain[work..brain.IndexOf("\n    }", work, StringComparison.Ordinal)];
        Assert.DoesNotContain("Journal(", body);                 // nothing is owed to anybody
        Assert.DoesNotContain("_session", body);                 // and the conversation does not carry it,
        Assert.Contains("sessionId: string.Empty", body);        // which is how the service is told that it stands alone
        Assert.Contains("throw new InvalidOperationException(reply.Error", body);      // a refusal is not words for a CV
        Assert.Contains("await OnceUnlockedAsync(\"work\",", body);                    // held at the lock, it waits like any other

        // The CV and the letter are all such work, and go no other way.
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "CircleAI.sln"))) dir = Path.GetDirectoryName(dir);
        foreach (var file in new[] { "CareerArticulator.cs", "JobSpecTailor.cs" })
        {
            var code = File.ReadAllText(Path.Combine(dir!, "src", "CircleAI", "Assistant.Device", file));
            Assert.Contains("_brain.WorkAsync(", code);
            Assert.DoesNotContain("_brain.AskAsync(", code);
        }
    }

    [Fact]
    public void Nothing_in_the_app_listens_before_Android_has_been_asked()
    {
        // ANGELDUST, 2026-12-17: the microphone had never been allowed, nothing asked for it, and every press of "Say it"
        // recorded nothing and answered "I did not catch that." SOURCE-LEVEL: the recorder is Android's.
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "CircleAI.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        var services = Path.Combine(dir!, "samples", "CircleAI.Samples.Hybrid", "CircleAI.Samples.App", "Services");
        var talk = File.ReadAllText(Path.Combine(services, "ServiceConversation.cs")).ReplaceLineEndings("\n");

        foreach (var entry in new[] { "public async Task TurnAsync(", "public async Task<string?> DictateAsync(", "public async Task<string> SessionAsync(" })
        {
            var starts = talk.IndexOf(entry, StringComparison.Ordinal);
            Assert.True(starts > 0, $"no {entry}");
            var asks = talk.IndexOf("await MayListenAsync(updates, ct)", starts, StringComparison.Ordinal);
            var listens = new[] { "ListenOnceAsync(updates", "new AndroidAudioCapture()" }
                .Select(l => talk.IndexOf(l, starts, StringComparison.Ordinal)).Where(i => i > 0).Min();
            Assert.True(asks > starts && asks < listens, $"{entry} opens the microphone without asking for it");
        }

        // And no other file of the app opens one by itself.
        foreach (var file in Directory.EnumerateFiles(services, "*.cs").Where(f => !f.EndsWith("ServiceConversation.cs", StringComparison.Ordinal)))
            Assert.DoesNotContain("new AndroidAudioCapture()", File.ReadAllText(file));
    }

    [Fact]
    public void A_picture_refused_at_the_lock_says_it_was_the_lock()
        => Assert.Contains("\"Circle AI could not take that picture.\", reply.Reason)", ClientCode("CircleAiLinkClient.cs"));

    [Fact]
    public void An_answer_held_while_it_is_being_followed_asks_for_the_lock()
    {
        var client = ClientCode("CircleAiLinkClient.cs");
        var start = client.IndexOf("private async Task<LinkTurnReply> FollowAsync(", StringComparison.Ordinal);
        var end = client.IndexOf("private async Task<T> TransactAsync<T>(", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "FollowAsync has moved - this guard is pointing at nothing");

        Assert.Contains("Withheld?.Invoke(denial);", client[start..end]);
        Assert.Contains("_client.Withheld = denial => AnswerWithheld?.Invoke(denial);", ClientCode("LinkedBrain.cs"));
    }

    /// <summary>A client source file with its comment lines removed, so a guard cannot pass on a comment.</summary>
    private static string ClientCode(string file)
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "CircleAI.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);

        var path = Path.Combine(dir!, "src", "CircleAI", "Client", file);
        Assert.True(File.Exists(path), path + " has moved - this guard is pointing at nothing");
        return string.Join('\n', File.ReadAllLines(path)
            .Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal)));
    }
}
