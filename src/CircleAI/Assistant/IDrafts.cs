// IDrafts.cs
//
// THE DEEP BRAIN, FROM A SCREEN. A conversation is the FLOOR's - answered now, on the
// resident small model. A deliverable nobody is waiting on in the moment - "write this
// up as a document" - is the DEEP's: it drafts BESIDE the live conversation, on its own
// slot, and never takes the floor from a turn (see ConcurrentMinds). The engine has run
// the two minds at once on the phone since gate 1; this interface is the WAY IN from the
// app, which is the half the product was missing.
//
// THE DEFECT THIS CLOSES. Every typed and foreground turn routed to the floor
// (RoutesToDeep is true only for the Background lane), and nothing a person could press
// submitted a Background ask - so the deep was reachable only from the owner's adb
// harness. A library "written, tested, committed, and then with no way in from the app"
// is this repo's most common defect by a wide margin; this is one of them, caught and
// wired, not re-described.
//
// IT IS JUST AN ASK ON ANOTHER LANE. No new transport: a draft is an AskSubmission with
// Lane = Background, which SlottedAskFront reads to send it to the deep slot. The caller
// follows the record as it is written, exactly as a typed turn does, and keeps talking
// to the floor while it runs - which is the whole point.

using System;
using System.Threading;
using System.Threading.Tasks;

namespace CircleAI.Assistant;

/// <summary>How a draft is asked for.</summary>
public static class Drafting
{
    /// <summary>What the brain is asked for, so that it writes the thing and does not talk about it.</summary>
    /// <param name="instruction">What to draft, in the person's own words.</param>
    /// <remarks>
    /// THE BUTTON KNOWS A DOCUMENT IS WANTED; THE BRAIN WAS NOT TOLD. Given only what was typed, the 2B on the P30 on
    /// 2026-12-16 answered "A short letter to my landlord about a broken tap" with an offer to help with one, and on a PC
    /// "letter to the school, my son is sick tomorrow" with "I am an AI assistant and cannot send letters": five of eight
    /// everyday requests were not written. With this after them, all eight were, sixteen times out of sixteen. Put in front
    /// it wrote worse letters, and asked to leave blanks it wrote "[Blank]".
    /// </remarks>
    public static string WrittenOut(string instruction)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instruction);
        return $"{instruction.Trim()}\n\nWrite it out in full now. Reply with the finished text only.";
    }
}

/// <summary>Asks the DEEP brain for a deliverable, beside the live floor conversation.</summary>
/// <remarks>
/// OPTIONAL ON A HEAD, on purpose. A browser has no second slot and registers no
/// implementation, so a screen resolves this as null and simply does not offer the
/// control - the same courtesy pattern Home uses for <c>IDeviceFacts</c>. The on-device
/// app's <see cref="CircleAI.Client.LinkedBrain"/> is first-party (our own signing key),
/// so its Background ask is authorized by the service rather than downgraded to the
/// floor, and reaches the deep.
/// </remarks>
public interface IDrafts
{
    /// <summary>
    /// Draft <paramref name="instruction"/> on the deep brain, reporting the text as it is
    /// written. Runs on the Background lane, so a conversation on the floor carries on
    /// beside it. Returns the whole draft, or a sentence saying why it could not.
    /// </summary>
    /// <param name="instruction">What to draft, in the person's own words.</param>
    /// <param name="onFragment">Each new piece of the draft, as it arrives.</param>
    /// <param name="ct">Stops following and withdraws the draft.</param>
    Task<string> DraftAsync(string instruction, Action<string>? onFragment = null, CancellationToken ct = default);
}
