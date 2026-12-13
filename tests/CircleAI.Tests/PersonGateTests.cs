// PersonGateTests.cs
//
// The gate on the brain's answers: a phone with no lock, or a person who has not
// proved it is them, gets no data out — while setup and the engine's own upkeep
// never wait on it. The Android lock lives behind a Func, so this runs on the PC,
// on both test legs.

using System;
using System.Collections.Generic;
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
}
