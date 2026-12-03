// PersonGateTests.cs
//
// The gate on the brain's answers: a phone with no lock, or a person who has not
// proved it is them, gets no data out — while setup and the engine's own upkeep
// never wait on it. The Android lock lives behind a Func, so this runs on the PC,
// on both test legs.

using System;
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
}
