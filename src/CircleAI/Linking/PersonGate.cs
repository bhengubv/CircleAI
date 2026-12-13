// PersonGate.cs
//
// The person-at-the-device-lock gate for the shared brain.
//
// SEPARATE FROM LinkGate / LinkAuthorizer, which decide whether an APP may reach
// the brain (by package + signing certificate). This decides whether the PERSON
// has proved it is them, at the phone's own lock screen, before anything the
// brain produces is allowed to leave the device. The two stack: an app must be
// trusted AND the person must be present.
//
// TWO CONDITIONS, BOTH LIVE:
//   - the phone has a lock at all (PIN / pattern / password / fingerprint / face).
//     With no lock there is nothing to prove and nothing protecting what is on the
//     phone, so the brain serves nothing and says to set one.
//   - the person has passed that lock this session. A biometric sheet can only be
//     shown from a foreground Activity, so the proving happens there — the app
//     head, or an app-link approval — and the success is recorded here.
//
// ONLY THE DATA COMING OUT IS GATED. Setting up, downloading, the index build and
// every status poll run regardless: the engine's heartbeat is not locked, so a
// phone keeps improving itself on the charger overnight with nobody there to
// authenticate. What waits for the person is an ANSWER — a reply, a recalled
// memory, a transcript, a translation — the things that would spill what is on
// the phone.
//
// NO ANDROID HERE, ON PURPOSE. "Is there a lock" is a Func the host wires to
// KeyguardManager.isDeviceSecure; the decision is plain C# so both test legs run
// it without a device.

using System;

namespace CircleAI.Linking;

/// <summary>
/// Whether the person has proved it is them, at the device's own lock, before the
/// brain's answers may leave the phone.
/// </summary>
public sealed class PersonGate
{
    /// <summary>Said when the phone has no secure lock set at all.</summary>
    public const string NoDeviceLock =
        "Set a screen lock — PIN, pattern, password or fingerprint — to use Circle AI.";

    /// <summary>Said when the phone can lock but the person has not proved it is them yet.</summary>
    public const string NotUnlocked =
        "Open Circle AI and confirm it's you to continue.";

    private readonly Func<bool> _deviceSecured;
    private volatile bool _unlocked;

    /// <param name="deviceSecured">
    /// Whether the phone has a secure lock right now. The host wires this to
    /// KeyguardManager.isDeviceSecure; it is read live, so taking the lock off
    /// mid-session closes the gate again rather than leaving a stale "yes".
    /// </param>
    public PersonGate(Func<bool> deviceSecured)
        => _deviceSecured = deviceSecured ?? throw new ArgumentNullException(nameof(deviceSecured));

    /// <summary>Whether the phone has a secure lock right now. A throwing probe reads as "no".</summary>
    public bool DeviceSecured
    {
        get { try { return _deviceSecured(); } catch { return false; } }
    }

    /// <summary>Whether the person has passed the device lock this session.</summary>
    public bool PersonUnlocked => _unlocked;

    /// <summary>Record that the person passed the device lock, from the foreground challenge.</summary>
    public void MarkUnlocked() => _unlocked = true;

    /// <summary>Close the gate again — a fresh session, or a scheduled re-validation.</summary>
    public void Relock() => _unlocked = false;

    /// <summary>
    /// Whether an answer may leave the phone right now, as a typed reason and the sentence
    /// that explains it, from one read of the live lock state: <see cref="EgressDenial.None"/>
    /// with a null message allows it. An unsecured phone is refused whatever the unlock state —
    /// there is no lock it could have passed.
    /// </summary>
    /// <remarks>
    /// THE BAR IS WHY, THE MESSAGE IS FOR THE PERSON. A caller reads the bar to decide what to
    /// do — raise the lock, or say to set one — and shows the message. Both come from one read,
    /// so a "needs unlock" can never arrive with a "no lock" sentence or the reverse.
    /// </remarks>
    public (EgressDenial Bar, string? Message) EgressDecision()
    {
        if (!DeviceSecured) return (EgressDenial.NoDeviceLock, NoDeviceLock);
        if (!_unlocked)     return (EgressDenial.NeedsUnlock, NotUnlocked);
        return (EgressDenial.None, null);
    }

    /// <summary>
    /// Whether an answer may leave the phone right now: <c>null</c> to allow, or the sentence
    /// to tell the person why not — the message half of <see cref="EgressDecision"/>, kept for
    /// callers that only show the sentence.
    /// </summary>
    public string? RefuseEgress() => EgressDecision().Message;
}
